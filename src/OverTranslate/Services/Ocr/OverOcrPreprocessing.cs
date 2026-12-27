using SkiaSharp;

namespace OverTranslate.Services.Ocr;

/// <summary>Two small-crop cases not covered by the general detector's integer-scale pixel grid.</summary>
internal static class OverOcrPreprocessing
{
    // A native bitmap font has no repeated pixel blocks. Look for a high share of strong
    // adjacent edge pairs (one-pixel strokes) and reject sparsely detailed or noisy scenes.
    internal static bool IsNativePixel(SKBitmap source)
    {
        int width = source.Width, height = source.Height;
        if (width is < 40 or > 1350 || height is < 14 or > 360 || width * height > 150000 ||
            source.ColorType != SKColorType.Bgra8888) return false;

        var raw = source.GetPixelSpan();
        var above = new int[width];
        var prior = new int[width];
        int faint = 0, edges = 0, strong = 0, sharp = 0, pairs = 0;
        for (int y = 0; y < height; y++)
        {
            int left = 0, recent = 0;
            for (int x = 0, i = y * source.RowBytes; x < width; x++, i += 4)
            {
                int value = (29 * raw[i] + 150 * raw[i + 1] + 77 * raw[i + 2] + 128) >> 8;
                int dx = x == 0 ? 0 : Math.Abs(value - left);
                int dy = y == 0 ? 0 : Math.Abs(value - above[x]);
                Count(dx, recent);
                Count(dy, prior[x]);
                recent = dx;
                prior[x] = dy;
                left = above[x] = value;
            }
        }

        return edges >= 96 && strong >= 0.42 * faint && sharp >= 0.12 * edges && pairs * 100 >= 27 * edges &&
               edges >= 0.038 * 2 * width * height && edges <= 0.52 * 2 * width * height;

        void Count(int delta, int previous)
        {
            if (delta > 10) faint++;
            if (delta > 32) edges++;
            if (delta > 143) sharp++;
            if (delta <= 70) return;
            strong++;
            if (previous > 70) pairs++;
        }
    }

    // Find bands of fine strokes using the horizontal second difference. Restrict the
    // colour transform and enlargement to small, quiet backgrounds with 5–10px type.
    internal static PixelArtSmoothing.Reading? FinePrint(SKBitmap source)
    {
        int w = source.Width, h = source.Height;
        if (h is < 12 or > 340 || w is < 48 or > 1280 || w * h > 148000 ||
            source.ColorType != SKColorType.Bgra8888) return null;
        var raw = source.GetPixelSpan();
        var density = new float[h];
        for (int y = 0; y < h; y++)
        {
            var line = raw.Slice(y * source.RowBytes, w * 4);
            float sum = 0;
            int a = line[0] + line[1] + line[2], b = line[4] + line[5] + line[6];
            for (int i = 8; i < line.Length; i += 4)
            {
                int c = line[i] + line[i + 1] + line[i + 2];
                sum += Math.Clamp(Math.Abs(2 * b - a - c) - 120, 0, 255);
                a = b;
                b = c;
            }
            density[y] = sum / (3f * (w - 2));
        }

        var sorted = density.Order().ToArray();
        float lo = sorted[(int)(0.18 * h)], hi = sorted[(int)(0.86 * h)];
        if (hi - lo < 2.7 || lo > 13) return null;
        double cut = Math.Max(Math.Max(lo + 1.5, lo + 0.26 * (hi - lo)), 2.1);
        List<(int Start, int End)> ranges = [];
        for (int i = 0; i < h;)
        {
            if (density[i] <= cut)
            {
                i++;
                continue;
            }
            int start = i++;
            while (i < h && density[i] > cut) i++;
            if (i - start < 2) continue;
            if (ranges.Count > 0 && start - ranges[^1].End <= 1)
                ranges[^1] = (ranges[^1].Start, i);
            else
                ranges.Add((start, i));
        }
        if (ranges.Count == 0) return null;
        var heights = ranges.Select(t => t.End - t.Start).Order().ToArray();
        if (heights[heights.Length / 2] is < 5 or > 10 || heights[^1] > 14 || heights[0] < 3 ||
            heights.Count(z => z is >= 4 and <= 11) < 0.72 * heights.Length || heights.Sum() > 0.81 * h ||
            heights.Length == 1 && (hi < 5 || h > 48)) return null;

        var active = new bool[h];
        foreach (var (start, end) in ranges) Array.Fill(active, true, start, end - start);
        return Enhance(source, active);
    }

    private static PixelArtSmoothing.Reading? Enhance(SKBitmap source, bool[] active)
    {
        // Only suppress colour when one channel extreme separates the strokes from their
        // background more clearly. Otherwise enlarge the original without changing its colour.
        int w = source.Width, h = source.Height;
        var raw = source.GetPixelSpan();
        double[] inner = new double[3], outer = new double[3];
        double background = 0, outside = 0, inside = 0;
        for (int y = 0; y < h; y++)
        {
            var totals = active[y] ? inner : outer;
            int min = 0, max = 0, mean = 0;
            for (int x = 0, j = source.RowBytes * y; x < w; x++, j += 4)
            {
                int a = raw[j], b = raw[j + 1], c = raw[j + 2];
                int gray = (a + b + c) / 3, low = Math.Min(a, Math.Min(b, c)), high = Math.Max(a, Math.Max(b, c));
                if (x != 0)
                {
                    totals[0] += Math.Abs(gray - mean);
                    totals[1] += Math.Abs(low - min);
                    totals[2] += Math.Abs(high - max);
                    if (active[y]) inside++;
                    else
                    {
                        background += gray;
                        outside++;
                    }
                }
                min = low;
                max = high;
                mean = gray;
            }
        }
        if (outside <= 0 || inside <= 0) return null;
        double Contrast(int i) => (inner[i] / inside - outer[i] / outside) / (4 + outer[i] / outside);
        double grayContrast = Contrast(0), dark = Contrast(1), bright = Contrast(2);
        if (grayContrast < 0.20 || outer[0] / outside > 31) return null;
        bool light = background / outside > 130;
        bool useMin = !light && dark > 1.2 * bright && dark >= 0.82 * grayContrast;
        bool useMax = light && bright > 1.2 * dark && bright >= 0.82 * grayContrast;

        using var mask = new SKBitmap(w, h, source.ColorType, source.AlphaType);
        var dst = mask.GetPixelSpan();
        for (int y = 0; y < h; y++)
        for (int x = 0, j = source.RowBytes * y, z = mask.RowBytes * y; x < w; x++, j += 4, z += 4)
        {
            if (useMin || useMax)
                dst[z] = dst[z + 1] = dst[z + 2] = useMin
                    ? Math.Min(raw[j], Math.Min(raw[j + 1], raw[j + 2]))
                    : Math.Max(raw[j], Math.Max(raw[j + 1], raw[j + 2]));
            else
                raw.Slice(j, 3).CopyTo(dst.Slice(z, 3));
            dst[z + 3] = 255;
        }

        var enlarged = mask.Resize(new SKSizeI(w * 2, h * 2), new SKSamplingOptions(new SKCubicResampler(0, 0.5f)));
        return new PixelArtSmoothing.Reading(enlarged, 2, 2);
    }
}
