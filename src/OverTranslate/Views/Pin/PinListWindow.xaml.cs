using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using OverTranslate.Services;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;

namespace OverTranslate.Views.Pin;

/// <summary>The shell and the tray both open this transient, per-picture close list.</summary>
public partial class PinListWindow : Window
{
    private readonly PinBoard _board;
    private readonly Rectangle _anchor;
    private bool _closing;
    private (int Time, Point Location)? _press;
    private (int Time, Point Location, Rectangle Button)? _lastClose;

    internal static void Attach(Window host, Button entry, TextBlock count, Action? dismissTray = null)
    {
        if (System.Windows.Application.Current?.MainWindow is not MainWindow main) return;
        var board = main.Pins;
        void UpdateEntry()
        {
            count.Text = board.Pictures.Count.ToString();
            entry.Visibility = board.Pictures.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        UpdateEntry();
        board.CountChanged += UpdateEntry;
        host.Closed += (_, _) => board.CountChanged -= UpdateEntry;
        entry.Click += (_, _) =>
        {
            if (board.Pictures.Count == 0 || !entry.IsVisible) return;
            var anchor = ScreenBounds(entry);
            dismissTray?.Invoke();
            var list = new PinListWindow(board, anchor);
            if (dismissTray == null) list.Owner = host;
            list.Show();
        };
    }

    private static Rectangle ScreenBounds(Button button)
    {
        var a = button.PointToScreen(new System.Windows.Point());
        var b = button.PointToScreen(new System.Windows.Point(button.ActualWidth, button.ActualHeight));
        return Rectangle.FromLTRB((int)Math.Floor(Math.Min(a.X, b.X)), (int)Math.Floor(a.Y),
            (int)Math.Ceiling(Math.Max(a.X, b.X)), (int)Math.Ceiling(b.Y));
    }

    internal PinListWindow(PinBoard board, Rectangle anchor)
    {
        _board = board;
        _anchor = anchor;
        InitializeComponent();
        var centre = PinLayout.Centre(anchor);
        var work = Screen.FromPoint(centre).WorkingArea;
        double scale = ScreenGeometry.ScaleAt(centre.X, centre.Y);
        Width = MaxWidth = Math.Min(274, work.Width / scale);
        MaxHeight = work.Height / scale;
        Loaded += (_, _) =>
        {
            _board.CountChanged += Refresh;
            _board.CaptureStarting += DismissBeforeCapture;
            Refresh();
            if (_closing) return;
            // A capture or realtime framing session may own the global Esc hook. While this
            // list has the foreground its own Esc handler must get the key first.
            var handle = new WindowInteropHelper(this).Handle;
            TypingWindows.Add(handle);
            Closed += (_, _) => TypingWindows.Remove(handle);
            Activate();
            DismissBtn.Focus();
        };
        SizeChanged += (_, _) => { if (IsLoaded && !_closing) PositionList(); };
        Deactivated += (_, _) => { if (!_closing) Close(); };
    }

    private void PositionList()
    {
        var centre = PinLayout.Centre(_anchor);
        var work = Screen.FromPoint(centre).WorkingArea;
        double scale = ScreenGeometry.ScaleAt(centre.X, centre.Y);
        var size = new Size((int)Math.Ceiling(ActualWidth * scale), (int)Math.Ceiling(ActualHeight * scale));
        var point = Place(_anchor, size, work, FlowDirection == System.Windows.FlowDirection.RightToLeft, (int)Math.Ceiling(4 * scale));
        ScreenGeometry.MoveToPhysical(this, point.X, point.Y);
    }

    internal static Point Place(Rectangle anchor, Size size, Rectangle work, bool rtl, int gap)
    {
        int left = anchor.Left - gap - size.Width, right = anchor.Right + gap;
        bool fitsRight = right + size.Width <= work.Right;
        bool useLeft = rtl ? left >= work.Left || !fitsRight : !fitsRight && left >= work.Left;
        return new Point(
            Math.Clamp(useLeft ? left : right, work.Left, Math.Max(work.Left, work.Right - size.Width)),
            Math.Clamp(anchor.Bottom - size.Height, work.Top, Math.Max(work.Top, work.Bottom - size.Height)));
    }

    private sealed record Row(PinWindow Pin)
    {
        public BitmapSource Picture { get; } = Pin.Picture;
        public string Label => LocalizationService.Format("S.Pin.ListItem", Pin.Number);
        public string CloseLabel => LocalizationService.Format("S.Pin.CloseItem", Pin.Number);
        public string Size => $"{Picture.PixelWidth} × {Picture.PixelHeight}";
        public Visibility Through { get; } = Pin.PassThrough ? Visibility.Visible : Visibility.Collapsed;
        public Visibility Protected { get; } = Pin.Guard.Enabled ? Visibility.Visible : Visibility.Collapsed;
        public string Details => string.Join(" · ", new[]
        {
            Size,
            Pin.PassThrough ? LocalizationService.Get("S.Pin.Through") : null,
            Pin.Guard.Enabled ? LocalizationService.Get("S.Pin.Protect") : null
        }.Where(s => s != null));
    }

    private void Refresh()
    {
        if (_board.Pictures.Count == 0)
        {
            Close();
            return;
        }

        var focused = (Keyboard.FocusedElement as Button)?.DataContext as Row;
        int index = focused == null ? -1 : Rows.Items.IndexOf(focused);
        // Retain untouched rows, including their focus and the identity of a button held down.
        foreach (var row in Rows.Items.Cast<Row>().ToArray())
        {
            if (_board.Pictures.Contains(row.Pin)) continue;
            row.Pin.PreviewChanged -= Refresh;
            Rows.Items.Remove(row);
        }
        for (int i = 0; i < _board.Pictures.Count; i++)
        {
            var pin = _board.Pictures[i];
            var row = new Row(pin);
            if (i == Rows.Items.Count)
            {
                pin.PreviewChanged += Refresh;
                Rows.Items.Add(row);
            }
            else if (!row.Equals(Rows.Items[i])) Rows.Items[i] = row;
        }

        CountText.Text = Rows.Items.Count.ToString();
        UpdateLayout();
        PositionList();
        if (index >= 0 && !Rows.Items.Contains(focused))
        {
            int next = Math.Min(index, Rows.Items.Count - 1);
            if (Rows.ItemContainerGenerator.ContainerFromIndex(next) is UIElement container)
                container.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
    }

    private void OnPreviewMouse(object sender, MouseButtonEventArgs e)
    {
        // A second press in the same double-click must not hit a neighbour sliding under the cursor.
        _press = null;
        if (e.ChangedButton != MouseButton.Left) return;
        int now = e.Timestamp;
        var screen = PointToScreen(e.GetPosition(this));
        var point = new Point((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        if (_lastClose is { } last && IsRepeatPress(last.Time, last.Location, last.Button, now, point))
        {
            e.Handled = true;
            return;
        }
        _press = (now, point);
    }

    // A press may slide before release. Guard the previous button's full screen area as well
    // as the system double-click rectangle, allowing immediate clicks on a different row.
    internal static bool IsRepeatPress(int time, Point start, Rectangle button, int now, Point point) =>
        unchecked((uint)(now - time)) <= SystemInformation.DoubleClickTime &&
        (button.Contains(point) ||
         (Math.Abs(point.X - start.X) <= SystemInformation.DoubleClickSize.Width / 2 &&
          Math.Abs(point.Y - start.Y) <= SystemInformation.DoubleClickSize.Height / 2));

    private void DismissBeforeCapture()
    {
        Close();
        WindowScreenPresence.WaitForScreen();
    }

    private void OnPreviewKey(object sender, KeyEventArgs e)
    {
        _press = null;
        if (e.IsRepeat && e.Key is Key.Enter or Key.Space) e.Handled = true;
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e) => Close();

    private void ClosePicture_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || sender is not Button { DataContext: Row row } button || !_board.Pictures.Contains(row.Pin)) return;
        var press = button.IsMouseOver ? _press : null;
        var bounds = press != null ? ScreenBounds(button) : Rectangle.Empty;
        _press = null;
        // Only an explicit row action bypasses the picture's own accidental-close guard.
        row.Pin.Close();
        if (press is { } down && !_board.Pictures.Contains(row.Pin))
            _lastClose = (down.Time, down.Location, bounds);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _board.CountChanged -= Refresh;
        _board.CaptureStarting -= DismissBeforeCapture;
        foreach (Row row in Rows.Items) row.Pin.PreviewChanged -= Refresh;
        Rows.Items.Clear();
        base.OnClosed(e);
    }
}
