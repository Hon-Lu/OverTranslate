using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NLog;
using OverTranslate.Services;
// WinForms and System.Drawing are global usings in this project (UseWindowsForms), and both carry
// types this file names — so the WPF ones are aliased explicitly, as the other capture windows do.
using Key = System.Windows.Input.Key;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Keyboard = System.Windows.Input.Keyboard;
using ModifierKeys = System.Windows.Input.ModifierKeys;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using MouseButtonState = System.Windows.Input.MouseButtonState;
using MouseWheelEventArgs = System.Windows.Input.MouseWheelEventArgs;
using Screen = System.Windows.Forms.Screen;

namespace OverTranslate.Views.Pin;

/// <summary>
/// 貼圖: a captured picture left on the desktop as a window of its own, above the rest.
/// </summary>
/// <remarks>
/// The few things a reference picture needs: drag to move, the wheel rescales, Ctrl + wheel
/// adjusts opacity, Esc or the right-click menu closes it. Shown without activation, so putting
/// the picture up does not pull focus off whatever the user is answering against.
/// </remarks>
public partial class PinWindow : Window
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private const double MinScale    = 0.25;
    private const double MaxScale    = 4.0;
    private const double ScaleStep   = 1.1;
    private const double MinOpacity  = 0.2;
    private const double OpacityStep = 0.1;

    private readonly BitmapSource _image;

    // Where the selection was, in physical pixels — the pin opens there, where the eye left it.
    private readonly System.Windows.Rect _startBounds;

    private double _scale = 1.0;

    // Physical pixels per DIP on the monitor the pin is on. One bitmap pixel is one physical pixel
    // at 100%, not one DIP: on a 175% display a DIP is 1.75 of them, and sizing by DIP straight
    // would show the picture that much larger than what was captured.
    private double _dpiScale = 1.0;

    /// <param name="image">The frozen picture to pin; 96 DPI, so its bitmap is in screen pixels.</param>
    /// <param name="selectionBounds">The selection the picture came from, in physical pixels.</param>
    public PinWindow(BitmapSource image, System.Windows.Rect selectionBounds)
    {
        _image = image;
        _startBounds = selectionBounds;

        InitializeComponent();
        PinImage.Source = image;
        ApplyScale();

        Loaded += (_, _) =>
        {
            _dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            ApplyScale();
            PositionAtStart();
        };
    }

    /// <summary>
    /// The pin was moved onto a monitor at another scale: re-size so it is the same number of
    /// physical pixels it was at 100% there.
    /// </summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _dpiScale = newDpi.DpiScaleX;
        ApplyScale();
    }

    /// <summary>
    /// Puts the pin where the selection was, clamped to the work area of the monitor it is on.
    /// </summary>
    /// <remarks>
    /// Physical pixels throughout, as the toolbar and the capture window do: the window is sized
    /// in DIP and converted with the scale of the monitor under the selection, because WPF's own
    /// Left/Top would be converted with the scale of whichever monitor it happened to be created
    /// on, which on a mixed-DPI desktop is not the one the selection was on.
    /// </remarks>
    private void PositionAtStart()
    {
        UpdateLayout();

        int centreX = (int)(_startBounds.Left + _startBounds.Width  / 2);
        int centreY = (int)(_startBounds.Top  + _startBounds.Height / 2);
        double scale = ScreenGeometry.ScaleAt(centreX, centreY);
        var wa = Screen.FromPoint(new System.Drawing.Point(centreX, centreY)).WorkingArea;

        int width  = (int)Math.Ceiling(ActualWidth  * scale);
        int height = (int)Math.Ceiling(ActualHeight * scale);

        // Kept a little off the edge: a picture resting against the edge of the screen reads as cut off.
        int margin  = (int)Math.Ceiling(8 * scale);
        int minLeft = wa.Left + margin;
        int maxLeft = Math.Max(minLeft, wa.Right  - width  - margin);
        int minTop  = wa.Top  + margin;
        int maxTop  = Math.Max(minTop,  wa.Bottom - height - margin);

        int left = Math.Clamp((int)Math.Round(_startBounds.Left), minLeft, maxLeft);
        int top  = Math.Clamp((int)Math.Round(_startBounds.Top),  minTop,  maxTop);

        ScreenGeometry.MoveToPhysical(this, left, top);
    }

    private void ApplyScale()
    {
        // The picture is _scale screen pixels per bitmap pixel; at 100% one bitmap pixel is one
        // physical pixel, and one DIP is _dpiScale of those on this monitor. Width and Height are
        // DIP, so the two factors go in opposite directions. SizeToContent resizes the window
        // around what is laid out.
        PinImage.Width  = _image.PixelWidth  * _scale / _dpiScale;
        PinImage.Height = _image.PixelHeight * _scale / _dpiScale;

        // At 100% every bitmap pixel lands on a screen pixel and the nearest one is the right one;
        // at any other scale the picture is being resampled anyway and the smooth filter reads better.
        RenderOptions.SetBitmapScalingMode(
            PinImage, _scale == 1.0 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Double-click back to 100%: what was zoomed in to read comes back to the size it came from.
        if (e.ClickCount == 2)
        {
            ResetScale();
            return;
        }

        // DragMove only works while the button is down; a press without it would throw.
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
    }

    private void Window_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            // Ctrl + wheel: opacity. Never fully invisible — a pin nobody can see is a pin nobody
            // knows is there to close.
            Opacity = Math.Clamp(Opacity + (e.Delta > 0 ? OpacityStep : -OpacityStep), MinOpacity, 1.0);
        }
        else
        {
            _scale = Math.Clamp(_scale * (e.Delta > 0 ? ScaleStep : 1 / ScaleStep), MinScale, MaxScale);
            ApplyScale();
        }

        e.Handled = true;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private void ResetScale()
    {
        _scale = 1.0;
        ApplyScale();
    }

    private void CopyImage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ClipboardWriter.SetImage(_image);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Pinning: copying the image failed");
        }
    }

    private void ResetSize_Click(object sender, RoutedEventArgs e) => ResetScale();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
