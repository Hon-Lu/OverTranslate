using System.Buffers;
using SkiaSharp;

namespace OverTranslate.Services.Ocr;

internal static class ArabicInk
{
    internal enum Kind { Fathatan, Shadda, Dot }
    internal readonly record struct Mark(SKRectI Box, Kind Type);

    private static int Intensity(ReadOnlySpan<byte> data, int at) => data[at] + data[at + 1] + data[at + 2];

    private static (int Mid, bool Dark, SKColor Paper)? Contrast(SKBitmap crop, int inset = 0)
    {
        if (crop.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888)) return null;
        int w = crop.Width, h = crop.Height;
        int low = 765, high = 0, darkest = 0, lightest = 0;
        long sum = 0;
        var pixels = crop.GetPixelSpan();
        for (int y = inset; y < h - inset; y++)
        for (int x = 0; x < w; x++)
        {
            int value = Intensity(pixels, y * crop.RowBytes + x * 4);
            if (value < low) { low = value; darkest = y * w + x; }
            if (value > high) { high = value; lightest = y * w + x; }
            sum += value;
        }
        if (high - low < 180) return null;
        int mid = (low + high) / 2;
        bool dark = sum / (w * (h - 2 * inset)) < mid;
        int background = dark ? darkest : lightest;
        return (mid, dark, crop.GetPixel(background % w, background / w));
    }

    // Only read directly from an axis-aligned source region when the line
    // does not need the recognizer's perspective correction.
    internal static SKRectI? HorizontalBounds(SKPointI[] points)
    {
        var rect = new SKRectI(points.Min(p => p.X), points.Min(p => p.Y),
            points.Max(p => p.X), points.Max(p => p.Y));
        return Math.Abs(points[0].Y - points[1].Y) <= rect.Height * 0.24 ? rect : null;
    }

    // Ignore thin fragments from adjacent lines at the detector margins.
    // Measure stroke coverage relative to the ink, not the variable box size.
    internal static SKRectI? ContentBounds(SKBitmap crop)
    {
        int w = crop.Width, h = crop.Height, inset = crop.Height / 16;
        if (Contrast(crop, inset) is not { } contrast) return null;
        var rows = new int[h];
        var cols = new int[w];
        var pixels = crop.GetPixelSpan();
        for (int y = inset; y < h - inset; y++)
        for (int x = 0; x < w; x++)
        {
            int value = Intensity(pixels, y * crop.RowBytes + x * 4);
            if (contrast.Dark ? value <= contrast.Mid : value >= contrast.Mid) continue;
            rows[y]++;
            cols[x]++;
        }
        int peak = Math.Max(rows.Max(), cols.Max());
        // One pixel relative to the strongest projection at recognition height.
        bool Stroke(int count) => count * 48 >= peak;
        int top = Array.FindIndex(rows, Stroke), bottom = Array.FindLastIndex(rows, Stroke) + 1;
        int left = Array.FindIndex(cols, Stroke), right = Array.FindLastIndex(cols, Stroke) + 1;
        if (top <= inset || bottom >= h - inset || left < 0 ||
            bottom - top < h / 2 || right - left < w / 2) return null;
        int pad = (bottom - top) / 16;
        return new SKRectI(Math.Max(0, left - pad), Math.Max(0, top - pad),
            Math.Min(w, right + pad), Math.Min(h, bottom + pad));
    }

    // Isolated strokes above the Arabic baseline. Measure on the source grid:
    // even a one-pixel gap between two strokes is useful at this scale.
    internal static List<Mark> Find(SKBitmap crop, out SKBitmap? copy)
    {
        copy = null;
        if (Contrast(crop) is not { } contrast) return [];
        var (mid, dark, color) = contrast;
        var pixels = crop.GetPixelSpan();
        int w = crop.Width, h = crop.Height;
        int baseline = 0, most = 0;
        var ink = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            int count = 0;
            for (int x = 0; x < w; x++)
            {
                int value = Intensity(pixels, y * crop.RowBytes + x * 4);
                if (dark ? value <= mid : value >= mid) continue;
                ink[y * w + x] = 1;
                count++;
            }
            if (y >= h / 3 && y < h / 3 + h / 2 && count > most)
            {
                baseline = y;
                most = count;
            }
        }

        var queue = ArrayPool<int>.Shared.Rent(ink.Length);
        List<SKRectI> islands;
        try { islands = FindIslands(ink, w, h, baseline, queue); }
        finally { ArrayPool<int>.Shared.Return(queue); }

        var marks = Classify(ink, w, baseline, islands);
        foreach (var mark in marks)
        {
            if (mark.Type == Kind.Dot) continue;
            copy ??= crop.Copy();
            if (copy is null) return [];
            var s = mark.Box;
            copy.Erase(color, s);
            // Include the anti-aliased edge, sparing ink belonging to
            // adjacent letters and the dots that identify them.
            for (int y = s.Top - 1; y <= s.Bottom; y++)
            for (int x = Math.Max(0, s.Left - 1); x <= Math.Min(w - 1, s.Right); x++)
                if (ink[y * w + x] == 0) copy.SetPixel(x, y, color);
        }
        return marks;
    }

    // Eight-connected components keep diagonal strokes together. A component
    // reaching the baseline belongs to the body of a letter.
    private static List<SKRectI> FindIslands(byte[] ink, int w, int h, int baseline, int[] queue)
    {
        var islands = new List<SKRectI>();
        for (int index = 0; index < ink.Length; index++)
        {
            if (ink[index] != 1) continue;
            int l = w, t = h, r = 0, b = 0;
            int tail = 1;
            queue[0] = index;
            ink[index] = 2;
            for (int head = 0; head < tail; head++)
            {
                int x = queue[head] % w, y = queue[head] / w;
                l = Math.Min(l, x);
                r = Math.Max(r, x);
                t = Math.Min(t, y);
                b = Math.Max(b, y);
                for (int row = Math.Max(y - 1, 0); row <= Math.Min(h - 1, y + 1); row++)
                for (int col = Math.Max(x - 1, 0); col <= Math.Min(w - 1, x + 1); col++)
                {
                    int i = row * w + col;
                    if (ink[i] != 1) continue;
                    ink[i] = 2;
                    queue[tail++] = i;
                }
            }
            if (b <= baseline - 3 && t > 0 && baseline - t <= h * 0.6 && r - l <= 8 && b - t <= 5)
                islands.Add(new SKRectI(l, t, r + 1, b + 1));
        }
        return islands;
    }

    private static List<Mark> Classify(byte[] ink, int w, int baseline, List<SKRectI> islands)
    {
        var marks = new List<Mark>();
        foreach (var s in islands)
        {
            // At small sizes the lower stroke can touch the letter below.
            if (s.Width >= 3 && s.Height == 1 && s.Top + 2 < baseline - 1 &&
                s.Left > 0 && s.Right < w && ink[(s.Top + 2) * w + s.Left - 1] == 0 &&
                ink[(s.Top + 2) * w + s.Right] == 0 &&
                !ink.AsSpan((s.Top + 2) * w + s.Left, s.Width).Contains((byte)0))
            {
                marks.Add(new(new SKRectI(s.Left, s.Top, s.Right, s.Top + 3), Kind.Fathatan));
            }
            // Offset dots on ش can have the same spacing as two short
            // strokes. Require at least two columns of shared ink.
            else if (s.Width >= 2 && s.Height <= 2 && islands.Any(a =>
                Math.Abs(a.Top - s.Top) is >= 2 and <= 4 && a.Height <= 2 &&
                Math.Abs(a.Left - s.Left) <= 1 && Math.Abs(a.Right - s.Right) <= 1 &&
                Math.Min(a.Right, s.Right) - Math.Max(a.Left, s.Left) >= 2))
                marks.Add(new(s, Kind.Fathatan));
            else if (s.Width >= 4 && s.Height is 2 or 3)
            {
                // A shadda has prongs above a joined lower edge.
                int top = 0, bottom = 0;
                for (int x = s.Left; x < s.Right; x++)
                {
                    if (ink[s.Top * w + x] != 0) top++;
                    if (ink[(s.Bottom - 1) * w + x] != 0) bottom++;
                }
                if (top < s.Width && bottom >= s.Width / 2)
                    marks.Add(new(s, Kind.Shadda));
            }
            else if (s.Width <= 2 && s.Height <= 3)
                marks.Add(new(s, Kind.Dot));
        }
        return marks;
    }
}
