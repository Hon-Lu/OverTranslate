using System.Drawing;
using OverTranslate.Imaging;
using Rect = System.Windows.Rect;

namespace OverTranslate.Services.Realtime;

/// <summary>
/// The glyph height is a font metric, not a crop. Follow strokes across the last
/// rows of a horizontal background without moving the translation or its anchor.
/// All rectangles here are half-open, in physical pixels.
/// </summary>
internal static class RealtimeRowEdges
{
    // Only follow short continuations. A long vertical edge may belong to a
    // panel or a different line. The mask already handles heavy keylines.
    private static int Limit(double height) => Math.Clamp((int)Math.Ceiling(height * .35), 3, 10);

    internal static Rect? DetectedRow(OcrTextBlock block) =>
        block.Tilt is null && block.SourceLineBounds is not { Count: > 1 } &&
        block.LayoutBounds.Height > block.Bounds.Height && block.LayoutBounds.Height <= 2 * block.Bounds.Height &&
        block.LayoutBounds.Contains(block.Bounds) ? block.LayoutBounds : null;

    private static bool Suitable(TranslatedBlock owner, double height) =>
        owner.Tilt is null && !owner.Hidden && !owner.Untranslated && !owner.Bounds.IsEmpty &&
        double.IsFinite(height) && height is >= 10 and <= 85 &&
        owner.Bounds.Width >= height * 1.9 && owner.Bounds.Height <= height * 5 &&
        !string.IsNullOrWhiteSpace(owner.TranslatedText);

    internal static Rectangle? Band(Bitmap frame, Rect surface, TranslatedBlock owner,
        IReadOnlyList<TranslatedBlock> lines, out bool fullWidth)
    {
        fullWidth = false;
        var source = owner.Bounds;
        double height = Math.Min(owner.RenderGlyphHeight ?? source.Height, source.Height);
        if (!Suitable(owner, height) || surface.IsEmpty ||
            !double.IsFinite(surface.X + surface.Y + surface.Width + surface.Height)) return null;

        // A detector row may have been pulled in to size the font. Retain only
        // the vertical room it proves, never infer extra width or join boxes.
        var read = owner.DetectedRow is { } detected && detected.Contains(source) &&
            detected.Height <= source.Height * 2 ? detected : source;
        int left = (int)Math.Ceiling(Math.Max(0, Math.Max(source.Left, surface.Left)));
        int right = (int)Math.Floor(Math.Min(frame.Width, Math.Min(source.Right, surface.Right)));
        int first = (int)Math.Ceiling(Math.Max(0, surface.Top));
        int last = (int)Math.Floor(Math.Min(frame.Height, surface.Bottom));
        if (right - left is < 14 or > 4096 || last - first < 6) return null;

        // A fractional boundary can cut through a physical scanline. Include
        // that row only if its centre belongs to the half-open detection.
        int top = Math.Max(first - Limit(height), (int)Math.Ceiling(Math.Max(read.Top, 0) - .5));
        int bottom = Math.Min(last + Limit(height), (int)Math.Ceiling(Math.Min(read.Bottom, frame.Height) - .5));
        if (top >= first && bottom <= last) return null;
        double middle = source.Top + source.Height / 2;
        foreach (var other in lines)
        {
            if (ReferenceEquals(owner, other)) continue;
            var b = other.Bounds;
            if (b.IsEmpty || b.Left >= surface.Right || b.Right <= surface.Left) continue;
            if (b.Top >= middle) bottom = Math.Min(bottom, (int)Math.Floor(b.Top) - 1);
            else if (b.Bottom <= middle) top = Math.Max(top, (int)Math.Ceiling(b.Bottom) + 1);
            else return null;
        }
        if (top >= first && bottom <= last) return null;

        int radius = Math.Clamp((int)Math.Round(height * .4), 4, 14);
        var area = Rectangle.FromLTRB(Math.Max(0, left - radius), Math.Min(first, top),
            Math.Min(frame.Width, right + radius), Math.Max(last, bottom));
        using var sourcePixels = ImageBuffer.Uninitialized(area.Width, area.Height, PixelType.U8C3);
        RealtimeCpuBackground.Transfer(frame, area, sourcePixels);
        int up = top < first ? Follow(first - 1, top - 1, -1) : first;
        int down = bottom > last ? Follow(last, bottom, 1) + 1 : last;
        // The lower component of a syllable can be separated from the stem.
        // A short trace may finish one *already covered* pixel, never grow
        // into a new scanline on the far side of that gap.
        if (read != source && up == first && top < first - 1 && first - surface.Top >= .5 &&
            Quiet(left, right, top, first - 1))
            up = Follow(first - 1, first - 2, -1, partial: true);
        if (read != source && down == last && bottom > last + 1 && surface.Bottom - last > .5 &&
            Quiet(left, right, last + 1, bottom))
            down = Follow(last, last + 1, 1, partial: true) + 1;
        if (up >= first && down <= last) return null;
        // Do not extend the padding over a caret or a column divider. On a
        // plain margin the whole backing can keep its original rounded corners.
        int inset = Math.Min(6, (right - left) / 10);
        bool clearLeft = Quiet(area.Left, left + inset, up, down);
        bool clearRight = Quiet(right - inset, area.Right, up, down);
        fullWidth = clearLeft && clearRight && surface.Left >= area.Left && surface.Right <= area.Right;
        return Rectangle.FromLTRB(clearLeft ? left : left + inset, up, clearRight ? right : right - inset, down);

        bool Quiet(int from, int to, int y1, int y2)
        {
            int low = 255, high = 0;
            for (int y = y1; y < y2; y++)
            {
                if (y >= first && y < last) continue;
                var row = sourcePixels.RowSpan(y - area.Top);
                for (int x = from; x < to; x++)
                {
                    int value = Light(row, x - area.Left);
                    low = Math.Min(value, low);
                    high = Math.Max(value, high);
                    if (high - low > 24) return false;
                }
            }
            return true;
        }

        int Follow(int edge, int stop, int step, bool partial = false)
        {
            int width = right - left;
            Span<sbyte> before = stackalloc sbyte[width + 2];
            Span<sbyte> current = stackalloc sbyte[width + 2];
            before.Clear();
            current.Clear();
            int margin = Math.Min(width / 5, Math.Max(radius + 6, width / 10));
            int reached = edge - step;
            // Two rows right at the edge may both belong to a neighbouring
            // counter. Trace back into the text, across any empty scanline.
            bool restore = read != source;
            int depth = partial ? 2 : (last - first) / 2;
            if (!restore) depth = Math.Min(depth, Math.Clamp((int)Math.Ceiling(height * .28), 3, 10));
            int start = edge - depth * step;
            for (int y = start; y != stop; y += step)
            {
                var row = sourcePixels.RowSpan(y - area.Top);
                int core = 0, run = 0, firstInk = width, lastInk = 0;
                for (int i = 1; i <= width; i++)
                {
                    int x = left - area.Left + i - 1;
                    int near = Light(row, x - radius / 2) + Light(row, x + radius / 2);
                    int far = Light(row, x - radius) + Light(row, x + radius);
                    int difference = Light(row, x) - (near + far + 2) / 4;
                    int side = Math.Abs(difference) >= 32 ? Math.Sign(difference) : 0;
                    if (y != start && before[i - 1] != side && before[i] != side && before[i + 1] != side)
                        side = 0;
                    current[i] = (sbyte)side;
                    run = side == 0 ? 0 : current[i - 1] != side ? 1 : run + 1;
                    if (run > height * 1.5) return reached;
                    if (side == 0) continue;
                    if (i > margin && i <= width - margin) core++;
                    // A bright stroke also makes its blank neighbours look
                    // dark. They must not contribute to its measured width.
                    if (!restore || step * (y - edge) < 0) continue;
                    int centre = Light(row, x);
                    if (Math.Max(side * (centre - Light(row, x - radius)),
                                side * (centre - Light(row, x - radius / 2))) < 32 ||
                        Math.Max(side * (centre - Light(row, x + radius)),
                                side * (centre - Light(row, x + radius / 2))) < 32) continue;
                    firstInk = Math.Min(firstInk, i);
                    lastInk = i;
                }
                if (core < 2) break;
                if (step * (y - edge) >= 0)
                {
                    // A compressed detection may include a whole icon. Don't
                    // widen its band on the evidence of a single narrow mark.
                    if (restore && lastInk - firstInk < height * (partial ? .4 : 1)) break;
                    reached = y;
                }
                var swap = before;
                before = current;
                current = swap;
            }
            return reached;
        }
    }

    // Only reveal pixels already repaired by the mask. Unlike growing the
    // whole rectangle, these strips cannot show another repair in a gap.
    internal static List<Rectangle>? Repaired(ImageBuffer source, ImageBuffer clean, Rectangle box,
        TranslatedBlock owner, IReadOnlyList<TranslatedBlock> lines)
    {
        var read = owner.Bounds;
        double height = Math.Min(owner.RenderGlyphHeight ?? read.Height, read.Height);
        int left = box.Left + 2, right = box.Right - 2, width = right - left;
        int start = box.Bottom, first = (int)Math.Floor(read.Bottom) - 3;
        if (!Suitable(owner, height) || width is < 14 or > 4096 || first < box.Top ||
            start - first is < 1 or > 12 || source.Size != clean.Size) return null;
        int stop = Math.Min(source.Height, start + Limit(height));
        foreach (var other in lines)
        {
            var b = other.Bounds;
            if (ReferenceEquals(owner, other) || b.IsEmpty || b.Left >= right || b.Right <= left || b.Bottom <= first)
                continue;
            stop = Math.Min(stop, (int)Math.Floor(b.Top) - 1);
        }
        if (stop <= start) return null;

        Span<sbyte> before = stackalloc sbyte[width + 2];
        Span<sbyte> current = stackalloc sbyte[width + 2];
        before.Clear();
        current.Clear();
        List<Rectangle>? strips = null;
        for (int y = first; y < stop; y++)
        {
            var raw = source.RowSpan(y);
            var repaired = clean.RowSpan(y);
            int active = 0, run = 0;
            for (int i = 1; i <= width; i++)
            {
                int x = left + i - 1;
                int difference = Light(raw, x) - Light(repaired, x);
                int side = Math.Abs(difference) >= (y < start ? 32 : 20) ? Math.Sign(difference) : 0;
                run = side == 0 ? 0 : run + 1;
                if (run > Math.Max(16, height * 1.45)) return null;
                if (side != 0 && y > first)
                {
                    int previous = side;
                    side = 0;
                    var above = source.RowSpan(y - 1);
                    for (int j = i - 1; j <= i + 1; j++)
                    {
                        if (before[j] != previous) continue;
                        int a = 3 * (left + j - 1), b = 3 * x;
                        int delta = Math.Abs(above[a] - raw[b]) + Math.Abs(above[a + 1] - raw[b + 1]) +
                            Math.Abs(above[a + 2] - raw[b + 2]);
                        if (delta < 320) { side = previous; break; }
                    }
                }
                current[i] = (sbyte)side;
                if (side != 0) active++;
            }
            if (active == 0 || active > width * .75) break;
            if (y >= start)
            {
                for (int i = 1; i <= width;)
                {
                    if (current[i] == 0) { i++; continue; }
                    int begin = i;
                    while (i <= width && current[i] != 0) i++;
                    strips ??= [];
                    if (strips.Count == 192) return null;
                    strips.Add(new Rectangle(left + begin - 1, y, i - begin, 1));
                }
            }
            var swap = before;
            before = current;
            current = swap;
        }
        if (strips is null) return null;

        // A mask may end halfway through a vertical rule or the counter
        // under a name. Check the last repaired pixel in each column. A
        // strong stroke continuing below the repair is not a complete tail.
        current.Clear();
        for (int i = strips.Count - 1; i >= 0; i--)
        {
            var strip = strips[i];
            int y = strip.Y;
            if (y + 3 >= source.Height) return null;
            for (int x = strip.Left; x < strip.Right; x++)
            {
                if (current[x - left] != 0) continue;
                current[x - left] = 1;
                int tone = Light(source.RowSpan(y), x);
                if (Math.Abs(tone - Light(clean.RowSpan(y), x)) >= 40 &&
                    Math.Abs(tone - Light(source.RowSpan(y + 1), x)) <= 36 &&
                    Math.Abs(tone - Light(source.RowSpan(y + 2), x)) <= 36 &&
                    Math.Abs(tone - Light(source.RowSpan(y + 3), x)) <= 36) return null;
            }
        }
        return strips;
    }

    private static int Light(ReadOnlySpan<byte> row, int x)
    {
        int i = Math.Clamp(x, 0, row.Length / 3 - 1) * 3;
        return (row[i] + 2 * row[i + 1] + row[i + 2]) >> 2;
    }
}
