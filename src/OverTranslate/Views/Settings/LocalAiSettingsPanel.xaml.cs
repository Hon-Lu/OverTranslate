using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.LocalAi;
using OverTranslate.Services.Ocr.Manga;
using OverTranslate.Services.Providers;
// UseWindowsForms puts System.Windows.Forms in the implicit usings, so these names collide
using UserControl = System.Windows.Controls.UserControl;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Brush = System.Windows.Media.Brush;

namespace OverTranslate.Views.Settings;

/// <summary>What the 模型檔案 block shows.</summary>
internal enum LocalAiFileState
{
    NoModelChosen,
    /// <summary>A custom model whose file is not in the custom folder (any more).</summary>
    Missing,
    NoGpu,
    NotDownloaded,
    NoSpace,
    Downloading,
    Verifying,
    Failed,
    Ready,
}

/// <summary>本機 AI 翻譯's settings: which model, getting it, and how it is used.</summary>
/// <remarks>
/// Follows the download rather than holding it: the service owns that, so the window can be closed
/// and opened again while it runs, and comes back showing where it has got to.
/// </remarks>
public partial class LocalAiSettingsPanel : UserControl
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan ProgressEvery = TimeSpan.FromMilliseconds(150);

    /// <summary>Below this much free space where the models are kept, it is shown as a warning.</summary>
    internal const long LowSpaceBytes = 10_000_000_000;

    private readonly DispatcherTimer _save;
    private bool _loading;
    private bool _open;
    private LocalAiModel? _chosen;
    private IReadOnlyList<LocalAiGpuDevice>? _gpus;
    private DateTime _lastProgress;
    private LocalAiFileState? _shownState;
    private bool _shownImportOffer;
    private bool _detailsOpen;
    // What the last import from a file said was wrong with the file; null when nothing was.
    private string? _importError;
    private bool _importing;
    private bool _customSide;
    private LocalAiFolderWatcher? _watcher;
    private IReadOnlyList<LocalAiCustomFile>? _shownCustom;
    private bool _shownCustomReadable;

    /// <summary>Deleting a model was asked for; the question is drawn over the whole panel.</summary>
    internal event EventHandler<LocalAiModel>? DeleteModelRequested;

    public LocalAiSettingsPanel()
    {
        InitializeComponent();
        ThemeService.RefreshWhileLoaded(this, () =>
        {
            if (_open) RenderPicker();
        });
        SourceSwitch.SetLabels("S.LocalAi.SourceDefault", "S.LocalAi.CustomModels");
        SourceSwitch.IndexChanged += SourceSwitch_IndexChanged;
        _save = new DispatcherTimer { Interval = Debounce };
        _save.Tick += (_, _) =>
        {
            _save.Stop();
            SaveTexts();
        };
    }

    private static LocalAiService Service => AppServices.LocalAi;

    private static LocalAiSettings Settings => SettingsService.Instance.Current.LocalAi;

    // ── Open / close ─────────────────────────────────────────────────────────

    internal void Open()
    {
        _loading = true;
        try
        {
            var settings = Settings;
            _chosen = Service.Store.Downloading ?? Service.ChosenModel;
            _detailsOpen = false;
            _customSide = SideOnOpen(_chosen, settings.CustomSource);
            SourceSwitch.SelectedIndex = _customSide ? 1 : 0;

            SegmentRadio.IsChecked = !settings.Batch;
            BatchRadio.IsChecked = settings.Batch;
            StyleBox.Text = settings.Style;
            TimeoutBox.Text = settings.TimeoutSeconds?.ToString(CultureInfo.InvariantCulture) ?? "";
            UpdateTextChrome();

            var idle = LocalAiSettings.IdleChoices
                .Select(minutes => new IdleChoice(minutes, LocalizationService.Format("S.LocalAi.Minutes", minutes)))
                .ToList();
            IdleBox.ItemsSource = idle;
            IdleBox.SelectedItem = idle.First(choice => choice.Minutes == settings.EffectiveIdleMinutes);
        }
        finally
        {
            _loading = false;
        }

        if (!_open)
        {
            _open = true;
            Service.Changed += OnServiceChanged;
        }

        Render();
        _ = LoadGpusAsync();
        if (_customSide) LookAtCustomFolder();
    }

    /// <summary>Writes what is still waiting and stops following the service.</summary>
    internal void Close()
    {
        Flush();
        ModelPickerButton.IsChecked = false;
        if (!_open) return;
        _open = false;
        Service.Changed -= OnServiceChanged;
        StopWatching();
    }

    /// <summary>
    /// Looks at the custom folder now, and keeps watching it while the custom models are shown, so
    /// a file put there shows up without reopening anything. A watch that cannot be had, or has
    /// stopped working — a network drive, a folder deleted and made again — is made up for here:
    /// this runs again on every switch to the custom models and every opening of their list.
    /// </summary>
    /// <remarks>
    /// Everything that touches the disk is done off the UI thread: a network location that has gone
    /// away can take seconds to say so.
    /// </remarks>
    private void LookAtCustomFolder()
    {
        var store = Service.Store;
        var folder = store.CustomFolder;
        var current = _watcher is { IsBroken: false } watcher && watcher.Folder == folder ? watcher : null;
        _ = Task.Run(() =>
        {
            LocalAiFolderWatcher? started = null;
            // A folder deleted and made again is a folder the old watch no longer sees.
            var renew = current is null || !System.IO.Directory.Exists(folder);
            if (renew && store.EnsureCustomFolder())
                started = LocalAiFolderWatcher.TryStart(folder, () => _ = store.ScanCustomAsync());
            _ = store.ScanCustomAsync();
            if (!renew) return;

            Dispatcher.BeginInvoke(() =>
            {
                // Closed, switched back, or moved elsewhere while this was under way.
                if (!_open || !_customSide || store.CustomFolder != folder)
                {
                    started?.Dispose();
                    return;
                }

                StopWatching();
                _watcher = started;
            });
        });
    }

    private void StopWatching()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    private async Task LoadGpusAsync()
    {
        _gpus = await Service.GpusAsync();
        if (_open) Render();
    }

    private void OnServiceChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (!_open) return;
            var store = Service.Store;
            // The location changed under the window: the folder to watch did too.
            if (_customSide && _watcher is { } watcher && watcher.Folder != store.CustomFolder) LookAtCustomFolder();
            // Progress arrives many times a second, a change of state only now and then. A new look
            // at the custom folder is never skipped: it may come right after a render, and be the last.
            var state = StateNow();
            var customChanged = !ReferenceEquals(store.Custom, _shownCustom) || store.CustomReadable != _shownCustomReadable;
            if (SkipsRender(customChanged, state == _shownState, Service.OffersRuntimeImport == _shownImportOffer,
                    DateTime.UtcNow - _lastProgress)) return;
            Render();
        }, DispatcherPriority.Background);

    // ── What to show ─────────────────────────────────────────────────────────

    /// <summary>
    /// Whether a change can wait for the next render: only progress, which arrives many times a
    /// second, is thinned out. Anything else that changes what is shown renders at once — the state,
    /// the custom folder, and whether the runtime can be imported, which turns on with the state
    /// already shown (a cancel says so a moment after the download has ended).
    /// </summary>
    internal static bool SkipsRender(bool customChanged, bool sameState, bool sameImportOffer, TimeSpan sinceLastRender) =>
        !customChanged && sameState && sameImportOffer && sinceLastRender < ProgressEvery;

    /// <summary>What the 模型檔案 block shows, from the facts.</summary>
    /// <param name="gpuChecked">Whether the check for a card has finished.</param>
    /// <param name="missing">Whether it is a custom model whose file is not in the folder.</param>
    /// <param name="downloaded">Whether it can run: here, and the runtime with it.</param>
    internal static LocalAiFileState StateOf(
        bool hasModel, bool missing, bool gpuChecked, bool hasGpu, bool downloaded, bool downloading, bool verifying,
        bool failed, bool enoughSpace) =>
        !hasModel ? LocalAiFileState.NoModelChosen
        : missing ? LocalAiFileState.Missing
        : gpuChecked && !hasGpu ? LocalAiFileState.NoGpu
        : verifying ? LocalAiFileState.Verifying
        : downloading ? LocalAiFileState.Downloading
        : downloaded ? LocalAiFileState.Ready
        : failed ? LocalAiFileState.Failed
        : !enoughSpace ? LocalAiFileState.NoSpace
        : LocalAiFileState.NotDownloaded;

    /// <summary>
    /// Which list the window opens on: the one the model in use is from, and the one last looked at
    /// while there is none.
    /// </summary>
    internal static bool SideOnOpen(LocalAiModel? inUse, bool lastCustom) => inUse?.IsCustom ?? lastCustom;

    /// <summary>
    /// The model the list shown is about: the one in use when it is from that list, none when the
    /// other list is only being looked at. Looking is not choosing; picking a row is.
    /// </summary>
    internal static LocalAiModel? ShownOf(LocalAiModel? inUse, bool customSide) =>
        inUse is { } model && model.IsCustom == customSide ? model : null;

    /// <summary>The model in use when it is from the other list, said on the 目前使用 card; else null.</summary>
    internal static LocalAiModel? ElsewhereOf(LocalAiModel? inUse, bool customSide) =>
        inUse is { } model && model.IsCustom != customSide ? model : null;

    private LocalAiModel? Shown => ShownOf(_chosen, _customSide);

    /// <summary>
    /// Whether a custom model's file is there, by the last look at the folder rather than the disk:
    /// this is asked on every render, and a disk that went away can take seconds to say so.
    /// </summary>
    private static bool IsInFolder(LocalAiModel model)
    {
        var store = Service.Store;
        return store.CustomScanned ? store.Custom.Any(file => file.Model.Id == model.Id) : store.IsAvailable(model);
    }

    private LocalAiFileState StateNow() => StateFor(Shown);

    private LocalAiFileState StateFor(LocalAiModel? model)
    {
        var store = Service.Store;
        var thisOne = model is not null && store.Downloading?.Id == model.Id;
        var missing = model is { IsCustom: true } && !IsInFolder(model);
        var free = store.FreeSpace();
        return StateOf(
            model is not null,
            missing,
            _gpus is not null,
            _gpus is { Count: > 0 },
            model is not null && !missing && (model.IsCustom ? store.Runtime is { IsReady: true } : store.CanRun(model)),
            thisOne && store.Phase == LocalAiDownloadPhase.Downloading,
            thisOne && store.Phase == LocalAiDownloadPhase.Verifying,
            model is not null && Service.LastDownloadFailure?.Model.Id == model.Id,
            model is null || free is null || free.Value.FreeBytes >= store.SpaceNeeded(model));
    }

    private void Render()
    {
        var state = StateNow();
        _shownState = state;
        _shownImportOffer = Service.OffersRuntimeImport;
        _lastProgress = DateTime.UtcNow;

        var model = Shown;
        RenderPicker();
        RenderCustomFolder();
        // While the other list is looked at, the card says what is in use instead; on the custom
        // side with nothing picked from it, there is nothing to say.
        var elsewhere = ElsewhereOf(_chosen, _customSide);
        FileCard.Visibility = Show(elsewhere is null && (!_customSide || model is not null));
        RenderCurrent(elsewhere);

        var (chip, tone) = ChipOf(state, model);
        ApplyChip(FileChip, FileChipText, chip, tone);

        ChooseHint.Visibility = Show(state == LocalAiFileState.NoModelChosen);
        MissingNote.Visibility = Show(state == LocalAiFileState.Missing);
        DownloadPanel.Visibility = Show(state is LocalAiFileState.NotDownloaded or LocalAiFileState.NoSpace or LocalAiFileState.NoGpu);
        ProgressPanel.Visibility = Show(state is LocalAiFileState.Downloading or LocalAiFileState.Verifying);
        FailedPanel.Visibility = Show(state == LocalAiFileState.Failed);
        ReadyPanel.Visibility = Show(ShowsRun(state, model is null ? LocalAiServerState.Stopped : RunningState(model)));
        RenderImport(state);

        switch (state)
        {
            case LocalAiFileState.Missing:
                MissingNote.Text = LocalizationService.Format("S.LocalAi.CustomMissing", model!.File);
                RenderReady(model, restarts: false);
                break;
            case LocalAiFileState.NotDownloaded or LocalAiFileState.NoSpace or LocalAiFileState.NoGpu:
                RenderDownload(state, model!);
                break;
            case LocalAiFileState.Downloading or LocalAiFileState.Verifying:
                RenderProgress(state);
                break;
            case LocalAiFileState.Failed:
                FailedText.Text = FailureText(Service.LastDownloadFailure!.Value.Error);
                break;
            case LocalAiFileState.Ready:
                RenderReady(model!, restarts: true);
                break;
        }

        // The user's own file is the user's to remove, from the folder: it is never deleted from here.
        DeleteModelLink.Visibility = Show(model is not null && !model.IsCustom && Service.Store.IsDownloaded(model));
    }

    private static Visibility Show(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The chip of a state: its string key and tone; no key for no chip.</summary>
    private static (string Key, string Tone) ChipOf(LocalAiFileState state, LocalAiModel? model) => state switch
    {
        LocalAiFileState.NoModelChosen => ("", ""),
        LocalAiFileState.Missing => ("S.LocalAi.ChipMissing", "Error"),
        LocalAiFileState.NoGpu => ("S.LocalAi.ChipUnavailable", "Error"),
        LocalAiFileState.Downloading => ("S.LocalAi.ChipDownloading", "Accent"),
        LocalAiFileState.Verifying => ("S.LocalAi.ChipPreparing", "Accent"),
        LocalAiFileState.Failed => ("S.LocalAi.ChipFailed", "Error"),
        LocalAiFileState.Ready => ("S.LocalAi.ChipReady", "Success"),
        // The model is here already: what is not is the runtime.
        _ when model is not null && (model.IsCustom || Service.Store.IsDownloaded(model)) => ("S.LocalAi.ChipNoRuntime", "Warning"),
        _ => ("S.LocalAi.ChipNotDownloaded", "Warning"),
    };

    private static void ApplyChip(Border chip, TextBlock text, string key, string tone)
    {
        chip.Visibility = Show(key.Length > 0);
        if (key.Length == 0) return;
        text.Text = LocalizationService.Get(key);
        chip.SetResourceReference(Border.BackgroundProperty, tone switch
        {
            "Accent" => "AppAccentSubtle",
            "Success" => "MangaCardReadyBg",
            "Error" => "MangaCardErrorBg",
            _ => "AppWarningSubtle",
        });
        text.SetResourceReference(TextBlock.ForegroundProperty, tone == "Accent" ? "AppAccent" : $"App{tone}");
    }

    /// <summary>
    /// The 目前使用 card: which model is in use, and from which list, while the other list is looked
    /// at. Hidden when nothing is in use, or the list shown is its own.
    /// </summary>
    private void RenderCurrent(LocalAiModel? elsewhere)
    {
        CurrentCard.Visibility = Show(elsewhere is not null);
        if (elsewhere is null) return;
        CurrentName.Text = LocalizationService.Format(
            elsewhere.IsCustom ? "S.LocalAi.CurrentCustom" : "S.LocalAi.CurrentDefault", elsewhere.Name);
        CurrentName.ToolTip = elsewhere.IsCustom ? elsewhere.File : null;
        CurrentNote.Text = LocalizationService.Get(_customSide ? "S.LocalAi.SwitchToCustom" : "S.LocalAi.SwitchToDefault");
        var (chip, tone) = ChipOf(StateFor(elsewhere), elsewhere);
        ApplyChip(CurrentChip, CurrentChipText, chip, tone);
    }

    private static string Gigabytes(long bytes) => (bytes / 1e9).ToString("F2", CultureInfo.InvariantCulture);

    private static string OneDecimal(long bytes) => (bytes / 1e9).ToString("F1", CultureInfo.InvariantCulture);

    private static string Whole(long bytes) =>
        (bytes / 1e9).ToString(bytes >= 100_000_000_000 ? "F0" : "F1", CultureInfo.InvariantCulture);

    private void RenderDownload(LocalAiFileState state, LocalAiModel model)
    {
        var store = Service.Store;
        // With the model here already, all there is to get is the runtime.
        DownloadButtonText.Text = model.IsCustom || store.IsDownloaded(model)
            ? LocalizationService.Format("S.LocalAi.DownloadRuntime", (int)Math.Round(store.RuntimeDownloadSize / 1e6))
            : LocalizationService.Format("S.LocalAi.Download", Gigabytes(store.DownloadSize(model)));
        // A location on a drive that is not connected: said instead of the free space, and nothing
        // is downloaded until it is back or the location is changed.
        var unreachable = state == LocalAiFileState.NotDownloaded && !Services.Assets.AssetsRelocation.IsAccessible;
        DownloadButton.IsEnabled = state == LocalAiFileState.NotDownloaded && !unreachable && _gpus is { Count: > 0 } && store.Downloading is null;

        var free = store.FreeSpace();

        RuntimeNote.Text = LocalizationService.Format("S.LocalAi.RuntimeNote", (int)Math.Round((store.Runtime?.Runtime.Size ?? 0) / 1e6));
        RuntimeNote.Visibility = Show(state == LocalAiFileState.NotDownloaded && store.RuntimeDownloadSize > 0 && !store.IsAvailable(model));

        // The custom side has the free space under its list already.
        SpaceNote.Text = free is { } space ? LocalizationService.Format("S.LocalAi.FreeSpace", space.Drive, Whole(space.FreeBytes)) : "";
        SpaceNote.Visibility = Show(state == LocalAiFileState.NotDownloaded && free is not null && !model.IsCustom);
        SpaceChangeLink.Visibility = SpaceNote.Visibility;
        BlockedChangeLink.Visibility = Show(state == LocalAiFileState.NoSpace && !unreachable);

        BlockedNote.Visibility = Show(state != LocalAiFileState.NotDownloaded || unreachable);
        if (unreachable)
        {
            BlockedNote.Text = LocalizationService.Get("S.Assets.StoreUnreachable");
            BlockedNote.SetResourceReference(TextBlock.ForegroundProperty, "AppError");
        }
        else if (state == LocalAiFileState.NoGpu)
        {
            BlockedNote.Text = LocalizationService.Get("S.Error.LocalAiNoGpu");
            BlockedNote.SetResourceReference(TextBlock.ForegroundProperty, "AppError");
        }
        else if (state == LocalAiFileState.NoSpace && free is { } lacking)
        {
            BlockedNote.Text = LocalizationService.Format("S.LocalAi.NoSpace", lacking.Drive, OneDecimal(store.SpaceNeeded(model)), OneDecimal(lacking.FreeBytes));
            BlockedNote.SetResourceReference(TextBlock.ForegroundProperty, "AppWarning");
        }
    }

    /// <summary>
    /// 匯入, beside 重試 or the download button: only once getting the runtime failed or was
    /// cancelled, and it is still not here. A download that goes well never shows it.
    /// </summary>
    private void RenderImport(LocalAiFileState state)
    {
        var offers = Service.OffersRuntimeImport && state is LocalAiFileState.NotDownloaded or LocalAiFileState.Failed &&
                     Service.Store.Runtime is not null;
        ImportAfterCancelButton.Visibility = Show(offers && state == LocalAiFileState.NotDownloaded);
        ImportAfterFailureButton.Visibility = Show(offers && state == LocalAiFileState.Failed);
        ImportAfterCancelButton.IsEnabled = ImportAfterFailureButton.IsEnabled = !_importing;
        ImportPanel.Visibility = Show(offers);
        if (!offers)
        {
            _importError = null;
            return;
        }

        // 可手動下載 {檔名}，無須解壓縮，下載後直接匯入即可。 with the name a link to the release page.
        var runtime = Service.Store.Runtime!.Runtime;
        var format = LocalizationService.Get("S.LocalAi.ImportRuntimeNote");
        var at = format.IndexOf("{0}", StringComparison.Ordinal);
        ImportNote.Inlines.Clear();
        if (at < 0)
        {
            ImportNote.Inlines.Add(new System.Windows.Documents.Run(format));
        }
        else
        {
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(runtime.ZipName))
            {
                NavigateUri = runtime.ReleasePage,
            };
            link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "AppAccent");
            link.RequestNavigate += ReleasePage_RequestNavigate;
            ImportNote.Inlines.Add(new System.Windows.Documents.Run(format[..at]));
            ImportNote.Inlines.Add(link);
            ImportNote.Inlines.Add(new System.Windows.Documents.Run(format[(at + 3)..]));
        }

        ImportError.Text = _importError ?? "";
        ImportError.Visibility = Show(_importError is not null);
    }

    private static void ReleasePage_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }

        e.Handled = true;
    }

    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_importing || Service.Store.Runtime?.Runtime is not { } runtime) return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "ZIP (*.zip)|*.zip" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        _importing = true;
        _importError = null;
        Render();
        try
        {
            _importError = await Service.ImportRuntimeAsync(dialog.FileName) switch
            {
                LocalAiImportResult.WrongFile => LocalizationService.Format("S.LocalAi.ImportWrongFile", runtime.ZipName),
                LocalAiImportResult.Damaged => LocalizationService.Get("S.LocalAi.ImportDamaged"),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException or InvalidOperationException)
        {
            _importError = FailureText(ex);
        }
        finally
        {
            _importing = false;
        }

        if (_open) Render();
    }

    private void ChangeLocation_Click(object sender, RoutedEventArgs e) =>
        Shell.ShellWindow.Current?.OpenAssetsLocation();

    private void RenderProgress(LocalAiFileState state)
    {
        var store = Service.Store;
        var downloading = state == LocalAiFileState.Downloading;
        CancelButton.Visibility = Show(downloading);
        BackgroundNote.Visibility = Show(downloading);
        ProgressBar.Value = downloading ? store.Fraction : 1;
        ProgressBar.Opacity = downloading ? 1 : 0.55;

        if (state == LocalAiFileState.Verifying)
            ProgressText.Text = LocalizationService.Get("S.LocalAi.Verifying");
        else
        {
            var text = LocalizationService.Format(
                "S.LocalAi.Progress",
                Gigabytes(store.DownloadedBytes), Gigabytes(store.TotalBytes), (int)(store.Fraction * 100));
            if (store.Remaining is { } left)
                text += " · " + (left.TotalMinutes < 1
                    ? LocalizationService.Get("S.LocalAi.RemainingUnderMinute")
                    : LocalizationService.Format("S.LocalAi.Remaining", (int)Math.Ceiling(left.TotalMinutes)));
            ProgressText.Text = text;
        }
    }

    /// <summary>
    /// Whether what the model is doing is shown: when it can run, and while it still runs after its
    /// file was taken away, which Windows allows, so that it can be released.
    /// </summary>
    internal static bool ShowsRun(LocalAiFileState state, LocalAiServerState server) =>
        state == LocalAiFileState.Ready
        || (state == LocalAiFileState.Missing && server == LocalAiServerState.Running);

    // By id rather than through ActiveModel, which would go to the disk on every render.
    private static LocalAiServerState RunningState(LocalAiModel model) =>
        Settings.ModelId == model.Id ? Service.Host.State : LocalAiServerState.Stopped;

    /// <param name="restarts">Whether the next translation would start it again once released.</param>
    private void RenderReady(LocalAiModel model, bool restarts)
    {
        var host = Service.Host;
        var running = RunningState(model);
        var (key, dot) = running switch
        {
            LocalAiServerState.Running => ("S.LocalAi.Running", "AppSuccess"),
            LocalAiServerState.Starting => ("S.LocalAi.Starting", "AppAccent"),
            LocalAiServerState.Restarting => ("S.LocalAi.Restarting", "AppWarning"),
            LocalAiServerState.Failed => ("S.LocalAi.StartFailed", "AppError"),
            _ => ("S.LocalAi.Stopped", "AppTextSecondary"),
        };

        RunText.Text = LocalizationService.Get(key);
        RunDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dot);

        var isRunning = running == LocalAiServerState.Running;
        ReleaseButton.Visibility = Show(isRunning);
        ReleaseNote.Visibility = Show(isRunning && restarts);
        StoppedNote.Visibility = Show(running == LocalAiServerState.Stopped);
        DetailsButton.Visibility = Show(running == LocalAiServerState.Failed);
        DetailsBox.Text = host.FailureDetail;
        DetailsBox.Visibility = Show(running == LocalAiServerState.Failed && _detailsOpen);
    }

    private static string FailureText(Exception error) => MangaModelStore.Classify(error) switch
    {
        MangaDownloadFailure.Checksum => LocalizationService.Get("S.Settings.MangaModelsErrorChecksum"),
        MangaDownloadFailure.Disk => LocalizationService.Get("S.Settings.MangaModelsErrorDisk"),
        MangaDownloadFailure.Other => LocalizationService.Get("S.Settings.MangaModelsErrorOther"),
        _ => LocalizationService.Get("S.LocalAi.NetworkError"),
    };

    // ── The model list ───────────────────────────────────────────────────────

    /// <summary>One line of the list: a model, or a heading over a group of them.</summary>
    public sealed class ModelRow
    {
        internal LocalAiModel? Source { get; init; }
        public string Name { get; init; } = "";
        public string Description { get; init; } = "";
        public string File { get; init; } = "";
        public int FileColumn { get; init; } = 2;
        public string Vram { get; init; } = "";
        /// <summary>The whole name, when the row may cut it short; null for no tooltip.</summary>
        public string? NameTip { get; init; }
        public bool CanChoose { get; init; }
        public bool Star { get; init; }
        public double NameSize { get; init; } = 14;
        public int NameColumn { get; init; } = 1;
        public int NameColumnSpan { get; init; } = 1;
        public Thickness RowPadding { get; init; } = new(10, 7, 10, 7);
        public Brush? NameBrush { get; init; }
        public string Badge { get; init; } = "";
        public Brush? BadgeBackground { get; init; }
        public Brush? BadgeForeground { get; init; }
        public Visibility StarVisibility => Star ? Visibility.Visible : Visibility.Collapsed;
        public Visibility BadgeVisibility => Badge.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DescriptionVisibility => Description.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Whether a model fits on the largest of the cards.</summary>
    internal static bool Fits(LocalAiModel model, IReadOnlyList<LocalAiGpuDevice>? cards) =>
        cards is null or { Count: 0 } || model.VramMiB <= cards.Max(card => card.MemoryMiB);

    /// <summary>
    /// Whether a model can be picked. One already here can be even when it does not fit, or a change
    /// of card would leave its files with no way to be deleted.
    /// </summary>
    internal static bool CanChoose(LocalAiModel model, IReadOnlyList<LocalAiGpuDevice>? cards, bool downloaded) =>
        downloaded || Fits(model, cards);

    private Brush Resource(string key) => (Brush)FindResource(key);

    private void RenderPicker()
    {
        var model = Shown;
        var store = Service.Store;
        var custom = store.Custom;
        _shownCustom = custom;
        _shownCustomReadable = store.CustomReadable;

        // An empty custom folder has the drop zone in place of a list of nothing.
        var hasList = !_customSide || custom.Count > 0;
        ModelPickerButton.Visibility = Show(hasList);
        if (!hasList) ModelPickerButton.IsChecked = false;

        ModelPickerText.Text = model?.Name ?? LocalizationService.Get("S.LocalAi.ChooseModel");
        ModelPickerText.ToolTip = model is { IsCustom: true } ? model.File : null;
        ModelPickerText.SetResourceReference(TextBlock.ForegroundProperty, model is null ? "AppTextSecondary" : "AppTextPrimary");
        ModelPickerText.FontWeight = model is null ? FontWeights.Normal : FontWeights.SemiBold;
        // A model without a star keeps the star's width, so its name starts where it does in the
        // list; the custom list has no star column.
        ModelPickerStar.Visibility = model?.Recommended == true ? Visibility.Visible
            : model is null || _customSide ? Visibility.Collapsed : Visibility.Hidden;

        List<ModelRow> rows;
        if (_customSide)
        {
            rows = [CustomHeading()];
            rows.AddRange(custom.Select(RowForCustom));
        }
        else
        {
            if (store.Catalog is not { } catalog) return;
            var downloaded = store.Downloaded;
            rows = [Heading(LocalizationService.Get("S.LocalAi.Recommended"), first: true)];
            rows.AddRange(catalog.Recommended.Select(item => RowFor(item, downloaded)));
            rows.Add(Heading(LocalizationService.Get("S.LocalAi.OtherVersions"), first: false));
            rows.AddRange(catalog.Others.Select(item => RowFor(item, downloaded)));
        }

        _loadingList = true;
        ModelList.ItemsSource = rows;
        ModelList.SelectedItem = rows.FirstOrDefault(row => row.Source?.Id == model?.Id && row.Source is not null);
        _loadingList = false;
    }

    private bool _loadingList;

    /// <summary>A group's heading. The columns are named once, on the first.</summary>
    private ModelRow Heading(string text, bool first) => new()
    {
        Name = text,
        File = first ? LocalizationService.Get("S.LocalAi.ColumnFile") : "",
        Vram = first ? LocalizationService.Get("S.LocalAi.ColumnVram") : "",
        NameSize = 12.5,
        NameColumn = 0,
        NameColumnSpan = 2,
        RowPadding = new Thickness(10, first ? 4 : 12, 10, 2),
        NameBrush = Resource("AppTextSecondary"),
    };

    private ModelRow RowFor(LocalAiModel model, IReadOnlyList<LocalAiModel> downloaded)
    {
        var fits = Fits(model, _gpus);
        var isDownloaded = downloaded.Contains(model);
        var canChoose = CanChoose(model, _gpus, isDownloaded);
        return new ModelRow
        {
            Source = model,
            Name = model.Name,
            Description = model.DescriptionKey is { } key ? LocalizationService.Get(key) : "",
            File = $"{(model.Size / 1e9).ToString("F2", CultureInfo.InvariantCulture)} GB",
            Vram = $"{(model.VramMiB / 1024.0).ToString("F1", CultureInfo.InvariantCulture)} GB",
            CanChoose = canChoose,
            Star = model.Recommended,
            NameBrush = Resource(canChoose ? "AppTextPrimary" : "AppTextSecondary"),
            Badge = !fits ? LocalizationService.Get("S.LocalAi.NotEnoughVram")
                : isDownloaded ? LocalizationService.Get("S.LocalAi.DownloadedTag") : "",
            BadgeBackground = Resource(fits ? "MangaCardReadyBg" : "AppWarningSubtle"),
            BadgeForeground = Resource(fits ? "AppSuccess" : "AppWarning"),
        };
    }

    // ── The custom models ────────────────────────────────────────────────────

    /// <summary>
    /// Whether a file of the custom folder can be picked: any model, whatever its size. Nothing is
    /// estimated for a model of the user's own, so nothing is held against the card; one that does
    /// not fit says so when it fails to start.
    /// </summary>
    internal static bool CanChoose(LocalAiCustomFile file) => file.Status == LocalAiCustomStatus.Usable;

    /// <summary>The custom list's one heading. It has no VRAM column: there is no estimate to put in it.</summary>
    private ModelRow CustomHeading() => new()
    {
        Name = LocalizationService.Get("S.LocalAi.CustomModels"),
        File = LocalizationService.Get("S.LocalAi.ColumnFile"),
        FileColumn = 3,
        NameSize = 12.5,
        NameColumn = 0,
        NameColumnSpan = 3,
        RowPadding = new Thickness(10, 4, 10, 2),
        NameBrush = Resource("AppTextSecondary"),
    };

    private ModelRow RowForCustom(LocalAiCustomFile file)
    {
        var model = file.Model;
        var canChoose = CanChoose(file);
        return new ModelRow
        {
            Source = model,
            Name = model.Name,
            NameTip = model.File,
            File = $"{Gigabytes(model.Size)} GB",
            FileColumn = 3,
            NameColumn = 0,
            NameColumnSpan = 3,
            CanChoose = canChoose,
            NameBrush = Resource(canChoose ? "AppTextPrimary" : "AppTextSecondary"),
            Badge = canChoose ? "" : LocalizationService.Get("S.LocalAi.CustomUnsupported"),
            BadgeBackground = Resource("AppWarningSubtle"),
            BadgeForeground = Resource("AppWarning"),
        };
    }

    /// <summary>The drop zone or the line under the list, on the custom side; neither on the other.</summary>
    private void RenderCustomFolder()
    {
        var store = Service.Store;
        var hasFiles = store.Custom.Count > 0;
        DropZone.Visibility = Show(_customSide && !hasFiles);
        CustomLocationRow.Visibility = Show(_customSide && hasFiles);
        if (!_customSide) return;

        CustomPathText.Text = store.CustomFolder;
        var unreachable = !Services.Assets.AssetsRelocation.IsAccessible || !store.CustomReadable;
        var free = unreachable ? null : store.FreeSpace();
        var (text, brush) = unreachable
            ? (LocalizationService.Get("S.Assets.StoreUnreachable"), "AppError")
            : free is { } space
                ? (LocalizationService.Format("S.Assets.Free", space.Drive, Whole(space.FreeBytes)),
                   space.FreeBytes < LowSpaceBytes ? "AppWarning" : "AppTextSecondary")
                : ("", "AppTextSecondary");

        foreach (var line in new[] { DropSpaceText, CustomSpaceText })
        {
            line.Text = text;
            line.Visibility = Show(text.Length > 0);
            line.SetResourceReference(TextBlock.ForegroundProperty, brush);
        }

        DropOpenFolderButton.IsEnabled = !unreachable;
        OpenFolderLink.IsEnabled = !unreachable;
    }

    private void SourceSwitch_IndexChanged(object? sender, int index)
    {
        _customSide = index == 1;
        ModelPickerButton.IsChecked = false;
        _detailsOpen = false;
        Persist(settings => settings.CustomSource = _customSide);
        if (_customSide) LookAtCustomFolder();
        else StopWatching();
        Render();
    }

    // Opening the list is when it has to be right: a watch can miss things (a network drive).
    private void ModelPickerButton_Checked(object sender, RoutedEventArgs e)
    {
        if (_customSide) LookAtCustomFolder();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        ModelPickerButton.IsChecked = false;
        var store = Service.Store;
        if (!store.EnsureCustomFolder())
        {
            Render();
            return;
        }

        // Made just now, perhaps: watch it from here on.
        if (_customSide) LookAtCustomFolder();
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(store.CustomFolder) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }

    private void ModelList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingList || ModelList.SelectedItem is not ModelRow { Source: { } model }) return;
        ModelPickerButton.IsChecked = false;
        _chosen = model;
        _detailsOpen = false;
        Service.Use(model);
        Render();
    }

    // Picking the row already selected changes nothing, so SelectionChanged does not close the list.
    private void ModelList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(ModelList, source) is ListBoxItem { IsSelected: true })
            ModelPickerButton.IsChecked = false;
    }

    // ── Actions ──────────────────────────────────────────────────────────────

    private void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_chosen is { } model && Service.Store.Downloading is null && !_importing)
        {
            _importError = null;
            _ = Service.DownloadAsync(model);
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Service.Store.CancelDownload();

    private void ReleaseButton_Click(object sender, RoutedEventArgs e) => Service.Release();

    private void DetailsButton_Click(object sender, RoutedEventArgs e)
    {
        _detailsOpen = !_detailsOpen;
        Render();
    }

    private void DeleteModelLink_Click(object sender, RoutedEventArgs e)
    {
        if (_chosen is { } model) DeleteModelRequested?.Invoke(this, model);
    }

    /// <summary>A model is gone; the one that was chosen no longer is, if that was it.</summary>
    internal void OnModelDeleted(LocalAiModel model)
    {
        if (_chosen?.Id == model.Id) _chosen = null;
        Render();
    }

    /// <param name="Display">Read by name: it is what the shared combo box template shows.</param>
    public sealed record IdleChoice(int Minutes, string Display);

    // ── Settings ─────────────────────────────────────────────────────────────

    private void Persist(Action<LocalAiSettings> apply)
    {
        if (_loading) return;
        apply(Settings);
        SettingsService.Instance.Save();
    }

    private void Mode_Changed(object sender, RoutedEventArgs e) =>
        Persist(settings => settings.Batch = BatchRadio.IsChecked == true);

    private void IdleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IdleBox.SelectedValue is int minutes)
            Persist(settings => settings.IdleMinutes = minutes);
    }

    private void StyleBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateTextChrome();
        RestartSave();
    }

    private void RestartSave()
    {
        if (_loading) return;
        _save.Stop();
        _save.Start();
    }

    private void SaveTexts() => Persist(settings =>
    {
        settings.Style = StyleBox.Text.Trim();
        if (TryReadTimeout(out var timeout)) settings.TimeoutSeconds = timeout;
    });

    private void Flush()
    {
        RaiseTimeoutToMinimum();
        if (!_save.IsEnabled) return;
        _save.Stop();
        SaveTexts();
    }

    private void UpdateTextChrome()
    {
        StylePlaceholder.Visibility = Show(StyleBox.Text.Length == 0);
        TimeoutPlaceholder.Text = OpenAiCompatibleProvider.DefaultTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        TimeoutPlaceholder.Visibility = Show(TimeoutBox.Text.Length == 0);
        TimeoutError.Text = TryReadTimeout(out _)
            ? ""
            : LocalizationService.Format("S.Settings.OpenAiTimeoutMin", OpenAiCompatibleProvider.MinTimeoutSeconds);
        TimeoutError.Visibility = Show(TimeoutError.Text.Length > 0);
    }

    // The same rules as the OpenAI panel's box: see ServiceSettingsOverlay.
    private bool TryReadTimeout(out int? seconds)
    {
        seconds = null;
        var text = TimeoutBox.Text;
        if (text.Length == 0) return true;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value < OpenAiCompatibleProvider.MinTimeoutSeconds)
            return false;
        seconds = value;
        return true;
    }

    private void RaiseTimeoutToMinimum()
    {
        if (!TryReadTimeout(out _))
            TimeoutBox.Text = OpenAiCompatibleProvider.MinTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
    }

    private void TimeoutBox_PreviewTextInput(object sender, TextCompositionEventArgs e) => e.Handled = !IsDigits(e.Text);

    private void TimeoutBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space) e.Handled = true;
    }

    private void TimeoutBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(System.Windows.DataFormats.UnicodeText) is not string pasted || !IsDigits(pasted))
            e.CancelCommand();
    }

    private void TimeoutBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateTextChrome();
        RestartSave();
    }

    private void TimeoutBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => RaiseTimeoutToMinimum();

    private static bool IsDigits(string text) => text.Length > 0 && text.All(c => c is >= '0' and <= '9');
}
