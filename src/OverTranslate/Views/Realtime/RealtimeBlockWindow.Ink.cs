using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OverTranslate.Controls;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;

namespace OverTranslate.Views.Realtime;

public partial class RealtimeBlockWindow
{
    // For a brief gap in capture keep only the data, never a visual tree, a
    // glyph mask, or an image from a previous frame.
    private readonly record struct RowInk(TranslatedBlock Source, OverlayInk? Ink, TranslatedBlock? Partner = null);
    private RowInk[] _pendingInk = [];

    private static RowInk[] Snapshot(NaturalPatchVisual[] patches) =>
        Array.ConvertAll(patches, patch => new RowInk(patch.Source, patch.Ink?.Displayed, patch.Partner));

    private static bool SameSource(TranslatedBlock a, TranslatedBlock b) =>
        a.Untranslated == b.Untranslated && (a.OriginalText == b.OriginalText ||
            TextSimilarity.IsSameWording(a.OriginalText, b.OriginalText));

    private static bool SameText(TranslatedBlock a, TranslatedBlock b) =>
        a.TranslatedText == b.TranslatedText && SameSource(a, b);

    private static bool SameRow(Rect a, Rect b) =>
        Math.Abs(a.Left - b.Left) <= 5 && Math.Abs(a.Top - b.Top) <= 5 &&
        Math.Abs(a.Right - b.Right) <= 5 && Math.Abs(a.Bottom - b.Bottom) <= 5;

    private static bool MostlyOverlaps(Rect a, Rect b)
    {
        var shared = Rect.Intersect(a, b);
        return !shared.IsEmpty && shared.Width >= .60 * Math.Max(a.Width, b.Width) &&
            shared.Height >= .60 * Math.Max(a.Height, b.Height);
    }

    // A six-pixel shift of a small caption can exceed 40% of its height.
    // Keep the eight-pixel allowance for an intact row, up to half a row.
    private static bool SmallShift(Rect a, Rect b) =>
        a.Size == b.Size && Math.Abs(a.Left - b.Left) <= Math.Min(8, b.Width / 2) &&
        Math.Abs(a.Top - b.Top) <= Math.Min(8, b.Height / 2);

    private static bool Follows(TranslatedBlock row, TranslatedBlock previous) =>
        row.OriginalText == previous.OriginalText && row.TranslatedText == previous.TranslatedText &&
        (MostlyOverlaps(row.Bounds, previous.Bounds) || SmallShift(row.Bounds, previous.Bounds));

    private static bool MovedTogether(Rect a, Rect b, Rect first, Rect second)
    {
        var delta = first.TopLeft - a.TopLeft;
        return (second.TopLeft - b.TopLeft - delta).Length <= 1 &&
            (first.BottomRight - a.BottomRight - delta).Length <= 1 &&
            (second.BottomRight - b.BottomRight - delta).Length <= 1;
    }

    // A caption can change from one block to two across a grouping threshold.
    // The source and translation must both account for the entire previous
    // group. Two neighbours on a fresh page are never evidence.
    private static bool MatchesPair(TranslatedBlock whole, TranslatedBlock first, TranslatedBlock second)
    {
        static bool Single(TranslatedBlock b) => !b.Hidden && !b.Untranslated && b.Tilt is null &&
            b.SourceLineBounds is not { Count: > 1 };
        static Rect Row(TranslatedBlock b) => b.SourceLineBounds is { Count: 1 } rows ? rows[0] : b.Bounds;
        static bool Spans(string text, string a, string b) =>
            TextSimilarity.IsSameWording(text, a + " " + b) || TextSimilarity.IsSameWording(text, a + b);

        if (whole.SourceLineBounds is not { Count: 2 } rows || whole.Hidden || whole.Untranslated ||
            whole.Tilt is not null || !Single(first) || !Single(second) || Row(first).Top >= Row(second).Top ||
            !SameRow(rows[0], Row(first)) || !SameRow(rows[1], Row(second))) return false;

        var next = second.OriginalText.TrimStart();
        var end = first.OriginalText.TrimEnd().TrimEnd('"', '\'', '”', '’', '」', '』', '》', ')', '）');
        if (next.Length == 0 || next[0] is '-' or '–' or '—' || OcrTextBlockGrouper.StartsWithListBullet(next) ||
            SpeakerLineStart.Opens(next) || SpeakerLineStart.EndsSentence(end))
            return false;
        int colon = next.AsSpan().IndexOfAny(':', '：');
        if (colon is > 0 and <= 32 && next[..colon].Any(char.IsLetter)) return false;

        return Spans(whole.OriginalText, first.OriginalText, second.OriginalText) &&
            Spans(whole.TranslatedText, first.TranslatedText, second.TranslatedText);
    }

    // Match geometry, not consecutive list indices. A HUD entry in another
    // column can have a baseline between the two rows of a caption.
    private RowInk[] CarryInk(RowInk[] previous)
    {
        if (previous.Length == 0 || _lines.Count == 0) return [];
        var next = new RowInk[_lines.Count];
        for (int i = 0; i < next.Length; i++)
        {
            var source = _lines[i];
            next[i] = new(source, source.Hidden ? null : PreviousInk(previous, source));
        }
        if (next.Length < 2) return next;

        foreach (var prior in previous)
        {
            if (prior.Ink is not { } ink || !HorizontalRow(prior.Source)) continue;
            Rect a, b;
            if (prior.Partner is { } lower)
            {
                a = prior.Source.Bounds;
                b = lower.Bounds;
            }
            else if (prior.Source.SourceLineBounds is { Count: 2 } rows)
                (a, b) = (rows[0], rows[1]);
            else continue;
            if (a.Top >= b.Top) continue;

            int upper = -1, bottom = -1;
            for (int i = 0; i < next.Length; i++)
            {
                var row = next[i].Source;
                var box = row.SourceLineBounds is { Count: 1 } bounds ? bounds[0] : row.Bounds;
                if (SameRow(box, a) || prior.Partner is not null && Follows(row, prior.Source))
                    upper = upper == -1 ? i : -2;
                else if (SameRow(box, b) || prior.Partner is not null && Follows(row, prior.Partner))
                    bottom = bottom == -1 ? i : -2;
                else if (box.Top > a.Top && box.Top < b.Top &&
                    box.Right > Math.Max(a.Left, b.Left) && box.Left < Math.Min(a.Right, b.Right))
                {
                    // A third row in the same column breaks the pair.
                    upper = -2;
                    break;
                }
            }
            if (upper < 0 || bottom < 0) continue;
            var first = next[upper].Source;
            var second = next[bottom].Source;
            if (!HorizontalRow(first) || !HorizontalRow(second) ||
                first.Hidden || second.Hidden || first.Untranslated || second.Untranslated ||
                first.Tilt is not null || second.Tilt is not null || first.SourceLineBounds is { Count: > 1 } ||
                second.SourceLineBounds is { Count: > 1 }) continue;
            if (prior.Partner is not null)
            {
                if (!SameText(prior.Source, first) || !SameText(prior.Partner, second)) continue;
                if ((!SameRow(a, first.Bounds) || !SameRow(b, second.Bounds)) &&
                    !MovedTogether(a, b, first.Bounds, second.Bounds)) continue;
            }
            else if (!MatchesPair(prior.Source, first, second)) continue;

            next[upper] = new(first, ink, second);
            next[bottom] = new(second, ink, first);
        }
        return next;
    }

    // Compare the actual rows rather than the padded backgrounds. With
    // identical consecutive captions, the first overlapping patch may belong
    // to the row that just left the picture.
    private OverlayInk? PreviousInk(RowInk[] previous, TranslatedBlock source)
    {
        var box = source.Bounds;
        double closest = double.PositiveInfinity;
        OverlayInk? match = null;
        for (int i = 0; i < previous.Length; i++)
        {
            var prior = previous[i];
            if (prior.Ink is not { } ink || HorizontalRow(source) != HorizontalRow(prior.Source)) continue;
            if (prior.Partner is { } lower && MatchesPair(source, prior.Source, lower)) return ink;
            if (!SameText(prior.Source, source)) continue;
            var old = prior.Source.Bounds;
            if (!SameRow(old, box) && !MostlyOverlaps(old, box) &&
                (prior.Source.OriginalText != source.OriginalText || !SmallShift(old, box))) continue;
            double distance = Math.Abs(old.Left - box.Left) + Math.Abs(old.Top - box.Top) +
                Math.Abs(old.Right - box.Right) + Math.Abs(old.Bottom - box.Bottom);
            if (distance >= closest) continue;
            closest = distance;
            // A new speaker can repeat exactly the same second line. CarryInk
            // restores a pair only after both sides have proved their identity.
            match = prior.Partner is null ? ink : null;
            if (distance == 0) break;
        }
        return match;
    }

    private NaturalPatchVisual[] BuildPatches(List<LineVisual> visuals, System.Drawing.Bitmap? frame,
        RowInk[] history)
    {
        if (!_sampleTextColor && !_naturalBackground) return [];
        var patches = new List<NaturalPatchVisual>();
        Dictionary<TranslatedBlock, OverlayInkPlan>? paired = null;
        for (int i = 0; i < visuals.Count; i++)
        {
            var visual = visuals[i];
            if (visual.Background is not { } surface) continue;
            var source = _lines[visual.SourceIndex];
            OverlayInkPlan? plan = null;
            var prior = history.Length == 0 ? default : history[visual.SourceIndex];
            var partner = surface is BalloonSurface ? null : prior.Partner;
            if (_sampleTextColor && frame is not null)
            {
                int end = i + 1;
                while (end < visuals.Count && visuals[end].JoinsPrevious && visuals[end].Background is null) end++;
                var first = partner is null ? null : paired?.GetValueOrDefault(source);
                var behind = SampleUnderText(frame, visuals, i, end, out var sampleBounds);
                plan = OverlayInkPlan.Create(surface,
                    Enumerable.Range(i, end - i).Select(index => visuals[index].Text), behind,
                    first?.Displayed ?? prior.Ink, sampleBounds);
                if (partner is not null && plan is not null)
                {
                    if (first is not null) plan.JoinFirstRow(first);
                    else (paired ??= new(ReferenceEqualityComparer.Instance))[partner] = plan;
                }
            }
            // A translucent band can cover a moving picture. Retain its ink
            // for SetLines without starting a background refresh loop.
            if (_naturalBackground || plan is not null)
                patches.Add(new NaturalPatchVisual(surface, visual.PatchBounds, visual.Replate, plan,
                    source, partner));
        }
        return [.. patches];
    }

    private System.Windows.Media.Imaging.BitmapSource? SampleUnderText(System.Drawing.Bitmap frame,
        List<LineVisual> visuals, int start, int end, out Rect? sampleBounds)
    {
        sampleBounds = null;
        var first = visuals[start];
        if (first.Background is not { Background: SolidColorBrush { Color.A: < 255 } flat } surface) return null;
        var crop = first.PatchBounds;
        // A fully transparent line may have reflowed beyond its original
        // backing. Sample at the new position without changing that backing.
        var line = _lines[first.SourceIndex];
        if (flat.Color.A == 0 && !_border && !_naturalBackground && _fixedFontSize is null &&
            HorizontalRow(line) && line.Tilt is null)
        {
            var plate = TextBounds(surface);
            var area = plate;
            for (int i = start; i < end; i++)
                area.Union(TextBounds(visuals[i].Text));
            // A normal text box includes vertical line spacing beyond the
            // band. Only the wider reflow can move the ink outside it.
            if (!plate.IsEmpty && area.Width > plate.Width + 1 / _dpiX)
            {
                crop = ToPhysicalPatchBounds(area.X, area.Y, area.Width, area.Height);
                sampleBounds = new Rect(crop.X / _dpiX - plate.X, crop.Y / _dpiY - plate.Y,
                    crop.Width / _dpiX, crop.Height / _dpiY);
            }
        }
        return BuildNaturalBrush(frame, crop)?.ImageSource as System.Windows.Media.Imaging.BitmapSource;
    }
}
