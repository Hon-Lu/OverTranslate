using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Navigation;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Providers;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using UserControl = System.Windows.Controls.UserControl;

namespace OverTranslate.Views.Settings;

public partial class OpenAiCommunityOverlay : UserControl
{
    private sealed record Header(OpenAiPreset Preset, string Model, string Auth)
    {
        public string AccessibleName => $"{Preset.Name} · {Model} · {Auth}";
    }

    internal OpenAiPresetCatalog Catalog { get; set; } = OpenAiPresetCatalog.Default;
    internal Action<OpenAiSettings, Action, Action<string>> SaveProfiles { get; set; } = null!;
    internal event EventHandler? Closed;
    private CancellationTokenSource? _loading;
    private ToggleButton? _expanded;
    private OpenAiPresetImport? _preview;

    public OpenAiCommunityOverlay() => InitializeComponent();

    internal void Open()
    {
        Visibility = Visibility.Visible;
        Back.Focus();
        RefreshCatalog();
    }

    internal void Close()
    {
        _loading?.Cancel();
        ClearRows();
        Visibility = Visibility.Collapsed;
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => Close();
    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshCatalog();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    private void ClearRows()
    {
        Collapse();
        Rows.Children.Clear();
        Count.Text = "";
        ListBorder.Visibility = Retry.Visibility = Visibility.Collapsed;
        Scroller.ScrollToTop();
    }

    private async void RefreshCatalog()
    {
        _loading?.Cancel();
        using var loading = _loading = new CancellationTokenSource();
        ClearRows();
        Refresh.IsEnabled = false;
        Status.Text = LocalizationService.Get("S.Profiles.Loading");
        try
        {
            var result = await Catalog.LoadAsync(loading.Token);
            if (loading.IsCancellationRequested) return;
            ShowCatalog(result);
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested) { }
        catch (InvalidDataException)
        {
            if (loading.IsCancellationRequested) return;
            Status.Text = LocalizationService.Get("S.Profiles.Unavailable");
            Retry.Visibility = Visibility.Visible;
        }
        finally
        {
            if (ReferenceEquals(loading, _loading))
            {
                _loading = null;
                Refresh.IsEnabled = true;
            }
        }
    }

    private void ShowCatalog(OpenAiCatalogResult result)
    {
        var template = (DataTemplate)FindResource("CatalogHeader");
        var count = result.Profiles.Count;
        Count.Text = $"OverTranslate · {count}";
        Status.Text = result.OfflineSince is { } date
            ? LocalizationService.Format("S.Profiles.Offline", date.ToLocalTime().ToString("g"))
            : count == 0 ? LocalizationService.Get("S.Profiles.Empty") : "";
        foreach (var item in result.Profiles)
        {
            var button = (ToggleButton)template.LoadContent();
            button.DataContext = new Header(item, item.Model ?? OpenAiCompatibleProvider.RecommendedModel,
                LocalizationService.Get(item.RequiresKey ? "S.Profiles.OwnKey" : "S.Profiles.NoKey"));
            button.Click += Toggle_Click;
            Rows.Children.Add(button);
        }
        ListBorder.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Rows_SizeChanged(object sender, SizeChangedEventArgs e) =>
        Rows.Clip = new RectangleGeometry(new Rect(e.NewSize), 8, 8);

    private void Collapse()
    {
        if (_expanded != null) _expanded.IsChecked = false;
        _expanded = null;
        _preview = null;
        PersonalKey.Reset();
        More.IsChecked = false;
        Details.Visibility = Visibility.Collapsed;
        Rows.Children.Remove(Details);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _expanded?.Focus();
        Collapse();
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        var button = (ToggleButton)sender;
        var open = button.IsChecked == true;
        Collapse();
        if (!open) return;
        _expanded = button;
        var item = ((Header)button.DataContext).Preset;
        _preview = OpenAiPresetImport.Prepare(item, SettingsService.Instance.Current.OpenAi);
        var profile = _preview.Preview;
        var endpoint = OpenAiCompatibleProvider.BuildEndpoint(profile.BaseUrl);
        var kind = _preview.Kind;
        Provider.Text = item.Provider;
        Docs.NavigateUri = new Uri(item.Documentation);
        Docs.ToolTip = Docs.NavigateUri.IdnHost;
        Model.Text = profile.Model + " · " + LocalizationService.Get(
            profile.Batch ? "S.Settings.OpenAiModeBatch" : "S.Settings.OpenAiModeSegment");
        KeyRow.Visibility = item.RequiresKey && kind is OpenAiImportKind.Add or OpenAiImportKind.SaveCopy
            ? Visibility.Visible : Visibility.Collapsed;
        FullAddress.Text = endpoint.AbsoluteUri;
        Parameters.Text = string.Join("\n",
            $"{item.Id} · r{item.Revision}",
            $"{LocalizationService.Get("S.Settings.OpenAiTimeout")} · {OpenAiCompatibleProvider.TimeoutSecondsFor(profile.TimeoutSeconds)} {LocalizationService.Get("S.Settings.OpenAiTimeoutUnit")}",
            Parameter("S.Settings.Temperature", profile.TemperatureEnabled, profile.Temperature),
            Parameter("S.Settings.TopP", profile.TopPEnabled, profile.TopP),
            Parameter("S.Settings.Seed", profile.SeedEnabled, profile.Seed),
            LocalizationService.Get("S.Settings.ThinkingOff") + " · " + (profile.ThinkingOff ? "reasoning_effort = none" : LocalizationService.Get("S.Profiles.Omit")));
        Prompt.Text = profile.Template.Length > 0 ? profile.Template : OpenAiCompatibleProvider.DefaultTemplate(profile.Batch);
        Prompt.FlowDirection = Layout.TextDirection.Of(Prompt.Text, LocalizationService.Current);
        Prompt.ScrollToHome();
        Privacy.Text = LocalizationService.Format("S.Profiles.Privacy", endpoint.Authority);
        Notice.Text = kind switch
        {
            OpenAiImportKind.Full => LocalizationService.Get("S.Profiles.Full"),
            OpenAiImportKind.Conflict => LocalizationService.Get("S.Profiles.Conflict"),
            OpenAiImportKind.SaveCopy => LocalizationService.Format("S.Profiles.Keep", _preview.Previous!.Name) +
                (_preview.Differences.Count > 0 ? "\n" + string.Join(" · ", _preview.Differences.Select(LocalizationService.Get)) : ""),
            OpenAiImportKind.UseExisting => LocalizationService.Format("S.Profiles.Existing", _preview.Previous!.Name),
            _ => "",
        };
        Error.Text = "";
        Apply.Content = LocalizationService.Get(kind switch
        {
            OpenAiImportKind.Full => "S.Profiles.Manage",
            OpenAiImportKind.UseExisting => "S.Profiles.Switch",
            OpenAiImportKind.SaveCopy => "S.Profiles.CopyUse",
            _ => "S.Profiles.AddUse",
        });
        Apply.Visibility = kind == OpenAiImportKind.Conflict ? Visibility.Collapsed : Visibility.Visible;
        UpdateApply();
        Rows.Children.Insert(Rows.Children.IndexOf(button) + 1, Details);
        Details.Visibility = Visibility.Visible;
        Scroller.UpdateLayout();
        button.BringIntoView(new Rect(0, 0, button.ActualWidth, Math.Min(Scroller.ViewportHeight,
            button.ActualHeight + Details.ActualHeight)));
    }

    private static string Parameter(string name, bool enabled, double value) =>
        LocalizationService.Get(name) + " · " +
        (enabled ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) : LocalizationService.Get("S.Profiles.Omit"));

    private void PersonalKey_SecretChanged(object? sender, EventArgs e) => UpdateApply();
    private void UpdateApply() => Apply.IsEnabled = KeyRow.Visibility != Visibility.Visible ||
        !string.IsNullOrWhiteSpace(PersonalKey.Secret) && !PersonalKey.Secret.Any(char.IsControl);

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_preview == null || _expanded?.DataContext is not Header header) return;
        if (_preview.Kind == OpenAiImportKind.Full) { Close(); return; }
        var library = SettingsService.Instance.Current.OpenAi;
        var current = OpenAiPresetImport.Prepare(header.Preset, library);
        if (current.Kind != _preview.Kind || current.Previous != _preview.Previous)
        {
            Error.Text = LocalizationService.Get("S.Profiles.Conflict");
            return;
        }
        var next = current.Apply(library, PersonalKey.Secret);
        if (next != null) SaveProfiles(next, Close, message => { Error.Text = message; Apply.Focus(); });
    }

    private void Docs_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (e.Uri != Docs.NavigateUri) return;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { Error.Text = e.Uri.AbsoluteUri; }
    }
}
