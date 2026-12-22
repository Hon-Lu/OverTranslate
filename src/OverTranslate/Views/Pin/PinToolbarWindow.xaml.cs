using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using NLog;
using OverTranslate.Services;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using FormsCursor = System.Windows.Forms.Cursor;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace OverTranslate.Views.Pin;

/// <summary>An owned, non-activating window. The image may pass clicks through, this bar never does.</summary>
public partial class PinToolbarWindow : Window
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private readonly PinWindow _pin;
    private readonly DispatcherTimer _confirmation = new() { Interval = TimeSpan.FromMilliseconds(PinCloseGuard.TimeoutMs) };
    private bool _syncing;
    private bool _cloaked;
    private bool _ignoreMore;
    private Point? _down;

    internal bool Busy => Options.IsOpen || IsMouseCaptureWithin;

    internal PinToolbarWindow(PinWindow pin)
    {
        _pin = pin;
        InitializeComponent();
        OpacityLevel.Minimum = PinLayout.MinOpacity * 100;
        SourceInitialized += (_, _) => WindowStyles.ApplyNoActivate(this);
        Loaded += (_, _) => Follow();
        MouseWheel += pin.Window_MouseWheel;
        _confirmation.Tick += (_, _) => CancelConfirmation();

        Labels.Attach(this, Bar);
        Labels.PrefersAbove = () => true;
        Labels.Add(Compare, () => Text(CompareKey));
        Labels.Add(Copy, () => Text("S.Pin.CopyImage"));
        Labels.Add(More, () => Text("S.Pin.More"));
        Labels.Add(CloseButton, () => Text(CloseKey(PinCloseSource.Toolbar)));
        More.MouseLeave += (_, _) => _ignoreMore = false;
    }

    private static string Text(string key) => LocalizationService.Get(key);
    private string CompareKey => _pin.ShowingSource ? "S.Toolbar.ShowTranslation" : "S.Toolbar.ShowSource";
    private string CloseKey(PinCloseSource source) =>
        _pin.Guard.Pending(Environment.TickCount64) == source ? "S.Pin.Confirm" : "S.Pin.Close";

    internal void Reveal()
    {
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }
        Follow();
        WindowStyles.SetClickThrough(this, false);
        Opacity = 1;
        if (_cloaked)
        {
            WindowScreenPresence.SetCloaked(new WindowInteropHelper(this).Handle, false);
            _cloaked = false;
        }
    }

    internal void Dismiss(bool beforeScreenshot)
    {
        // WPF fades a tooltip in its own HWND after the menu is gone. Keep it out of
        // the same frame as the bar when freezing the desktop.
        if (beforeScreenshot && Options.IsOpen)
        {
            foreach (var tip in AlwaysOnTop.OpenToolTips(Panel))
                WindowScreenPresence.SetCloaked(tip.Handle, true);
        }
        CloseMenu();
        CancelConfirmation();
        Labels.Hide();

        // Remain in the realtime session's exclusion list. Adding/removing an HWND invalidates
        // its captured frame, even if the only change was crossing the edge of a picture.
        Opacity = 0;
        WindowStyles.SetClickThrough(this, true);

        // Hiding an owned HWND can reorder its owner behind a different topmost app.
        // Cloak just the bar, leaving the picture and its position in the stack untouched.
        if (beforeScreenshot)
        {
            _cloaked = WindowScreenPresence.SetCloaked(new WindowInteropHelper(this).Handle, true);
            WindowScreenPresence.WaitForScreen();
        }
    }

    internal void Follow()
    {
        if (!IsVisible) return;
        Rectangle image = _pin.Bounds;
        var centre = PinLayout.Centre(image);
        double dpi = ScreenGeometry.ScaleAt(centre.X, centre.Y);
        var (full, close, edge, scale) = PinLayout.Toolbar(image.Size, dpi, _pin.HasTranslation);

        Compare.Visibility = VisibleIf(full && _pin.HasTranslation);
        Copy.Visibility = VisibleIf(full);
        CloseButton.Visibility = VisibleIf(close);
        MenuCompare.Visibility = VisibleIf(!full && _pin.HasTranslation);
        MenuCopy.Visibility = VisibleIf(!full);

        Bar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        int width = Math.Min(image.Width, (int)Math.Round(Bar.DesiredSize.Width * dpi * scale));
        int height = Math.Min(image.Height, (int)Math.Round(Bar.DesiredSize.Height * dpi * scale));
        int gap = (int)Math.Round(edge * dpi);
        int left = Math.Max(image.Left, image.Right - width - gap);
        int top = Math.Min(image.Bottom - height, image.Top + gap);
        ScreenGeometry.SetPhysicalBounds(this, new Rectangle(left, top, width, height));
        Refresh();
    }

    private static Visibility VisibleIf(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    internal void Refresh()
    {
        _syncing = true;
        try
        {
            Compare.IsChecked = _pin.ShowingSource;
            AutomationProperties.SetName(Compare, Text(CompareKey));
            MenuCompare.SetResourceReference(ContentControl.ContentProperty, CompareKey);
            UpdateCloseButtons();
            More.SetResourceReference(BackgroundProperty, _pin.PassThrough ? "AppAccentSubtle" : "ToolbarBg");
            More.SetResourceReference(ForegroundProperty, _pin.PassThrough ? "AppAccent" : "AppTextSecondary");
            Pass.IsChecked = _pin.PassThrough;
            Protect.IsChecked = _pin.Guard.Enabled;
            ZoomLevel.Minimum = Math.Min(PinLayout.MinScale, _pin.MaxScale) * 100;
            ZoomLevel.Maximum = _pin.MaxScale * 100;
            ZoomLevel.Value = _pin.Scale * 100;
            Percent.Content = SizeText;
            Minus.IsEnabled = ZoomLevel.Value > ZoomLevel.Minimum;
            Plus.IsEnabled = ZoomLevel.Value < ZoomLevel.Maximum;
            OpacityLevel.Value = _pin.Opacity * 100;
            OpacityText.Text = AlphaText;
        }
        finally { _syncing = false; }
    }

    private string SizeText => $"{_pin.Scale * 100:0.#}%";
    private string AlphaText => $"{_pin.Opacity * 100:0}%";

    internal void ShowLevel(bool opacity) => Labels.Flash(More,
        Text(opacity ? "S.Pin.Opacity" : "S.Pin.Size") + "  " + (opacity ? AlphaText : SizeText), success: false);

    private void Compare_Click(object sender, RoutedEventArgs e)
    {
        CloseMenu();
        _pin.Swap();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        CloseMenu();
        var target = Copy.IsVisible ? Copy : More;
        try
        {
            ClipboardWriter.SetImage(_pin.Picture);
            Labels.Flash(target, Text("S.Main.CopiedTitle"));
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Could not copy a desktop picture");
            Labels.Flash(target, Text("S.Pin.CopyFailed"), success: false);
        }
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (!_ignoreMore && !CloseMenu()) OpenMenu();
        _ignoreMore = false;
    }

    internal void OpenMenu()
    {
        CancelConfirmation();
        Labels.Hide();
        Refresh();
        Panel.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        Options.HorizontalOffset = Bar.ActualWidth - Panel.DesiredSize.Width;
        Options.IsOpen = true;
    }

    internal bool CloseMenu()
    {
        if (!Options.IsOpen) return false;
        Options.IsOpen = false;
        return true;
    }

    private void Options_Closed(object? sender, EventArgs e)
    {
        _ignoreMore = More.IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed;
        CancelConfirmation();
    }

    private void Panel_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) e.Handled = CloseMenu();
    }

    private void ZoomLevel_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_syncing && IsLoaded) _pin.Zoom(e.NewValue / 100);
    }

    private void OpacityLevel_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_syncing && IsLoaded) _pin.SetOpacity(e.NewValue / 100);
    }

    private void Smaller_Click(object sender, RoutedEventArgs e) => _pin.Zoom(_pin.Scale / 1.1);
    private void Larger_Click(object sender, RoutedEventArgs e) => _pin.Zoom(_pin.Scale * 1.1);

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (sender != Percent) CloseMenu();
        _pin.Zoom(1);
    }

    private void Center_Click(object sender, RoutedEventArgs e)
    {
        CloseMenu();
        _pin.ResetPosition();
    }

    private void Pass_Click(object sender, RoutedEventArgs e)
    {
        _pin.SetPassThrough(Pass.IsChecked == true);
        CloseMenu();
    }

    private void Protect_Click(object sender, RoutedEventArgs e)
    {
        _pin.Guard.Enabled = Protect.IsChecked == true;
        CancelConfirmation();
    }

    private void Close_Click(object sender, RoutedEventArgs e) =>
        _pin.RequestClose(sender == MenuClose ? PinCloseSource.Menu : PinCloseSource.Toolbar);

    internal void ShowConfirmation()
    {
        UpdateCloseButtons();
        _confirmation.Stop();
        if (_pin.Guard.Pending(Environment.TickCount64) is not { } pending) return;
        _confirmation.Start();
        if (pending == PinCloseSource.Toolbar)
            Labels.Flash(CloseButton, Text("S.Pin.Confirm"), success: false);
    }

    private void CancelConfirmation()
    {
        _confirmation.Stop();
        _pin.Guard.Cancel();
        UpdateCloseButtons();
    }

    private void UpdateCloseButtons()
    {
        var pending = _pin.Guard.Pending(Environment.TickCount64);
        AutomationProperties.SetName(CloseButton, Text(CloseKey(PinCloseSource.Toolbar)));
        CloseButton.SetResourceReference(ForegroundProperty,
            pending == PinCloseSource.Toolbar ? "AppError" : "AppTextSecondary");
        MenuClose.SetResourceReference(ContentControl.ContentProperty, CloseKey(PinCloseSource.Menu));
        MenuClose.SetResourceReference(ForegroundProperty, "AppError");
        MenuClose.SetResourceReference(ToolTipProperty, _pin.Guard.Enabled ? "S.Pin.ProtectHint" : "S.Pin.CloseHint");
    }

    // A very small image may be almost entirely under the bar. Allow a drag to take over
    // from the button, without clicking it on release.
    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        if (!Options.IsOpen && !_pin.PassThrough) _down = FormsCursor.Position;
    }

    private void Drag(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) { _down = null; return; }
        var cursor = FormsCursor.Position;
        if (_down is { } start)
        {
            if (Math.Abs(cursor.X - start.X) < 5 && Math.Abs(cursor.Y - start.Y) < 5) return;
            _down = null;
            // Moving capture from the button to the window can synchronously raise MouseMove.
            // Install the new offset before that first move can use a previous drag's offset.
            _pin.BeginDrag(start);
            if (!CaptureMouse()) return;
        }
        if (IsMouseCaptured) _pin.DragTo(cursor);
    }

    private void EndDrag(object sender, MouseButtonEventArgs e)
    {
        _down = null;
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _confirmation.Stop();
        Options.IsOpen = false;
        base.OnClosed(e);
    }
}
