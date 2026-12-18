using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

internal static partial class CpuTextMask
{
    private const int BrightFace = 200, DarkLimit = 48;

    // The base mask finds contrast. A thick, solid outline can have none
    // at its outer edge. Measure how the dark pixels follow the bright
    // strokes of this line, including their part outside the OCR box.
    // Returns whether the other polarity needs to be checked after
    // the separate light-on-paper pass has finished.
    private static bool CompleteOutline(ImageBuffer gray, ImageBuffer mask, Rectangle box, int spill)
    {
        if (box.Height < 24 || box.Width < 2 * box.Height) return false;
        // A single omitted dot would contaminate the fill even if every letter
        // inside the line were covered. Only continue a verified run at the edge.
        if (spill >= 5 && box.Height <= 112)
        {
            CompleteEllipsis(gray, mask, box, -1);
            CompleteEllipsis(gray, mask, box, 1);
        }

        var area = RimArea(gray, box, spill);
        using var tile = new ImageBuffer(gray, area);
        using var ink = new ImageBuffer(mask, area);
        box.Offset(-area.X, -area.Y);

        var candidates = RimCandidates(tile, ink, box);
        if (candidates.Dark && CompleteRim(tile, ink, box, reversed: false)) return false;
        return candidates.Light;
    }

    private static Rectangle RimArea(ImageBuffer gray, Rectangle box, int spill) =>
        Rectangle.FromLTRB(Math.Max(0, box.Left - spill), Math.Max(0, box.Top - spill),
            Math.Min(gray.Width, box.Right + spill + 1), Math.Min(gray.Height, box.Bottom + spill + 1));

    private static void CompleteInverseOutline(ImageBuffer gray, ImageBuffer mask, Rectangle box, int spill)
    {
        var area = RimArea(gray, box, spill);
        using var tile = new ImageBuffer(gray, area);
        using var ink = new ImageBuffer(mask, area);
        box.Offset(-area.X, -area.Y);
        using var reversed = ImageBuffer.Uninitialized(tile.Size, PixelType.U8C1);
        Arithmetic.Not(tile, reversed);
        CompleteRim(reversed, ink, box, reversed: true);
    }

    private static unsafe bool CompleteRim(ImageBuffer tile, ImageBuffer ink, Rectangle box, bool reversed)
    {
        // Only already detected strokes can seed the distance transform.
        // Zero marks a seed. White scenery outside the line must not seed it.
        using var seeds = ImageBuffer.Uninitialized(tile.Size, PixelType.U8C1);
        seeds.SetTo(255);
        int count = 0;
        for (int y = box.Top; y < box.Bottom; y++)
        {
            byte* row = tile.Row(y), current = ink.Row(y), seed = seeds.Row(y);
            for (int x = box.Left; x < box.Right; x++)
            {
                if (row[x] >= BrightFace && current[x] == 255)
                {
                    seed[x] = 0;
                    count++;
                }
            }
        }
        if (count * 20 < box.Width * box.Height || count * 2 > box.Width * box.Height) return false;
        using var distance = DistanceTransform.Chamfer3(seeds);
        int width = MeasureRim(tile, distance, reversed, out int rim, out bool compact);
        if (width == 0 || HasDarkSides(tile, box, rim)) return false;

        int middle = box.Top + box.Height / 2;
        int edge = Math.Max(box.Height, box.Width / 4);
        int top = FindLimit(tile, middle, -1, edge, rim);
        int bottom = FindLimit(tile, middle, 1, edge, rim);
        if (bottom <= top) return false;
        bool narrow = reversed || compact;
        if (narrow && !HasMissingRim(tile, ink, distance, box, width, rim, top, bottom)) return false;

        // Compact rims are measured in rounded rings. Keep the edge of
        // the last ring, but only add one pixel of antialiasing around it.
        AddRim(tile, ink, distance, width + (compact ? .5f : 0), rim, top, bottom, narrow ? 1 : 2);
        return true;
    }

    // A few isolated corners or the edge of a single rule are not proof
    // that a line has an uncovered outline. Require support on both axes.
    private static unsafe bool HasMissingRim(ImageBuffer tile, ImageBuffer ink, ImageBuffer distance,
        Rectangle box, int width, int rim, int top, int bottom)
    {
        int missing = 0;
        int left = tile.Width, right = -1, first = bottom, last = top;
        for (int y = top; y < bottom; y++)
        {
            byte* line = tile.Row(y), known = ink.Row(y);
            float* d = distance.Row<float>(y);
            for (int x = 0; x < tile.Width; x++)
            {
                if (known[x] != 0 || line[x] > rim || d[x] > width) continue;
                missing++;
                left = Math.Min(x, left);
                right = Math.Max(x, right);
                first = Math.Min(y, first);
                last = y;
            }
        }
        return missing * 12 >= box.Width && right - left >= box.Width / 4 && last - first >= box.Height / 6;
    }

    // Keep the distance transform off plain text and already covered lines.
    private static unsafe (bool Dark, bool Light) RimCandidates(ImageBuffer tile, ImageBuffer ink, Rectangle box)
    {
        // Quarter sampling, at least 5% of each tone.
        int bright = 0, dark = 0;
        for (int y = box.Top; y < box.Bottom; y += 2)
        {
            byte* row = tile.Row(y);
            for (int x = box.Left; x < box.Right; x += 2)
            {
                if (row[x] >= BrightFace) bright++;
                if (row[x] <= DarkLimit) dark++;
            }
        }
        if (Math.Min(bright, dark) * 80 < box.Width * box.Height) return default;

        // A tight box may leave the entire missing rim outside it.
        int missingDark = 0, missingLight = 0;
        for (int y = 0; y < tile.Height; y++)
        {
            byte* row = tile.Row(y), current = ink.Row(y);
            for (int x = 0; x < tile.Width; x++)
            {
                if (current[x] != 0) continue;
                if (row[x] <= DarkLimit) missingDark++;
                if (row[x] >= 255 - DarkLimit) missingLight++;
            }
            if (missingDark >= 8 && missingLight >= 8) break;
        }
        return (missingDark >= 8, missingLight >= 8);
    }

    private static unsafe void AddRim(ImageBuffer tile, ImageBuffer ink, ImageBuffer distance,
        float width, int rim, int top, int bottom, int fringe)
    {
        // Mark the new fringe separately. A pixel reached early
        // by its neighbour still has to contribute its own fringe.
        const byte added = 128;
        for (int y = top; y < bottom; y++)
        {
            byte* row = tile.Row(y), current = ink.Row(y);
            float* d = distance.Row<float>(y);
            for (int x = 0; x < tile.Width; x++)
            {
                if (current[x] == 255 || row[x] > rim || d[x] > width) continue;
                // A horizontal run of contributors casts a single span on each
                // neighbouring row. Merge their overlapping fringes before writing.
                int start = x;
                while (x + 1 < tile.Width && current[x + 1] != 255 &&
                       row[x + 1] <= rim && d[x + 1] <= width) x++;
                for (int v = Math.Max(top, y - fringe); v <= Math.Min(bottom - 1, y + fringe); v++)
                {
                    int dx = fringe - Math.Abs(v - y);
                    int l = Math.Max(0, start - dx), r = Math.Min(tile.Width, x + dx + 1);
                    ink.RowSpan(v)[l..r].Replace((byte)0, added);
                }
            }
        }
        for (int y = top; y < bottom; y++) ink.RowSpan(y).Replace(added, (byte)255);
    }

    private static unsafe int MeasureRim(ImageBuffer tile, ImageBuffer distance, bool reversed,
        out int rim, out bool compact)
    {
        compact = false;
        const int bins = DarkLimit + 1;
        Span<int> histogram = stackalloc int[(FurthestSpill + 1) * bins];
        histogram.Clear();
        Span<int> total = stackalloc int[FurthestSpill + 1], dark = stackalloc int[FurthestSpill + 1];
        total.Clear();
        dark.Clear();
        for (int y = 0; y < tile.Height; y++)
        {
            byte* row = tile.Row(y);
            float* d = distance.Row<float>(y);
            for (int x = 0; x < tile.Width; x++)
            {
                int r = (int)(d[x] + .5f);
                if (r < 2 || r > FurthestSpill) continue;
                total[r]++;
                if (row[x] <= DarkLimit) histogram[r * bins + row[x]]++;
            }
        }

        // Estimate ink from the band 2-4 px from the faces. A global mode
        // would select the scene itself on dark backgrounds. Ignore the
        // lightest fifth of the dark samples, allowing a little codec noise.
        int samples = 0;
        for (int i = 2 * bins; i < 5 * bins; i++) samples += histogram[i];
        int target = (samples * 4 + 4) / 5;
        rim = 0;
        for (; rim < DarkLimit; rim++)
        {
            target -= histogram[2 * bins + rim] + histogram[3 * bins + rim] + histogram[4 * bins + rim];
            if (target <= 0) break;
        }
        // A saturated white rim may be separated from tinted paper by
        // only a few levels. Measure its falloff before tolerating noise.
        if (rim != 0 || !reversed) rim = Math.Min(DarkLimit, rim + 4);
        for (int r = 2; r <= FurthestSpill; r++)
            for (int i = 0; i <= rim; i++) dark[r] += histogram[r * bins + i];

        Span<double> coverage = stackalloc double[FurthestSpill + 1];
        for (int r = 2; r <= FurthestSpill; r++)
            coverage[r] = (double)dark[r] / Math.Max(1, total[r]);

        // Require a substantial inner band and a measurable end. Subtitle
        // outlines fall off sharply, or disappear over several rings when
        // they straddle different backgrounds. A broad dark panel does neither.
        // A compact stroke can fade before ring four. Confirm a strong
        // second ring, a visible third and a clear exterior instead.
        if (total[3] < tile.Width / 2) return 0;
        if (coverage[3] < .60 || coverage[4] < .20)
        {
            if (coverage[2] < .70 || coverage[5] > .10 || coverage[3] < .08) return 0;
            compact = true;
        }
        double drop = 0;
        for (int r = 5; r <= FurthestSpill; r++)
        {
            drop = Math.Max(drop, coverage[r - 2] - coverage[r]);
            if (coverage[r] >= 1.0 / 3) continue;
            int outside = Math.Min(FurthestSpill, r + 2);
            if (total[outside] < tile.Width / 2) return 0;
            // A downsampled outline may fade within ring four. Only accept
            // that thinner band when the dark pixels disappear outside it.
            bool fades = coverage[outside] <= .10 ||
                (outside < FurthestSpill && coverage[outside + 1] <= .05);
            if (!fades && (coverage[4] < .50 || drop < .40)) return 0;

            // Admit dark antialiased pixels only up to the lower decile of
            // the exterior. This keeps a near-black backdrop out of the rim.
            int darker = dark[outside];
            while (rim < (compact ? DarkLimit : DarkLimit / 2))
            {
                darker += histogram[outside * bins + rim + 1];
                if (darker * 10 >= total[outside]) break;
                rim++;
            }
            // For compact or reversed ink stay close to the measured
            // edge. Wide dark outlines retain the existing spill budget.
            if (compact) return coverage[3] < .50 ? 3 : 4;
            return reversed ? r : outside;
        }
        return 0;
    }

    // Scattered dark pixels at the ends are common on moving backgrounds.
    // Look for sustained dark sides on both ends of the subtitle panel.
    private static unsafe bool HasDarkSides(ImageBuffer tile, Rectangle box, int rim)
    {
        int left = 0, right = 0;
        for (int y = box.Top + 1; y < box.Bottom - 1; y++)
        {
            if (OnSide(tile, 0, y, rim)) left++;
            if (OnSide(tile, tile.Width - 1, y, rim)) right++;
        }
        return Math.Min(left, right) * 2 > box.Height;
    }

    // The first long straight boundary above/below the text separates
    // two cases. A dark strip outside the line limits growth at its inner
    // edge. Dark ink towards the centre means the text sits on a panel.
    private static unsafe int FindLimit(ImageBuffer tile, int middle, int step, int edge, int rim)
    {
        for (int y = middle + step; (uint)y < (uint)tile.Height; y += step)
        {
            byte* near = tile.Row(y - step), far = tile.Row(y);
            int run = 0;
            for (int x = 0; x < tile.Width; x++)
            {
                if ((near[x] <= rim) == (far[x] <= rim)) run = 0;
                else if (++run >= edge)
                {
                    if (near[x] <= rim) return step > 0 ? 0 : tile.Height;
                    return step > 0 ? y : y + 1;
                }
            }
        }
        return step > 0 ? tile.Height : 0;
    }

    private static unsafe bool OnSide(ImageBuffer tile, int x, int y, int rim) =>
        tile.Row(y)[x] <= rim && tile.Row(y - 1)[x] <= rim && tile.Row(y + 1)[x] <= rim;

    // Require at least three regularly spaced, round, bright, already masked
    // dots inside the line and one final dot at the predicted position. Bound
    // the extra mask by the existing horizontal guard of the realtime patch.
    private static void CompleteEllipsis(ImageBuffer gray, ImageBuffer mask, Rectangle box, int step)
    {
        if (TerminalDot(gray, mask, box, step, masked: false) is not { } dot) return;
        for (int y = dot.Top; y < dot.Bottom; y++)
            mask.RowSpan(y).Slice(dot.Left, dot.Width).Fill(255);
    }

    // The overall mask contains every neighbour. Recover ownership of an
    // already-masked end dot by the same pitch test, using a small local
    // view of the frame. No full-frame conversion and no mask changes.
    internal static Rectangle? CoveredDot(ImageBuffer image, ImageBuffer mask, CpuTextRegion line, int step)
    {
        double glyph = Math.Max(1, Math.Min(line.GlyphHeight ?? line.Height, line.Height));
        int pad = Math.Clamp((int)Math.Ceiling(glyph * BoxPadding), 2, 4);
        var box = Clip(line.X - pad, line.Y - pad, line.X + line.Width + pad,
            line.Y + line.Height + pad, image.Size);
        if (box.Height is < 24 or > 112 || box.Width < 2 * box.Height || step is not (-1 or 1)) return null;
        int depth = 2 * box.Height;
        var side = Rectangle.FromLTRB(step < 0 ? Math.Max(0, box.Left - 2 * box.Height) : box.Right - depth,
            box.Top, step > 0 ? Math.Min(image.Width, box.Right + 2 * box.Height) : box.Left + depth, box.Bottom);
        using var local = new ImageBuffer(image, side);
        using var marked = new ImageBuffer(mask, side);
        using var gray = ColorConversion.ToGray(local);
        box.Offset(-side.X, -side.Y);
        if (TerminalDot(gray, marked, box, step, masked: true) is not { } dot) return null;
        dot.Offset(side.Location);
        return dot;
    }

    private static Rectangle? TerminalDot(ImageBuffer gray, ImageBuffer mask, Rectangle box, int step, bool masked)
    {
        int h = box.Height, center = box.Top + h / 2;
        int edge = step < 0 ? box.Left : box.Right - 1;
        int start = edge - step * (h + h / 2);
        int stop = Math.Clamp(edge + step * 15, -1, gray.Width);
        for (int y = center - h / 10; y <= center + h / 10; y += 2)
        {
            var row = gray.RowSpan(y);
            int count = 0, previous = 0, pitch = 0, diameter = 0, line = 0;
            for (int x = start; x != stop;)
            {
                if (row[x] < 176) { x += step; continue; }
                int origin = x;
                while (x != stop && row[x] >= 176) x += step;
                int w = Math.Abs(x - origin), mid = origin + step * ((w - 1) / 2);
                // Include the final visible column. Only use a truncated
                // stroke if its measured part overlaps the predicted dot.
                bool clipped = x == stop && (uint)x >= (uint)gray.Width && count >= 3;
                if (clipped)
                {
                    int predicted = previous + step * pitch;
                    if (step * (predicted - origin) > diameter / 2 + 2 ||
                        step * (predicted - x) > 1) break;
                    mid = Math.Clamp(predicted, 0, gray.Width - 1);
                    if (step * (mid - origin) < 0) break;
                }
                if (w < 2 || w > h / 5 || row[mid] < 218) { count = 0; continue; }
                int top = y, bottom = y;
                while (top > y - h / 5 && gray.RowSpan(top - 1)[mid] >= 176) top--;
                while (bottom < y + h / 5 && gray.RowSpan(bottom + 1)[mid] >= 176) bottom++;
                int cy = (top + bottom) / 2, d = bottom - top + 1;
                if (d > h / 5 || d < 3 || (Math.Abs(d - w) > 2 && !(clipped && w < d && w * 3 >= d)) ||
                    gray.RowSpan(top - 2)[mid] > 90 || gray.RowSpan(bottom + 2)[mid] > 90)
                {
                    count = 0;
                    continue;
                }
                int gap = Math.Abs(mid - previous);
                if (count > 0 && (gap < h / 5 || gap > h / 2 || gap < d + 3 ||
                    Math.Abs(cy - line) > 1 || Math.Abs(d - diameter) > 1 ||
                    (count >= 2 && Math.Abs(gap - pitch) > 2))) count = 0;
                if (step * (mid - edge) >= -1)
                {
                    if (count < 3 || (mask.RowSpan(cy)[mid] != 0) != masked) break;
                    int radius = (d + 1) / 2 + 2;
                    int next = mid + step * pitch;
                    if (step * (mid - edge) + radius > 13 ||
                        ((uint)next < (uint)gray.Width && gray.RowSpan(cy)[next] >= 176)) break;
                    int first = step < 0 ? Math.Max(edge - 11, mid - radius) : mid - radius;
                    int last = step > 0 ? Math.Min(edge + 11, mid + radius) : mid + radius;
                    first = Math.Max(0, first);
                    last = Math.Min(gray.Width - 1, last);
                    return Rectangle.FromLTRB(first, top - 2, last + 1, bottom + 3);
                }
                if (mask.RowSpan(cy)[mid] == 0) { count = 0; continue; }
                previous = mid;
                pitch = gap;
                diameter = d;
                line = cy;
                count++;
            }
        }
        return null;
    }
}
