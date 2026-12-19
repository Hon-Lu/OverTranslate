using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

// A narrow rail can continue through a label even when its two ends
// differ in brightness. Compare signed gradients before extending colour.
internal static class StripBridge
{
    public static unsafe void Apply(ImageBuffer src, ImageBuffer mask, ImageBuffer dst, Rectangle b, CancellationToken token)
    {
        bool down = b.Height <= b.Width;
        int start = down ? b.Top : b.Left, end = down ? b.Bottom : b.Right;
        int first = down ? b.Left : b.Top, last = down ? b.Right : b.Bottom;
        int length = down ? src.Height : src.Width, width = down ? src.Width : src.Height;
        int span = end - start;
        if (span < 10 || span > 96 || last - first < span * 1.3 || last - first > 2048 || start < 9 || end > length - 9) return;
        int stride = down ? src.Stride : 3, across = down ? 3 : src.Stride;
        int ds = down ? dst.Stride : 3, da = down ? 3 : dst.Stride;
        int ms = down ? mask.Stride : 1, ma = down ? 1 : mask.Stride;
        const int pad = 8;

        var begin = src.Row(0) + (start - 1) * stride;
        var finish = src.Row(0) + end * stride;
        // Dense alternating bars belong to the texture path. Limit the
        // work across a noisy or adversarial edge before writing anything.
        int anchors = 0;
        for (int a = Math.Max(first, pad); a < Math.Min(width - pad, last); a++)
        {
            var p = begin + a * across;
            if (Diff(p - across, p + across) >= 120 && ++anchors > 64) return;
        }
        for (int a = Math.Max(first, pad); a < Math.Min(width - pad, last); a++)
        {
            if ((a & 63) == 0) token.ThrowIfCancellationRequested();
            var p = begin + a * across;
            var q = finish + a * across;
            int strength = Math.Min(Diff(p - across, p + across), Diff(q - across, q + across));
            if (strength < 120) continue;
            int mismatch = 0;
            for (int c = 0; c < 3; c++)
                mismatch += Math.Abs((p[c - across] - p[c + across]) - (q[c - across] - q[c + across]));
            if (mismatch * 2 > strength) continue;
            int temporal = 0, drift = 0;
            for (int j = -2; j <= 2; j++)
            {
                var u = p + j * across; var v = q + j * across;
                drift += Diff(u, v);
                temporal += Diff(u, u - 2 * stride) + Diff(u, u - 7 * stride) + Diff(v, v + 2 * stride) + Diff(v, v + 7 * stride);
            }
            if (temporal > 520 || drift > 550 || strength * 3 < temporal + drift) continue;
            // A halftone can match at the two sampled phases yet disappear
            // between them. The signed gradient must persist across the
            // entire visible strip at both ends of the gap.
            bool consistent = true;
            for (int k = 1; k <= 8; k++)
            {
                int u = 0, v = 0;
                for (int c = 0; c < 3; c++)
                {
                    u += Math.Abs((p[c - across] - p[c + across]) -
                        (p[c - across - k * stride] - p[c + across - k * stride]));
                    v += Math.Abs((q[c - across] - q[c + across]) -
                        (q[c - across + k * stride] - q[c + across + k * stride]));
                }
                if (Math.Max(u, v) * 2 > strength) { consistent = false; break; }
            }
            if (!consistent) continue;
            for (int j = -pad; j <= pad; j++)
            {
                int x = a + j;
                if (x < first || x >= last) continue;
                var u = p + j * across; var v = q + j * across;
                int penalty = Diff(u, v) + Diff(u, u - 7 * stride) + Diff(v, v + 7 * stride);
                float alpha = Math.Clamp((220 - penalty) / 100f, 0, 1) * (pad + 1 - Math.Abs(j)) / (pad + 1);
                if (alpha < .05f) continue;
                var plane = mask.Row(0) + (a + j) * ma;
                var sample = src.Row(0) + (a + j) * across;
                bool supported = true;
                for (int t = start; t < end; t++)
                    if (plane[t * ms] == 0 && Math.Min(Diff(sample + t * stride, u), Diff(sample + t * stride, v)) > 75)
                    { supported = false; break; }
                if (!supported) continue;
                for (int t = start; t < end; t++)
                {
                    if (plane[t * ms] == 0) continue;
                    float f = (float)(t - start + 1) / (span + 1);
                    var pixel = dst.Row(0) + x * da + t * ds;
                    for (int c = 0; c < 3; c++)
                    {
                        float left = (u[c] + u[c - 2 * stride]) * .5f, right = (v[c] + v[c + 2 * stride]) * .5f;
                        float ideal = left + (right - left) * f;
                        pixel[c] = (byte)MathF.Round(pixel[c] + (ideal - pixel[c]) * alpha);
                    }
                }
            }
        }
    }

    private static unsafe int Diff(byte* a, byte* b) =>
        Math.Abs(a[0] - b[0]) + Math.Abs(a[1] - b[1]) + Math.Abs(a[2] - b[2]);
}
