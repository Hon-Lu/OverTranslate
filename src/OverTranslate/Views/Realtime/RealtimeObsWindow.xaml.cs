using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using OverTranslate.Services;
using Rectangle = System.Drawing.Rectangle;

namespace OverTranslate.Views.Realtime;

/// <summary>
/// One monitor-sized, transparent capture source for OBS. It displays the actual translation
/// visuals in place of their individual windows, so no frame polling, copies or second rendering
/// of the translation are needed. Its size and handle survive reframing and language changes.
/// </summary>
public partial class RealtimeObsWindow : Window
{
    private readonly Rectangle _screen;
    private readonly bool _obsWindowCaptureCompatibility;

    public RealtimeObsWindow(Rectangle screen, bool obsWindowCaptureCompatibility = false)
    {
        _screen = screen;
        _obsWindowCaptureCompatibility = obsWindowCaptureCompatibility;
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowStyles.ApplyClickThrough(this, noActivate: !_obsWindowCaptureCompatibility);
        ScreenGeometry.PinPhysicalBounds(this, _screen);
    }

    internal void Add(RealtimeBlockWindow block)
    {
        // Read the scale of the actual HWND after placement. Both rectangles are desktop
        // pixels, including on a monitor to the left of or above the primary display.
        var dpi = VisualTreeHelper.GetDpi(this);
        var bounds = block.DisplayBounds;
        var viewport = block.TakeTranslationLayer();
        Canvas.SetLeft(viewport, (bounds.Left - _screen.Left) / dpi.DpiScaleX);
        Canvas.SetTop(viewport, (bounds.Top - _screen.Top) / dpi.DpiScaleY);
        viewport.Width = bounds.Width / dpi.DpiScaleX;
        viewport.Height = bounds.Height / dpi.DpiScaleY;
        Blocks.Children.Add(viewport);
    }

    // Hiding the HWND can leave the last captured frame on air. Keep it alive and send
    // transparent pixels when the source is off screen or a screenshot is in progress.
    internal void SetSuppressed(bool suppressed) =>
        Blocks.Visibility = suppressed ? Visibility.Hidden : Visibility.Visible;

    // A shortcut can read the desktop synchronously, before WPF has painted the clear
    // frame. Cloak for the same DWM flush as the controls while WGC keeps receiving frames.
    // If DWM refuses, the caller hides this window together with the other layers.
    internal bool CloakForCapture()
    {
        SetSuppressed(true);
        return WindowScreenPresence.SetCloaked(new WindowInteropHelper(this).Handle, cloaked: true);
    }

    internal void RestoreAfterCapture()
    {
        if (IsVisible)
            WindowScreenPresence.SetCloaked(new WindowInteropHelper(this).Handle, cloaked: false);
        else
            Show();
        SetSuppressed(false);
    }

    internal void Clear()
    {
        Blocks.Children.Clear();
        SetSuppressed(false);
    }
}
