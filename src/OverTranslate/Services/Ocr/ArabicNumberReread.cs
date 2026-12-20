using RapidOcrNet;
using SkiaSharp;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// Arabic-Indic digits have no joining strokes. A thin one and a dot-sized zero can
/// look like spaces to the line reader. Use the ink on the screen as an independent
/// check on how many symbols an isolated reading needs to account for.
/// </summary>
internal static class ArabicNumberReread
{
    internal const float MinConfidence = 0.73f;
    private const double CounterContrast = 0.6;

    internal static bool IsDigit(char c) => c is >= '٠' and <= '٩';

    // Gaps between digits (especially two zeros) can be as wide as a word space.
    // Keep the outer cuts between this number and the adjacent *words*, including
    // unlabelled ink to either side of the digits.
    internal static void JoinDigits(List<int> cuts, string[] chars, int[] columns, double step)
    {
        double Center(int i) => (columns[i] + 0.5) * step;
        for (int i = 0; i < chars.Length; i++)
        {
            if (chars[i].Length != 1 || !IsDigit(chars[i][0])) continue;
            int start = i, end = i;
            while (start > 0 && Part(chars[start - 1])) start--;
            while (end + 1 < chars.Length && Part(chars[end + 1])) end++;
            double before = start == 0 ? -1 : Center(start - 1);
            double after = end + 1 == chars.Length ? double.MaxValue : Center(end + 1);
            int left = cuts.FindIndex(x => x > before);
            int right = cuts.FindLastIndex(x => x < after);
            if (left >= 0 && right > left + 1 && cuts[left] < Center(i) && cuts[right] > Center(i))
                cuts.RemoveRange(left + 1, right - left - 1);
            i = end;
        }
    }

    private static bool Part(string s) => s.Length == 1 && IsNumeric(s[0]);

    private static bool IsNumeric(char c) => IsDigit(c) || " :%٪/٫،.".Contains(c);

    internal static bool IsNumber(string s) => s.Any(IsDigit) && s.All(IsNumeric);

    // A slash can vanish even when both values were read. Look for a
    // separated rising stroke and account for every digit on the line.
    internal static TextLine? ReadCounter(SKBitmap piece, string original, float confidence) =>
        AsLine(SpacedCounter(Measure(piece, CounterContrast), original), confidence);

    private static string? SpacedCounter(List<Glyph> glyphs, string text)
    {
        if (glyphs.Count is < 3 or > 12 || !text.All(c => IsDigit(c) || c is ' ' or '/')) return null;
        string compact = text.Replace(" ", "");
        int height = glyphs.Max(g => g.Bottom) - glyphs.Min(g => g.Top) + 1;
        int slash = glyphs.FindIndex(g => g.Slash);
        if (slash < 0 || !HasSideGaps(glyphs, slash, height) || glyphs[slash].Bottom - glyphs[slash].Top < height * 0.7 ||
            slash != glyphs.FindLastIndex(g => g.Slash)) return null;
        if (compact.Length + 1 == glyphs.Count && !compact.Contains('/'))
            compact = compact.Insert(slash, "/");
        if (compact.Length != glyphs.Count || compact[slash] != '/' || compact.LastIndexOf('/') != compact.IndexOf('/'))
            return null;
        for (int i = 0; i < glyphs.Count; i++)
        {
            var g = glyphs[i];
            int h = g.Bottom - g.Top + 1;
            if (g.Gap >= height * 0.22 || (compact[i] == '٠' ? h > height * 0.52 : h * 3 < height))
                return null;
        }
        return compact.Replace("/", " / ");
    }

    internal static TextLine? Read(TextRecognizer recognizer, SKBitmap piece, string original, float originalScore)
    {
        var glyphs = Measure(piece);
        // The soft edges of two digits may overlap. Use a higher contrast
        // projection only to verify counters, keeping faint zeros elsewhere.
        List<Glyph>? counter = null;
        string? Counter(string text) => SpacedCounter(counter ??= Measure(piece, CounterContrast), text);

        if (glyphs.Any(g => g.Slash) && Counter(original) is { } spaced && spaced != original)
            return AsLine(spaced, originalScore);
        if (glyphs.Count is < 2 or > 12 || glyphs.Count <= original.Count(c => c != ' '))
            return null;

        int top = glyphs.Min(g => g.Top), bottom = glyphs.Max(g => g.Bottom);
        int height = bottom - top + 1;
        if (height < 7) return null;
        int margin = Math.Max(2, height / 8);
        using var strip = new SKBitmap();
        if (!piece.ExtractSubset(strip, new SKRectI(0, Math.Max(0, top - margin), piece.Width,
                Math.Min(piece.Height, bottom + 1 + margin)))) return null;
        int width = glyphs.Count == 2 || glyphs.Any(g => g.Gap >= height * 0.22)
            ? piece.Width * 2 : piece.Width * 3 / 2;
        using var wide = strip.Resize(new SKSizeI(width, strip.Height), OnnxOcrEngine.NetworkSampling);
        var result = TryRead(wide);
        if (result is null) return TryRead(strip);
        // Stretching a small progress counter can change a digit next to a
        // slash. Require the unscaled strip to agree on a weak new fraction.
        if (!original.Contains('/') && result.Chars is { } chars && chars.Contains("/") && result.CharScores![0] < 0.88f)
        {
            var check = RecognizerLines.Read(recognizer, [strip])[0];
            string other = string.Concat(check.Chars ?? []);
            string value = string.Concat(chars);
            if (value.Replace(" ", "") != other.Replace(" ", "") && Counter(other) != value) return null;
        }
        return result;

        TextLine? TryRead(SKBitmap? image)
        {
            if (image is null) return null;
            var line = RecognizerLines.Read(recognizer, [image])[0];
            if (line.CharScores is not { Length: > 0 } scores || line.Chars?.Length != scores.Length)
                return null;
            float confidence = scores.Average();
            var candidate = string.Concat(line.Chars).Trim();
            if (confidence >= 0.8f && candidate.Contains('/') && Retains(original, candidate) &&
                Counter(candidate) is { } verified) return AsLine(verified, confidence);
            var text = Restore(original, candidate, glyphs, confidence);
            return AsLine(text, confidence);
        }
    }

    // Even a confident isolated reading can flatten ١١:٠٠ to ١١٠٠.
    // Account for every visible symbol before inserting a whole new value.
    internal static TextLine? ConfirmMissing(SKBitmap piece, string candidate, float confidence,
        TextRecognizer? verify = null)
    {
        var glyphs = Measure(piece);
        if (glyphs.Count is < 2 or > 12) return null;
        var value = Restore(candidate, candidate, glyphs, confidence);
        if (verify is not null)
        {
            // Only accept a weak reading if the ink needs no extra symbols
            // and a tighter crop independently gives exactly the same digits.
            using var strip = new SKBitmap();
            if (value != candidate || !ArabicWordReread.TrimRows(piece, strip) || strip.Height == piece.Height)
                return null;
            var check = RecognizerLines.Read(verify, [strip])[0];
            if (check.CharScores is not { Length: > 0 } scores || scores.Average() < MinConfidence ||
                string.Concat(check.Chars ?? []).Trim() != candidate) return null;
        }
        return AsLine(value, confidence);
    }

    private static TextLine? AsLine(string? text, float confidence) => text is null ? null : new TextLine
    {
        Chars = text.Select(c => c.ToString()).ToArray(),
        CharScores = Enumerable.Repeat(confidence, text.Length).ToArray(),
    };

    internal readonly record struct Glyph(int Left, int Right, int Top, int Bottom, int Gap, bool Slash = false);

    private static bool HasSideGaps(List<Glyph> glyphs, int i, int height) =>
        i > 0 && i + 1 < glyphs.Count && glyphs[i].Left - glyphs[i - 1].Right > height * 0.32 &&
        glyphs[i + 1].Left - glyphs[i].Right > height * 0.32;

    // A missing span can be recovered as one unspaced token. Preserve a visible
    // separator only when every label maps to one glyph. Leave tight fractions,
    // dates and mixed tokens in their original order.
    internal static bool HasSpacedSlash(SKBitmap piece, string text)
    {
        int slash = text.IndexOf('/');
        if (slash <= 0 || slash == text.Length - 1 || slash != text.LastIndexOf('/') ||
            !text.All(c => char.IsAsciiDigit(c) || c == '/')) return false;

        var glyphs = Measure(piece);
        return glyphs.Count == text.Length &&
            HasSideGaps(glyphs, slash, glyphs.Max(g => g.Bottom) - glyphs.Min(g => g.Top) + 1);
    }

    // A clock's colon consists of two dots, an Arabic-Indic zero of a single
    // centred dot. The recognition can skip either. Only use the extra ink when
    // the digits the line did see are still there in the same order.
    internal static string? Restore(string original, string candidate, List<Glyph> glyphs, float confidence)
    {
        if (confidence < MinConfidence || !IsNumber(candidate) || !IsNumber(original)) return null;
        int top = glyphs.Min(g => g.Top);
        int height = glyphs.Max(g => g.Bottom) - top + 1;
        string read = candidate.Replace(" ", "");
        var text = new System.Text.StringBuilder();
        int at = 0;
        for (int i = 0; i < glyphs.Count; i++)
        {
            var g = glyphs[i];
            int w = g.Right - g.Left + 1, h = g.Bottom - g.Top + 1;
            char detected = at < read.Length ? read[at] : '\0';
            if (g.Gap >= height * 0.22 && w <= height * 0.36 && i > 0 && i < glyphs.Count - 1)
            {
                text.Append(':');
                if (detected is '٠' or ':') at++;
            }
            else if (h <= height * 0.52 && w >= 2 && w >= h * 0.55 && w <= h * 1.55 &&
                     g.Top - top >= height * 0.2 && g.Bottom - top < height * 0.88 &&
                     (i == 0 || g.Left - glyphs[i - 1].Right > 2) &&
                     (i == glyphs.Count - 1 || glyphs[i + 1].Left - g.Right > 2))
            {
                text.Append('٠');
                if (detected == '٠') at++;
            }
            else
            {
                if (detected is '\0' or '٠' or ':') return null;
                bool spaced = HasSideGaps(glyphs, i, height);
                // A slash between two values may be read as a one.
                if (spaced && detected == '١' && !original.Contains('١')) return null;
                if (spaced && detected == '/') text.Append(" / ");
                else
                    text.Append(detected);
                at++;
            }
        }
        if (at != read.Length) return null;
        if (read.Contains('/') && !original.Contains('/') && confidence < 0.8f) return null;
        var result = text.ToString();
        if (result.Count(IsDigit) < 2) return null;
        return Retains(original, result) ? result : null;
    }

    private static bool Retains(string original, string result)
    {
        int pos = 0;
        foreach (char c in original)
        {
            if (c == ' ') continue;
            pos = result.IndexOf(c, pos);
            if (pos < 0) return false;
            pos++;
        }
        return true;
    }

    // The colon between a value and its Arabic label often falls on the
    // label side of the cut. Require two separated dots, never just a gap.
    internal static bool HasLabelColon(SKBitmap piece)
    {
        var glyphs = Measure(piece);
        if (glyphs.Count < 2) return false;
        var mark = glyphs[0];
        int height = glyphs.Max(g => g.Bottom) - glyphs.Min(g => g.Top) + 1;
        int ink = mark.Bottom - mark.Top + 1 - mark.Gap;
        return height >= 8 && mark.Left <= piece.Height * 0.25 &&
            mark.Right - mark.Left + 1 <= height * 0.2 &&
            mark.Gap >= height * 0.15 && mark.Gap <= height * 0.4 &&
            ink >= 2 && ink <= height * 0.35 && glyphs[1].Left > mark.Right + 1;
    }

    private static List<Glyph> Measure(SKBitmap piece, double threshold = 0.48)
    {
        if (piece.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888)) return [];
        int w = piece.Width, h = piece.Height;
        var pixels = piece.GetPixelSpan();
        int gray = 0, darkest = 765, lightest = 0;
        for (int x = 0; x < w; x++)
        {
            gray += Intensity(pixels, x * 4) + Intensity(pixels, (h - 1) * piece.RowBytes + x * 4);
            for (int y = 0; y < h; y++)
            {
                int value = Intensity(pixels, y * piece.RowBytes + x * 4);
                darkest = Math.Min(darkest, value);
                lightest = Math.Max(lightest, value);
            }
        }
        int middle = (darkest + lightest) / 2;
        bool lightInk = gray / (2 * w) < middle;
        var glyphs = new List<Glyph>();
        int left = -1, top = h, bottom = -1;
        int leftTop = 0, rightBottom = 0;
        var rows = new bool[h];
        for (int x = 0; x <= w; x++)
        {
            int low = 765, high = 0;
            if (x < w)
                for (int y = 0; y < h; y++)
                {
                    int value = Intensity(pixels, y * piece.RowBytes + x * 4);
                    low = Math.Min(low, value);
                    high = Math.Max(high, value);
                }
            if (high - low >= Math.Max(120, (lightest - darkest) * threshold))
            {
                for (int y = 0; y < h; y++)
                {
                    int value = Intensity(pixels, y * piece.RowBytes + x * 4);
                    if (lightInk ? value < middle : value > middle) continue;
                    if (left < 0)
                    {
                        left = x;
                        leftTop = y;
                    }
                    rightBottom = y;
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y);
                    rows[y] = true;
                }
            }
            else if (left >= 0)
            {
                int gap = 0, longest = 0;
                for (int y = top; y <= bottom; y++)
                    longest = Math.Max(longest, gap = rows[y] ? 0 : gap + 1);
                // Two strokes sharing a top edge with a single blank pixel
                // between them can be the two sides of one printed digit.
                if (glyphs.Count > 0 && left - glyphs[^1].Right == 2 &&
                    Math.Abs(glyphs[^1].Top - top) <= 1 && bottom - top < (glyphs[^1].Bottom - glyphs[^1].Top) * 0.6)
                    glyphs[^1] = glyphs[^1] with { Right = x - 1 };
                else
                {
                    int width = x - left, height = bottom - top + 1;
                    // On a slash even the highest pixel in the left column
                    // is lower than the lowest pixel in the right column.
                    bool slash = height >= 7 && width >= 3 && width < height * 0.65 &&
                        longest == 0 && leftTop - rightBottom > height * 0.25;
                    glyphs.Add(new Glyph(left, x - 1, top, bottom, longest, slash));
                }
                Array.Clear(rows);
                left = -1;
                top = h;
                bottom = -1;
            }
        }
        return glyphs;

        static int Intensity(ReadOnlySpan<byte> p, int offset) => p[offset] + p[offset + 1] + p[offset + 2];
    }
}
