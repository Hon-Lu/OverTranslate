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
        // Align the card's right edge with the link. The outer 10 pixels hold its shadow.
        Guide.CustomPopupPlacementCallback = (popup, target, _) =>
        [
            new(new System.Windows.Point(target.Width - popup.Width + 10, target.Height - 5), PopupPrimaryAxis.Horizontal),
            new(new System.Windows.Point(target.Width - popup.Width + 10, 5 - popup.Height), PopupPrimaryAxis.Horizontal),
        ];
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
