using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

// Recover a tilted divider only when both ends show the same two distinct
// panels and all exposed pixels agree. A rule over a single background may
// actually stop inside the label. Leave it to the ordinary repair.
internal static class PartitionLine
{
    private const int Samples = 12;
    private const int Margin = 20;

    private struct Section
    {
        public int Position;
        public double Center;
    }

    public static unsafe ImageBuffer? TryRepair(ImageBuffer source, ImageBuffer mask, Rectangle b, CancellationToken token, ImageBuffer? destination = null)
    {
        bool vertical = b.Height > b.Width;
        int start = vertical ? b.Top : b.Left, end = vertical ? b.Bottom : b.Right;
        int first = vertical ? b.Left : b.Top, last = vertical ? b.Right : b.Bottom;
        int length = vertical ? source.Height : source.Width;
        int width = vertical ? source.Width : source.Height;
        int span = end - start;
        if (span < 40 || span > 768 || last - first > 200 || span < (last - first) * 2 ||
            start < Samples || end > length - Samples || first < 5 || last > width - 5)
            return null;

        int lo = Math.Max(0, first - Margin), hi = Math.Min(width, last + Margin);
        int along = vertical ? source.Stride : 3, across = vertical ? 3 : source.Stride;
        int ms = vertical ? mask.Stride : 1, ma = vertical ? 1 : mask.Stride;
        var src = source.Row(0);
        var plane = mask.Row(0);
        var firstStrip = src + (start - 1) * along;
        var finalStrip = src + end * along;
        var left = firstStrip + lo * across;
        var right = firstStrip + (hi - 1) * across;
        if (Delta(left, right) < 72 || Delta(left, finalStrip + lo * across) > 24 ||
            Delta(right, finalStrip + (hi - 1) * across) > 24)
            return null;
        Span<Section> lines = stackalloc Section[2 * Samples];
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        int minEnergy = int.MaxValue, maxEnergy = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            int pos = i < Samples ? start - 1 - i : end + i - Samples;
            var row = src + pos * along;
            int energy = 0, sum = 0, a = hi, z = lo;
            for (int j = lo; j < hi - 1; j++)
            {
                byte* x = row + j * across;
                int w = Math.Max(0, Delta(x, x + across) - 18);
                if (w == 0) continue;
                a = Math.Min(a, j); z = j;
                energy += w;
                sum += w * j;
            }
            if (energy < 48 || z - a > 19 || a < lo + 2 || z >= hi - 3) return null;
            minEnergy = Math.Min(minEnergy, energy); maxEnergy = Math.Max(maxEnergy, energy);
            double center = (double)sum / energy + .5;
            lines[i] = new Section { Position = pos, Center = center };
            int dx = pos - start;
            sx += dx; sy += center; sxx += dx * dx; sxy += dx * center;
        }
        if (maxEnergy > 1.7 * minEnergy) return null;
        double slope = (lines.Length * sxy - sx * sy) / (lines.Length * sxx - sx * sx);
        double origin = (sy - slope * sx) / lines.Length;
        if (Math.Abs(slope) > .55 || Math.Abs(slope) * span < 1.8) return null;
        for (int i = 0; i < lines.Length; i++)
        {
            if (Math.Abs(lines[i].Center - (origin + slope * (lines[i].Position - start))) > .60) return null;
        }

        // A hidden step can look like a tilt between the two ends. Require
        // consistent motion within the visible strip at either end as well.
        double motion = 0;
        const int half = Samples / 2;
        for (int i = 0; i < half; i++)
        {
            motion += lines[i].Center - lines[i + half].Center
                + lines[i + Samples + half].Center - lines[i + Samples].Center;
        }
        if (Math.Abs(motion / (2 * half) - half * slope) > .14) return null;

        // Reuse the profile whose subpixel phase is closest at this column.
        // Validation includes the far side of each edge and any unmasked text
        // gaps. The source of every colour remains outside the hole bounds.
        Span<int> donor = stackalloc int[span];
        Span<int> offset = stackalloc int[span];
        int total = 0, count = 0;
        for (int x = start - Samples; x < end + Samples; x++)
        {
            if ((x & 63) == 0) token.ThrowIfCancellationRequested();
            double best = double.MaxValue;
            int pick = 0, shift = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                int pos = lines[i].Position;
                if (x < start && pos < start || x >= end && pos >= end) continue;
                double d = slope * (pos - x);
                int rounded = (int)Math.Round(d);
                double error = Math.Abs(d - rounded);
                if (error >= best) continue;
                best = error; pick = pos; shift = rounded;
            }
            if (x >= start && x < end)
            {
                donor[x - start] = pick;
                offset[x - start] = shift;
            }
            var target = src + x * along;
            var copy = src + pick * along;
            var maskRow = plane + x * ms;
            double center = origin + slope * (x - start);
            for (int y = lo; y < hi; y++)
            {
                if (maskRow[y * ma] != 0) continue;
                int index = Math.Clamp(y + shift, lo, hi - 1);
                int err = Delta(target + y * across, copy + index * across);
                if (err > (Math.Abs(y - center) < 12 ? 215 : 36)) return null;
                total += err; count++;
            }
        }
        if (total > count * 10) return null;
        var result = destination ?? source.Clone();
        int ds = vertical ? result.Stride : 3, da = vertical ? 3 : result.Stride;
        for (int x = start; x < end; x++)
        {
            var target = result.Row(0) + x * ds;
            var copy = src + donor[x - start] * along;
            var maskRow = plane + x * ms;
            for (int y = first; y < last; y++)
            {
                if (maskRow[y * ma] == 0) continue;
                int index = Math.Clamp(y + offset[x - start], lo, hi - 1);
                var d = target + y * da;
                var c = copy + index * across;
                d[0] = c[0]; d[1] = c[1]; d[2] = c[2];
            }
        }
        return result;
    }

    private static unsafe int Delta(byte* a, byte* b) =>
        Math.Abs(a[0] - b[0]) + Math.Abs(a[1] - b[1]) + Math.Abs(a[2] - b[2]);
}
