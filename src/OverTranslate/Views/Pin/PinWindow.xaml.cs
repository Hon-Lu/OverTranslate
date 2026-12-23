using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OverTranslate.Services;
using OverTranslate.Views.Capture;
using FormsCursor = System.Windows.Forms.Cursor;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;
using Screen = System.Windows.Forms.Screen;
using Size = System.Drawing.Size;

namespace OverTranslate.Views.Pin;

public partial class PinWindow : Window
{
    private readonly SelectionSnapshot _images;
    private readonly Size _size;
    private readonly PinWheel _wheel = new();
    private PinToolbarWindow? _tools;
    private bool _translated;
    private bool _refitPending;
    private Point _grabOffset;
    private bool _closed;

    internal int Number { get; init; }
    internal event Action? PreviewChanged;
    internal Rectangle Bounds { get; private set; }
    internal IntPtr Handle => new WindowInteropHelper(this).Handle;
    internal long Pixels => (long)_size.Width * _size.Height * (HasTranslation ? 2 : 1);
    internal bool HasTranslation => _images.Translation != null;
    internal bool ShowingSource => !_translated;
    internal BitmapSource Picture => _translated ? _images.Translation! : _images.Original;
    internal double Scale { get; private set; } = 1;
    internal double MaxScale { get; private set; } = PinLayout.MaxScale;
    internal bool PassThrough { get; private set; }
    internal bool HoldingTools => IsMouseCaptured || _tools?.Busy == true;
    internal bool ToolsUnderMouse => _tools?.IsMouseOver == true;
    internal PinCloseGuard Guard { get; } = new();
    internal event Action? MenuRequested;

    internal PinWindow(SelectionSnapshot images, Rect area)
    {
        _images = images;
        _translated = images.ShowTranslation;
        _size = new Size(Picture.PixelWidth, Picture.PixelHeight);
        InitializeComponent();
        PinImage.Source = Picture;

        // The selection is already in physical pixels. Never multiply the old monitor's
        // DIP size by the destination's scale when opening on a second display.
        var (origin, screen) = InitialPlacement(area, _size);
        SourceInitialized += (_, _) =>
        {
            HwndSource.FromHwnd(Handle)?.AddHook(WindowMessage);
            Place(screen, origin, 1);
        };
        Loaded += (_, _) => Place(screen, origin, 1);
        // Closing the capture can re-activate another topmost window above this picture.
        // Restore its position once, after the first frame, without taking focus.
        ContentRendered += (_, _) => AlwaysOnTop.Reassert(this);
    }

    private static (Point Origin, Screen Screen) InitialPlacement(Rect area, Size pixels)
    {
        var origin = new Point((int)Math.Round(area.Left), (int)Math.Round(area.Top));
        return (origin, Screen.FromPoint(PinLayout.Centre(new Rectangle(origin, pixels))));
    }

    private static double MonitorScale(Rectangle work)
    {
        var centre = PinLayout.Centre(work);
        return ScreenGeometry.ScaleAt(centre.X, centre.Y);
    }

    internal static int? RequiredSelectionSide(Rect area)
    {
        var pixels = new Size((int)area.Width, (int)area.Height);
        var (_, screen) = InitialPlacement(area, pixels);
        var work = screen.WorkingArea;
        return PinLayout.RequiredSelectionSide(pixels, work, MonitorScale(work));
    }

    private void Place(Screen screen, Point origin, double requested, Point? anchor = null)
    {
        var work = screen.WorkingArea;
        if (work.Width < 8 || work.Height < 8) return;
        double dpi = MonitorScale(work);
        int border = PinLayout.FrameWidth(dpi);
        MaxScale = PinLayout.Fit(_size, work, border);
        Scale = PinLayout.ClampScale(requested, MaxScale);
        var rect = PinLayout.Place(_size, work, border, Scale, origin);
        if (anchor is { } cursor && !Bounds.IsEmpty)
        {
            origin = PinLayout.KeepAnchor(Bounds, rect.Size, cursor);
            rect = PinLayout.Place(_size, work, border, Scale, origin);
        }

        Frame.BorderThickness = new Thickness(border / dpi);
        RenderOptions.SetBitmapScalingMode(PinImage,
            Scale == 1 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
        Bounds = rect;
        ScreenGeometry.SetPhysicalBounds(this, rect);
        _tools?.Follow();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RequestRefit();
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Alt+F4 sends a system command, unlike an explicit close from the list or app shutdown.
        const int WM_SYSCOMMAND = 0x0112, SC_CLOSE = 0xf060;
        if (message == WM_SYSCOMMAND && ((long)wParam & 0xfff0) == SC_CLOSE && Guard.Enabled)
            handled = true;

        const int WM_DISPLAYCHANGE = 0x007e, WM_SETTINGCHANGE = 0x001a, SPI_SETWORKAREA = 47;
        if (message == WM_DISPLAYCHANGE || (message == WM_SETTINGCHANGE && wParam == SPI_SETWORKAREA))
            RequestRefit();
        return IntPtr.Zero;
    }

    private void RequestRefit()
    {
        if (_refitPending || _closed) return;
        _refitPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _refitPending = false;
            if (_closed || Bounds.IsEmpty) return;
            Place(Screen.FromPoint(PinLayout.Centre(Bounds)), Bounds.Location, Scale);
        });
    }

    internal void ShowTools()
    {
        if (_closed) return;
        _tools ??= new PinToolbarWindow(this) { Owner = this };
        _tools.Reveal();
    }

    internal void HideTools(bool beforeScreenshot = false) => _tools?.Dismiss(beforeScreenshot);
    internal void OpenMenu() => _tools?.OpenMenu();

    internal void Swap()
    {
        if (!HasTranslation) return;
        _translated = !_translated;
        PinImage.Source = Picture;
        _tools?.Refresh();
        PreviewChanged?.Invoke();
    }

    internal void Zoom(double scale, Point? anchor = null)
    {
        if (anchor is { } pointer) _tools?.BeforeWheelZoom(pointer);
        Place(Screen.FromPoint(PinLayout.Centre(Bounds)), Bounds.Location, scale, anchor ?? PinLayout.Centre(Bounds));
        // A drag can span a wheel notch. Its next move must start at the newly zoomed origin.
        if (anchor is { } cursor) _grabOffset = new Point(cursor.X - Bounds.Left, cursor.Y - Bounds.Top);
    }

    internal void SetOpacity(double opacity)
    {
        Opacity = PinLayout.ClampOpacity(opacity);
        _tools?.Refresh();
    }

    internal void SetPassThrough(bool enabled)
    {
        if (PassThrough == enabled) return;
        WindowStyles.SetClickThrough(this, enabled);
        PassThrough = enabled;
        _tools?.Refresh();
        PreviewChanged?.Invoke();
    }

    internal void SetProtection(bool enabled)
    {
        Guard.Enabled = enabled;
        PreviewChanged?.Invoke();
    }

    internal void ResetPosition()
    {
        SetPassThrough(false);
        SetOpacity(1);
        var screen = Screen.FromPoint(PinLayout.Centre(Bounds));
        var centre = PinLayout.Centre(screen.WorkingArea);
        var origin = new Point(centre.X - _size.Width / 2, centre.Y - _size.Height / 2);
        Place(screen, origin, 1);
    }

    internal void BeginDrag(Point cursor)
    {
        _grabOffset = new Point(cursor.X - Bounds.Left, cursor.Y - Bounds.Top);
        AlwaysOnTop.Reassert(this);
    }

    internal void DragTo(Point cursor)
    {
        var origin = new Point(cursor.X - _grabOffset.X, cursor.Y - _grabOffset.Y);
        Place(Screen.FromPoint(cursor), origin, Scale);
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            Zoom(1);
            return;
        }
        if (e.LeftButton != MouseButtonState.Pressed) return;
        BeginDrag(FormsCursor.Position);
        CaptureMouse();
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed) DragTo(FormsCursor.Position);
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void Window_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        MenuRequested?.Invoke();
        e.Handled = true;
    }

    internal void Window_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        bool opacity = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        int steps = _wheel.Notches(e.Delta, opacity);
        e.Handled = true;
        if (steps == 0) return;
        if (opacity) SetOpacity(Opacity + steps * .1);
        else Zoom(Scale * Math.Pow(1.1, steps), FormsCursor.Position);
        _tools?.ShowLevel(opacity);
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Apps || (e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift))
        {
            MenuRequested?.Invoke();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (_tools?.CloseMenu() == true) return;
        RequestClose(PinCloseSource.Escape);
    }

    internal void RequestClose(PinCloseSource source)
    {
        if (Guard.Request(source, Environment.TickCount64)) Close();
        else _tools?.ShowConfirmation();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _tools = null;
        base.OnClosed(e);
    }
}
