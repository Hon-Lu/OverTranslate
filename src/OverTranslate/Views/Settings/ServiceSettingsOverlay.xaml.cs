using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Navigation;
using System.Windows.Threading;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Providers;
// UseWindowsForms puts System.Windows.Forms in the implicit usings, so these names collide
using UserControl = System.Windows.Controls.UserControl;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Size = System.Windows.Size;
using RadioButton = System.Windows.Controls.RadioButton;
using Button = System.Windows.Controls.Button;

namespace OverTranslate.Views.Settings;

/// <summary>Service configuration, including the OpenAI profile library.</summary>
public partial class ServiceSettingsOverlay : UserControl
{
    private static readonly Duration FadeDuration = new(TimeSpan.FromMilliseconds(140));

    // Typing shouldn't hit the disk on every keystroke; the value is written once typing pauses.
    private static readonly TimeSpan EditDebounce = TimeSpan.FromMilliseconds(600);

    private readonly DispatcherTimer _apiKeyDebounce;

    /// <summary>True while the controls are being populated, so initialization never writes back.</summary>
    private bool _loading;

    /// <summary>Which service is on screen. Decides which panel is shown and what the title says.</summary>
    private TranslationProvider _provider = TranslationProvider.DeepL;

    /// <summary>Raised once the panel has been dismissed, so the page behind it can re-read what changed.</summary>
    public event EventHandler? Closed;

    public ServiceSettingsOverlay()
    {
        InitializeComponent();

        _apiKeyDebounce = new DispatcherTimer { Interval = EditDebounce };
        _apiKeyDebounce.Tick += (_, _) =>
        {
            _apiKeyDebounce.Stop();
            Persist(s => s.ApiKey = ApiKeyBox.Secret.Trim());
        };

        PromptEditor.SaveProfiles = CommitProfiles;
        Community.SaveProfiles = CommitProfiles;
        PromptEditor.Closed += (_, _) => ReturnToList();
        Community.Closed += (_, _) => ReturnToList();

        LocalAiPanel.DeleteModelRequested += (_, model) => LocalAiDelete.Open(model);
        LocalAiDelete.Deleted += (_, model) => LocalAiPanel.OnModelDeleted(model);
        LocalAiDelete.Closed += (_, _) => Focus();
    }

    // ── Open / close ─────────────────────────────────────────────────────────

    public void Open(TranslationProvider provider)
    {
        _provider = provider;
        LibraryError.Visibility = Visibility.Collapsed;
        BodyScroll.ScrollToTop();
        LoadSettings();

        Visibility = Visibility.Visible;

        // The panel is only listening while it is on screen, and the settings page behind it
        // re-reads the same strings on its own.
        LocalizationService.LanguageChanged += OnLanguageChanged;

        // WPF switches text off pixel snapping as soon as it detects the text is being animated,
        // then ramps snapping back on over roughly a second once the motion stops — see
        // AboutOverlay.Open for why the card is cached as a bitmap for the length of the scale.
        Card.CacheMode = new BitmapCache { SnapsToDevicePixels = true };

        var fade = new DoubleAnimation { From = 0, To = 1, Duration = FadeDuration };
        fade.Completed += (_, _) => ReleaseAnimations();
        BeginAnimation(OpacityProperty, fade);

        var grow = new DoubleAnimation
        {
            From = 0.96, To = 1,
            Duration = FadeDuration,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);

        // Focus lets the control receive Escape without the page underneath stealing it
        Focus();
    }

    public void Close()
    {
        if (StopLayer.Visibility == Visibility.Visible) { FinishStop(false); return; }
        if (PromptEditor.Visibility == Visibility.Visible) { PromptEditor.RequestClose(); return; }
        if (Community.Visibility == Visibility.Visible) { Community.Close(); return; }
        FlushPendingEdits();
        LocalAiPanel.Close();
        LocalAiDelete.Dismiss();

        LocalizationService.LanguageChanged -= OnLanguageChanged;

        var fade = new DoubleAnimation { From = 1, To = 0, Duration = FadeDuration };
        fade.Completed += (_, _) =>
        {
            Visibility = Visibility.Collapsed;
            ReleaseAnimations();
            Closed?.Invoke(this, EventArgs.Empty);
        };
        BeginAnimation(OpacityProperty, fade);
    }

    // DoubleAnimation defaults to FillBehavior.HoldEnd, so the animated properties stay under the
    // animation clock's control long after the animation has visually finished. Handing them back
    // to their owners drops the intermediate composition layer as soon as the transition is over.
    private void ReleaseAnimations()
    {
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;

        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        CardScale.ScaleX = 1;
        CardScale.ScaleY = 1;

        Card.CacheMode = null;
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private void Scrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => Close();

    // Clicks inside the card must not bubble up to the scrim's dismiss handler
    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    // ── Loading ──────────────────────────────────────────────────────────────

    private void LoadSettings()
    {
        _loading = true;
        try
        {
            var s = SettingsService.Instance.Current;

            // Not named after the provider: 「(本地)」 is there to tell it apart in the menus, and in
            // this dialog's own title it would only be in the way.
            TitleText.Text = _provider switch
            {
                TranslationProvider.OpenAI => LocalizationService.Get("S.Profiles.Title"),
                TranslationProvider.LocalAI => LocalizationService.Get("S.LocalAi.DialogTitle"),
                _ => LocalizationService.Format("S.Settings.ServiceDialogTitle", LanguageData.GetProviderDisplay(_provider)),
            };

            var deepL = _provider == TranslationProvider.DeepL;
            var localAi = _provider == TranslationProvider.LocalAI;
            DeepLPanel.Visibility = deepL ? Visibility.Visible : Visibility.Collapsed;
            OpenAiPanel.Visibility = deepL || localAi ? Visibility.Collapsed : Visibility.Visible;
            LocalAiPanel.Visibility = localAi ? Visibility.Visible : Visibility.Collapsed;
            if (localAi) LocalAiPanel.Open();

            Card.Width = deepL ? 460 : 640;

            if (deepL) ApiKeyBox.Reset(s.ApiKey);

            var profiles = _provider == TranslationProvider.OpenAI;
            ProfileFooter.Visibility = profiles ? Visibility.Visible : Visibility.Collapsed;
            AutoSaveHint.Visibility = profiles ? Visibility.Collapsed : Visibility.Visible;
            if (profiles) LoadPromptLibrary(s);

            // Set here rather than in XAML because the guide has a copy per interface language, and
            // LoadSettings is what runs again when that language changes — see OnLanguageChanged.
            OllamaGuideLink.NavigateUri = new Uri(DocumentationLinks.OllamaGuide);
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>
    /// Re-renders the text this panel composes in code: the title,
    /// the built-in row's name and the label on the add row.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e) => LoadSettings();

    // ── Persistence ──────────────────────────────────────────────────────────

    private void Persist(Action<AppSettings> apply)
    {
        if (_loading) return;
        apply(SettingsService.Instance.Current);
        SettingsService.Instance.Save();
    }

    /// <summary>Writes out whatever is still waiting on a debounce timer.</summary>
    private void FlushPendingEdits()
    {
        if (_apiKeyDebounce.IsEnabled)
        {
            _apiKeyDebounce.Stop();
            Persist(s => s.ApiKey = ApiKeyBox.Secret.Trim());
        }
    }

    // ── DeepL ────────────────────────────────────────────────────────────────

    private void ApiKeyBox_SecretChanged(object? sender, EventArgs e)
    {
        if (_loading) return;
        _apiKeyDebounce.Stop();
        _apiKeyDebounce.Start();
    }

    private sealed record PromptPresetRow(string Id, string Name, bool IsSelected, string Description,
        string Summary, bool CopyEnabled)
    {
        public Visibility ActiveVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;
        public Visibility EditVisibility => Id.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CopyVisibility => Id.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal enum ProfileTagKind { ReadOnly, Segment, Batch, CustomPrompt }

    /// <summary>
    /// The tags a row carries: 唯讀 on the built-in one, the way it sends — 標準 or 整批 — on every
    /// one, and 自訂提示詞 when its template is the user's own rather than the default. The way is on
    /// every row rather than only on 整批: with nothing on the others, which way they send was left
    /// to be inferred from a missing tag.
    /// </summary>
    /// <remarks>
    /// The template is the user's own exactly when it is stored: a box saved as the default is stored
    /// empty — see <see cref="OpenAiCompatibleProvider.TemplateToStore"/> — so nothing is compared.
    /// </remarks>
    internal static IReadOnlyList<ProfileTagKind> TagsFor(OpenAiModelProfile profile, bool builtIn)
    {
        var tags = new List<ProfileTagKind>();
        if (builtIn) tags.Add(ProfileTagKind.ReadOnly);
        tags.Add(profile.Batch ? ProfileTagKind.Batch : ProfileTagKind.Segment);
        if (profile.Template.Trim().Length > 0) tags.Add(ProfileTagKind.CustomPrompt);
        return tags;
    }

    /// <summary>
    /// The parameters a setting sends, as one line — "Temperature 0.7 · Top P 0.6 · Seed 42" — in the
    /// editor's order, or empty when it sends none of them.
    /// </summary>
    /// <param name="label">Looks a string up by key, so a test can run without the dictionaries.</param>
    /// <remarks>
    /// Only what is sent. A parameter switched off is simply missing, which is what it is in the
    /// request; the editor is where the full set is read.
    /// </remarks>
    internal static string ParameterSummary(OpenAiModelProfile profile, Func<string, string> label)
    {
        var parts = new List<string>();
        if (profile.ThinkingOff) parts.Add(label("S.Settings.ThinkingOff"));
        if (profile.TemperatureEnabled) parts.Add($"{label("S.Settings.Temperature")} {Number(profile.Temperature)}");
        if (profile.TopPEnabled) parts.Add($"{label("S.Settings.TopP")} {Number(profile.TopP)}");
        if (profile.SeedEnabled) parts.Add($"{label("S.Settings.Seed")} {profile.Seed.ToString(CultureInfo.InvariantCulture)}");
        return string.Join(" · ", parts);

        static string Number(double value) => value.ToString("G", CultureInfo.InvariantCulture);
    }

    private static PromptPresetRow Row(OpenAiModelProfile profile, string id, string name, bool selected, bool canAdd)
    {
        var model = profile.Model.Trim();
        if (model.Length == 0) model = LocalizationService.Get("S.Settings.ModelRequired");
        var address = string.IsNullOrWhiteSpace(profile.BaseUrl) ? OpenAiCompatibleProvider.DefaultBaseUrl : profile.BaseUrl;
        var endpoint = OverTranslate.Translation.OpenAi.OpenAiChatEndpoint.Resolve(address);
        var host = endpoint?.Authority ?? LocalizationService.Get("S.Error.OpenAiBadUrl");
        if (endpoint is { IsLoopback: true, Port: 11434 }) host = LocalizationService.Get("S.Profiles.Local");
        var description = $"{host} · {model}";
        var tags = TagsFor(profile, id.Length == 0).Select(kind => LocalizationService.Get(kind switch
        {
            ProfileTagKind.ReadOnly => "S.Settings.PromptReadOnly",
            ProfileTagKind.Segment => "S.Settings.OpenAiModeSegment",
            ProfileTagKind.Batch => "S.Settings.OpenAiModeBatch",
            _ => "S.Settings.ProfileTagCustomPrompt",
        }));
        var parameters = ParameterSummary(profile, LocalizationService.Get);
        var summary = $"{description}\n{string.Join(" · ", tags)}";
        if (parameters.Length > 0) summary += "\n" + parameters;
        return new(id, name, selected, description, summary, canAdd);
    }

    private void LoadPromptLibrary(AppSettings s)
    {
        var profiles = s.OpenAi.Profiles;
        var selectedId = s.OpenAi.SelectedProfileId;

        // An id naming a profile that is no longer there comes up as the built-in row, which is what
        // the provider uses in the same situation. Not corrected in the file here — checking that
        // row writes it back, and nothing reads the stale value in between.
        if (selectedId.Length > 0 && profiles.All(p => p.Id != selectedId)) selectedId = "";

        var canAdd = profiles.Count < OpenAiSettings.MaxProfiles;
        var rows = new List<PromptPresetRow>
        {
            Row(OpenAiCompatibleProvider.BuiltInProfile(), "",
                LocalizationService.Get("S.Settings.PromptDefaultName"), selectedId.Length == 0, canAdd),
        };

        rows.AddRange(profiles.Select(p => Row(p, p.Id, p.Name, p.Id == selectedId, canAdd)));

        PromptPresetList.ItemsSource = rows;
        PromptAddButton.IsEnabled = canAdd;
        LimitHint.Visibility = canAdd ? Visibility.Collapsed : Visibility.Visible;
    }

    // Edit and Copy are buttons inside the row. Their Click events bubble here too.
    internal static string? PickedProfileId(object sender, RoutedEventArgs e) =>
        ReferenceEquals(e.OriginalSource, sender) && sender is RadioButton { Tag: string id } ? id : null;

    private void PromptPreset_Click(object sender, RoutedEventArgs e)
    {
        if (PickedProfileId(sender, e) is { } id) SelectProfile(id);
    }

    private void SelectProfile(string id)
    {
        var settings = SettingsService.Instance.Current;
        var next = settings.OpenAi.Snapshot();
        if (next.SelectedProfileId == id || id.Length > 0 && !next.Profiles.Any(p => p.Id == id)) return;
        next.SelectedProfileId = id;
        CommitProfiles(next, () => Focus(), message =>
        {
            LoadPromptLibrary(settings);
            LibraryError.Text = message;
            LibraryError.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        });
    }

    private void ReturnToList()
    {
        Scrim.IsEnabled = true;
        Card.Visibility = Visibility.Visible;
        Focus();
    }

    private void ShowChild()
    {
        LibraryError.Visibility = Visibility.Collapsed;
        Scrim.IsEnabled = false;
        Card.Visibility = Visibility.Hidden;
    }

    private void CommunityButton_Click(object sender, RoutedEventArgs e)
    {
        ShowChild();
        Community.Open();
    }

    private Action<bool>? _stopDecision;

    private void CommitProfiles(OpenAiSettings next, Action success, Action<string> failed)
    {
        var service = SettingsService.Instance;
        var current = service.Current.OpenAi;
        var activeChanged = !ReferenceEquals(current.SelectedProfile(), next.SelectedProfile());
        var realtime = Realtime.RealtimeSessionController.Instance;
        if (!activeChanged || !realtime.TranslatingWithOpenAi)
        {
            Save(false);
            return;
        }

        string address = next.SelectedProfile()?.BaseUrl ?? "";
        var destination = OverTranslate.Translation.OpenAi.OpenAiChatEndpoint.Resolve(
            address.Length == 0 ? OpenAiCompatibleProvider.DefaultBaseUrl : address);
        StopHint.Text = LocalizationService.Format("S.Profiles.StopHint", destination?.Authority ?? "");
        _stopDecision = accepted =>
        {
            if (accepted) Save(true);
            else failed("");
        };
        PromptEditor.IsEnabled = Community.IsEnabled = Scrim.IsEnabled = false;
        StopLayer.Visibility = Visibility.Visible;
        StopCancel.Focus();

        void Save(bool stop)
        {
            if (!service.TrySaveOpenAi(next, stop ? realtime.Stop : null))
            {
                failed(LocalizationService.Get("S.Profiles.SaveFailed"));
                return;
            }
            LibraryError.Visibility = Visibility.Collapsed;
            LoadPromptLibrary(service.Current);
            success();
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && StopLayer.Visibility == Visibility.Visible)
        {
            FinishStop(false);
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void StopCancel_Click(object sender, RoutedEventArgs e) => FinishStop(false);
    private void StopAccept_Click(object sender, RoutedEventArgs e) => FinishStop(true);

    private void FinishStop(bool accepted)
    {
        StopLayer.Visibility = Visibility.Collapsed;
        PromptEditor.IsEnabled = Community.IsEnabled = true;
        Scrim.IsEnabled = Card.Visibility == Visibility.Visible;
        Focus();
        var decision = _stopDecision;
        _stopDecision = null;
        decision?.Invoke(accepted);
    }

    private void PromptAddButton_Click(object sender, RoutedEventArgs e)
    {
        var profiles = SettingsService.Instance.Current.OpenAi.Profiles;
        if (profiles.Count >= OpenAiSettings.MaxProfiles) return;

        ShowChild();
        PromptEditor.Open(profile: null, suggestedName: SuggestProfileName(profiles));
    }

    private void PromptEditPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string id) return;

        var profile = SettingsService.Instance.Current.OpenAi.Profiles
            .FirstOrDefault(p => p.Id == id);
        if (profile is null) return;

        ShowChild();
        PromptEditor.Open(profile, suggestedName: "");
    }

    private void ProfileCopy_Click(object sender, RoutedEventArgs e)
    {
        var library = SettingsService.Instance.Current.OpenAi;
        if (library.Profiles.Count >= OpenAiSettings.MaxProfiles) return;
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
        var name = LocalizationService.Format("S.Settings.ProfileSnapshotName", version);
        ShowChild();
        PromptEditor.Open(null, library.UniqueName(name), copy: true);
    }

    /// <summary>
    /// A name for a new prompt that nothing in the list is already called.
    /// </summary>
    /// <remarks>
    /// Numbered from the first free number rather than from the count, so deleting the first of two
    /// and adding another does not suggest the name the remaining one already has. The user is
    /// expected to replace it — it opens selected — and it exists so that saving without thinking
    /// about a name still leaves a list that can be read.
    /// </remarks>
    private static string SuggestProfileName(List<OpenAiModelProfile> profiles)
    {
        for (var n = 1; n <= OpenAiSettings.MaxProfiles + 1; n++)
        {
            var name = LocalizationService.Format("S.Settings.PromptNewName", n);
            if (profiles.All(p => !string.Equals(p.Name, name, StringComparison.CurrentCultureIgnoreCase)))
                return name;
        }

        // Unreachable while the cap holds: the loop tries one more number than there are slots.
        return LocalizationService.Format("S.Settings.PromptNewName", profiles.Count + 1);
    }

    // Round the list to the inside of its border, so a filled row does not square off the corners or
    // paint over the line under the last one.
    private void PromptLibraryBody_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ((FrameworkElement)sender).Clip = new RectangleGeometry(new Rect(e.NewSize), 9, 9);

    private void OllamaGuideLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
