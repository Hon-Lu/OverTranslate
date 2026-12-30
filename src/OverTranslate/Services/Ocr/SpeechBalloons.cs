using System.Drawing;
using OverTranslate.Services.Realtime;
using Rect = System.Windows.Rect;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// Find compact, centred stacks with an enclosing speech balloon before joining fragments
/// across a row. Local evidence lets us keep the normal overlap limit for menus and chat.
/// Live dialogue may also reserve two aligned bilingual subtitles without an outline.
/// This only groups existing lines. It never adjusts their bounds or splits a detector box.
/// </summary>
internal static class SpeechBalloons
{
    private static double X(Rect box) => box.Left + box.Width * .5;
    private static double Y(Rect box) => box.Top + box.Height * .5;

    // Only exchange complete groups. If a boundary also claims part of a longer
    // paragraph we cannot account for, keep the existing reading.
    internal static List<TextGroup> Replace(List<TextGroup> groups, List<List<OcrTextBlock>> stacks,
        List<OcrTextBlock> input, OcrTextBlock[]? owners)
    {
        if (groups.Any(g => !g.Traced)) return [];
        var aliases = new Dictionary<OcrTextBlock, OcrTextBlock>(ReferenceEqualityComparer.Instance);
        if (owners is not null)
            for (int i = 0; i < input.Count; i++) aliases[input[i]] = owners[i];

        OcrTextBlock Owner(OcrTextBlock line) => aliases.GetValueOrDefault(line, line);
        var present = new HashSet<OcrTextBlock>(ReferenceEqualityComparer.Instance);
        foreach (var group in groups)
            foreach (var member in group.Members)
                if (!present.Add(Owner(member))) return [];
        var eligible = stacks.Where(s => s.All(present.Contains)).ToList();

        var claimed = ReserveWholeRows(eligible, groups.Select(g => g.Members), Owner);
        if (eligible.Count == 0) return [];

        var additions = eligible.Select(b => new TextGroup(OcrTextBlockGrouper.BuildGroup(b), b)).ToList();
        groups.RemoveAll(g => g.Members.Any(b => claimed.Contains(Owner(b))));
        groups.AddRange(additions);
        return additions;
    }

    // A row crossing two confirmed balloons can be separated. A row with
    // any unclaimed fragment cannot. Dropping one stack can expose another.
    internal static HashSet<OcrTextBlock> ReserveWholeRows(List<List<OcrTextBlock>> stacks,
        IEnumerable<IReadOnlyList<OcrTextBlock>> rows, Func<OcrTextBlock, OcrTextBlock> owner)
    {
        var claimed = new HashSet<OcrTextBlock>(ReferenceEqualityComparer.Instance);
        bool Reserved(OcrTextBlock b) => claimed.Contains(owner(b));
        do
        {
            claimed.Clear();
            foreach (var stack in stacks) claimed.UnionWith(stack);
            foreach (var row in rows)
                if (row.Count > 1 && row.Any(Reserved) && !row.All(Reserved))
                    claimed.ExceptWith(row.Select(owner));
        } while (stacks.RemoveAll(stack => !stack.All(claimed.Contains)) > 0);
        return claimed;
    }

    internal static List<List<OcrTextBlock>>? Find(IReadOnlyList<OcrTextBlock> input, Bitmap? image,
        bool lettering = true, double maxStackGap = DialogueTextGrouper.MaxStackGap,
        bool allowSideBySideCaptions = false)
    {
        if (image is null || input.Count < 2) return null;

        var lines = input.Where(CanStack).OrderBy(l => Y(l.LayoutBounds)).ToArray();
        if (lines.Length < 2 || !lines.Any(HasMark)) return null;
        var next = new int[lines.Length];
        var previous = new int[lines.Length];
        Array.Fill(next, -1);
        Array.Fill(previous, -1);
        for (int i = 0; i < lines.Length; i++)
        {
            var a = lines[i].LayoutBounds;
            for (int j = i + 1; j < lines.Length; j++)
            {
                var b = lines[j].LayoutBounds;
                double dy = Y(b) - Y(a);
                if (dy > 2 * a.Height) break;
                double h = Math.Max(a.Height, b.Height);
                if (Math.Min(a.Height, b.Height) < h * .6 || dy < .40 * h || dy > 1.18 * h ||
                    b.Top - a.Bottom > h * maxStackGap || Math.Abs(X(a) - X(b)) > h * .35) continue;

                // Only mutual neighbours can share a stack. A missing line breaks it.
                if (next[i] < 0) next[i] = j;
                previous[j] = i;
            }
        }

        List<List<OcrTextBlock>>? found = null;
        for (int i = 0; i < lines.Length; i++)
        {
            if (next[i] < 0 || previous[next[i]] != i ||
                (previous[i] >= 0 && next[previous[i]] == i)) continue;

            List<OcrTextBlock> stack = [lines[i]];
            for (int k = i; next[k] >= 0 && previous[next[k]] == k; k = next[k])
                stack.Add(lines[next[k]]);
            // Wider stacks have more opportunities to pick up neighbouring UI.
            // Require a sentence ending before accepting the extended width.
            if (stack.Any(b => b.LayoutBounds.Width > 7 * b.LayoutBounds.Height) &&
                !SpeakerLineStart.EndsSentence(stack[^1].Text)) continue;
            if (!IsBalloon(stack, input, image)) continue;
            (found ??= []).Add(stack);
        }

        if (found is null)
            return allowSideBySideCaptions && input.Count == 4 && lines.Length == 4
                ? SideBySideCaptions(lines, image.Height, maxStackGap) : null;

        // A lone oval of short labels may be a menu. Unpunctuated lettering needs
        // a nearby balloon with punctuation and evidence of wrapped text.
        static Rect Bounds(List<OcrTextBlock> rows) => rows.Select(l => l.LayoutBounds).Aggregate(Rect.Union);
        var options = found.Where(LooksLikeOptions).ToHashSet();
        var spoken = found.Where(b => !options.Contains(b) && b.Any(HasMark)).ToDictionary(b => b, Bounds);
        bool Keep(List<OcrTextBlock> stack)
        {
            if (spoken.ContainsKey(stack)) return true;
            if (!lettering || !stack.Any(l => l.Text.Count(char.IsLetter) >= 4)) return false;

            // A stack resembling a menu needs substantial, independently marked
            // speech on both sides at the same level, one within a line height.
            // Two distant speakers can flank a real menu.
            bool both = options.Contains(stack);
            if (both && stack.Count < 4) return false;
            var area = Bounds(stack);
            double height = stack[0].LayoutBounds.Height;
            var nearby = Rect.Inflate(area, 6 * height, both ? 0 : 6 * height);
            bool left = false, right = false, close = false;
            foreach (var (other, box) in spoken)
            {
                if (!nearby.IntersectsWith(box)) continue;
                if (!both) return true;
                if (other.Count < 3 || box.Right > area.Left && box.Left < area.Right) continue;
                left |= box.Right <= area.Left;
                right |= box.Left >= area.Right;
                close |= Math.Max(area.Left - box.Right, box.Left - area.Right) <= height;
                if (left && right && close) return true;
            }
            return false;
        }
        found.RemoveAll(stack => !Keep(stack));
        return found.Count == 0 ? null : found;
    }

    // A nearby speaker or a trailing ellipsis is weak evidence for joining
    // short, separately labelled options. Spaces inside a label do not count.
    private static bool LooksLikeOptions(List<OcrTextBlock> stack)
    {
        if (stack.Count < 3) return false;
        var words = stack.Select(b => b.Text.Trim()).ToArray();
        var last = words[^1];
        if (last.EndsWith('…') || last.EndsWith("...", StringComparison.Ordinal))
            words[^1] = last.TrimEnd('…', '.');
        if (!words.All(t => t.Length > 0 && t.All(c => char.IsLetter(c) || char.IsWhiteSpace(c)))) return false;
        if (words.All(t => char.IsUpper(t[0]))) return true;

        // A short opening followed by a fuller row or a single wrapped
        // clause with word spaces remains eligible for dialogue.
        int heading = words[0].Count(char.IsLetter);
        return heading <= 6 && words.All(t => t.Count(char.IsLetter) <= heading) &&
            words.Count(t => t.Any(char.IsWhiteSpace)) != 1;
    }

    // Two complete translations, each wrapped once. Both columns need evidence
    // of continuation, since a settings screen can also put text under two titles.
    private static List<List<OcrTextBlock>>? SideBySideCaptions(OcrTextBlock[] lines, int frameHeight, double maxGap)
    {
        double h = lines.Max(b => b.LayoutBounds.Height);
        if (lines.Any(b => b.LayoutBounds.Height < h * .73 || b.LayoutBounds.Top < frameHeight * .6)) return null;
        var across = lines.OrderBy(b => X(b.LayoutBounds)).ToArray();
        var left = across.Take(2).OrderBy(b => b.LayoutBounds.Top).ToList();
        var right = across.Skip(2).OrderBy(b => b.LayoutBounds.Top).ToList();
        if (right.Min(b => b.LayoutBounds.Left) - left.Max(b => b.LayoutBounds.Right) < h * 1.5 ||
            Math.Abs(Y(left[0].LayoutBounds) - Y(right[0].LayoutBounds)) > h * .45 ||
            Math.Abs(Y(left[1].LayoutBounds) - Y(right[1].LayoutBounds)) > h * .45) return null;

        bool Wrapped(List<OcrTextBlock> pair)
        {
            var a = pair[0].LayoutBounds;
            var b = pair[1].LayoutBounds;
            double advance = Y(b) - Y(a);
            if (Math.Abs(X(a) - X(b)) > h * .45 || advance < h * .58 || advance > h * 1.52 ||
                b.Top - a.Bottom > Math.Max(a.Height, b.Height) * maxGap ||
                a.Width < b.Width * .67 || a.Width < h * 3) return false;

            string start = pair[0].Text.Trim(), end = pair[1].Text.Trim();
            if (SpeakerLineStart.EndsSentence(start) || !SpeakerLineStart.EndsSentence(end) ||
                !char.IsLetter(start[0]) || !char.IsLetter(end[0]) ||
                start.Count(char.IsLetter) < 6 || end.Count(char.IsLetter) < 3) return false;
            return !char.IsAsciiLetter(start[0]) || (char.IsAsciiLetterLower(end[0]) &&
                start.Split(' ').Skip(1).Any(w => w.Length > 0 && char.IsAsciiLetterLower(w[0])));
        }

        if (!Wrapped(left) || !Wrapped(right)) return null;
        return BilingualDirection.DifferentCaptionScripts(left[0].Text + " " + left[1].Text,
            right[0].Text + " " + right[1].Text) ? [left, right] : null;
    }

    private static bool HasMark(OcrTextBlock b) => RealtimeAutoLayout.CountMarks(b.Text) > 0;

    private static bool CanStack(OcrTextBlock line)
    {
        var r = line.LayoutBounds;
        return !line.UprightLayoutBounds.HasValue && line.TiltedLines is null &&
            double.IsFinite(r.Right) && double.IsFinite(r.Bottom) && r.Height >= 6 && r.Width >= .55 * r.Height &&
            r.Width <= 10 * r.Height && line.Text.Any(char.IsLetter) &&
            line.Text.IndexOfAny([':', '：', '@', ';']) < 0;
    }

    private static bool IsBalloon(List<OcrTextBlock> stack, IReadOnlyList<OcrTextBlock> all, Bitmap image)
    {
        var height = stack.Average(line => line.LayoutBounds.Height);
        var first = stack[0].LayoutBounds;
        var last = stack[^1].LayoutBounds;
        double pitch = (Y(last) - Y(first)) / (stack.Count - 1);
        if (pitch > height * 1.16 || SpeakerLineStart.PairedCaptions(stack)) return false;

        var box = first;
        for (int i = 1; i < stack.Count; i++)
        {
            if (SpeakerLineStart.SeparateCaptions(stack[i - 1].Text, stack[i].Text)) return false;
            var r = stack[i].LayoutBounds;
            if (Math.Abs(X(r) - X(first)) > .4 * height ||
                Math.Abs(Y(r) - Y(stack[i - 1].LayoutBounds) - pitch) > .3 * pitch)
                return false;
            box.Union(r);
        }
        // Circular menus and two-line labels also have curved outlines. An entire
        // column of bare Latin words offers no evidence of a sentence.
        if (stack.All(b => b.Text.All(char.IsAsciiLetter))) return false;

        // A long prompt below a column of short options does not connect them.
        int lastLetters = stack[^1].Text.Count(char.IsLetter);
        if (stack.Count >= 3 && stack.Take(stack.Count - 1).All(b =>
            b.Text.All(char.IsLetter) && (b.LayoutBounds.Width < last.Width * .6 ||
                b.Text.Length * 2 < lastLetters))) return false;

        bool repeatsFirst = false, repeatsSecond = false;
        foreach (var other in all)
        {
            if (stack.Contains(other, ReferenceEqualityComparer.Instance)) continue;
            var r = other.LayoutBounds;
            if (box.Contains(X(r), Y(r))) return false;

            // Never take a suffix or prefix of a longer paragraph whose wider or
            // slightly off-centre lines failed the compact-stack filter.
            if (Math.Abs(X(r) - X(box)) <= Math.Max(height * .7, r.Width * .25) &&
                Y(r) >= Y(first) - height * 1.35 && Y(r) <= Y(last) + height * 1.35)
                return false;

            // Two repeated labels, even with a missing or noisy last row, are
            // stronger evidence of repeated controls than the shape around them.
            repeatsFirst |= other.Text == stack[0].Text;
            repeatsSecond |= other.Text == stack[1].Text;
            if (repeatsFirst && repeatsSecond) return false;
        }
        return BalloonOutline.Encloses(image, stack, box, height);
    }
}
