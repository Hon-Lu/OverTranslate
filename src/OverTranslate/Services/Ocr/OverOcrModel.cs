namespace OverTranslate.Services.Ocr;

/// <summary>
/// Downloading opts in. Only explicit, horizontal Japanese uses this pack. A failed session
/// is bypassed until a new installation or a deliberate retry, even on a busy realtime loop.
/// </summary>
internal sealed class OverOcrModel
{
    internal const string Key = "overocr-ja";
    internal OcrLanguagePack Pack { get; }
    internal event EventHandler? Failed;

    // Identity distinguishes a retry or reinstall from an inference still finishing on the old files.
    internal sealed class Installation(OcrLanguagePack pack)
    {
        internal OcrLanguagePack Pack { get; } = pack;
    }
    private volatile Installation? _current;
    private bool _enabled = true;

    internal OverOcrModel(OcrLanguagePack pack)
    {
        Pack = pack;
        Pack.Changed += (_, _) => Refresh();
        Refresh();
    }

    internal bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            Refresh();
        }
    }

    private void Refresh() => _current = Enabled && Pack.IsReady ? new Installation(Pack) : null;

    internal bool Unavailable => Enabled && Pack.IsReady && _current is null;

    internal Installation? For(string language, bool vertical) =>
        !vertical && OcrLanguageRouter.Normalize(language) == "JA" ? _current : null;

    internal void Suspend(Installation installation)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _current, null, installation), installation))
            OcrLanguagePack.OnUi(() => Failed?.Invoke(this, EventArgs.Empty));
    }
}
