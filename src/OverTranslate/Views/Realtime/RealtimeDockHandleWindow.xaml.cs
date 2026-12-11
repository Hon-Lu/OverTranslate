using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using OverTranslate.Layout;
using OverTranslate.Services;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace OverTranslate.Views.Realtime;

/// <summary>
/// The handle on the right edge of the screen that the floating bar docks behind (#459). A click
/// opens the bar out of it or tucks it back; a drag moves it, and the bar with it, up and down the
/// edge — never off it.
/// </summary>
/// <remarks>
/// <para>A window of its own rather than part of the bar's: it stays on screen while the bar is
/// tucked away, and the bar slides in and out beside it. Owned by the bar, so it goes up with the
/// bar whenever the session puts the bar back on top, and the session counts it as part of the bar
/// rather than as something opened over it.</para>
///
/// <para>Only reports. Where the handle goes and what a click means is the bar's to decide — see
/// RealtimeControlWindow.Dock — and the bar places it through <see cref="Place"/>.</para>
/// </remarks>
public partial class RealtimeDockHandleWindow : Window
{
    // In the arrow's 14x44 box: 3.5 wide and 8 tall, centred on (7, 22).
    private static readonly Geometry OpenArrow = Freeze("M8.75,18 L5.25,22 L8.75,26");
    private static readonly Geometry CloseArrow = Freeze("M5.25,18 L8.75,22 L5.25,26");

    private System.Drawing.Rectangle _bounds;
    private double _scale = 1.0;

    private bool _open;
    private bool _pressed;
    private bool _dragging;
    private System.Drawing.Point _pressStart;

    // The user's opacity for the handle at rest, in percent — see RealtimeSettings.DockHandleOpacity.
    private int _idlePercent = SettingsService.Instance.Current.Realtime.DockHandleOpacity;

    public RealtimeDockHandleWindow()
    {
        InitializeComponent();
        SetOpen(false);
        Root.Opacity = RealtimeBarDock.HandleOpacity(_open, hot: false, _idlePercent);

        // Once more after WPF has shown it, which may size it from its own layout one last time.
        Loaded += (_, _) => Dispatcher.BeginInvoke(
            new Action(Apply), System.Windows.Threading.DispatcherPriority.Loaded);

        // Follows either 顯示外觀's slider as it moves. Unsubscribed on Closed: the settings service
        // outlives every handle, and would otherwise keep each one alive.
        SettingsService.Instance.RealtimeDockHandleOpacityChanged += OnIdleOpacityChanged;
        Closed += (_, _) => SettingsService.Instance.RealtimeDockHandleOpacityChanged -= OnIdleOpacityChanged;
    }

    private void OnIdleOpacityChanged(object? sender, int percent)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnIdleOpacityChanged(sender, percent));
            return;
        }

        _idlePercent = percent;
        ApplyOpacity();
    }

    /// <summary>A press that let go without becoming a drag.</summary>
    public event EventHandler? Clicked;

    /// <summary>A press has started, before it is known to be a click or a drag.</summary>
    public event EventHandler? Pressed;

    /// <summary>Raised as a drag goes on, with how far the pointer has moved down since the press, in pixels.</summary>
    public event EventHandler<int>? Dragged;

    /// <summary>The drag is over: the pointer was let go, or the capture was lost.</summary>
    public event EventHandler? DragEnded;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Never takes the foreground: a press on it must not pull focus from a full-screen game, any
        // more than a press on the bar does.
        WindowStyles.ApplyNoActivate(this);

        // Onto its monitor before it is first drawn, so it never shows on the one WPF picked.
        if (!_bounds.IsEmpty) Apply();
    }

    /// <summary>Puts the handle at <paramref name="bounds"/>, in pixels, on a monitor at <paramref name="scale"/>.</summary>
    public void Place(System.Drawing.Rectangle bounds, double scale)
    {
        _bounds = bounds;
        _scale = scale;
        Apply();
    }

    private void Apply()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var now = ScreenGeometry.PhysicalBounds(this);
        if (now == _bounds) return;
        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, _bounds.Left, _bounds.Top, _bounds.Width, _bounds.Height,
            NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
    }

    /// <summary>
    /// Windows rescaled the handle — it was first shown on a monitor at another scale. The size
    /// Windows suggested is the old one converted; the one wanted is already known, so it goes back.
    /// </summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Dispatcher.BeginInvoke(new Action(Apply), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>‹ while the bar is tucked away, › while it is open: the way a click will move it.</summary>
    public void SetOpen(bool open)
    {
        _open = open;
        Arrow.Data = open ? CloseArrow : OpenArrow;
        ApplyOpacity();

        // No tooltip: the arrow says it. The name is for a screen reader, on the window, which is
        // what UI Automation sees of it.
        AutomationProperties.SetName(this, LocalizationService.Get(
            open ? "S.Realtime.CollapseBar" : "S.Realtime.ExpandBar"));
    }

    /// <summary>
    /// See-through while the bar is tucked away and nothing is on the handle; opaque under the
    /// pointer, while pressed and while the bar is open. Only the opacity: the bar does not come out
    /// for a pointer passing over (#459 turned that down).
    /// </summary>
    private void ApplyOpacity()
    {
        var target = RealtimeBarDock.HandleOpacity(_open, Root.IsMouseOver || _pressed, _idlePercent);
        if (Math.Abs(Root.Opacity - target) < 0.001 && !Root.HasAnimatedProperties) return;

        // Not before the handle is first shown: it comes up at the opacity it is meant to have.
        if (!IsLoaded)
        {
            Root.BeginAnimation(OpacityProperty, null);
            Root.Opacity = target;
            return;
        }

        Root.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(
            target, new Duration(RealtimeBarDock.HandleFadeDuration)));
    }

    private void Root_MouseEnterOrLeave(object sender, MouseEventArgs e) => ApplyOpacity();

    /// <summary>The arrow in the status dot's colour, by the same resource key.</summary>
    public void SetArrowBrush(string resourceKey) =>
        Arrow.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, resourceKey);

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pressed = true;
        _dragging = false;
        _pressStart = System.Windows.Forms.Control.MousePosition;
        Root.CaptureMouse();
        ApplyOpacity();
        Pressed?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void Root_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_pressed) return;

        // Physical pixels from the cursor, as the bar drags: a DIP delta would drift on a scaled
        // display.
        var mouse = System.Windows.Forms.Control.MousePosition;
        if (!_dragging && !RealtimeBarDock.IsDrag(_pressStart, mouse, _scale)) return;

        _dragging = true;
        Dragged?.Invoke(this, mouse.Y - _pressStart.Y);
    }

    private void Root_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pressed) return;

        var wasDragging = _dragging;
        EndPress();
        e.Handled = true;

        if (wasDragging) DragEnded?.Invoke(this, EventArgs.Empty);
        else Clicked?.Invoke(this, EventArgs.Empty);
    }

    // Capture taken away mid-press — another window grabbed the mouse, the handle was hidden. Not a
    // click: nothing was let go over the handle. A drag that was under way still ends where it got to.
    private void Root_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_pressed) return;

        var wasDragging = _dragging;
        EndPress();
        if (wasDragging) DragEnded?.Invoke(this, EventArgs.Empty);
    }

    private void EndPress()
    {
        _pressed = false;
        _dragging = false;
        if (Root.IsMouseCaptured) Root.ReleaseMouseCapture();
        ApplyOpacity();
    }

    private static Geometry Freeze(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    private static class NativeMethods
    {
        public const uint SwpNoZOrder = 0x0004;
        public const uint SwpNoActivate = 0x0010;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
    }
}
