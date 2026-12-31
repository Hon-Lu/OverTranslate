using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Views;
using OverTranslate.Views.Controls;
using Microsoft.Win32;
// UseWindowsForms puts System.Windows.Forms in the implicit usings, so these names collide
using UserControl = System.Windows.Controls.UserControl;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using TextBox = System.Windows.Controls.TextBox;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;

namespace OverTranslate.Views.Settings;

/// <summary>
/// Settings persist the moment a control changes — there is no save button, so every handler
/// routes through <see cref="Persist"/>, which is inert while <see cref="_loading"/> is set.
/// </summary>
/// <remarks>
/// What a single translation service has to be told is not on this page: DeepL's key and OpenAI's
/// endpoint, model and prompt live in <see cref="ServiceSettingsOverlay"/>, reached from the tile
/// for that service. Everything here applies whichever service is chosen.
/// </remarks>
public partial class SettingsPage : UserControl
{
    private readonly DispatcherTimer _statusHold;

    /// <summary>
    /// The bundle written by the last press, so the row that appears afterwards can open the
    /// thing that was just sent. Null until the first export of this session.
    /// </summary>
    private string? _lastBundlePath;
    private readonly DispatcherTimer _hotkeyGamepadRecordTimer;
    private readonly ushort[] _recordGamepadButtons = new ushort[4];

    // Recognises Ctrl twice and Ctrl+C+C while a box records — the same detector the global hook
    // uses, so what can be recorded is exactly what will fire. New for each recording.
    private KeySequenceDetector? _recordSequences;

    // Ctrl+C is held back this long before it is committed, because it may be the start of Ctrl+C+C.
    // Longer than the detector's own window, so a second C inside it always gets there first.
    private readonly DispatcherTimer _ctrlCCommitTimer;
    private (HotkeyField Field, ShortcutTrigger Trigger, string Display)? _pendingCtrlC;

    /// <summary>
    /// One editable shortcut: the controls that edit it and the settings it reads and writes.
    /// </summary>
    /// <param name="Action">
    /// Which shortcut this is, so the row can be matched against <see cref="HotkeyBindings.Resolve"/>
    /// — the one place that decides which of two shortcuts sharing a combination stays on.
    /// </param>
    /// <param name="AdvertisedInShell">
    /// Whether the shell's nav rail prints this combination beside a 快速工具 row, and so has to be
    /// told when it changes. True for the two shortcuts those rows name; false for the rest, which
    /// the interface names nowhere.
    /// </param>
    /// <remarks>
    /// There is no record button in the record because there is none on the page: the box is
    /// read-only and starts recording when it is clicked, so a button beside it would have been a
    /// second way to do the one thing clicking the box already does.
    /// </remarks>
    /// <param name="ClearButton">
    /// The ✕ that clears this shortcut, which is how a shortcut is turned off (#398), or null for the
    /// capture one, which cannot be cleared and has no setting behind it because that shortcut is the
    /// feature the application is for. Null here is what says "this row cannot be turned off".
    /// </param>
    /// <param name="IsSet">Whether the shortcut is set; false is shown as 未設定.</param>
    /// <remarks>
    /// A row shadowed by a higher-priority shortcut says nothing about it. Priority still decides
    /// which of two shortcuts sharing a combination is registered — see
    /// <see cref="HotkeyBindings.Resolve"/>, and MainWindow logs the one it dropped — but the page
    /// does not carry a line for a state a user reaches only by having set the clash themselves.
    /// </remarks>
    private sealed record HotkeyField(
        HotkeyAction Action,
        string NameKey,
        TextBox Box,
        FrameworkElement ElevatedNote,
        Func<AppSettings, string> Display,
        Func<AppSettings, ShortcutTrigger> Trigger,
        Action<AppSettings, ShortcutTrigger, string> Apply,
        bool AdvertisedInShell,
        // Fully qualified: WinForms is also referenced here and has its own Button.
        System.Windows.Controls.Button? ClearButton = null,
        Func<AppSettings, bool>? IsSet = null,
        Action<AppSettings, bool>? SetEnabled = null);

    private HotkeyField[] _hotkeyFields = [];

    /// <summary>The field waiting for a key, or null. At most one at a time.</summary>
    private HotkeyField? _recording;

    /// <summary>True while the controls are being populated, so initialization never writes back.</summary>
    private bool _loading;

    public SettingsPage()
    {
        InitializeComponent();
        VerboseLoggingSwitch.SetLabels("S.Settings.AppLogNormal", "S.Settings.AppLogDetailed");

        // While shown only, like the other static events a page listens to.
        Loaded += (_, _) =>
        {
            AppServices.LocalAi.Changed += OnLocalAiChanged;
            UpdateLocalAiStatus();
        };
        Unloaded += (_, _) => AppServices.LocalAi.Changed -= OnLocalAiChanged;

        // In the order the page lists them, which is not the order HotkeyBindings resolves them in:
        // there, position is priority and the newest shortcut goes last, while here it is what a
        // reader meets first. Nothing depends on this order — rows are looked up by action.
        _hotkeyFields =
        [
            new HotkeyField(
                HotkeyAction.Capture,
                "S.Settings.CaptureHotkey",
                HotkeyBox,
                CaptureElevatedNote,
                s => s.HotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.Capture),
                ApplyCaptureTrigger,
                AdvertisedInShell: true),
            new HotkeyField(
                HotkeyAction.CaptureToggle,
                "S.Settings.CaptureToggleHotkey",
                CaptureToggleHotkeyBox,
                CaptureToggleElevatedNote,
                s => s.CaptureToggleHotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.CaptureToggle),
                ApplyCaptureToggleTrigger,
                AdvertisedInShell: false,
                CaptureToggleHotkeyClearBtn,
                s => s.CaptureToggleHotkeyEnabled,
                (s, on) => s.CaptureToggleHotkeyEnabled = on),
            new HotkeyField(
                HotkeyAction.CaptureCopyText,
                "S.Settings.CaptureCopyTextHotkey",
                CaptureCopyTextHotkeyBox,
                CaptureCopyTextElevatedNote,
                s => s.CaptureCopyTextHotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.CaptureCopyText),
                ApplyCaptureCopyTextTrigger,
                AdvertisedInShell: false,
                CaptureCopyTextHotkeyClearBtn,
                s => s.CaptureCopyTextHotkeyEnabled,
                (s, on) => s.CaptureCopyTextHotkeyEnabled = on),
            new HotkeyField(
                HotkeyAction.CaptureEditSelection,
                "S.Settings.CaptureEditSelectionHotkey",
                CaptureEditSelectionHotkeyBox,
                CaptureEditSelectionElevatedNote,
                s => s.CaptureEditSelectionHotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.CaptureEditSelection),
                ApplyCaptureEditSelectionTrigger,
                AdvertisedInShell: false,
                CaptureEditSelectionHotkeyClearBtn,
                s => s.CaptureEditSelectionHotkeyEnabled,
                (s, on) => s.CaptureEditSelectionHotkeyEnabled = on),
            new HotkeyField(
                HotkeyAction.CapturePin,
                "S.Settings.CapturePinHotkey",
                CapturePinHotkeyBox,
                CapturePinElevatedNote,
                s => s.CapturePinHotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.CapturePin),
                ApplyCapturePinTrigger,
                AdvertisedInShell: false,
                CapturePinHotkeyClearBtn,
                s => s.CapturePinHotkeyEnabled,
                (s, on) => s.CapturePinHotkeyEnabled = on),
            new HotkeyField(
                HotkeyAction.QuickLookup,
                "S.Settings.QuickLookupHotkey",
                QuickLookupHotkeyBox,
                QuickLookupElevatedNote,
                s => s.QuickLookupHotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.QuickLookup),
                ApplyQuickLookupTrigger,
                AdvertisedInShell: true,
                QuickLookupHotkeyClearBtn,
                s => s.QuickLookupHotkeyEnabled,
                (s, on) => s.QuickLookupHotkeyEnabled = on),
            new HotkeyField(
                HotkeyAction.QuickTranslate,
                "S.Settings.QuickTranslateHotkey",
                QuickTranslateHotkeyBox,
                QuickTranslateElevatedNote,
                s => s.QuickTranslateHotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.QuickTranslate),
                ApplyQuickTranslateTrigger,
                AdvertisedInShell: false,
                QuickTranslateHotkeyClearBtn,
                s => s.QuickTranslateHotkeyEnabled,
                (s, on) => s.QuickTranslateHotkeyEnabled = on),
            new HotkeyField(
                HotkeyAction.TextTranslate,
                "S.Shell.TextTranslate",
                TextTranslateHotkeyBox,
                TextTranslateElevatedNote,
                s => s.TextTranslateHotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.TextTranslate),
                ApplyTextTranslateTrigger,
                AdvertisedInShell: false,
                TextTranslateHotkeyClearBtn,
                s => s.TextTranslateHotkeyEnabled,
                (s, on) => s.TextTranslateHotkeyEnabled = on),
            new HotkeyField(
                HotkeyAction.TranslationWindow,
                "S.Settings.WindowHotkey",
                WindowHotkeyBox,
                WindowElevatedNote,
                s => s.TranslationWindowHotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.TranslationWindow),
                ApplyWindowTrigger,
                AdvertisedInShell: false,
                WindowHotkeyClearBtn,
                s => s.TranslationWindowHotkeyEnabled,
                (s, on) => s.TranslationWindowHotkeyEnabled = on),
            new HotkeyField(
                HotkeyAction.RealtimePause,
                "S.Settings.RealtimePauseHotkey",
                RealtimePauseHotkeyBox,
                RealtimePauseElevatedNote,
                s => s.RealtimePauseHotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.RealtimePause),
                ApplyRealtimePauseTrigger,
                AdvertisedInShell: false,
                RealtimePauseHotkeyClearBtn,
                s => s.RealtimePauseHotkeyEnabled,
                (s, on) => s.RealtimePauseHotkeyEnabled = on),
            new HotkeyField(
                HotkeyAction.RealtimeCompare,
                "S.Settings.RealtimeCompareHotkey",
                RealtimeCompareHotkeyBox,
                RealtimeCompareElevatedNote,
                s => s.RealtimeCompareHotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.RealtimeCompare),
                ApplyRealtimeCompareTrigger,
                AdvertisedInShell: false,
                RealtimeCompareHotkeyClearBtn,
                s => s.RealtimeCompareHotkeyEnabled,
                (s, on) => s.RealtimeCompareHotkeyEnabled = on),
            new HotkeyField(
                HotkeyAction.RealtimeHide,
                "S.Settings.RealtimeHideHotkey",
                RealtimeHideHotkeyBox,
                RealtimeHideElevatedNote,
                s => s.RealtimeHideHotkeyDisplay,
                s => HotkeyBindings.TriggerFor(s, HotkeyAction.RealtimeHide),
                ApplyRealtimeHideTrigger,
                AdvertisedInShell: false,
                RealtimeHideHotkeyClearBtn,
                s => s.RealtimeHideHotkeyEnabled,
                (s, on) => s.RealtimeHideHotkeyEnabled = on),
        ];

        _hotkeyGamepadRecordTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _hotkeyGamepadRecordTimer.Tick += (_, _) => PollRecordingGamepad();
        _ctrlCCommitTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(KeySequenceDetector.RepeatMaxGap + 100),
        };
        _ctrlCCommitTimer.Tick += (_, _) => CommitPendingCtrlC();

        _statusHold = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _statusHold.Tick += (_, _) => { _statusHold.Stop(); FadeStatusOut(); };

        // Paired with Loaded rather than subscribed once: the shell keeps one instance of this
        // page for its lifetime and swaps it in and out of the content host, so unsubscribing on
        // Unloaded without re-subscribing on Loaded would leave it deaf from the first time the
        // user navigated away. A static event holding an instance handler also has to be let go
        // of at some point, which rules out subscribing only once.
        Loaded   += (_, _) =>
        {
            LocalizationService.LanguageChanged += OnLanguageChanged;
            SettingsService.Instance.OcrDebugChanged += OnOcrDebugChanged;
            SettingsService.Instance.CaptureOptionsChanged += OnCaptureOptionsChanged;
            SettingsService.Instance.ProviderChanged += OnProviderChanged;
            OnOcrDebugChanged(this, EventArgs.Empty);
            // The translation service may have changed while this page was not showing (文字翻譯
            // shares its place in the shell).
            RenderSpeechInUse();
            OnCaptureOptionsChanged(this, EventArgs.Empty);
            SubscribeModels();
            SubscribeAssets();
        };
        Unloaded += (_, _) =>
        {
            LocalizationService.LanguageChanged -= OnLanguageChanged;
            SettingsService.Instance.OcrDebugChanged -= OnOcrDebugChanged;
            SettingsService.Instance.CaptureOptionsChanged -= OnCaptureOptionsChanged;
            SettingsService.Instance.ProviderChanged -= OnProviderChanged;
            UnsubscribeModels();
            UnsubscribeAssets();
            StopRecording();
        };

        ApplyDiagnosticUploadAvailability();
        LoadSettings();
    }

    /// <summary>
    /// Re-reads the stored settings, so a change made elsewhere — a key typed into the service
    /// panel, a shortcut rebound — is on screen when this page is next shown.
    /// </summary>
    public void Reload() => LoadSettings();

    private void LoadSettings()
    {
        _loading = true;
        try
        {
            var s = SettingsService.Instance.Current;

            foreach (var field in _hotkeyFields) ShowStoredShortcut(field, s);

            SystemThemeRadio.IsChecked = s.Theme == ThemeService.FollowSystem;
            LightThemeRadio.IsChecked  = s.Theme == ThemeService.Light;
            DarkThemeRadio.IsChecked   = s.Theme == ThemeService.Dark;

            // LocalizationService.Current, not s.UiLanguage: an unset preference is showing the
            // system default right now, and the picker has to agree with what is on screen.
            UiLanguageBox.ItemsSource = LocalizationService.Options;
            UiLanguageBox.SelectedValue = LocalizationService.Current;
            if (UiLanguageBox.SelectedValue == null) UiLanguageBox.SelectedIndex = 0;


            StartupCheckBox.IsChecked = StartupService.IsEnabled;


            SaveScreenshotCheckBox.IsChecked = s.SaveScreenshotToDisk;
            ScreenshotPathBox.Text = ScreenshotSaveService.ResolveDirectory(s.ScreenshotSavePath);

            VerboseLoggingSwitch.IsSecondSelected = s.VerboseLogging;

            OcrLineBoxesCheckBox.IsChecked = s.OcrDebug.ShowLineBoxes;
            TextGroupBoxesCheckBox.IsChecked = s.OcrDebug.ShowGroupBoxes;
            DebugSourceOnlyRadio.IsChecked = !s.OcrDebug.ShowOnTranslation;
            DebugSourceAndTranslationRadio.IsChecked = s.OcrDebug.ShowOnTranslation;

            LoadProviderRows(s);
            RefreshServiceTiles();
            RefreshGlossaryRow();
            SpeechProviderPicker.ItemsSource = SpeechProviders.All
                .Select(provider => new SpeechChoice(provider, SpeechProviders.Display(provider))).ToList();
            SpeechProviderPicker.SelectedValue = s.SpeechProvider;
            SpeechFollowsSwitch.IsChecked = s.SpeechFollowsProvider;
            RenderSpeechInUse();
            UpdateScreenshotPathVisibility();
            UpdateDebugScopeAvailability();
            UpdateVerboseLoggingAvailability();
            CollapseDebugTools();
        }
        finally
        {
            _loading = false;
        }
    }

    // ── Persistence ──────────────────────────────────────────────────────────

    /// <summary>
    /// 替換翻譯's languages open over the shell, as a service's settings do, so the card covers the
    /// rail as well — see <see cref="QuickTranslateSettingsOverlay"/>.
    /// </summary>
    private void QuickTranslateSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is Shell.ShellWindow shell)
            shell.OpenQuickTranslateSettings();
    }

    // ── 朗讀服務 (#436) ─────────────────────────────────────────────────────

    private sealed record SpeechChoice(SpeechProvider Provider, string Display);

    private void SpeechProviderPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpeechProviderPicker.SelectedValue is SpeechProvider provider)
            Persist(s => s.SpeechProvider = provider);
        RenderSpeechInUse();
    }

    private void SpeechFollowsSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        Persist(s => s.SpeechFollowsProvider = SpeechFollowsSwitch.IsChecked == true);
        RenderSpeechInUse();
    }

    // Changed in 文字翻譯, on the capture toolbar or in 取詞翻譯 while this page is open.
    private void OnProviderChanged(object? sender, EventArgs e) => RenderSpeechInUse();

    /// <summary>
    /// 「目前使用：…」 under the card's title, with 「（跟隨翻譯服務）」 while the translation service's
    /// own voice reads — the picker is still a choice then, for the translation services with no
    /// voice of their own, but not always the one that reads, and without this line changing it
    /// looked like it did nothing (#436).
    /// </summary>
    private void RenderSpeechInUse()
    {
        var (before, name, after) = SpeechProviders.InUseParts(SettingsService.Instance.Current);
        SpeechInUseBefore.Text = before;
        SpeechInUseName.Text = name;
        SpeechInUseAfter.Text = after;
        // Runs leave Text empty: FieldHint's empty-text trigger is overridden in the XAML, and the
        // line is named here for UI Automation.
        System.Windows.Automation.AutomationProperties.SetName(SpeechInUseText, before + name + after);
    }

    // ── 詞彙表 (#228) ───────────────────────────────────────────────────────

    private sealed record GlossaryChoice(string Id, string Display);

    private bool _glossaryLoading;

    /// <summary>The glossary row: which one is in use.</summary>
    /// <remarks>
    /// Public because the shell calls it when the glossary card closes.
    ///
    /// <para>No warning when the glossary's language is not one being translated into. 截圖翻譯,
    /// 即時翻譯 and 替換翻譯 each have a target language of their own, and a glossary that applies to
    /// only one of them is ordinary use; one line here cannot say which of them it applies to. The
    /// card says, above the entries, which language it applies to.</para>
    /// </remarks>
    public void RefreshGlossaryRow()
    {
        var glossary = SettingsService.Instance.Current.Glossary;
        _glossaryLoading = true;
        try
        {
            GlossaryPicker.ItemsSource = new[] { new GlossaryChoice("", LocalizationService.Get("S.Glossary.None")) }
                .Concat(glossary.Lists.Select(list => new GlossaryChoice(list.Id, LocalizationService.Format(
                    "S.Glossary.ListItem",
                    list.Name.Length > 0 ? list.Name : LocalizationService.Get("S.Glossary.Unnamed"),
                    list.Entries.Count))))
                .ToList();
            GlossaryPicker.SelectedValue = glossary.Active?.Id ?? "";
        }
        finally
        {
            _glossaryLoading = false;
        }
    }

    private void GlossaryPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_glossaryLoading || GlossaryPicker.SelectedValue is not string id) return;
        var copy = SettingsService.Instance.Current.Glossary.Clone();
        copy.ActiveId = id;
        SettingsService.Instance.Current.Glossary = copy;
        SettingsService.Instance.Save();
        RefreshGlossaryRow();
    }

    private void GlossaryManageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is Shell.ShellWindow shell)
            shell.OpenGlossary();
    }

    /// <summary>
    /// The service rows in 翻譯服務設定, each with the service it switches.
    /// </summary>
    /// <remarks>
    /// Paired by position: the markup lists the rows in <see cref="LanguageData.Providers"/> order,
    /// which is the menus' order too, and SettingsPageMarkupTests holds the two lists together.
    /// </remarks>
    private List<(System.Windows.Controls.CheckBox Row, TranslationProvider Provider)> ProviderRows() =>
        ProviderGrid.Children.OfType<System.Windows.Controls.CheckBox>()
            .Concat(ProviderKeyedList.Children.OfType<System.Windows.Controls.CheckBox>())
            .Zip(LanguageData.Providers, (row, item) => (row, item.Provider))
            .ToList();

    private void LoadProviderRows(AppSettings s)
    {
        var hidden = ProviderVisibility.Hidden(s);
        var rows = ProviderRows();
        foreach (var (row, provider) in rows)
            row.IsChecked = !hidden.Contains(provider);
        LockLastProviderRow(rows);
    }

    /// <summary>
    /// Saves which services the menus offer. At least one stays offered: the last row still on is
    /// tagged Locked, and pressing it anyway turns it straight back on. Not IsEnabled, which would
    /// take the row's 設定 button with it.
    /// </summary>
    private void ProviderCard_Toggled(object sender, RoutedEventArgs e)
    {
        // Not while the markup is still being read, nor while LoadProviderRows puts the stored state
        // on the rows one at a time — on the way there, every row can briefly be off.
        if (_loading || !IsInitialized) return;

        var rows = ProviderRows();
        if (rows.All(r => r.Row.IsChecked != true))
        {
            ((System.Windows.Controls.CheckBox)sender).IsChecked = true;
            return;
        }
        LockLastProviderRow(rows);

        var hidden = rows.Where(r => r.Row.IsChecked != true).Select(r => r.Provider).ToList();
        if (SettingsService.Instance.UpdateHiddenProviders(hidden)) FlashSaved();

        // Switched off, the model has no business staying in memory until the idle time runs out.
        if (hidden.Contains(TranslationProvider.LocalAI)) AppServices.LocalAi.Release();
    }

    private static void LockLastProviderRow(
        List<(System.Windows.Controls.CheckBox Row, TranslationProvider Provider)> rows)
    {
        var on = rows.Where(r => r.Row.IsChecked == true).ToList();
        foreach (var (row, _) in rows)
            row.Tag = on.Count == 1 && on[0].Row == row ? "Locked" : null;
    }

    /// <summary>
    /// Two rows across where each half has room for the longest name beside its mark and switch —
    /// 「Google (стандартный)」 — and one where not.
    /// </summary>
    private void ProviderGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        const double MinRowWidth = 360;
        ProviderGrid.Columns = e.NewSize.Width >= 2 * MinRowWidth ? 2 : 1;
    }

    private void Persist(Action<AppSettings> apply)
    {
        if (_loading) return;
        apply(SettingsService.Instance.Current);
        SettingsService.Instance.Save();
        FlashSaved();
    }

    private void FlashSaved() => FlashSuccess(LocalizationService.Get("S.Settings.Saved"));

    /// <summary>
    /// The same line the auto-save confirmation uses, for the handful of actions that finish with
    /// something to say other than 已儲存 — an export naming the file it wrote, so far.
    /// </summary>
    private void FlashSuccess(string message)
    {
        StatusText.Text       = message;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, "AppSuccess");

        StatusText.BeginAnimation(OpacityProperty, null);
        StatusText.Opacity = 1;
        AutoSaveHint.Opacity = 0;

        _statusHold.Stop();
        _statusHold.Start();
    }

    private void FadeStatusOut()
    {
        var fade = new DoubleAnimation
        {
            From = 1, To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(300))
        };
        fade.Completed += (_, _) => AutoSaveHint.Opacity = 1;
        StatusText.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// The status line for something that has started and has not finished. Neither colour fits:
    /// green would be a claim, red an accusation, and the fade the success path uses would take the
    /// line away while the thing it describes is still running — so this one holds until whoever
    /// started it replaces it.
    /// </summary>
    private void ShowProgress(string message)
    {
        _statusHold.Stop();
        StatusText.BeginAnimation(OpacityProperty, null);
        StatusText.Text       = message;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, "AppTextSecondary");
        StatusText.Opacity    = 1;
        AutoSaveHint.Opacity  = 0;
    }

    /// <summary>
    /// For an outcome that is neither. Red would say the press failed when the file it produced is
    /// sitting on the disk and is the whole point; green would say it went through when it did not.
    /// Held rather than faded, for the same reason the error line is: there is something left to do.
    /// </summary>
    private void ShowWarning(string message)
    {
        _statusHold.Stop();
        StatusText.BeginAnimation(OpacityProperty, null);
        StatusText.Text       = message;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, "AppWarning");
        StatusText.Opacity    = 1;
        AutoSaveHint.Opacity  = 0;
    }

    private void ShowError(string message)
    {
        _statusHold.Stop();
        StatusText.BeginAnimation(OpacityProperty, null);
        StatusText.Text       = message;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, "AppError");
        StatusText.Opacity    = 1;
        AutoSaveHint.Opacity  = 0;
    }

    // ── Field handlers ───────────────────────────────────────────────────────

    // ── Translation services ─────────────────────────────────────────────────

    /// <summary>Which service a tile's button configures.</summary>
    private TranslationProvider? ProviderOf(object sender) => sender switch
    {
        _ when ReferenceEquals(sender, DeepLConfigureBtn)  => TranslationProvider.DeepL,
        _ when ReferenceEquals(sender, OpenAiConfigureBtn) => TranslationProvider.OpenAI,
        _ when ReferenceEquals(sender, LocalAiConfigureBtn) => TranslationProvider.LocalAI,
        _ => null,
    };

    private void ConfigureService_Click(object sender, RoutedEventArgs e)
    {
        if (ProviderOf(sender) is not { } provider) return;

        // The panel belongs to the shell rather than to this page so that it covers the nav rail
        // too: a modal the user can navigate out from behind is not one.
        if (Window.GetWindow(this) is Shell.ShellWindow shell)
            shell.OpenServiceSettings(provider);
    }

    /// <summary>
    /// Brings the two tiles in line with what is stored: what each service still needs before it
    /// can translate.
    /// </summary>
    /// <remarks>
    /// Public because the shell calls it when the settings panel is dismissed: what was typed in
    /// there is exactly what these tiles report.
    /// </remarks>
    public void RefreshServiceTiles()
    {
        var s = SettingsService.Instance.Current;

        // DeepL cannot translate a word without a key, so an empty one is something still to do.
        WriteServiceBadge(DeepLBadge, DeepLBadgeText, configured: s.ApiKey.Trim().Length > 0, required: true);

        // OpenAI has a working endpoint, model and prompt built in — it is aimed at a local model —
        // so nothing here is missing, only either left as shipped or changed.
        var openAiTouched = s.OpenAi.Profiles.Count > 0;
        WriteServiceBadge(OpenAiBadge, OpenAiBadgeText, configured: openAiTouched, required: false);

        UpdateLocalAiStatus();
    }

    /// <summary>The third line of the 本機 AI 翻譯 row: what it is doing now.</summary>
    private void UpdateLocalAiStatus()
    {
        var service = AppServices.LocalAi;
        var downloading = service.Store.Downloading;
        var active = service.ActiveModel;

        var (text, brush) = (downloading, active) switch
        {
            ({ }, _) => (LocalizationService.Format("S.LocalAi.CardDownloading", (int)(service.Store.Fraction * 100)), "AppAccent"),
            (null, { } model) when service.Host.State == Services.LocalAi.LocalAiServerState.Running =>
                (LocalizationService.Format("S.LocalAi.CardRunning", model.ShortName), "AppSuccess"),
            (null, { } model) => (LocalizationService.Format("S.LocalAi.CardReady", model.ShortName), "AppSuccess"),
            _ when service.ChosenModel is { } chosen && service.Store.LacksOnlyRuntime(chosen) =>
                (LocalizationService.Get("S.LocalAi.ChipNoRuntime"), "AppWarning"),
            _ => (LocalizationService.Get("S.LocalAi.CardNoModel"), "AppWarning"),
        };

        LocalAiStatus.Text = text;
        LocalAiStatus.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    private void OnLocalAiChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(UpdateLocalAiStatus, System.Windows.Threading.DispatcherPriority.Background);

    /// <param name="required">
    /// Whether the service refuses to run until it is configured. Only that case is worth a warning
    /// colour; a service that works as shipped is reporting a choice, not a gap.
    /// </param>
    private void WriteServiceBadge(Border badge, TextBlock text, bool configured, bool required)
    {
        var key = configured
            ? "S.Settings.ServiceReady"
            : required ? "S.Settings.ServiceNeedsSetup" : "S.Settings.ServiceDefault";

        text.Text = LocalizationService.Get(key);

        // SetResourceReference rather than a resolved brush: FindResource hands back the brush the
        // theme in force at the time holds, and a tile written once would then keep the dark
        // theme's fill after the user switched to the light one.
        var warn = !configured && required;
        badge.SetResourceReference(Border.BackgroundProperty, warn ? "AppWarningSubtle" : "AppAccentSubtle");
        text.SetResourceReference(TextBlock.ForegroundProperty, warn ? "AppWarning" : "AppAccent");
    }

    // ── General ──────────────────────────────────────────────────────────────

    // Startup lives in the registry rather than the settings file, so it saves on its own path
    private void Startup_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            StartupService.Set(StartupCheckBox.IsChecked == true);
            FlashSaved();
        }
        catch (Exception ex)
        {
            ShowError(LocalizationService.Format("S.Settings.StartupFailed", ex.Message));
        }
    }

    // Takes effect on the next line written, not on the next launch — the level is applied before it
    // is stored, so a user who is mid-reproduction can switch to 詳細 and keep going.
    private void VerboseLoggingSwitch_SelectionChanged(object? sender, bool verbose)
    {
        if (_loading) return;

        LogLevelService.Apply(verbose);
        Persist(s => s.VerboseLogging = verbose);
    }

    /// <summary>How long the 偵錯工具 fold takes, and the shape of it.</summary>
    /// <remarks>
    /// Eased out and not elastic: nothing threw this open, so an overshoot would be motion the
    /// gesture did not ask for. 0.3s is long enough to be followed and short enough that a second
    /// press never has to wait for a first.
    /// </remarks>
    private static readonly Duration DebugFoldDuration = new(TimeSpan.FromMilliseconds(300));

    private static readonly IEasingFunction DebugFoldEasing =
        new CubicEase { EasingMode = EasingMode.EaseOut };

    /// <summary>How far the fold's content sits above its resting place before it opens.</summary>
    private const double DebugFoldRise = -8;

    private bool _debugToolsExpanded;

    /// <summary>
    /// Shuts the 偵錯工具 card, which is how every visit to this page starts.
    /// </summary>
    /// <remarks>
    /// Called from the load rather than left to the markup's initial state, because the page is
    /// built once and shown again: without this, a card opened in one visit is still open in the
    /// next. The fold is the one thing on this page that is not remembered — see AppSettings.
    ///
    /// Without animating, because this is not the card closing — it is the card being found shut,
    /// and a page that plays its animations on arrival looks like it is still loading.
    /// </remarks>
    private void CollapseDebugTools()
    {
        DebugToolsToggle.IsChecked = false;
        SetDebugToolsExpanded(false, animate: false);
    }

    private void DebugToolsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        SetDebugToolsExpanded(DebugToolsToggle.IsChecked == true, animate: true);
    }

    /// <summary>
    /// Opens or shuts the fold, carrying the card's height, the content and the chevron together.
    /// </summary>
    /// <remarks>
    /// <para>Every animation is written with a target and no start, which is what makes the fold
    /// reversible: WPF runs a To-only animation from whatever is on screen at that instant, so a
    /// fold caught halfway open turns round from halfway rather than snapping to its full height
    /// and closing from there. Pressing the header repeatedly does what pressing it looks like it
    /// should do.</para>
    ///
    /// <para>The height is animated on the clipping Border rather than left to Auto, because Auto
    /// cannot be animated — so it is pinned to its measured height for the duration and handed back
    /// to Auto at the end, where the content is free to reflow again (a longer translation, a
    /// wrapped line) without this having fixed a stale number to it.</para>
    /// </remarks>
    private void SetDebugToolsExpanded(bool expanded, bool animate)
    {
        _debugToolsExpanded = expanded;
        if (expanded) DebugToolsFold.Visibility = Visibility.Visible;

        // The Windows setting for animations inside a window. Off means shown the answer rather
        // than the motion — the fold still works, it just arrives.
        if (!animate || !SystemParameters.ClientAreaAnimation)
        {
            StopDebugFoldAnimations();
            DebugToolsFold.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            DebugToolsFold.Height = expanded ? double.NaN : 0;
            DebugToolsBody.Opacity = expanded ? 1 : 0;
            DebugToolsBodyRise.Y = expanded ? 0 : DebugFoldRise;
            DebugToolsChevronAngle.Angle = expanded ? 180 : 0;
            return;
        }

        // Off Auto before animating, at the height it is showing right now.
        var target = expanded ? MeasuredDebugFoldHeight() : 0;
        DebugToolsFold.Height = DebugToolsFold.ActualHeight;
        if (expanded) ScrollDebugToolsIntoView(target);

        var height = DebugFoldAnimation(target);
        height.Completed += (_, _) =>
        {
            // A later press owns the fold now, and its own Completed will finish the job.
            if (_debugToolsExpanded != expanded) return;

            DebugToolsFold.BeginAnimation(HeightProperty, null);
            DebugToolsFold.Height = expanded ? double.NaN : 0;
            if (!expanded) DebugToolsFold.Visibility = Visibility.Collapsed;
        };

        DebugToolsFold.BeginAnimation(HeightProperty, height);
        DebugToolsBody.BeginAnimation(OpacityProperty, DebugFoldAnimation(expanded ? 1 : 0));
        DebugToolsBodyRise.BeginAnimation(
            TranslateTransform.YProperty, DebugFoldAnimation(expanded ? 0 : DebugFoldRise));
        DebugToolsChevronAngle.BeginAnimation(
            RotateTransform.AngleProperty, DebugFoldAnimation(expanded ? 180 : 0));
    }

    private static DoubleAnimation DebugFoldAnimation(double to) =>
        new(to, DebugFoldDuration) { EasingFunction = DebugFoldEasing };

    private void StopDebugFoldAnimations()
    {
        DebugToolsFold.BeginAnimation(HeightProperty, null);
        DebugToolsBody.BeginAnimation(OpacityProperty, null);
        DebugToolsBodyRise.BeginAnimation(TranslateTransform.YProperty, null);
        DebugToolsChevronAngle.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    /// <summary>
    /// Scrolls so the whole card is in view once it has finished opening, rather than leaving the
    /// user to find the rest of what they just opened.
    /// </summary>
    /// <remarks>
    /// <para>Aimed at where the card's bottom edge <em>will</em> be — its height now plus the fold
    /// it is about to grow — because scrolling to where it is today would stop short by exactly the
    /// part that is being revealed. The viewer clamps whatever it cannot reach yet and catches up
    /// frame by frame as the fold opens, so the two movements finish together.</para>
    ///
    /// <para>Does nothing when the card already fits, which is the common case on a tall window.
    /// Scrolling a page that did not need scrolling is worse than not scrolling one that did.</para>
    /// </remarks>
    private void ScrollDebugToolsIntoView(double foldHeight)
    {
        if (PresentationSource.FromVisual(DebugToolsCard) is null) return;

        var content = (Visual)CardsScroll.Content;
        var top = DebugToolsCard.TransformToAncestor(content).Transform(new System.Windows.Point(0, 0)).Y;
        var bottom = top + DebugToolsCard.ActualHeight + foldHeight;

        var offset = Math.Max(0, bottom - CardsScroll.ViewportHeight);
        if (offset <= CardsScroll.VerticalOffset) return;

        SmoothScroll.To(CardsScroll, offset, DebugFoldDuration, DebugFoldEasing);
    }

    /// <summary>How tall the fold's content wants to be at the width the card gives it.</summary>
    private double MeasuredDebugFoldHeight()
    {
        var width = DebugToolsFold.ActualWidth > 0 ? DebugToolsFold.ActualWidth : double.PositiveInfinity;
        DebugToolsBody.Measure(new System.Windows.Size(width, double.PositiveInfinity));
        return DebugToolsBody.DesiredSize.Height;
    }

    private void OcrDebugBoxes_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        bool lines = OcrLineBoxesCheckBox.IsChecked == true;
        bool groups = TextGroupBoxesCheckBox.IsChecked == true;
        SettingsService.Instance.UpdateOcrDebug(lines, groups);
        FlashSaved();
    }

    private void OnOcrDebugChanged(object? sender, EventArgs e)
    {
        var loading = _loading;
        _loading = true;
        try
        {
            OcrLineBoxesCheckBox.IsChecked = SettingsService.Instance.Current.OcrDebug.ShowLineBoxes;
            TextGroupBoxesCheckBox.IsChecked = SettingsService.Instance.Current.OcrDebug.ShowGroupBoxes;
            DebugSourceOnlyRadio.IsChecked = !SettingsService.Instance.Current.OcrDebug.ShowOnTranslation;
            DebugSourceAndTranslationRadio.IsChecked = SettingsService.Instance.Current.OcrDebug.ShowOnTranslation;
        }
        finally { _loading = loading; }
        UpdateDebugScopeAvailability();
    }

    /// <summary>
    /// 框線顯示範圍 only says where the boxes are drawn, so with neither box ticked it has nothing
    /// to act on and is disabled rather than left to be chosen for no effect.
    /// </summary>
    private void UpdateDebugScopeAvailability() =>
        DebugScopeRow.IsEnabled = OcrLineBoxesCheckBox.IsChecked == true || TextGroupBoxesCheckBox.IsChecked == true;

    private void OcrDebugScope_Changed(object sender, RoutedEventArgs e)
    {
        // Ahead of the guard, because the marker has to follow the choice however it was made —
        // including the write coming back from the capture toolbar, which arrives with _loading set.
        MoveDebugScopeThumb(animate: true);

        if (_loading) return;
        SettingsService.Instance.UpdateOcrDebug(showOnTranslation: ReferenceEquals(sender, DebugSourceAndTranslationRadio));
        FlashSaved();
    }

    /// <summary>
    /// Puts the marker under the chosen half of the 框線顯示範圍 switch.
    /// </summary>
    /// <remarks>
    /// The travel is the marker's own width, because the two halves share a column size — see the
    /// tray's ColumnDefinitions. Measured rather than fixed: the halves are sized to the longer of
    /// two labels, which is a different number in every language.
    /// </remarks>
    private void MoveDebugScopeThumb(bool animate)
    {
        var target = DebugSourceAndTranslationRadio.IsChecked == true
            ? DebugScopeThumb.ActualWidth
            : 0;

        // Before the tray has been laid out there is no distance to travel and nothing to see; the
        // marker's own SizeChanged runs this again once the shared columns have their final width.
        if (!animate || DebugScopeThumb.ActualWidth <= 0 || !SystemParameters.ClientAreaAnimation)
        {
            DebugScopeThumbShift.BeginAnimation(TranslateTransform.XProperty, null);
            DebugScopeThumbShift.X = target;
            return;
        }

        DebugScopeThumbShift.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(target, DebugScopeSlideDuration) { EasingFunction = DebugFoldEasing });
    }

    /// <summary>
    /// The capture toolbar's trays, so the same control does not travel at two speeds in one app.
    /// Shorter than the fold: this is a marker crossing a gap, not a card opening.
    /// </summary>
    private static readonly Duration DebugScopeSlideDuration = new(TimeSpan.FromMilliseconds(220));

    /// <summary>
    /// The half's width is not known until the card has been opened once and laid out, so the marker
    /// is placed again whenever that number arrives or changes — without animating, since this is
    /// the switch being measured rather than the choice being changed.
    /// </summary>
    private void DebugScopeThumb_SizeChanged(object sender, SizeChangedEventArgs e) =>
        MoveDebugScopeThumb(animate: false);

    /// <summary>
    /// An environment variable outranks this setting, so when one is set the switch says so rather
    /// than accepting clicks that change nothing.
    /// </summary>
    private void UpdateVerboseLoggingAvailability()
    {
        if (!LogLevelService.IsOverriddenByEnvironment) return;

        VerboseLoggingSwitch.IsEnabled = false;
        VerboseLoggingHint.Text = LocalizationService.Get("S.Settings.LoggingEnvOverride");
    }

    private void ThemeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var theme = sender == LightThemeRadio ? ThemeService.Light
            : sender == DarkThemeRadio ? ThemeService.Dark : ThemeService.FollowSystem;
        Persist(s => s.Theme = theme);
        ThemeService.Apply(theme);
    }

    private void UiLanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        if (UiLanguageBox.SelectedValue as string is not { } language) return;

        // Persist first: the swap re-runs LoadSettings through LanguageChanged, and both that and
        // LocalizationService.Current read the stored value back.
        Persist(s => s.UiLanguage = language);
        LocalizationService.Apply(language);

        // Persist already flashed the confirmation, but it did so in the outgoing language and
        // LoadSettings does not touch the status line. Say it again in the new one.
        FlashSaved();
    }

    /// <summary>
    /// Re-renders the text on this page that DynamicResource cannot reach.
    /// </summary>
    /// <remarks>
    /// Four things on this page are composed in code and so hold a string from the language that
    /// was in effect when they were built: the provider list and its hint, the pickers' language
    /// labels, the service tiles' state words, and the environment-override notice. LoadSettings
    /// rebuilds all of them, and is already guarded against writing back.
    /// </remarks>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        LoadSettings();
        RefreshAssets();
    }

    private void SaveScreenshotCheckBox_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateScreenshotPathVisibility();
        if (_loading) return;
        SettingsService.Instance.UpdateCaptureOptions(saveScreenshot: SaveScreenshotCheckBox.IsChecked == true);
        FlashSaved();
    }

    /// <summary>
    /// The capture toolbar's 設定 panel sets 儲存截圖 too, and this page may be open behind the
    /// capture while it does. 自動翻譯 is that panel's alone now: it is a capture behaviour, and the
    /// toolbar is where it is changed and seen to take effect.
    /// </summary>
    private void OnCaptureOptionsChanged(object? sender, EventArgs e)
    {
        var loading = _loading;
        _loading = true;
        try
        {
            SaveScreenshotCheckBox.IsChecked = SettingsService.Instance.Current.SaveScreenshotToDisk;
        }
        finally { _loading = loading; }
    }

    private void UpdateScreenshotPathVisibility()
    {
        ScreenshotPathRow.Visibility = SaveScreenshotCheckBox.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ScreenshotPathBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // The box is read-only and acts as a button: clicking anywhere in it opens the folder picker.
        e.Handled = true;

        var dialog = new OpenFolderDialog
        {
            Title = LocalizationService.Get("S.Settings.FolderPickerTitle"),
            InitialDirectory = ScreenshotPathBox.Text
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        ScreenshotPathBox.Text = dialog.FolderName;
        // Store "" when the folder matches the default, so the setting follows the system
        // Pictures folder instead of freezing today's expanded path.
        Persist(s => s.ScreenshotSavePath = string.Equals(
            dialog.FolderName, ScreenshotSaveService.DefaultDirectory, StringComparison.OrdinalIgnoreCase)
            ? ""
            : dialog.FolderName);
    }

    private void OpenScreenshotFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ScreenshotSaveService.OpenFolder(ScreenshotPathBox.Text);
        }
        catch (Exception ex)
        {
            ShowError(LocalizationService.Format("S.Settings.OpenFolderFailed", ex.Message));
        }
    }

    private void ModelsCard_ErrorRaised(object? sender, string message) => ShowError(message);

    /// <remarks>
    /// The diagnostics folder rather than the log folder, because the export is what a person coming
    /// off this card is looking for — the raw logs are inside the zip anyway, and this is where the
    /// zips accumulate. That is also why the button no longer says "log folder": a button that opens
    /// one folder while naming another is worse than either name on its own.
    /// </remarks>
    private void OpenDiagnosticsFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DiagnosticBundleService.OpenExportFolder();
        }
        catch (Exception ex)
        {
            ShowError(LocalizationService.Format("S.Settings.OpenFolderFailed", ex.Message));
        }
    }

    /// <summary>
    /// Collects the bundle and stops there, leaving what happens to it to the row that appears
    /// underneath.
    /// </summary>
    /// <remarks>
    /// Collecting and sending used to be one press, on the grounds that nobody collects a bundle
    /// for its own sake. True, and it left no room for the half a bundle cannot carry: what the
    /// user was trying to do when it went wrong. Splitting them buys the moment in between, which
    /// is where <see cref="DiagnosticNoteOverlay"/> now asks for exactly that.
    ///
    /// Off the UI thread because the bundle copies and compresses every log file there is, which on
    /// a machine that has filled its five archives is a dozen megabytes — not long, but long enough
    /// to freeze the window on a slow disk, and freezing while collecting a bug report is its own
    /// bug report. The button is disabled meanwhile so the same zip cannot be started twice.
    /// </remarks>
    private async void ExportDiagnosticsBtn_Click(object sender, RoutedEventArgs e)
    {
        ExportDiagnosticsBtn.IsEnabled = false;

        // A code from an earlier press describes an earlier upload. Leaving it on screen through
        // the next one invites it to be copied as though it were the new one.
        DiagnosticsResultPanel.Visibility = Visibility.Collapsed;

        try
        {
            ShowProgress(LocalizationService.Get("S.Settings.DiagnosticsExporting"));

            var path = await Task.Run(() => DiagnosticBundleService.Export());
            _lastBundlePath = path;

            ShowExported();
            FlashSuccess(LocalizationService.Get("S.Settings.DiagnosticsExported"));

            // Only where there is nowhere to send it. With an endpoint the panel that just appeared
            // is the next step and says so, and an Explorer window arriving over it is a second
            // instruction contradicting the first. Without one, this is still #126: the file exists
            // to be dragged into a forum post, and Explorer opens with it already selected.
            if (!DiagnosticUploadService.IsConfigured)
                DiagnosticBundleService.Reveal(path);
        }
        catch (Exception ex)
        {
            // If the collection failed there is no file to fall back to, which is why this one
            // names the error.
            ShowError(LocalizationService.Format("S.Settings.DiagnosticsFailed", ex.Message));
        }
        finally
        {
            ExportDiagnosticsBtn.IsEnabled = true;
        }
    }

    /// <summary>
    /// Opens the panel that asks what went wrong and sends the bundle with the answer attached.
    /// </summary>
    /// <remarks>
    /// The panel belongs to the shell rather than to this page, like the service one: its scrim has
    /// to cover the nav rail, and an upload in flight is exactly the moment the user must not be
    /// able to navigate away from the thing that will tell them how it went.
    /// </remarks>
    private void UploadDiagnosticsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_lastBundlePath is null) return;

        if (Window.GetWindow(this) is Shell.ShellWindow shell)
            shell.OpenDiagnosticNote(_lastBundlePath);
    }

    /// <summary>
    /// Brings the result panel in line with what became of the bundle, once the note panel is gone.
    /// </summary>
    /// <remarks>
    /// Public because the shell owns the note panel and hands its outcome back here — the same
    /// arrangement <see cref="RefreshServiceTiles"/> has with the service panel.
    ///
    /// Dismissing without sending leaves the panel exactly as the export left it: the bundle is
    /// still there, the Upload button is still there, and nothing has happened that the page has
    /// anything to say about.
    /// </remarks>
    public void ReportDiagnosticUpload(DiagnosticNoteResult result)
    {
        if (result.Code is { } code)
        {
            ShowUploaded(code);
            FlashSuccess(LocalizationService.Format("S.Settings.DiagnosticsUploaded", code));
            return;
        }

        if (result.AttemptFailed)
        {
            ShowNotUploaded();
            ShowWarning(LocalizationService.Get("S.Settings.DiagnosticsUploadFailed"));
        }
    }

    /// <summary>
    /// The panel as it looks when a bundle has been written and has not been sent anywhere.
    /// </summary>
    /// <remarks>
    /// Upload leads because it is the reason the export was pressed, and it is the only thing here
    /// that has not happened yet. It is absent entirely in a build with no endpoint, where the
    /// panel is a receipt rather than a step.
    /// </remarks>
    private void ShowExported()
    {
        DiagnosticsResultGlyph.Text = CompletedGlyph;
        DiagnosticsResultTitle.SetResourceReference(
            TextBlock.TextProperty, "S.Settings.DiagnosticsExportedTitle");
        DiagnosticsResultHint.SetResourceReference(
            TextBlock.TextProperty,
            DiagnosticUploadService.IsConfigured
                ? "S.Settings.DiagnosticsExportedHint"
                : "S.Settings.DiagnosticsNoEndpointHint");

        DiagnosticsCodeText.Visibility = Visibility.Collapsed;
        CopyDiagnosticsCodeBtn.Visibility = Visibility.Collapsed;
        UploadDiagnosticsBtn.Visibility =
            DiagnosticUploadService.IsConfigured ? Visibility.Visible : Visibility.Collapsed;

        ShowDiagnosticsResultPanel();
    }

    /// <summary>The panel as it looks when a bundle went up and came back with a code.</summary>
    private void ShowUploaded(string code)
    {
        DiagnosticsResultGlyph.Text = CompletedGlyph;
        DiagnosticsResultTitle.SetResourceReference(
            TextBlock.TextProperty, "S.Settings.DiagnosticsCodeLabel");
        DiagnosticsResultHint.SetResourceReference(
            TextBlock.TextProperty, "S.Settings.DiagnosticsUploadedHint");

        DiagnosticsCodeText.Text = code;
        DiagnosticsCodeText.Visibility = Visibility.Visible;
        CopyDiagnosticsCodeBtn.Visibility = Visibility.Visible;

        // It has been sent. Leaving the button there invites a second copy of the same bundle,
        // which arrives at the other end as a second report from someone who only had one problem.
        UploadDiagnosticsBtn.Visibility = Visibility.Collapsed;

        ShowDiagnosticsResultPanel();
    }

    /// <summary>
    /// The panel as it looks when the bundle was written but did not leave the machine.
    /// </summary>
    /// <remarks>
    /// The same panel rather than a different one, because the thing it is built around — Open file,
    /// pointing at the zip that exists either way — is what the user needs in both cases. What goes
    /// away is everything that would be a lie here: there is no code to copy, and nothing was
    /// uploaded for the thirty-day line to be about.
    ///
    /// One wording for every reason an upload can fail. Whether it was the network, the size or a
    /// refusal, the next move is the same: report it by hand and attach the file. Telling the four
    /// apart would offer a distinction the user cannot act on.
    ///
    /// The thirty-day line stays, unlike everything else that goes: it is about the copy on disk,
    /// which is kept for the same thirty days either way.
    /// </remarks>
    private void ShowNotUploaded()
    {
        DiagnosticsResultGlyph.Text = FailedGlyph;
        DiagnosticsResultTitle.SetResourceReference(
            TextBlock.TextProperty, "S.Settings.DiagnosticsUploadFailedTitle");
        DiagnosticsResultHint.SetResourceReference(
            TextBlock.TextProperty, "S.Settings.DiagnosticsNotUploadedHint");

        DiagnosticsCodeText.Visibility = Visibility.Collapsed;
        CopyDiagnosticsCodeBtn.Visibility = Visibility.Collapsed;

        // Stays, as the retry. The reasons an upload fails are mostly the ones that pass on their
        // own — a network coming back, a rate limit expiring — and the bundle it would send is
        // still sitting on the disk.
        UploadDiagnosticsBtn.Visibility = Visibility.Visible;

        ShowDiagnosticsResultPanel();
    }

    /// <summary>
    /// Shows the result panel, and scrolls to it when it has landed past the bottom of the page.
    /// </summary>
    /// <remarks>
    /// The panel appears at the foot of the last card on a page that scrolls, so on anything short
    /// of a tall window it arrives off screen. Without this the press looks like it did nothing:
    /// the status line flashes and fades, and everything it produced — the code, the upload button,
    /// the file — is somewhere the user has been given no reason to look.
    ///
    /// After a layout pass, because the panel became visible a moment ago and has no height yet;
    /// scrolling to a zero-height element lands in the wrong place.
    /// </remarks>
    private void ShowDiagnosticsResultPanel()
    {
        DiagnosticsResultPanel.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(new Action(RevealDiagnosticsResult), DispatcherPriority.Loaded);
    }

    /// <summary>Room left under the panel once it has been scrolled to, so it is not flush.</summary>
    private const double RevealPadding = 12;

    private static readonly Duration RevealDuration = new(TimeSpan.FromMilliseconds(280));

    /// <remarks>
    /// Animated rather than jumped, and that is the point rather than decoration: movement is what
    /// says something appeared down here, where an instant re-position is indistinguishable from
    /// the page having always looked that way — which is the thing this is trying to fix. Windows'
    /// animation setting is the local reduced-motion preference, and with it off the scroll goes
    /// straight there.
    /// </remarks>
    private void RevealDiagnosticsResult()
    {
        if (CardsScroll.Content is not FrameworkElement content) return;

        // False if the user has navigated off the page while the export was running, in which case
        // there is nothing on screen to scroll and no ancestor to measure against.
        if (!DiagnosticsResultPanel.IsVisible) return;

        var top = DiagnosticsResultPanel
            .TransformToAncestor(content)
            .Transform(new System.Windows.Point(0, 0)).Y;

        var target = Math.Min(
            top + DiagnosticsResultPanel.ActualHeight + RevealPadding - CardsScroll.ViewportHeight,
            CardsScroll.ScrollableHeight);

        // Only when it is genuinely out of sight. Moving the page under the eyes of someone who can
        // already see the panel is the same interruption for none of the benefit.
        if (target <= CardsScroll.VerticalOffset) return;

        if (!SystemParameters.ClientAreaAnimation)
        {
            CardsScroll.ScrollToVerticalOffset(target);
            return;
        }

        CardsScroll.BeginAnimation(ScrollOffsetProperty, new DoubleAnimation
        {
            From = CardsScroll.VerticalOffset,
            To = target,
            Duration = RevealDuration,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },

            // Held rather than released at the end, unlike every other animation on this page:
            // releasing hands the property back to its default of zero, and the callback below
            // would scroll the page to the top the moment the movement finished.
        });
    }

    /// <summary>
    /// What the scroll animation drives. <see cref="ScrollViewer.VerticalOffset"/> is read-only, so
    /// the animation moves this instead and every tick scrolls by hand.
    /// </summary>
    private static readonly DependencyProperty ScrollOffsetProperty =
        DependencyProperty.RegisterAttached(
            "ScrollOffset",
            typeof(double),
            typeof(SettingsPage),
            new PropertyMetadata(0.0, (d, e) =>
                ((ScrollViewer)d).ScrollToVerticalOffset((double)e.NewValue)));

    /// <summary>Segoe MDL2 Completed, the tick in a circle.</summary>
    private const string CompletedGlyph = "\uE930";

    /// <summary>Segoe MDL2 Important, the exclamation mark in a circle.</summary>
    private const string FailedGlyph = "\uE7BA";

    /// <summary>
    /// Points the card's explanation at whichever of the two stories is true for this build: with an
    /// endpoint compiled in there is somewhere to send the export afterwards; without one, nothing
    /// ever leaves the machine. The button itself says the same thing in both — it only exports.
    /// </summary>
    /// <remarks>
    /// A resource reference rather than an assignment, so it survives a language change — the page
    /// rebuilds itself on one, and a plain Text assignment would come back in the old language.
    ///
    /// A build with no endpoint is a supported state, not a broken one: it is what every build was
    /// until the worker was deployed, and what a user gets by pointing OVERTRANSLATE_DIAG_ENDPOINT
    /// at something that is not an address.
    /// </remarks>
    private void ApplyDiagnosticUploadAvailability()
    {
        var configured = DiagnosticUploadService.IsConfigured;

        DiagnosticsHintText.SetResourceReference(
            TextBlock.TextProperty,
            configured ? "S.Settings.DiagnosticsUploadHint" : "S.Settings.DiagnosticsHint");
    }

    /// <remarks>
    /// The clipboard is a shared, lockable resource, and the one thing that must not happen is the
    /// user walking away believing they have the code. On failure the code stays on screen and the
    /// line says to read it from there.
    /// </remarks>
    private void CopyDiagnosticsCodeBtn_Click(object sender, RoutedEventArgs e)
    {
        var code = DiagnosticsCodeText.Text;
        if (string.IsNullOrEmpty(code)) return;

        try
        {
            ClipboardWriter.SetText(code);
            FlashSuccess(LocalizationService.Get("S.Settings.DiagnosticsCodeCopied"));
        }
        catch (Exception)
        {
            ShowError(LocalizationService.Get("S.Settings.CopyFailed"));
        }
    }

    /// <remarks>
    /// Opens the zip rather than selecting it, because the question this button answers is "what did
    /// I just send" — and Explorer shows the three files inside a zip it opens.
    /// </remarks>
    private void OpenDiagnosticsBundleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_lastBundlePath is null) return;

        try
        {
            DiagnosticBundleService.Open(_lastBundlePath);
        }
        catch (Exception ex)
        {
            ShowError(LocalizationService.Format("S.Settings.OpenFolderFailed", ex.Message));
        }
    }

    // ── Hotkey recording ─────────────────────────────────────────────────────

    /// <summary>The field this box edits, or null for anything else.</summary>
    private HotkeyField? FieldOf(object sender) =>
        _hotkeyFields.FirstOrDefault(field => ReferenceEquals(field.Box, sender));

    /// <summary>The row that edits one action.</summary>
    private HotkeyField? FieldFor(HotkeyAction action) =>
        _hotkeyFields.FirstOrDefault(field => field.Action == action);

    /// <summary>The ✕ over a box: clears that shortcut.</summary>
    private void HotkeyClear_Click(object sender, RoutedEventArgs e)
    {
        if (_hotkeyFields.FirstOrDefault(f => ReferenceEquals(f.ClearButton, sender)) is { } field)
            ClearShortcut(field);
    }

    /// <summary>
    /// Turns a shortcut off by leaving it unset, which replaced the switch each row used to have.
    /// </summary>
    /// <remarks>
    /// Only the flag is written; the combination stays in the settings file and is simply not shown.
    /// Nothing offers it back — the way out of 未設定 is recording, which is where a combination
    /// another shortcut holds is refused. See <see cref="AppSettings.TranslationWindowHotkeyEnabled"/>.
    /// </remarks>
    private void ClearShortcut(HotkeyField field)
    {
        if (field.SetEnabled is not { } setEnabled) return;

        if (ReferenceEquals(_recording, field)) StopRecording();

        Persist(s => setEnabled(s, false));
        ShowStoredShortcut(field, SettingsService.Instance.Current);
        AfterShortcutChanged(field);
    }

    /// <summary>Rebinds the shortcuts and refreshes the rail after one of them changed.</summary>
    private void AfterShortcutChanged(HotkeyField field)
    {
        // The global hook holds the old trigger until it is rebound.
        if (System.Windows.Application.Current.MainWindow is MainWindow main)
            main.ReRegisterHotkey();

        // The nav rail advertises these beside 截圖翻譯 and 取詞翻譯 and is on screen right now, so it
        // has to be told; nothing else re-reads them until the shell is next shown or activated. The
        // other shortcuts are advertised nowhere, so there is nothing to refresh.
        if (field.AdvertisedInShell && Window.GetWindow(this) is Shell.ShellWindow shell)
            shell.RefreshHotkeyHints();
    }

    private static void ApplyCaptureTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.HotkeyInputKind = trigger.Kind;
        s.HotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.HotkeyModifiers = trigger.Modifiers;
            s.HotkeyVirtualKey = trigger.VirtualKey;
            s.HotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.HotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    private static void ApplyWindowTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.TranslationWindowHotkeyInputKind = trigger.Kind;
        s.TranslationWindowHotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.TranslationWindowHotkeyModifiers = trigger.Modifiers;
            s.TranslationWindowHotkeyVirtualKey = trigger.VirtualKey;
            s.TranslationWindowHotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.TranslationWindowHotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    private static void ApplyTextTranslateTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.TextTranslateHotkeyInputKind = trigger.Kind;
        s.TextTranslateHotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.TextTranslateHotkeyModifiers = trigger.Modifiers;
            s.TextTranslateHotkeyVirtualKey = trigger.VirtualKey;
            s.TextTranslateHotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.TextTranslateHotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    private static void ApplyRealtimePauseTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.RealtimePauseHotkeyInputKind = trigger.Kind;
        s.RealtimePauseHotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.RealtimePauseHotkeyModifiers = trigger.Modifiers;
            s.RealtimePauseHotkeyVirtualKey = trigger.VirtualKey;
            s.RealtimePauseHotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.RealtimePauseHotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    private static void ApplyQuickLookupTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.QuickLookupHotkeyInputKind = trigger.Kind;
        s.QuickLookupHotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.QuickLookupHotkeyModifiers = trigger.Modifiers;
            s.QuickLookupHotkeyVirtualKey = trigger.VirtualKey;
            s.QuickLookupHotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.QuickLookupHotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    private static void ApplyRealtimeCompareTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.RealtimeCompareHotkeyInputKind = trigger.Kind;
        s.RealtimeCompareHotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.RealtimeCompareHotkeyModifiers = trigger.Modifiers;
            s.RealtimeCompareHotkeyVirtualKey = trigger.VirtualKey;
            s.RealtimeCompareHotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.RealtimeCompareHotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    private static void ApplyCaptureToggleTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.CaptureToggleHotkeyInputKind = trigger.Kind;
        s.CaptureToggleHotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.CaptureToggleHotkeyModifiers = trigger.Modifiers;
            s.CaptureToggleHotkeyVirtualKey = trigger.VirtualKey;
            s.CaptureToggleHotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.CaptureToggleHotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    private static void ApplyCaptureCopyTextTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.CaptureCopyTextHotkeyInputKind = trigger.Kind;
        s.CaptureCopyTextHotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.CaptureCopyTextHotkeyModifiers = trigger.Modifiers;
            s.CaptureCopyTextHotkeyVirtualKey = trigger.VirtualKey;
            s.CaptureCopyTextHotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.CaptureCopyTextHotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    private static void ApplyCaptureEditSelectionTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.CaptureEditSelectionHotkeyInputKind = trigger.Kind;
        s.CaptureEditSelectionHotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.CaptureEditSelectionHotkeyModifiers = trigger.Modifiers;
            s.CaptureEditSelectionHotkeyVirtualKey = trigger.VirtualKey;
            s.CaptureEditSelectionHotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.CaptureEditSelectionHotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    private static void ApplyCapturePinTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.CapturePinHotkeyInputKind = trigger.Kind;
        s.CapturePinHotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.CapturePinHotkeyModifiers = trigger.Modifiers;
            s.CapturePinHotkeyVirtualKey = trigger.VirtualKey;
            s.CapturePinHotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.CapturePinHotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    private static void ApplyRealtimeHideTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.RealtimeHideHotkeyInputKind = trigger.Kind;
        s.RealtimeHideHotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.RealtimeHideHotkeyModifiers = trigger.Modifiers;
            s.RealtimeHideHotkeyVirtualKey = trigger.VirtualKey;
            s.RealtimeHideHotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.RealtimeHideHotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    private static void ApplyQuickTranslateTrigger(AppSettings s, ShortcutTrigger trigger, string display)
    {
        s.QuickTranslateHotkeyInputKind = trigger.Kind;
        s.QuickTranslateHotkeyDisplay = display;
        if (trigger.Kind == ShortcutInputKind.Keyboard)
        {
            s.QuickTranslateHotkeyModifiers = trigger.Modifiers;
            s.QuickTranslateHotkeyVirtualKey = trigger.VirtualKey;
            s.QuickTranslateHotkeyGamepadButton = GamepadShortcutButton.None;
        }
        else if (trigger.Kind == ShortcutInputKind.Gamepad)
        {
            s.QuickTranslateHotkeyGamepadButton = trigger.GamepadButton;
        }
    }

    /// <summary>
    /// Puts the stored shortcut in its box, and the administrator warning under the row when the
    /// shortcut is one that is listened for rather than registered — see the HotkeyElevatedNote
    /// style for why.
    /// </summary>
    /// <remarks>
    /// A shortcut that is not set reads 未設定 in the secondary colour, with no ✕ to clear it and no
    /// warning about a combination that is not in use. So does one holding a combination that may
    /// not be bound — an older version recorded Ctrl+C and Ctrl+V — because it is not registered
    /// either (<see cref="HotkeyBindings.Resolve"/>).
    /// </remarks>
    private static void ShowStoredShortcut(HotkeyField field, AppSettings settings)
    {
        var set = (field.IsSet?.Invoke(settings) ?? true) && HotkeyBindings.IsBindable(field.Trigger(settings));

        if (set)
        {
            field.Box.Text = field.Display(settings);
            field.Box.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
        }
        else
        {
            field.Box.Text = LocalizationService.Get("S.Settings.HotkeyUnset");
            field.Box.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "AppTextSecondary");
        }

        if (field.ClearButton is { } clear)
            clear.Visibility = set ? Visibility.Visible : Visibility.Collapsed;

        var trigger = field.Trigger(settings);
        field.ElevatedNote.Visibility = set && (trigger.IsMouse || trigger.IsKeySequence) && !RunsAsAdministrator
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// Whether this process holds administrator rights, in which case no other program outranks it
    /// and the listened-for shortcuts hear programs run as administrator too.
    /// </summary>
    /// <remarks>
    /// True both when the user started OverTranslate as administrator and when UAC is off, which
    /// gives every program an administrator's full rights. With UAC on and an ordinary start the
    /// token is the filtered one and this is false, even for an account in Administrators.
    /// Read once: a process's rights do not change while it runs.
    /// </remarks>
    private static readonly bool RunsAsAdministrator = ReadRunsAsAdministrator();

    private static bool ReadRunsAsAdministrator()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            // Not knowing is no reason to hide a warning that may apply.
            return false;
        }
    }

    private void StartRecording(HotkeyField field)
    {
        // Only one at a time: two boxes both asking to be pressed would leave the next key press
        // ambiguous to the user long before it was ambiguous to the code.
        StopRecording();

        _recording = field;
        field.Box.Text = LocalizationService.Get("S.Settings.HotkeyPromptAnyInput");
        field.Box.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
        if (field.ClearButton is { } clear) clear.Visibility = Visibility.Collapsed;
        field.Box.Focus();

        _recordSequences = new KeySequenceDetector(
            () => 0,
            key => Keyboard.IsKeyDown(KeyInterop.KeyFromVirtualKey((int)key)));
        GlobalAuxiliaryHotkeys.Paused = true;

        for (int i = 0; i < _recordGamepadButtons.Length; i++)
            _recordGamepadButtons[i] = GamepadInput.TryGetButtons(i, out var buttons) ? buttons : (ushort)0;
        _hotkeyGamepadRecordTimer.Start();
    }

    /// <summary>Ends recording and puts the stored trigger back in the box.</summary>
    /// <remarks>
    /// Reads the setting rather than remembering what was there, so this also serves as the way
    /// back after a successful capture: the new value has been persisted by then, and restoring
    /// from the settings shows it.
    /// </remarks>
    private void StopRecording()
    {
        _hotkeyGamepadRecordTimer.Stop();
        _ctrlCCommitTimer.Stop();
        _pendingCtrlC = null;
        _recordSequences = null;
        GlobalAuxiliaryHotkeys.Paused = false;
        if (_recording is not { } field) return;

        ShowStoredShortcut(field, SettingsService.Instance.Current);
        _recording = null;

        // The box asks to be pressed by being focused, so it has to stop being focused once it has
        // been: a box left carrying the focus ring after the shortcut is taken reads as still
        // waiting for one. Only when the focus is still here — the path in from LostFocus runs
        // after the user has already put it somewhere else, and clearing then would take it back.
        if (field.Box.IsKeyboardFocused) Keyboard.ClearFocus();
    }

    // Set when the click that pressed 可用按鍵 is the same one that closed its panel, so the click
    // does not open it again straight away. See HotkeyGuidePopup_Closed.
    private bool _ignoreHotkeyGuideClick;

    private void HotkeyGuideBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_ignoreHotkeyGuideClick) { _ignoreHotkeyGuideClick = false; return; }

        // Measured rather than read off the markup: the panel is as wide as its longest line, which
        // depends on the language. The frame's padding is shadow room, so the panel's own right
        // edge is the frame's less that padding.
        HotkeyGuideFrame.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        HotkeyGuidePopup.HorizontalOffset = HotkeyGuideBtn.ActualWidth
            - HotkeyGuideFrame.DesiredSize.Width
            + HotkeyGuideFrame.Padding.Right;
        HotkeyGuidePopup.IsOpen = !HotkeyGuidePopup.IsOpen;
    }

    /// <summary>
    /// Grows the panel out of its button's corner rather than switching it on.
    /// </summary>
    /// <remarks>
    /// Short and without overshoot: it is information appearing, not something the user threw.
    /// With animations turned off in Windows it simply appears.
    /// </remarks>
    private void HotkeyGuidePopup_Opened(object? sender, EventArgs e)
    {
        var scale = (ScaleTransform)HotkeyGuidePanel.RenderTransform;

        if (SystemParameters.ClientAreaAnimation)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var duration = TimeSpan.FromMilliseconds(160);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1, duration) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, duration) { EasingFunction = ease });
            HotkeyGuidePanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        }

        // So Esc reaches the panel: the popup is its own window and has no focus of its own.
        HotkeyGuidePanel.Focus();
    }

    private void HotkeyGuidePopup_Closed(object? sender, EventArgs e)
    {
        _ignoreHotkeyGuideClick = HotkeyGuideBtn.IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed;
    }

    private void HotkeyGuidePanel_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        HotkeyGuidePopup.IsOpen = false;
        HotkeyGuideBtn.Focus();
        e.Handled = true;
    }

    /// <summary>
    /// Every click on a focused box toggles recording — start, then stop, then start again.
    /// </summary>
    /// <remarks>
    /// GotFocus can only answer the first click, because the box stays focused after it. Without
    /// this the box would record once and then ignore every further click until focus had left and
    /// come back, which is the state a user lands in the moment they change their mind.
    ///
    /// The focusing click is left alone so it is not handled twice: GotFocus starts the recording
    /// that click asked for.
    /// </remarks>
    private void HotkeyBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FieldOf(sender) is not { } field || !field.Box.IsFocused) return;

        e.Handled = true;
        if (ReferenceEquals(_recording, field)) StopRecording();
        else StartRecording(field);
    }

    private void HotkeyBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (FieldOf(sender) is { } field && !ReferenceEquals(_recording, field))
            StartRecording(field);
    }

    private void HotkeyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (FieldOf(sender) is not { } field || !ReferenceEquals(_recording, field)) return;

        // Keep recording while focus moves inside this settings page. This is what lets the user
        // press a mouse button anywhere on the page after starting to record instead of having to
        // aim at the read-only box itself.
        if (Keyboard.FocusedElement is DependencyObject focused && IsDescendantOfThisPage(focused)) return;

        StopRecording();
    }

    private bool IsDescendantOfThisPage(DependencyObject child)
    {
        for (DependencyObject? current = child; current is not null; current = LogicalTreeHelper.GetParent(current))
            if (ReferenceEquals(current, this)) return true;
        return false;
    }

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recording is not { } recording || !ReferenceEquals(recording.Box, sender)) return;
        e.Handled = true;

        bool isSystemKey = e.Key == Key.System;
        var key = isSystemKey ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            StopRecording();
            return;
        }

        // Backspace or Delete on its own clears the shortcut — the keyboard's way to the ✕. Neither
        // can be a shortcut by itself (HotkeyBindings.IsBindable), so nothing recordable is lost. The
        // capture row cannot be cleared and just stops recording.
        if ((key == Key.Back || key == Key.Delete) && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (recording.SetEnabled is null) StopRecording();
            else ClearShortcut(recording);
            return;
        }

        if (RecordSequence(key, down: true, e.Timestamp)) return;

        // A held key repeats. Only Ctrl+C has anything left to wait for, and its repeat is not
        // the second C of Ctrl+C+C — the detector has already said so.
        if (e.IsRepeat) return;

        if (key == Key.LeftCtrl || key == Key.RightCtrl ||
            key == Key.LeftAlt  || key == Key.RightAlt  ||
            key == Key.LeftShift || key == Key.RightShift ||
            key == Key.LWin || key == Key.RWin)
            return;

        uint mods = 0;
        if (Keyboard.IsKeyDown(Key.LeftCtrl)  || Keyboard.IsKeyDown(Key.RightCtrl))  mods |= GlobalHotkey.MOD_CONTROL;
        if (isSystemKey || Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt)) mods |= GlobalHotkey.MOD_ALT;
        if (Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift)) mods |= GlobalHotkey.MOD_SHIFT;

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;

        var trigger = ShortcutTrigger.Keyboard(mods, vk);
        var prefix = GlobalHotkey.ModifiersToString(mods);
        var display = string.IsNullOrEmpty(prefix) ? key.ToString() : $"{prefix}+{key}";

        // Held back before the check below, which refuses Ctrl+C: it is also the start of Ctrl+C+C,
        // and only if no second C comes is it refused — see CommitPendingCtrlC.
        if (mods == GlobalHotkey.MOD_CONTROL && key == Key.C)
        {
            _pendingCtrlC = (recording, trigger, display);
            _ctrlCCommitTimer.Stop();
            _ctrlCCommitTimer.Start();
            return;
        }

        // A bare key is not merely watched, it is taken from every other application — so only the
        // keys that can afford to be taken are offered. See HotkeyBindings.IsBindable.
        if (!HotkeyBindings.IsBindable(trigger))
        {
            RefuseUnbindable(trigger);
            return;
        }

        CommitShortcut(recording, trigger, display);
    }

    /// <summary>
    /// Says why a combination cannot be a shortcut and puts the stored one back in the box.
    /// </summary>
    /// <remarks>
    /// Nothing is saved: the shortcut keeps whatever it had, or stays 未設定. Recording ends rather
    /// than waiting for another try, the same as every other refusal on this page, so the box never
    /// shows a prompt and an error at once; one click starts it again.
    ///
    /// Ctrl+C is most often reached by someone aiming for Ctrl+C+C whose second C came too late, so
    /// its message says how Ctrl+C+C is pressed rather than only that Ctrl+C is refused.
    /// </remarks>
    private void RefuseUnbindable(ShortcutTrigger trigger)
    {
        ShowError(LocalizationService.Get(
            HotkeyBindings.RefusalKey(trigger) ?? "S.Settings.HotkeyNeedsModifier"));
        StopRecording();
    }

    private void HotkeyBox_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_recording is not { } recording || !ReferenceEquals(recording.Box, sender)) return;
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        RecordSequence(key, down: false, e.Timestamp);
    }

    /// <summary>
    /// Feeds one key to the recording's sequence detector, committing Ctrl twice or Ctrl+C+C if it
    /// completes one. Returns whether it did.
    /// </summary>
    /// <remarks>
    /// The sequences are shown the way the 可用按鍵說明 panel draws them, not as text to translate:
    /// key names are the same in every language this application speaks.
    /// </remarks>
    private bool RecordSequence(Key key, bool down, int timestamp)
    {
        if (_recording is not { } recording || _recordSequences is not { } sequences) return false;

        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0 || sequences.OnKey(vk, down, unchecked((uint)timestamp)) is not { } hit) return false;

        _ctrlCCommitTimer.Stop();
        _pendingCtrlC = null;

        // Ctrl+C+C rather than Ctrl+C ×2: the plus says Ctrl stays held, where "×2" reads as Ctrl+C
        // pressed twice over — and letting go of Ctrl in between is exactly what does not count.
        // Ctrl+Ctrl follows suit; a key cannot be held twice, so it can only mean pressed twice.
        var display = hit.Kind == ShortcutInputKind.CtrlCC ? "Ctrl+C+C" : "Ctrl+Ctrl";
        CommitShortcut(recording, ShortcutTrigger.KeySequence(hit.Kind), display);
        return true;
    }

    /// <summary>No second C came: it was Ctrl+C after all, which is refused.</summary>
    /// <remarks>
    /// Committing it used to be what this did, and that is how 取詞翻譯 ended up on Ctrl+C and fired
    /// itself until the desktop's input stopped (2026-11-20). Ctrl+C is refused for every shortcut —
    /// see <see cref="HotkeyBindings.IsSentByThisApplication"/>.
    /// </remarks>
    private void CommitPendingCtrlC()
    {
        _ctrlCCommitTimer.Stop();
        if (_pendingCtrlC is not { } pending || !ReferenceEquals(_recording, pending.Field)) return;

        _pendingCtrlC = null;
        CommitShortcut(pending.Field, pending.Trigger, pending.Display);
    }

    /// <remarks>
    /// The left and right buttons are not offered, and cannot be: left is how the box is clicked to
    /// start recording in the first place, and a shortcut on either would fire on every click the
    /// user makes anywhere. That leaves middle and the two side buttons — matching what
    /// <see cref="GlobalAuxiliaryHotkeys"/> watches for.
    ///
    /// Handled is set so the press is not also acted on as a press: XButton1 and XButton2 are the
    /// browser's Back and Forward, which WPF routes to navigation.
    /// </remarks>
    private void SettingsPage_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_recording is not { } recording) return;

        var kind = e.ChangedButton switch
        {
            MouseButton.Middle => ShortcutInputKind.MouseMiddle,
            MouseButton.XButton1 => ShortcutInputKind.MouseX1,
            MouseButton.XButton2 => ShortcutInputKind.MouseX2,
            _ => ShortcutInputKind.Keyboard,
        };

        if (kind == ShortcutInputKind.Keyboard) return;

        e.Handled = true;
        CommitShortcut(
            recording,
            ShortcutTrigger.Mouse(kind),
            LocalizationService.Get(MouseButtonNameKey(kind)));
    }

    /// <summary>The string naming one mouse button in the shortcut box.</summary>
    private static string MouseButtonNameKey(ShortcutInputKind kind) => kind switch
    {
        ShortcutInputKind.MouseX1 => "S.Settings.MouseX1",
        ShortcutInputKind.MouseX2 => "S.Settings.MouseX2",
        _ => "S.Settings.MouseMiddle",
    };

    private void PollRecordingGamepad()
    {
        if (_recording is not { } recording)
        {
            _hotkeyGamepadRecordTimer.Stop();
            return;
        }

        for (int i = 0; i < _recordGamepadButtons.Length; i++)
        {
            if (!GamepadInput.TryGetButtons(i, out var current))
            {
                _recordGamepadButtons[i] = 0;
                continue;
            }

            ushort pressed = (ushort)(current & ~_recordGamepadButtons[i]);
            _recordGamepadButtons[i] = current;
            var button = GamepadInput.FirstButton(pressed);
            if (button == GamepadShortcutButton.None) continue;

            var display = LocalizationService.Format(
                "S.Settings.GamepadButton",
                GamepadInput.ButtonName(button));
            CommitShortcut(recording, ShortcutTrigger.Gamepad(button), display);
            return;
        }
    }

    /// <remarks>
    /// Windows keys a registration by window and combination, so the second shortcut to claim one is
    /// simply refused — RegisterHotKey returns false and nothing else happens. Left to itself that
    /// reads as a shortcut that stopped working for no reason, so the clash is refused here, where
    /// there is something to say about it. The mouse and controller buttons are not registered with
    /// Windows at all, but they go through the same refusal so that one button cannot silently do two
    /// different things.
    ///
    /// A shortcut that is not set does not hold its trigger — same rule as
    /// <see cref="HotkeyBindings"/>, so what the page refuses and what actually gets registered
    /// agree. Recording one sets it, and this is the only way back from 未設定, so a combination
    /// another shortcut holds can never come back on through a side door.
    /// </remarks>
    private void CommitShortcut(HotkeyField recording, ShortcutTrigger trigger, string display)
    {
        // Every recording path ends here, so this is the one check none of them can miss.
        if (!HotkeyBindings.IsBindable(trigger))
        {
            RefuseUnbindable(trigger);
            return;
        }

        var settings = SettingsService.Instance.Current;
        if (settings.Capture.CopyOnCtrlC && HotkeyBindings.UsesCaptureCopy(recording.Action, trigger))
        {
            ShowError(LocalizationService.Get("S.Settings.CaptureCopyConflict"));
            StopRecording();
            return;
        }

        var enabled = HotkeyBindings.Resolve(settings)
            .Where(binding => binding.Enabled)
            .Select(binding => binding.Action)
            .ToHashSet();

        var taken = _hotkeyFields.FirstOrDefault(
            field => !ReferenceEquals(field, recording) &&
                     enabled.Contains(field.Action) &&
                     field.Trigger(settings) == trigger);

        if (taken is not null)
        {
            ShowError(LocalizationService.Format(
                "S.Settings.HotkeyTaken", display, LocalizationService.Get(taken.NameKey)));
            StopRecording();
            return;
        }

        Persist(s =>
        {
            recording.Apply(s, trigger, display);
            recording.SetEnabled?.Invoke(s, true);
        });

        // After the write, so the box picks the new trigger up out of the settings.
        StopRecording();
        AfterShortcutChanged(recording);
    }
}
