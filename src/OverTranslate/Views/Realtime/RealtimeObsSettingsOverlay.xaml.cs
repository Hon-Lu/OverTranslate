using System.Windows;
using System.Windows.Input;
using OverTranslate.Services;
using TextBlock = System.Windows.Controls.TextBlock;
using UserControl = System.Windows.Controls.UserControl;

namespace OverTranslate.Views.Realtime;

public partial class RealtimeObsSettingsOverlay : UserControl
{
    public event EventHandler? Closed;

    public RealtimeObsSettingsOverlay() => InitializeComponent();

    public void Open()
    {
        var settings = SettingsService.Instance.Current.Realtime;
        Merge.IsChecked = settings.ObsOverlayEnabled;
        Compatibility.IsChecked = settings.ObsWindowCaptureCompatibility;
        UpdateSource();
        Visibility = Visibility.Visible;
        Body.ScrollToTop();
        CloseButton.Focus();
    }

    private void UpdateSource()
    {
        bool merged = Merge.IsChecked == true;
        var title = merged ? LocalizationService.Get("S.Window.RealtimeObs")
                           : LocalizationService.Format("S.Window.RealtimeBlock", 1);
        SourceExample.Text = $"[OverTranslate.exe]: {title}";
        WindowHint.SetResourceReference(TextBlock.TextProperty,
            merged ? "S.Realtime.Obs.MergedWindowHint" : "S.Realtime.Obs.WindowHint");
    }

    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        // Loading saved values before showing the dialog must not write the profile.
        if (!IsVisible) return;

        var settings = SettingsService.Instance.Current.Realtime;
        settings.ObsOverlayEnabled = Merge.IsChecked == true;
        settings.ObsWindowCaptureCompatibility = Compatibility.IsChecked == true;
        SettingsService.Instance.Save();
        UpdateSource();
    }

    private void Overlay_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private void Scrim_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == sender) Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Close()
    {
        Visibility = Visibility.Collapsed;
        Closed?.Invoke(this, EventArgs.Empty);
    }
}
