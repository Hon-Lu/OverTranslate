using RapidOcrNet;
using SkiaSharp;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// A detached capital I next to an outlined subtitle can sit completely outside the detector's
/// line. Ask for another reading only for a white stem with a closed black rim and matching
/// lettering after a word space. A bar alone is never enough to change the box or its text.
/// </summary>
internal static class OutlinedInitial
{
    private const int DarkLimit = 65;

    internal static int? FindLeft(SKBitmap image, SKPointI[] points, string[]? chars)
    {
        if (chars is not [{ Length: 1 } first, ..] || !char.IsAsciiLetterLower(first[0]) ||
            chars.Length < 5 || !chars.Contains(" "))
            return null;

        int x = Math.Min(points[0].X, points[3].X), top = points[0].Y;
        int height = points[3].Y - top, middle = top + height / 2;
        if (x <= 0 || height is < 24 or > 180 || points[1].X - x < 3 * height ||
            Math.Abs(points[1].Y - top) > height / 6 || Math.Abs(points[3].X - points[0].X) > height / 8 ||
            top < 0 || top + height > image.Height || x + 2 * height >= image.Width)
            return null;

        // The detector sometimes clips the stem itself. Start inside that edge, but
        // don't go looking for another candidate behind a failed one.
        int limit = Math.Max(0, x - height * 2 / 3), left = x;
        while (left > limit && !White(left, middle)) left--;
        if (left == limit) return null;
        int right = left;
        while (left > limit && White(left - 1, middle)) left--;
        while (right < x + height / 4 && White(right + 1, middle)) right++;
        int cx = (left + right) / 2, width = right - left + 1;
        if (cx > x + height / 20 || width < 3 || width > height / 5) return null;

        int start = middle, end = middle;
        while (start > top && White(cx, start - 1)) start--;
        while (end < top + height - 1 && White(cx, end + 1)) end++;
        int stem = end - start + 1;
        if (stem < .42 * height || stem > .82 * height || Math.Abs(start + end - 2 * middle) > .27 * height ||
            width < .1 * stem || width > .28 * stem)
            return null;

        int pad = Math.Max(3, (int)Math.Round(.14 * stem));
        int rim = Math.Max(2, (int)Math.Round(.07 * stem));
        // Both caps must end. A divider running out of the line or a white bar on
        // a solid black panel lacks at least one of these outer transitions.
        if (left < pad || start < 3 * rim || end + 3 * rim >= image.Height ||
            !Dark(cx, start - rim) || !Dark(cx, end + rim) ||
            Dark(cx, start - 3 * rim) || Dark(cx, end + 3 * rim))
            return null;

        int straight = 0;
        for (int y = start; y <= end; y++)
            if (White(left + 1, y) && White(cx, y) && White(right - 1, y) &&
                Dark(left - rim, y) && Dark(right + rim, y))
                straight++;
        if (straight < .88 * stem) return null;

        // The next glyph needs the same white-on-black edge at multiple heights.
        int matched = 0;
        for (int i = -1; i <= 1; i++)
        {
            int y = middle + i * stem / 6, next = right + rim;
            while (next < right + stem && !White(next, y)) next++;
            if (next - right < stem / 3) return null;
            if (next < right + stem && White(next + 1, y) && MatchingRim(next - rim, y))
                matched++;
        }
        return matched >= 2 ? left - pad : null;

        bool White(int px, int py) => image.GetPixel(px, py) is { Red: >= 200, Green: >= 200, Blue: >= 200 };
        bool Dark(int px, int py) => Peak(px, py) <= DarkLimit;

        bool MatchingRim(int px, int py)
        {
            // The estimated radius can land on either side of a curved outline.
            // Require a dark centre and two adjacent pixels dark enough on average.
            int centre = Peak(px, py);
            return centre <= DarkLimit &&
                   centre + Math.Min(Peak(px - 1, py), Peak(px + 1, py)) <= 2 * DarkLimit;
        }

        int Peak(int px, int py)
        {
            var c = image.GetPixel(px, py);
            return Math.Max(c.Red, Math.Max(c.Green, c.Blue));
        }
    }

    internal static TextLine? Merge(TextLine original, TextLine wider)
    {
        // Keep the original spelling, spacing and confidences. Depending on the crop,
        // a space deep in the line can appear or disappear even with identical letters.
        if (original.Chars is not { Length: > 0 } chars || original.CharScores is not { Length: > 0 } scores ||
            wider.Chars is not ["I", " ", ..] read || wider.CharScores is not [>= .9f, ..] confidence ||
            confidence.Length != read.Length || scores.Length != chars.Length ||
            confidence.Average() < Math.Max(.9f, scores.Average() - .05f) ||
            !read.Skip(2).Where(c => c != " ").SequenceEqual(chars.Where(c => c != " ")))
            return null;

        return new TextLine { Chars = [.. read[..2], .. chars], CharScores = [.. confidence[..2], .. scores] };
    }
}
