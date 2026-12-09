using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace DevAssist.Native;

/// <summary>
/// A strip of up to five thumbnails of the screenshots taken so far. It sits on top of the toolbar,
/// follows it when it moves and stays until Clear() is called (Start Over). It never takes focus
/// and is excluded from screen capture.
/// </summary>
public partial class ScreenshotThumbWindow : Window
{
    public const int MaxThumbnails = 5;
    private const double ThumbHeight = 64;

    private Window? _anchor;
    private bool _repositioning;
    private double _pushedDown;   // how far the toolbar had to be moved down to make room above it

    public ScreenshotThumbWindow()
    {
        InitializeComponent();
        CaptureExclusion.Attach(this);
        SourceInitialized += (_, _) => ApplyNativeStyles();
        SizeChanged += (_, _) => Reposition();
    }

    public int Count => Strip.Children.Count;

    /// <summary>Adds a thumbnail (newest on the right). Only the newest five are kept.</summary>
    public void AddThumbnail(BitmapSource image, Window anchor, object tag)
    {
        Attach(anchor);

        double aspect = image.PixelHeight > 0 ? (double)image.PixelWidth / image.PixelHeight : 16d / 9d;
        var thumb = new Rectangle
        {
            Tag = tag,
            Width = Math.Clamp(ThumbHeight * aspect, 60, 140),
            Height = ThumbHeight,
            RadiusX = 6,
            RadiusY = 6,
            Margin = new Thickness(3),
            Fill = new ImageBrush(image) { Stretch = Stretch.UniformToFill }
        };
        thumb.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        Strip.Children.Add(thumb);

        while (Strip.Children.Count > MaxThumbnails)
            Strip.Children.RemoveAt(0);

        if (!IsVisible) Show();
        UpdateLayout();
        Reposition();
    }

    /// <summary>Removes the thumbnail that belongs to one screenshot entry.</summary>
    public void Remove(object tag)
    {
        var item = Strip.Children.OfType<Rectangle>().FirstOrDefault(r => ReferenceEquals(r.Tag, tag));
        if (item is not null) Strip.Children.Remove(item);
        if (Strip.Children.Count == 0) Clear();
    }

    /// <summary>Start Over: empties the strip, hides it and puts the toolbar back where it was.</summary>
    public void Clear()
    {
        Strip.Children.Clear();
        if (IsVisible) Hide();

        if (_anchor is not null && _pushedDown > 0)
        {
            _repositioning = true;
            _anchor.Top = Math.Max(SystemParameters.WorkArea.Top, _anchor.Top - _pushedDown);
            _repositioning = false;
        }
        _pushedDown = 0;
    }

    /// <summary>Hides the strip without forgetting it (used when the whole app is hidden with Ctrl+B).</summary>
    public void HideNow()
    {
        if (IsVisible) Hide();
    }

    /// <summary>Shows the strip again after HideNow(), if there is anything to show.</summary>
    public void RestoreIfAny()
    {
        if (Strip.Children.Count == 0) return;
        Show();
        UpdateLayout();
        Reposition();
    }

    private void Attach(Window anchor)
    {
        if (ReferenceEquals(_anchor, anchor)) return;
        if (_anchor is not null)
        {
            _anchor.LocationChanged -= OnAnchorMoved;
            _anchor.SizeChanged -= OnAnchorMoved;
        }
        _anchor = anchor;
        anchor.LocationChanged += OnAnchorMoved;
        anchor.SizeChanged += OnAnchorMoved;
    }

    private void OnAnchorMoved(object? sender, EventArgs e) => Reposition();

    // Centred on the toolbar, directly above it. If the toolbar is too close to the top of the
    // screen, the toolbar (and the transcript panel that follows it) is moved down to make room.
    private void Reposition()
    {
        if (_anchor is null || _repositioning || !IsVisible) return;
        _repositioning = true;
        try
        {
            var area = SystemParameters.WorkArea;
            double width = ActualWidth > 0 ? ActualWidth : Width;
            double height = ActualHeight > 0 ? ActualHeight : Height;
            double anchorWidth = _anchor.ActualWidth > 0 ? _anchor.ActualWidth : 600;

            double top = _anchor.Top - height + 14;
            if (top < area.Top)
            {
                double need = area.Top - top;
                _anchor.Top += need;
                _pushedDown += need;
                top = area.Top;
            }

            double left = _anchor.Left + anchorWidth / 2 - width / 2;
            Left = Math.Max(area.Left, Math.Min(left, area.Right - width));
            Top = top;
        }
        finally { _repositioning = false; }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_anchor is not null)
        {
            _anchor.LocationChanged -= OnAnchorMoved;
            _anchor.SizeChanged -= OnAnchorMoved;
            _anchor = null;
        }
        base.OnClosed(e);
    }

    // ---- Native window styles: no focus stealing, hidden from screen capture ----

    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    private void ApplyNativeStyles()
    {
        var handle = new WindowInteropHelper(this).Handle;
        SetWindowLong(handle, GwlExStyle, GetWindowLong(handle, GwlExStyle) | WsExNoActivate | WsExToolWindow);
    }
}
