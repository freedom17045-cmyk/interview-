using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using MediaBrush = System.Windows.Media.SolidColorBrush;
using MediaColor = System.Windows.Media.Color;

namespace DevAssist.Native;

/// <summary>
/// Translucent "AI Transcripts" overlay that sits directly under the floating toolbar.
/// Computer-audio speech appears as gold bubbles on the right, microphone speech as grey bubbles on the left.
/// </summary>
public partial class TranscriptWindow : Window
{
    private const string DefaultAnswer =
        "Press Ctrl+H to screenshot a problem (up to 5), then press Ctrl+Enter and ChatGPT will solve it here. " +
        "You can also use the search icon to ask about the captured speech.";

    // Segmented tabs: the active one is solid gold with dark text, the idle one is transparent.
    private static readonly MediaBrush TabActiveFill = new(MediaColor.FromRgb(0xE8, 0xC5, 0x47));
    private static readonly MediaBrush TabActiveEdge = new(MediaColor.FromRgb(0xE8, 0xC5, 0x47));
    private static readonly MediaBrush TabIdleFill = new(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF));
    private static readonly MediaBrush TabIdleEdge = new(MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF));
    private static readonly MediaBrush TabActiveText = new(MediaColor.FromRgb(0x1B, 0x16, 0x06));
    private static readonly MediaBrush TabIdleText = new(MediaColor.FromRgb(0xC4, 0xC4, 0xCA));
    private static readonly MediaBrush StatusNormal = new(MediaColor.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
    private static readonly MediaBrush StatusError = new(MediaColor.FromRgb(0xFF, 0x8A, 0x80));

    private readonly Dictionary<string, System.Windows.Controls.TextBlock> _partialText = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, System.Windows.Controls.Border> _partialBubble = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Source, string Text)> _finalTranscript = new();
    private Window? _anchor;

    // The bubble currently being "filled" by one speaker. A different speaker, a sentence end,
    // a long pause or a very long bubble starts a new bubble.
    private string? _lastSource;
    private System.Windows.Controls.Border? _lastBubble;
    private System.Windows.Controls.TextBlock? _lastLabel;
    private DateTime _lastAppendAt;
    private static readonly TimeSpan MergeWindow = TimeSpan.FromSeconds(6);
    private const int MaxBubbleChars = 240;


    public event Action<string>? QuestionSubmitted;

    /// <summary>Raised when the Solve pill is clicked (same as pressing Ctrl+Enter).</summary>
    public event Action? SolveRequested;

    public TranscriptWindow()
    {
        InitializeComponent();
        CaptureExclusion.Attach(this);
        // Soft fade-in whenever the panel opens.
        Loaded += (_, _) => BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        LiveDot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(800))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever
        });
        AnswerText.Text = DefaultAnswer;
        SelectTab(true);
    }

    // ---- Positioning: stay right under the toolbar and follow it when it moves ----

    public void AttachTo(Window anchor)
    {
        if (_anchor is not null)
        {
            _anchor.LocationChanged -= Reposition;
            _anchor.SizeChanged -= Reposition;
        }

        _anchor = anchor;
        anchor.LocationChanged += Reposition;
        anchor.SizeChanged += Reposition;
        Reposition(null, EventArgs.Empty);
    }

    private void Reposition(object? sender, EventArgs e)
    {
        if (_anchor is null) return;

        var screenWidth = SystemParameters.PrimaryScreenWidth;
        Width = Math.Min(900, Math.Max(480, screenWidth - 20));

        var anchorWidth = _anchor.ActualWidth > 0 ? _anchor.ActualWidth : Width;
        var anchorHeight = _anchor.ActualHeight > 0 ? _anchor.ActualHeight : 52;

        // Centre under the toolbar, but keep the panel on screen.
        var left = _anchor.Left + anchorWidth / 2 - Width / 2;
        Left = Math.Max(0, Math.Min(left, screenWidth - Width));
        // The panel has a 6px transparent margin, so overlap the toolbar's own margin slightly.
        Top = _anchor.Top + anchorHeight - 4;

        // Tall panel like the reference, but never taller than the space left on screen.
        var workArea = SystemParameters.WorkArea;
        Height = Math.Max(300, Math.Min(720, workArea.Bottom - Top - 8));
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_anchor is not null)
        {
            _anchor.LocationChanged -= Reposition;
            _anchor.SizeChanged -= Reposition;
            _anchor = null;
        }
        base.OnClosed(e);
    }

    // ---- Tabs ----

    private void SelectTab(bool transcripts)
    {
        TranscriptsView.Visibility = transcripts ? Visibility.Visible : Visibility.Collapsed;
        ResponseView.Visibility = transcripts ? Visibility.Collapsed : Visibility.Visible;
        ResponseTab.Background = transcripts ? TabIdleFill : TabActiveFill;
        ResponseTab.BorderBrush = transcripts ? TabIdleEdge : TabActiveEdge;
        TranscriptsTab.Background = transcripts ? TabActiveFill : TabIdleFill;
        TranscriptsTab.BorderBrush = transcripts ? TabActiveEdge : TabIdleEdge;
        ResponseTab.Foreground = transcripts ? TabIdleText : TabActiveText;
        TranscriptsTab.Foreground = transcripts ? TabActiveText : TabIdleText;
        TitleText.Text = transcripts ? "AI Transcripts" : "AI Response";

        // Gentle cross-fade instead of an instant swap.
        (transcripts ? TranscriptsView : ResponseView).BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
    }

    private void ResponseTab_Click(object sender, RoutedEventArgs e) => SelectTab(false);
    private void TranscriptsTab_Click(object sender, RoutedEventArgs e) => SelectTab(true);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Header_Drag(object sender, MouseButtonEventArgs e)
    {
        // Allow nudging the panel; it snaps back under the toolbar the next time the toolbar moves.
        if (e.LeftButton != MouseButtonState.Pressed) return;

        // Don't start a drag when the click landed on a button (tabs, close, search).
        var current = e.OriginalSource as DependencyObject;
        while (current is not null && current != sender)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase) return;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }

        try { DragMove(); }
        catch (InvalidOperationException) { }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers == ModifierKeys.Alt && key == Key.D1) { SelectTab(false); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && key == Key.D2) { SelectTab(true); e.Handled = true; }
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && (key == Key.Up || key == Key.Down))
        {
            var scroll = TranscriptsView.Visibility == Visibility.Visible ? TranscriptScroll : ResponseScroll;
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + (key == Key.Up ? -80 : 80));
            e.Handled = true;
        }
    }

    // ---- Ask ChatGPT about the transcript (search icon toggles the bar) ----

    private void Search_Click(object sender, RoutedEventArgs e)
    {
        AskBar.Visibility = AskBar.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (AskBar.Visibility == Visibility.Visible)
        {
            Activate();
            QuestionBox.Focus();
        }
    }

    private void Ask_Click(object sender, RoutedEventArgs e) => SubmitQuestion();

    private void QuestionBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            SubmitQuestion();
            e.Handled = true;
        }
    }

    private void SubmitQuestion()
    {
        var question = QuestionBox.Text.Trim();
        SelectTab(false);

        if (string.IsNullOrWhiteSpace(question))
        {
            SetAnswer("Type a question first.");
            return;
        }

        if (QuestionSubmitted is null)
        {
            SetAnswer("The ChatGPT question handler is not available.");
            return;
        }

        QuestionSubmitted.Invoke(question);
    }

    // ---- Public API used by MainWindow ----

    public void SetStatus(string message)
    {
        StatusText.Text = message;
        StatusText.ToolTip = message;
        StatusText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        var isError = message.Contains("FAILED", StringComparison.OrdinalIgnoreCase)
                      || message.Contains("error", StringComparison.OrdinalIgnoreCase);
        StatusText.Foreground = isError ? StatusError : StatusNormal;
        LiveDot.Visibility = message.StartsWith("LIVE", StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SetAnswer(string message) => AnswerText.Text = message;

    /// <summary>Switches to the AI Response tab (used when Ctrl+Enter is pressed).</summary>
    public void ShowResponse() => SelectTab(false);

    private void Solve_Click(object sender, RoutedEventArgs e) => SolveRequested?.Invoke();

    /// <summary>Shows "Solving..." on the Solve pill with a gentle pulse while ChatGPT works.</summary>
    public void SetSolving(bool busy)
    {
        SolveLabel.Text = busy ? "Solving..." : "Solve";
        SolveButton.IsEnabled = !busy;
        if (busy)
        {
            SolveButton.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.55, TimeSpan.FromMilliseconds(650))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            });
        }
        else
        {
            SolveButton.BeginAnimation(OpacityProperty, null);
            SolveButton.Opacity = 1;
        }
    }

    public void SetQuestionBusy(bool busy)
    {
        AskButton.IsEnabled = !busy;
        QuestionBox.IsEnabled = !busy;
        AskButton.Content = busy ? "Asking..." : "Ask ChatGPT";
    }

    public string GetTranscriptText()
    {
        var builder = new StringBuilder();

        foreach (var item in _finalTranscript)
            builder.AppendLine($"{item.Source}: {item.Text}");

        foreach (var item in _partialText)
        {
            var partial = item.Value.Text;
            if (!string.IsNullOrWhiteSpace(partial))
                builder.AppendLine($"{item.Key} (provisional): {partial}");
        }

        return builder.ToString().Trim();
    }

    public void ClearTranscript()
    {
        Entries.Children.Clear();
        LiveEntries.Children.Clear();
        _partialText.Clear();
        _partialBubble.Clear();
        _finalTranscript.Clear();
        _lastSource = null;
        _lastBubble = null;
        _lastLabel = null;
        EmptyHint.Visibility = Visibility.Visible;
        SetAnswer(DefaultAnswer);
        SelectTab(true);
    }

    public void AppendTranscript(string source, string text, int voiceId = 0)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        // Only follow the new sentence if the reader is already at the latest ones (not scrolled up reading).
        var follow = IsNearBottom();

        var clean = text.Trim();
        _finalTranscript.Add((voiceId > 0 ? $"{source} (voice {voiceId + 1})" : source, clean));

        // One "speaker key" per person: a new voice (or the other audio source) starts a new bubble.
        var speakerKey = $"{source}#{voiceId}";

        var now = DateTime.UtcNow;
        bool canContinue =
            _lastLabel is not null && _lastBubble is not null &&
            string.Equals(_lastSource, speakerKey, StringComparison.OrdinalIgnoreCase) &&
            Entries.Children.Count > 0 && ReferenceEquals(Entries.Children[^1], _lastBubble) &&
            now - _lastAppendAt < MergeWindow &&
            !EndsSentence(_lastLabel.Text) &&
            _lastLabel.Text.Length + clean.Length < MaxBubbleChars;

        if (canContinue)
        {
            // Same person is still talking: keep growing their bubble.
            AnimateWords(_lastLabel!, " " + clean, append: true);
        }
        else
        {
            // New speaker (or the previous one finished a sentence / paused): start a new bubble.
            var bubble = CreateBubble(source, out var label, voiceId);
            AnimateWords(label, clean);
            Entries.Children.Add(bubble);
            _lastBubble = bubble;
            _lastLabel = label;
        }

        _lastSource = speakerKey;
        _lastAppendAt = now;
        EmptyHint.Visibility = Visibility.Collapsed;
        if (follow)
        {
            TranscriptScroll.UpdateLayout();
            TranscriptScroll.ScrollToBottom();
            TranscriptScroll.UpdateLayout();
        }
    }

    /// <summary>Only follow new text when the reader is at the bottom.</summary>
    private bool IsNearBottom()
    {
        return TranscriptScroll.ScrollableHeight - TranscriptScroll.VerticalOffset <= 1.0;
    }

    private static bool EndsSentence(string text)
    {
        var t = text.TrimEnd();
        return t.Length > 0 && (t[^1] == '.' || t[^1] == '?' || t[^1] == '!');
    }

    public void UpdatePartialTranscript(string source, string partialText)
    {
        var follow = IsNearBottom();
        if (!_partialText.TryGetValue(source, out var label))
        {
            var bubble = CreateBubble(source, out label);
            bubble.Opacity = 0.75;
            bubble.Visibility = Visibility.Collapsed;
            LiveEntries.Children.Add(bubble);
            _partialText[source] = label;
            _partialBubble[source] = bubble;
        }

        var next = string.IsNullOrWhiteSpace(partialText) ? "" : partialText.Trim();
        _partialBubble[source].Visibility = next.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (string.Equals(label.Text, next, StringComparison.Ordinal))
            return;

        AnimateWords(label, next);
        if (next.Length > 0)
        {
            EmptyHint.Visibility = Visibility.Collapsed;
            if (follow)
            {
                TranscriptScroll.UpdateLayout();
                TranscriptScroll.ScrollToBottom();
                TranscriptScroll.UpdateLayout();
            }
        }
    }

    // Keep the complete text in layout immediately, and reveal each new word in sequence.
    private static void AnimateWords(System.Windows.Controls.TextBlock label, string text, bool append = false)
    {
        if (!append) label.Inlines.Clear();
        var color = ((MediaBrush)label.Foreground).Color;
        int wordIndex = 0;
        foreach (System.Text.RegularExpressions.Match match in
            System.Text.RegularExpressions.Regex.Matches(text, @"\s+|\S+"))
        {
            var run = new System.Windows.Documents.Run(match.Value);
            label.Inlines.Add(run);
            if (string.IsNullOrWhiteSpace(match.Value)) continue;

            var delay = TimeSpan.FromMilliseconds(wordIndex++ * 45);
            var duration = TimeSpan.FromMilliseconds(180);
            var brush = new MediaBrush(color) { Opacity = 0 };
            run.Foreground = brush;
            var transform = new System.Windows.Media.TranslateTransform(0, 4);
            run.TextEffects = new System.Windows.Media.TextEffectCollection
            {
                new System.Windows.Media.TextEffect
                {
                    Transform = transform,
                    PositionStart = 0,
                    PositionCount = int.MaxValue
                }
            };
            brush.BeginAnimation(MediaBrush.OpacityProperty,
                new DoubleAnimation(0, 1, duration)
                {
                    BeginTime = delay,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            transform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
                new DoubleAnimation(4, 0, duration)
                {
                    BeginTime = delay,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }
    }

    /// <summary>Microphone = grey bubble on the left; computer audio = gold bubble on the right.</summary>
    private System.Windows.Controls.Border CreateBubble(string source, out System.Windows.Controls.TextBlock label, int voiceId = 0)
    {
        // Left + light box: the microphone, and any NEW voice heard in the computer audio.
        // Right + gold box: the first voice heard in the computer audio.
        var fromMicrophone = string.Equals(source, "Microphone", StringComparison.OrdinalIgnoreCase) || voiceId > 0;
        var gold = !fromMicrophone;   // first computer voice = gold card, everything else = dark card

        var caption = new System.Windows.Controls.TextBlock
        {
            Text = string.Equals(source, "Microphone", StringComparison.OrdinalIgnoreCase) ? "You"
                 : voiceId > 0 ? $"Voice {voiceId + 1}" : "Computer",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 2),
            Foreground = gold ? new MediaBrush(MediaColor.FromArgb(0xB0, 0x1B, 0x16, 0x06))
                              : new MediaBrush(MediaColor.FromRgb(0x9A, 0x9A, 0xA3))
        };

        label = new System.Windows.Controls.TextBlock
        {
            Foreground = gold ? new MediaBrush(MediaColor.FromRgb(0x1B, 0x16, 0x06))
                              : new MediaBrush(MediaColor.FromRgb(0xF2, 0xF2, 0xF4)),
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap
        };

        var stack = new System.Windows.Controls.StackPanel();
        stack.Children.Add(caption);
        stack.Children.Add(label);

        var bubble = new System.Windows.Controls.Border
        {
            Style = (Style)FindResource(fromMicrophone ? "MicBubble" : "AudioBubble"),
            Child = stack
        };

        // New bubbles fade in and glide up a few pixels instead of popping in.
        var slide = new System.Windows.Media.TranslateTransform(0, 10);
        bubble.RenderTransform = slide;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        bubble.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        return bubble;
    }
}
