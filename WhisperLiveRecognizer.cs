using System.IO;
using System.Text;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Whisper.net;

namespace DevAssist.Native;

/// <summary>
/// Uses Whisper.NET for more robust transcription of video/computer audio.
/// Incoming audio is converted to 16 kHz mono float samples. The caller sends
/// overlapping short windows to reduce caption latency while preserving word context.
/// </summary>
internal sealed class WhisperLiveRecognizer : IDisposable
{
    private readonly WhisperFactory _factory;
    private readonly WhisperProcessor _computerAudioProcessor;
    private WhisperProcessor? _microphoneProcessor;
    private readonly int _threads;
    private readonly VoiceTracker _computerVoices = new();

    public WhisperLiveRecognizer(string modelPath)
    {
        _factory = WhisperFactory.FromPath(modelPath);

        // Leave one logical core free for the UI/audio pipeline where possible.
        _threads = Math.Clamp(Environment.ProcessorCount - 1, 1, 8);
        _computerAudioProcessor = CreateProcessor();
    }

    public async Task<LiveRecognitionUpdate> ProcessAsync(
        LiveAudioChunk chunk,
        CancellationToken cancellationToken)
    {
        var samples = ConvertToFloatMono16k(chunk);
        // Ignore very short tails and near-silence. Short/no-speech inputs are a common
        // source of invented words in streaming transcription.
        if (samples.Length < 16000 || !ContainsSpeechEnergy(samples))
            return new LiveRecognitionUpdate(chunk.Source, string.Empty, string.Empty, chunk.StartOffset);

        // Keep startup and memory use lower when the optional microphone is off.
        // The microphone processor is created only after its first audio chunk arrives.
        var processor = string.Equals(chunk.Source, "Microphone", StringComparison.OrdinalIgnoreCase)
            ? (_microphoneProcessor ??= CreateProcessor())
            : _computerAudioProcessor;

        // Work out which voice is speaking (computer audio only; the microphone is always "you").
        var voiceId = string.Equals(chunk.Source, "Microphone", StringComparison.OrdinalIgnoreCase)
            ? 0
            : _computerVoices.Identify(samples);

        var text = new StringBuilder();

        await foreach (var segment in processor.ProcessAsync(samples.AsMemory(), cancellationToken)
                           .ConfigureAwait(false))
        {
            var segmentText = segment.Text;
            if (!string.IsNullOrWhiteSpace(segmentText))
                text.Append(segmentText);
        }

        return new LiveRecognitionUpdate(
            chunk.Source,
            text.ToString().Trim(),
            string.Empty,
            chunk.StartOffset,
            voiceId);
    }

    public IReadOnlyList<(string Source, string Text)> Finish()
    {
        // Each completed audio window is transcribed immediately by ProcessAsync.
        // AudioChunkBuffer.Complete() queues the final remaining tail before shutdown.
        return Array.Empty<(string Source, string Text)>();
    }

    private static float[] ConvertToFloatMono16k(LiveAudioChunk chunk)
    {
        using var bytes = new MemoryStream(chunk.AudioBytes, writable: false);
        using var source = new RawSourceWaveStream(bytes, chunk.Format);

        ISampleProvider samples = source.ToSampleProvider();

        if (samples.WaveFormat.Channels > 1)
            samples = samples.ToMono();

        if (samples.WaveFormat.SampleRate != 16000)
            samples = new WdlResamplingSampleProvider(samples, 16000);

        var result = new List<float>();
        var buffer = new float[8192];
        int read;

        while ((read = samples.Read(buffer, 0, buffer.Length)) > 0)
            result.AddRange(buffer.AsSpan(0, read).ToArray());

        return result.ToArray();
    }

    private static bool ContainsSpeechEnergy(float[] samples)
    {
        const int frameSize = 1600; // 100 ms at 16 kHz
        const double minimumRms = 0.008;
        var activeFrames = 0;
        for (var start = 0; start < samples.Length; start += frameSize)
        {
            var end = Math.Min(samples.Length, start + frameSize);
            double energy = 0;
            for (var i = start; i < end; i++)
                energy += samples[i] * samples[i];
            var rms = Math.Sqrt(energy / Math.Max(1, end - start));
            if (rms >= minimumRms && ++activeFrames >= 2)
                return true;
        }
        return false;
    }

    private WhisperProcessor CreateProcessor()
    {
        return _factory.CreateBuilder()
            .WithLanguage("en")
            .WithThreads(_threads)
            .Build();
    }

    public void Dispose()
    {
        _computerAudioProcessor.Dispose();
        _microphoneProcessor?.Dispose();
        _factory.Dispose();
    }
}

internal sealed record LiveRecognitionUpdate(
    string Source,
    string FinalText,
    string PartialText,
    TimeSpan AudioOffset,
    int VoiceId = 0);

/// <summary>
/// Very light-weight "new voice" detector. It estimates the pitch (F0) of each audio window and
/// compares it with the voices heard so far. A clearly different pitch becomes a new voice.
/// This is an approximation: it separates e.g. a deep voice from a higher one well, but two
/// voices with a similar pitch can be mistaken for one.
/// </summary>
internal sealed class VoiceTracker
{
    private const int SampleRate = 16000;
    private const int MaxVoices = 4;
    private const double NewVoiceRatio = 1.22;   // >22% different pitch = different person
    private readonly List<double> _centers = new();
    private int _lastVoice;

    public int Identify(float[] samples)
    {
        var f0 = EstimatePitch(samples);
        if (f0 <= 0) return _lastVoice;           // silence / unvoiced: keep the current voice

        if (_centers.Count == 0)
        {
            _centers.Add(f0);
            return _lastVoice = 0;
        }

        int best = 0;
        double bestDist = double.MaxValue;
        for (int i = 0; i < _centers.Count; i++)
        {
            var dist = Math.Abs(Math.Log(f0 / _centers[i]));
            if (dist < bestDist) { bestDist = dist; best = i; }
        }

        if (bestDist > Math.Log(NewVoiceRatio) && _centers.Count < MaxVoices)
        {
            _centers.Add(f0);
            return _lastVoice = _centers.Count - 1;
        }

        _centers[best] = _centers[best] * 0.85 + f0 * 0.15;   // slowly follow that voice
        return _lastVoice = best;
    }

    // Median pitch of the voiced frames (70-400 Hz) using autocorrelation. Returns 0 if not enough speech.
    private static double EstimatePitch(float[] x)
    {
        const int frame = 480;                          // 30 ms
        int minLag = SampleRate / 400;
        int maxLag = SampleRate / 70;
        var pitches = new List<double>();

        for (int start = 0; start + frame + maxLag < x.Length; start += frame)
        {
            double energy = 0;
            for (int i = 0; i < frame; i++) energy += x[start + i] * x[start + i];
            if (energy / frame < 1e-4) continue;        // too quiet

            double bestCorr = 0;
            int bestLag = 0;
            for (int lag = minLag; lag <= maxLag; lag++)
            {
                double sum = 0, e2 = 0;
                for (int i = 0; i < frame; i++)
                {
                    sum += x[start + i] * x[start + i + lag];
                    e2 += x[start + i + lag] * x[start + i + lag];
                }
                var corr = sum / Math.Sqrt(energy * e2 + 1e-9);
                if (corr > bestCorr) { bestCorr = corr; bestLag = lag; }
            }

            if (bestCorr > 0.6 && bestLag > 0)
                pitches.Add((double)SampleRate / bestLag);
        }

        if (pitches.Count < 5) return 0;
        pitches.Sort();
        return pitches[pitches.Count / 2];
    }
}
