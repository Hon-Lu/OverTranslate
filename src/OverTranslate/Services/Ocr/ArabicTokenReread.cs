using RapidOcrNet;
using SkiaSharp;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// An Arabic line can have no labels at all over an English key name or a counter.
/// Consult the same recogniser on separated runs of ink. Only accept a confident
/// reading in a gap or in place of an uncertain fragment.
/// </summary>
internal static class ArabicTokenReread
{
    internal static TextLine? Read(TextRecognizer recognizer, SKBitmap crop, TextLine line,
        SKBitmap source, SKPointI[] points)
    {
        float score = line.CharScores is { Length: > 0 } scores ? scores.Average() : 0;
        // A standalone counter has no Arabic word to anchor a token reread.
        // Recover only the separator, without another inference.
        if (line.Chars is { Length: >= 2 and <= 15 } labels &&
            labels.Any(s => s.Length == 1 && ArabicNumberReread.IsDigit(s[0])) && !labels.Any(IsArabicLetter))
            return ArabicNumberReread.ReadCounter(crop, string.Concat(labels), score);

        // A tall line (calligraphy or stacked vowel marks) can shrink several
        // letters into a single recognition column at the model's fixed height.
        // Spend one wider reading only on weak results. Never lower the floor.
        if (score >= 0.82f) return ReadTokens(recognizer, crop, line);

        // Large compact lines are sensitive to the detector's varying margins.
        // Use the original strokes for the existing retry, without adding a pass.
        using var trimmed = crop.Height >= 2 * RecognizerLines.InputHeight && crop.Width <= crop.Height * 4
            ? TrimLargeLine(source, points) : null;
        var input = trimmed ?? crop;
        var wider = ReadWide(recognizer, input, line, score, trimmed is not null);
        // Token positions are relative to the image that produced them.
        return ReadTokens(recognizer, wider is null ? crop : input, wider ?? line) ?? wider;
    }

    private static SKBitmap? TrimLargeLine(SKBitmap source, SKPointI[] points)
    {
        if (ArabicInk.HorizontalBounds(points) is not { } rect) return null;
        // Allow for a clipped end stroke, but do not expand into the rows above or below.
        rect.Inflate(rect.Height / 16, 0);
        rect.Intersect(new SKRectI(0, 0, source.Width, source.Height));
        using var line = new SKBitmap();
        if (!source.ExtractSubset(line, rect) || ArabicInk.ContentBounds(line) is not { } bounds) return null;
        var result = new SKBitmap();
        if (line.ExtractSubset(result, bounds)) return result;
        result.Dispose();
        return null;
    }

    internal static SKBitmap? Widen(SKBitmap crop, bool fromSource)
    {
        int width = (int)(crop.Width * 1.8);
        const int height = RecognizerLines.InputHeight;
        int columns = (int)(width * ((float)height / crop.Height));

        // Only use mipmaps when even the widened line shrinks by at least
        // half on both axes. Otherwise smoothing can erase a letter's dots.
        if (fromSource && columns * 2 <= crop.Width && height * 2 <= crop.Height)
            return crop.Resize(new SKSizeI(columns, height),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));

        return crop.Resize(new SKSizeI(width, crop.Height), OnnxOcrEngine.NetworkSampling);
    }

    private static TextLine? ReadWide(TextRecognizer recognizer, SKBitmap crop, TextLine line, float score, bool fromSource)
    {
        if (crop.Height < 10 || crop.Width < crop.Height * 1.5 || crop.Width > crop.Height * 30) return null;

        // Only widen dense, small lines when the original score is very low.
        if (crop.Width > crop.Height * 14 && (crop.Height > 32 || score >= 0.75f)) return null;
        string text = string.Concat(line.Chars ?? []);
        int letters = text.Count(ArabicReadingOrder.IsLetter);
        if (text.Any(char.IsDigit) || (letters == 0 && !string.IsNullOrWhiteSpace(text))) return null;

        using var wide = Widen(crop, fromSource);
        if (wide is null) return null;
        var other = RecognizerLines.Read(recognizer, [wide])[0];
        if (other.CharScores is not { Length: > 0 } again || other.Chars?.Length != again.Length ||
            again.Average() < Math.Max(letters == 0 ? 0.84f : 0.65f, score + 0.05f))
            return null;
        string candidate = string.Concat(other.Chars);
        if (candidate.Count(ArabicReadingOrder.IsLetter) < Math.Max(3, letters) || candidate.Any(char.IsDigit) ||
            (score >= 0.6f && text.Contains(' ') && !candidate.Contains(' ')) ||
            (text.Any(char.IsAsciiLetter) &&
             !text.Where(char.IsAsciiLetter).SequenceEqual(candidate.Where(char.IsAsciiLetter))))
            return null;
        // A more confident set of vowel marks alone is not evidence for
        // changing the consonants of a word the first pass already read.
        if (score >= 0.6f && text.Any(c => c is >= '\u064B' and <= '\u065F') &&
            !text.Where(ArabicReadingOrder.IsLetter).SequenceEqual(candidate.Where(ArabicReadingOrder.IsLetter)))
            return null;
        return other;
    }

    private static bool IsArabicLetter(string s) =>
        s.Length > 0 && ArabicReadingOrder.IsLetter(s[0]);

    private const int MaxTokenAttempts = 4;
    private const double MinTokenConfidence = 0.88;

    private static TextLine? ReadTokens(TextRecognizer recognizer, SKBitmap crop, TextLine line)
    {
        if (line.Chars is not { Length: > 0 } chars || line.CharScores is not { } scores ||
            line.CharCols is not { } columns || columns.Length != chars.Length || scores.Length != chars.Length ||
            line.ColCount <= 0 || crop.Width < crop.Height * 2 || crop.Height < 10 ||
            !chars.Any(IsArabicLetter))
            return null;

        var boundaries = Cuts(crop, out var spaces);
        if (boundaries.Count is < 3 or > 32) return null;
        ArabicNumberReread.JoinDigits(boundaries, chars, columns, (double)crop.Width / line.ColCount);
        // The CTC columns describe the original crop, before logical ordering.
        // Keep the first reading when there is no clear gap or weak fragment.
        var result = new List<string>(chars.Length);
        var weights = new List<float>(chars.Length);
        double Center(int i) => (columns[i] + 0.5) * crop.Width / line.ColCount;
        int next = 0, attempts = 0, copied = 0, weakAttempts = 0;
        double minSpacing = crop.Height <= 24 ? 0.45 : 0.25;
        for (int k = 1; k < boundaries.Count; k++)
        {
            int x = boundaries[k - 1], end = boundaries[k];
            // Keep a wide word space the recognizer omitted only between
            // substantial Arabic runs. A larger label gap can be a missing
            // number or key name, handled separately below.
            if (next >= 2 && next + 1 < chars.Length && spaces.Contains(x) &&
                IsArabicLetter(chars[next - 2]) && IsArabicLetter(chars[next - 1]) &&
                IsArabicLetter(chars[next]) && IsArabicLetter(chars[next + 1]) &&
                Center(next) - Center(next - 1) >= minSpacing * crop.Height &&
                Center(next) - Center(next - 1) <= crop.Height)
            {
                CopyUntil(next);
                if (result.Count > 0 && result[^1] != " ")
                {
                    result.Add(" ");
                    weights.Add(Math.Min(scores[next - 1], scores[next]));
                }
            }
            int first = next;
            while (next < chars.Length && Center(next) < end) next++;
            // One omitted span may contain several words, or a value and a separator.
            // Read it together when there are no labels between the cuts.
            while (first < next && chars[first] == " ") first++;
            while (first == next && k + 1 < boundaries.Count &&
                   (next == chars.Length || Center(next) >= boundaries[k + 1]) &&
                   boundaries[k + 1] - x <= crop.Height * 6)
                end = boundaries[++k];
            int last = next;
            while (last > first && chars[last - 1] == " ") last--;
            // A label next to a space can fall just beyond the cut. Keep the
            // neighbouring word intact when only its last letter crossed over.
            if (last - first > 2 && chars[first + 1] == " " && IsArabicLetter(chars[first])) first += 2;
            if (last - first > 2 && chars[last - 2] == " " && IsArabicLetter(chars[last - 1])) last -= 2;
            double width = (double)(end - x) / crop.Height;
            if (width is < 0.65 or > 7) continue;
            var old = string.Concat(chars[first..last]);
            bool number = ArabicNumberReread.IsNumber(old);
            float localScore = 0, lowest = 1;
            for (int i = first; i < last; i++)
            {
                localScore += scores[i];
                lowest = Math.Min(lowest, scores[i]);
            }
            if (last > first) localScore /= last - first;
            bool weak = !number && crop.Height <= 36 && crop.Width < crop.Height * 17 &&
                ArabicWordReread.ShouldRead(old, localScore, lowest);
            if (!number && !weak && (old.Count(ArabicReadingOrder.IsLetter) > 2 ||
                old.Length >= width * 1.6 && !old.Any(char.IsAsciiLetterOrDigit))) continue;
            if (old.Length > 0 && old.All(char.IsAsciiLetterOrDigit) &&
                old.Length > width * 2.25 && localScore >= 0.97f)
                continue;
            // A weak word must not consume the retries reserved for missing
            // tokens or counters elsewhere in the line.
            if (weak ? ++weakAttempts > 4 : ++attempts > MaxTokenAttempts) continue;

            using var piece = new SKBitmap();
            if (!crop.ExtractSubset(piece, new SKRectI(x, 0, end, crop.Height))) continue;
            TextLine? word;
            if (number) word = ArabicNumberReread.Read(recognizer, piece, old, localScore);
            else if (weak) word = ArabicWordReread.Read(recognizer, piece, old, localScore, lowest);
            else word = RecognizerLines.Read(recognizer, [piece])[0];
            if (word is null) continue;
            var text = string.Concat(word.Chars ?? []).Trim();
            if (word.CharScores is not { Length: > 0 } again || word.Chars?.Length != again.Length)
                continue;
            float confidence = again.Average();
            // A Latin word can collapse to one Arabic letter on the whole line.
            // Only reconsider a rejected reading. A tighter crop must independently
            // spell the same word and clear the normal threshold within this line's budget.
            if (!weak && confidence < MinTokenConfidence && attempts < MaxTokenAttempts &&
                old.Length == 1 && IsArabicLetter(old) && text.Length >= 2 && text.All(char.IsAsciiLetter))
            {
                attempts++;
                word = ArabicWordReread.Read(recognizer, piece, old, localScore, lowest);
                if (word.CharScores is not { Length: > 0 } retry || word.Chars?.Length != retry.Length ||
                    string.Concat(word.Chars).Trim() != text) continue;
                again = retry;
                confidence = again.Average();
            }
            if (IsMissingNumber(old, text))
            {
                bool verify = !CanReplace(old, text, confidence);
                if (verify && (confidence < ArabicNumberReread.MinConfidence || ++attempts > MaxTokenAttempts))
                    continue;
                word = ArabicNumberReread.ConfirmMissing(piece, text, confidence, verify ? recognizer : null);
                if (word?.Chars is null || word.CharScores is null) continue;
                again = word.CharScores;
            }
            else if (!number && !CanReplace(old, text, confidence))
            {
                if (!weak) continue;
                if (!ArabicWordReread.CanRepair(old, text, localScore, confidence) &&
                    !ArabicWordReread.CanResolve(old, text, scores.AsSpan(first, last - first), again)) continue;
                // An adjacent label can be just outside the cut. Do not
                // insert the same letter twice across that boundary.
                if (text.Length > old.Length && text.All(ArabicReadingOrder.IsLetter) &&
                    (last < chars.Length && chars[last] == word.Chars[^1] ||
                     first > 0 && chars[first - 1] == word.Chars[0])) continue;
            }

            CopyUntil(first);
            if (result.Count > 0 && result[^1] != " " && result[^1] != "%" && result[^1] != ":")
            {
                result.Add(" ");
                weights.Add(confidence);
            }
            for (int j = 0; j < again.Length; j++)
            {
                if (word.Chars[j] == " " && (j == 0 || j == again.Length - 1)) continue;
                if (old.Length == 0 && word.Chars[j] == "/" && ArabicNumberReread.HasSpacedSlash(piece, text))
                {
                    result.AddRange([" ", "/", " "]);
                    weights.AddRange([confidence, again[j], confidence]);
                    continue;
                }
                result.Add(word.Chars[j]);
                weights.Add(again[j]);
            }
            if (last < chars.Length && chars[last] != " " && chars[last] != ":" &&
                !(weak && IsArabicLetter(chars[last]) && IsArabicLetter(result[^1]) &&
                  (last + 1 == chars.Length || chars[last + 1] == " ")))
            {
                result.Add(" ");
                weights.Add(confidence);
                if (k + 1 < boundaries.Count && IsArabicLetter(chars[last]) && text.Length > 0 &&
                    char.IsDigit(text[^1]) && text.All(c => char.IsDigit(c) || c is ' ' or '/'))
                {
                    using var label = new SKBitmap();
                    if (crop.ExtractSubset(label, new SKRectI(end, 0, boundaries[k + 1], crop.Height)) &&
                        ArabicNumberReread.HasLabelColon(label))
                    {
                        result.Add(":");
                        weights.Add(confidence);
                    }
                }
            }
            copied = last;
        }

        if (result.Count == 0) return null;
        CopyUntil(chars.Length);
        return new TextLine { Chars = result.ToArray(), CharScores = weights.ToArray() };

        void CopyUntil(int end)
        {
            for (; copied < end; copied++)
            {
                if (chars[copied] == " " && result.Count > 0 && result[^1] == " ") continue;
                result.Add(chars[copied]);
                weights.Add(scores[copied]);
            }
        }
    }

    private static bool IsMissingNumber(string original, string candidate) =>
        original.Length == 0 && candidate.Length is >= 2 and <= 12 && candidate.All(ArabicNumberReread.IsDigit);

    // Short isolated Arabic words can resemble Latin glyphs. Never overwrite a word
    // of three Arabic letters or change one complete number into a different one.
    internal static bool CanReplace(string original, string candidate, float confidence)
    {
        // A whole Arabic-Indic counter can disappear between two recovered
        // words. Only a completely empty span gets this second chance. The
        // caller must still confirm every visible glyph with ConfirmMissing.
        if (IsMissingNumber(original, candidate))
            return confidence >= 0.85f;
        if (confidence < MinTokenConfidence || original.Contains(candidate, StringComparison.Ordinal)) return false;
        if (candidate.Count(char.IsAsciiLetterOrDigit) < 2 ||
            !candidate.All(c => char.IsAsciiLetterOrDigit(c) || ".:/%_-+ ".Contains(c)))
            return false;

        if (original.Length > 0 && original.All(char.IsAsciiLetterOrDigit) &&
            (candidate.Length <= original.Length ||
             original.All(char.IsAsciiDigit) && (!candidate.Contains(original, StringComparison.Ordinal) ||
                                                  candidate.Any(char.IsAsciiLetter))))
            return false;

        int limit = candidate.Length >= 4 && confidence >= 0.96 ? 2 : 1;
        return original.Count(c => c is >= '\u0600' and <= '\u06FF') <= limit;
    }

    // Resizing near the edge of the frame can add a bright or dark strip
    // across all the spaces. Ignore it only when it spans many columns.
    private static bool HasBorder(SKBitmap crop, int row, int offset)
    {
        if (offset == 0) return false;
        var pixels = crop.GetPixelSpan();
        int different = 0;
        for (int x = 0; x < crop.Width; x++)
        {
            int i = row * crop.RowBytes + x * 4, j = i + offset * crop.RowBytes;
            if (Math.Abs(pixels[i] + pixels[i + 1] + pixels[i + 2] -
                pixels[j] - pixels[j + 1] - pixels[j + 2]) > 300) different++;
        }
        return different > crop.Width / 5;
    }

    // Project the vertical contrast in each column. The same gaps separate the
    // words of a dark on light caption and a light on dark one.
    private static List<int> Cuts(SKBitmap crop, out HashSet<int> spaces)
    {
        spaces = [];
        if (crop.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888)) return [];
        var range = new int[crop.Width];
        int peak = 0;
        var pixels = crop.GetPixelSpan();
        int margin = crop.Height <= 36 ? crop.Height / 6 : 0;
        int top = HasBorder(crop, 0, margin) ? margin : 0;
        int bottom = crop.Height - (HasBorder(crop, crop.Height - 1, -margin) ? margin : 0);
        for (int x = 0; x < crop.Width; x++)
        {
            int low = 765, high = 0;
            for (int y = top; y < bottom; y++)
            {
                int p = y * crop.RowBytes + x * 4;
                int value = pixels[p] + pixels[p + 1] + pixels[p + 2];
                low = Math.Min(low, value);
                high = Math.Max(high, value);
            }
            range[x] = high - low;
            peak = Math.Max(peak, range[x]);
        }
        var gaps = new List<(int At, int Width)>();
        int previous = -1, gap = Math.Max(3, (int)Math.Round(crop.Height * 0.14));
        for (int x = 0; x < crop.Width; x++)
        {
            if (range[x] < Math.Max(120, peak * 0.48)) continue;
            if (previous >= 0 && x - previous - 1 >= gap) gaps.Add(((previous + 1 + x) / 2, x - previous - 1));
            previous = x;
        }
        // Small gaps can occur inside a run of digits. Do not split off a narrow
        // glyph at a weaker gap when there is a wider space next to it.
        var cuts = new List<int> { 0 };
        for (int i = 0; i < gaps.Count; i++)
        {
            var (at, width) = gaps[i];
            if ((at < crop.Height * 0.6 || crop.Width - at < crop.Height * 0.6) &&
                width < crop.Height * 0.26)
                continue;
            if (width < crop.Height * 0.2 &&
                (i > 0 && at - gaps[i - 1].At < crop.Height * 0.6 && gaps[i - 1].Width > width ||
                 i + 1 < gaps.Count && gaps[i + 1].At - at < crop.Height * 0.6 && gaps[i + 1].Width > width))
                continue;
            cuts.Add(at);
            if (width >= crop.Height * (crop.Height <= 24 ? 0.18 : 0.21)) spaces.Add(at);
        }
        cuts.Add(crop.Width);
        return cuts;
    }
}
