using System.Diagnostics;
using Microsoft.Win32;
using NAudio.Wave;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using WpfButton = System.Windows.Controls.Button;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;

namespace DevAssist.Native;

public partial class MainWindow : Window
{
    private WasapiLoopbackCapture? _loopback;
    private WaveInEvent? _microphone;
    private WaveFileWriter? _systemWriter;
    private WaveFileWriter? _micWriter;
    private string? _lastRecording;
    private string? _lastMicRecording;
    private bool _recording;
    private volatile bool _capturePaused;
    private bool _isPausingCapture;
    private TaskCompletionSource<bool>? _systemCaptureStopped;
    private TaskCompletionSource<bool>? _microphoneCaptureStopped;
    private bool _isStartingCapture;
    private volatile bool _liveTranscriptionAvailable;
    private Channel<LiveAudioChunk>? _liveAudioQueue;
    private Task? _liveTranscriptionTask;
    private AudioChunkBuffer? _systemAudioBuffer;
    private AudioChunkBuffer? _microphoneAudioBuffer;
    private readonly object _audioWriterLock = new();
    private TranscriptWindow? _transcriptWindow;
    private ScreenshotResponseWindow? _screenshotResponseWindow;
    private bool _screenshotResponseWasVisible;
    private ToolbarWindow? _toolbar;
    private static readonly HttpClient Http = new();
    private readonly ObservableCollection<ScreenshotEntry> _screenshots = new();
    private readonly ChatGptConnection _chatGpt = new();
    private readonly List<ChatGptConnection.ConversationMessage> _screenshotChatHistory = new();
    private string _screenshotChatImageKey = string.Empty;

    private const int ScreenshotHotkeyId = 0x4943;
    private const uint ModControl = 0x0002;
    private const uint VkH = 0x48;
    private const int ShowHideHotkeyId = 0x4944;
    private const uint VkB = 0x42;
    private bool _showHideHotkeyRegistered;
    private const int AskHotkeyId = 0x4945;
    private const int StartOverHotkeyId = 0x4946;
    private const int MoveUpHotkeyId = 0x4947;
    private const int MoveDownHotkeyId = 0x4948;
    private const int MoveLeftHotkeyId = 0x4949;
    private const int MoveRightHotkeyId = 0x494A;
    private const uint VkReturn = 0x0D;
    private const uint VkG = 0x47;
    private const uint VkLeft = 0x25, VkUp = 0x26, VkRight = 0x27, VkDown = 0x28;
    private const double MoveStep = 40;
    private readonly List<int> _extraHotkeys = new();
    private bool _overlayHidden;
    private bool _mainWasVisible;
    private const int WmHotkey = 0x0312;
    private HwndSource? _windowSource;
    private bool _hotkeyRegistered;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);


    private string OutputFolder
    {
        get
        {
            // Use a local, per-user folder instead of Documents, which may be redirected
            // or unavailable on some Windows configurations.
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                throw new InvalidOperationException("Windows did not provide a Local AppData folder.");

            var path = Path.Combine(localAppData, "InterviewCoder", "Screenshots");
            Directory.CreateDirectory(path);
            return path;
        }
    }

    public MainWindow()
    {
        InitializeComponent();
        ScreenshotList.ItemsSource = _screenshots;
        ScreenshotList.SelectionChanged += (_, _) => { };
        ChatStatus.Text = _chatGpt.Status;
        MicCheck.IsChecked = false;
        LoadSettings();

        CaptureExclusion.Attach(this);
        SourceInitialized += (_, _) => RegisterScreenshotHotkey();
        Loaded += (_, _) => ShowToolbar_Click(this, new RoutedEventArgs());
        PreviewKeyDown += Window_PreviewKeyDown;
    }

    // ---- Response / Transcripts tabs (Alt+1 / Alt+2) and Start Over (Ctrl+G) ----
    private static readonly SolidColorBrush TabActiveFill = new(MediaColor.FromArgb(0x33, 0xC8, 0xB4, 0x4A));
    private static readonly SolidColorBrush TabActiveEdge = new(MediaColor.FromRgb(0xC8, 0xB4, 0x4A));
    private static readonly SolidColorBrush TabIdleFill = new(MediaColor.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush TabIdleEdge = new(MediaColor.FromArgb(0x40, 0xFF, 0xFF, 0xFF));

    private void SelectTab(bool transcripts)
    {
        ResponseView.Visibility = transcripts ? Visibility.Collapsed : Visibility.Visible;
        TranscriptsView.Visibility = transcripts ? Visibility.Visible : Visibility.Collapsed;
        ResponseTab.Background = transcripts ? TabIdleFill : TabActiveFill;
        ResponseTab.BorderBrush = transcripts ? TabIdleEdge : TabActiveEdge;
        TranscriptsTab.Background = transcripts ? TabActiveFill : TabIdleFill;
        TranscriptsTab.BorderBrush = transcripts ? TabActiveEdge : TabIdleEdge;
    }

    private void ResponseTab_Click(object sender, RoutedEventArgs e) => SelectTab(false);
    private void TranscriptsTab_Click(object sender, RoutedEventArgs e) => SelectTab(true);

    private void StartOver_Click(object sender, RoutedEventArgs e)
    {
        AnswerBox.Clear();
        QuestionBox.Clear();
        TranscriptStack.Children.Clear();
        TranscriptStack.Children.Add(TranscriptEmpty);
        SelectTab(false);
        _screenshotChatHistory.Clear();
        _screenshotChatImageKey = string.Empty;
        _screenshotResponseWindow?.ClearChat();

        // Start over also clears the screenshot strip and the captured screenshots.
        _thumbWindow?.Clear();
        foreach (var shot in _screenshots.ToList())
            try { if (File.Exists(shot.Path)) File.Delete(shot.Path); } catch { }
        _screenshots.Clear();
        ScreenshotCount.Text = $"  •  {_screenshots.Count} captured";
        QueueEmpty.Visibility = Visibility.Visible;
    }

    /// <summary>Adds a right-aligned olive bubble to the Transcripts tab.</summary>
    public void AddTranscriptBubble(string text)
    {
        TranscriptStack.Children.Remove(TranscriptEmpty);
        var bubble = new Border { Style = (Style)FindResource("TranscriptBubble") };
        bubble.Child = new TextBlock
        {
            Text = text, Foreground = MediaBrushes.White, FontSize = 15, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        TranscriptStack.Children.Add(bubble);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var mods = System.Windows.Input.Keyboard.Modifiers;
        var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        if (mods == System.Windows.Input.ModifierKeys.Alt && key == System.Windows.Input.Key.D1) { SelectTab(false); e.Handled = true; }
        else if (mods == System.Windows.Input.ModifierKeys.Alt && key == System.Windows.Input.Key.D2) { SelectTab(true); e.Handled = true; }
        else if (mods == System.Windows.Input.ModifierKeys.Control && key == System.Windows.Input.Key.G) { StartOver_Click(this, new RoutedEventArgs()); e.Handled = true; }
    }

    private void RegisterScreenshotHotkey()
    {
        var handle = new WindowInteropHelper(this).Handle;
        _windowSource = HwndSource.FromHwnd(handle);
        _windowSource?.AddHook(WindowMessageHook);
        _hotkeyRegistered = RegisterHotKey(handle, ScreenshotHotkeyId, ModControl, VkH);

        // Global Ctrl+B so Show/Hide still works while everything is hidden.
        _showHideHotkeyRegistered = RegisterHotKey(handle, ShowHideHotkeyId, ModControl, VkB);

        // Shortcuts listed in the Settings panel. Registration is best effort: if another app
        // already owns one, the rest still work.
        void RegisterExtra(int id, uint vk)
        {
            if (RegisterHotKey(handle, id, ModControl, vk)) _extraHotkeys.Add(id);
        }
        RegisterExtra(AskHotkeyId, VkReturn);
        RegisterExtra(StartOverHotkeyId, VkG);
        RegisterExtra(MoveUpHotkeyId, VkUp);
        RegisterExtra(MoveDownHotkeyId, VkDown);
        RegisterExtra(MoveLeftHotkeyId, VkLeft);
        RegisterExtra(MoveRightHotkeyId, VkRight);

        if (!_hotkeyRegistered)
        {
            CaptureStatus.Text = "Ctrl+H could not be registered. Another app may already use this shortcut.";
        }
        else if (!_showHideHotkeyRegistered)
        {
            CaptureStatus.Text = "Ctrl+B could not be registered. Another app may already use this shortcut.";
        }
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == ScreenshotHotkeyId)
        {
            Screenshot_Click(this, new RoutedEventArgs());
            handled = true;
        }
        else if (msg == WmHotkey && wParam.ToInt32() == ShowHideHotkeyId)
        {
            ToggleMainWindowFromToolbar();
            handled = true;
        }
        else if (msg == WmHotkey)
        {
            switch (wParam.ToInt32())
            {
                case AskHotkeyId: _ = SolveTranscriptAsync(); handled = true; break;
                case StartOverHotkeyId: StartOver_Click(this, new RoutedEventArgs()); handled = true; break;
                case MoveUpHotkeyId: _toolbar?.Nudge(0, -MoveStep); handled = true; break;
                case MoveDownHotkeyId: _toolbar?.Nudge(0, MoveStep); handled = true; break;
                case MoveLeftHotkeyId: _toolbar?.Nudge(-MoveStep, 0); handled = true; break;
                case MoveRightHotkeyId: _toolbar?.Nudge(MoveStep, 0); handled = true; break;
            }
        }

        return IntPtr.Zero;
    }

    private async void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_recording)
        {
            StopCapture();
            return;
        }

        if (_isStartingCapture)
            return;

        _isStartingCapture = true;
        RecordButton.IsEnabled = false;
        RecordButton.Content = "Preparing...";
        _toolbar?.SetCapturePreparing();
        WhisperLiveRecognizer? recognizer = null;

        try
        {
            // Open the transcript immediately so the user sees that the click registered.
            OpenTranscriptWindow();
            _transcriptWindow?.ClearTranscript();
            _transcriptWindow?.SetStatus("Preparing microphone and computer audio...");

            // Do not overlap sessions. Wait until the previous queue has fully drained.
            if (_liveTranscriptionTask is { IsCompleted: false })
            {
                _transcriptWindow?.SetStatus("Finishing the previous audio queue...");
                await _liveTranscriptionTask;
            }

            // Load the speech model before recording starts so the first speech is not lost.
            var modelPath = await WhisperModelDownloader.EnsureModelAsync(
                message => Dispatcher.BeginInvoke(new Action(() => _transcriptWindow?.SetStatus(message))));

            _transcriptWindow?.SetStatus("Loading the live speech recognizer...");
            recognizer = await Task.Run(() => new WhisperLiveRecognizer(modelPath));

            _liveAudioQueue = Channel.CreateUnbounded<LiveAudioChunk>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            _liveTranscriptionAvailable = true;
            _liveTranscriptionTask = ProcessLiveAudioQueueAsync(
                _liveAudioQueue.Reader, recognizer, CancellationToken.None);
            recognizer = null; // The queue worker now owns and disposes the recognizer.

            _lastMicRecording = null;
            _lastRecording = Path.Combine(OutputFolder, $"system-audio-{DateTime.Now:yyyyMMdd-HHmmss}.wav");

            _loopback = new WasapiLoopbackCapture();
            _systemAudioBuffer = new AudioChunkBuffer(
                "Computer audio", _loopback.WaveFormat, TimeSpan.FromSeconds(3));
            _systemWriter = new WaveFileWriter(_lastRecording, _loopback.WaveFormat);

            _loopback.DataAvailable += (_, args) =>
            {
                if (_capturePaused) return;
                lock (_audioWriterLock)
                {
                    try { _systemWriter?.Write(args.Buffer, 0, args.BytesRecorded); } catch { }
                }
                QueueLiveChunks(_systemAudioBuffer?.Append(args.Buffer, args.BytesRecorded));
            };
            _loopback.RecordingStopped += (_, _) =>
            {
                lock (_audioWriterLock)
                {
                    try { _systemWriter?.Flush(); } catch { }
                }
                _systemCaptureStopped?.TrySetResult(true);
            };

            if (MicCheck.IsChecked == true)
            {
                try
                {
                    _lastMicRecording = Path.Combine(OutputFolder, $"microphone-{DateTime.Now:yyyyMMdd-HHmmss}.wav");
                    _microphone = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 100 };
                    _microphoneAudioBuffer = new AudioChunkBuffer(
                        "Microphone", _microphone.WaveFormat, TimeSpan.FromSeconds(3));
                    _micWriter = new WaveFileWriter(_lastMicRecording, _microphone.WaveFormat);

                    _microphone.DataAvailable += (_, args) =>
                    {
                        if (_capturePaused) return;
                        lock (_audioWriterLock)
                        {
                            try { _micWriter?.Write(args.Buffer, 0, args.BytesRecorded); } catch { }
                        }
                        QueueLiveChunks(_microphoneAudioBuffer?.Append(args.Buffer, args.BytesRecorded));
                    };
                    _microphone.RecordingStopped += (_, _) =>
                    {
                        lock (_audioWriterLock)
                        {
                            try { _micWriter?.Flush(); } catch { }
                        }
                        _microphoneCaptureStopped?.TrySetResult(true);
                    };
                }
                catch (Exception ex)
                {
                    _microphone?.Dispose();
                    _microphone = null;
                    _microphoneAudioBuffer = null;
                    _lastMicRecording = null;
                    CaptureStatus.Text = "Computer audio is available; microphone unavailable: " + ex.Message;
                }
            }

            _recording = true;
            _capturePaused = false;
            _loopback.StartRecording();
            _microphone?.StartRecording();

            RecordButton.Content = "Stop audio capture";
            _toolbar?.SetCaptureState(true, false);
            CaptureStatus.Text = "Recording computer audio" +
                (_microphone is null ? "." : " and microphone.") +
                " Live English captions refresh continuously while you speak.";
            _transcriptWindow?.SetStatus("LIVE — Whisper Small English is transcribing short audio windows. Supported GPU acceleration is selected automatically; CPU is the fallback.");
            _transcriptWindow?.UpdatePartialTranscript("Computer audio", "");
            if (_microphone is not null)
                _transcriptWindow?.UpdatePartialTranscript("Microphone", "");
        }
        catch (Exception ex)
        {
            recognizer?.Dispose();
            StopCapture();
            _recording = false;
            _capturePaused = false;
            RecordButton.Content = "Start audio capture";
            _toolbar?.SetCaptureState(false, false);
            CaptureStatus.Text = "Could not start live captions: " + ex.Message;
            _transcriptWindow?.SetStatus("START FAILED: " + ex.Message);
            _transcriptWindow?.Activate();
            System.Windows.MessageBox.Show(
                "DevAssist could not start audio capture.\n\n" + ex.Message,
                "Audio capture could not start",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            _isStartingCapture = false;
            RecordButton.IsEnabled = true;
        }
    }

    private async Task PauseCaptureAsync()
    {
        if (!_recording || _capturePaused || _isPausingCapture)
            return;

        _isPausingCapture = true;
        _capturePaused = true;
        _transcriptWindow?.SetStatus("Pausing microphone and computer-audio capture...");

        var systemStopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var microphoneStopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _systemCaptureStopped = systemStopped;
        _microphoneCaptureStopped = microphoneStopped;

        try
        {
            if (_loopback is not null)
                _loopback.StopRecording();
            else
                systemStopped.TrySetResult(true);

            if (_microphone is not null)
                _microphone.StopRecording();
            else
                microphoneStopped.TrySetResult(true);

            await Task.WhenAll(systemStopped.Task, microphoneStopped.Task)
                .WaitAsync(TimeSpan.FromSeconds(5));

            RecordButton.Content = "Resume audio capture";
            CaptureStatus.Text = "Audio capture paused. Press the toolbar button again to resume.";
            _transcriptWindow?.SetStatus("PAUSED — no microphone or computer audio is being captured.");
            _toolbar?.SetCaptureState(true, true);
        }
        catch (Exception ex)
        {
            CaptureStatus.Text = "Could not pause audio capture cleanly: " + ex.Message;
            _transcriptWindow?.SetStatus("Pause error: " + ex.Message);
        }
        finally
        {
            _systemCaptureStopped = null;
            _microphoneCaptureStopped = null;
            _isPausingCapture = false;
        }
    }

    private void ResumeCapture()
    {
        if (!_recording || !_capturePaused || _isPausingCapture)
            return;

        try
        {
            _capturePaused = false;

            // NAudio capture devices can be started again after their RecordingStopped
            // event has confirmed that the previous capture loop has ended.
            _loopback?.StartRecording();

            if (_microphone is not null)
            {
                try
                {
                    _microphone.StartRecording();
                }
                catch (Exception micError)
                {
                    _microphone.Dispose();
                    _microphone = null;
                    _microphoneAudioBuffer = null;
                    CaptureStatus.Text = "Computer audio resumed; microphone could not restart: " + micError.Message;
                }
            }

            RecordButton.Content = "Stop audio capture";
            if (_microphone is not null)
                CaptureStatus.Text = "Recording computer audio and microphone. Live captions are updating.";
            else if (string.IsNullOrWhiteSpace(CaptureStatus.Text) || !CaptureStatus.Text.Contains("microphone could not restart", StringComparison.OrdinalIgnoreCase))
                CaptureStatus.Text = "Recording computer audio. Live captions are updating.";

            _transcriptWindow?.SetStatus("LIVE — microphone and computer-audio capture resumed.");
            _toolbar?.SetCaptureState(true, false);
        }
        catch (Exception ex)
        {
            _capturePaused = true;
            try { _loopback?.StopRecording(); } catch { }
            CaptureStatus.Text = "Could not resume audio capture: " + ex.Message;
            _transcriptWindow?.SetStatus("Resume error: " + ex.Message);
            _toolbar?.SetCaptureState(true, true);
        }
    }

    private void QueueLiveChunks(IEnumerable<LiveAudioChunk>? chunks)
    {
        if (!_liveTranscriptionAvailable || chunks is null)
            return;

        var writer = _liveAudioQueue?.Writer;
        if (writer is null)
            return;

        foreach (var chunk in chunks)
            writer.TryWrite(chunk);
    }

    private void StopCapture()
    {
        if (!_recording && _liveAudioQueue is null)
            return;

        _recording = false;
        _capturePaused = false;

        try { _loopback?.StopRecording(); } catch { }
        try { _microphone?.StopRecording(); } catch { }

        // Push any remaining audio captured by the input buffers before closing the queue.
        QueueLiveChunks(_systemAudioBuffer?.Complete());
        QueueLiveChunks(_microphoneAudioBuffer?.Complete());

        _systemAudioBuffer = null;
        _microphoneAudioBuffer = null;
        _liveAudioQueue?.Writer.TryComplete();
        _liveAudioQueue = null;

        lock (_audioWriterLock)
        {
            try { _systemWriter?.Flush(); } catch { }
            try { _micWriter?.Flush(); } catch { }
            _systemWriter?.Dispose(); _systemWriter = null;
            _micWriter?.Dispose(); _micWriter = null;
        }

        _loopback?.Dispose(); _loopback = null;
        _microphone?.Dispose(); _microphone = null;

        RecordButton.Content = "Start audio capture";
        _toolbar?.SetCaptureState(false, false);
        CaptureStatus.Text = _lastRecording is null ? "Capture stopped." : $"Saved recording: {_lastRecording}";
        _transcriptWindow?.SetStatus("Recording stopped. Finalizing the last recognized words...");
    }

    private void OpenTranscriptWindow()
    {
        if (_transcriptWindow is null)
        {
            _transcriptWindow = new TranscriptWindow();
            _transcriptWindow.QuestionSubmitted += async question =>
                await AskTranscriptQuestionAsync(question);
            _transcriptWindow.SolveRequested += async () => await SolveTranscriptAsync();
            _transcriptWindow.Closed += (_, _) => _transcriptWindow = null;
            // Sit right under the floating toolbar and follow it when it moves.
            if (_toolbar is not null)
                _transcriptWindow.AttachTo(_toolbar);
            // While everything is hidden (Ctrl+B) it stays hidden and appears when un-hidden.
            if (!_overlayHidden)
                _transcriptWindow.Show();
        }
        else if (!_overlayHidden)
        {
            if (!_transcriptWindow.IsVisible)
                _transcriptWindow.Show();
            else
                _transcriptWindow.Activate();
        }
    }

    private async Task ProcessLiveAudioQueueAsync(
        ChannelReader<LiveAudioChunk> reader,
        WhisperLiveRecognizer recognizer,
        CancellationToken cancellationToken)
    {
        try
        {
            await Dispatcher.InvokeAsync(() =>
                _transcriptWindow?.SetStatus("Whisper Small English is ready. Captions update after each short audio window."));

            await foreach (var chunk in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // Transcribe each 3-second window. Whisper Small English Q5_1 is
                // selected for a stronger accuracy/speed balance than the lightweight streaming model.
                var update = await recognizer.ProcessAsync(chunk, cancellationToken).ConfigureAwait(false);

                await Dispatcher.InvokeAsync(() =>
                {
                    if (!string.IsNullOrWhiteSpace(update.FinalText))
                        _transcriptWindow?.AppendTranscript(update.Source, update.FinalText, update.VoiceId);

                    _transcriptWindow?.UpdatePartialTranscript(update.Source, update.PartialText);
                });
            }

            foreach (var final in recognizer.Finish())
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    _transcriptWindow?.AppendTranscript(final.Source, final.Text);
                    _transcriptWindow?.UpdatePartialTranscript(final.Source, "");
                });
            }

            await Dispatcher.InvokeAsync(() =>
                _transcriptWindow?.SetStatus("Recording stopped. All recognized speech has been added to the transcript."));
        }
        catch (OperationCanceledException)
        {
            await Dispatcher.InvokeAsync(() =>
                _transcriptWindow?.SetStatus("Live transcription was cancelled."));
        }
        catch (Exception ex)
        {
            await Dispatcher.InvokeAsync(() =>
                _transcriptWindow?.SetStatus("Live transcription error: " + ex.Message));
        }
        finally
        {
            _liveTranscriptionAvailable = false;
            recognizer.Dispose();
        }
    }

    private async Task AskTranscriptQuestionAsync(string question)
    {
        var transcriptWindow = _transcriptWindow;
        if (transcriptWindow is null)
            return;

        if (!_chatGpt.IsConnected)
        {
            transcriptWindow.SetAnswer("ChatGPT is not connected yet. Click \"Connect ChatGPT\" in the DevAssist window.");
            return;
        }

        var transcript = transcriptWindow.GetTranscriptText();
        if (string.IsNullOrWhiteSpace(transcript))
        {
            transcriptWindow.SetAnswer("No recognized speech is available yet. Start recording and wait for some words to appear.");
            return;
        }

        // Keep the latest transcript context to avoid sending an unbounded prompt.
        const int maxTranscriptCharacters = 30000;
        if (transcript.Length > maxTranscriptCharacters)
            transcript = transcript[^maxTranscriptCharacters..];

        var prompt = $"""
            You are helping the user understand an audio transcript captured with their permission.
            Answer the question using the transcript as your main source. Clearly distinguish what was
            actually said from your interpretation. If the transcript does not contain enough information,
            say so rather than inventing details. The transcript may contain speech-recognition mistakes.
            Write your answer in {OutputLanguage}. Any code must be in {CodeLanguage}.

            USER QUESTION:
            {question}

            CAPTURED TRANSCRIPT:
            {transcript}
            """;

        transcriptWindow.SetQuestionBusy(true);
        transcriptWindow.SetAnswer("Asking ChatGPT about the captured audio...");
        try
        {
            var answer = await _chatGpt.SendPromptAsync(prompt);
            transcriptWindow.SetAnswer(string.IsNullOrWhiteSpace(answer)
                ? "ChatGPT returned an empty answer."
                : answer);
        }
        catch (Exception ex)
        {
            transcriptWindow.SetAnswer("ChatGPT request failed: " + ex.Message);
        }
        finally
        {
            if (transcriptWindow.IsVisible)
                transcriptWindow.SetQuestionBusy(false);
        }
    }

    private bool _audioSolving;

    /// <summary>Analyzes the live audio transcript in the AI Response tab.</summary>
    private async Task SolveTranscriptAsync()
    {
        if (_audioSolving)
            return;

        var win = _transcriptWindow;
        if (win is null)
            return;

        win.ShowResponse();

        if (!_chatGpt.IsConnected)
        {
            win.SetAnswer("ChatGPT is not connected yet. Connect ChatGPT from the DevAssist settings window, then try again.");
            win.SetStatus("ChatGPT is not connected.");
            return;
        }

        var transcript = win.GetTranscriptText();
        if (string.IsNullOrWhiteSpace(transcript))
        {
            win.SetAnswer("No recognized audio transcript is available yet. Start audio capture and wait for speech to appear in the Transcripts tab.");
            win.SetStatus("No transcript available.");
            return;
        }

        const int maxTranscriptCharacters = 30000;
        if (transcript.Length > maxTranscriptCharacters)
            transcript = transcript[^maxTranscriptCharacters..];

        var prompt = $"""
            You are an AI assistant analyzing an audio transcript captured with the user's permission.

            Analyze the captured conversation and provide a useful, accurate response.
            - Identify the main topic and important points.
            - Answer questions that were actually asked in the conversation when possible.
            - Explain relevant concepts clearly.
            - Distinguish spoken content from your interpretation.
            - Do not invent details that are not present in the transcript.
            - Acknowledge unclear or possibly misrecognized speech.

            Write your response in {OutputLanguage}.
            Use {CodeLanguage} for code when necessary.

            CAPTURED AUDIO TRANSCRIPT:
            {transcript}
            """;

        _audioSolving = true;
        win.SetSolving(true);
        win.SetStatus("Analyzing captured audio...");
        win.SetAnswer("ChatGPT is analyzing the captured conversation...");

        try
        {
            var answer = await _chatGpt.SendPromptAsync(prompt);
            win.SetAnswer(string.IsNullOrWhiteSpace(answer)
                ? "ChatGPT returned an empty response."
                : answer);
            win.SetStatus("Audio analysis complete.");
        }
        catch (Exception ex)
        {
            win.SetAnswer("Audio analysis failed: " + ex.Message);
            win.SetStatus("Audio analysis failed: " + ex.Message);
        }
        finally
        {
            _audioSolving = false;
            if (win.IsVisible)
                win.SetSolving(false);
        }
    }

    private bool _solving;

    /// <summary>Opens the screenshot chat and asks ChatGPT to solve the captured images.</summary>
    private async Task SolveAsync()
    {
        if (_solving) return;

        var screenshots = _screenshots.Select(s => s.Path).Where(File.Exists).ToList();
        OpenScreenshotResponseWindow();
        var win = _screenshotResponseWindow;
        if (win is null) return;

        win.SetScreenshots(screenshots);
        win.ShowResponse();

        if (screenshots.Count == 0)
        {
            win.SetStatus("No screenshot captured yet");
            win.AddSystemMessage("Take a screenshot with Ctrl+H. The captured problem will appear here, then select Solve screenshot.");
            return;
        }

        if (!_chatGpt.IsConnected)
        {
            win.SetStatus("ChatGPT is not connected");
            win.AddSystemMessage("Connect ChatGPT from the DevAssist settings window, then return here and try again.");
            return;
        }

        var imageKey = string.Join("|", screenshots);
        if (!string.Equals(imageKey, _screenshotChatImageKey, StringComparison.Ordinal))
        {
            _screenshotChatHistory.Clear();
            win.ClearChat();
            _screenshotChatImageKey = imageKey;
        }

        await SendScreenshotChatAsync(
            "Please solve the problem shown in the captured screenshot(s). Show the important steps and clearly state the final answer.",
            isInitialSolve: true);
    }

    private async Task SendScreenshotChatAsync(string message, bool isInitialSolve)
    {
        if (_solving) return;

        var win = _screenshotResponseWindow;
        if (win is null) return;

        var screenshots = _screenshots.Select(s => s.Path).Where(File.Exists).ToList();
        if (screenshots.Count == 0)
        {
            win.SetStatus("No screenshot available");
            win.AddSystemMessage("Capture a screenshot with Ctrl+H before asking a screenshot-related question.");
            return;
        }

        if (!_chatGpt.IsConnected)
        {
            win.SetStatus("ChatGPT is not connected");
            win.AddSystemMessage("Connect ChatGPT from the DevAssist settings window first.");
            return;
        }

        var imageKey = string.Join("|", screenshots);
        if (!string.Equals(imageKey, _screenshotChatImageKey, StringComparison.Ordinal))
        {
            _screenshotChatHistory.Clear();
            win.ClearChat();
            win.SetScreenshots(screenshots);
            _screenshotChatImageKey = imageKey;
            isInitialSolve = true;
        }

        string apiMessage;
        if (isInitialSolve)
        {
            apiMessage = $"""
                You are an accurate, step-by-step problem-solving assistant. Analyze only the attached screenshot image or images.
                Identify what the screenshot is asking before solving. Do not use or assume any audio transcript or hidden context.
                For math: show the key working, explain where each value comes from, and clearly state the final answer.
                For coding: explain the approach, provide complete working code in the configured language, and include time and space complexity when relevant.
                For multiple-choice questions: select the answer and briefly justify it. If text is unreadable or information is missing, say exactly what cannot be read instead of guessing.
                Write the response in {OutputLanguage}. Use {CodeLanguage} for code.

                USER REQUEST:
                {message}
                """;
        }
        else
        {
            apiMessage = $"""
                Continue the existing conversation about the screenshot(s) attached to the first user message.
                Keep using the earlier screenshot context. Do not assume any audio transcript or unrelated hidden context.
                Write the response in {OutputLanguage}. Use {CodeLanguage} for code.

                USER FOLLOW-UP:
                {message}
                """;
        }

        _solving = true;
        _screenshotChatHistory.Add(new ChatGptConnection.ConversationMessage("user", apiMessage));
        win.AddUserMessage(message);
        win.BeginAssistantMessage();
        win.SetBusy(true);
        win.SetStatus("ChatGPT is responding...");

        try
        {
            var answer = await _chatGpt.SendConversationAsync(
                _screenshotChatHistory,
                screenshots,
                onTextDelta: delta => win.AppendAssistantMessage(delta));

            if (string.IsNullOrWhiteSpace(answer))
            {
                answer = "ChatGPT returned an empty response. Try rephrasing your question or capturing a clearer screenshot.";
                win.AppendAssistantMessage(answer);
            }

            win.FinishAssistantMessage();
            _screenshotChatHistory.Add(new ChatGptConnection.ConversationMessage("assistant", answer));

            // Keep the conversation bounded. The image is reattached to the first
            // user message in each request, so older message pairs can be discarded.
            while (_screenshotChatHistory.Count > 24)
                _screenshotChatHistory.RemoveRange(0, 2);

            win.SetStatus("Connected • response ready");
        }
        catch (Exception ex)
        {
            win.FinishAssistantMessage();
            win.AddSystemMessage("ChatGPT request failed: " + ex.Message);
            win.SetStatus("ChatGPT request failed");
        }
        finally
        {
            _solving = false;
            win.SetBusy(false);
        }
    }

    private void OpenScreenshotResponseWindow()
    {
        if (_screenshotResponseWindow is null)
        {
            _screenshotResponseWindow = new ScreenshotResponseWindow();
            _screenshotResponseWindow.SolveRequested += async () => await SolveAsync();
            _screenshotResponseWindow.MessageSubmitted += message =>
                _ = SendScreenshotChatAsync(message, isInitialSolve: false);
            _screenshotResponseWindow.Closed += (_, _) =>
            {
                _screenshotResponseWindow = null;
                _solving = false;
            };
            if (_toolbar is not null)
                _screenshotResponseWindow.AttachTo(_toolbar);
            // The screenshot chat is never hidden by Ctrl+B; only its X button closes it.
            _screenshotResponseWindow.Show();
        }
        else
        {
            if (!_screenshotResponseWindow.IsVisible)
                _screenshotResponseWindow.Show();
            else
                _screenshotResponseWindow.Activate();
        }
    }

    private ScreenshotThumbWindow? _thumbWindow;

    private void ShowScreenshotThumbnail(ScreenshotEntry entry)
    {
        // While the app is hidden (Show/Hide) stay invisible, so nothing pops up on screen.
        if (_toolbar is null || !_toolbar.IsVisible) return;
        _thumbWindow ??= new ScreenshotThumbWindow();
        _thumbWindow.AddThumbnail(entry.Preview, _toolbar, entry);
    }

    private void Screenshot_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var bounds = System.Windows.Forms.SystemInformation.VirtualScreen;
            if (bounds.Width <= 0 || bounds.Height <= 0)
                throw new InvalidOperationException("Windows did not report a valid display area.");

            using var bitmap = new Bitmap(bounds.Width, bounds.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(
                    bounds.Left, bounds.Top, 0, 0, bounds.Size,
                    CopyPixelOperation.SourceCopy);
            }

            var outputFolder = OutputFolder;
            Directory.CreateDirectory(outputFolder);
            var path = Path.Combine(outputFolder, $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.png");
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                bitmap.Save(output, ImageFormat.Png);
                output.Flush();
            }

            var entry = new ScreenshotEntry(path);
            _screenshots.Add(entry);

            // Keep at most 5 screenshots; the oldest one drops off when a 6th is taken.
            while (_screenshots.Count > ScreenshotThumbWindow.MaxThumbnails)
            {
                var oldest = _screenshots[0];
                _screenshots.RemoveAt(0);
                try { if (File.Exists(oldest.Path)) File.Delete(oldest.Path); } catch { }
            }

            ShowScreenshotThumbnail(entry);
            ScreenshotCount.Text = $"  •  {_screenshots.Count} captured";
            QueueEmpty.Visibility = Visibility.Collapsed;
            CaptureStatus.Text = $"Screenshot saved successfully: {path}";
        }
        catch (Exception ex) { CaptureStatus.Text = "Screenshot failed: " + ex.Message; }
    }

    private void Transcribe_Click(object sender, RoutedEventArgs e)
    {
        if (_recording)
            _transcriptWindow?.Activate();
        else if (_liveTranscriptionTask is { IsCompleted: false })
            _transcriptWindow?.SetStatus("Finishing the queued live caption segments...");
        else
            CaptureStatus.Text = "Live captions are generated automatically while Start Interview is recording.";
    }

    private async void Ask_Click(object sender, RoutedEventArgs e)
    {
        var question = QuestionBox.Text.Trim();
        if (question.Length == 0) return;

        if (!_chatGpt.IsConnected)
        {
            ChatStatus.Text = "Click Connect ChatGPT first, or use Open ChatGPT for a manual handoff.";
            return;
        }

        ChatStatus.Text = "Sending request through your ChatGPT plan...";
        try
        {
            var screenshots = _screenshots.Select(s => s.Path).Where(File.Exists).ToList();
            var answer = await _chatGpt.SendPromptAsync(
                $"You are helping analyze gameplay and code-related questions. Explain clearly and give practical, safe suggestions.\nWrite your answer in {OutputLanguage}. Any code must be in {CodeLanguage}.\n\n{question}",
                screenshots);
            AnswerBox.Text = answer;
            ChatStatus.Text = "Response received through ChatGPT.";
        }
        catch (Exception ex)
        {
            ChatStatus.Text = "ChatGPT request failed: " + ex.Message;
        }
    }

    private async void ConnectChatGPT_Click(object sender, RoutedEventArgs e)
    {
        ChatStatus.Text = "Opening secure ChatGPT sign-in...";
        try
        {
            await _chatGpt.ConnectAsync();
            ChatStatus.Text = _chatGpt.Status;
            System.Windows.MessageBox.Show("ChatGPT is connected. Your app can now use the ChatGPT-plan permission you approved.",
                "ChatGPT connected", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ChatStatus.Text = "ChatGPT connection failed: " + ex.Message;
        }
    }

    private void ManualChatGPT_Click(object sender, RoutedEventArgs e)
    {
        var question = QuestionBox.Text.Trim();
        if (question.Length == 0)
        {
            ChatStatus.Text = "Enter a question first.";
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(question);
            Process.Start(new ProcessStartInfo("https://chatgpt.com/") { UseShellExecute = true });
            ChatStatus.Text = "Question copied. Paste it into ChatGPT, then paste the answer back here.";
        }
        catch (Exception ex)
        {
            ChatStatus.Text = "Could not open ChatGPT: " + ex.Message;
        }
    }

    /// <summary>
    /// Starts the app without ever showing this (old control panel) window: it only creates the native
    /// handle needed for the global hotkeys and then opens the toolbar, which is now the main interface.
    /// </summary>
    public void StartToolbarOnly()
    {
        new WindowInteropHelper(this).EnsureHandle();
        ShowToolbar_Click(this, new RoutedEventArgs());
    }

    private void ShowToolbar_Click(object sender, RoutedEventArgs e)
    {
        if (_toolbar is null || !_toolbar.IsVisible)
        {
            _toolbar = new ToolbarWindow(this);
            _toolbar.Show();
            _toolbar.SetCaptureState(_recording, _capturePaused);
        }
        else _toolbar.Activate();
    }


    public async void ToggleCaptureFromToolbar()
    {
        if (_isStartingCapture)
            return;

        if (!_recording)
        {
            Record_Click(this, new RoutedEventArgs());
            return;
        }

        if (_capturePaused)
            ResumeCapture();
        else
            await PauseCaptureAsync();
    }

    public void StopCaptureFromToolbar()
    {
        if (_isStartingCapture) return;
        StopCapture();
    }

    public void CaptureScreenshotFromToolbar() => Screenshot_Click(this, new RoutedEventArgs());
    public void ProcessQuestionFromToolbar() => _ = SolveAsync();

    /// <summary>Show/Hide (Ctrl+B): hides or restores the main window, the toolbar and the transcript panel together.</summary>
    public void ToggleMainWindowFromToolbar()
    {
        if (!_overlayHidden)
        {
            _mainWasVisible = IsVisible && WindowState != WindowState.Minimized;
            _overlayHidden = true;
            _transcriptWindow?.Hide();
            // (the screenshot chat window is deliberately left alone)
            _toolbar?.Hide();
            _thumbWindow?.HideNow();
            Hide();
        }
        else
        {
            _overlayHidden = false;
            _toolbar?.Show();
            _transcriptWindow?.Show();
            _thumbWindow?.RestoreIfAny();
            if (_mainWasVisible)
            {
                Show();
                WindowState = WindowState.Normal;
            }
        }
    }

    public void OpenSettingsFromToolbar() => Settings_Click(this, new RoutedEventArgs());



    private void CompactToolbar_Click(object sender, RoutedEventArgs e)
    {
        ExpandedToolbar.Visibility = Visibility.Collapsed;
        CompactToolbar.Visibility = Visibility.Visible;
    }

    private void ExpandToolbar_Click(object sender, RoutedEventArgs e)
    {
        CompactToolbar.Visibility = Visibility.Collapsed;
        ExpandedToolbar.Visibility = Visibility.Visible;
    }

    private void DeleteScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton b && b.DataContext is ScreenshotEntry entry)
        {
            _screenshots.Remove(entry);
            _thumbWindow?.Remove(entry);
            try { if (File.Exists(entry.Path)) File.Delete(entry.Path); } catch { }
            ScreenshotCount.Text = $"  •  {_screenshots.Count} captured";
            QueueEmpty.Visibility = _screenshots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LanguageBox?.SelectedItem is ComboBoxItem item)
        {
            Title = "DevAssist — " + (item.Content?.ToString() ?? "Python");
            SaveSettings();
        }
    }

    // ---- Settings (language choices are remembered between runs) ----
    private string _outputLanguage = "English";
    private SettingsWindow? _settingsWindow;
    private DateTime _settingsClosedAt = DateTime.MinValue;
    private bool _settingsLoaded; // stops the startup selection change from overwriting the saved file

    private static string SettingsFile
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InterviewCoder");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }
    }

    public string OutputLanguage
    {
        get => _outputLanguage;
        set { _outputLanguage = string.IsNullOrWhiteSpace(value) ? "English" : value; SaveSettings(); }
    }

    public string CodeLanguage
    {
        get => (LanguageBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Python";
        set
        {
            foreach (var item in LanguageBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
                {
                    LanguageBox.SelectedItem = item; // fires Language_Changed, which saves
                    return;
                }
            }
        }
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFile)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(SettingsFile));
            if (doc.RootElement.TryGetProperty("outputLanguage", out var o) && o.GetString() is { Length: > 0 } outLang)
                _outputLanguage = outLang;
            if (doc.RootElement.TryGetProperty("codeLanguage", out var c) && c.GetString() is { Length: > 0 } codeLang)
                CodeLanguage = codeLang;
        }
        catch { /* a bad settings file just means defaults */ }
        finally { _settingsLoaded = true; }
    }

    private void SaveSettings()
    {
        if (!_settingsLoaded) return;
        try
        {
            File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new { outputLanguage = _outputLanguage, codeLanguage = CodeLanguage }));
        }
        catch { }
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        // Clicking the gear while the panel is open: the panel closes itself when it loses focus,
        // so treat a click right after that as "toggle off" instead of re-opening it.
        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Close();
            return;
        }
        if ((DateTime.UtcNow - _settingsClosedAt).TotalMilliseconds < 300) return;

        var anchor = _toolbar?.GetSettingsAnchor();
        _settingsWindow = new SettingsWindow(this, anchor);
        _settingsWindow.Closed += (_, _) =>
        {
            _settingsWindow = null;
            _settingsClosedAt = DateTime.UtcNow;
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    public sealed class ScreenshotEntry
    {
        public string Path { get; }
        public string FileName => System.IO.Path.GetFileName(Path);
        public string CapturedAt { get; }
        public BitmapImage Preview { get; }

        public ScreenshotEntry(string path)
        {
            Path = path;
            CapturedAt = DateTime.Now.ToString("MMM d, yyyy  h:mm:ss tt");

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 360;
            image.UriSource = new Uri(path, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            Preview = image;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (_hotkeyRegistered) UnregisterHotKey(handle, ScreenshotHotkeyId);
        if (_showHideHotkeyRegistered) UnregisterHotKey(handle, ShowHideHotkeyId);
        foreach (var id in _extraHotkeys) UnregisterHotKey(handle, id);
        _windowSource?.RemoveHook(WindowMessageHook);
        if (_recording) StopCapture();
        _thumbWindow?.Close();
        _toolbar?.Close();
        base.OnClosed(e);
    }
}
