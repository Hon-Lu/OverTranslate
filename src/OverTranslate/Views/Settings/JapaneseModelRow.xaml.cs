using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Ocr.Manga;
using UserControl = System.Windows.Controls.UserControl;

namespace OverTranslate.Views.Settings;

public partial class JapaneseModelRow : UserControl
{
    private bool _vertical;
    private OcrLanguagePack Pack => _vertical ? JapaneseModels.Vertical : JapaneseModels.Horizontal;

    public JapaneseModelRow()
    {
        InitializeComponent();
        Loaded += (_, _) => Pack.Changed += OnProgress;
        Unloaded += (_, _) => Pack.Changed -= OnProgress;
    }

    internal event EventHandler<string>? ErrorRaised;

    internal void Configure(bool vertical)
    {
        _vertical = vertical;
        var direction = vertical ? "Vertical" : "Horizontal";
        var uri = new Uri($"pack://application:,,,/OverTranslate;component/Resources/Ocr/Japanese{direction}.png");
        // Extra sky and track in the artwork allow the row to grow without stretching the glyphs.
        Preview.Background = new ImageBrush(new BitmapImage(uri))
        {
            Stretch = Stretch.UniformToFill,
            AlignmentY = vertical ? AlignmentY.Center : AlignmentY.Bottom,
        };
        Preview.MinHeight = vertical ? 136 : 108;
        Title.SetResourceReference(TextBlock.TextProperty, vertical ? "S.Settings.JapaneseVertical" : "S.Settings.JapaneseHorizontal");
        Description.SetResourceReference(TextBlock.TextProperty,
            vertical ? "S.Settings.JapaneseVerticalDesc" : "S.Settings.JapaneseHorizontalDesc");
        CpuBadge.Visibility = vertical ? Visibility.Collapsed : Visibility.Visible;
        if (vertical)
            DeviceSwitch.SetLabels("S.Settings.MangaModelsDeviceGpu", "S.Settings.MangaModelsDeviceCpu");
    }

    internal void Render(JapaneseModelState state, bool bothMissing, bool accessible)
    {
        Visibility = state == JapaneseModelState.Hidden ? Visibility.Collapsed : Visibility.Visible;
        if (state == JapaneseModelState.Hidden) return;
        var installed = state is JapaneseModelState.Ready or JapaneseModelState.Disabled or JapaneseModelState.Unusable;
        var downloading = state == JapaneseModelState.Downloading;
        var missing = !installed && !downloading;
        Download.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        Progress.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        Manage.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;

        var name = LocalizationService.Get(_vertical ? "S.Settings.JapaneseVertical" : "S.Settings.JapaneseHorizontal");
        if (missing)
        {
            Download.Style = (Style)FindResource(bothMissing ? "FlatButton" : "AccentButton");
            Download.IsEnabled = accessible;
            Download.Content = state == JapaneseModelState.Failed
                ? LocalizationService.Get("S.Settings.MangaModelsRetry")
                : LocalizationService.Format("S.Settings.MangaModelsDownload", Math.Round(Pack.Store.TotalBytes / 1_000_000d));
            AutomationProperties.SetName(Download, $"{name} · {Download.Content}");
        }
        if (downloading)
        {
            AutomationProperties.SetName(Cancel, $"{name} · {LocalizationService.Get("S.Settings.MangaModelsCancel")}");
            UpdateProgress();
        }
        if (installed)
        {
            EnabledSwitch.IsChecked = state != JapaneseModelState.Disabled;
            EnabledSwitch.IsEnabled = !_vertical || state != JapaneseModelState.Unusable;
            SwitchLabel.Text = LocalizationService.Get(state switch
            {
                JapaneseModelState.Disabled => "S.Settings.MangaModelsDisabled",
                JapaneseModelState.Unusable => "S.Settings.MangaModelsNoGpu",
                _ => "S.Settings.JapaneseEnabled",
            });
            AutomationProperties.SetName(Delete, $"{name} · {LocalizationService.Get("S.Settings.MangaModelsDelete")}");
        }

        if (_vertical && AppServices.Ocr.Manga is { } manga) RenderDevice(manga);
        var message = missing && !accessible ? LocalizationService.Get("S.Assets.StoreUnreachable")
            : state switch
            {
                JapaneseModelState.Outdated => LocalizationService.Get("S.Settings.MangaModelsUpdated"),
                JapaneseModelState.Failed => Pack.FailureText,
                JapaneseModelState.Unusable => UnavailableReason(),
                _ => null,
            };
        Message.Text = message;
        Message.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderDevice(MangaOcrEngine manga)
    {
        DeviceRow.Visibility = Visibility.Visible;
        var supported = manga.GpuProblem is null;
        var cpu = manga.RunsOn == MangaModelDevice.Cpu;
        DeviceSwitch.SetPartEnabled(0, supported);
        DeviceSwitch.IsSecondSelected = cpu;
        var info = LocalizationService.Get(!supported ? "S.Settings.MangaModelsDesc2Unsupported"
            : cpu ? "S.Settings.MangaModelsDesc2Cpu" : "S.Settings.MangaModelsDesc2");
        DeviceInfo.ToolTip = info;
        AutomationProperties.SetName(DeviceInfo, info);
    }

    private string UnavailableReason()
    {
        if (!_vertical) return LocalizationService.Get("S.Settings.OverOcrUnavailable");
        var manga = AppServices.Ocr.Manga;
        var adapter = manga?.RunsOn == MangaModelDevice.Cpu
            ? LocalizationService.Get("S.Settings.MangaModelsDeviceCpu") : manga?.AdapterName ?? "GPU";
        return LocalizationService.Format(manga?.Unavailable == MangaUnavailable.ReadFailed
            ? "S.Settings.MangaModelsReasonReadFailed" : "S.Settings.MangaModelsReasonLoadFailed", adapter);
    }

    private void OnProgress(object? sender, EventArgs e)
    {
        if (Pack.IsDownloading) UpdateProgress();
    }

    private void UpdateProgress()
    {
        ProgressText.Text = LocalizationService.Format("S.Settings.MangaModelsProgress",
            Math.Round(Pack.Store.DownloadedBytes / 1_000_000d), Math.Round(Pack.Store.TotalBytes / 1_000_000d), Pack.Percent);
        Completed.Width = new GridLength(Pack.Percent, GridUnitType.Star);
        Remaining.Width = new GridLength(100 - Pack.Percent, GridUnitType.Star);
    }

    private void DeviceSwitch_SelectionChanged(object? sender, bool second) =>
        SettingsService.Instance.UpdateJapaneseModelOptions(device: second ? MangaModelDevice.Cpu : MangaModelDevice.Gpu);

    private void EnabledSwitch_Click(object sender, RoutedEventArgs e)
    {
        var enabled = EnabledSwitch.IsChecked == true;
        if (_vertical) SettingsService.Instance.UpdateJapaneseModelOptions(useMangaModels: enabled);
        else SettingsService.Instance.UpdateJapaneseModelOptions(useOverOcr: enabled);
    }

    private void Download_Click(object sender, RoutedEventArgs e) => Pack.StartDownload();

    private void Cancel_Click(object sender, RoutedEventArgs e) => Pack.CancelDownload();

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_vertical) AppServices.Ocr.Manga?.ReleaseNow();
            Pack.Delete();
            if (!_vertical) SettingsService.Instance.UpdateJapaneseModelOptions(useOverOcr: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ErrorRaised?.Invoke(this, LocalizationService.Format("S.Settings.MangaModelsDeleteFailed", ex.Message));
        }
    }
}
