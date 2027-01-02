using System.Drawing;

namespace OverTranslate.Services.Realtime;

/// <summary>
/// Decides, poll by poll, whether one watched region is worth recognising again. Holding this apart
/// from the loop keeps the policy — the part with all the ways to be subtly wrong — testable without
/// a screen, a model or a network.
/// </summary>
/// <remarks>
/// The policy hangs on one observation: <b>a region is mostly not text.</b> Over a video or a game,
/// comparing the whole rectangle reports a change on every single poll, because the picture behind
/// the subtitle never stops moving. There is then nothing to wait for — no two frames are ever alike
/// — so a rule that waits for the picture to settle waits forever, and one that gives up waiting
/// after a fixed delay pays that delay on every line of dialogue.
///
/// So once a pass has found text, this stops watching the region and watches only the strips the
/// text was found in, padded enough to catch a new line appearing beside it. Background motion
/// outside those strips is then invisible, a subtitle changing shows up on the very next poll, and
/// the region falls quiet in between instead of being recognised on a timer.
///
/// Two things bound how far a comparison can be trusted. One is the denominator: a fingerprint
/// reports the share of the area it compared that moved, so a line of text measured against a whole
/// watched region is divided by however much empty box the user drew around it — which is why the
/// two whole-region comparisons ask <see cref="FrameFingerprint.DiffersLocally"/> and only the
/// strips ask <see cref="FrameFingerprint.Differs"/>. The other is that a change missed here is
/// missed for good rather than merely late, because a still picture never asks again — hence
/// <see cref="IdleScanInterval"/>, which is the floor under all of it.
///
/// The comparison itself is <see cref="FrameFingerprint"/> rather than an exact hash, because the
/// pixels inside those strips are not stable either — that difference alone took one measured region
/// from recognising continuously to recognising when its words changed. Text appearing somewhere
/// else entirely is what <see cref="FullRescanPolls"/> is for: nothing short of recognition can tell
/// it from background motion, so it is checked occasionally rather than never.
/// </remarks>
internal sealed class RealtimeRegionState
{
    /// <summary>
    /// How often a watched region is looked at. Every threshold below is expressed against it.
    /// </summary>
    /// <remarks>
    /// <para>This is a sampling rate and nothing more — how quickly a change can be NOTICED. What is
    /// then done about it is set by the intervals below, in milliseconds, so that moving this number
    /// changes latency and not how much recognition a session pays for. It used to be the other way
    /// round: the thresholds were poll counts, so halving the interval silently doubled the rate the
    /// region was scanned at and the rate it was re-examined at.</para>
    ///
    /// <para>150ms, down from 250ms. The floor is the capture backend's own readback throttle
    /// (<c>MaxFrameAge</c>, 60ms): polling faster than frames are read back means two polls in a
    /// row see the same pixels, which reads as "the picture has settled" and quietly disables the
    /// wait below. What the change buys is the one thing that was pure latency — a line that changes
    /// inside the watched strips is noticed up to 100ms sooner and confirmed 100ms sooner after
    /// that, so the worst case for a subtitle changing goes from 500ms to 300ms.</para>
    ///
    /// <para>What it costs is a grab and a fingerprint 1.67x as often. The grab is a crop out of the
    /// frame the backend already read back, not a capture; the fingerprint is measured at 0.2ms over
    /// a subtitle strip's text bands and 0.46ms over the whole strip. Recognition, which is the
    /// expensive thing, is unaffected — that is what expressing the thresholds in time buys.</para>
    /// </remarks>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// How long a region with no known text may keep changing before it is scanned anyway. This is
    /// the path a session starts on, and the one it returns to whenever the text goes away.
    /// </summary>
    /// <remarks>
    /// Short, and deliberately so. There is no way to tell "a line just appeared" from "the picture
    /// moved" without recognising, so over live content this is simply the rate at which the region
    /// is searched for text — and a line that shows for a second and a half has to be caught inside
    /// its own lifetime or it is missed entirely.
    ///
    /// This rate is held whether or not the region has been fruitless for a while. Easing off after
    /// a quiet spell would save real work, but it buys that saving with exactly the thing the
    /// feature exists to provide: the moment it eases off is the moment a line can slip through
    /// between scans, and the user cannot tell that from the feature simply not working. The regions
    /// people draw for this are subtitle-sized, so the work being saved was small to begin with.
    ///
    /// It used to be the most expensive path there is — every scan a full recognition over the whole
    /// region, found text or not — which is why it is held at a time rather than at a poll count:
    /// sampling faster must not search faster. <see cref="RealtimeGate"/> is what changed the price.
    /// A scan is now a detection at a third of the size, and only the quarter of them that find
    /// something go on to recognise, so 500ms became 300ms and still costs less than it used to:
    /// roughly 44ms of work every 300ms against 93ms every 500ms.
    ///
    /// 300 rather than 200 because the poll interval is the grid these land on. At 150ms polls,
    /// 200ms rounds to a single poll, and a single poll means <see cref="MaxUnsettledPolls"/> is
    /// zero — no settle wait at all on the search path, and a scan on every poll rather than the
    /// rate asked for here. The next step down is a real one, not a tuning nudge.
    /// </remarks>
    public static readonly TimeSpan SearchInterval = TimeSpan.FromMilliseconds(300);

    /// <inheritdoc cref="SearchInterval"/>
    public static readonly int MaxUnsettledPolls = PollsIn(SearchInterval) - 1;

    /// <summary>
    /// The same wait once the text strips are being watched. Far shorter, because a change here is
    /// the text itself changing rather than the picture behind it — one poll is enough to let a line
    /// that fades in arrive, and any longer is latency the reader pays for every subtitle.
    /// </summary>
    /// <remarks>
    /// The one threshold deliberately left in polls rather than moved to a time. It is not rationing
    /// anything — the work it gates happens once per line of dialogue either way, set by how often
    /// the words change and not by how often they are looked at — so all it does is wait. Sampling
    /// faster should therefore confirm faster, and this is where the poll interval is allowed to
    /// show up as latency saved: at 150ms it is a 150ms wait where it used to be 250ms.
    /// </remarks>
    public const int MaxTextUnsettledPolls = 1;

    /// <summary>
    /// How often the whole region is re-examined while the watched strips sit still, to catch text
    /// that appeared somewhere the last pass found none.
    /// </summary>
    /// <remarks>
    /// Every poll spent below this is a poll in which a line appearing outside the strips is
    /// invisible, and a line that comes and goes inside one such window is not late — it is missed.
    /// At three seconds that blind spot was longer than plenty of subtitles are on screen. One
    /// second costs more recognition over still content and buys back the case the strips cannot see
    /// by design: the second speaker's line appearing well away from the first.
    ///
    /// In time rather than in polls for the same reason as <see cref="SearchInterval"/>: how often
    /// the region is sampled must not decide how often it is paid for.
    ///
    /// One second became 300ms when <see cref="RealtimeGate"/> made the question cheap to ask, and
    /// this is the one the gate serves best: the rescan only cares about boxes OUTSIDE the watched
    /// strips, so a frame whose only text is the line already on screen is turned away without any
    /// recognition at all. A second speaker's line now shows up in a third of a second rather than
    /// in up to a second, which is the blind spot this interval has always been trading against.
    /// </remarks>
    public static readonly TimeSpan FullRescanInterval = TimeSpan.FromMilliseconds(300);

    /// <inheritdoc cref="FullRescanInterval"/>
    public static readonly int FullRescanPolls = PollsIn(FullRescanInterval);

    /// <summary>
    /// How long a region may look unchanged before it is read anyway.
    /// </summary>
    /// <remarks>
    /// <para>Every path above waits for a fingerprint to report a change, and a fingerprint reports
    /// a share of the area it compared. <see cref="FrameFingerprint.DiffersLocally"/> fixes the
    /// worst of that — a line of text is now measured against the rows it falls in rather than
    /// against the whole block — but it cannot make the bar disappear: "はい。" becoming "いいえ。"
    /// in a 1200x300 box moves 3.1% of even the busiest rows, against a 5% bar.</para>
    ///
    /// <para>What makes a missed change unrecoverable rather than merely late is that nothing ever
    /// asks again. The picture does not change on its own, so every later poll compares the region
    /// against a record of the very frame it is looking at and concludes, correctly, that nothing
    /// has happened — which is why the only way out was for the user to pause and resume, and why
    /// this exists. Whatever the comparisons make of it, a region is read again this often.</para>
    ///
    /// <para>Two seconds, and it costs nothing while a region is genuinely still: the frame has to
    /// differ from the one recognition last read (<see cref="FrameFingerprint.IsIdenticalTo"/>)
    /// before the idle scan fires at all, so a region whose picture has not moved since it was read
    /// is as free as it was. What pays is a region whose picture flickers under the bar — a blinking
    /// caret, an animated prompt — and a region whose frames <see cref="RealtimeGate"/> keeps
    /// turning away, which is the case this was reported from; both pay one read every two seconds.
    /// A reader waits out two seconds; they do not wait out a line that never arrives.</para>
    /// </remarks>
    public static readonly TimeSpan IdleScanInterval = TimeSpan.FromMilliseconds(2000);

    /// <inheritdoc cref="IdleScanInterval"/>
    public static readonly int IdleScanPolls = PollsIn(IdleScanInterval);

    /// <summary>
    /// How many passes in a row must find nothing before the overlay is cleared. Recognition drops a
    /// line it had a moment ago often enough — a frame caught mid-repaint, a compression artefact —
    /// and acting on the first one makes the translation blink out and come straight back, which
    /// reads far worse than a stale line lingering for one more poll.
    /// </summary>
    public const int EmptyPassesBeforeClearing = 2;

    /// <summary>
    /// How long a translation is left up after its text read empty, while nothing has been read
    /// since and <see cref="EmptyPassesBeforeClearing"/> has not yet been met. After this it is taken
    /// down anyway, at the first still poll — see <see cref="TakeHeldOverlayExpiry"/>. Counted from
    /// when the empty reading finished, so a pause is held over for this and the time it took.
    /// </summary>
    /// <remarks>
    /// <para>The passes after the first empty one wait for the picture to change, like every other
    /// read, and a reading that came back empty records the frame it read. On a still page the
    /// second pass therefore never came, and at any count above one a line that had gone kept its
    /// translation up until something else on screen moved — for good, on a paused game or a page.
    /// </para>
    ///
    /// <para>Fixed by time and not by owing the next pass at once, which was tried first and did
    /// clear a still page a poll after the empty reading. But the same still poll is how the pause
    /// between two lines of a dialogue box looks, and there the early clear also gave up the
    /// strips the next line appears in: the region went back to searching, which waits a poll for
    /// the picture to settle and asks the gate first, and the next line was read a poll later than
    /// it had been. A poll is 150ms, and that is felt. Taking the translation down is all this
    /// does — the region goes on watching, waiting and reading exactly as if it were still up, so
    /// no line is read a poll later and no reading is added.</para>
    ///
    /// <para>One second, against what a still pause between lines is measured to last. A name
    /// plate shown before its line is typed held 300ms; over every staged session logged, the next
    /// line came within 4 polls (600ms) of an empty reading in all 760 cases where it came at all
    /// before the stage's own blank of two seconds or more. A pause shorter than this is held over
    /// exactly as before; a box left empty longer than this is the stale translation being fixed.
    /// A picture that keeps moving never reaches it — the second empty pass comes first.</para>
    /// </remarks>
    public static readonly TimeSpan LongestHoldOverStillPicture = TimeSpan.FromSeconds(1);

    /// <inheritdoc cref="LongestHoldOverStillPicture"/>
    public static readonly int LongestHoldPolls = PollsIn(LongestHoldOverStillPicture);

    /// <summary>
    /// How long a still picture is left alone after a pass over it failed, before it is read again;
    /// doubled with each failure in a row, up to <see cref="LongestWaitAfterFailure"/>.
    /// </summary>
    /// <remarks>
    /// <para>A pass that throws records nothing, so to the change detection the picture is still
    /// waiting to be read — and over a still page it was read again at every poll, failing again at
    /// every poll, for as long as the page stayed up. The error stayed on the toolbar, nothing was
    /// translated, and the reader spent the whole time on a page it could not read: that is how a
    /// fault in one block of one page made the feature look slow as well as broken.</para>
    ///
    /// <para>So the failed picture is remembered, and while the region shows that same picture it
    /// waits. It is not given up on: a fault can be passing — a model being swapped, a device
    /// briefly lost — and the next try after the wait reads it as if nothing had happened. A picture
    /// that changes is read at once, as any change is, since the new one may not fail. A pass the user
    /// asks for is never held back.</para>
    /// </remarks>
    public static readonly TimeSpan FirstWaitAfterFailure = TimeSpan.FromSeconds(1);

    /// <inheritdoc cref="FirstWaitAfterFailure"/>
    public static readonly TimeSpan LongestWaitAfterFailure = TimeSpan.FromSeconds(16);

    // Rounded to the nearest whole poll and never below one, because these are counted in polls
    // wherever they are used and a threshold of zero would mean "every poll".
    private static int PollsIn(TimeSpan interval) =>
        Math.Max(1, (int)Math.Round(interval / PollInterval));

    private static readonly IReadOnlyList<Rectangle> NoBands = [];
    private static readonly IReadOnlyList<RenderedLine> NoLines = [];
    private static readonly IReadOnlyList<OcrTextBlock> NoBlocks = [];

    private IReadOnlyList<Rectangle> _watchBands = NoBands;
    private FrameFingerprint? _rendered;
    private FrameFingerprint? _renderedFull;
    private FrameFingerprint? _recognised;
    private FrameFingerprint? _pending;
    private int _unsettledPolls;
    private int _pollsSinceFullScan;
    private int _pollsSinceLook;
    private int _emptyPasses;
    // See TakeHeldOverlayExpiry: polls since the last reading, whether the poll just examined was
    // still and asked for nothing, and whether the translation held up since the last reading that
    // found text has already been taken down.
    private int _pollsSinceReading;
    private bool _stillPoll;
    private bool _holdExpired;
    // The whole region as it was when a pass over it last failed, how many have failed in a row,
    // and polls since; null and 0 when the last pass did not fail.
    private FrameFingerprint? _failedOn;
    private int _failures;
    private int _pollsSinceFailure;

    // The sentence-end zones (see BuildEndZones): where they are, what they showed when the region
    // was last recorded, what they showed at the previous poll, and how many reads they may still
    // ask for before a reading is taken again.
    private IReadOnlyList<Rectangle> _endZones = NoBands;
    private FrameFingerprint? _endsRecorded;
    private FrameFingerprint? _endsLastPoll;
    private int _endReadsLeft;

    // The padded watch bands of a whole group can hide an edit inside a single short row.
    // Budget one 32 x 8 grid per stacked row or up to two per single-line label.
    private const int MaxRowGrids = 24;
    private const int MaxLabels = MaxRowGrids / 2;
    private const int LabelSettlePolls = 4;
    private IReadOnlyList<Rectangle> _shortRows = NoBands;
    private FrameFingerprint? _rowsRecorded;
    private FrameFingerprint? _rowsInterrupted;
    private FrameFingerprint? _rowsLastPoll;
    private int _stableRowPolls;
    private int _rowWait = 1;
    private bool _readingRows;
    // One owner per sampled label grid. A wide label owns two consecutive grids.
    private List<int>? _labelOwners;
    private bool[]? _editedGrids;
    private bool _keepLabelGrids;
    private (string Text, FrameFingerprint? Grids)[]? _previousLabels;

    /// <summary>
    /// How many reads the sentence-end zones may ask for after a reading was taken.
    /// </summary>
    /// <remarks>
    /// A change there that was read and not taken costs one; a reading that is taken gives them
    /// back. Two: one for the ending, and one spare for an ending that settles twice before a reading
    /// is taken (a closing quote, then its full stop a poll later). No more, because anything that
    /// keeps the zones changing without being text — a blinking prompt, a video behind a subtitle —
    /// must not buy a read on every poll it holds still for. Confirming a short ending once it is
    /// read is <see cref="DialogueReadingTracker"/>'s, and is not counted here.
    /// </remarks>
    public const int EndReadsPerChange = 2;

    internal RealtimeTextOrientation Orientation { get; private set; }

    internal DialogueReadingTracker Dialogue { get; private set; }

    /// <param name="orientation">
    /// Direction for <see cref="BuildBands"/> and for identifying horizontal rows.
    /// </param>
    /// <param name="clearAfterEmptyReads">
    /// 譯文保留: how many passes in a row must find nothing before the overlay is cleared —
    /// <see cref="EmptyPassesBeforeClearing"/> unless the block's mode says otherwise.
    /// </param>
    /// <param name="layout">The grouping mode, independent of the region's polling timing.</param>
    public RealtimeRegionState(
        RealtimeTextOrientation orientation = RealtimeTextOrientation.Horizontal,
        int clearAfterEmptyReads = EmptyPassesBeforeClearing,
        RealtimeBlockMode layout = RealtimeBlockMode.Auto)
    {
        Orientation = orientation == RealtimeTextOrientation.Vertical
            ? RealtimeTextOrientation.Vertical : RealtimeTextOrientation.Horizontal;
        Dialogue = new DialogueReadingTracker(
            Orientation == RealtimeTextOrientation.Horizontal && layout != RealtimeBlockMode.Panel);
        _clearAfterEmptyReads = Math.Max(1, clearAfterEmptyReads);
    }

    // Commit only a successful read. The old axis's confirmations, caption
    // placement and held short rows cannot be merged with the new geometry.
    internal void ChangeOrientation(RealtimeTextOrientation orientation, RealtimeBlockMode layout)
    {
        if (orientation == Orientation) return;
        Invalidate();
        Orientation = orientation;
        AutoReadsAs = RealtimeBlockMode.Subtitle;
        Dialogue = new DialogueReadingTracker(
            orientation == RealtimeTextOrientation.Horizontal && layout != RealtimeBlockMode.Panel);
    }

    // See EmptyPassesBeforeClearing; this block's own figure.
    private readonly int _clearAfterEmptyReads;

    /// <summary>
    /// What the region shows, one entry per line, each with the score it was read at — so a later
    /// reading of one sentence can be judged against that same sentence rather than against the
    /// average of everything that happened to be in frame with it. See
    /// <see cref="RealtimeReadingMerge"/> for why that distinction is the whole of issue #30.
    /// </summary>
    public IReadOnlyList<RenderedLine> RenderedLines { get; private set; } = NoLines;

    /// <summary>The source text currently on screen for this region.</summary>
    public string RenderedText { get; private set; } = "";

    /// <summary>
    /// How well <see cref="RenderedText"/> was read as a whole — the per-line scores weighted by how
    /// much text each line contributes, so a long line read well is not outvoted by a stray
    /// two-character block beside it. Zero when nothing is shown.
    /// </summary>
    /// <remarks>
    /// Nothing decides anything by this any more; it is what the log reports so a session can still
    /// be read as "this pass scored better than what was up". The decisions are per line, against
    /// <see cref="RenderedLines"/>.
    /// </remarks>
    public double RenderedConfidence { get; private set; }

    /// <summary>True once a pass has found text and the state is watching its strips.</summary>
    public bool IsWatchingText => _watchBands.Count > 0;

    /// <summary>
    /// What a block in 自動 last read as: 字幕 while its latest reading held a passage, 面板 once
    /// one held none.
    /// </summary>
    /// <remarks>
    /// <para>自動 answers group by group, but two things are decided for the block as a whole and
    /// before the frame is read: what size the detector is handed, and whether a change is read at
    /// once and then settled or left a poll to finish. Both follow what the block was last seen to
    /// hold, which is the best statement there is about what it holds now — a dialogue box between
    /// two lines is still a dialogue box.</para>
    ///
    /// <para>Kept through an empty reading, for that reason, and through <see cref="Invalidate"/>.
    /// Starts on 字幕: its detector size is the more accurate of the two on either kind of text
    /// (see <see cref="RealtimeDetectorSize.StripFraction"/>), so the first reading, which is the
    /// one this is decided from, is the careful one.</para>
    /// </remarks>
    public RealtimeBlockMode AutoReadsAs { get; set; } = RealtimeBlockMode.Subtitle;

    /// <summary>The mode a block is read as right now: its own, or what 自動 last made of it.</summary>
    public RealtimeBlockMode ReadsAs(RealtimeBlockMode mode) =>
        mode == RealtimeBlockMode.Auto ? AutoReadsAs : mode;

    /// <summary>
    /// Whether this pass is reading a picture the last pass already read.
    /// </summary>
    /// <remarks>
    /// <para>Only ever true of the confirmation pass — the extra read a dialogue region takes after
    /// a change, to catch a line that was still fading in when it was first read. On a still
    /// picture that read is deterministic and therefore free of information: it hands back the
    /// same boxes with the same text, which the log records as <c>-&gt; Unchanged</c>.</para>
    ///
    /// <para>That makes it the one place a second reading can be had for nothing, and a reading of
    /// columns has something to gain from one — the detector's answer moves with the size of its
    /// input, so the same picture read at another size finds balloons the first size did not put
    /// together. See <see cref="Ocr.VerticalSecondLook"/>.</para>
    /// </remarks>
    public bool ReadingAgain { get; private set; }

    /// <summary>
    /// Whether this confirmation pass is looking at the very picture recognition last read, cell for
    /// cell — so that reading it again at the same size could only return <see cref="LastRead"/>.
    /// </summary>
    /// <remarks>
    /// Stricter than <see cref="ReadingAgain"/> on purpose: that one tolerates a frame that merely
    /// looks unchanged, which over a video is noise that a real read might still answer differently.
    /// This is the identical-picture test the idle scan already trusts, and nothing less.
    /// </remarks>
    public bool SamePictureAsRead { get; private set; }

    /// <summary>Whether an identical picture can stand in for a fresh reading at this size.</summary>
    public bool CanReuseLastRead => SamePictureAsRead && !Dialogue.HasPendingShortRowChange;

    /// <summary>
    /// Whether this poll asks for a read because a sentence-end zone changed and settled — see
    /// <see cref="BuildEndZones"/>. For the log, so those reads can be counted apart.
    /// </summary>
    public bool ReadForEnding { get; private set; }

    /// <summary>
    /// What the last pass read, for a second reading of the same picture to be weighed against.
    /// </summary>
    /// <remarks>
    /// The blocks rather than <see cref="RenderedLines"/>, which carries text and scores but no
    /// boxes — and which of two readings of a balloon is the better one is a question about where
    /// they are as much as about what they say.
    /// </remarks>
    public IReadOnlyList<OcrTextBlock> LastRead { get; private set; } = NoBlocks;

    /// <summary>Records what this pass read, for the next one to be weighed against.</summary>
    public void RememberRead(IReadOnlyList<OcrTextBlock> blocks) => LastRead = blocks;

    /// <summary>
    /// Whether enough passes have found nothing that the overlay really should be emptied — see
    /// <see cref="EmptyPassesBeforeClearing"/>.
    /// </summary>
    public bool ShouldClearOverlay => _emptyPasses >= _clearAfterEmptyReads;

    /// <param name="capture">
    /// Summarises the current frame over the given sub-rectangles, or the whole region when passed
    /// null. Taken as a delegate so this class never touches a bitmap, and so a test can drive the
    /// policy with fingerprints it builds by hand.
    /// </param>
    /// <param name="captureEnds">
    /// Summarises the current frame over the sentence-end zones — see
    /// <see cref="FrameFingerprint.CaptureEnds"/>. Null leaves the zones unwatched.
    /// </param>
    /// <returns>Whether the frame should be recognised now.</returns>
    /// <param name="textSettlePolls">
    /// 等文字停下: the most polls a change inside the watched text is waited out before it is read.
    /// Null is the rule each way of reading has — none for a passage, which is confirmed after
    /// instead, and <see cref="MaxTextUnsettledPolls"/> otherwise. Whole-region changes, before any
    /// text is watched, wait <see cref="MaxUnsettledPolls"/> either way.
    /// </param>
    public bool Observe(
        Func<IReadOnlyList<Rectangle>?, FrameFingerprint> capture,
        bool dialogue = false,
        Func<IReadOnlyList<Rectangle>, FrameFingerprint>? captureEnds = null,
        int? textSettlePolls = null) =>
        Examine(capture, dialogue, captureEnds, textSettlePolls) != RealtimeReadReason.Nothing;

    /// <summary>The same decision, and what made it — see <see cref="RealtimeReadReason"/>.</summary>
    /// <remarks>
    /// The caller needs the reason because the three are not worth the same. A change inside the
    /// watched strips is known text changing, and there is nothing cheaper than recognition that
    /// could confirm it. The other two are asking "is there anything here at all", on a timer, and
    /// the answer is usually no — which is a question a much smaller detection can be asked first.
    /// </remarks>
    /// <inheritdoc cref="Observe" path="/param"/>
    /// <param name="redraw">Scrolling removed the overlay. Restore it once the text settles.</param>
    public RealtimeReadReason Examine(
        Func<IReadOnlyList<Rectangle>?, FrameFingerprint> capture,
        bool dialogue = false,
        Func<IReadOnlyList<Rectangle>, FrameFingerprint>? captureEnds = null,
        int? textSettlePolls = null,
        bool redraw = false)
    {
        _pollsSinceLook++;
        _pollsSinceReading++;
        _stillPoll = false;
        TextStillSinceRead = false;
        if (WaitingAfterFailure(capture)) return RealtimeReadReason.Nothing;
        var reason = Decide(capture, dialogue, captureEnds, textSettlePolls, redraw);
        // Whatever the pass then makes of it, the region has been handed to the reader — which is
        // all the idle scan counts, so that the poll it forces cannot be forced again by the next.
        if (reason != RealtimeReadReason.Nothing) _pollsSinceLook = 0;
        // Not while a change is being waited out: that is a line arriving, and it is read a poll
        // from now — taking its predecessor down first would only make it blink.
        _stillPoll = reason == RealtimeReadReason.Nothing && _unsettledPolls == 0;
        return reason;
    }

    /// <summary>
    /// Whether the last <see cref="Examine"/> found the text read last unchanged: neither its strips
    /// nor anything after its lines' ends have moved since. What says a line held back while it was
    /// typed out has stopped — see <see cref="RealtimeTypingHold"/>.
    /// </summary>
    public bool TextStillSinceRead { get; private set; }

    /// <summary>
    /// Whether the translation still up after an empty reading should be taken down now, because
    /// <see cref="LongestHoldOverStillPicture"/> has passed with nothing read since and this poll is
    /// still; true once per line gone, so the caller clears the overlay once.
    /// </summary>
    /// <remarks>
    /// Asked after an <see cref="Examine"/> that asked for nothing, and only then: a poll that reads
    /// lets the reading decide, as it always did. Nothing else here is touched — the strips stay
    /// watched and the empty passes counted, so every later poll decides what it would have decided
    /// with the translation still up, and the next line is read when it always was. Never with one
    /// empty pass to clear on (<see cref="ShouldClearOverlay"/> is then already true), nor before
    /// any text has been read.
    /// </remarks>
    public bool TakeHeldOverlayExpiry()
    {
        if (!_stillPoll || _holdExpired || _emptyPasses == 0 || ShouldClearOverlay || !IsWatchingText)
            return false;
        if (_pollsSinceReading < LongestHoldPolls) return false;
        _holdExpired = true;
        return true;
    }

    /// <inheritdoc cref="Examine"/>
    private RealtimeReadReason Decide(
        Func<IReadOnlyList<Rectangle>?, FrameFingerprint> capture,
        bool dialogue,
        Func<IReadOnlyList<Rectangle>, FrameFingerprint>? captureEnds,
        int? textSettlePolls,
        bool redraw)
    {
        var current = capture(IsWatchingText ? _watchBands : null);

        // The strips are the text, so the share of them a change moves means what it says. A whole
        // region is whatever rectangle the user drew around the text, so the same share of it does
        // not — see FrameFingerprint.DiffersLocally, which is the difference between noticing the
        // next line of dialogue and never noticing it.
        bool BandsChanged(FrameFingerprint? previous) =>
            IsWatchingText ? current.Differs(previous) : current.DiffersLocally(previous);

        // Only look inside a group when the ordinary strips would miss the edit.
        var bandsMoved = BandsChanged(_rendered);
        var rows = !bandsMoved && _shortRows.Count > 0 ? capture(_shortRows) : null;
        var (rowsMoved, rowsSettled) = rows?.RowEdit(
            _rowsRecorded, _rowsLastPoll, _rowsInterrupted, _editedGrids) ?? default;
        // A new edit between the two OCR passes breaks the pair. Even a return to the
        // first pass's pixels must settle and start over with an independent reading.
        if ((rowsMoved || bandsMoved) && Dialogue.ForgetShortRowChanges())
        {
            if (rowsMoved) _rowsInterrupted = rows;
            else _rowsRecorded = null;
        }
        _stableRowPolls = rowsSettled ? _stableRowPolls + 1 : 0;
        _rowsLastPoll = rows;
        var retryRows = _readingRows;
        _readingRows = false;
        _keepLabelGrids = false;
        bool Changed(FrameFingerprint? previous) => rowsMoved || BandsChanged(previous);

        // The sentence-end zones: whether anything was added after a line since it was recorded,
        // and whether that has stopped changing since the previous poll — see BuildEndZones.
        var ends = captureEnds is not null && _endZones.Count > 0 ? captureEnds(_endZones) : null;
        var endsMoved = ends is not null && ends.DiffersInAnyCell(_endsRecorded);
        var endsSettled = endsMoved && !ends!.DiffersInAnyCell(_endsLastPoll);
        _endsLastPoll = ends;
        TextStillSinceRead = IsWatchingText && !endsMoved && !Changed(_rendered);

        ReadingAgain = false;
        SamePictureAsRead = false;
        ReadForEnding = false;
        // A panel only confirms over a still picture, and only where something is pending — a box
        // that moved, or text awaiting confirmation. While the pixels are changing its own
        // settle-then-read rule already supplies the second reading, and jumping ahead of it would
        // change the panel's timing for every scroll.
        var confirms = dialogue ||
            ((Dialogue.HasPendingPlacement || Dialogue.HasPendingEnding || Dialogue.HasPendingShortRowChange)
                && !bandsMoved);
        // A label vote must not postpone a normal confirmation or replay an unconfirmed
        // neighbour from LastRead. It still rules out reusing that reading below.
        if (confirms && (!rowsMoved || _labelOwners is not null) && Dialogue.TryTakeConfirmation())
        {
            // The confirmation pass is asked for without looking at the picture, so whether it IS
            // the same picture has to be asked here. Without it, a page turned at exactly this
            // moment would have the previous page's reading merged into the new one's — and the
            // reader would be shown a sentence that is no longer on screen.
            ReadingAgain = LastRead.Count > 0 && !Changed(_rendered);
            // Not when a line has grown past its end since: that is a glyph too small for the whole
            // region's print to see (measured: a 。 moves no cell of it past the tolerance), and
            // reusing the last reading is how a sentence lost its full stop for good.
            SamePictureAsRead = ReadingAgain && !endsMoved && capture(null).IsIdenticalTo(_recognised);
            return RealtimeReadReason.TextChanged;
        }

        if (bandsMoved)
        {
            // Both modes: a panel's placement confirmations need the same fresh budget per change.
            Dialogue.ObservePixelChange();
            // Changed, and not yet the same twice running. Give it a poll to settle so a line that
            // is still fading in is read once it has arrived — but only up to the cap, or content
            // that never holds still would never be read at all.
            var cap = IsWatchingText
                ? textSettlePolls ?? (dialogue ? 0 : MaxTextUnsettledPolls)
                : MaxUnsettledPolls;
            if (BandsChanged(_pending) && _unsettledPolls < cap)
            {
                _pending = current;
                _unsettledPolls++;
                return RealtimeReadReason.Nothing;
            }

            _pending = current;
            _unsettledPolls = 0;
            // With strips to compare against, a change in them is the text itself changing. Without
            // any, this is the search: the region is changing because the picture is, and whether
            // that includes a line of text is exactly what is not known.
            return IsWatchingText ? RealtimeReadReason.TextChanged : RealtimeReadReason.Search;
        }

        _pending = current;
        _unsettledPolls = 0;

        FrameFingerprint? full = null;
        var rowsReady = _stableRowPolls >= _rowWait;
        if (rowsReady && _labelOwners is not null)
        {
            // A restricted label read would also record the whole frame and its endings,
            // losing a simultaneous change elsewhere. Leave their normal timers running.
            // Check once when ready (or retrying a busy reader), then on the regular scans.
            bool checkNow = _stableRowPolls == _rowWait || retryRows || _pollsSinceFullScan + 1 >= FullRescanPolls;
            if (checkNow && !redraw && !endsMoved && CanReadLabels()) full = capture(null);
            rowsReady = full is not null && full.IsIdenticalTo(_recognised)
                && (ReferenceEquals(_recognised, _renderedFull) || !full.DiffersLocally(_renderedFull));
        }
        if (rowsReady)
        {
            _readingRows = true;
            Dialogue.ObservePixelChange();
            return RealtimeReadReason.TextChanged;
        }

        // Something was added after a line and has stopped changing: the last glyph or full stop of
        // a sentence typed out after the read that caught it. Nothing else here can see it — it is
        // outside the strips, a few cells of the whole region, and a single 。 does not move any of
        // them past the tolerance — so without this the line keeps its short ending for as long as
        // it is up. Only once settled, so a line still being typed or a video behind it is left to
        // the paths above, and only while the budget lasts.
        if (endsSettled && _endReadsLeft > 0)
        {
            _endReadsLeft--;
            ReadForEnding = true;
            Dialogue.ObservePixelChange();
            return RealtimeReadReason.TextChanged;
        }

        // Scrolling away and back leaves the original pixels but no overlay. Read them now,
        // before a rescan can discard the very lines we need. A changing line still waits above
        // and the loop carries the redraw forward until a read.
        if (redraw) return RealtimeReadReason.TextChanged;

        // Nothing known is being watched, and nothing changed — the idle path, and the one that has
        // to stay free: an untouched region costs a grab and a fingerprint, and nothing else. The
        // print just taken is the whole region, so the idle scan needs nothing further.
        if (!IsWatchingText) return IdleScan(capture, current);

        // The text we know about is unchanged, but something may have appeared outside it, which no
        // view of the old lines can see.
        if (++_pollsSinceFullScan < FullRescanPolls) return IdleScan(capture, full);

        _pollsSinceFullScan = 0;
        full ??= capture(null);
        bool changed = full.DiffersLocally(_renderedFull);
        if (changed) Dialogue.ObservePixelChange();
        return changed ? RealtimeReadReason.Rescan : IdleScan(capture, full);
    }

    /// <summary>
    /// The last resort: read the region anyway, because too long has passed since anything did.
    /// </summary>
    /// <remarks>
    /// <para>See <see cref="IdleScanInterval"/> for why a region that looks unchanged cannot be
    /// trusted indefinitely.</para>
    ///
    /// <para>What it compares against is the frame <b>recognition</b> last read, not the last frame
    /// anything looked at, and that distinction is the whole of it. <see cref="RealtimeGate"/>
    /// answers the two timed reads on its own by detecting at a third of the size, and a frame it
    /// turns away is recorded by <see cref="MarkScanned"/> so the same question is not asked again
    /// at every poll — but the gate is a heuristic sized for subtitles, and over a panel of small
    /// text it says no to frames that are full of words. Measured from a shipped session: a
    /// 1350x777 game chat panel holding nine lines of 19px Korean was turned away at the gate's
    /// 416px, and the read forced a moment later by 繼續 found all nine at 928px. Nineteen pixels
    /// of glyph is six at that scale, which is under anything a detector can find.</para>
    ///
    /// <para>Which makes a turned-away frame the one thing this must not accept as read: the picture
    /// is still, so the gate will give the same answer for as long as it is asked, and nothing else
    /// ever asks. A frame recognition has actually read is different — there the region really does
    /// know what is in it, and an identical frame cannot be hiding anything.</para>
    ///
    /// <para>So the scan is a full read rather than another trip through the gate, whether or not
    /// the region is watching text. Nothing cheaper answers the question it is asking: for a
    /// watching region the gate discards boxes over the line already on screen, which is exactly
    /// the line being doubted, and for a searching one the gate has already answered and is the
    /// reason this is here.</para>
    /// </remarks>
    /// <param name="full">
    /// The whole region's print if the caller has already taken it this poll, so an idle region does
    /// not pay for a second one; null to take it here, and only when the scan is actually due.
    /// </param>
    private RealtimeReadReason IdleScan(
        Func<IReadOnlyList<Rectangle>?, FrameFingerprint> capture, FrameFingerprint? full)
    {
        if (_pollsSinceLook < IdleScanPolls) return RealtimeReadReason.Nothing;

        full ??= capture(null);
        if (!full.IsIdenticalTo(_recognised)) return RealtimeReadReason.TextChanged;

        // Cell for cell the picture that recognition last read: there is nothing here to find, and
        // asking again on the next poll would pay for the same answer at every poll from now on.
        _pollsSinceLook = 0;
        return RealtimeReadReason.Nothing;
    }

    /// <summary>
    /// Whether a box the gate found sits inside text this region is already watching.
    /// </summary>
    /// <remarks>
    /// Used by the rescan, whose whole question is whether something appeared where the strips
    /// cannot see. A box over the line already on screen answers "no" — that text is known, it has
    /// not changed (or the strip comparison would have said so), and recognising the region again
    /// for it would be the timer doing exactly what the strips exist to avoid.
    ///
    /// By majority overlap rather than containment: the gate detects at a third of the size, so its
    /// boxes land a few pixels off the ones a full pass would produce, and a box that is mostly over
    /// a known line is that line.
    /// </remarks>
    public bool IsInsideWatchedText(System.Windows.Rect box)
    {
        var area = box.Width * box.Height;
        if (area <= 0) return false;

        foreach (var band in _watchBands)
        {
            var overlapWidth = Math.Min(box.Right, band.Right) - Math.Max(box.Left, band.Left);
            var overlapHeight = Math.Min(box.Bottom, band.Bottom) - Math.Max(box.Top, band.Top);
            if (overlapWidth <= 0 || overlapHeight <= 0) continue;
            if (overlapWidth * overlapHeight * 2 >= area) return true;
        }

        return false;
    }

    /// <summary>
    /// Records that a pass over this frame failed, so a still picture is not read again until
    /// <see cref="FirstWaitAfterFailure"/> — doubled with each failure in a row — has passed.
    /// </summary>
    public void MarkFailed(Func<IReadOnlyList<Rectangle>?, FrameFingerprint> capture)
    {
        _failedOn = capture(null);
        _failures++;
        _pollsSinceFailure = 0;
    }

    /// <summary>Whether a pass has failed since this region was last read or scanned.</summary>
    public bool HasFailed => _failures > 0;

    // Holding off a picture a pass has just failed on: true while it is still that picture and the
    // wait has not run out.
    private bool WaitingAfterFailure(Func<IReadOnlyList<Rectangle>?, FrameFingerprint> capture)
    {
        if (_failures == 0) return false;
        _pollsSinceFailure++;
        var wait = TimeSpan.FromTicks(Math.Min(
            LongestWaitAfterFailure.Ticks, FirstWaitAfterFailure.Ticks << Math.Min(_failures - 1, 8)));
        return _pollsSinceFailure < PollsIn(wait) && !capture(null).DiffersLocally(_failedOn);
    }

    private void ClearFailure()
    {
        _failedOn = null;
        _failures = 0;
        _pollsSinceFailure = 0;
    }

    /// <summary>
    /// Records what the region now shows. <paramref name="textBounds"/> are the recognised lines in
    /// region coordinates and become the strips watched from here on.
    /// </summary>
    /// <remarks>
    /// An empty <paramref name="textBounds"/> deliberately keeps the previous strips rather than
    /// falling straight back to watching the whole region: one pass finding nothing is far more
    /// often a bad frame than text that has really gone, and the strips are exactly where to look to
    /// find out. They are only given up once <see cref="EmptyPassesBeforeClearing"/> passes agree.
    /// </remarks>
    public void MarkRendered(
        IReadOnlyList<Rectangle> textBounds,
        Func<IReadOnlyList<Rectangle>?, FrameFingerprint> capture,
        string sourceText,
        double confidence = 0) =>
        MarkRendered(textBounds, capture, ToLines(sourceText, confidence));

    /// <summary>
    /// The same, told what each line says and how well each was read — which is what the pass itself
    /// knows and what <see cref="RealtimeReadingMerge"/> needs back on the next pass.
    /// </summary>
    /// <param name="endZones">
    /// The sentence-end zones of this reading — see <see cref="BuildEndZones"/>. Null or empty with
    /// text found leaves no zones to watch; with no text found the previous ones are kept, as the
    /// strips are.
    /// </param>
    /// <param name="captureEnds">Summarises the frame over those zones; null leaves them unwatched.</param>
    public void MarkRendered(
        IReadOnlyList<Rectangle> textBounds,
        Func<IReadOnlyList<Rectangle>?, FrameFingerprint> capture,
        IReadOnlyList<RenderedLine> lines,
        IReadOnlyList<Rectangle>? endZones = null,
        Func<IReadOnlyList<Rectangle>, FrameFingerprint>? captureEnds = null)
    {
        _pollsSinceReading = 0;
        bool labels = false;
        if (textBounds.Count > 0)
        {
            _emptyPasses = 0;
            _holdExpired = false;
            _watchBands = BuildBands(textBounds);
            // Keep the sampling grid of a matched label layout. A one-pixel OCR box
            // wobble can otherwise hide the reverse edit. Always recapture the pixels below.
            if (_keepLabelGrids) labels = true;
            else _shortRows = BuildShortRows(out labels);
            _endZones = endZones ?? NoBands;
        }
        else if (++_emptyPasses >= _clearAfterEmptyReads)
        {
            _watchBands = NoBands;
            _shortRows = NoBands;
            _endZones = NoBands;
        }

        if (!labels)
        {
            if (_labelOwners is not null) _shortRows = NoBands;
            _labelOwners = null;
            _editedGrids = null;
        }
        _renderedFull = capture(null);
        _recognised = _renderedFull;
        _rendered = IsWatchingText ? capture(_watchBands) : _renderedFull;
        _pending = _rendered;
        _unsettledPolls = 0;
        _pollsSinceFullScan = 0;
        RecordEnds(captureEnds);
        var text = string.Join('\n', lines.Select(line => line.Text));

        // Remember only the preceding accepted word and its own grids per label.
        // A neighbour can change independently before this word switches back.
        if (!_keepLabelGrids || _labelOwners is null || lines.Count != RenderedLines.Count)
            _previousLabels = null;
        else if (text != RenderedText)
        {
            _previousLabels ??= new (string, FrameFingerprint?)[lines.Count];
            for (int i = 0; i < lines.Count; i++)
                if (lines[i].Text != RenderedLines[i].Text)
                    _previousLabels[i] = (RenderedLines[i].Text, _rowsRecorded?.ForLabel(_labelOwners, i));
        }
        _keepLabelGrids = false;

        // A reading was taken, so the sentence-end zones may ask again — see EndReadsPerChange.
        if (text != RenderedText)
        {
            _endReadsLeft = EndReadsPerChange;
            _rowWait = 1;
        }
        // Repeated motion that reads as the same text (such as a blinking prompt) must
        // settle longer each time, without permanently blinding the next real edit.
        else if (_readingRows && !Dialogue.HasPendingShortRowChange)
            _rowWait = Math.Min(IdleScanPolls, _rowWait * 2);
        // A moving cursor can cross a short label. Require four still polls on this path.
        if (labels) _rowWait = Math.Max(LabelSettlePolls, _rowWait);
        _stableRowPolls = 0;
        _readingRows = false;
        _rowsInterrupted = null;
        _rowsRecorded = _rowsLastPoll = _shortRows.Count > 0 ? capture(_shortRows) : null;
        RenderedLines = lines;
        RenderedText = text;
        RenderedConfidence = WeightedConfidence(lines);
        ClearFailure();
    }

    private IReadOnlyList<Rectangle> BuildShortRows(out bool labels)
    {
        // A small menu or chat can hide one changed word among several unchanged labels.
        // Never let a label delay an eligible group of stacked rows.
        labels = Orientation == RealtimeTextOrientation.Horizontal &&
            LastRead.Count is >= 2 and <= MaxLabels && !LastRead.Any(Dialogue.WatchesShortRows);
        _labelOwners = labels ? new List<int>(MaxRowGrids) : null;
        List<Rectangle>? rows = null;
        for (int index = 0; index < LastRead.Count; index++)
        {
            var block = LastRead[index];
            if (labels)
            {
                if (block.Tilt is not null || block.SourceLineBounds is { Count: not 1 } ||
                    block.Text.Count(char.IsLetter) < 2 ||
                    block.Text.Count(c => !char.IsWhiteSpace(c)) >= TextSimilarity.MinLengthForTolerance) continue;
            }
            else if (!Dialogue.WatchesShortRows(block)) continue;

            var lines = block.Lines;
            if (!labels && (rows?.Count ?? 0) + lines.Count > MaxRowGrids) return NoBands;
            rows ??= [];
            foreach (var line in lines)
            {
                var box = Rectangle.FromLTRB(
                    (int)Math.Floor(line.Left), (int)Math.Floor(line.Top),
                    (int)Math.Ceiling(line.Right), (int)Math.Ceiling(line.Bottom));
                // A single changed glyph can disappear in the average across a wide label.
                // Compare its halves independently, with the same contrast and settling rules.
                if (labels && box.Height > 0 && box.Width >= 4 * box.Height)
                {
                    int half = box.Width / 2;
                    rows.Add(new Rectangle(box.Left, box.Top, half, box.Height));
                    rows.Add(new Rectangle(box.Left + half, box.Top, box.Width - half, box.Height));
                    _labelOwners?.Add(index);
                }
                else rows.Add(box);
                _labelOwners?.Add(index);
            }
        }
        _editedGrids = _labelOwners is null ? null : new bool[_labelOwners.Count];
        return rows ?? NoBands;
    }

    // A restricted read fills the rest of the panel from LastRead. A rejected word
    // or a pending box there must never count as an independent second observation.
    private bool CanReadLabels()
    {
        if (Dialogue.NeedsConfirmation || LastRead.Count != RenderedLines.Count) return false;
        for (int i = 0; i < LastRead.Count; i++)
            if (LastRead[i].Text != RenderedLines[i].Text) return false;
        return true;
    }

    // Only a supplemental label read is this narrow. It can replace the word at a
    // changed position, never regroup the panel or rewrite an unchanged neighbour.
    internal List<OcrTextBlock> LimitLabelRead(List<OcrTextBlock> next)
    {
        if (!_readingRows || _labelOwners is null || _editedGrids is null || LastRead.Count == 0) return next;
        if (next.Count != LastRead.Count) return [.. LastRead];

        int changed = 0;
        for (int grid = 0; grid < _editedGrids.Length; grid++)
            if (_editedGrids[grid]) changed |= 1 << _labelOwners[grid];

        // A function key and its caption can swap OCR order. Require a unique match
        // for every old box, and keep the order that is already on screen.
        int used = 0;
        var result = new List<OcrTextBlock>(LastRead);
        for (int i = 0; i < LastRead.Count; i++)
        {
            var old = LastRead[i];
            var a = old.Bounds;
            int match = -1;
            for (int j = 0; j < next.Count; j++)
            {
                var b = next[j].Bounds;
                if (!a.Contains(b.Left + b.Width / 2, b.Top + b.Height / 2) &&
                    !b.Contains(a.Left + a.Width / 2, a.Top + a.Height / 2)) continue;
                if (match >= 0 || (used & (1 << j)) != 0) return [.. LastRead];
                match = j;
            }
            if (match < 0) return [.. LastRead];
            used |= 1 << match;
            if ((changed & (1 << i)) == 0) continue;
            var update = next[match];
            if (old.Text != update.Text && PlausibleLabelEdit(i, old, update)) result[i] = update;
        }
        _keepLabelGrids = true;
        return result;
    }

    private bool PlausibleLabelEdit(int index, OcrTextBlock old, OcrTextBlock update)
    {
        // Keep both directions below the normal merge's fuzzy matching threshold.
        if (update.Tilt is not null || update.SourceLineBounds is { Count: not 1 } ||
            old.Text.Trim().Length >= TextSimilarity.MinLengthForTolerance ||
            update.Text.Trim().Length >= TextSimilarity.MinLengthForTolerance) return false;

        // A pointer covering the first letters took a 1.00 reading to 0.86.
        // A real change such as Online to Offline also lost 0.04.
        if (old.Confidence is { } before && update.Confidence is { } after && after + 0.10 < before)
            return false;

        // Lost strokes can drop letters inside a box that is still just as wide.
        // A genuinely shorter label (参加不可 to 参加可) also loses width.
        if (update.Text.Length >= old.Text.Length || old.Bounds.Width - update.Bounds.Width > old.Bounds.Height / 5)
            return true;
        int found = 0;
        foreach (char c in old.Text)
            if (found < update.Text.Length && update.Text[found] == c) found++;
        return found != update.Text.Length ||
            (_previousLabels?[index] is { } previous && previous.Text == update.Text && _labelOwners is not null &&
             _rowsLastPoll?.ForLabel(_labelOwners, index)?.IsIdenticalTo(previous.Grids) == true);
    }

    private void RecordEnds(Func<IReadOnlyList<Rectangle>, FrameFingerprint>? captureEnds)
    {
        _endsRecorded = captureEnds is not null && _endZones.Count > 0 ? captureEnds(_endZones) : null;
        _endsLastPoll = _endsRecorded;
    }

    /// <summary>
    /// Records that this frame has been looked at and holds nothing worth reading, without touching
    /// what the region is showing.
    /// </summary>
    /// <remarks>
    /// For the poll where <see cref="RealtimeGate"/> answered the question on its own. Nothing else
    /// records it: the words on screen have not changed, so <see cref="MarkRendered"/> would be a
    /// lie about the reading — and yet leaving the frame unrecorded means every later poll compares
    /// the region against a print of a frame two changes ago and asks the gate again, at every poll,
    /// for as long as the picture holds still. That is the leak that makes a more sensitive
    /// comparison expensive, so the two go together.
    ///
    /// A rescan looks for other boxes. It cannot confirm an ending growing on a line we already
    /// know, so keep comparing the ending with the last actual reading.
    ///
    /// Deliberately not recorded as recognised: this frame was looked at by a detection at a third
    /// of the size, which is not the same claim, and the idle scan in <see cref="IdleScan"/> exists
    /// to come back and read it properly.
    /// </remarks>
    public void MarkScanned(Func<IReadOnlyList<Rectangle>?, FrameFingerprint> capture)
    {
        _renderedFull = capture(null);
        _rendered = IsWatchingText ? capture(_watchBands) : _renderedFull;
        _pending = _rendered;
        _unsettledPolls = 0;
        _pollsSinceFullScan = 0;
        ClearFailure();
    }

    /// <summary>
    /// One score for a whole reading, weighted by how much text each line contributes.
    /// </summary>
    private static double WeightedConfidence(IReadOnlyList<RenderedLine> lines)
    {
        double weighted = 0;
        double weight = 0;

        foreach (var line in lines)
        {
            var characters = Math.Max(1, line.Text.Trim().Length);
            weighted += line.Confidence * characters;
            weight += characters;
        }

        return weight > 0 ? weighted / weight : 0;
    }

    /// <summary>
    /// Splits a whole reading back into lines scored alike, for callers that only have the joined
    /// text — the empty pass, which has no lines at all, and the tests.
    /// </summary>
    private static IReadOnlyList<RenderedLine> ToLines(string sourceText, double confidence) =>
        sourceText.Length == 0
            ? NoLines
            : [.. sourceText.Split('\n').Select(line => new RenderedLine(line, confidence))];

    /// <summary>
    /// Forgets what the region is known to show, so the next poll reads it again.
    /// </summary>
    /// <remarks>
    /// For a pass that was recorded as rendered but never reached the screen — a translation that
    /// failed or was dropped. Nothing else would retry it: the pixels have not changed, so every
    /// later poll would compare the region against a record of the very frame it is looking at and
    /// conclude, correctly and uselessly, that nothing has happened. The watched strips are kept:
    /// where the text is has not stopped being true just because translating it did not work.
    /// </remarks>
    public void Invalidate()
    {
        Dialogue.Reset();
        _rendered = null;
        _renderedFull = null;
        _recognised = null;
        _pending = null;
        _unsettledPolls = 0;
        RenderedLines = NoLines;
        LastRead = NoBlocks;
        _keepLabelGrids = false;
        _previousLabels = null;
        ReadingAgain = false;
        // A demanded read (e.g. a page turn) bypasses Examine. Its previous
        // confirmation must not substitute the just-cleared LastRead for OCR.
        SamePictureAsRead = false;
        RenderedText = "";
        RenderedConfidence = 0;
    }

    /// <summary>
    /// Grows each recognised line into the strip to watch. The padding across the writing is the
    /// generous one: the change most likely to be missed is a second line arriving directly beside
    /// the first — a dialogue box filling in, a subtitle going from one line to two — and covering
    /// the gap either side means that shows up immediately instead of waiting for the next full
    /// rescan.
    /// </summary>
    /// <remarks>
    /// Which axis that is turns with the text. In vertical writing a line is a column and the next
    /// one arrives to its left, so the generous figure moves to X and the tight one to Y. Applying
    /// the horizontal arrangement to a column would instead pay 0.75 of the column's whole LENGTH
    /// above and below it — over a 300px column, a band several times the area of the text in it —
    /// and the fingerprint that decides whether anything changed is an average over the band: the
    /// more untouched picture it covers, the smaller a real change looks against it. That dilution
    /// is what stops a changed line being noticed at all.
    /// </remarks>
    private IReadOnlyList<Rectangle> BuildBands(IReadOnlyList<Rectangle> textBounds)
    {
        var vertical = Orientation == RealtimeTextOrientation.Vertical;
        var bands = new List<Rectangle>(textBounds.Count);
        foreach (var bounds in textBounds)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) continue;

            int across = Math.Max(
                4, (int)Math.Round((vertical ? bounds.Width : bounds.Height) * 0.75));
            int padX = vertical ? across : 6;
            int padY = vertical ? 6 : across;
            bands.Add(Rectangle.FromLTRB(
                bounds.Left - padX, bounds.Top - padY, bounds.Right + padX, bounds.Bottom + padY));
        }

        // Every recognised line was degenerate — treat that as having found nothing to watch.
        return bands.Count > 0 ? bands : NoBands;
    }

    /// <summary>
    /// How far the sentence-end zones reach, in line heights (column widths, written down the page).
    /// </summary>
    /// <remarks>
    /// Three along: the last one to three characters of a sentence, which is what a read taken while
    /// it was being typed out loses (measured on the typing stage: 1–3 characters in all but a
    /// handful of the endings lost). Across, the zone after a line is the line itself; the zone for
    /// an ending that wrapped is one and a half lines deep, because the next line's glyphs sit a
    /// line pitch down — 49px for 34px text on the stage — and a lone 。 wrapped onto it lies in the
    /// lower half of that line, which a zone one line deep did not reach (no cell moved at all).
    /// </remarks>
    private const double EndZoneLength = 3;

    /// <inheritdoc cref="EndZoneLength"/>
    private const double WrapZoneDepth = 1.5;

    /// <summary>
    /// The small zones where a line that was read too early would carry on: just past the end of
    /// each block's last line, and at the start of the line after it.
    /// </summary>
    /// <remarks>
    /// <para>The strips (<see cref="BuildBands"/>) reach only a few pixels past the end of a line,
    /// and a whole-region print shares one full stop across a grid of hundreds of cells — measured
    /// on the typing stage, 。, 」 and ！ added to a finished line moved no cell of the whole region
    /// past the tolerance, so neither the rescan nor the idle scan ever came back for them. These
    /// zones are compared cell by cell instead (<see cref="FrameFingerprint.DiffersInAnyCell"/>).</para>
    ///
    /// <para>Written across, the last line is the lowest one and it carries on to its right, or
    /// wraps to below the block's left edge. Written down the page, the last column is the leftmost;
    /// it carries on below itself, or wraps to the top of the column to its left. Anything outside
    /// <paramref name="frame"/> is cut off, and a zone with nothing left is not watched.</para>
    /// </remarks>
    /// <param name="blocks">The blocks as read, in region coordinates.</param>
    /// <param name="frame">The region's size.</param>
    public static IReadOnlyList<Rectangle> BuildEndZones(
        IReadOnlyList<OcrTextBlock> blocks, Size frame, RealtimeTextOrientation orientation)
    {
        var bounds = new Rectangle(Point.Empty, frame);
        var zones = new List<Rectangle>(blocks.Count * 2);
        foreach (var block in blocks)
        {
            var lines = block.Lines.Where(r => r.Width > 0 && r.Height > 0).ToList();
            var box = block.Bounds;
            // A block that came without its lines is one line: itself.
            if (lines.Count == 0)
            {
                if (box.Width <= 0 || box.Height <= 0) continue;
                lines.Add(box);
            }

            if (orientation == RealtimeTextOrientation.Vertical && !block.RunsAcross)
            {
                var last = lines.MinBy(r => r.Left);
                var width = last.Width;
                Add(last.Left, last.Bottom, width, width * EndZoneLength);
                Add(last.Left - width * WrapZoneDepth, box.Top, width * WrapZoneDepth, width * EndZoneLength);
            }
            else
            {
                var last = lines.MaxBy(r => r.Bottom);
                var height = last.Height;
                Add(last.Right, last.Top, height * EndZoneLength, height);
                Add(box.Left, last.Bottom, height * EndZoneLength, height * WrapZoneDepth);
            }
        }

        return zones.Count > 0 ? zones : NoBands;

        void Add(double x, double y, double width, double height)
        {
            var zone = Rectangle.Intersect(bounds, Rectangle.FromLTRB(
                (int)Math.Floor(x), (int)Math.Floor(y),
                (int)Math.Ceiling(x + width), (int)Math.Ceiling(y + height)));
            if (zone.Width > 0 && zone.Height > 0) zones.Add(zone);
        }
    }
}
