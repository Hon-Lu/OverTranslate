using System.Windows;

namespace OverTranslate.Services.Realtime;

/// <summary>
/// Temporal evidence across passes. Both modes follow unchanged words to where they now are and
/// confirm a short ending or a change inside a group of short rows. Only dialogue also settles
/// every change with one more read.
/// </summary>
internal sealed class DialogueReadingTracker(bool confirmShortRows = true)
{
    // An ending only needs the block's position. An edit also needs the same source rows.
    private readonly record struct Pending(string Text, Rect Bounds, IReadOnlyList<Rect>? Rows);
    private Dictionary<(int Index, string Text), Pending> _pending = new();
    private OcrTextBlock[] _placed = [];
    private readonly record struct Placement(Rect Bounds, bool DetectionOnly = false);
    private Dictionary<(int Index, string Text), Placement> _pendingPlacement = new();
    private bool _settleRead;
    private int _confirmationReads;
    private bool _confirmationInFlight;
    internal const int MaxConfirmationReads = 3;
    public bool NeedsConfirmation => _confirmationReads < MaxConfirmationReads &&
        (_settleRead || _pending.Count > 0 || _pendingPlacement.Count > 0);

    /// <summary>
    /// Whether a moved or resized box is waiting for a second reading.
    /// </summary>
    public bool HasPendingPlacement => _pendingPlacement.Count > 0;

    public bool TryTakeConfirmation()
    {
        if (!NeedsConfirmation) return false;
        _confirmationReads++;
        _confirmationInFlight = true;
        return true;
    }

    public void RecognitionUnavailable()
    {
        if (_confirmationInFlight) _confirmationReads--;
        _confirmationInFlight = false;
    }

    // New pixel evidence can earn another bounded confirmation window. Rejected OCR wording
    // alone cannot reset the budget, otherwise alternating false tails would renew it forever.
    public void ObservePixelChange()
    {
        if (_confirmationReads >= MaxConfirmationReads)
        {
            _pending.Clear();
            _pendingPlacement.Clear();
        }
        _confirmationReads = 0;
    }

    public ReadingMerge Merge(IReadOnlyList<RenderedLine> shown, IReadOnlyList<OcrTextBlock> read)
    {
        _confirmationInFlight = false;
        var result = RealtimeReadingMerge.Merge(shown, read);
        int confirmed = ConfirmText(result, read);
        // One final read even if the last few appearing glyphs were too small to change the
        // frame fingerprint. Once an unchanged reading confirms it, the idle path is free again.
        _settleRead = result.Changed || confirmed > 0;
        if (_settleRead) _confirmationReads = 0;
        bool moved = FollowPlacement(result);
        if (result.Changed || confirmed > 0 || moved)
            _placed = result.Blocks.ToArray();
        ExpireSpentConfirmations();
        return result with { Improved = result.Improved + confirmed, Kept = result.Kept - confirmed, Repositioned = moved };
    }

    /// <summary>
    /// The panel's merge: its own per-line reading policy, plus the same placement following and
    /// the same text confirmation as dialogue. What it does not take is dialogue's settle
    /// read after every change — a panel line with nothing pending costs no extra read.
    /// </summary>
    /// <remarks>
    /// The ending confirmation used to be dialogue's alone, on the theory that a panel line is not
    /// typed out in front of the reader. It is: a panel drawn over a dialogue game's text box is how
    /// this was reported, and measured on a typing-animation stage a panel kept 7 of 16 sentences a
    /// few characters short for as long as they were up — an ending of 1–3 characters is under
    /// <see cref="TextSimilarity.MinGrowthChars"/>, and without a second reading nothing could ever
    /// take it.
    /// </remarks>
    public ReadingMerge MergePanel(IReadOnlyList<RenderedLine> shown, IReadOnlyList<OcrTextBlock> read)
    {
        _confirmationInFlight = false;
        _settleRead = false;
        var result = RealtimeReadingMerge.Merge(shown, read);
        int confirmed = ConfirmText(result, read);
        bool moved = FollowPlacement(result);
        if (result.Changed || confirmed > 0 || moved)
            _placed = result.Blocks.ToArray();
        ExpireSpentConfirmations();
        return result with { Improved = result.Improved + confirmed, Kept = result.Kept - confirmed, Repositioned = moved };
    }

    /// <summary>Whether a longer ending of a shown line is waiting for a second reading.</summary>
    public bool HasPendingEnding => _pending.Count > 0 && _pending.Values.Any(p => p.Rows is null);

    /// <summary>A second OCR result is needed before replacing words within a group.</summary>
    public bool HasPendingShortRowChange => _pending.Count > 0 && _pending.Values.Any(p => p.Rows is not null);

    // A glyph that changed again cannot confirm the preceding reading. An ending that
    // was still being typed, or a pending placement, has its own evidence.
    internal bool ForgetShortRowChanges()
    {
        int before = _pending.Count;
        foreach (var (key, candidate) in _pending)
            if (candidate.Rows is not null) _pending.Remove(key);
        return _pending.Count != before;
    }

    private int ConfirmText(ReadingMerge result, IReadOnlyList<OcrTextBlock> read)
    {
        var pending = new Dictionary<(int Index, string Text), Pending>();
        int confirmed = 0;
        for (int i = 0; i < read.Count; i++)
        {
            var old = result.Lines[i];
            var next = read[i];
            if (TextSimilarity.IsSameWording(old.Text, next.Text) || (next.Confidence ?? 1) < 0.8)
                continue;
            var shown = Compact(old.Text);
            var full = Compact(next.Text);
            if (shown.Length == 0 || full.Length == 0 || shown == full) continue;

            // Preserve the existing exact-prefix rule for a sentence being typed out.
            IReadOnlyList<Rect>? rows = null;
            if (!full.StartsWith(shown, StringComparison.Ordinal))
            {
                if (next.Confidence is not { } score || score + RealtimeReadingMerge.MinConfidenceGain < old.Confidence ||
                    !WatchesShortRows(next) || !IsShortRowChange(shown, full, next.Lines.Count))
                    continue;
                rows = next.Lines;
            }

            var key = (i, old.Text);
            if (_pending.TryGetValue(key, out var previous) && previous.Text == full &&
                !Moved(previous.Bounds, next.Bounds) && SameRows(previous.Rows, rows))
            {
                result.Blocks[i] = next;
                result.Lines[i] = new RenderedLine(next.Text, next.Confidence ?? 1);
                confirmed++;
            }
            else pending[key] = new Pending(full, next.Bounds, rows);
        }
        _pending = pending;
        return confirmed;
    }

    // Joining short rows can make a one-word change small enough for the whole sentence's
    // re-reading tolerance. The grouped block retains the source boxes but no text boundaries.
    // Require stacked rows averaging below that tolerance's length floor, with the edit confined
    // to at most one average row. A lost tail or punctuation wobble is not enough.
    internal bool WatchesShortRows(OcrTextBlock block)
    {
        if (!confirmShortRows || block.ReadAs == RealtimeBlockMode.Panel || block.Tilt is not null ||
            block.SourceLineBounds is not { Count: >= 2 } rows ||
            block.Text.Count(c => !char.IsWhiteSpace(c)) >= TextSimilarity.MinLengthForTolerance * rows.Count) return false;

        // Compare centres, as SpeechBalloons does. Tightly spaced rows can overlap by 60%
        // of their height. They must still line up, not be adjacent pieces of a sloping line.
        for (int i = 1; i < rows.Count; i++)
        {
            var a = rows[i - 1];
            var b = rows[i];
            double height = Math.Max(a.Height, b.Height);
            double dy = b.Top - a.Top + (b.Height - a.Height) / 2;
            double dx = b.Left - a.Left + (b.Width - a.Width) / 2;
            double overlap = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
            if (height <= 0 || Math.Min(a.Height, b.Height) < .6 * height ||
                Math.Min(a.Width, b.Width) <= 0 || overlap < .5 * Math.Min(a.Width, b.Width) ||
                dy < .4 * height || (dy < .6 * height && Math.Abs(dx) > .35 * height)) return false;
        }
        return true;
    }

    private static bool IsShortRowChange(string shown, string read, int rowCount)
    {
        int length = Math.Max(shown.Length, read.Length);
        if (length >= TextSimilarity.MinLengthForTolerance * rowCount ||
            shown.StartsWith(read, StringComparison.Ordinal)) return false;

        int start = 0, a = shown.Length, b = read.Length;
        while (start < a && start < b && shown[start] == read[start]) start++;
        while (a > start && b > start && shown[a - 1] == read[b - 1]) { a--; b--; }
        return Math.Max(a - start, b - start) <= (length + rowCount - 1) / rowCount &&
            !shown[start..a].Where(char.IsLetterOrDigit).SequenceEqual(read[start..b].Where(char.IsLetterOrDigit));
    }

    private static bool SameRows(IReadOnlyList<Rect>? previous, IReadOnlyList<Rect>? next)
    {
        if (previous is null || next is null) return previous is null && next is null;
        if (previous.Count != next.Count) return false;
        for (int i = 0; i < previous.Count; i++)
            if (Moved(previous[i], next[i])) return false;
        return true;
    }

    /// <summary>
    /// Holds unchanged words at their accepted geometry, or moves them, and says whether anything moved.
    /// </summary>
    /// <remarks>
    /// Two tolerances, because a block's height is not its line's thickness. A subtitle block is
    /// one line, but a manga balloon is several lines (or, written down the page, columns as long
    /// as the balloon), and a quarter of the whole block let a scroll of 40px on a 300px balloon
    /// count as wobble — the overlay then stayed where the page used to be. A quarter of the
    /// thinnest line is the real bar for "this is somewhere else".
    ///
    /// The wider, old bar stays the bar for following at once. Between the two is exactly the
    /// range a detector's own box wobble lives in on video and game backgrounds that keep being
    /// re-read, so a move there is only taken once a second reading lands in the same place. Wobble
    /// rarely lands twice on the same spot, and the confirming reads it can ask for are bounded by
    /// MaxConfirmationReads like every other confirmation.
    ///
    /// One exception to the wait: a block that clearly moved in this same pass, by the same amount.
    /// That is a scroll, and the pass is redrawing anyway — measured on a manga page, a 40px scroll
    /// moved a two-character balloon at once and left its long neighbours for a confirmation pass,
    /// which redrew the page a second time. Riding along adds no redraw of its own, so a wobble
    /// cannot use it to make one.
    /// </remarks>
    private bool FollowPlacement(ReadingMerge result)
    {
        bool moved = false;
        var placement = new Dictionary<(int Index, string Text), Placement>();
        var clearMoves = new List<Vector>();
        for (int i = 0; _placed.Length == result.Blocks.Count && i < result.Blocks.Count; i++)
        {
            if (!TextSimilarity.IsSameWording(_placed[i].Text, result.Blocks[i].Text)) continue;
            var change = Compare(_placed[i], result.Blocks[i]);
            if (change.Shifted) clearMoves.Add(new Vector(change.Dx, change.Dy));
        }
        for (int i = 0; _placed.Length == result.Blocks.Count && i < result.Blocks.Count; i++)
        {
            var block = result.Blocks[i];
            var previous = _placed[i];
            if (!TextSimilarity.IsSameWording(previous.Text, block.Text)) continue;
            // The same words and bounds can now be a centred balloon or a
            // caption across a column page. Refresh their layout as well.
            if (previous.IsSpeechBalloon != block.IsSpeechBalloon || previous.RunsAcross != block.RunsAcross)
            {
                moved = true;
                continue;
            }
            var b = block.Bounds;
            var (dx, dy, lineTolerance, shifted, nudged, resized) = Compare(previous, block);
            var key = (i, block.Text);
            bool hasCandidate = _pendingPlacement.TryGetValue(key, out var pending) && !pending.DetectionOnly;
            var candidate = pending.Bounds;
            // Confirm size independently of position: a moving subtitle can hold a stable new
            // size without ever returning to the same coordinates.
            bool sizeConfirmed = resized && hasCandidate && SameSize(candidate, b);
            // A small move, by contrast, is only believed where it was read twice running.
            bool nudgeConfirmed = !resized && nudged && (hasCandidate && SameSize(candidate, b) &&
                !Shifted(candidate, b, lineTolerance) || clearMoves.Any(v =>
                    Math.Abs(v.X - dx) <= lineTolerance && Math.Abs(v.Y - dy) <= lineTolerance));
            if (sizeConfirmed || (!resized && shifted) || nudgeConfirmed) moved = true;
            else
            {
                if (resized || nudged) placement[key] = new Placement(b);
                // Keep the accepted size and font metrics, but let the whole layout follow its
                // new center immediately. Frozen child-line coordinates would still misplace text.
                var held = previous with { Text = block.Text, Confidence = block.Confidence };
                if (shifted)
                {
                    held = held with {
                        Bounds = Translate(held.Bounds, dx, dy),
                        LayoutBounds = held.LayoutBounds.IsEmpty || held.LayoutBounds == default
                            ? held.LayoutBounds : Translate(held.LayoutBounds, dx, dy),
                        SourceLineBounds = held.SourceLineBounds?.Select(r => Translate(r, dx, dy)).ToArray(),
                        Tilt = held.Tilt?.Offset(dx, dy),
                    };
                    moved = true;
                }
                else if (!resized && !nudged && Math.Abs(dx) <= 2 && Math.Abs(dy) <= 2 &&
                    RealtimeRowEdges.DetectedRow(block) is { } row &&
                    row.Top <= previous.Bounds.Top && row.Bottom >= previous.Bounds.Bottom &&
                    row.Left <= previous.Bounds.Left + 2 && row.Right >= previous.Bounds.Right - 2 &&
                    row.Height <= 2 * previous.Bounds.Height &&
                    row.Height > (RealtimeRowEdges.DetectedRow(previous) ?? previous.Bounds).Height + 2)
                {
                    // A CJK row may be capped by the character pitch while
                    // the detector has found its tails. Require a repeat and
                    // keep the accepted wording, font and anchor unchanged.
                    if (pending.DetectionOnly && Math.Abs(candidate.Top - row.Top) <= 1 &&
                        Math.Abs(candidate.Bottom - row.Bottom) <= 1)
                    {
                        // Only the vertical extent is new. Do not inherit a
                        // one-pixel horizontal wobble from either detection.
                        held = held with { LayoutBounds = new Rect(held.Bounds.X, row.Y, held.Bounds.Width, row.Height) };
                        moved = true;
                    }
                    else placement[key] = new Placement(row, DetectionOnly: true);
                }
                result.Blocks[i] = held;
            }
        }
        _pendingPlacement = placement;
        return moved;
    }

    private readonly record struct Change(
        double Dx, double Dy, double LineTolerance, bool Shifted, bool Nudged, bool Resized);

    /// <summary>How a block's box differs from where it was placed — see <see cref="FollowPlacement"/>.</summary>
    /// <remarks>
    /// A centre past the block's bar is only a move when the box moved: both edges along that axis,
    /// the same way, each past the line's bar. One edge moving while the other holds is the detector
    /// cropping or overreaching — measured on a video subtitle, the box lost its first glyph's worth
    /// on one read (493,w554 → 535,w512) and had it back on the next, and taking that at once
    /// redrew the line twice for nothing. It still counts as a small move, so if the detector keeps
    /// reading it that way the confirmation lets it through. Such a box is not a scroll either, so it
    /// is never what other blocks ride along with.
    /// </remarks>
    private static Change Compare(OcrTextBlock previous, OcrTextBlock block)
    {
        var a = previous.Bounds;
        var b = block.Bounds;
        double tolerance = Math.Max(2, Math.Min(a.Height, b.Height) * 0.25);
        double lineTolerance = Math.Min(tolerance,
            Math.Max(2, Math.Min(LineThickness(previous), LineThickness(block)) * 0.25));
        double dx = b.X + b.Width / 2 - a.X - a.Width / 2;
        double dy = b.Y + b.Height / 2 - a.Y - a.Height / 2;
        bool resized = Math.Abs(a.Width - b.Width) > Math.Max(2, a.Width * 0.25) ||
            Math.Abs(a.Height - b.Height) > Math.Max(2, a.Height * 0.25);
        bool shifted = Math.Abs(dx) > tolerance || Math.Abs(dy) > tolerance;
        if (shifted && !resized)
            shifted = Math.Abs(dx) > tolerance && BothEdgesMoved(a.Left, a.Right, b.Left, b.Right, lineTolerance) ||
                Math.Abs(dy) > tolerance && BothEdgesMoved(a.Top, a.Bottom, b.Top, b.Bottom, lineTolerance);
        bool nudged = !shifted && (Math.Abs(dx) > lineTolerance || Math.Abs(dy) > lineTolerance);
        return new Change(dx, dy, lineTolerance, shifted, nudged, resized);
    }

    private static bool BothEdgesMoved(double fromStart, double fromEnd, double toStart, double toEnd, double tolerance)
    {
        double start = toStart - fromStart;
        double end = toEnd - fromEnd;
        return Math.Sign(start) == Math.Sign(end) && Math.Abs(start) > tolerance && Math.Abs(end) > tolerance;
    }

    private void ExpireSpentConfirmations()
    {
        if (_confirmationReads >= MaxConfirmationReads)
        {
            _pending.Clear();
            _pendingPlacement.Clear();
        }
    }

    /// <summary>
    /// Lets go of where the lines were last placed, keeping everything about what they say: the
    /// next reading is taken at the geometry it has rather than held to the old one.
    /// </summary>
    public void ForgetPlacement()
    {
        _placed = [];
        _pendingPlacement.Clear();
    }

    /// <summary>Records where a pass put its lines, for one drawn without the merge saying so.</summary>
    public void Place(IReadOnlyList<OcrTextBlock> blocks) => _placed = [.. blocks];

    public void Reset()
    {
        _pending.Clear();
        _pendingPlacement.Clear();
        _settleRead = false;
        _confirmationReads = 0;
        _confirmationInFlight = false;
        _placed = [];
    }

    private static string Compact(string text) => new(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
    private static Rect Translate(Rect bounds, double dx, double dy)
    {
        bounds.Offset(dx, dy);
        return bounds;
    }

    // The thinnest of the block's own lines (columns, when written down the page), across or down
    // whichever way it is thinner. Falls back to the block itself, which for one line is the same.
    private static double LineThickness(OcrTextBlock block) =>
        block.Lines.DefaultIfEmpty(block.Bounds).Min(r => Math.Min(r.Width, r.Height));

    private static bool Shifted(Rect a, Rect b, double tolerance) =>
        Math.Abs(b.X + b.Width / 2 - a.X - a.Width / 2) > tolerance ||
        Math.Abs(b.Y + b.Height / 2 - a.Y - a.Height / 2) > tolerance;

    private static bool SameSize(Rect a, Rect b)
    {
        double tolerance = Math.Max(2, Math.Min(a.Height, b.Height) * 0.25);
        return Math.Abs(a.Width - b.Width) <= tolerance && Math.Abs(a.Height - b.Height) <= tolerance;
    }

    private static bool Moved(Rect a, Rect b)
    {
        double tolerance = Math.Max(2, Math.Min(a.Height, b.Height) * 0.25);
        return Math.Abs(a.X - b.X) > tolerance || Math.Abs(a.Y - b.Y) > tolerance ||
               Math.Abs(a.Width - b.Width) > tolerance || Math.Abs(a.Height - b.Height) > tolerance;
    }
}
