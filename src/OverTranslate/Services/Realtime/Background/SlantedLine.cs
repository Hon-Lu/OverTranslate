using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

// A narrow oblique rule crossing the short side of a label. Both ends must
// carry the same colour, width and slope for twelve unobscured scan lines.
internal static class SlantedLine
{
    private const int Depth = 12;
    private readonly record struct Run(int Left, int Width)
    {
        public int Center2 => 2 * Left + Width - 1;
    }

    public static unsafe void Apply(ImageBuffer source, ImageBuffer mask, ImageBuffer target,
        Rectangle bounds, CancellationToken token)
    {
        bool down = bounds.Width >= bounds.Height;
        int start = down ? bounds.Top : bounds.Left, end = down ? bounds.Bottom : bounds.Right;
        int first = down ? bounds.Left : bounds.Top, last = down ? bounds.Right : bounds.Bottom;
        int width = down ? source.Width : source.Height, length = down ? source.Height : source.Width;
        int span = end - start;
        if (span < 12 || span > 96 || last - first < 2 * span || last - first > 1536 ||
            start < Depth || end > length - Depth) return;

        int step = down ? source.Stride : 3, side = down ? 3 : source.Stride;
        int ms = down ? mask.Stride : 1, ma = down ? 1 : mask.Stride;
        int ds = down ? target.Stride : 3, da = down ? 3 : target.Stride;
        Span<Run> near = stackalloc Run[16], far = stackalloc Run[16];
        var top = source.Row(0) + (start - 1) * step;
        var bottom = source.Row(0) + end * step;
        int lo = Math.Max(first - span, 3), hi = Math.Min(last + span, width - 8);
        int count = Find(top, side, lo, hi, near);
        if (count == 0) return;
        int others = Find(bottom, side, lo, hi, far);
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var a = near[i];
            var colour = top + a.Left * side;
            for (int j = 0; j < others; j++)
            {
                var b = far[j];
                int delta = b.Center2 - a.Center2;
                if (Math.Abs(delta) < (span + 1) * .24 || Math.Abs(delta) > 2 * (span + 1) ||
                    Math.Abs(a.Width - b.Width) > 1 || Diff(colour, bottom + b.Left * side) > 12) continue;

                double slope = delta * .5 / (span + 1);
                if (!Follows(top, -step, side, width, a, -slope) ||
                    !Follows(bottom, step, side, width, b, slope)) continue;

                // Visible portions inside the box also have a vote. Never connect
                // a pair across a clear break, even if both ends line up.
                int exposed = 0, missing = 0, hole = 0;
                for (int t = 1; t <= span; t++)
                {
                    int x = (int)Math.Round(a.Center2 * .5 + slope * t);
                    var m = mask.Row(0) + (start - 1 + t) * ms + x * ma;
                    if (*m != 0) { hole++; continue; }
                    var p = top + t * step + x * side;
                    exposed++;
                    if (Diff(p, colour) > 24 &&
                        (m[-ma] != 0 || Diff(p - side, colour) > 24) &&
                        (m[ma] != 0 || Diff(p + side, colour) > 24)) missing++;
                }
                if (missing != 0 || hole < 4 || exposed < 3) continue;

                double radius = (a.Width + b.Width) * .25;
                for (int t = 1; t <= span; t++)
                {
                    double center = a.Center2 * .5 + slope * t;
                    for (int x = Math.Max(first, (int)(center - radius)); x < last && x <= center + radius + .5; x++)
                    {
                        int y = start - 1 + t;
                        if (mask.Row(0)[y * ms + x * ma] == 0) continue;
                        double blend = Math.Clamp(radius + .5 - Math.Abs(center - x), 0, 1);
                        var pixel = target.Row(0) + y * ds + x * da;
                        for (int c = 0; c < 3; c++)
                            pixel[c] = (byte)Math.Round(pixel[c] + blend * (colour[c] - pixel[c]));
                    }
                }
                break;
            }
        }
    }

    private static unsafe int Find(byte* row, int side, int lo, int hi, Span<Run> result)
    {
        int n = 0;
        for (int x = lo; x < hi; x++)
        {
            var p = row + x * side;
            if (Diff(p, p - side) < 150 || Diff(p - side, p - 3 * side) > 18) continue;
            int size = 1;
            while (size <= 5 && Diff(p, p + size * side) <= 12) size++;
            if (size > 5 || Diff(p - side, p + size * side) > 22 ||
                Diff(p - side, p + (size + 2) * side) > 22) continue;
            if (n == result.Length) return 0;
            result[n++] = new Run(x, size);
        }
        return n;
    }

    private static unsafe bool Follows(byte* row, int step, int side, int width, Run run, double slope)
    {
        var colour = row + run.Left * side;
        for (int i = 1; i < Depth; i++)
        {
            int x = (int)Math.Round(run.Left + i * slope);
            if (x < 3 || x + run.Width + 2 >= width) return false;
            var p = row + i * step + x * side;
            if (Diff(colour - side, p - 3 * side) > 28 ||
                Diff(colour - side, p + (run.Width + 2) * side) > 28) return false;
            if (Diff(colour, p - side) > 18 && Diff(colour, p) > 18 && Diff(colour, p + side) > 18) return false;
        }
        return true;
    }

    private static unsafe int Diff(byte* a, byte* b) =>
        Math.Abs(a[0] - b[0]) + Math.Abs(a[1] - b[1]) + Math.Abs(a[2] - b[2]);
}
