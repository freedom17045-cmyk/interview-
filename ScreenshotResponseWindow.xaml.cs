using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using RichTextBox = System.Windows.Controls.RichTextBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using TextBox = System.Windows.Controls.TextBox;

namespace DevAssist.Native;

/// <summary>A screenshot-aware ChatGPT conversation workspace.</summary>
public partial class ScreenshotResponseWindow : Window
{
    // ---- Palette (kept in one place so the look is easy to tweak) ----
    private static readonly Brush TextPrimary    = Rgb("#FFEDEBE4");
    private static readonly Brush TextUser       = Rgb("#FFF8F4DE");
    private static readonly Brush Accent         = Rgb("#FFE8C83F");
    private static readonly Brush AccentRule     = Rgb("#66E8C83F");
    private static readonly Brush UserBg         = Rgb("#D92A2511");
    private static readonly Brush UserBorder     = Rgb("#FF51471F");
    private static readonly Brush NoticeBg       = Rgb("#D92A1B17");
    private static readonly Brush NoticeBorder   = Rgb("#FF5C3A31");
    private static readonly Brush NoticeText     = Rgb("#FFE9B8A3");
    private static readonly Brush ThumbBg        = Rgb("#991A1C20");
    private static readonly Brush ThumbBorder    = Rgb("#FF2E3137");
    private static readonly Brush SelectionTint  = Rgb("#66E8C83F");
    private static readonly Brush StatusOk       = Rgb("#FF75C99B");
    private static readonly Brush StatusError    = Rgb("#FFEB7067");
    private static readonly Brush StatusBusy     = Rgb("#FFE8C83F");

    private Window? _anchor;
    private bool _busy;
    private AssistantMessage? _active;
    private readonly DispatcherTimer _renderTimer;

    /// <summary>One streamed ChatGPT reply: the raw Markdown text plus the box it is drawn in.</summary>
    private sealed class AssistantMessage
    {
        public StringBuilder Raw { get; } = new();
        public required RichTextBox Box { get; init; }
    }

    public event Action? SolveRequested;
    public event Action<string>? MessageSubmitted;

    public ScreenshotResponseWindow()
    {
        InitializeComponent();
        CaptureExclusion.Attach(this);
        ApplyGlassLevel();
        PreviewKeyDown += Window_PreviewKeyDown;

        // The window only goes away through the X button: it can't be minimised (Win+D, Win+M...)
        // and it can't be dragged off the screen.
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; };
        LocationChanged += (_, _) => KeepOnScreen();
        SizeChanged += (_, _) => KeepOnScreen();

        // Re-render the streaming reply a few times a second instead of on every token.
        _renderTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(70) };
        _renderTimer.Tick += (_, _) => { _renderTimer.Stop(); RenderActive(); };
        Loaded += (_, _) =>
        {
            BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
            PositionNearAnchor();
            MessageInput.Focus();
        };
    }

    // ---- See-through window ----
    // The window is a transparent layered window (like the toolbar and transcript windows), so the
    // desktop shows through completely, with no blur. _glass is how strongly the panels are tinted
    // dark: 0 = clear glass, 0.95 = nearly solid. Ctrl+Up / Ctrl+Down change it.
    private double _glass = 0.55;

    private void ApplyGlassLevel()
    {
        // Never fully 0: a layered window ignores mouse clicks on pixels with alpha 0, so keep a
        // tint that is invisible but still catches clicks.
        static byte Alpha(double v) => (byte)Math.Clamp((int)Math.Round(v * 255), 6, 255);
        static SolidColorBrush Tint(byte a)
        {
            var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, 0x07, 0x08, 0x0A));
            brush.Freeze();
            return brush;
        }
        Resources["PanelBrush"] = Tint(Alpha(_glass));
        Resources["FrameBrush"] = Tint(Alpha(_glass * 0.7));
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.Up) _glass = Math.Min(0.95, Math.Round(_glass + 0.05, 2));
        else if (e.Key == Key.Down) _glass = Math.Max(0, Math.Round(_glass - 0.05, 2));
        else return;
        ApplyGlassLevel();
        e.Handled = true;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        try { DragMove(); } catch { /* ignore if the button was released early */ }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private static SolidColorBrush Rgb(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// The toolbar is only used to pick the window's first position. After that the window never
    /// follows it, so it stays exactly where you put it until you close it with the X button.
    /// </summary>
    public void AttachTo(Window anchor) => _anchor = anchor;

    private void PositionNearAnchor()
    {
        if (_anchor is null || !IsLoaded) return;
        var area = SystemParameters.WorkArea;
        double left = _anchor.Left + (_anchor.ActualWidth - ActualWidth) / 2;
        double top = _anchor.Top + Math.Max(55, _anchor.ActualHeight) + 12;
        if (top + ActualHeight > area.Bottom)
            top = Math.Max(area.Top, _anchor.Top - ActualHeight - 12);
        Left = Math.Max(area.Left, Math.Min(left, area.Right - ActualWidth));
        Top = Math.Max(area.Top, Math.Min(top, area.Bottom - ActualHeight));
    }

    // Keeps the whole window inside the screen(s) while it is dragged or resized.
    private bool _clamping;
    private void KeepOnScreen()
    {
        if (_clamping || !IsLoaded || WindowState != WindowState.Normal) return;
        _clamping = true;
        try
        {
            double left = SystemParameters.VirtualScreenLeft, top = SystemParameters.VirtualScreenTop;
            double right = left + SystemParameters.VirtualScreenWidth, bottom = top + SystemParameters.VirtualScreenHeight;
            Left = Math.Max(left, Math.Min(Left, right - ActualWidth));
            Top = Math.Max(top, Math.Min(Top, bottom - ActualHeight));
        }
        finally { _clamping = false; }
    }

    public void ShowResponse()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        MessageInput.Focus();
    }

    public void SetScreenshots(IReadOnlyList<string> paths)
    {
        ScreenshotPanel.Children.Clear();
        var valid = paths.Where(File.Exists).Take(5).ToList();
        ScreenshotCountText.Text = $"{valid.Count} image{(valid.Count == 1 ? "" : "s")}";
        ScreenshotSection.Visibility = valid.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var path in valid)
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = new Uri(Path.GetFullPath(path));
                bitmap.DecodePixelWidth = 480;
                bitmap.EndInit();
                bitmap.Freeze();

                var card = new Border
                {
                    Width = 124,
                    Height = 70,
                    Margin = new Thickness(0, 0, 10, 0),
                    Padding = new Thickness(2),
                    CornerRadius = new CornerRadius(9),
                    Background = ThumbBg,
                    BorderBrush = ThumbBorder,
                    BorderThickness = new Thickness(1),
                    // Hover for a larger preview.
                    ToolTip = new System.Windows.Controls.Image { Source = bitmap, Width = 420, Stretch = Stretch.Uniform },
                    Child = new Border
                    {
                        CornerRadius = new CornerRadius(7),
                        ClipToBounds = true,
                        Child = new System.Windows.Controls.Image { Source = bitmap, Stretch = Stretch.UniformToFill }
                    }
                };
                ScreenshotPanel.Children.Add(card);
            }
            catch { }
        }
    }

    public void SetStatus(string status)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => SetStatus(status));
            return;
        }

        StatusText.Text = status;
        StatusText.ToolTip = status;
        StatusDot.Fill = status.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
                         status.Contains("not connected", StringComparison.OrdinalIgnoreCase) ||
                         status.Contains("failed", StringComparison.OrdinalIgnoreCase)
            ? StatusError
            : status.Contains("ready", StringComparison.OrdinalIgnoreCase) ||
              status.Contains("connected", StringComparison.OrdinalIgnoreCase)
                ? StatusOk
                : StatusBusy;
    }

    public void ClearChat()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(ClearChat);
            return;
        }
        ChatMessages.Children.Clear();
        EmptyChatText.Visibility = Visibility.Visible;
        ChatMessages.Children.Add(EmptyChatText);
        _renderTimer.Stop();
        _active = null;
    }

    public void AddUserMessage(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => AddUserMessage(message));
            return;
        }

        RemoveEmptyHint();
        var bubble = new Border
        {
            Background = UserBg,
            BorderBrush = UserBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(15, 15, 4, 15),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(90, 6, 0, 16),
            MaxWidth = 640,
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = CreateMessageText(message, TextUser)
        };
        ChatMessages.Children.Add(bubble);
        ScrollChatToEnd();
    }

    public void BeginAssistantMessage()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(BeginAssistantMessage);
            return;
        }

        RemoveEmptyHint();
        _renderTimer.Stop();

        var box = new RichTextBox
        {
            IsReadOnly = true,
            IsDocumentEnabled = true,          // lets the Copy buttons inside code blocks be clicked
            IsTabStop = false,
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Foreground = TextPrimary,
            SelectionBrush = SelectionTint,
            FocusVisualStyle = null,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        // The box would swallow the mouse wheel; pass it on so the conversation keeps scrolling.
        box.PreviewMouseWheel += (_, e) =>
        {
            ChatScroll.ScrollToVerticalOffset(ChatScroll.VerticalOffset - e.Delta);
            e.Handled = true;
        };
        var message = new AssistantMessage { Box = box };
        _active = message;
        box.Document = ChatMarkdown.Build("", CopyStyle);

        // Header row: who is speaking, and a button that copies the whole reply.
        var copyAll = new Button { Content = "Copy", Style = CopyStyle, ToolTip = "Copy the whole reply" };
        copyAll.Click += async (_, _) =>
        {
            try { System.Windows.Clipboard.SetText(message.Raw.ToString()); }
            catch { return; }
            copyAll.Content = "Copied";
            await Task.Delay(1400);
            copyAll.Content = "Copy";
        };

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6), LastChildFill = true };
        DockPanel.SetDock(copyAll, Dock.Right);
        header.Children.Add(copyAll);
        header.Children.Add(new TextBlock
        {
            Text = "ChatGPT",
            Foreground = Accent,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(box);

        var block = new Border
        {
            BorderBrush = AccentRule,
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(16, 1, 4, 1),
            Margin = new Thickness(2, 6, 28, 20),
            MaxWidth = 800,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = stack
        };
        ChatMessages.Children.Add(block);
        ScrollChatToEnd();
    }

    private Style? CopyStyle => TryFindResource("CopyButton") as Style;

    private void RenderActive()
    {
        if (_active is null) return;
        _active.Box.Document = ChatMarkdown.Build(_active.Raw.ToString(), CopyStyle);
        ScrollChatToEnd();
    }

    public void AppendAssistantMessage(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => AppendAssistantMessage(delta));
            return;
        }
        if (_active is null) BeginAssistantMessage();
        _active!.Raw.Append(delta);
        if (!_renderTimer.IsEnabled) _renderTimer.Start();
    }

    public void FinishAssistantMessage()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(FinishAssistantMessage);
            return;
        }
        _renderTimer.Stop();
        RenderActive();
        _active = null;
        ScrollChatToEnd();
    }

    public void AddSystemMessage(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => AddSystemMessage(message));
            return;
        }

        RemoveEmptyHint();
        var border = new Border
        {
            Background = NoticeBg,
            BorderBrush = NoticeBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(13, 9, 13, 9),
            Margin = new Thickness(2, 4, 40, 14),
            MaxWidth = 780,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = CreateMessageText(message, NoticeText)
        };
        ChatMessages.Children.Add(border);
        ScrollChatToEnd();
    }

    // Compatibility helpers for existing callers of the former answer-only workspace.
    public void SetAnswer(string answer)
    {
        ClearChat();
        AddSystemMessage(answer);
    }

    public void AppendAnswer(string delta) => AppendAssistantMessage(delta);

    public void SetBusy(bool busy)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => SetBusy(busy));
            return;
        }

        _busy = busy;
        SolveButton.IsEnabled = !busy;
        SendButton.IsEnabled = !busy;
        MessageInput.IsEnabled = !busy;
        SolveButton.Content = busy ? "Working…" : "Solve screenshot";
        SendButton.Content = busy ? "Sending…" : "Send";

        if (busy)
        {
            SolveButton.BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(1, 0.55, TimeSpan.FromMilliseconds(600))
                { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
        }
        else
        {
            SolveButton.BeginAnimation(OpacityProperty, null);
            SolveButton.Opacity = 1;
            MessageInput.Focus();
        }
    }

    /// <summary>
    /// Read-only TextBox instead of a TextBlock so answers (especially code) can be selected and copied.
    /// </summary>
    private TextBox CreateMessageText(string message, Brush foreground)
    {
        var box = new TextBox
        {
            Text = message,
            Foreground = foreground,
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            IsReadOnly = true,
            IsTabStop = false,
            FontSize = 14.5,
            TextWrapping = TextWrapping.Wrap,
            SelectionBrush = SelectionTint,
            FocusVisualStyle = null,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        box.SetValue(TextBlock.LineHeightProperty, 23.0);
        box.SetValue(TextBlock.LineStackingStrategyProperty, LineStackingStrategy.BlockLineHeight);

        // A TextBox swallows the mouse wheel; pass it on so the conversation keeps scrolling.
        box.PreviewMouseWheel += (_, e) =>
        {
            ChatScroll.ScrollToVerticalOffset(ChatScroll.VerticalOffset - e.Delta);
            e.Handled = true;
        };
        return box;
    }

    private void RemoveEmptyHint()
    {
        if (EmptyChatText.Visibility == Visibility.Visible)
        {
            ChatMessages.Children.Remove(EmptyChatText);
            EmptyChatText.Visibility = Visibility.Collapsed;
        }
    }

    private void ScrollChatToEnd() =>
        Dispatcher.BeginInvoke(new Action(() => ChatScroll.ScrollToEnd()));

    private void SendCurrentMessage()
    {
        if (_busy) return;
        var message = MessageInput.Text.Trim();
        if (message.Length == 0) return;
        MessageInput.Clear();
        MessageSubmitted?.Invoke(message);
    }

    private void Send_Click(object sender, RoutedEventArgs e) => SendCurrentMessage();

    private void MessageInput_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers != ModifierKeys.Shift)
        {
            e.Handled = true;
            SendCurrentMessage();
        }
    }

    private void Solve_Click(object sender, RoutedEventArgs e)
    {
        if (!_busy) SolveRequested?.Invoke();
    }

    protected override void OnClosed(EventArgs e)
    {
        _renderTimer.Stop();
        base.OnClosed(e);
    }
}
