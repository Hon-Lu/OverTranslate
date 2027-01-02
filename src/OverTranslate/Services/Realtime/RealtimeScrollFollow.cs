using System.Diagnostics;
using System.Drawing;
using NLog;

namespace OverTranslate.Services.Realtime;

/// <summary>What the picture as a whole is doing, as far as reading it is concerned.</summary>
internal enum ScrollPace
{
    /// <summary>Not being scrolled, or slowly enough to be read as it goes.</summary>
    Readable,

    /// <summary>
    /// Most of it is moving, or has only just stopped: a reading begun now would be of a frame
    /// that is gone before the reading is finished.
    /// </summary>
    Scrolling,
}

/// <summary>
/// Keeps one region's translations on the text they translate while that text is being moved —
/// a page scrolled, a chat pushed up by a new line — and off the screen while it cannot.
/// </summary>
/// <remarks>
/// <para>A translation is drawn where its text was read. Reading takes a few hundred milliseconds
/// and translating as long again, so when the text moves, the only thing that used to put the
/// translation right was the next reading — and until it arrived the translation sat where the
/// text had been, over whatever had come to be there instead. Over a page being scrolled that is
/// every moment of the scroll: the overlays trail the page and drag across the artwork (#390).</para>
///
/// <para>Moving is the one change that needs no reading to follow. <see cref="ScrollPrint"/> says
/// the picture moved and by how much, at every poll and for next to nothing, and
/// <see cref="TextAnchor"/> says of each translation whether its own text went with it. A
/// translation whose text moved is drawn where the text now is. One whose text goes on moving,
/// faster than it could be read on the way, is taken off the screen, carried along while the text
/// keeps moving, and drawn again where the text has come to rest — or dropped, if it has left the
/// block or been lost sight of, for the next reading to bring back.</para>
///
/// <para>One line changing or disappearing is left for recognition to decide. When a page turns
/// without scrolling, the disappearance of text across the page on a settled picture can retire
/// the old translations while the new page is still being read.</para>
///
/// <para>Passes are followed from the moment they are read, not from when they are drawn: the
/// translation of a line read just before a scroll arrives during it, and has to be told where
/// that line is by then.</para>
/// </remarks>
internal sealed class RealtimeScrollFollow
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// How long the picture has to have been unchanged before text that was moving is taken to
    /// have stopped.
    /// </summary>
    /// <remarks>
    /// Longer than the capture backend's limit on reading frames back (60ms), because two looks
    /// closer together than that are handed the same frame — which would read as a scroll having
    /// stopped in the middle of it, and draw every translation for a moment at a place the page is
    /// only passing through. The margin over that limit is for a frame that comes late.
    /// </remarks>
    internal static readonly TimeSpan RestAfter = TimeSpan.FromMilliseconds(100);

    // The share of a text's edges that have to be found for it to be there.
    private const double Present = 0.75;

    // The share below which it is plainly not there. Measured: text that has gone leaves under
    // 0.1, and a caption standing over a picture that moves behind it keeps over 0.7.
    private const double Absent = 0.4;

    // How much better the text has to be found at the new place than at the old one. Lines of
    // text look alike, and a scroll of one line pitch leaves the next line where this one was.
    private const double ClearlyBetter = 0.1;

    /// <summary>
    /// How far text may move in one poll interval, as a share of its line's thickness, and still
    /// be followed on the screen rather than hidden.
    /// </summary>
    /// <remarks>
    /// A translation is drawn where its text was at the last poll, so it trails by about what the
    /// text covers in one. At a third of a line it still sits on its text and can be read as it
    /// goes — credits rolling, a page crept along. Past that it is on the next line's text as
    /// often as its own, which is the thing this exists to stop.
    /// </remarks>
    private const double FollowedStep = 0.35;

    // The least of a poll interval a move is taken to have happened in: the 60ms the capture
    // backends keep between the frames they read back, out of the 150ms between polls.
    private const double ShortestStep = 0.4;

    // How close to the edge of the frame counts as touching it.
    private const int EdgeMargin = 3;

    // How many passes may be waiting on their translation and still be followed. More than the
    // session lets be in flight at once; past it something is stuck, not slow.
    private const int MaxWaiting = 8;

    private readonly object _sync = new();
    private readonly RealtimePublishOrder _order = new();
    private readonly int _region;
    private readonly Action<IReadOnlyList<TranslatedBlock>, int> _draw;
    private readonly List<Pass> _waiting = [];

    private Pass? _shown;

    // A pass whose translation has arrived while its text is still being looked for. What is on
    // the screen stays there until it is found, rather than going blank for the poll in between.
    private Pass? _arriving;

    // Whether the last frame that differed from the one before it carried text with it, or was
    // most of a picture going past with nothing in it standing still.
    private bool _scrolling;
    private readonly FixedStrokes _strokes = new();
    private readonly ScrollPrint.History _prints = new();
    private IReadOnlyList<ScrollShift> _lastShifts = [];
    private long _observedAt;
    private long _changedAt;

    // A reading belongs to the picture it started on, even when OCR finishes a page later.
    private long _picture;
    private long _pageStart;
    private bool _checkPage;
    private bool _readNewPage;

    // How far the picture has moved in all, so a reading can be told how far it moved meanwhile.
    private int _travelX;
    private int _travelY;

    // Set when a translation was moved or dropped here: what the reading remembers of where its
    // lines are is no longer where they are.
    private bool _readAfresh;

    // 滾動時隱藏譯文 — see HideWhileMoving.
    private bool _hideWhileMoving;

    /// <param name="draw">
    /// Puts lines on the screen, with the cache generation they were translated under. Called
    /// while this is locked, so what reaches the screen is in the order it was decided.
    /// </param>
    /// <param name="hideWhileMoving">See <see cref="HideWhileMoving"/>.</param>
    public RealtimeScrollFollow(int region, Action<IReadOnlyList<TranslatedBlock>, int> draw, bool hideWhileMoving = true)
    {
        _region = region;
        _draw = draw;
        _hideWhileMoving = hideWhileMoving;
    }

    /// <summary>
    /// 滾動時隱藏譯文: whether a translation whose text moves too fast to be followed on the way is
    /// taken off the screen until it stops (true, every preset), or drawn where its text is at every
    /// frame regardless, trailing it by up to a frame (false).
    /// </summary>
    /// <remarks>
    /// Only what is drawn: the text is followed, dropped once it leaves the block or is lost, put
    /// where it came to rest, and the picture is not read while it moves, either way. Changed under
    /// a running loop when the mode is tuned, and what is on the screen is redrawn at once.
    /// </remarks>
    public bool HideWhileMoving
    {
        get
        {
            lock (_sync) return _hideWhileMoving;
        }
        set
        {
            lock (_sync)
            {
                if (_hideWhileMoving == value) return;
                _hideWhileMoving = value;
                // A translation that waited for its text to stop can be shown where the text is now.
                Arrive();
                Draw();
            }
        }
    }

    // Kept off the screen: moving, while moving text is hidden.
    private bool Hidden(Followed text) => text.Moving && _hideWhileMoving;

    private sealed class Pass(long number, Followed[] texts, long picture)
    {
        public long Number { get; } = number;
        public long Picture { get; } = picture;
        public Followed[] Texts { get; } = texts;
        public CancellationTokenSource? Reader { get; init; }
        public IReadOnlyList<TranslatedBlock>? Lines { get; set; }
        public int Generation { get; set; }
    }

    private sealed class Followed(Rectangle bounds, TextAnchor anchor, double thickness)
    {
        public Rectangle Bounds { get; } = bounds;
        public TextAnchor Anchor { get; } = anchor;
        public double Thickness { get; } = thickness;
        public double? Presence { get; set; }
        public int Dx { get; set; }
        public int Dy { get; set; }

        /// <summary>Off the screen until its text stops.</summary>
        public bool Moving { get; set; }

        /// <summary>Whether it moved in the last frame that differed from the one before.</summary>
        public bool Pushed { get; set; }

        // The displacement estimated during OCR has not yet been seen on the text itself.
        public bool Estimated { get; set; }

        /// <summary>Out of the block, or lost: not drawn again until it is read again.</summary>
        public bool Gone { get; set; }

        /// <summary>
        /// Where else it may be, as an offset, when where it is has only been worked out: text read
        /// while the picture moved is taken to have moved with it, and may be a caption that did not.
        /// </summary>
        public Point? Otherwise { get; set; }

        /// <summary>Read from a moving picture while touching the edge of the frame.</summary>
        public bool CutOff { get; set; }

        public Rectangle Now => new(Bounds.X + Dx, Bounds.Y + Dy, Bounds.Width, Bounds.Height);
    }

    /// <summary>
    /// The last observation confirmed the same picture for <see cref="RestAfter"/>. A redraw can
    /// use that confirmation without waiting for the next poll to establish it again.
    /// </summary>
    public bool PictureAtRest { get; private set; }

    /// <summary>
    /// Looks at this poll's frame: moves, hides or brings back whatever is being followed, and
    /// says whether the picture is being scrolled too fast to be worth reading.
    /// </summary>
    /// <param name="now">A <see cref="Stopwatch"/> timestamp for when the frame was taken.</param>
    /// <param name="lookForCaptions">Look for new stationary text during a pan in a subtitle region.</param>
    public ScrollPace Observe(Bitmap frame, long now, bool lookForCaptions = false)
    {
        using var pixels = FramePixels.Lock(frame);
        lock (_sync)
        {
            PictureAtRest = false;
            var before = _prints.Latest;
            var print = _prints.Capture(pixels);
            if (before is null || before.Width != print.Width || before.Height != print.Height)
            {
                _picture++;
                _checkPage = false;
                _strokes.Reset();
                _lastShifts = [];
                _observedAt = _changedAt = now;
                return ScrollPace.Readable;
            }

            if (print.SameAs(before))
            {
                // Possibly the very frame the last poll was handed — see RestAfter. Nothing is read
                // either until that is known: a reading would hold up the poll that finds out.
                if (Stopwatch.GetElapsedTime(_changedAt, now) < RestAfter)
                    return _scrolling || AnyMoving() ? ScrollPace.Scrolling : ScrollPace.Readable;

                _strokes.Reset();
                _lastShifts = [];
                _observedAt = now;
                _scrolling = false;
                PictureAtRest = true;
                if (_checkPage)
                {
                    _checkPage = false;
                    CheckPage(pixels);
                }
                var settled = Settle(pixels);
                if (Arrive() || settled) Draw();
                return ScrollPace.Readable;
            }

            var elapsed = Stopwatch.GetElapsedTime(_observedAt, now);
            _picture++;
            _observedAt = _changedAt = now;
            _lastShifts = _prints.FindShifts(before, print);
            _checkPage = _lastShifts.Count == 0 && !_scrolling && !AnyMoving();
            if (_lastShifts.Count > 0)
            {
                _travelX += _lastShifts[0].Dx;
                _travelY += _lastShifts[0].Dy;
            }

            // How many poll intervals the picture had to move in: a poll that waited on a reading
            // sees several intervals' worth of movement, and that is not the text going faster —
            // and a frame looked at as it arrives sees part of one, which is not it going slower.
            // Not less than the frames can be apart, though: two looks closer than that are a look
            // that came late, not text that covered the distance in the time between them.
            var polls = Math.Max(ShortestStep, elapsed / RealtimeRegionState.PollInterval);
            bool redraw = false, carried = false;
            int hidden = 0, followed = 0, lost = 0;
            foreach (var pass in Passes())
            foreach (var text in pass.Texts)
            {
                if (text.Gone) continue;
                var shown = ReferenceEquals(pass, _shown);
                var (wasMoving, wasAtX, wasAtY) = (text.Moving, text.Dx, text.Dy);

                var estimated = text.Estimated;
                Follow(text, pixels, before, print, polls);

                // Disproving a prediction is not a scroll. A caption was read where it still
                // stands. Reading it again would make the same prediction on every moving frame.
                var shifted = text.Dx != wasAtX || text.Dy != wasAtY;
                var restored = estimated && !text.Moving && text.Dx == 0 && text.Dy == 0;
                var moved = text.Gone || (shifted && !restored);
                carried |= moved;
                _readAfresh |= moved;
                if (!shown) continue;
                if (text.Gone) lost++;
                else if (Hidden(text) && !wasMoving) hidden++;
                else if (!Hidden(text) && shifted) followed++;
                // Kept on the screen while moving, a text is redrawn wherever it moved to; hidden,
                // only as it goes or comes back, or moves while standing.
                redraw |= text.Gone || (_hideWhileMoving
                    ? text.Moving != wasMoving || (!text.Moving && shifted)
                    : shifted);
            }

            if (redraw)
                Log.Debug(
                    "Realtime region {Region} moved by {Shifts}: {Hidden} hidden, {Followed} followed, {Lost} dropped",
                    _region, Describe(_lastShifts), hidden, followed, lost);
            if (Arrive() || redraw) Draw();

            // Not read while text is on the move, however slowly: it is kept where it belongs from
            // the pixels, and a reading of it would be of where it no longer is. Nor while most of
            // the picture is going past with no text standing still in it — a page being scrolled
            // through, where a reading would be of lines cut off at the edge they are crossing. A
            // picture that moves behind text which does not is read as it always was.
            _scrolling = carried ||
                (_lastShifts.Count > 0 && _lastShifts[0].Share >= 0.5 && !AnyStanding());

            // A camera pan can keep almost all the scenery moving in step. When
            // the caption changes there is no longer a known text standing still
            // to distinguish it from a page. Look for new strokes at rest before
            // holding off the next reading, never while following moving text.
            if (lookForCaptions && _scrolling && !carried && !AnyMoving())
                _scrolling = !_strokes.Observe(pixels, _lastShifts[0]);
            else
                _strokes.Reset();
            return _scrolling || AnyMoving() ? ScrollPace.Scrolling : ScrollPace.Readable;
        }
    }

    private bool AnyMoving() => Passes().Any(pass => pass.Texts.Any(text => text.Moving && !text.Gone));

    private bool AnyStanding() => Passes().Any(pass => pass.Texts.Any(text => !text.Moving && !text.Gone));

    // Check once after a non-scrolling change has held for RestAfter. A page can turn while
    // the first translation is still pending, so its anchors count even before it is drawn.
    private void CheckPage(FramePixels pixels)
    {
        // Passes are in reading order. The user may already have turned back to
        // what is shown, or moved a cursor since the new page was read.
        long lost = -1, keepFrom = _picture;
        bool clear = false;
        foreach (var pass in Passes())
        {
            if (pass.Picture >= _picture) continue;
            if (PageMissing(pass, pixels))
            {
                lost = pass.Picture;
                keepFrom = _picture;
                clear |= ReferenceEquals(pass, _shown);
            }
            else if (lost >= 0 && pass.Picture > lost && keepFrom == _picture &&
                     pass.Texts.Any(t => !t.Gone && t.Anchor.PresenceAt(pixels, t.Dx, t.Dy) >= Present))
                keepFrom = pass.Picture;
        }
        if (lost < 0) return;

        _pageStart = keepFrom;
        foreach (var pass in _waiting)
            if (pass.Picture < _pageStart) _ = pass.Reader?.CancelAsync();
        _waiting.RemoveAll(pass => pass.Picture < _pageStart);
        if (_arriving?.Picture < _pageStart) _arriving = null;
        if (clear && _shown is { } shown)
        {
            _shown = null;
            _draw([], shown.Generation);
        }
        _readNewPage = _waiting.Count == 0 && _arriving is null;
    }

    // Between observations, use the edges Follow already checked. Unknown
    // positions can defer a reply, but only a settled frame can discard it.
    private bool PageMissing(Pass pass, FramePixels? pixels = null)
    {
        if (pass.Picture >= _picture || pass.Texts.Length < 2 || _prints.Latest is not { } print) return false;
        // Require a gap of a fifth of the frame between two lost texts, well beyond
        // adjacent rows of one caption. A weak anchor casts no vote either way, and
        // even one line still in place leaves the decision to recognition.
        int minRight = print.Width, maxLeft = 0, minBottom = print.Height, maxTop = 0;
        foreach (var text in pass.Texts)
        {
            if (text.Gone || !text.Anchor.CanJudge) continue;
            var presence = pixels is null ? text.Presence : text.Anchor.PresenceAt(pixels, text.Dx, text.Dy);
            if (presence >= Absent) return false;
            if (presence is null && pixels is not null) continue;
            var box = text.Now;
            minRight = Math.Min(minRight, box.Right);
            maxLeft = Math.Max(maxLeft, box.Left);
            minBottom = Math.Min(minBottom, box.Bottom);
            maxTop = Math.Max(maxTop, box.Top);
        }
        return maxTop - minBottom > print.Height / 5 || maxLeft - minRight > print.Width / 5;
    }

    // A still page may produce no more frames. Wake once at the end of the
    // existing rest interval, even if a poll fell partway through it.
    public TimeSpan? PageCheckIn(long now)
    {
        lock (_sync)
        {
            if (!_checkPage || !Passes().Any(pass => PageMissing(pass))) return null;
            var left = RestAfter - Stopwatch.GetElapsedTime(_changedAt, now);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    public bool PageReadDue
    {
        get { lock (_sync) return _readNewPage; }
    }

    /// <summary>Read the settled page now unless a translation of it is already on its way.</summary>
    public bool TakePageTurn()
    {
        lock (_sync)
        {
            var read = _readNewPage;
            _readNewPage = false;
            return read;
        }
    }

    // Puts the pass that was waiting for its text to be found in place of what is shown, once
    // every text in it has been found or given up. Says whether it did.
    private bool Arrive()
    {
        if (_arriving is not { } arriving || (_checkPage && PageMissing(arriving)) ||
            arriving.Texts.Any(text => Hidden(text) && !text.Gone)) return false;
        (_shown, _arriving) = (arriving, null);
        return true;
    }

    /// <summary>
    /// Whether translations were moved or dropped since this was last asked, so that the region
    /// should be read as if for the first time rather than against where its lines used to be.
    /// </summary>
    public bool TakeReadAfresh()
    {
        lock (_sync)
        {
            var afresh = _readAfresh;
            _readAfresh = false;
            return afresh;
        }
    }

    /// <summary>Where the picture had got to when a reading began — see <see cref="Track"/>.</summary>
    internal readonly record struct ReadStart(int TravelX, int TravelY, bool Moving, long Picture);

    /// <summary>Marks the frame a reading is about to be made from.</summary>
    public ReadStart BeginRead()
    {
        lock (_sync) return new ReadStart(_travelX, _travelY, _lastShifts.Count > 0, _picture);
    }

    public bool OnPreviousPage(ReadStart start)
    {
        lock (_sync) return start.Picture < _pageStart;
    }

    public long NextPass() => _order.NextPass();

    // One followed text against this poll's frame.
    private void Follow(Followed text, FramePixels pixels, ScrollPrint before, ScrollPrint print, double polls)
    {
        var here = text.Anchor.PresenceAt(pixels, text.Dx, text.Dy);
        text.Presence = here;

        foreach (var shift in _lastShifts)
        {
            var there = text.Anchor.PresenceAt(pixels, text.Dx + shift.Dx, text.Dy + shift.Dy);
            var moved = there is { } found
                ? found >= Present && found > (here ?? 0) + ClearlyBetter
                // Nothing to recognise it by, or its new place is out of frame: the picture it
                // sits in is the only witness left.
                : !(here >= Present) &&
                  (text.Anchor.CanJudge ? before.CarriedBy(shift, text.Now) : ScrollPrint.Moved(before, print, text.Now, shift));
            if (!moved) continue;

            text.Estimated = false;
            text.Dx += shift.Dx;
            text.Dy += shift.Dy;
            if (!Inside(text.Now, print))
            {
                text.Gone = true;
                return;
            }

            // Hidden once it is moving too fast to be read on the way — and was already moving a
            // frame ago. The first move is followed whatever its size: a chat pushed up by a new
            // line has moved once and stopped, and taking its translations away for the frame it
            // takes to find that out would make every new line a blink. A page being scrolled is
            // still moving at the next frame, and that is when they go. Once hidden it stays
            // hidden until it stops, however slowly it finishes.
            text.Moving |= text.Pushed && shift.Distance / polls > FollowedStep * text.Thickness;
            text.Pushed = true;
            return;
        }

        text.Pushed = false;

        // It was moving and did not move with the picture this time. Either it has stopped, or
        // the picture moved in a way that could not be followed and there is no saying where it is.
        if (text.Moving)
        {
            Stop(text, pixels, here);
            return;
        }

        // On the screen, and its text is neither where it was nor where the picture under it
        // went: followed a pixel short at the frame before — a move of one pixel can be found as
        // well at either end — or redrawn by the page as it moved. Measured in a browser, one run
        // in thirteen: a translation at the edge of the block stayed where it was through a whole
        // scroll and for 0.4s after it. There is no place left to draw it, so the next reading
        // puts it back. Only when it is plainly not there: a caption that stays put over a page
        // scrolling behind it loses some of its edges to what passes under them, and is left alone.
        if (here < Absent && _lastShifts.Count > 0 && before.CarriedBy(_lastShifts[0], text.Now))
            text.Gone = true;
    }

    // A text that was moving is taken to have arrived: kept if it is where it was followed to, or
    // where it may have stayed all along, and dropped if it is in neither place.
    private void Stop(Followed text, FramePixels pixels, double? here)
    {
        var estimated = text.Estimated;
        text.Estimated = false;
        text.Moving = false;

        // Read off a picture that was moving, at the edge it was crossing: only part of the text
        // was in view, and what was read is that part. The next reading has the whole of it.
        if (text.CutOff)
        {
            text.Gone = true;
            _readAfresh = true;
            return;
        }

        if (here is null or >= Present)
        {
            text.Otherwise = null;
            return;
        }

        if (text.Otherwise is { } other && text.Anchor.PresenceAt(pixels, other.X, other.Y) >= Present)
            (text.Dx, text.Dy, text.Otherwise) = (other.X, other.Y, null);
        else
            text.Gone = true;
        if (!estimated || text.Gone) _readAfresh = true;
    }

    // The picture has stopped changing: what was moving has arrived, if it is where it should be.
    private bool Settle(FramePixels pixels)
    {
        var redraw = false;
        foreach (var pass in Passes())
        foreach (var text in pass.Texts)
        {
            text.Pushed = false;
            if (!text.Moving || text.Gone) continue;
            Stop(text, pixels, text.Anchor.PresenceAt(pixels, text.Dx, text.Dy));
            redraw |= ReferenceEquals(pass, _shown);
        }
        if (redraw) Log.Debug("Realtime region {Region} came to rest; translations drawn where their text is", _region);
        return redraw;
    }

    /// <summary>
    /// Starts following the text a pass has just read, in the frame it was read from, so that its
    /// translation can be drawn where the text is by the time it arrives.
    /// </summary>
    /// <param name="start">What <see cref="BeginRead"/> gave when that frame was taken.</param>
    public bool Track(long pass, IReadOnlyList<OcrTextBlock> blocks, Bitmap frame, ReadStart start) =>
        Track(pass, blocks, frame, start, out _);

    public bool Track(long pass, IReadOnlyList<OcrTextBlock> blocks, Bitmap frame, ReadStart start,
        out CancellationToken page)
    {
        page = default;
        using var pixels = FramePixels.Lock(frame);
        var texts = new Followed[blocks.Count];
        for (var i = 0; i < texts.Length; i++)
        {
            var bounds = Rectangle.Round(new RectangleF(
                (float)blocks[i].Bounds.X, (float)blocks[i].Bounds.Y,
                (float)blocks[i].Bounds.Width, (float)blocks[i].Bounds.Height));
            var thickness = blocks[i].Lines.Min(line => Math.Min(line.Width, line.Height));
            texts[i] = new Followed(bounds, TextAnchor.Capture(pixels, bounds), thickness);
        }

        lock (_sync)
        {
            if (start.Picture < _pageStart) return false;
            // Read from a frame the picture was moving in, or one it has moved on from since: the
            // text is taken to have gone with the picture, and its translation stays off the screen
            // until the picture stops and the text is found — there, or where it was read.
            int dx = _travelX - start.TravelX, dy = _travelY - start.TravelY;
            if (start.Moving || dx != 0 || dy != 0)
                foreach (var text in texts)
                {
                    (text.Dx, text.Dy, text.Moving, text.Otherwise) = (dx, dy, true, new Point(0, 0));
                    text.Estimated = true;
                    text.CutOff = start.Moving && !Rectangle.Inflate(text.Bounds, EdgeMargin, EdgeMargin)
                        .Equals(Rectangle.Intersect(
                            Rectangle.Inflate(text.Bounds, EdgeMargin, EdgeMargin), new Rectangle(0, 0, frame.Width, frame.Height)));
                }

            // On the initial read the page may have turned and settled before any
            // anchors were available to check. Let the next observation judge them.
            else if (start.Picture < _picture) _checkPage = true;

            var reader = new CancellationTokenSource();
            page = reader.Token;
            _waiting.Add(new Pass(pass, texts, start.Picture) { Reader = reader });
            _readNewPage = false;
            if (_waiting.Count > MaxWaiting)
            {
                _ = _waiting[0].Reader?.CancelAsync();
                _waiting.RemoveAt(0);
            }
            return true;
        }
    }

    // A failed or busy request will not publish. Its anchors must not count
    // as an incoming translation when deciding whether a new page needs OCR.
    public void Finished(long pass)
    {
        lock (_sync) _waiting.RemoveAll(waiting => waiting.Number == pass);
    }

    /// <summary>
    /// A pass's translated lines, to be drawn where their text now is: at once, when the text has
    /// not moved since it was read, which is nearly always.
    /// </summary>
    public bool Publish(long pass, IReadOnlyList<TranslatedBlock> lines, int generation)
    {
        lock (_sync)
        {
            var tracked = _waiting.Find(waiting => waiting.Number == pass);
            // A page turn discarded this translation while the provider was answering.
            // Claim and draw under the same lock so an older reply cannot race a clear.
            if ((lines.Count != 0 && tracked is null) || !_order.TryClaim(pass)) return false;
            // A cache hit or an explicit clear can overtake a provider before
            // the page settles. Older passes can no longer draw, even if it
            // turns out that only a single line changed.
            foreach (var waiting in _waiting)
                if (waiting.Number < pass) _ = waiting.Reader?.CancelAsync();
            _waiting.RemoveAll(waiting => waiting.Number <= pass);

            // A pass that was never followed — the empty one that clears a region — is drawn as it is.
            var arrived = tracked is not null && tracked.Texts.Length == lines.Count ? tracked : new Pass(pass, [], _picture);
            arrived.Lines = lines;
            arrived.Generation = generation;

            // A reply can arrive on the very first frame of a turn. Leave the
            // screen alone until the old text returns or the new page settles.
            bool checkFirst = _checkPage && PageMissing(arrived);
            if (checkFirst || (_shown is not null && arrived.Texts.Any(text => Hidden(text) && !text.Gone)))
            {
                _arriving = arrived;
                return true;
            }

            (_shown, _arriving) = (arrived, null);
            Draw();
            return true;
        }
    }

    private IEnumerable<Pass> Passes()
    {
        if (_shown is { } shown) yield return shown;
        if (_arriving is { } arriving) yield return arriving;
        foreach (var waiting in _waiting) yield return waiting;
    }

    private void Draw()
    {
        if (_shown is not { Lines: { } lines } shown) return;

        var drawn = new List<TranslatedBlock>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            if (i >= shown.Texts.Length)
            {
                drawn.Add(lines[i]);
                continue;
            }

            var text = shown.Texts[i];
            if (text.Gone || Hidden(text)) continue;
            drawn.Add(text.Dx == 0 && text.Dy == 0 && !text.Pushed
                ? lines[i] : MovedBy(lines[i], text.Dx, text.Dy, text.Pushed));
        }
        _draw(drawn, shown.Generation);
    }

    private static TranslatedBlock MovedBy(TranslatedBlock line, int dx, int dy, bool pushed)
    {
        System.Windows.Rect Move(System.Windows.Rect bounds)
        {
            bounds.Offset(dx, dy);
            return bounds;
        }

        return line with
        {
            Bounds = Move(line.Bounds),
            FollowedMotion = pushed,
            DetectedRow = line.DetectedRow is { } detected ? Move(detected) : null,
            SourceLineBounds = line.SourceLineBounds?.Select(Move).ToArray(),
            Tilt = line.Tilt?.Offset(dx, dy),
        };
    }

    private static bool Inside(Rectangle box, ScrollPrint frame) =>
        box.Left >= 0 && box.Top >= 0 && box.Right <= frame.Width && box.Bottom <= frame.Height;

    private static string Describe(IReadOnlyList<ScrollShift> shifts) =>
        shifts.Count == 0 ? "nothing" : string.Join(", ", shifts.Select(shift => $"({shift.Dx},{shift.Dy}) {shift.Share:0%}"));
}
