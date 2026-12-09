using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ComboBox = System.Windows.Controls.ComboBox;
using Point = System.Windows.Point;

namespace DevAssist.Native;

/// <summary>
/// The small dropdown panel that opens from the toolbar gear: language pickers,
/// the keyboard-shortcut reference and Quit.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly MainWindow _main;
    private bool _initialising = true;

    public SettingsWindow(MainWindow main, Point? anchorBottomRight)
    {
        InitializeComponent();
        CaptureExclusion.Attach(this);
        _main = main;

        SelectByText(OutputLanguageBox, _main.OutputLanguage);
        SelectByText(CodeLanguageBox, _main.CodeLanguage);
        AudioLanguageBox.SelectedIndex = 0;
        _initialising = false;

        Loaded += (_, _) => Place(anchorBottomRight);
    }

    private static void SelectByText(ComboBox box, string text)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Content?.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
        box.SelectedIndex = 0;
    }

    // Drops the panel just under the gear (right-aligned with it) and keeps it on screen.
    private void Place(Point? anchor)
    {
        var area = SystemParameters.WorkArea;
        double left, top;

        if (anchor is Point a)
        {
            left = a.X - ActualWidth + 16;
            top = a.Y + 20;
        }
        else
        {
            left = area.Left + (area.Width - ActualWidth) / 2;
            top = area.Top + 70;
        }

        left = Math.Max(area.Left, Math.Min(left, area.Right - ActualWidth));
        top = Math.Max(area.Top, Math.Min(top, area.Bottom - ActualHeight));
        Left = left;
        Top = top;
    }

    private void OutputLanguage_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initialising) return;
        if (OutputLanguageBox.SelectedItem is ComboBoxItem item)
            _main.OutputLanguage = item.Content?.ToString() ?? "English";
    }

    private void CodeLanguage_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initialising) return;
        if (CodeLanguageBox.SelectedItem is ComboBoxItem item)
            _main.CodeLanguage = item.Content?.ToString() ?? "Python";
    }

    // Close when the user clicks elsewhere, but not while a dropdown list is open
    // (opening the list can briefly take activation away from this window).
    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (OutputLanguageBox.IsDropDownOpen || CodeLanguageBox.IsDropDownOpen || AudioLanguageBox.IsDropDownOpen)
            return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!IsActive &&
                !OutputLanguageBox.IsDropDownOpen && !CodeLanguageBox.IsDropDownOpen && !AudioLanguageBox.IsDropDownOpen)
                Close();
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !OutputLanguageBox.IsDropDownOpen &&
            !CodeLanguageBox.IsDropDownOpen && !AudioLanguageBox.IsDropDownOpen)
        {
            Close();
            e.Handled = true;
        }
    }

    private void Quit_Click(object sender, RoutedEventArgs e)
    {
        Close();
        System.Windows.Application.Current.Shutdown();
    }
}
