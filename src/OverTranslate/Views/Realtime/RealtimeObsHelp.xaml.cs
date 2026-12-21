using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using OverTranslate.Services;
using UserControl = System.Windows.Controls.UserControl;

namespace OverTranslate.Views.Realtime;

public partial class RealtimeObsHelp : UserControl
{
    public RealtimeObsHelp()
    {
        InitializeComponent();
        // WPF measures a custom offset from the target's leading edge in screen pixels.
        Guide.CustomPopupPlacementCallback = (popup, target, _) =>
        {
            // Align the visible card, excluding the shadow margin on the outer grid.
            var card = (FrameworkElement)Guide.Child;
            var inset = card.Margin.Left * System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
            var x = (FlowDirection == System.Windows.FlowDirection.RightToLeft
                ? -target.Width
                : target.Width - popup.Width) - inset;
            return
            [
                new(new System.Windows.Point(x, target.Height - 5), PopupPrimaryAxis.Horizontal),
                new(new System.Windows.Point(x, 5 - popup.Height), PopupPrimaryAxis.Horizontal),
            ];
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible) HelpButton.IsChecked = false; };

        Compatibility.IsChecked = SettingsService.Instance.Current.Realtime.ObsWindowCaptureCompatibility;
        Compatibility.Checked += Compatibility_Changed;
        Compatibility.Unchecked += Compatibility_Changed;
    }

    private void Guide_Opened(object sender, EventArgs e)
    {
        BlockExample.Text = LocalizationService.Format("S.Window.RealtimeBlock", 1);
        CloseButton.Focus();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseGuide();

    private void Guide_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseGuide();
    }

    private void CloseGuide()
    {
        HelpButton.IsChecked = false;
        HelpButton.Focus();
    }

    private void Compatibility_Changed(object sender, RoutedEventArgs e)
    {
        SettingsService.Instance.Current.Realtime.ObsWindowCaptureCompatibility = Compatibility.IsChecked == true;
        SettingsService.Instance.Save();
    }
}
