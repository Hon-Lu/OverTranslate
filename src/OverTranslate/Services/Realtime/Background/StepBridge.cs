using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

// A crisp interface between two broad fields can run the long way through
// a caption. Only continue it at matching coordinates, and only inside a
// narrow corridor whose visible samples support the same change.
internal static class StepBridge
{
    public static unsafe void Apply(ImageBuffer source, ImageBuffer mask, ImageBuffer target, Rectangle b, CancellationToken token)
    {
        const int pad = 23, depth = 8;
        Span<int> left = stackalloc int[3 * (2 * pad + 1)];
        Span<int> right = stackalloc int[3 * (2 * pad + 1)];
        for (int pass = 0; pass < 2; pass++)
        {
            bool down = pass == 1;
            int start = down ? b.Top : b.Left, end = down ? b.Bottom : b.Right;
            int first = down ? b.Left : b.Top, last = down ? b.Right : b.Bottom;
            int length = down ? source.Height : source.Width, width = down ? source.Width : source.Height;
            int span = end - start;
            if (span < 64 || span > 768 || last - first > 280 || start < depth || end > length - depth) continue;
            int step = down ? source.Stride : 3, across = down ? 3 : source.Stride;
            int ms = down ? mask.Stride : 1, ma = down ? 1 : mask.Stride;
            int ds = down ? target.Stride : 3, da = down ? 3 : target.Stride;
            byte* near = source.Row(0) + (start - 1) * step;
            byte* far = source.Row(0) + end * step;
            for (int a = Math.Max(first, 14); a < Math.Min(last, width - 14); a++)
            {
                if ((a & 63) == 0) token.ThrowIfCancellationRequested();
                byte* p = near + a * across;
                byte* q = far + a * across;
                if (Diff(p - 3 * across, p + 3 * across) < 185 || Diff(q - 3 * across, q + 3 * across) < 185) continue;
                int edge = Diff(p, p + across) + Diff(q, q + across);
                if (edge < 232 || edge <= Diff(p - across, p) + Diff(q - across, q) ||
                    edge < Diff(p + across, p + 2 * across) + Diff(q + across, q + 2 * across)) continue;
                bool agreed = true;
                for (int k = 0; k < depth && agreed; k++)
                {
                    byte* u = p - k * step;
                    byte* v = q + k * step;
                    for (int j = 3; j <= 9; j += 3)
                    {
                        int offset = j * across;
                        int top = Diff(u - offset, v - offset), bottom = Diff(u + offset, v + offset);
                        if (Diff(u - offset, u + offset) < 166 || Diff(v - offset, v + offset) < 166 ||
                            Math.Min(top, bottom) > 85 || Math.Max(top, bottom) > 385)
                        { agreed = false; break; }
                    }
                    if (Diff(u - 2 * across, u + 2 * across) < 120 || Diff(v - 2 * across, v + 2 * across) < 120)
                        agreed = false;
                }
                if (!agreed) continue;
                int drift = 0;
                int upper = Math.Max(-pad, -a), lower = Math.Min(pad, width - 1 - a);
                for (int j = upper; j <= lower; j++)
                    for (int c = 0; c < 3; c++)
                    {
                        int i = (j + pad) * 3 + c;
                        int l = 0, r = 0;
                        for (int k = 0; k < depth; k++)
                        {
                            l += p[j * across - k * step + c];
                            r += q[j * across + k * step + c];
                        }
                        left[i] = (l + 4) / depth;
                        right[i] = (r + 4) / depth;
                        if (Math.Abs(j) <= 5) drift += Math.Abs(left[i] - right[i]);
                    }
                if (drift > 33 * 55) continue;
                int total = 0, bad = 0;
                for (int j = -8; j <= 8; j++)
                {
                    int baseIndex = (j + pad) * 3;
                    var plane = mask.Row(0) + (a + j) * ma;
                    var original = source.Row(0) + (a + j) * across;
                    for (int x = start; x < end; x++)
                    {
                        if (plane[x * ms] != 0) continue;
                        total++;
                        int d1 = 0, d2 = 0;
                        for (int c = 0; c < 3; c++)
                        {
                            d1 += Math.Abs(original[x * step + c] - left[baseIndex + c]);
                            d2 += Math.Abs(original[x * step + c] - right[baseIndex + c]);
                        }
                        if (Math.Min(d1, d2) > 155) bad++;
                    }
                }
                if (bad > total / 20) continue;
                int upExtent = 14, downExtent = 14;
                for (int sign = -1; sign <= 1; sign += 2)
                {
                    int limit = sign < 0 ? -upper : lower;
                    for (int j = 4; j <= limit; j++)
                    {
                        var u = p + sign * j * across; var v = q + sign * j * across;
                        if (Diff(u, v) > 65 || Diff(u, u - 7 * step) > 45 || Diff(v, v + 7 * step) > 45 ||
                            Diff(u, p + sign * 4 * across) > 65 || Diff(v, q + sign * 4 * across) > 65) break;
                        var plane = mask.Row(0) + (a + sign * j) * ma;
                        var input = source.Row(0) + (a + sign * j) * across;
                        bool safe = true;
                        for (int x = start; x < end; x++)
                        {
                            if (plane[x * ms] != 0) continue;
                            if (Math.Min(Diff(input + x * step, u), Diff(input + x * step, v)) > 100) { safe = false; break; }
                        }
                        if (!safe) break;
                        if (sign < 0) upExtent = Math.Max(upExtent, j);
                        else downExtent = Math.Max(downExtent, j);
                    }
                }
                for (int j = -upExtent; j <= downExtent; j++)
                {
                    int baseIndex = (j + pad) * 3;
                    var plane = mask.Row(0) + (a + j) * ma;
                    var output = target.Row(0) + (a + j) * da;
                    float alpha = Math.Clamp(((j < 0 ? upExtent : downExtent) + 1 - Math.Abs(j)) / 7f, 0, 1);
                    for (int x = start; x < end; x++)
                    {
                        if (plane[x * ms] == 0) continue;
                        float f = (float)(x - start + 1) / (span + 1);
                        var pixel = output + x * ds;
                        for (int c = 0; c < 3; c++)
                        {
                            int i = baseIndex + c;
                            float ideal = left[i] + (right[i] - left[i]) * f;
                            pixel[c] = (byte)MathF.Round(pixel[c] + (ideal - pixel[c]) * alpha);
                        }
                    }
                }
                a += 9;
            }
        }
    }

    private static unsafe int Diff(byte* a, byte* b) =>
        Math.Abs(a[0] - b[0]) + Math.Abs(a[1] - b[1]) + Math.Abs(a[2] - b[2]);
}
