using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Point = System.Windows.Point;

namespace DevAssist.Native;

public partial class ToolbarWindow : Window
{
    private readonly MainWindow _main;

public ToolbarWindow(MainWindow main)
{
    InitializeComponent();
    _main = main;
    Top = 8;

    CaptureExclusion.Attach(this);

    Loaded += (_, _) => Left = Math.Max(0, (SystemParameters.PrimaryScreenWidth - ActualWidth) / 2);
}

    private void Toolbar_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;

        // The shell receives bubbled mouse events from its child buttons.
        // Do not start a window drag when the user is clicking a toolbar action.
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current is not null && current != sender)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase ||
                current is System.Windows.Controls.TextBox ||
                current is System.Windows.Controls.Primitives.Selector)
                return;

            current = VisualTreeHelper.GetParent(current);
        }

        try { DragMove(); }
        catch (InvalidOperationException) { }
    }

    public void SetCapturePreparing()
    {
        ShowLayout(active: false);
        StopLevelBars();
        PlayGlyph.Visibility = Visibility.Collapsed;
        PauseGlyph.Visibility = Visibility.Collapsed;
        AudioBars.Visibility = Visibility.Visible;
        CaptureLabel.Text = "Preparing...";
        CaptureToggleButton.ToolTip = "Preparing microphone and computer audio";
        CaptureToggleButton.IsEnabled = false;
        StartAudioBarsAnimation();
    }

    public void SetCaptureState(bool isRecording, bool isPaused)
    {
        // The toolbar changes width (layout swap, Done button), so keep it centred on the same spot.
        double centerX = IsLoaded ? Left + ActualWidth / 2 : double.NaN;
        ApplyCaptureState(isRecording, isPaused);
        DoneButton.Visibility = isRecording && isPaused ? Visibility.Visible : Visibility.Collapsed;
        // While paused (Done showing) the level bars are hidden so Done sits right after the play button.
        LevelBarsPanel.Visibility = isRecording && isPaused ? Visibility.Collapsed : Visibility.Visible;
        if (!double.IsNaN(centerX))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Left = Math.Max(0, centerX - ActualWidth / 2);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void ApplyCaptureState(bool isRecording, bool isPaused)
    {
        CaptureToggleButton.IsEnabled = true;
        ShowLayout(active: isRecording);
        if (!isRecording)
        {
            StopLevelBars();
            StopAudioBarsAnimation();
            PlayGlyph.Visibility = Visibility.Collapsed;
            PauseGlyph.Visibility = Visibility.Collapsed;
            AudioBars.Visibility = Visibility.Visible;
            CaptureLabel.Text = "Start Interview";
            CaptureToggleButton.ToolTip = "Start Interview";
            return;
        }

        AudioBars.Visibility = Visibility.Visible;
        if (isPaused)
        {
            StopAudioBarsAnimation();
            StopLevelBars();
            PauseIcon.Visibility = Visibility.Collapsed;
            PlayIcon.Visibility = Visibility.Visible;
            PauseToggleButton.ToolTip = "Resume Listening";
            PlayGlyph.Visibility = Visibility.Visible;
            PauseGlyph.Visibility = Visibility.Collapsed;
            CaptureLabel.Text = "Resume Listening";
            CaptureToggleButton.ToolTip = "Resume Listening";
            return;
        }

        PlayGlyph.Visibility = Visibility.Collapsed;
        PauseGlyph.Visibility = Visibility.Visible;
        CaptureLabel.Text = "Pause Listening";
        CaptureToggleButton.ToolTip = "Pause Listening";
        PauseIcon.Visibility = Visibility.Visible;
        PlayIcon.Visibility = Visibility.Collapsed;
        PauseToggleButton.ToolTip = "Pause Listening";
        StartAudioBarsAnimation();
        StartLevelBars();
    }

    // Three looks share this window: the welcome pill (launch), the full toolbar (after a click on the
    // pill) and the dark "interview running" bar. The window is kept centred on the same spot when the
    // width changes.
    private bool _expanded;

    private static Visibility Vis(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void ShowLayout(bool active)
    {
        bool wantTools = !active && _expanded;
        bool wantWelcome = !active && !_expanded;

        if (ActiveShell.Visibility == Vis(active) &&
            ToolbarShell.Visibility == Vis(wantTools) &&
            WelcomeShell.Visibility == Vis(wantWelcome))
            return;

        double centerX = IsLoaded ? Left + ActualWidth / 2 : double.NaN;
        ActiveShell.Visibility = Vis(active);
        ToolbarShell.Visibility = Vis(wantTools);
        WelcomeShell.Visibility = Vis(wantWelcome);

        if (!double.IsNaN(centerX))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Left = Math.Max(0, centerX - ActualWidth / 2);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    // A click on the welcome pill opens the main tools. A drag moves the bar instead, so we start the
    // drag and treat "the window did not move" as a click.
    private void Welcome_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;

        // The gear has its own click handler.
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current is not null && current != sender)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase) return;
            current = VisualTreeHelper.GetParent(current);
        }

        double startLeft = Left, startTop = Top;
        try { DragMove(); }
        catch (InvalidOperationException) { }

        if (Math.Abs(Left - startLeft) < 2 && Math.Abs(Top - startTop) < 2)
            ExpandToolbar();
    }

    public void ExpandToolbar()
    {
        if (_expanded) return;
        _expanded = true;
        ShowLayout(active: ActiveShell.Visibility == Visibility.Visible);
    }

    // Yellow level bars (rest heights match the design: 8 / 14 / 10 / 16).
    private void StartLevelBars()
    {
        AnimateLevel(LevelBar1, 8, 14, 420, 0);
        AnimateLevel(LevelBar2, 14, 6, 380, 90);
        AnimateLevel(LevelBar3, 10, 16, 460, 180);
        AnimateLevel(LevelBar4, 16, 8, 340, 270);
    }

    private static void AnimateLevel(System.Windows.Shapes.Rectangle bar, double from, double to, int ms, int delayMs)
    {
        bar.BeginAnimation(FrameworkElement.HeightProperty, new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(ms),
            AutoReverse = true,
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        });
    }

    private void StopLevelBars()
    {
        LevelBar1.BeginAnimation(FrameworkElement.HeightProperty, null);
        LevelBar2.BeginAnimation(FrameworkElement.HeightProperty, null);
        LevelBar3.BeginAnimation(FrameworkElement.HeightProperty, null);
        LevelBar4.BeginAnimation(FrameworkElement.HeightProperty, null);
        LevelBar1.Height = 8;
        LevelBar2.Height = 14;
        LevelBar3.Height = 10;
        LevelBar4.Height = 16;
    }

    private void StartAudioBarsAnimation()
    {
        AnimateBar(AudioBar1, 5, 11, 0);
        AnimateBar(AudioBar2, 14, 5, 110);
        AnimateBar(AudioBar3, 10, 6, 220);
    }

    private static void AnimateBar(System.Windows.Shapes.Rectangle bar, double tallHeight, double shortHeight, int delayMs)
    {
        var animation = new DoubleAnimation
        {
            From = tallHeight,
            To = shortHeight,
            Duration = TimeSpan.FromMilliseconds(420),
            AutoReverse = true,
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        bar.BeginAnimation(FrameworkElement.HeightProperty, animation);
    }

    private void StopAudioBarsAnimation()
    {
        AudioBar1.BeginAnimation(FrameworkElement.HeightProperty, null);
        AudioBar2.BeginAnimation(FrameworkElement.HeightProperty, null);
        AudioBar3.BeginAnimation(FrameworkElement.HeightProperty, null);
        AudioBar1.Height = 5;
        AudioBar2.Height = 14;
        AudioBar3.Height = 10;
    }

    /// <summary>Screen position (in WPF units) just under the gear button, used to place the settings panel.</summary>
    public Point? GetSettingsAnchor()
    {
        var gear = WelcomeShell.Visibility == Visibility.Visible ? WelcomeSettingsButton : SettingsButton;
        if (!IsVisible || gear.ActualWidth <= 0) return null;
        var devicePoint = gear.PointToScreen(new Point(gear.ActualWidth, gear.ActualHeight));
        var source = PresentationSource.FromVisual(this);
        return source?.CompositionTarget is null
            ? devicePoint
            : source.CompositionTarget.TransformFromDevice.Transform(devicePoint);
    }

    /// <summary>Moves the toolbar (the transcript panel follows it) by the given amount, keeping it on screen.</summary>
    public void Nudge(double dx, double dy)
    {
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left - ActualWidth + 60, Math.Min(Left + dx, area.Right - 60));
        Top = Math.Max(area.Top, Math.Min(Top + dy, area.Bottom - 60));
    }

    private void Done_Click(object sender, RoutedEventArgs e) => _main.StopCaptureFromToolbar();
    private void Start_Click(object sender, RoutedEventArgs e) => _main.ToggleCaptureFromToolbar();
    private void Screenshot_Click(object sender, RoutedEventArgs e) => _main.CaptureScreenshotFromToolbar();
    private void Solve_Click(object sender, RoutedEventArgs e) => _main.ProcessQuestionFromToolbar();
    private void ShowHide_Click(object sender, RoutedEventArgs e) => _main.ToggleMainWindowFromToolbar();
    private void Settings_Click(object sender, RoutedEventArgs e) => _main.OpenSettingsFromToolbar();
    private void Panel_Click(object sender, RoutedEventArgs e) => _main.ToggleMainWindowFromToolbar();
}
