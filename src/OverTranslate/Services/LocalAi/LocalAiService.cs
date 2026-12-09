using System.IO;
using NLog;
using OverTranslate.Models;
using OverTranslate.Services.Providers;

namespace OverTranslate.Services.LocalAi;

/// <summary>A model ready to answer, for as long as the lease is held.</summary>
internal sealed record LocalAiReady(LocalAiLease Lease, string Format) : IDisposable
{
    public void Dispose() => Lease.Dispose();
}

/// <summary>What translating asks of 本機 AI 翻譯 — see <see cref="LocalAiProvider"/>.</summary>
internal interface ILocalAiBackend
{
    /// <summary>The model in use, started if it has to be.</summary>
    /// <exception cref="InvalidOperationException">Why it cannot be used, in the user's words.</exception>
    Task<LocalAiReady> ReadyAsync(CancellationToken token);
}

/// <summary>
/// 本機 AI 翻譯 as the application uses it: which model, downloading it, and the server that runs it.
/// </summary>
internal sealed class LocalAiService : ILocalAiBackend
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly object _sync = new();
    private Exception? _downloadFailure;
    private LocalAiModel? _failedModel;
    private bool _cancelled;

    internal LocalAiService(LocalAiModelStore store)
    {
        Store = store;
        Host = new LocalAiServerHost(
            (launch, token) => LocalAiServerProcess.StartAsync(Store.Runtime!.ServerPath, launch, token),
            () => TimeSpan.FromMinutes(SettingsService.Instance.Current.LocalAi.EffectiveIdleMinutes),
            checkIdleEvery: TimeSpan.FromSeconds(15));
        Store.Changed += (_, _) => RaiseChanged();
        Host.Changed += (_, _) => RaiseChanged();
    }

    internal LocalAiModelStore Store { get; }

    internal LocalAiServerHost Host { get; }

    /// <summary>Raised when anything the settings window shows has changed; on any thread.</summary>
    internal event EventHandler? Changed;

    private static LocalAiSettings Settings => SettingsService.Instance.Current.LocalAi;

    /// <summary>The model picked in settings, downloaded or not.</summary>
    internal LocalAiModel? ChosenModel => Store.Find(Settings.ModelId);

    /// <summary>The model in use, when it is here to use.</summary>
    internal LocalAiModel? ActiveModel =>
        Store.Find(Settings.ModelId) is { } model && Store.CanRun(model) ? model : null;

    /// <summary>Why the last download failed, and of which model; cleared by the next attempt.</summary>
    internal (LocalAiModel Model, Exception Error)? LastDownloadFailure
    {
        get
        {
            lock (_sync) return _failedModel is { } model ? (model, _downloadFailure!) : null;
        }
    }

    /// <summary>
    /// Whether the runtime can be imported from a file: only once getting it did not work — the
    /// download failed, or was cancelled — and it is still not here. Never otherwise: a download
    /// that goes well has no use for it.
    /// </summary>
    internal bool OffersRuntimeImport
    {
        get
        {
            if (Store.Runtime is not { IsReady: false }) return false;
            lock (_sync) return _failedModel is not null || _cancelled;
        }
    }

    /// <summary>Imports the runtime from a zip downloaded by hand; on success, what went wrong before is forgotten.</summary>
    internal async Task<LocalAiImportResult> ImportRuntimeAsync(string path)
    {
        var result = await Store.ImportRuntimeAsync(path).ConfigureAwait(false);
        if (result == LocalAiImportResult.Imported)
        {
            lock (_sync)
            {
                _failedModel = null;
                _downloadFailure = null;
                _cancelled = false;
            }

            RaiseChanged();
        }

        return result;
    }

    /// <summary>The dedicated graphics cards, asked once for this run.</summary>
    internal Task<IReadOnlyList<LocalAiGpuDevice>> GpusAsync() => LocalAiGpu.DetectAsync();

    /// <summary>
    /// Downloads a model and makes it the one in use, closing whatever was running. Nothing starts
    /// it: as for any model, that is the next translation's doing.
    /// </summary>
    internal async Task DownloadAsync(LocalAiModel model)
    {
        lock (_sync)
        {
            _failedModel = null;
            _downloadFailure = null;
            _cancelled = false;
        }

        try
        {
            await Store.DownloadAsync(model).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_sync) _cancelled = true;
            RaiseChanged();
            return;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Local AI model {Model:l} download failed", model.Id);
            lock (_sync)
            {
                _failedModel = model;
                _downloadFailure = ex;
            }

            RaiseChanged();
            return;
        }

        Use(model);
    }

    /// <summary>
    /// Makes a model the one in use and closes whatever was running. One that is not downloaded yet
    /// simply cannot translate until it is.
    /// </summary>
    internal void Use(LocalAiModel model)
    {
        var settings = SettingsService.Instance;
        if (settings.Current.LocalAi.ModelId != model.Id)
        {
            settings.Current.LocalAi.ModelId = model.Id;
            settings.Save();
            Host.Release();
        }

        RaiseChanged();
    }

    /// <summary>Removes a model, closing it first if it is the one in use.</summary>
    internal async Task DeleteAsync(LocalAiModel model)
    {
        if (Settings.ModelId == model.Id)
        {
            Host.Release();
            var settings = SettingsService.Instance;
            settings.Current.LocalAi.ModelId = "";
            settings.Save();
        }

        await Store.DeleteAsync(model);
        RaiseChanged();
    }

    /// <summary>Closes the model now. The next translation starts it again.</summary>
    internal void Release() => Host.Release();

    /// <summary>
    /// Why the chosen model cannot run. A custom model is the user's own file, which may have been
    /// moved, renamed or deleted since it was picked, and brings no runtime with it.
    /// </summary>
    private string NotRunnableReason(LocalAiModel? chosen) => chosen switch
    {
        { IsCustom: true } when !Store.IsAvailable(chosen) =>
            LocalizationService.Format("S.Error.LocalAiCustomMissing", chosen.File),
        not null when Store.LacksOnlyRuntime(chosen) => LocalizationService.Get("S.Error.LocalAiNoRuntime"),
        _ => LocalizationService.Get("S.Error.LocalAiNoModel"),
    };

    private LocalAiLaunch LaunchFor(LocalAiModel model) => new(model.Id, Store.PathOf(model), Chat: model.IsCustom);

    /// <inheritdoc/>
    public async Task<LocalAiReady> ReadyAsync(CancellationToken token)
    {
        var gpus = await GpusAsync().WaitAsync(token).ConfigureAwait(false);
        if (gpus.Count == 0)
            throw new InvalidOperationException(LocalizationService.Get("S.Error.LocalAiNoGpu"));

        if (Store.Catalog is null || ActiveModel is not { } model)
        {
            if (Store.Downloading is not null)
                throw new InvalidOperationException(LocalizationService.Format(
                    "S.Error.LocalAiDownloading", (int)(Store.Fraction * 100)));
            throw new InvalidOperationException(NotRunnableReason(ChosenModel));
        }

        try
        {
            var lease = await Host.AcquireAsync(LaunchFor(model), token).ConfigureAwait(false);
            return new LocalAiReady(lease, model.Format);
        }
        catch (LocalAiNoGpuException)
        {
            throw new InvalidOperationException(LocalizationService.Get("S.Error.LocalAiNoGpu"));
        }
        catch (LocalAiStartFailedException ex) when (model.IsCustom && !Store.IsAvailable(model))
        {
            // Taken away between the check above and the server opening it.
            throw new InvalidOperationException(LocalizationService.Format("S.Error.LocalAiCustomMissing", model.File), ex);
        }
        catch (LocalAiStartFailedException ex)
        {
            // Nothing was measured for a model of the user's own: a smaller one is not the only cure.
            throw new InvalidOperationException(
                LocalizationService.Get(model.IsCustom ? "S.Error.LocalAiCustomStartFailed" : "S.Error.LocalAiStartFailed"), ex);
        }
    }

    /// <summary>For app start: nothing yet — a partial download is kept for the retry.</summary>
    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
