using RapidOcrNet;
using SkiaSharp;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// Recheck a short, uncertain run in a small Arabic line. A missed key name can
/// produce several plausible Arabic labels, so word length alone is not enough.
/// </summary>
internal static class ArabicWordReread
{
    internal static bool ShouldRead(string original, float mean, float lowest) =>
        original.Length is >= 1 and <= 8 && (mean < 0.89f || lowest < 0.7f) &&
        original.Any(ArabicReadingOrder.IsLetter) &&
        original.All(c => ArabicReadingOrder.IsLetter(c) || char.IsAsciiLetter(c));

    internal static TextLine Read(TextRecognizer recognizer, SKBitmap piece, string original,
        float mean, float lowest)
    {
        // Tighten the vertical bounds for a likely key or a single uncertain
        // glyph. Keep the surrounding context when letters may be missing.
        bool trim = original.Length <= 2 || mean < 0.7f || original.Any(char.IsAsciiLetter) ||
            lowest < 0.7f && mean >= 0.86f;
        using var strip = new SKBitmap();
        var source = trim && TrimRows(piece, strip) ? strip : piece;
        using var wide = source.Resize(new SKSizeI(source.Width * 7 / 5, source.Height), OnnxOcrEngine.NetworkSampling);
        return RecognizerLines.Read(recognizer, [wide ?? source])[0];
    }

    internal static bool TrimRows(SKBitmap piece, SKBitmap strip)
    {
        int top = piece.Height, bottom = -1;
        var pixels = piece.GetPixelSpan();
        for (int y = 0; y < piece.Height; y++)
        {
            int low = 765, high = 0;
            for (int x = 0; x < piece.Width; x++)
            {
                int p = y * piece.RowBytes + x * 4;
                int value = pixels[p] + pixels[p + 1] + pixels[p + 2];
                low = Math.Min(low, value);
                high = Math.Max(high, value);
            }
            if (high - low < 300) continue;
            top = Math.Min(top, y);
            bottom = y;
        }
        return bottom - top >= 6 && piece.ExtractSubset(strip, new SKRectI(0,
            Math.Max(0, top - 2), piece.Width, Math.Min(piece.Height, bottom + 3)));
    }

    // A single low-confidence consonant may have been read with an extra
    // dot. Protect letters with hamza or madda and all combining marks.
    internal static bool CanResolve(string old, string text, ReadOnlySpan<float> before, ReadOnlySpan<float> after)
    {
        if (old.Length != text.Length || old.Length < 3 || old.Length != before.Length ||
            after.Length != before.Length || !text.All(ArabicReadingOrder.IsLetter)) return false;
        int changes = 0;
        for (int j = 0; j < old.Length; j++)
        {
            if (old[j] == text[j]) continue;
            if (++changes != 1 || before[j] >= 0.7f || after[j] < 0.9f || !ArabicReadingOrder.IsLetter(old[j]) ||
                old[j] is >= '\u0622' and <= '\u0626') return false;
        }
        return changes == 1;
    }

    // A longer Arabic reading must retain every original letter in sequence.
    // Exclude repeated edge letters where a neighbouring label may overlap.
    internal static bool CanRepair(string original, string candidate, float first, float again)
    {
        if (original.Length == 0 || !original.Any(ArabicReadingOrder.IsLetter) ||
            original.Any(char.IsDigit) || again < 0.86f || again < first + 0.025f) return false;
        if (candidate.Length >= 3 && candidate.All(char.IsAsciiLetterOrDigit) && candidate.Any(char.IsAsciiLetter))
            return again >= 0.94f && first < 0.8f && candidate.Length >= original.Length;
        if (original.Length < 2 || candidate.Length <= original.Length || candidate.Length > original.Length + 2 ||
            !candidate.All(ArabicReadingOrder.IsLetter)) return false;
        if (candidate[0] == candidate[1] && candidate[0] == original[0] ||
            candidate[^1] == candidate[^2] && candidate[^1] == original[^1]) return false;
        int pos = 0;
        foreach (char c in original)
        {
            pos = candidate.IndexOf(c, pos);
            if (pos < 0) return false;
            pos++;
        }
        return true;
    }
}
