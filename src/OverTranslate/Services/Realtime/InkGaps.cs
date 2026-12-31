using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

// Contrast can disappear inside a dense stroke or at the flat end of a pixel shadow.
// Complete only missing ink with support from the already masked part of this line.
internal static class InkGaps
{
    internal static void Add(ImageBuffer source, ImageBuffer mask, IReadOnlyList<TranslatedBlock> blocks,
        CancellationToken token)
    {
        for (int b = 0; b < blocks.Count; b++)
        {
            var block = blocks[b];
            if (block.Hidden || block.Untranslated || block.Tilt is not null ||
                string.IsNullOrWhiteSpace(block.TranslatedText)) continue;
            var rows = block.SourceLineBounds;
            for (int i = 0; i < Math.Max(1, rows?.Count ?? 0); i++)
            {
                var row = rows is { Count: > 0 } ? rows[i] : block.Bounds;
                token.ThrowIfCancellationRequested();
                if (!double.IsFinite(row.X + row.Y + row.Width + row.Height) || row.Height is < 12 or > 64 ||
                    row.Width < 2 * row.Height || row.Width * row.Height > 100000 ||
                    row.Left < 0 || row.Top < 0 || row.Right > source.Width || row.Bottom > source.Height) continue;

                var box = Rectangle.FromLTRB((int)Math.Floor(row.Left), (int)Math.Floor(row.Top),
                    (int)Math.Ceiling(row.Right), (int)Math.Ceiling(row.Bottom));
                PixelShadow.Complete(source, mask, box);
                if (row.Height <= 40 && row.Width >= 6 * row.Height)
                    CompleteDenseInk(source, mask, box);
            }
        }
    }

    // Only the first pixel of an enclosed hole can start a search. Use a temporary
    // mark so an open gap or a large component needs no row-sized work buffer.
    private static void CompleteDenseInk(ImageBuffer source, ImageBuffer mask, Rectangle box)
    {
        Span<Point> points = stackalloc Point[160];
        for (int y = box.Top + 2; y < box.Bottom - 2; y++)
        {
            var row = mask.RowSpan(y);
            var above = mask.RowSpan(y - 1);
            var pixels = source.RowSpan(y);
            for (int x = box.Left + box.Height; x < box.Right - box.Height; x++)
            {
                if (row[x] != 0 || row[x - 1] == 0 || above[x] == 0 || above[x - 1] == 0 || above[x + 1] == 0) continue;
                int b = pixels[3 * x], g = pixels[3 * x + 1], r = pixels[3 * x + 2];
                int peak = Math.Max(b, Math.Max(g, r));
                if (peak < 120 || peak - Math.Min(b, Math.Min(g, r)) < 48) continue;

                points[0] = new Point(x, y);
                row[x] = 1;
                int count = 1;
                bool cover = Collect(mask, box, points, ref count) && DenseStroke(source, mask, box, points[..count]);
                foreach (var p in points[..count])
                    mask.RowSpan(p.Y)[p.X] = cover ? (byte)255 : (byte)0;
            }
        }
    }

    private static bool Collect(ImageBuffer mask, Rectangle box, Span<Point> points, ref int count)
    {
        int h = box.Height;
        for (int i = 0; i < count; i++)
        {
            var p = points[i];
            if (p.X < box.Left + h || p.X >= box.Right - h || p.Y < box.Top + 2 || p.Y >= box.Bottom - 2)
                return false;
            for (int y = p.Y - 1; y <= p.Y + 1; y++)
            {
                var row = mask.RowSpan(y);
                for (int x = p.X - 1; x <= p.X + 1; x++)
                {
                    if (row[x] != 0) continue;
                    if (count == points.Length || y < points[0].Y || (y == points[0].Y && x < points[0].X))
                        return false;
                    row[x] = 1;
                    points[count++] = new Point(x, y);
                }
            }
        }
        return count >= 6 && count <= h * h * .21;
    }

    private static bool DenseStroke(ImageBuffer source, ImageBuffer mask, Rectangle box, ReadOnlySpan<Point> points)
    {
        int h = box.Height, left = box.Right, right = box.Left, top = points[0].Y, bottom = top;
        int blue = 0, green = 0, red = 0, flat = 0;
        var first = source.RowSpan(top).Slice(3 * points[0].X, 3);
        foreach (var p in points)
        {
            left = Math.Min(left, p.X);
            right = Math.Max(right, p.X);
            bottom = Math.Max(bottom, p.Y);
            var pixel = source.RowSpan(p.Y).Slice(p.X * 3, 3);
            blue += pixel[0];
            green += pixel[1];
            red += pixel[2];
            if (pixel.SequenceEqual(first)) flat++;
        }
        if (right - left < 2 || bottom - top < 2 || right - left + 1 > h * .52 || bottom - top + 1 > h * .65 ||
            Math.Abs(top + bottom + 1 - box.Top - box.Bottom) > h * .36 || flat >= points.Length * .9) return false;

        blue /= points.Length;
        green /= points.Length;
        red /= points.Length;
        bool Same(int x, int y, int tolerance = 64)
        {
            var pixel = source.RowSpan(y);
            return Math.Abs(pixel[x * 3] - blue) <= tolerance && Math.Abs(pixel[x * 3 + 1] - green) <= tolerance &&
                Math.Abs(pixel[x * 3 + 2] - red) <= tolerance;
        }

        int neighbours = 0, matching = 0;
        foreach (var p in points)
        {
            if (!Same(p.X, p.Y, 38)) return false;
            for (int y = p.Y - 2; y <= p.Y + 2; y += 2)
                for (int x = p.X - 2; x <= p.X + 2; x += 2)
                {
                    if (mask.RowSpan(y)[x] != 255) continue;
                    neighbours++;
                    if (Same(x, y)) matching++;
                }
        }
        if (neighbours < 12 || matching < .88 * neighbours) return false;

        // Demand colour across the top and bottom, and independent strokes of the
        // same ink on both sides. A disk or a bar lacks the repeated width changes.
        int center = (left + right) / 2;
        int Width(int y, int radius)
        {
            int hits = 0;
            for (int x = center - radius; x <= center + radius; x++)
                if (Same(x, y)) hits++;
            return hits;
        }
        // A coloured backdrop showing through a counter, or a frame in the
        // same colour, can satisfy the local checks over the entire line.
        for (int y = Math.Max(0, box.Top - h / 2); y < Math.Min(source.Height, box.Bottom + h / 2); y++)
            if (Width(y, h) > h * 1.5) return false;

        for (int side = -1; side <= 1; side += 2)
        {
            int shoulder = box.Top + (int)Math.Round((h - 1) * .5 + side * h * .32);
            int radius = (int)(h * .26);
            if (Width(shoulder, radius) < (radius * 2 + 1) * .70) return false;
            int nearby = 0;
            for (int d = h; d < 3 * h; d += 2)
            {
                int x = center + side * d;
                if (x < box.Left || x >= box.Right) break;
                for (int y = box.Top + 2; y < box.Bottom - 2; y += 2)
                    if (mask.RowSpan(y)[x] == 255 && Same(x, y)) nearby++;
            }
            if (nearby < h / 2) return false;
        }

        int mid = box.Top + h / 2, limit = (int)(h * .30);
        int last = -1, trend = 0, turns = 0;
        for (int y = mid - limit; y <= mid + limit; y++)
        {
            int width = Width(y, (int)(h * .44));
            if (last >= 0 && width != last)
            {
                int next = Math.Sign(width - last);
                if (trend != 0 && next != trend) turns++;
                trend = next;
            }
            last = width;
        }
        return turns >= 2;
    }
}
