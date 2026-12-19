using System.Buffers;
using System.Drawing;
using MediaColor = System.Windows.Media.Color;
using MediaColors = System.Windows.Media.Colors;

namespace OverTranslate.Services;

/// <summary>
/// Finds black ink in a white rim, or its inverse, when the rim runs into the picture.
/// Only used where the ordinary colour vote did not separate a body and an outline.
/// </summary>
internal static class MonochromeOutline
{
    private const byte Light = 1, Pure = 2, Exterior = 4, Visited = 8;
    private const int Reach = 7;
    private const int MaxPixels = 1024 * 1024; // At most 5 MiB for the two pooled buffers.

    public static (MediaColor Ink, MediaColor Edge)? Read(PixelWindow window, Rectangle outer, Rectangle inner)
    {
        // A sampling strip through a rotated caption often clips ascenders and descenders.
        // Let them close just beyond the strip. Only pixels inside the strip get a vote.
        var area = Rectangle.Intersect(outer, Rectangle.Inflate(inner, Reach, Reach));
        if ((long)area.Width * area.Height > MaxPixels || !HasBothTones(window, inner))
            return null;

        inner.Offset(-area.X, -area.Y);
        int size = area.Width * area.Height;
        var tags = ArrayPool<byte>.Shared.Rent(size);
        var queue = ArrayPool<int>.Shared.Rent(size);
        try
        {
            var map = new ToneMap(area.Width, area.Height, tags, queue);
            map.Classify(window, area);
            var (dark, light) = map.Measure(inner);
            int pixels = inner.Width * inner.Height;
            if (dark.Convinces(pixels, light)) return (MediaColors.Black, MediaColors.White);
            if (light.Convinces(pixels, dark)) return (MediaColors.White, MediaColors.Black);
            return null;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(queue);
            ArrayPool<byte>.Shared.Return(tags);
        }
    }

    private struct Evidence
    {
        public int Outside, Strokes, Shapes, Hits, Horizontal, Vertical;

        // Require repeated stroke shapes and picture beyond the rim. If both directions
        // have similar support, keep the original choice instead of reversing the ink.
        // Support on just one axis can come from the next line or the edge of a menu row.
        public readonly bool Convinces(int pixels, Evidence opposite) =>
            Outside >= pixels * .075 && Strokes >= pixels * .035
            && Shapes >= 3 && Hits >= Math.Max(15, pixels * .005) && Hits > 2 * opposite.Hits
            && Math.Min(Horizontal, Vertical) >= Hits * .15;
    }

    private readonly struct ToneMap(int width, int height, byte[] tags, int[] queue)
    {
        public void Classify(PixelWindow window, Rectangle area)
        {
            int i = 0;
            for (int y = area.Top; y < area.Bottom; y++)
            {
                for (int x = area.Left; x < area.Right; x++)
                {
                    var c = window.At(x, y);
                    int tag = Bright(c) ? Light : 0;
                    if (Black(c) || White(c)) tag |= Pure;
                    tags[i++] = (byte)tag;
                }
            }

            // A glyph must be an island. The picture beyond the rim reaches the outside
            // of the sample, even where it has exactly the same colour as the ink.
            for (int x = 0; x < width; x++)
            {
                Flood(x, Exterior);
                Flood((height - 1) * width + x, Exterior);
            }
            for (int y = 1; y < height - 1; y++)
            {
                Flood(y * width, Exterior);
                Flood(y * width + width - 1, Exterior);
            }
        }

        public (Evidence Dark, Evidence Light) Measure(Rectangle inner)
        {
            Evidence dark = default, light = default;
            for (int y = inner.Top; y < inner.Bottom; y++)
            {
                for (int x = inner.Left; x < inner.Right; x++)
                {
                    int index = y * width + x;
                    byte tag = tags[index];
                    ref var ink = ref ((tag & Light) == 0 ? ref dark : ref light);
                    if ((tag & Exterior) != 0) ink.Outside++;
                    if ((tag & (Exterior | Visited | Pure)) != Pure) continue;

                    int count = Flood(index, Visited);
                    if (!StrokeShape(count)) continue;

                    int hits = 0;
                    for (int j = 0; j < count; j++)
                    {
                        int p = queue[j];
                        if ((tags[p] & Pure) == 0) continue;
                        int px = p % width, py = p / width;
                        if (!inner.Contains(px, py)) continue;
                        ink.Strokes++;
                        bool horizontal = Across(p, 1, width - 1 - px) || Across(p, -1, px);
                        bool vertical = Across(p, width, height - 1 - py) || Across(p, -width, py);
                        if (horizontal) ink.Horizontal++;
                        if (vertical) ink.Vertical++;
                        if (horizontal || vertical) hits++;
                    }
                    if (hits > 0) ink.Shapes++;
                    ink.Hits += hits;
                }
            }
            return (dark, light);
        }

        // A counter (the hole in an 'o') is also an island. Require elongated strokes
        // or shapes that leave much of their bounding rectangle empty.
        private bool StrokeShape(int count)
        {
            if (count < 7) return false;
            int left = width, top = height, right = 0, bottom = 0;
            for (int j = 0; j < count; j++)
            {
                int px = queue[j] % width, py = queue[j] / width;
                left = Math.Min(left, px);
                right = Math.Max(right, px);
                top = Math.Min(top, py);
                bottom = Math.Max(bottom, py);
            }
            int w = right - left + 1, h = bottom - top + 1;
            return Math.Max(w, h) >= 7 && (Math.Max(w, h) > 3 * Math.Min(w, h) || count < w * h * .6);
        }

        // Across a genuine rim the picture returns to the ink's side of the tonal
        // divide a few pixels away. Ordinary dark text on white has no such return.
        private bool Across(int start, int step, int length)
        {
            int tone = tags[start] & Light;
            bool rim = false;
            for (int j = 1; j <= Math.Min(Reach, length); j++)
            {
                int tag = tags[start + j * step];
                if ((tag & Light) != tone) rim |= (tag & Pure) != 0;
                else if (rim) return (tag & Exterior) != 0;
            }
            return false;
        }

        // Mark one four-connected component, retaining its pixels for the shape test.
        private int Flood(int start, byte flag)
        {
            if ((tags[start] & flag) != 0) return 0;
            int tone = tags[start] & Light;
            int head = 0, tail = 0;
            Add(start, flag, tone, ref tail);
            while (head < tail)
            {
                int p = queue[head++];
                int x = p % width;
                if (x > 0) Add(p - 1, flag, tone, ref tail);
                if (x < width - 1) Add(p + 1, flag, tone, ref tail);
                if (p >= width) Add(p - width, flag, tone, ref tail);
                if (p + width < width * height) Add(p + width, flag, tone, ref tail);
            }
            return tail;
        }

        private void Add(int p, byte flag, int tone, ref int tail)
        {
            if ((tags[p] & (Light | flag)) != tone) return;
            tags[p] |= flag;
            queue[tail++] = p;
        }
    }

    private static bool Black(Color c) => c.R <= 24 && c.G <= 24 && c.B <= 24;
    private static bool White(Color c) => c.R >= 231 && c.G >= 231 && c.B >= 231;
    private static bool Bright(Color c) => c.R + c.G + c.B >= 384;

    // Keep uniform pages and ordinary labels on the existing path. Only inspect
    // components if there are two tones and both inks on a sparse staggered grid.
    private static bool HasBothTones(PixelWindow window, Rectangle inner)
    {
        if (Math.Min(inner.Width, inner.Height) < 7) return false;

        int dark = 0, light = 0, samples = 0;
        for (int x = inner.Left; x < inner.Right; x += 4)
        {
            Sample(x, inner.Top);
            Sample(x, inner.Bottom - 1);
        }
        for (int y = inner.Top; y < inner.Bottom; y += 4)
        {
            Sample(inner.Left, y);
            Sample(inner.Right - 1, y);
        }
        if (Math.Max(dark, light) > samples * .85) return false;

        dark = light = samples = 0;
        int bright = 0;
        for (int y = inner.Top; y < inner.Bottom; y += 4)
            for (int x = inner.Left + (((y - inner.Top) >> 2) & 3); x < inner.Right; x += 4)
                if (Sample(x, y)) bright++;

        return Math.Min(dark, light) >= Math.Max(3, samples * .025)
            && Math.Min(bright, samples - bright) >= samples * .16;

        bool Sample(int x, int y)
        {
            var c = window.At(x, y);
            if (Black(c)) dark++;
            if (White(c)) light++;
            samples++;
            return Bright(c);
        }
    }
}
