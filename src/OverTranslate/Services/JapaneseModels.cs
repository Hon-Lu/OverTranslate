using OverTranslate.Services.Ocr;
using OverTranslate.Services.Ocr.Manga;

namespace OverTranslate.Services;

/// <summary>Shared by the settings card and both translation surfaces. Each direction keeps
/// its own installation, download and switch. Only the manga engine has a device preference.</summary>
internal static class JapaneseModels
{
    internal static OcrLanguagePack Horizontal => OcrLanguagePacks.OverOcr.Pack;
    internal static OcrLanguagePack Vertical { get; } =
        new("manga-vertical", "S.Settings.MangaModels", [], AppServices.MangaModels);

    internal static event EventHandler? Changed;

    internal static void Attach()
    {
        var settings = SettingsService.Instance;
        var manga = AppServices.Ocr.Manga;
        var horizontal = OcrLanguagePacks.OverOcr;

        void ApplySettings()
        {
            horizontal.Enabled = settings.Current.UseOverOcr;
            if (manga is null) return;
            manga.Device = settings.Current.MangaDevice;
            manga.Enabled = settings.Current.UseMangaModels;
        }

        // A fresh download starts enabled. Leave an installed sibling's preference intact.
        if (manga is not null && !Vertical.IsReady)
            settings.UpdateJapaneseModelOptions(useMangaModels: true);
        ApplySettings();

        if (manga is not null)
        {
            manga.EnabledChanged += (_, _) => OcrLanguagePack.OnUi(() =>
                settings.UpdateJapaneseModelOptions(useMangaModels: manga.Enabled));
            manga.Failed += (_, _) => OcrLanguagePack.OnUi(Raise);
        }
        horizontal.Failed += (_, _) => Raise();
        settings.JapaneseModelOptionsChanged += (_, _) =>
        {
            ApplySettings();
            Raise();
        };
        Observe(Horizontal);
        Observe(Vertical);
    }

    // The settings rows watch download percentages directly. Only a state transition
    // needs to refresh the toolbar and the realtime page.
    private static void Observe(OcrLanguagePack pack)
    {
        var previous = (pack.IsReady, pack.IsDownloading, pack.Failure);
        pack.Changed += (_, _) =>
        {
            var current = (pack.IsReady, pack.IsDownloading, pack.Failure);
            if (current == previous) return;
            previous = current;
            Raise();
        };
    }

    private static void Raise() => Changed?.Invoke(null, EventArgs.Empty);

    internal static JapaneseModelState State(bool vertical)
    {
        var pack = vertical ? Vertical : Horizontal;
        var store = pack.Store.State;
        var model = OcrLanguagePacks.OverOcr;
        var engine = vertical ? AppServices.Ocr.Manga?.Unavailable ?? MangaUnavailable.NotDownloaded
            : !model.Enabled ? MangaUnavailable.Disabled
            : model.Unavailable ? MangaUnavailable.LoadFailed : MangaUnavailable.None;
        return StateOf(store, engine, pack.Failure is not null,
            store == MangaModelState.NotDownloaded && pack.Store.HasOtherVersion);
    }

    internal static JapaneseModelState StateOf(MangaModelState store, MangaUnavailable engine,
        bool downloadFailed, bool otherVersion = false) => store switch
    {
        MangaModelState.Unavailable => JapaneseModelState.Hidden,
        MangaModelState.Downloading => JapaneseModelState.Downloading,
        MangaModelState.Ready => engine switch
        {
            MangaUnavailable.None => JapaneseModelState.Ready,
            MangaUnavailable.Disabled => JapaneseModelState.Disabled,
            _ => JapaneseModelState.Unusable,
        },
        _ when downloadFailed => JapaneseModelState.Failed,
        _ when otherVersion => JapaneseModelState.Outdated,
        _ => JapaneseModelState.NotDownloaded,
    };
}
