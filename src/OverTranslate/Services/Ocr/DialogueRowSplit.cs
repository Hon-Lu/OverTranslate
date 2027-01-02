using OverTranslate.Services.Realtime;
using RapidOcrNet;
using SkiaSharp;
using Rect = System.Windows.Rect;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// One detector box can bridge two balloons at their widest row. Only reread
/// it when two columns continue on both sides of the row and the pixels show
/// a gutter where their centres predict it. Keep the original on any doubt.
/// </summary>
internal static class DialogueRowSplit
{
    internal static List<OcrTextBlock> Repair(List<OcrTextBlock> blocks, SKBitmap image,
        string language, ResolvedProfile profile, Func<SKBitmap[], TextLine[]> read)
    {
        if (profile.Merge is RealtimeMerge.Lines or RealtimeMerge.Items || blocks.Count is < 5 or > 128 ||
            blocks.Count(b => Latin(b) && SpeechBalloons.EndsSpeech(b.Text)) < 2) return blocks;

        // Bound the extra work even on a dense page. One attempt reads two
        // crops. Neither the new boxes nor the original are ever retried.
        int checks = 0, attempts = 0;
        double floor = Math.Max(ShortReadingDetection.ShortTextConfidenceFloor, profile.ConfidenceFloor);
        var result = blocks;
        foreach (var row in blocks)
        {
            if (checks >= 4 || attempts >= 2) break;
            var box = row.LayoutBounds;
            if (!Latin(row) || box.Height is < 10 or > 128 || box.Width < 4 * box.Height ||
                box.Width > 18 * box.Height || box.Left < 0 || box.Top < 0 ||
                box.Right > image.Width || box.Bottom > image.Height ||
                row.Bounds.Left != box.Left || row.Bounds.Right != box.Right ||
                row.LineGeometry is { AngleDegrees: < -5 or > 5 }) continue;

            if (!Pair(blocks, box, -1, out var above) || !Pair(blocks, box, 1, out var below) ||
                Math.Abs(above.Left - below.Left) > box.Height * .65 ||
                Math.Abs(above.Right - below.Right) > box.Height * .65) continue;

            // Each half runs from its outer edge to the reflection of that
            // edge across its own column centre. The halves need not be equal.
            double expected = (above.Left + below.Left + above.Right + below.Right) / 2 - X(box);
            var area = new SKRectI((int)box.Left, (int)box.Top, (int)box.Right, (int)box.Bottom);
            checks++;
            if (Gutter(image, area, expected) is not int cut) continue;

            var a = new SKRectI(area.Left, area.Top, cut, area.Bottom);
            var b = new SKRectI(cut, area.Top, area.Right, area.Bottom);
            using var left = new SKBitmap();
            using var right = new SKBitmap();
            if (!image.ExtractSubset(left, a) || !image.ExtractSubset(right, b)) continue;
            attempts++;
            var lines = read([left, right]);
            if (lines.Length != 2 || !lines.All(line => line.CharScores is { Length: > 0 } scores &&
                scores.Average() >= floor)) continue;

            var pieces = OnnxOcrEngine.ApplyBlockFilters(
                new List<OcrTextBlock> { Piece(a, lines[0]), Piece(b, lines[1]) }, language,
                OcrLanguageRouter.UsesCjkOnnx(language), OcrLanguageRouter.UsesAutomaticLayout(language));
            if (pieces.Count != 2 || !pieces.All(Latin) ||
                Solid(pieces[0].Text + pieces[1].Text) != Solid(row.Text)) continue;

            var proposed = result.ToList();
            int index = proposed.FindIndex(item => ReferenceEquals(item, row));
            proposed[index] = pieces[0];
            proposed.Insert(index + 1, pieces[1]);

            // A split label or a single line of prose is not two dialogues.
            // Both readings must survive the live filters in separate stacks.
            var kept = OcrService.FilterForRealtime(proposed, image.Height, profile);
            var stacks = SpeechBalloons.FindRealtime(kept, null, out _, profile.MaxStackGap);
            if (stacks?.Count(s => s.Any(l => ReferenceEquals(l, pieces[0]) ||
                    ReferenceEquals(l, pieces[1]))) == 2)
                result = proposed;
        }
        return result;
    }

    private static OcrTextBlock Piece(SKRectI box, TextLine line) =>
        new(string.Concat(line.Chars ?? []).Trim(), new Rect(box.Left, box.Top, box.Width, box.Height),
            Confidence: line.CharScores!.Average());

    private static string Solid(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    private static bool Latin(OcrTextBlock line) =>
        line.LayoutScript == OcrLayoutScript.Latin && line.Text.Any(char.IsAsciiLetter);

    private static double X(Rect r) => r.Left + r.Width / 2;

    private static bool Pair(List<OcrTextBlock> blocks, Rect row, int direction,
        out (double Left, double Right) centres)
    {
        centres = default;
        double h = row.Height;
        var adjacent = blocks.Where(b =>
        {
            var r = b.LayoutBounds;
            var dy = direction * (r.Top + r.Bottom - row.Top - row.Bottom) / 2;
            return X(r) > row.Left && X(r) < row.Right && dy >= .55 * h && dy <= 1.35 * h;
        }).Take(3).ToArray();
        if (adjacent.Length != 2 || !adjacent.All(b => Latin(b) &&
            LineMeasure.HeightsWithin(row, b.LayoutBounds, .7))) return false;
        var p = adjacent[0].LayoutBounds;
        var q = adjacent[1].LayoutBounds;
        if (p.Left > q.Left) (p, q) = (q, p);
        centres = (X(p), X(q));
        return p.Right <= q.Left && X(q) - X(p) >= h * 2 &&
            Math.Abs(p.Top + p.Bottom - q.Top - q.Bottom) <= h;
    }

    private static int? Gutter(SKBitmap image, SKRectI area, double expected)
    {
        if (!HorizontalLineEnds.Colour.Of(image, area.Left, area.Top, area.Right, area.Bottom, out var ink))
            return null;
        // Ignore the detector padding above and below this line, which can
        // include strokes from the other rows.
        int pad = area.Height / 5;
        bool HasInk(int x)
        {
            for (int y = area.Top + pad; y < area.Bottom - pad; y++)
                if (ink.Is(image.GetPixel(x, y))) return true;
            return false;
        }

        int? cut = null;
        int previous = -1;
        for (int x = area.Left; x < area.Right; x++)
        {
            if (!HasInk(x)) continue;
            int middle = (previous + 1 + x) / 2;
            if (previous >= area.Left && x - previous - 1 >= .35 * area.Height &&
                Math.Abs(middle - expected) <= .65 * area.Height &&
                Math.Min(middle - area.Left, area.Right - middle) >= area.Height)
            {
                if (cut.HasValue) return null; // More than one plausible word gap.
                cut = middle;
            }
            previous = x;
        }
        return cut;
    }
}
