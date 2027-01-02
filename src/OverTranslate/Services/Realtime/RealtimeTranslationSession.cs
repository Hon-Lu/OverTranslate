using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using NLog;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Providers;
using OverTranslate.Services.Realtime.Capture;

namespace OverTranslate.Services.Realtime;

/// <summary>
/// The continuous half of realtime translation: watches each region on its own loop and pays for
/// recognition and translation only when what it is watching has actually changed.
/// </summary>
/// <remarks>
/// This is a monitoring loop that may run for hours next to a game, so every stage exists to avoid
/// work rather than to do it:
/// <list type="bullet">
/// <item>a poll grabs a small rectangle and summarises it — an idle region costs only that;</item>
/// <item><see cref="RealtimeRegionState"/> decides when a changed frame is worth reading, so text
/// that is fading in or scrolling is recognised once rather than at every intermediate frame,
/// without ever waiting forever for a still frame that moving content will never produce;</item>
/// <item>recognised text that says the same thing as what is already on screen ends the pass without
/// a network call — see <see cref="TextSimilarity"/>, which is what keeps recognition's own jitter
/// from being mistaken for the words having changed;</item>
/// <item>a per-session cache means a line of dialogue that comes back (a repeated subtitle, a menu
/// the user reopens) is never translated twice.</item>
/// </list>
///
/// Each region runs on its own loop, no loop ever queues for the recogniser — a busy engine means
/// this poll is skipped, not that this region waits — and no loop waits for a translation it asked
/// for (see <see cref="RegionTranslationPump"/>). All three follow from what "realtime" costs when
/// it is not true: a shared loop makes every region wait out the slowest one, a queued pass answers
/// a frame that has already been replaced while delaying the frame that replaced it, and a loop
/// waiting on the network is a loop not watching the screen. The screenshot flow makes the opposite
/// trade, because its user is waiting for that one result and it will not come round again.
///
/// The OCR and translation services are handed in rather than created: they are the same instances
/// the screenshot flow uses, so the two features share one loaded ONNX runtime and one bounded pool
/// of inference slots instead of competing for the CPU with a second copy of each.
/// </remarks>
public sealed class RealtimeTranslationSession
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    // Fast enough that a subtitle appears to update as it changes, slow enough that the grab+hash
    // of a few small regions stays invisible in Task Manager. Owned by RealtimeRegionState, which
    // expresses every threshold that decides RECOGNITION against it — so this number sets how
    // quickly a change is noticed and nothing else. See the note on PollInterval there.
    private static readonly TimeSpan PollInterval = RealtimeRegionState.PollInterval;

    // Bounded so a long session on scrolling content cannot grow the cache without limit. Cleared
    // wholesale rather than evicted one by one: at this size the loss is one extra translation for
    // lines that are still on screen, and an LRU here would cost more to maintain than it saves.
    private const int TranslationCacheLimit = 400;

    // How many translations may be in flight across the whole session. More than one because a slow
    // answer must not delay the line after it, and only a few because a provider that has stopped
    // answering would otherwise accumulate work for as long as the session runs.
    //
    // Session-wide rather than per region: the free endpoints answer one account, and three regions
    // each allowed three of their own would put nine requests in flight at once — which is where a
    // provider starts rate-limiting, and a rate-limited pass fails, retries, and adds more load.
    private const int MaxConcurrentTranslations = 4;

    // How long a picture that is being scrolled is left unread, in polls: under two seconds. Long
    // enough to cover a scroll, which is over in less; short enough that text on content that
    // never stops moving is still found while it is there to be read.
    private const int MaxPollsScrolledPast = 12;

    private readonly OcrService _ocr;
    private readonly TranslationService _translation;

    // Shared by every region, and generation-tagged so a provider answer from before a pause cannot
    // repopulate the cache after that pause cleared it.
    private readonly RealtimeTranslationCache _translationCache = new();

    // Model context uses history. Every provider can share outstanding translations.
    private readonly RealtimeTranslationHistory _history = new();
    private readonly RealtimeInFlightTranslations _inFlight = new();

    // A session-wide failure — a missing API key, a provider that is down — reaches every region at
    // once. Held here rather than per region so three regions report it once between them, and so
    // the message lasts until every region that failed has got through again.
    private readonly RealtimeFailureBoard _failures = new();
    private CancellationTokenSource? _cts;

    // The loops of the current run, so a stop can tell whether they actually stopped — see
    // RealtimeLoopWatch.
    private IReadOnlyList<RegionLoop> _loops = [];

    // How many region loops are mid-pass. Only drives the busy indicator, so it is deliberately not
    // synchronised beyond being interlocked.
    private int _busyRegions;

    // Same shape of problem on the translation side: a provider that has stopped answering holds
    // every slot and refuses a read per poll per region. Session-wide rather than per-region,
    // because the slots are — one report says all there is to say about the provider.
    private int _slotExhaustionReported;

    // And once more for the recognition side. This one has never fired in a measured session — the
    // gate allows more concurrent inferences than a realtime session has regions — but "never on
    // this machine" is not "never", and the machines this ships to are smaller: the gate is derived
    // from the core count, so a four-core one allows a single inference at a time. Without a line in
    // the shipped log, a user there would see one block updating far less often than the others and
    // have no way to say why, and neither would anyone reading their report.
    private int _noSlotReported;

    // The engine this session runs with, chosen on 即時翻譯 and not shared with the rest of the
    // application. Set by Start before any region loop begins.
    private Models.TranslationProvider _provider;

    // The glossary the last pass was translated with — see GlossaryKey.
    private string _glossaryKey = "";
    private readonly object _glossaryGate = new();

    // What Resume needs to put the loops back the way Start left them. A paused session is still
    // the session the user framed: the blocks cannot change while it is paused, because everything
    // that could change them lives on a page a session has hidden. The languages and the engine can,
    // from the floating bar — see ChangeLanguages and ChangeProvider — and Resume starts on whatever
    // they are now.
    private IReadOnlyList<RealtimeRegion> _regions = [];
    private string _sourceLanguage = "";
    private string _targetLanguage = "";

    // Where the pixels come from. Handed in by the caller and owned by it — a pause must not tear
    // down a capture source that 繼續 is about to want back, and the caller is the only one that
    // knows which windows it had to keep out of frame to build it.
    private IRealtimeCaptureBackend? _capture;

    public RealtimeTranslationSession(OcrService ocr, TranslationService translation)
    {
        _ocr = ocr;
        _translation = translation;
    }

    /// <summary>Fresh lines for one region. Raised on a background thread.</summary>
    public event EventHandler<RealtimeRegionUpdate>? RegionUpdated;

    /// <summary>
    /// Raised when a region has stopped for good on an error it could not carry on from. Raised on a
    /// background thread. Failures the region keeps retrying are <see cref="CurrentFailure"/> instead.
    /// </summary>
    public event EventHandler<string>? Failed;

    /// <summary>
    /// Raised when <see cref="CurrentFailure"/> may have changed. Raised on a background thread;
    /// read the property when handling it rather than trusting the order these arrive in.
    /// </summary>
    public event EventHandler? FailureChanged;

    /// <summary>
    /// What a failure that is still being retried says (a missing API key, an engine that is down),
    /// or null once every region that failed has got through again, or the session stopped or paused.
    /// </summary>
    public string? CurrentFailure => _failures.Message;

    /// <summary>True while <see cref="RunAsync"/> is doing something more than hashing pixels.</summary>
    public event EventHandler<bool>? BusyChanged;

    /// <summary>
    /// True while the region loops are stopped by <see cref="Pause"/> — as opposed to never started,
    /// or ended by <see cref="Stop"/>.
    /// </summary>
    public bool IsPaused { get; private set; }

    /// <summary>
    /// The models the last <see cref="Start"/> found missing, loading — and for 「OpenAI 相容」 the
    /// translation model being warmed up: done once each has ended, however it ended, and already
    /// done when everything was in memory.
    /// </summary>
    public Task ModelsLoading { get; private set; } = Task.CompletedTask;

    /// <param name="capture">
    /// Where this session reads the screen. Must be a backend whose frames cannot contain this
    /// application's own overlays — see <see cref="IRealtimeCaptureBackend"/>, where that is a
    /// property of how a backend is built rather than something it is asked — because a session that
    /// can recognise its own overlays feeds on its own output (#94). Stays owned by the caller.
    /// </param>
    /// <param name="readAtOnce">
    /// Whether each region reads its first frame immediately instead of waiting for a poll and for
    /// the picture to settle. True for <see cref="Resume"/>; false when a session is starting, where
    /// both waits are earning their keep — see <see cref="RunRegionAsync"/>.
    /// </param>
    /// <param name="warmUp">
    /// Whether the translation model is warmed up — see <see cref="WarmUpTranslationAsync"/>. False
    /// only for a change of languages, which happens mid-session over a model that has just been
    /// translating.
    /// </param>
    public void Start(
        IReadOnlyList<RealtimeRegion> regions,
        string sourceLanguage,
        string targetLanguage,
        Models.TranslationProvider provider,
        IRealtimeCaptureBackend capture,
        bool readAtOnce = false,
        bool warmUp = true)
    {
        // Not the public Stop: this one is the tail of the previous run only when there was one,
        // and 繼續 comes through here with the same backend it is about to keep using. Reporting on
        // it now would put a partial total in the log every time the user unpauses, and the line is
        // supposed to be the closing summary of one run of translating.
        Stop(releaseRecogniser: false, reportCapture: false);

        _provider = provider;
        _regions = regions;
        _sourceLanguage = sourceLanguage;
        _targetLanguage = targetLanguage;
        _capture = capture;

        var cts = new CancellationTokenSource();
        _cts = cts;
        Interlocked.Exchange(ref _slotExhaustionReported, 0);
        Interlocked.Exchange(ref _noSlotReported, 0);
        Interlocked.Exchange(ref _busyRegions, 0);
        // Otherwise a session that ended on a failure would swallow the same one on the next run,
        // which is the run where the user is checking whether they fixed it.
        ClearFailures();

        Log.Info(
            "Realtime session started: {Count} region(s), {Src}->{Tgt}, provider={Provider}, capture={Capture}",
            regions.Count, sourceLanguage, targetLanguage, provider, capture.Name);
        LogProfiles(regions);

        // A watched region is idle between lines, and the recogniser cannot tell that from a tray
        // icon nobody has touched all afternoon. Told explicitly, it stops releasing the model that
        // the next line is about to need — loads now whatever it will read with and does not have
        // yet, and lets the manga models go if no block will read with them. See
        // OcrService.KeepWarmForRealtime.
        //
        // The translation model is asked to load beside it, and the bar's 載入模型中… waits for both:
        // to the user it is one wait for the session to be ready, whichever model it is on.
        ModelsLoading = Task.WhenAll(
            _ocr.KeepWarmForRealtime(
                sourceLanguage, regions.Any(region => region.Orientation == RealtimeTextOrientation.Vertical),
                regions.Any(region => region.Orientation == RealtimeTextOrientation.Horizontal),
                regions.Any(region => region.Orientation == RealtimeTextOrientation.Auto)),
            warmUp ? WarmUpTranslationAsync(provider, sourceLanguage, targetLanguage, cts.Token) : Task.CompletedTask);

        // One loop per region rather than one loop over the regions. Sharing a loop made every
        // region wait out the slowest one: with three regions and a half-second recognition apiece,
        // the third could not update more than about twice a second no matter how little had
        // changed in it. All of this is background work anyway — the grab is a BitBlt, recognition
        // is CPU-bound, translation is I/O — so none of it belongs on the dispatcher, which has an
        // interface to keep responsive for as long as this runs.
        var loops = new List<RegionLoop>(regions.Count);
        foreach (var region in regions)
            loops.Add(StartLoop(region, sourceLanguage, targetLanguage, readAtOnce, cts.Token));
        _loops = loops;
    }

    /// <summary>
    /// Starts one region's loop, on a token of its own under <paramref name="run"/>: a pause or a
    /// stop cancels them all through the run's, and a mode changed on one block cancels only that
    /// block's — see <see cref="ChangeProfiles"/>.
    /// </summary>
    private RegionLoop StartLoop(
        RealtimeRegion region, string sourceLanguage, string targetLanguage, bool readAtOnce, CancellationToken run)
    {
        var stopper = CancellationTokenSource.CreateLinkedTokenSource(run);
        var token = stopper.Token;
        var step = new StepMarker("starting");
        // Everything this region draws goes to the screen through here — see RealtimeScrollFollow.
        var follow = new RealtimeScrollFollow(
            region.Id,
            (lines, generation) => RaiseRegionUpdated(new RealtimeRegionUpdate(region.Id, lines, generation) { Loop = token }),
            region.Profile.HideWhileScrolling);
        var loop = Task.Run(
            () => RunRegionAsync(region, sourceLanguage, targetLanguage, readAtOnce, step, follow, token),
            token);
        // Disposed once the loop is over, which unhooks it from the run's token: a session tuned
        // for an hour restarts the same block hundreds of times under one run.
        _ = loop.ContinueWith(_ => stopper.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return new RegionLoop(region.Id, loop, step) { Stopper = stopper, Follow = follow };
    }

    /// <summary>
    /// Has the translation model loaded while the screen is first being read, rather than in front
    /// of the first line.
    /// </summary>
    /// <remarks>
    /// <para>A local model takes seconds to load on the request that finds it missing — measured, most
    /// of the first request — and the server lets it go again after a few idle minutes, which a pause
    /// easily is. So every start and every 繼續 sends one short request first, whatever the server
    /// and wherever it is: whether the model is still in memory is the server's to know, and when it
    /// is the request costs a token. See <see cref="TranslationService.WarmUpAsync"/>.</para>
    ///
    /// <para>Never fails. A server that refuses this refuses the first translation too, and that is
    /// where the user is told, in the words the failure has there; saying it twice, the first time
    /// for a request they never asked for, would only be noise. Not awaited by anything but the
    /// bar's hint: the first pass goes out when it is ready, and a server that answers one request
    /// at a time puts it behind this one.</para>
    /// </remarks>
    private async Task WarmUpTranslationAsync(
        Models.TranslationProvider provider, string sourceLanguage, string targetLanguage, CancellationToken token)
    {
        try
        {
            await _translation.WarmUpAsync(provider, sourceLanguage, targetLanguage, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Paused or ended before the model answered; nothing to say.
        }
        catch (Exception ex)
        {
            // The kind only: what the server said is the first translation's to show.
            Log.Info("Realtime translation warm-up failed ({Kind}); not reported", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Stops watching the screen without ending the session.
    /// </summary>
    /// <remarks>
    /// For the scene the user does not want translated: a cutscene they have already read, a menu
    /// they know by heart, anything where the overlays are in the way rather than helping. Ending
    /// the session would work too, and would cost them their blocks and a trip back through the
    /// shell window to draw them again — this keeps the whole arrangement and only stops the work.
    ///
    /// The poll loops are cancelled; the recogniser is not. It used to be handed back here, on the
    /// reasoning that a paused session holding hundreds of MB is indistinguishable from one that was
    /// never paused — but the memory is not what the user is waiting for. Loading the model again was
    /// measured at 575–1027ms against a steady state of 234ms
    /// (see <see cref="Ocr.OnnxOcrEngine.SetKeepWarm"/>), and every millisecond of it lands inside
    /// the first poll after 繼續, which is the one moment in a session where somebody is watching the
    /// screen waiting for words to appear. A pause is "not now", and the arrangement is still framed
    /// and still theirs; the press that means "done" is the one that ends the session, and that is
    /// where the memory goes back — see <see cref="Stop"/>. Until then the models stay held warm.
    ///
    /// What has already been translated does not go with it. An answer still in flight must not land
    /// on screen after the pause — the scene has moved on — but that is a statement about a pass, not
    /// about the wording it was carrying: "this source text translates to that" is still true when the
    /// user comes back. So the cache is fenced rather than emptied, and 繼續 over content that has not
    /// changed reads the region once and draws it again without a second trip to the provider. The
    /// paragraph above is why that trip was the one worth removing: it is the only stage here whose
    /// duration this application does not control.
    /// </remarks>
    /// <returns>The generation assigned to this pause, for rejecting older queued UI updates.</returns>
    public int Pause()
    {
        StopLoops();
        IsPaused = true;

        var generation = _translationCache.Fence();

        // Human-paced, and the first thing to check when a session is reported as having stopped
        // updating — unlike the per-poll traffic, which has to stay at Debug.
        Log.Info("Realtime session paused: region loops stopped, recogniser and translations kept");
        return generation;
    }

    /// <summary>
    /// Starts watching again after <see cref="Pause"/>, with the blocks, languages and engine the
    /// session was started with.
    /// </summary>
    /// <remarks>
    /// Every region begins from an empty view of the screen, so whatever is on screen now is read
    /// rather than compared against a frame from before the pause. Read, but not necessarily
    /// translated again: the reading is looked up in the cache the pause fenced rather than emptied,
    /// so a scene that has not changed comes back as fast as one recognition pass. A scene that has
    /// changed pays what it always did.
    /// </remarks>
    public void Resume()
    {
        if (!IsPaused || _capture is not { } capture) return;

        Log.Info("Realtime session resuming: every region read at once, from scratch");
        Start(_regions, _sourceLanguage, _targetLanguage, _provider, capture, readAtOnce: true);
    }

    /// <summary>The engine this session translates with, as <see cref="Resume"/> would start it with.</summary>
    public Models.TranslationProvider Provider => _provider;

    /// <summary>The language this session reads, as <see cref="Resume"/> would start it with.</summary>
    public string SourceLanguage => _sourceLanguage;

    /// <summary>The language this session translates into, as <see cref="Resume"/> would start it with.</summary>
    public string TargetLanguage => _targetLanguage;

    /// <summary>
    /// Changes the language pair from the floating bar, without ending the session (#345).
    /// </summary>
    /// <remarks>
    /// <para>A running session starts again on the new pair at once, reading every region the way
    /// <see cref="Resume"/> does — the user has just asked, and is watching for the words. Starting
    /// again rather than patching the loops in place is what loads the recogniser and the manga
    /// models the new source needs, and lets go of the ones it no longer does: see
    /// <see cref="Start"/> and OcrService.KeepWarmForRealtime.</para>
    ///
    /// <para>A paused session stays paused and only remembers the pair: 繼續 is what starts it, on
    /// the pair the user chose last. Loading models for a session the user has stopped would be
    /// spending memory on a press they may never make.</para>
    ///
    /// <para>Either way the cache is fenced, as a pause does. A pass that was already in flight was
    /// read and translated for the old pair; its answer must reach neither the screen nor the cache
    /// the new pair's passes read from. The entries themselves are keyed by the pair, so nothing
    /// already remembered can be served for the wrong one.</para>
    /// </remarks>
    /// <returns>The generation from here on, for rejecting older queued UI updates.</returns>
    public int ChangeLanguages(string sourceLanguage, string targetLanguage)
    {
        var running = !IsPaused && _capture is not null;

        // The loops first, then the fence: a loop that posted between the two would have taken the
        // new generation for a pass read with the old pair.
        if (running) StopLoops();
        var generation = _translationCache.Fence();

        // After the fence, so an answer for the old pair finishing now is refused by the history
        // rather than kept in it: lines and translations into the language just left would read to
        // the model as the way to translate into the new one.
        _history.Clear();

        Log.Info("Realtime session languages changed: {OldSrc}->{OldTgt} to {Src}->{Tgt}, {State}",
            _sourceLanguage, _targetLanguage, sourceLanguage, targetLanguage,
            running ? "restarting at once" : IsPaused ? "still paused" : "not started");

        _sourceLanguage = sourceLanguage;
        _targetLanguage = targetLanguage;

        if (running)
            Start(_regions, sourceLanguage, targetLanguage, _provider, _capture!, readAtOnce: true, warmUp: false);

        return generation;
    }

    /// <summary>
    /// Translates with another engine from here on, without ending the session — picked from the
    /// floating bar's translation panel.
    /// </summary>
    /// <remarks>
    /// <para>The same steps as <see cref="ChangeLanguages"/>, for the same reasons: a running session
    /// starts again at once and reads every region the way <see cref="Resume"/> does, and a paused one
    /// stays paused and only remembers the engine for 繼續.</para>
    ///
    /// <para>Unlike a change of languages, the start warms the engine up. The model a change of
    /// languages restarts over has just been translating; a newly picked one may not be loaded at all
    /// — a local model takes seconds — and the bar's 載入模型中… waits for it the way it does when a
    /// session starts.</para>
    ///
    /// <para>The fence keeps an answer from the old engine off the screen and out of the cache, and the
    /// history goes for the reason it goes on a change of languages: another engine's translations
    /// are not examples for this one. What is already in the cache stays, keyed by engine, so going
    /// back to the engine just left finds the lines still on screen without asking it again.</para>
    /// </remarks>
    /// <returns>The generation from here on, for rejecting older queued UI updates.</returns>
    public int ChangeProvider(Models.TranslationProvider provider)
    {
        var running = !IsPaused && _capture is not null;

        // The loops first, then the fence — see ChangeLanguages.
        if (running) StopLoops();
        var generation = _translationCache.Fence();
        _history.Clear();

        Log.Info("Realtime session provider changed: {Old} to {New}, {State}",
            _provider, provider,
            running ? "restarting at once" : IsPaused ? "still paused" : "not started");

        _provider = provider;

        if (running)
            Start(_regions, _sourceLanguage, _targetLanguage, provider, _capture!, readAtOnce: true);

        return generation;
    }

    /// <summary>
    /// Puts the blocks on the modes the user has just changed, without ending the session — a mode
    /// edited on the page, or one deleted, which leaves its blocks on 標準.
    /// </summary>
    /// <remarks>
    /// <para>The same blocks: only <see cref="RealtimeRegion.Profile"/> is meant to differ. A block
    /// whose mode resolves to the same values as before is no reason to do anything, so nothing is
    /// done unless one of them really changed.</para>
    ///
    /// <para>A running session starts each changed block again on its new mode at once, read at once,
    /// as <see cref="ChangeLanguages"/> does for every block and for the same reason: everything a
    /// region loop took from its mode when it started — the read timing, the empty reads it waits
    /// out, the detector size — is taken again, and nothing is left running on an old value. A new
    /// detector size is a new reading of the frame by construction. What is not done is fence the
    /// cache or clear the history: the languages are the same and so is every translation already
    /// made, and a pass still in flight was cancelled with its loop.</para>
    ///
    /// <para>Only the changed blocks. A mode can be tuned from the running bar while the user watches
    /// (翻譯中調整模式), a value at a time; restarting every block for each of them blanked and re-read
    /// blocks nobody touched, and stacked one abandoned recognition per block per change behind the
    /// recogniser's gate — a pass already inside it cannot be called back. The models do not change
    /// with a mode (only the language and the direction pick them), so nothing is loaded either.</para>
    ///
    /// <para>Paused, or between sittings, the new modes are only remembered: 繼續 and 開始翻譯
    /// start on them.</para>
    /// </remarks>
    /// <returns>Whether any block's mode changed.</returns>
    public bool ChangeProfiles(IReadOnlyList<RealtimeRegion> regions)
    {
        if (regions.Count == _regions.Count && regions.Zip(_regions).All(pair => pair.First == pair.Second))
            return false;

        // Not the same blocks — never sent from the bar or the page, which only change modes — is
        // a new arrangement, and gets the whole restart it always did.
        if (regions.Count != _regions.Count ||
            regions.Zip(_regions).Any(pair => pair.First with { Profile = pair.Second.Profile } != pair.Second))
            return RestartAll(regions);

        // 滾動時隱藏譯文 reads nothing differently either, but the loop draws with it: a running
        // loop's follow is told and redraws at once, and the region kept for the block takes the new
        // value, so a loop started later (繼續, a change that does read differently) starts on it.
        var hideChanged = Enumerable.Range(0, regions.Count)
            .Where(index => regions[index].Profile.HideWhileScrolling != _regions[index].Profile.HideWhileScrolling)
            .ToList();
        if (hideChanged.Count > 0)
        {
            var kept = _regions.ToArray();
            foreach (var index in hideChanged)
                kept[index] = kept[index] with
                {
                    Profile = kept[index].Profile with { HideWhileScrolling = regions[index].Profile.HideWhileScrolling },
                };
            _regions = kept;
            Log.Info("Realtime session hide-while-scrolling changed: region(s) {Regions:l}",
                string.Join(",", hideChanged.Select(index => $"{regions[index].Id}={(regions[index].Profile.HideWhileScrolling ? "on" : "off")}")));
            if (!IsPaused && _capture is not null && _cts is not null && _loops.Count == regions.Count)
                foreach (var index in hideChanged)
                    if (_loops[index].Follow is { } follow)
                        follow.HideWhileMoving = regions[index].Profile.HideWhileScrolling;
        }

        // 譯文對齊 alone reads nothing differently: the overlays redraw themselves (see
        // RealtimeBlockWindow.SetLayout). The regions the loops hold are kept for those blocks, so
        // the next comparison is still against what each loop reads with.
        var changed = Enumerable.Range(0, regions.Count)
            .Where(index => !regions[index].Profile.ReadsLike(_regions[index].Profile))
            .ToList();
        if (changed.Count == 0) return false;

        var running = !IsPaused && _capture is not null && _cts is not null && _loops.Count == regions.Count;
        Log.Info("Realtime session modes changed: {State:l}, region(s) {Regions:l}",
            running ? "restarting at once" : IsPaused ? "still paused" : "not started",
            string.Join(",", changed.Select(index => regions[index].Id)));

        var updated = _regions.ToArray();
        foreach (var index in changed) updated[index] = regions[index];
        _regions = updated;
        LogProfiles([.. changed.Select(index => regions[index])]);

        if (!running) return true;

        var loops = _loops.ToArray();
        var stopped = new List<RegionLoop>(changed.Count);
        foreach (var index in changed)
        {
            var region = regions[index];
            var old = loops[index];
            Cancel(old);
            stopped.Add(old);
            // What it was retrying is the old mode's to report; the new loop reports its own.
            if (_failures.Forget(region.Id)) RaiseFailureChanged();
            loops[index] = StartLoop(region, _sourceLanguage, _targetLanguage, readAtOnce: true, _cts!.Token);
        }
        _loops = loops;
        _ = RealtimeLoopWatch.WatchStop(stopped, _capture, RealtimeLoopWatch.WarnAfter);
        return true;
    }

    // The old way, for a list of blocks that is not the one running.
    private bool RestartAll(IReadOnlyList<RealtimeRegion> regions)
    {
        var running = !IsPaused && _capture is not null;
        if (running) StopLoops();

        Log.Info("Realtime session modes changed: {State}",
            running ? "restarting every region at once" : IsPaused ? "still paused" : "not started");
        _regions = regions;

        if (running)
            Start(_regions, _sourceLanguage, _targetLanguage, _provider, _capture!, readAtOnce: true, warmUp: false);
        else
            LogProfiles(regions);
        return true;
    }

    // A loop that already ended on its own has had its token disposed with it; there is nothing to stop.
    private static void Cancel(RegionLoop loop)
    {
        try
        {
            loop.Stopper?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // One line per block: the values it reads with, which a report of "it reads too late" or "it
    // keeps merging my menu" needs before anything else. Numbers and ids only — never text — so
    // at Info.
    private static void LogProfiles(IReadOnlyList<RealtimeRegion> regions)
    {
        foreach (var region in regions)
            Log.Info("Realtime region {Region} ({Orientation}): {Profile} align={Align} scrollHide={ScrollHide:l} filter={Filter:l}",
                region.Id, region.Orientation, region.Profile.Describe(), region.Profile.Align,
                region.Profile.HideWhileScrolling ? "on" : "off",
                region.Profile.FilterNumbersAndAbbreviations ? "on" : "off");
    }

    /// <param name="releaseRecogniser">
    /// Whether the session has ended: the models stop being held warm and their memory goes back
    /// now. False on the way back to block framing, which keeps them held as a pause does — it is
    /// followed by 開始翻譯, however long the framing takes, and would otherwise pay the reload the
    /// pause above exists to avoid.
    /// </param>
    public void Stop(bool releaseRecogniser = false)
    {
        // The session is over, and what it translated is no guide to the next one, which may be
        // another game entirely. Kept on the way back to framing, as the cache is.
        if (releaseRecogniser) _history.Clear();
        Stop(releaseRecogniser, reportCapture: true);
    }

    /// <param name="reportCapture">
    /// Whether this stop ends a run of translating, as opposed to being the restart inside
    /// <see cref="Start"/>. Only the former writes the closing summary.
    /// </param>
    private void Stop(bool releaseRecogniser, bool reportCapture)
    {
        StopLoops();
        IsPaused = false;

        // ReleaseModel turns keep-warm off as well.
        if (releaseRecogniser) _ocr.ReleaseModel();

        // One line per run of translating, on the way out. Which backend was used and how it fared
        // is the first thing any report about this feature needs and the last thing the log would
        // otherwise carry — the per-poll traffic sits at Debug, and this must survive being off.
        // The counters it reads are cumulative over the backend's life, so a line written anywhere
        // but at the end is a partial total that reads exactly like a final one.
        if (reportCapture && _capture is { } capture)
            Log.Info("Realtime capture {Backend}: {Activity}", capture.Name, capture.DescribeActivity());
        _capture = null;
    }

    private void StopLoops()
    {
        _cts?.Cancel();
        _cts = null;

        // A loop notices the cancellation between calls; one stuck inside a call never does, and
        // this is what says so — with the step it is stuck in, since nothing below Info is logged.
        var loops = _loops;
        _loops = [];
        _ = RealtimeLoopWatch.WatchStop(loops, _capture, RealtimeLoopWatch.WarnAfter);
        // Nothing is being retried once the loops have stopped, so nothing is failing either: a
        // pause or the way back to framing must not leave the last error up on the bar.
        ClearFailures();
        // Keep-warm is left alone: a pause and the way back to framing keep the models, and the
        // stop that ends the session lets them go itself.
        // The cache is kept across a stop/edit/start cycle on purpose: the user usually comes back
        // to the same content, and re-translating lines we already have would be a visible pause
        // for nothing.
    }

    /// <param name="readAtOnce">
    /// Whether the first look happens before the first tick and without waiting for the picture to
    /// settle. It is the difference between a poll and a press: an ordinary pass is this loop noticing
    /// something on its own, where waiting a tick lets a line that is still fading in arrive — but the
    /// first look after 繼續 is the user asking, and they are watching the screen for words. Two ticks
    /// and a recognition is most of a second of nothing happening.
    ///
    /// Not done when a session starts, deliberately. That press is followed by the framing layer
    /// coming down and the shell window hiding, so the picture really has not settled yet, and reading
    /// it early would read those instead of the application underneath.
    /// </param>
    private async Task RunRegionAsync(
        RealtimeRegion region,
        string sourceLanguage,
        string targetLanguage,
        bool readAtOnce,
        StepMarker step,
        RealtimeScrollFollow follow,
        CancellationToken token)
    {
        var state = new RealtimeRegionState(
            region.Orientation, region.Profile.ClearAfterEmptyReads, region.Profile.Layout);
        var pump = new RegionTranslationPump(this, region, follow, sourceLanguage, targetLanguage, token);

        // Follow incoming frames using the last completed reading. An OCR
        // worker may still be deciding the automatic layout for the next one.
        bool CanHaveCaptions() => state.Orientation == RealtimeTextOrientation.Horizontal &&
            state.ReadsAs(region.Profile.Layout) == RealtimeBlockMode.Subtitle;
        bool lookForCaptions = CanHaveCaptions();
        ScrollPace Observe(Bitmap frame) => follow.Observe(frame, Stopwatch.GetTimestamp(), lookForCaptions);

        try
        {
            using var timer = new PeriodicTimer(PollInterval);
            var lastScan = Stopwatch.GetTimestamp();
            var skippedPolls = 0;
            var asked = readAtOnce;
            // Which of the gate's two detector sizes the next timed read uses. Alternating is what
            // makes it lossless — see RealtimeGate — and it lives here because it is a property of
            // this region's loop, not of the policy.
            var gateAlternate = false;
            // How many gated polls in a row the gate has turned away. Both of its sizes have to
            // have had their turn before the frame counts as answered: see the turn-away below.
            var gateTurnedAway = 0;
            var frameLoss = new RealtimeFrameLoss();

            // The wait for the next poll, kept across the things that are done while waiting for
            // it: the timer allows one wait at a time.
            Task<bool>? nextTick = null;

            // Waits for the next poll, or for `unless` to finish, and follows the picture meanwhile:
            // every frame the backend reads back is looked at as it arrives rather than at the
            // poll after it. A picture that starts to move is then acted on a frame later, where a
            // poll is up to 150ms behind it — and it goes on being followed while a reading is in
            // progress, which takes several polls and used to see none of it. Following only looks
            // at where the pixels went; what the region reads, and when, is still decided at polls.
            // True on a tick, false once the timer has stopped, null when `unless` finished first.
            async Task<bool?> WaitFollowingAsync(Task? unless)
            {
                Task? CheckPageAfterRest() => follow.PageCheckIn(Stopwatch.GetTimestamp()) is { } left
                    ? Task.Delay(left + TimeSpan.FromMilliseconds(10), token) : null;

                nextTick ??= NextPollAsync(timer, step, token).AsTask();
                // One more look once a moving picture has had time to produce another frame and
                // has not: that it stopped is known from no frame coming, which no frame announces.
                Task? stopped = null;
                Task? pageCheck = CheckPageAfterRest();
                while (true)
                {
                    var frame = _capture?.NextFrame;
                    var first = await Task.WhenAny(
                        new[] { nextTick, frame, stopped, pageCheck, unless }.Where(task => task is not null).Cast<Task>());
                    if (first == unless) return null;
                    if (first == nextTick)
                    {
                        var ticked = await nextTick;
                        nextTick = null;
                        return ticked;
                    }

                    using var arrived = _capture?.GrabRegion(region.Bounds);
                    if (first == pageCheck) pageCheck = null;
                    var pace = arrived is null
                        ? ScrollPace.Readable
                        : Observe(arrived);
                    // Stopped, and nothing is waiting on a reading: the picture is read now rather
                    // than at the next tick, which is what a tick is for and up to a poll sooner.
                    if (unless is null && pace == ScrollPace.Readable &&
                        (first == stopped || arrived is not null && follow.PageReadDue))
                        return true;
                    // Only a confirmed turn needs an early read. If a newer frame
                    // arrived in the meantime, wait out just the remaining interval.
                    if (arrived is not null && pace == ScrollPace.Readable) pageCheck ??= CheckPageAfterRest();
                    else pageCheck = null;
                    stopped = first != stopped && pace == ScrollPace.Scrolling
                        ? Task.Delay(RealtimeScrollFollow.RestAfter + TimeSpan.FromMilliseconds(10), token)
                        : null;
                }
            }
            // Polls in a row left unread because the picture was being scrolled.
            var scrolledPast = 0;
            // Whether the next reading is drawn even if it reads what the last one did.
            var redraw = false;
            // Whether a poll came due while a reading was in progress. Those polls only followed
            // the picture; the one that reads it is taken as soon as the reading is over, as it
            // was when the timer was left to hold it, rather than up to a poll later.
            var overdue = false;
            // Auto can return to a cached horizontal page from a vertical one.
            // Keep watching the horizontal reader for changes in either case.
            bool columnsOnly = region.Orientation == RealtimeTextOrientation.Vertical;
            var reader = _ocr.OverOcrFor(sourceLanguage, columnsOnly);
            var pages = new RealtimeDialoguePages();

            while (asked || overdue || await WaitFollowingAsync(null) == true)
            {
                overdue = false;
                // Only the first pass can have been asked for; everything after it is a poll again.
                var demanded = asked;
                asked = false;

                token.ThrowIfCancellationRequested();

                // A translation that never reached the screen leaves this region recorded as showing
                // words it does not show, and the pixels will not change again on their own — so the
                // retry has to be asked for. Applied here, where the state is only ever touched by
                // this one loop.
                if (pump.TakeRetryRequest()) state.Invalidate();

                // A model change also invalidates an unchanged picture and any confirmation read.
                var selectedReader = _ocr.OverOcrFor(sourceLanguage, columnsOnly);
                if (reader != selectedReader)
                {
                    reader = selectedReader;
                    pages = new RealtimeDialoguePages();
                    state.Invalidate();
                    demanded = true;
                }

                step.Set("grab");
                using var frame = _capture?.GrabRegion(region.Bounds);
                if (frame is null)
                {
                    // Nothing to read here any more — see RealtimeFrameLoss. Only a region the
                    // source has really left counts: one whose picture is merely late keeps what it
                    // shows, which on a still page is still right. Forgetting what was drawn is what
                    // makes the region read again the moment the picture is back.
                    if (_capture?.DescribeMiss(region.Bounds) == CaptureMiss.NotOnSource && frameLoss.Missed())
                    {
                        Log.Debug("Realtime region {Region} has had no picture for {Polls} polls; cleared",
                            region.Id, RealtimeFrameLoss.ClearAfterPolls);
                        state.Invalidate();
                        pump.Publish(pump.NextPass(), []);
                    }
                    continue;
                }
                frameLoss.Seen();

                // Before anything is asked about the words: text that has only moved is followed
                // from the pixels, at every poll, and needs no reading. And while the whole picture
                // is going past, a reading would be of a frame that is gone before it is finished —
                // it would be wrong when it arrived, and the poll it held up is one the page was
                // not followed in. So the picture is left to stop, but not for ever: content that
                // never stops is still read, a little less often, as it always was.
                step.Set("follow");
                var pace = Observe(frame);
                // A likely page turn gets just one poll of grace. The rest timer
                // wakes a still page sooner, and moving video cannot starve OCR.
                if (!demanded && (pace == ScrollPace.Scrolling && scrolledPast < MaxPollsScrolledPast ||
                    scrolledPast == 0 && follow.PageCheckIn(Stopwatch.GetTimestamp()) > TimeSpan.Zero))
                {
                    scrolledPast++;
                    skippedPolls++;
                    continue;
                }
                scrolledPast = 0;
                var pageTurn = follow.TakePageTurn();
                if (pageTurn)
                {
                    // The page has already held still. Read it at once, without confirming
                    // or merging any words from the old page.
                    state.Invalidate();
                    pump.ForgetHeldLines();
                    demanded = true;
                    redraw = true;
                }

                // Translations were moved with their text, or dropped: what is on the screen is no
                // longer what the last reading put there, so the next one is drawn whether or not
                // it reads the same words — see ReadRegionAsync.
                redraw |= follow.TakeReadAfresh();

                // Closes over this poll's frame, so the policy can summarise the text strips or the
                // whole region without ever seeing the bitmap.
                FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) =>
                    FrameFingerprint.Capture(frame, areas);
                FrameFingerprint CaptureEnds(IReadOnlyList<Rectangle> zones) =>
                    FrameFingerprint.CaptureEnds(frame, zones);

                // Asked for, so not asked about: a demanded pass reads whatever is there rather than
                // consulting a policy whose whole job is deciding which polls are worth paying for.
                // A reading caught mid-change is not lost either — the next pass keeps the better of
                // the two, see RealtimeReadingMerge.
                step.Set("examine");
                // Redrawing a picture confirmed still needs no second wait. If it is still
                // scrolling here we already waited MaxPollsScrolledPast, and deferring again
                // would cost another entire scroll interval per settle poll.
                var settlePolls = redraw && (follow.PictureAtRest || pace == ScrollPace.Scrolling)
                    ? 0 : region.Profile.SettlePolls;
                var reason = demanded
                    ? RealtimeReadReason.TextChanged
                    : state.Examine(
                        Capture, region.Profile.Dialogue(state.ReadsAs(region.Profile.Layout)), CaptureEnds,
                        settlePolls, redraw);

                // A line held back while it was typed out goes once the text has stopped changing,
                // without reading it again: the read it came from is the finished line. Not when
                // this poll reads the text anyway — that pass decides — and not later than the
                // longest hold, should the text never be seen to stop. See RealtimeTypingHold.
                if (pump.Holding && reason != RealtimeReadReason.TextChanged)
                {
                    if (state.TextStillSinceRead)
                        pump.Settle(frame, follow.BeginRead(), "the text stopped changing");
                    else if (pump.HeldFor >= RealtimeTypingHold.LongestHold)
                        pump.Settle(frame, follow.BeginRead(), "held for the longest it waits");
                }

                if (reason == RealtimeReadReason.Nothing)
                {
                    // The text went, and the picture has held still since: the translation of it
                    // comes down without a reading — see RealtimeRegionState.LongestHoldOverStillPicture.
                    if (state.TakeHeldOverlayExpiry())
                    {
                        Log.Debug(
                            "Realtime region {Region} read empty and held still for {Polls} polls; cleared",
                            region.Id, RealtimeRegionState.LongestHoldPolls);
                        pump.Publish(pump.NextPass(), []);
                    }
                    skippedPolls++;
                    continue;
                }

                if (!demanded && state.ReadForEnding)
                    Log.Debug("Realtime region {Region} reads again: a line grew past its end", region.Id);

                // The two timed reads are asking whether there is anything here, not following a
                // change, and the answer is usually no — so they are asked the cheap way first. See
                // RealtimeGate: detection alone at a third of the size, which turns away three
                // quarters of the empty frames for a fifth of what the pass behind it costs, and is
                // what lets those timers run several times as often as they used to.
                IReadOnlyList<System.Windows.Rect>? detected = null;
                if (reason != RealtimeReadReason.TextChanged
                    && RealtimeGate.WorthGating(frame.Width, frame.Height))
                {
                    var gateSize = RealtimeGate.SizeFor(frame.Width, frame.Height, gateAlternate);
                    gateAlternate = !gateAlternate;
                    step.Set("gate detect");
                    IReadOnlyList<System.Windows.Rect>? found;
                    try
                    {
                        found = await _ocr.TryDetectTextAsync(
                            frame, sourceLanguage, gateSize, RealtimeGate.MinimumScore, token,
                            state.Orientation == RealtimeTextOrientation.Vertical);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The gate runs the same detector a pass does and meets the same faults, so
                        // it is answered the same way as a failed pass below rather than ending the
                        // region: the error is shown and this picture waits before it is tried again.
                        PassFailed(region, state, pump, Capture, ex);
                        continue;
                    }

                    // Null is "no slot", which is not an answer — treated as this poll not having
                    // happened rather than as an empty region, or a busy moment would read as the
                    // text having gone away.
                    if (found is null)
                    {
                        skippedPolls++;
                        continue;
                    }

                    // The detector answered, so a gate that threw before this is over.
                    detected = found;
                    pump.Recovered(RealtimeFailureStage.Read);

                    // On a rescan the strips are already accounted for: only a box outside them can
                    // be text this region does not know about.
                    var interesting = reason == RealtimeReadReason.Rescan
                        ? found.Count(box => !state.IsInsideWatchedText(box))
                        : found.Count;

                    if (interesting == 0)
                    {
                        Log.Debug(
                            "Realtime gate region={Region} reason={Reason} size={Size} boxes={Boxes} " +
                            "-> nothing worth reading",
                            region.Id, reason, gateSize, found.Count);

                        // Answered — but by one of the gate's two sizes, and the other one has not
                        // been asked. Recording the frame here is what stops it ever being asked,
                        // because a still picture then reports no change: measured over a panel
                        // corpus scaled the way a user's block scales it, the smaller size misses
                        // 11 frames of 23 that hold text and the larger one misses 1, so the second
                        // opinion is most of the gate's accuracy rather than a refinement of it.
                        // Two in a row is both sizes having had their turn; then the frame is
                        // recorded, and the region stops asking until something changes or the idle
                        // scan comes back for a proper read — see RealtimeRegionState.IdleScan for
                        // the 1 frame in 23 that neither size can see.
                        if (++gateTurnedAway >= 2) state.MarkScanned(Capture);
                        skippedPolls++;
                        redraw = false;
                        continue;
                    }
                }

                // Past the gate, so the next turn-away starts a fresh pair.
                gateTurnedAway = 0;

                try
                {
                    SetBusy(true);
                    step.Set("read (ocr)");
                    // The picture goes on being followed while it is read — see WaitFollowingAsync.
                    var read = ReadRegionAsync(
                        region, frame, state, Capture, sourceLanguage, pump, follow.BeginRead(), redraw,
                        !columnsOnly && (pages.Empty || pageTurn && follow.PictureAtRest) ? pages : null, detected, token);
                    try
                    {
                        while (await WaitFollowingAsync(read) == true)
                        {
                            overdue = true;
                            using var meanwhile = _capture?.GrabRegion(region.Bounds);
                            if (meanwhile is not null) Observe(meanwhile);
                            step.Set("read (ocr)");
                        }
                    }
                    catch
                    {
                        // The wait is what a stop interrupts — 結束, a pause, the language changed on
                        // the bar — and the reading it was waiting on is still on a worker thread
                        // with this poll's frame in its hands. Leaving now disposes the frame under
                        // it: the recogniser then throws "Parameter is not valid" from the middle of
                        // a pass (met switching Korean to Japanese on a vertical block, whose second
                        // look at the frame turned is where it happened to be). Inference cannot be
                        // interrupted, so the frame is kept until it is over; the reading itself
                        // stops at its own check of the token, before anything is drawn.
                        try { await read; } catch { }
                        throw;
                    }
                    var reading = await read;
                    lookForCaptions = CanHaveCaptions();

                    // One line per look at the region, because every question about this feature
                    // being late or missing a line comes down to two things the outside cannot see:
                    // how long it had been since the region was last examined, and which of the ways
                    // out of a pass was taken. Counts and lengths only — the words themselves stay at
                    // Debug, where LogBlocks keeps them.
                    //
                    // Debug rather than Info because this fires once per poll that saw the pixels
                    // move: at a 150ms poll that is under 7/s per region, three regions, ~10MB an
                    // hour against a 15MB archive budget. A session over a video used to evict every
                    // other line in the log — including the startup snapshot and whatever the user
                    // actually opened the log
                    // for. It sat at Info because Debug needed an environment variable nobody was
                    // going to be talked through; 設定 → 進階設定 → 記錄詳細資訊 is now a checkbox,
                    // so the detail is still one click away when this is the thing being diagnosed.
                    Log.Debug(
                        "Realtime read region={Region} skipped={Skipped} since={Since}ms ocr={Ocr}ms " +
                        "lines={Lines} chars={Chars} shown={Shown} -> {Outcome}",
                        region.Id,
                        skippedPolls,
                        (int)Stopwatch.GetElapsedTime(lastScan).TotalMilliseconds,
                        reading.OcrMs,
                        reading.Lines,
                        reading.SourceLength,
                        reading.RenderedLength,
                        reading.Outcome);

                    lastScan = Stopwatch.GetTimestamp();
                    skippedPolls = 0;

                    // A turn confirmed during OCR need not wait for another tick.
                    overdue |= follow.PageReadDue;
                    // Neither an obsolete result nor a skipped read proves recovery.
                    if (reading.Outcome is not (PassOutcome.NoSlot or PassOutcome.PreviousPage))
                    {
                        pump.Recovered(RealtimeFailureStage.Read);
                        redraw = false;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // One failed pass must not end the region — the engine may be briefly
                    // unavailable. Nor may it be repeated at every poll over a picture that has not
                    // changed: the region waits before trying that picture again — see
                    // RealtimeRegionState.FirstWaitAfterFailure. The error stays up until a pass
                    // gets through.
                    PassFailed(region, state, pump, Capture, ex);
                }
                finally
                {
                    SetBusy(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            Log.Info("Realtime region {Region} stopped", region.Id);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Realtime region {Region} ended unexpectedly", region.Id);
            // Not retrying any more, so its failure is not one being retried: the end is said once.
            if (_failures.Forget(region.Id)) RaiseFailureChanged();
            Failed?.Invoke(this, LocalizationService.Format("S.Realtime.SessionAborted", ex.Message));
        }
        finally
        {
            step.Set("ended");
        }
    }

    // A look at the region that threw: logged, reported, and the picture held back — see
    // RealtimeRegionState.MarkFailed.
    private static void PassFailed(
        RealtimeRegion region,
        RealtimeRegionState state,
        RegionTranslationPump pump,
        Func<IReadOnlyList<Rectangle>?, FrameFingerprint> capture,
        Exception ex)
    {
        Log.Warn(ex, "Realtime pass failed for region {Region}", region.Id);
        pump.Report(RealtimeFailureStage.Read, DescribeFailure(ex));
        state.MarkFailed(capture);
    }

    private static ValueTask<bool> NextPollAsync(PeriodicTimer timer, StepMarker step, CancellationToken token)
    {
        step.Set("waiting for the next poll");
        return timer.WaitForNextTickAsync(token);
    }

    // The indicator is on while any region is mid-pass, so it tracks a count rather than a flag.
    private void SetBusy(bool busy)
    {
        var count = busy
            ? Interlocked.Increment(ref _busyRegions)
            : Interlocked.Decrement(ref _busyRegions);

        BusyChanged?.Invoke(this, count > 0);
    }

    /// <summary>Which way out of a pass was taken. Recorded because they are indistinguishable from
    /// the outside, and "the line never appeared" has a different cause in every one of them.</summary>
    private enum PassOutcome
    {
        /// <summary>The recogniser was busy; nothing was read and the next poll will try again.</summary>
        NoSlot,
        /// <summary>The page changed during inference. Its result and any retries are obsolete.</summary>
        PreviousPage,
        /// <summary>Read, and no text survived recognition. The overlay keeps what it has for now.</summary>
        Empty,
        /// <summary>Read as empty often enough to believe it, so the overlay was emptied.</summary>
        Cleared,
        /// <summary>Read, and the words are the ones already on screen — see TextSimilarity.</summary>
        Unchanged,
        /// <summary>Read differently, but no line of it better than the reading already on screen.</summary>
        WorseReading,
        /// <summary>Read, the words are new, and they have been handed to the pump.</summary>
        Translating,
    }

    /// <param name="SourceLength">Characters read this pass.</param>
    /// <param name="RenderedLength">Characters the overlay was already showing, so a pass judged
    /// Unchanged can be told apart from a genuinely new line that the tolerance swallowed.</param>
    private readonly record struct PassReading(
        PassOutcome Outcome, int OcrMs, int Lines, int SourceLength, int RenderedLength);

    /// <summary>
    /// Reads one frame and decides what the region now shows. Everything here is bounded work the
    /// loop can afford to wait for; the translation, which is not, is handed to the pump.
    /// </summary>
    private async Task<PassReading> ReadRegionAsync(
        RealtimeRegion region,
        Bitmap frame,
        RealtimeRegionState state,
        Func<IReadOnlyList<Rectangle>?, FrameFingerprint> capture,
        string sourceLanguage,
        RegionTranslationPump pump,
        RealtimeScrollFollow.ReadStart readFrom,
        bool redraw,
        RealtimeDialoguePages? pages,
        IReadOnlyList<System.Windows.Rect>? detected,
        CancellationToken token)
    {
        // Split timings, because "the overlay feels slow" has three quite different causes —
        // recognition, the translation endpoint, and how long this loop waited before starting —
        // and they are indistinguishable from the outside. The pump logs the other half.
        var started = Stopwatch.GetTimestamp();

        PassReading PreviousPage() => new(PassOutcome.PreviousPage,
            (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0, 0, state.RenderedText.Length);

        // Resolve the direction for this frame only. The region's saved choice
        // stays Auto, and a busy detector or superseded page cannot flip it.
        var pageKey = pages is { Empty: false } ? RealtimeDialoguePages.Key(frame) : null;
        var recalled = pageKey is null ? null : pages!.Find(pageKey);
        if (region.Orientation == RealtimeTextOrientation.Auto)
        {
            var direction = recalled is not null ? RealtimeTextOrientation.Horizontal :
                await _ocr.ResolveOrientationAsync(frame, sourceLanguage, region.Orientation,
                    state.Orientation, state.ReadingAgain, detected, token);
            if (pump.OnPreviousPage(readFrom)) return PreviousPage();
            if (direction is null)
            {
                state.Dialogue.RecognitionUnavailable();
                return new PassReading(PassOutcome.NoSlot, 0, 0, 0, state.RenderedText.Length);
            }
            region = region with { Orientation = direction.Value };
        }

        // Try, not wait: a queued pass would be reading a frame that has already been replaced, and
        // would hold this region's loop shut while it did. Skipping costs one poll.
        var (primarySize, fallbackSizes) =
            RealtimeDetectorSize.For(
                frame.Width, frame.Height, state.ReadsAs(region.Profile.Layout), region.Orientation,
                region.Profile.DetectorFraction);

        // The confirmation pass over a still page of columns, spent on a DIFFERENT detector size
        // instead of on the same one. See Ocr.VerticalSecondLook: the detector's answer moves with
        // the size of its input and not smoothly, so the same picture read again at another size
        // puts balloons together that the first size left in pieces — and this read was happening
        // anyway, reading the identical picture at the identical size for the identical answer.
        //
        // Not when the manga models read the page. Their detector sees the whole frame at 640×640
        // whatever size is asked for, so there is no other geometry to ask with: MEASURED, reading
        // the same frame twice returned the identical page on all 46 transcribed pages, and merging
        // the two changed nothing. The previous reading is the answer, without a second GPU pass.
        var columnsAgain = region.Orientation == RealtimeTextOrientation.Vertical && state.ReadingAgain;
        var mangaModels = columnsAgain && _ocr.ReadsVerticalWithMangaModels(sourceLanguage);
        var otherSize = columnsAgain && !mangaModels
            ? Ocr.VerticalSecondLook.OtherSize(frame.Width, frame.Height, primarySize)
            : null;
        // A short-row edit needs independent OCR even on a still frame. Reusing a
        // single mistake here would count it twice and replace the words on screen.
        var confirmation = ChooseConfirmationRead(
            columnsAgain, mangaModels, otherSize is not null, state.CanReuseLastRead);
        var readingAgain = confirmation == ConfirmationRead.OtherSize;
        var sameAsLastRead = confirmation == ConfirmationRead.ReuseLastRead;
        if (readingAgain) primarySize = otherSize!.Value;

        var modelsLoading = _ocr.IsLoadingModels;
        List<OcrTextBlock>? recognized = sameAsLastRead
            ? [.. state.LastRead]
            : recalled ?? await _ocr.TryRecognizeAsync(
                frame, sourceLanguage, primarySize, token, region.Profile, region.Orientation);
        // Inference cannot be interrupted. Discard an obsolete answer before
        // retrying an empty read or recording it against the new page.
        if (pump.OnPreviousPage(readFrom)) return PreviousPage();
        if (recognized is null)
        {
            state.Dialogue.RecognitionUnavailable();
            // Once per session at Warn, the rest at Debug — the same rule the grab and translation
            // sides use. Skipping is the whole recovery and the next poll is one interval away, so this is
            // not an error; it is the one thing that would explain a region updating far less often
            // than its neighbours, and it is invisible without saying so.
            // Not while the models load as the session starts: the GPU is taken by the load, which
            // is not a shortage of slots. Asked before the read as well, for a load that ended since.
            if (modelsLoading || _ocr.IsLoadingModels)
                Log.Debug("Realtime region {Region} skipped a poll: models still loading", region.Id);
            else if (Interlocked.Exchange(ref _noSlotReported, 1) == 0)
                Log.Warn(
                    "Realtime region {Region} skipped a poll: all {Slots} recognition slots busy; " +
                    "further skips logged at Debug",
                    region.Id, OcrService.ConcurrentRecognitions);
            else
                Log.Debug("Realtime region {Region} skipped a poll: all recognition slots busy", region.Id);

            return new PassReading(PassOutcome.NoSlot, 0, 0, 0, state.RenderedText.Length);
        }

        // Thrown-away boxes are cleared out before the pass is judged empty, because a collapse is
        // the strongest reason there is to try the other size: a detector that answered with one
        // box across the whole block has not looked at the block, and reading nothing at all is the
        // same evidence by a quieter route. Judging emptiness first left the one case that most
        // needed a second look as the one case that never got it — measured on a line that
        // collapsed on nearly every appearance and was simply lost each time.
        // Only for a block written across. A vertical one has had the same test made already, in
        // the turned frame the recogniser actually saw — see OcrService.TryRecognizeVerticalAsync.
        // Repeating it here would measure a column's length down the block against the block's own
        // height, and a full-height column is what vertical writing looks like when it is working.
        var rejectsCollapsed = region.Orientation == RealtimeTextOrientation.Horizontal;
        // The mode's confidence floor is for text written across only. Columns are judged a whole
        // balloon at a time, where a floor raised past the measured one drops the balloon — see
        // Ocr.VerticalColumnGrouping.
        var confidenceFloor = rejectsCollapsed
            ? region.Profile.ConfidenceFloor
            : ShortReadingDetection.ShortTextConfidenceFloor;

        if (rejectsCollapsed)
            recognized = RejectCollapsedBlocks(recognized, frame.Height, region.Id);
        recognized = RejectShortReadings(recognized, region.Id, confidenceFloor);

        // Sampled here, before the fallbacks can run, because "the primary size was enough" is
        // exactly the condition this is the control group for.
        if (recognized.Count > 0 && recalled is null)
            RealtimeFrameDump.SamplePrimaryRead(frame, region.Id, primarySize);

        // A region sitting on blank picture pays for the retries below over and over: between two
        // lines of dialogue the frame keeps moving, so the fingerprint never settles and every
        // other poll is a full pass that finds nothing. Measured over two subtitle sessions, 20–31%
        // of passes were blank and they took 44–58% of all the recognition time. The scan rate
        // itself is not the thing to cut — see MaxUnsettledPolls — but the most expensive of the
        // retries is; see RealtimeDetectorSize.WhileNothingIsShown for what that costs in rescues.
        if (!state.IsWatchingText)
            fallbackSizes = RealtimeDetectorSize.WhileNothingIsShown(
                fallbackSizes, frame.Width, frame.Height);

        // Nothing found can mean the text is out of the detector's range rather than absent, and
        // the two ways of being out of it need opposite sizes — so the one not tried yet gets a go
        // before the region is written off as empty. Only on empty: a pass that read something has
        // no reason to pay for a second inference.
        foreach (var retrySize in fallbackSizes)
        {
            if (recognized.Count > 0) break;

            var retried = await _ocr.TryRecognizeAsync(
                frame, sourceLanguage, retrySize, token, region.Profile, region.Orientation);
            if (pump.OnPreviousPage(readFrom)) return PreviousPage();
            if (retried is null) break;   // no free slot; the next poll can try again

            if (rejectsCollapsed)
                retried = RejectCollapsedBlocks(retried, frame.Height, region.Id);
            retried = RejectShortReadings(retried, region.Id, confidenceFloor);
            if (retried.Count == 0) continue;

            // Per pass, and content that needs the fallback size tends to need it every pass.
            Log.Debug(
                "Realtime region {Region} found {Lines} line(s) at detect={Retry} after none at {Primary}",
                region.Id, retried.Count, retrySize, primarySize);

            // The frame that proves a size was the problem: this one held text the whole time and
            // the first size still read nothing in it. Frames that no size could read say only
            // that something was wrong, and a session of them turned out to be mostly blank
            // picture between subtitles — so this is the sample the scale question needs.
            RealtimeFrameDump.SaveFallbackRescue(frame, region.Id, primarySize, retrySize);

            recognized = retried;
        }

        // Only reuse OCR. Merge and render afresh with the current translations.
        if (rejectsCollapsed && recalled is null && !sameAsLastRead) pages?.Remember(frame, pageKey, recognized);

        if (recognized.Count > 0 && state.Orientation != region.Orientation)
        {
            token.ThrowIfCancellationRequested();
            if (pump.OnPreviousPage(readFrom)) return PreviousPage();
            // A previous reply can still be pending after one empty read or
            // a scroll. Fence it before the new reader starts translating.
            if (state.IsWatchingText) pump.Publish(pump.NextPass(), []);
            state.ChangeOrientation(region.Orientation, region.Profile.Layout);
            redraw = true;
        }

        // Both readings of the same picture, with each balloon kept as whichever of the two said
        // the most about it. Only ever reached when the strips are unchanged, which is what says
        // the older reading is still about what is on screen.
        if (readingAgain)
            recognized = Ocr.VerticalSecondLook.Merge([.. state.LastRead], recognized);
        if (!redraw) recognized = state.LimitLabelRead(recognized);
        state.RememberRead(recognized);

        var ocrMs = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        token.ThrowIfCancellationRequested();

        var sourceText = string.Join('\n', recognized.Select(block => block.Text));
        var textBounds = ToTextBounds(recognized);
        // Where each line would carry on if this read caught it before it finished drawing — see
        // RealtimeRegionState.BuildEndZones.
        var endZones = RealtimeRegionState.BuildEndZones(
            recognized, new Size(frame.Width, frame.Height), region.Orientation);
        FrameFingerprint CaptureEnds(IReadOnlyList<Rectangle> zones) =>
            FrameFingerprint.CaptureEnds(frame, zones);

        // Claimed before anything can be drawn, so that a translation coming back out of order can
        // be told it has been overtaken. Every route to the screen goes through the pump holding it.
        var pass = pump.NextPass();

        // The pixels moved but the words did not — a cursor blinked, a background scrolled, a video
        // played on behind a caption. Record the frame so it is not examined again, and go no
        // further: this is the case that keeps a session over moving content off the network.
        if (recognized.Count == 0)
        {
            state.Dialogue.Reset();
            // Checked before the "same text" shortcut below, because both are the empty string once
            // the region has genuinely gone quiet and only this branch counts that towards clearing.
            RealtimeFrameDump.SaveUnread(frame, region.Id);

            var shownWhenEmpty = state.RenderedText.Length;
            state.MarkRendered(textBounds, capture, [], endZones, CaptureEnds);

            var cleared = state.ShouldClearOverlay;
            if (cleared) pump.Publish(pass, []);

            return new PassReading(
                cleared ? PassOutcome.Cleared : PassOutcome.Empty, ocrMs, 0, 0, shownWhenEmpty);
        }

        // Line by line against what is on screen: each sentence keeps the better of its own two
        // readings, and a sentence nothing on screen answers to is simply new. Doing this per pass
        // instead — one weighted average against another — is what let a correctly read sentence be
        // thrown away because the line beside it had wobbled; see RealtimeReadingMerge.
        // Translations were moved or dropped since the last pass: where that pass left its lines
        // is not where anything is, so nothing read now is held to it. What each line says, and how
        // well it was read, is still compared — the words did not change by being scrolled.
        if (redraw) state.Dialogue.ForgetPlacement();

        // What 自動 made of this frame, before anything is decided on it: the settle read a passage
        // gets belongs to the frame that holds one, not to the one before it.
        if (region.Profile.Layout == RealtimeBlockMode.Auto && region.Orientation == RealtimeTextOrientation.Horizontal)
            state.AutoReadsAs = recognized.Any(block => block.ReadAs == RealtimeBlockMode.Subtitle)
                ? RealtimeBlockMode.Subtitle
                : RealtimeBlockMode.Panel;

        var merged = region.Profile.Dialogue(state.ReadsAs(region.Profile.Layout))
            ? state.Dialogue.Merge(state.RenderedLines, recognized)
            : state.Dialogue.MergePanel(state.RenderedLines, recognized);
        var shownBefore = state.RenderedText.Length;

        // Whether this pass read the region differently at all, as opposed to reading it the same
        // way again. Taken before the state is written, because that is what it is a statement about.
        var reread = !TextSimilarity.IsSameContent(sourceText, state.RenderedText);

        // Nothing the reader can see is different: every line either says what it already said or
        // was read no better than the version already up. The strips are still updated — they may
        // have shifted a pixel — but the words and the scores they are defended with deliberately
        // are not, which stops a line drifting away one tolerated character at a time.
        if (!merged.Changed && !redraw)
        {
            // Read the same again: a line held back while it was typed out has finished. Not when the
            // read only lost to what is shown — that is mostly a line typed on by a character or two
            // that the merge waits to see twice, and sending now would send it without them. A
            // reading that keeps wobbling still goes at the longest hold.
            if (!reread)
                pump.Settle(frame, readFrom, "read the same again");
            else if (pump.HeldFor >= RealtimeTypingHold.LongestHold)
                pump.Settle(frame, readFrom, "held for the longest it waits");

            // Only worth a line when a reading was actually turned down; a pass that merely read the
            // same words again is the ordinary case and says nothing.
            if (reread)
                Log.Debug(
                    "Realtime region {Region} kept the better reading of {Kept} line(s): " +
                    "shown={Shown:0.00} \"{Old}\" against \"{Text}\"",
                    region.Id, merged.Kept, state.RenderedConfidence, state.RenderedText, sourceText);

            state.MarkRendered(textBounds, capture, merged.Lines, endZones, CaptureEnds);

            return new PassReading(
                reread ? PassOutcome.WorseReading : PassOutcome.Unchanged,
                ocrMs, recognized.Count, sourceText.Length, shownBefore);
        }

        // Recorded as shown before it has been translated, and deliberately: the frame has been
        // read and the words are known, so holding this region's state open until the network
        // answers would only stop the region being watched. A translation that never arrives asks
        // for this record to be undone — see RegionTranslationPump.
        //
        // The merged lines rather than the raw reading: a sentence whose re-reading lost keeps the
        // wording already on screen, which the session has translated once and cached, so carrying
        // it along with a corrected neighbour costs nothing on the network.
        state.MarkRendered(textBounds, capture, merged.Lines, endZones, CaptureEnds);
        if (redraw) state.Dialogue.Place(merged.Blocks);
        pump.Post(pass, merged.Blocks, ocrMs, frame, readFrom);

        Log.Debug(
            "Realtime region {Region} redrew {Improved} improved, {Added} new, {Dropped} gone, " +
            "{Kept} held",
            region.Id, merged.Improved, merged.Added, merged.Dropped, merged.Kept);

        return new PassReading(
            PassOutcome.Translating, ocrMs, recognized.Count, sourceText.Length, shownBefore);
    }

    /// <summary>Drops boxes the detector threw across the whole block — see CollapsedDetection.</summary>
    internal static List<OcrTextBlock> RejectCollapsedBlocks(
        List<OcrTextBlock> blocks, double blockHeight, int regionId)
    {
        List<OcrTextBlock>? kept = null;

        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            if (!CollapsedDetection.IsCollapsed(block.Bounds.Height, blockHeight, block.Text))
            {
                kept?.Add(block);
                continue;
            }

            // Copied lazily: nearly every pass keeps everything, and there is no reason to rebuild
            // the list for those.
            kept ??= [.. blocks.Take(index)];

            // Not Info at any traffic level: {Text} is recognised text, i.e. whatever was on the
            // user's screen, and the shipped log is documented as not carrying that.
            Log.Debug(
                "Realtime region {Region} dropped a collapsed {Height:0}px box in a {Block:0}px block: \"{Text}\"",
                regionId, block.Bounds.Height, blockHeight, block.Text);
        }

        return kept ?? blocks;
    }

    /// <summary>
    /// Drops the boxes holding a single character, and the short ones the recogniser was not sure
    /// about — both are scenery read as text rather than text.
    /// </summary>
    /// <remarks>
    /// Kept apart from <see cref="RejectCollapsedBlocks"/> rather than folded into it because the
    /// two ask different questions — that one measures the box, this one reads what came out of it
    /// — and a box can fail either test without failing the other. Both run on the primary read and
    /// on a fallback, because a false reading does the same damage whichever size produced it.
    ///
    /// The confidence half only catches what the shape test cannot: the box that reported "DM" over
    /// a subtitle was 158px tall in a 220px block — well clear of a real line at 86px, but short of
    /// the 90% that makes a collapse, so no measure of the box was ever going to reject it.
    /// </remarks>
    /// <param name="floor">The score a short reading needs — see <see cref="ResolvedProfile.ConfidenceFloor"/>.</param>
    internal static List<OcrTextBlock> RejectShortReadings(
        List<OcrTextBlock> blocks, int regionId, double floor = ShortReadingDetection.ShortTextConfidenceFloor)
    {
        List<OcrTextBlock>? kept = null;

        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            var tooShort = ShortReadingDetection.IsTooShort(block.Text);
            var unconvincing =
                ShortReadingDetection.IsUnconvincingShortText(block.Text, block.Confidence, floor);

            if (!tooShort && !unconvincing)
            {
                kept?.Add(block);
                continue;
            }

            // Copied lazily, as above: almost every pass keeps everything.
            kept ??= [.. blocks.Take(index)];

            // Debug for the same reason as the collapse log: {Text} is whatever was on the user's
            // screen, and the shipped log does not carry that.
            Log.Debug(
                "Realtime region {Region} dropped a {Length}-character box ({Why}, score={Score}): \"{Text}\"",
                regionId,
                block.Text?.Trim().Length ?? 0,
                tooShort ? "too short" : "short and unconvincing",
                block.Confidence is { } c ? c.ToString("0.00") : "none",
                block.Text);
        }

        return kept ?? blocks;
    }

    private void RaiseRegionUpdated(RealtimeRegionUpdate update) => RegionUpdated?.Invoke(this, update);

    private void RaiseFailureChanged() => FailureChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Reports a failure being retried; raised once, however many regions run into it.</summary>
    private void ReportFailure(int region, RealtimeFailureStage stage, string message)
    {
        if (_failures.Report(region, stage, message)) RaiseFailureChanged();
    }

    /// <summary>A stage got through in a region; the failure goes once no region is failing.</summary>
    private void Recovered(int region, RealtimeFailureStage stage)
    {
        if (_failures.Recovered(region, stage)) RaiseFailureChanged();
    }

    private void ClearFailures()
    {
        if (_failures.Clear()) RaiseFailureChanged();
    }

    /// <summary>
    /// The recognised lines as pixel rectangles in region coordinates, which is what the change
    /// detector watches from here on. Rounded outwards so a box does not lose the row of pixels its
    /// glyphs actually end on.
    /// </summary>
    private static List<Rectangle> ToTextBounds(IReadOnlyList<OcrTextBlock> blocks) =>
    [
        .. blocks.Select(block => Rectangle.FromLTRB(
            (int)Math.Floor(block.Bounds.Left),
            (int)Math.Floor(block.Bounds.Top),
            (int)Math.Ceiling(block.Bounds.Right),
            (int)Math.Ceiling(block.Bounds.Bottom)))
    ];

    internal enum ConfirmationRead { Recognise, ReuseLastRead, OtherSize }

    /// <summary>How a pass reads its picture, given what kind of second reading it is.</summary>
    /// <remarks>
    /// The other detector size comes first: on a page of columns it is new information, not a
    /// repeat. Past that, a confirmation over the identical picture can only give back what the last
    /// pass read, so that is the answer and the recognition is saved — measured as the second of
    /// the two reads every small scroll costs. It only ever spares a read: any cell that moved, and
    /// the pass reads as it always did.
    /// </remarks>
    internal static ConfirmationRead ChooseConfirmationRead(
        bool columnsAgain, bool mangaModels, bool hasOtherSize, bool samePicture)
    {
        if (columnsAgain && !mangaModels && hasOtherSize) return ConfirmationRead.OtherSize;
        if (columnsAgain && mangaModels) return ConfirmationRead.ReuseLastRead;
        return samePicture ? ConfirmationRead.ReuseLastRead : ConfirmationRead.Recognise;
    }

    /// <summary>
    /// The part of a cache key that says which glossary a line was translated with into
    /// <paramref name="targetLanguage"/> — empty with none — and when that has changed since the last
    /// pass, the session's history emptied.
    /// </summary>
    /// <remarks>
    /// <para>In the key so that a glossary switched, or an entry edited, while 即時翻譯 runs shows on the
    /// next line rather than once the cache happens to lose the old one: a line on screen is asked for
    /// once per key.</para>
    ///
    /// <para>The history goes with it because it is translations done before, sent as the way things
    /// were translated: a name the old glossary gave, in the history, would contradict the entry
    /// the new one sends beside it.</para>
    /// </remarks>
    private string GlossaryKey(string targetLanguage)
    {
        var key = GlossaryRuntime.For(SettingsService.Instance.Current.Glossary, targetLanguage)?.Key ?? "";
        lock (_glossaryGate)
        {
            if (key == _glossaryKey) return key;
            _glossaryKey = key;
        }

        _history.Clear();
        Log.Info("Realtime session glossary changed; history cleared");
        return key;
    }

    /// <summary>
    /// Translates only the lines the session has not seen before, then reassembles the full result
    /// in the original order so the overlay always receives every line it has to draw.
    /// </summary>
    /// <remarks>
    /// <para>For 「OpenAI 相容」 each request is the one measured best for a session: the new lines in
    /// one call, the lines of the same read that are already translated beside them as the screen
    /// around them, and the session's history before both — see
    /// <see cref="RealtimeTranslationHistory"/>. A line another pass has already sent is not sent
    /// again but waited for — see <see cref="RealtimeInFlightTranslations"/>. All providers share
    /// these requests, including those that take no context.</para>
    ///
    /// <para>What is cached is unchanged by any of it: a line is asked for once per session and kept
    /// once it has an answer, and a line no engine translated is not kept.</para>
    /// </remarks>
    /// <param name="filter">
    /// 過濾數字與縮寫 — see <see cref="ResolvedProfile.FilterNumbersAndAbbreviations"/>. Off, every
    /// line is asked for and drawn, as before it existed.
    /// </param>
    /// <param name="hold">
    /// The lines still being typed out: not asked for, and drawn as the reading of them last sent —
    /// see <see cref="RealtimeTypingHold"/>.
    /// </param>
    private async Task<List<TranslatedBlock>?> TranslateAsync(
        List<OcrTextBlock> blocks,
        string sourceLanguage,
        string targetLanguage,
        bool filter,
        int generation,
        RealtimeTypingHold.Decision hold,
        CancellationToken page,
        CancellationToken token)
    {
        if (!_translationCache.IsCurrent(generation)) return null;

        var withContext = WithContext;
        var cacheKeyPrefix = CacheKeyPrefix(sourceLanguage, targetLanguage);

        // Full cache hits and passes waiting on other regions do not consume
        // provider slots. Only the missing lines compete for one, as a batch.
        using var reader = CancellationTokenSource.CreateLinkedTokenSource(token, page);
        var accepted = await _inFlight.TrySendAsync(blocks, cacheKeyPrefix, generation, MaxConcurrentTranslations,
            block => !hold.IsHeld(block.Text) && NeedsSending(block, cacheKeyPrefix, filter, generation),
            SendAsync, reader.Token);
        if (!accepted)
        {
            if (Interlocked.Exchange(ref _slotExhaustionReported, 1) == 0)
                Log.Warn("Realtime translation slots busy ({Limit} requests); retrying uncached reads",
                    MaxConcurrentTranslations);
            return null;
        }

        // A pause may have landed while the provider was answering. Its result belongs to a screen
        // view the session has abandoned: do not draw it, even untranslated.
        if (!_translationCache.IsCurrent(generation)) return null;

        return blocks
            .Select(block => hold.ShownAs.TryGetValue(block.Text, out var sent)
                ? WhileTyped(block,
                    _translationCache.TryGet(cacheKeyPrefix + sent, generation, out var standIn) ? standIn : null)
                : ForOverlay(block,
                    _translationCache.TryGet(cacheKeyPrefix + block.Text, generation, out var translated) ? translated : null,
                    filter))
            .ToList();

        async Task SendAsync(List<OcrTextBlock> missing, CancellationToken requestToken)
        {
            var apiKey = SettingsService.Instance.Current.ApiKey;
            if (_translation.ProviderRequiresApiKey(_provider) && string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException(LocalizationService.Get("S.Realtime.MissingApiKey"));

            TranslationContext? context = null;
            if (withContext)
            {
                // Every line of this read in screen order, the new ones among them: what they sit
                // among on screen. A line there twice twice, as a reader of the screen sees it;
                // those already translated with their translation.
                var history = _history.Lines;
                var screen = blocks
                    .Select(block => block.Text)
                    .Select(text => new ScreenLine(text,
                        _translationCache.TryGet(cacheKeyPrefix + text, generation, out var translated) ? translated : null))
                    .ToList();

                context = new TranslationContext(history.Count > 0 ? history : null, screen);
            }

            var (results, _) = await _translation.TranslateAsync(
                missing, sourceLanguage, targetLanguage, apiKey, cancellationToken: requestToken, engine: _provider,
                context: context);

            // A provider may finish despite cancellation. An abandoned request
            // must not contribute to the next page's translation context.
            requestToken.ThrowIfCancellationRequested();
            _translationCache.ClearIfOverLimit(TranslationCacheLimit, generation);

            // Providers answer in request order; pair defensively anyway so a short reply degrades
            // to an untranslated line rather than throwing away the whole pass.
            //
            // A line no engine translated is not cached: the cache outlives a pause, so the original
            // text stored as its answer would be drawn for that line for the rest of the session.
            // Left out, it is still missing on the next pass and is asked for again. Nor is it
            // written into the history, for the reason given there.
            var round = new List<TranslationPair>();
            for (int i = 0; i < missing.Count && i < results.Count; i++)
            {
                if (results[i].Untranslated) continue;
                _translationCache.Set(cacheKeyPrefix + missing[i].Text, results[i].TranslatedText, generation);
                round.Add(new TranslationPair(missing[i].Text, results[i].TranslatedText));
            }

            // A shared batch can outlive the page that supplied its context.
            // Keep the translations for its other readers, but leave that
            // abandoned page's lines out of future prompts.
            if (withContext) _history.Add(round, () => !page.IsCancellationRequested &&
                !token.IsCancellationRequested && _translationCache.IsCurrent(generation));
        }
    }

    // 「OpenAI 相容」 and 本機 AI are sent the screen and the session's history with each request.
    private bool WithContext => _provider is Models.TranslationProvider.OpenAI or Models.TranslationProvider.LocalAI;

    // What a line's translation is cached under. The service is part of the key: it cannot change
    // mid-session today, but a cache that silently outlived a change of engine would serve the old
    // engine's wording forever.
    private string CacheKeyPrefix(string sourceLanguage, string targetLanguage) =>
        $"{_provider}|{sourceLanguage}|{targetLanguage}|" +
        (_provider == Models.TranslationProvider.OpenAI ? SettingsService.OpenAiRevision + "|" : "") +
        (WithContext ? GlossaryKey(targetLanguage) + "|" : "");

    /// <summary>
    /// Whether <paramref name="text"/> would be asked for if it were sent now: not left out, and
    /// not translated in this session yet. What <see cref="RealtimeTypingHold"/> asks of each line.
    /// </summary>
    private bool NeedsSending(OcrTextBlock block, string cacheKeyPrefix, bool filter, int generation) =>
        !LeftOut(block, filter) && !_translationCache.TryGet(cacheKeyPrefix + block.Text, generation, out _);

    /// <summary>
    /// A line held back while it is typed out, as the overlay is handed it: the translation of the
    /// reading of it last sent, or, until that has come back, the line left as it is on screen.
    /// </summary>
    /// <remarks>
    /// Never marked untranslated: it is not waiting on an answer that failed, and marked so the pump
    /// would ask for it again — the request the hold is there to save.
    /// </remarks>
    internal static TranslatedBlock WhileTyped(OcrTextBlock block, string? lastSentTranslation) =>
        lastSentTranslation is not null
            ? Translated(block, lastSentTranslation, untranslated: false)
            : Translated(block, block.Text, untranslated: false, hidden: true);

    /// <summary>
    /// 文字逐字顯示完畢後再翻譯, switched off for good: no line is held, the hold is never asked, and
    /// every pass is sent as it was read — 即時翻譯 as it was before the hold existed.
    /// </summary>
    /// <remarks>
    /// <para>Taken back out of the mode settings because it cannot tell typing from scrolling. A line
    /// typed out and a line scrolled in from the edge of the block read the same way from one poll to
    /// the next: the earlier reading is the front of the later one, and that is all
    /// <see cref="TextSimilarity.IsTypedOnFrom"/> sees. Rolling a manga page down a notch at a time,
    /// a balloon read half way into view and then whole was held as if typed, and its whole sentence
    /// came up to about 0.7s later — while scrolling saved no requests at all, since every reading was
    /// new text either way.</para>
    ///
    /// <para><see cref="RealtimeTypingHold"/> and everything that asks it are left in place, so that
    /// turning this on again is the only change. What would have to come first is a way to tell the
    /// two apart — for one, holding nothing in a block <see cref="RealtimeScrollFollow"/> has just seen
    /// move. Not tried.</para>
    /// </remarks>
    private const bool WaitForTyping = false;

    /// <summary>
    /// Which of a pass's lines are held back while typed out: none with 文字逐字顯示完畢後再翻譯 off,
    /// when the hold is not asked at all and the pass is sent as it was read, as before the hold
    /// existed; otherwise what <paramref name="hold"/> decides, every line when
    /// <paramref name="settled"/>.
    /// </summary>
    internal static RealtimeTypingHold.Decision HoldFor(
        RealtimeTypingHold hold, bool waitForTyping, bool settled,
        IReadOnlyList<string> lines, Func<string, bool> needsSending, TimeSpan now) =>
        !waitForTyping ? RealtimeTypingHold.Decision.None
            : settled ? hold.Settle(lines, needsSending, now)
            : hold.Decide(lines, needsSending, now);

    /// <summary>
    /// A recognised line as the overlay is handed it: translated, hidden, or in its original
    /// waiting for a translation that did not come.
    /// </summary>
    /// <remarks>
    /// Every line goes back, the hidden ones with the rest — see <see cref="TranslatedBlock.Hidden"/>.
    /// A line with nothing to translate was never asked for and is not waiting on anything, so it is
    /// not untranslated either: marked so, the pump would retry it for as long as it is up.
    ///
    /// <para>What is hidden is decided from the text alone, never from what an engine answered.
    /// Hiding a short line that came back as itself was tried and given up: which lines those are
    /// depends on the engine (Microsoft leaves 27 of 35 short names alone, Google 1), and on a length
    /// cut-off, so a column came out half boxed — a name of five letters left bare beside one of ten
    /// still boxed, QLOAD bare beside QSAVE translated. The reader sees the same letters either way;
    /// the half-and-half column is the only thing it changed.</para>
    /// </remarks>
    /// <param name="translation">The translation, or null when no engine gave one.</param>
    /// <param name="filter">過濾數字與縮寫: off, no line is hidden — see <see cref="LeftOut"/>.</param>
    internal static TranslatedBlock ForOverlay(OcrTextBlock block, string? translation, bool filter) =>
        LeftOut(block, filter)
            ? Translated(block, block.Text, untranslated: false, hidden: true)
            : translation is not null
                ? Translated(block, translation, untranslated: false)
                : Translated(block, block.Text, untranslated: true);

    /// <summary>
    /// Whether a line is neither asked for nor drawn: 過濾數字與縮寫 on, and nothing in it to
    /// translate — see <see cref="RealtimeHiddenText.NothingToTranslate"/>. The one test both the
    /// request and the overlay go by, so a line is never asked for and then hidden, or the reverse.
    /// </summary>
    internal static bool LeftOut(OcrTextBlock block, bool filter) =>
        filter && RealtimeHiddenText.NothingToTranslate(block.Text);

    /// <summary>A recognised line holding <paramref name="text"/>, as the overlay draws it.</summary>
    private static TranslatedBlock Translated(OcrTextBlock block, string text, bool untranslated, bool hidden = false) =>
        new(block.Text, text, block.Bounds, block.SourceLineBounds, block.RenderGlyphHeight)
        {
            RunsAcross = block.RunsAcross,
            IsVerticalPage = block.IsVerticalPage,
            ReadAs = block.ReadAs,
            IsSpeechBalloon = block.IsSpeechBalloon,
            ShortRowsOnly = block.ShortRowsOnly,
            FontGlyphHeight = block.FontGlyphHeight,
            Tilt = block.Tilt,
            DetectedRow = RealtimeRowEdges.DetectedRow(block),
            Untranslated = untranslated,
            Hidden = hidden,
        };

    private static string DescribeFailure(Exception ex) => ex switch
    {
        InvalidOperationException => ex.Message,
        NotSupportedException => ex.Message,
        _ => LocalizationService.Format("S.Realtime.RetryingAfterFailure", ex.Message)
    };

    /// <summary>
    /// One region's translations, run off its poll loop.
    /// </summary>
    /// <remarks>
    /// Translation is the one stage whose duration this application does not control. Measured over
    /// 639 passes it answered in 82ms at the median, 1816ms at the 99th percentile and 3125ms at
    /// worst. Awaiting that inside the poll loop stopped the region being looked at for the whole
    /// time — <see cref="PeriodicTimer"/> drops the ticks that pass while it is not being awaited —
    /// so one slow answer blinded the region for a dozen polls, and a line that appeared and went in
    /// that window was never captured at all. That is what a missing sentence was: not a line
    /// misjudged, a line never seen.
    ///
    /// So a pass is posted here and the loop carries straight on to the next frame. Several may be
    /// in flight at once, because translation is I/O and a second one costs waiting rather than CPU,
    /// and they may finish out of order — hence the pass number every result carries, and the rule
    /// that a result is dropped once a later pass has reached the screen.
    /// </remarks>
    private sealed class RegionTranslationPump(
        RealtimeTranslationSession session,
        RealtimeRegion region,
        RealtimeScrollFollow follow,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken token)
    {
        private readonly RealtimeRetryBackoff _retry = new();

        // The lines still being typed out — see RealtimeTypingHold. Only ever touched from the
        // region's poll loop, which is where every pass is posted and every settle asked for.
        private readonly RealtimeTypingHold _hold = new();

        // The last pass posted, for a settle to send again once its held lines have stopped.
        private List<OcrTextBlock> _lastPosted = [];

        // Called on the poll loop. A settle must never post the old page's
        // held lines with the new page's frame and reading number.
        public void ForgetHeldLines()
        {
            _hold.Reset();
            _lastPosted = [];
        }

        /// <summary>Claims the number identifying this pass in the order the region was read.</summary>
        public long NextPass() => follow.NextPass();

        public bool OnPreviousPage(RealtimeScrollFollow.ReadStart read) => follow.OnPreviousPage(read);

        /// <summary>Whether the last pass left a line held back while it was typed out.</summary>
        public bool Holding => _hold.Holding;

        /// <summary>How long a line has been held back; zero while none is.</summary>
        public TimeSpan HeldFor => _hold.HeldFor(Now);

        private static TimeSpan Now => Stopwatch.GetElapsedTime(0);

        /// <summary>
        /// Sends the lines the last pass held back, now that they have stopped changing: the region
        /// has been read the same again, or its text has not changed since the read. Nothing when
        /// nothing is held.
        /// </summary>
        /// <param name="frame">This poll's frame — the picture the held lines were read from, still.</param>
        public void Settle(Bitmap frame, RealtimeScrollFollow.ReadStart readFrom, string why)
        {
            if (!_hold.Holding) return;
            Log.Debug("Realtime region {Region} sends the line(s) it held while typed: {Why}", region.Id, why);
            Post(NextPass(), _lastPosted, 0, frame, readFrom, settled: true);
        }

        /// <summary>Translates a pass's lines and draws them, both without holding up the caller.</summary>
        /// <param name="frame">The frame the lines were read from; not kept.</param>
        /// <param name="settled">
        /// The lines are known to have stopped changing, so none is held — see <see cref="Settle"/>.
        /// </param>
        public void Post(
            long pass, List<OcrTextBlock> blocks, int ocrMs, Bitmap frame, RealtimeScrollFollow.ReadStart readFrom,
            bool settled = false)
        {
            if (!follow.Track(pass, blocks, frame, readFrom, out var page)) return;

            // Captured after OCR. If a pause arrives from here onward, this pass is stale and both
            // TranslateAsync and the pre-publish check below refuse to let it repopulate the cache or
            // reach the screen.
            var generation = session._translationCache.Generation;

            // Which lines are still being typed out, decided here on the poll loop in the order the
            // passes were read; the rest are sent as they always were. With 文字逐字顯示完畢後再翻譯
            // off nothing is held and the hold is never asked, so every pass is sent as it was read.
            var filter = region.Profile.FilterNumbersAndAbbreviations;
            var prefix = session.CacheKeyPrefix(sourceLanguage, targetLanguage);
            var byText = new Dictionary<string, OcrTextBlock>(StringComparer.Ordinal);
            foreach (var block in blocks) byText.TryAdd(block.Text, block);
            bool NeedsSending(string text) => session.NeedsSending(byText[text], prefix, filter, generation);
            var lines = blocks.Select(block => block.Text).ToList();
            var hold = HoldFor(_hold, WaitForTyping, settled, lines, NeedsSending, Now);
            _lastPosted = blocks;
            if (hold.Holds)
                Log.Debug("Realtime region {Region} holds {Count} line(s) still being typed", region.Id, hold.ShownAs.Count);

            // Keep the loop and the page separate from the provider token: another
            // region may be waiting for this same request when the page turns.
            _ = Task.Run(async () =>
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    session.SetBusy(true);
                    if (token.IsCancellationRequested || page.IsCancellationRequested || follow.OnPreviousPage(readFrom)) return;
                    var translated = await session.TranslateAsync(
                        blocks, sourceLanguage, targetLanguage, filter, generation, hold, page, token);
                    if (token.IsCancellationRequested || page.IsCancellationRequested || follow.OnPreviousPage(readFrom)) return;
                    var translateMs = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

                    // A cancelled token is a run that has been stopped — paused, or started again on
                    // another language pair. A pass that posted in the moment before that took the
                    // fence's generation, and a reply served whole from the cache never awaits
                    // anything that would notice the cancellation.
                    if (translated is null || !session._translationCache.IsCurrent(generation))
                    {
                        RequestRetry();
                        return;
                    }

                    // Both per pass, so both track the content's rate of change — see the read line
                    // in RunRegionAsync for why that cannot sit at Info.
                    if (Publish(pass, translated, generation))
                    {
                        Log.Debug(
                            "Realtime pass region={Region} ocr={Ocr}ms translate={Translate}ms lines={Lines} hidden={Hidden}",
                            region.Id, ocrMs, translateMs, translated.Count, translated.Count(line => line.Hidden));

                        // Drawn as it is, since the other lines are real, but a line shown in its
                        // original text is waiting on a translation. The pixels will not change to ask
                        // for it again, so the retry has to — and the uncached line is all it sends.
                        // Waited for like any failure: an engine that cannot answer that line now
                        // will mostly not answer it at the next poll either.
                        var untranslated = translated.Count(line => line.Untranslated);
                        if (untranslated > 0)
                        {
                            Log.Debug(
                                "Realtime pass region={Region} left {Count} line(s) untranslated, retrying",
                                region.Id, untranslated);
                            _retry.RequestAfterFailure();
                        }
                        else
                            _retry.Succeeded();
                    }
                    else
                        // Worth its own line: it means the region changed again before this answer
                        // arrived, which is the shape of a provider too slow for the content.
                        Log.Debug(
                            "Realtime pass region={Region} overtaken after translate={Translate}ms, not drawn",
                            region.Id, translateMs);
                }
                catch (OperationCanceledException)
                {
                    // The page was superseded or the session is stopping.
                }
                catch (Exception ex)
                {
                    if (page.IsCancellationRequested || follow.OnPreviousPage(readFrom)) return;
                    Log.Warn(ex, "Realtime translation failed for region {Region}", region.Id);
                    Report(RealtimeFailureStage.Translate, DescribeFailure(ex));
                    _retry.RequestAfterFailure();
                }
                finally
                {
                    session.SetBusy(false);
                    follow.Finished(pass);
                }
            });
        }

        /// <summary>Draws a pass's lines unless a later pass has already been drawn.</summary>
        /// <returns>False when this pass has been overtaken.</returns>
        public bool Publish(
            long pass,
            IReadOnlyList<TranslatedBlock> lines,
            int? generation = null)
        {
            if (!follow.Publish(pass, lines, generation ?? session._translationCache.Generation)) return false;

            // Cleared: nothing is up to be typed on from.
            if (lines.Count == 0) ForgetHeldLines();

            // The region shows what it should again, so a translation that failed before is over.
            Recovered(RealtimeFailureStage.Translate);
            return true;
        }

        /// <summary>Reports a failure this region is retrying; none once the session is stopping.</summary>
        public void Report(RealtimeFailureStage stage, string message)
        {
            // A pass caught by the stop must not put an error back up after the stop cleared it.
            if (!token.IsCancellationRequested) session.ReportFailure(region.Id, stage, message);
        }

        public void Recovered(RealtimeFailureStage stage) => session.Recovered(region.Id, stage);

        private void RequestRetry() => _retry.Request();

        /// <summary>
        /// Whether the region should forget what it thinks is on screen and read it again — after a
        /// failed translation, only once the wait has passed; see <see cref="RealtimeRetryBackoff"/>.
        /// </summary>
        public bool TakeRetryRequest() => _retry.TakeRequest();
    }
}
