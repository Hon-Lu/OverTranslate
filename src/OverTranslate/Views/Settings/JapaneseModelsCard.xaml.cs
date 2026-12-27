using System.Windows;
using OverTranslate.Services;
using OverTranslate.Services.Assets;
using OverTranslate.Services.Ocr;
using UserControl = System.Windows.Controls.UserControl;

namespace OverTranslate.Views.Settings;

public partial class JapaneseModelsCard : UserControl
{
    public JapaneseModelsCard()
    {
        InitializeComponent();
        HorizontalRow.Configure(vertical: false);
        VerticalRow.Configure(vertical: true);
        HorizontalRow.ErrorRaised += OnError;
        VerticalRow.ErrorRaised += OnError;

        Loaded += (_, _) =>
        {
            JapaneseModels.Changed += OnChanged;
            LocalizationService.LanguageChanged += OnChanged;
            Render();
        };
        Unloaded += (_, _) =>
        {
            JapaneseModels.Changed -= OnChanged;
            LocalizationService.LanguageChanged -= OnChanged;
        };
    }

    public event EventHandler<string>? ErrorRaised;

    private void OnError(object? sender, string message) => ErrorRaised?.Invoke(this, message);

    private void OnChanged(object? sender, EventArgs e) => Render();

    private void Render()
    {
        var horizontal = JapaneseModels.State(vertical: false);
        var vertical = JapaneseModels.State(vertical: true);
        Visibility = horizontal == JapaneseModelState.Hidden && vertical == JapaneseModelState.Hidden
            ? Visibility.Collapsed : Visibility.Visible;

        var bothMissing = CanDownload(horizontal) && CanDownload(vertical);
        DownloadAll.Visibility = bothMissing ? Visibility.Visible : Visibility.Collapsed;
        var accessible = AssetsRelocation.IsAccessible;
        if (bothMissing)
        {
            // Round once, after adding only the files still needed (including DirectML).
            var bytes = JapaneseModels.Horizontal.Store.TotalBytes + JapaneseModels.Vertical.Store.TotalBytes;
            DownloadAllText.Text = LocalizationService.Format("S.Settings.JapaneseDownloadAll", Math.Round(bytes / 1_000_000d));
            DownloadAll.IsEnabled = accessible;
        }
        BothEnabled.Visibility = horizontal == JapaneseModelState.Ready && vertical == JapaneseModelState.Ready
            ? Visibility.Visible : Visibility.Collapsed;
        HorizontalRow.Render(horizontal, bothMissing, accessible);
        VerticalRow.Render(vertical, bothMissing, accessible);
    }

    private static bool CanDownload(JapaneseModelState state) =>
        state is JapaneseModelState.NotDownloaded or JapaneseModelState.Outdated or JapaneseModelState.Failed;

    private void DownloadAll_Click(object sender, RoutedEventArgs e)
    {
        // No shared cancellation or rollback. Each row can finish, fail or retry on its own.
        if (CanDownload(JapaneseModels.State(vertical: false))) JapaneseModels.Horizontal.StartDownload();
        if (CanDownload(JapaneseModels.State(vertical: true))) JapaneseModels.Vertical.StartDownload();
    }
}
