using RapidOcrNet;
using SkiaSharp;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// An Arabic diacritic may collapse into a letter dot when the detector
/// downsizes a screen. Inspect the unscaled pixels for that evidence before
/// spending a second read. Only the recognizer may supply a different letter.
/// </summary>
internal static class ArabicSmallPrint
{
    internal static TextLine? Read(TextRecognizer recognizer, SKBitmap source, SKPointI[] points, TextLine first)
    {
        if (first.Chars is not { Length: >= 3 } chars || first.CharScores?.Length != chars.Length ||
            !chars.Any(c => c is "ز" or "غ" or "ع" or "ق") ||
            chars.Any(c => c.Length != 1 || char.IsDigit(c[0]) ||
                (char.IsLetter(c[0]) && !ArabicReadingOrder.IsLetter(c[0])))) return null;

        if (ArabicInk.HorizontalBounds(points) is not { } rect || rect.Height is < 16 or > 42 ||
            rect.Width > 640 || rect.Width < rect.Height * 2 || rect.Left < 0 || rect.Top < 0 ||
            rect.Right > source.Width || rect.Bottom > source.Height) return null;
        using var crop = new SKBitmap();
        if (!source.ExtractSubset(crop, rect)) return null;

        var signs = ArabicInk.Find(crop, out var copy);
        using var plain = copy;
        if (plain is null || !NeedsReread(first, signs, rect.Width)) return null;

        // The recognizer normalizes the height to 48 px. Spread close strokes
        // horizontally to give them more time steps at that fixed height.
        int wideWidth = (int)(plain.Width * 1.55);
        using var wide = plain.Resize(new SKSizeI(wideWidth, plain.Height), OnnxOcrEngine.NetworkSampling);
        if (wide is null) return null;
        var readings = RecognizerLines.Read(recognizer, [wide]);
        return readings.Length == 1 ? Merge(first, readings[0], signs, rect.Width) : null;
    }

    // Avoid another model invocation when the mark belongs to a different
    // letter. Allow one extra time step on the coarser first reading.
    internal static bool NeedsReread(TextLine line, List<ArabicInk.Mark> signs, int width)
    {
        if (line.Chars is not { } chars || line.CharScores is not { } scores || scores.Length != chars.Length)
            return false;
        if (!chars.Contains("ز") && !signs.Any(mark => mark.Type == ArabicInk.Kind.Shadda)) return false;

        // A previous token-level correction may already have lost the alignment.
        if (line.CharCols is not { } cols || cols.Length != chars.Length || line.ColCount <= 0) return true;
        double step = (double)width / line.ColCount;
        for (int i = 0; i < chars.Length; i++)
        {
            double x = (cols[i] + 0.5) * step;
            foreach (var sign in signs)
                if (x >= sign.Box.Left - 3 - step && x <= sign.Box.Right + 4 + step &&
                    Supports(sign, chars[i], scores[i])) return true;
        }
        return false;
    }

    // Two genuine dots (ق) can resemble a shadda. Require a wider mark
    // and a weak first reading in that case.
    private static bool Supports(ArabicInk.Mark sign, string letter, float score) => letter switch
    {
        "ز" => sign.Type == ArabicInk.Kind.Fathatan,
        "غ" => sign.Type == ArabicInk.Kind.Shadda,
        "ق" => sign.Type == ArabicInk.Kind.Shadda && sign.Box.Width >= 5 && score < 0.85f,
        "ع" => sign.Type == ArabicInk.Kind.Dot,
        _ => false
    };

    internal static TextLine? Merge(TextLine first, TextLine alternate, List<ArabicInk.Mark> signs, int width)
    {
        if (first.Chars is not { } a || first.CharScores is not { } scores || scores.Length != a.Length ||
            alternate.Chars is not { } b || alternate.CharScores is not { } again || again.Length != b.Length ||
            alternate.CharCols is not { } positions || positions.Length != b.Length || alternate.ColCount <= 0)
            return null;

        // Compare words in visual order, before the single logical reorder.
        var left = Words(a);
        var right = Words(b);
        // A wider reading can lose a space in a different word. In that
        // case require a single differing letter across the entire line.
        if (left.Count != right.Count)
        {
            left = [left.SelectMany(word => word).ToList()];
            right = [right.SelectMany(word => word).ToList()];
        }

        string[]? result = null;
        for (int word = 0; word < left.Count; word++)
        {
            var original = left[word];
            var replacement = right[word];
            if (original.Count != replacement.Count || original.Count < 3) continue;
            int changed = -1;
            for (int j = 0; j < original.Count; j++)
            {
                if (a[original[j]] == b[replacement[j]]) continue;
                if (changed != -1) { changed = -1; break; }
                changed = j;
            }
            if (changed < 0) continue;
            int i = original[changed], k = replacement[changed];
            double x = (positions[k] + 0.5) * width / alternate.ColCount;
            bool accept = (a[i], b[k]) switch
            {
                ("ز", "ر") => again[k] >= 0.85f,
                ("غ", "ع") => again[k] >= 0.83f,
                ("ق", "ع") => again[k] >= 0.92f,
                ("ع", "غ") => again[k] >= 0.92f && again[k] > scores[i],
                _ => false
            };
            if (!accept || !signs.Any(s => x >= s.Box.Left - 3 && x <= s.Box.Right + 4 &&
                    Supports(s, a[i], scores[i]))) continue;
            result ??= (string[])a.Clone();
            result[i] = b[k];
        }
        // Preserve the original alignment and confidence used by the line filters.
        return result is null ? null : new TextLine
        {
            Chars = result, CharScores = scores, CharCols = first.CharCols, ColCount = first.ColCount
        };

        static List<List<int>> Words(string[] text)
        {
            var words = new List<List<int>>();
            List<int>? run = null;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i].Length == 1 && ArabicReadingOrder.IsLetter(text[i][0]))
                {
                    if (run is null) words.Add(run = []);
                    run.Add(i);
                }
                else if (text[i] == " ") run = null;
            }
            return words;
        }
    }
}
