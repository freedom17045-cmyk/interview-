using NAudio.Wave;

namespace DevAssist.Native;

internal sealed record LiveAudioChunk(string Source, WaveFormat Format, byte[] AudioBytes, TimeSpan StartOffset);

/// <summary>
/// Produces low-latency overlapping audio windows. A 1.5-second window is emitted
/// every 0.75 seconds, so Whisper receives fresh context twice per second while
/// retaining enough preceding audio to reduce clipped-word errors.
/// </summary>
internal sealed class AudioChunkBuffer
{
    private readonly object _sync = new();
    private readonly List<byte> _pending = new();
    private readonly string _source;
    private readonly WaveFormat _format;
    private readonly int _windowByteCount;
    private readonly int _hopByteCount;
    private readonly double _hopSeconds;
    private int _sequence;
    private bool _completed;

    public AudioChunkBuffer(string source, WaveFormat format, TimeSpan windowLength, TimeSpan? updateInterval = null)
    {
        _source = source;
        _format = format;
        var hop = updateInterval ?? windowLength;
        if (windowLength <= TimeSpan.Zero || hop <= TimeSpan.Zero || hop > windowLength)
            throw new ArgumentOutOfRangeException(nameof(updateInterval), "The update interval must be positive and no longer than the audio window.");

        _hopSeconds = hop.TotalSeconds;
        _windowByteCount = ToAlignedByteCount(format, windowLength.TotalSeconds);
        _hopByteCount = ToAlignedByteCount(format, hop.TotalSeconds);
    }

    public IReadOnlyList<LiveAudioChunk> Append(byte[] data, int count)
    {
        if (count <= 0) return Array.Empty<LiveAudioChunk>();

        var completed = new List<LiveAudioChunk>();
        lock (_sync)
        {
            if (_completed) return Array.Empty<LiveAudioChunk>();
            _pending.AddRange(data.AsSpan(0, count).ToArray());
            while (_pending.Count >= _windowByteCount)
            {
                var bytes = _pending.GetRange(0, _windowByteCount).ToArray();
                completed.Add(CreateChunk(bytes));
                // Retain the tail of this window so the next window has shared context.
                _pending.RemoveRange(0, Math.Min(_hopByteCount, _pending.Count));
            }
        }
        return completed;
    }

    public IReadOnlyList<LiveAudioChunk> Complete()
    {
        lock (_sync)
        {
            if (_completed) return Array.Empty<LiveAudioChunk>();
            _completed = true;
            var minimumTailBytes = Math.Max(_format.BlockAlign, (int)(_format.AverageBytesPerSecond * 0.35));
            if (_pending.Count < minimumTailBytes)
            {
                _pending.Clear();
                return Array.Empty<LiveAudioChunk>();
            }

            var bytes = _pending.ToArray();
            _pending.Clear();
            return new[] { CreateChunk(bytes) };
        }
    }

    private LiveAudioChunk CreateChunk(byte[] bytes)
    {
        var offset = TimeSpan.FromSeconds(_sequence * _hopSeconds);
        _sequence++;
        return new LiveAudioChunk(_source, _format, bytes, offset);
    }

    private static int ToAlignedByteCount(WaveFormat format, double seconds)
    {
        var requested = (int)Math.Round(format.AverageBytesPerSecond * seconds);
        return Math.Max(format.BlockAlign, requested - requested % format.BlockAlign);
    }
}
