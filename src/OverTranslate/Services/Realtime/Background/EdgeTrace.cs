using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

internal static class EdgeTrace
{
    public static unsafe void Apply(ImageBuffer src, ImageBuffer mask, ImageBuffer dst, Rectangle bounds, CancellationToken token)
    {
        if ((long)bounds.Width * bounds.Height > 140_000) return;
        const int radius = 8;
        for (int pass = 0; pass < 2; pass++)
        {
            bool down = pass == 0;
            int step = down ? src.Stride : 3, across = down ? 3 : src.Stride;
            int sm = down ? mask.Stride : 1, am = down ? 1 : mask.Stride;
            int first = Math.Max(radius, down ? bounds.Left : bounds.Top);
            int last = Math.Min((down ? src.Width : src.Height) - radius, down ? bounds.Right : bounds.Bottom);
            int max = down ? src.Height : src.Width;
            int end = down ? bounds.Bottom : bounds.Right;
            for (int a = first; a < last; a += 3)
            {
                if ((a & 63) <= 2) token.ThrowIfCancellationRequested();
                byte* m = mask.Row(0) + a * am;
                for (int i = down ? bounds.Top : bounds.Left; i < end;)
                {
                    if (m[i * sm] == 0) { i++; continue; }
                    int start = i;
                    while (i < end && m[i * sm] != 0) i++;
                    if (i - start < 7 || i - start > 64) continue;
                    int before = start - 2, after = i + 1;
                    if (!Clean(m, before, -1, sm, am, max, out before) ||
                        !Clean(m, after, 1, sm, am, max, out after)) continue;
                    byte* p = src.Row(0) + a * across + before * step;
                    byte* q = src.Row(0) + a * across + after * step;
                    int diff = 0, acrossVariation = 0, alongVariation = 0;
                    for (int j = -radius; j <= radius; j += 2)
                    {
                        byte* u = p + j * across;
                        byte* v = q + j * across;
                        for (int c = 0; c < 3; c++)
                        {
                            diff += Math.Abs(u[c] - v[c]);
                            acrossVariation += Math.Abs(u[c] - p[c]) + Math.Abs(v[c] - q[c]);
                            alongVariation += Math.Abs(u[c] - u[c - 5 * step]) + Math.Abs(v[c] - v[c + 5 * step]);
                        }
                    }
                    int confidence = acrossVariation - 2 * diff - alongVariation;
                    if (diff > 27 * 17 || alongVariation > 54 * 14 || confidence < 180 || acrossVariation < 54 * 6) continue;
                    float strength = Math.Clamp((confidence - 120) / 540f, 0, 1);
                    for (int j = -radius; j <= radius; j++)
                    {
                        var u = p + j * across;
                        var v = q + j * across;
                        float alpha = strength * (radius + 1 - Math.Abs(j)) / (radius + 1);
                        int error = 0;
                        for (int c = 0; c < 3; c++)
                            error += 2 * Math.Abs(u[c] - v[c]) + Math.Abs(u[c] - u[c - 5 * step]) + Math.Abs(v[c] - v[c + 5 * step]);
                        alpha *= Math.Clamp((360 - error) / 240f, 0, 1);
                        if (alpha <= .01f) continue;
                        for (int b = before + 1; b < after; b++)
                        {
                            if (m[b * sm + j * am] == 0) continue;
                            byte* target = down ? dst.Row(b) + (a + j) * 3 : dst.Row(a + j) + b * 3;
                            float f = (float)(b - before) / (after - before);
                            for (int c = 0; c < 3; c++)
                            {
                                float u0 = (u[c] + u[c - 2 * step] + u[c - 5 * step]) / 3f;
                                float v0 = (v[c] + v[c + 2 * step] + v[c + 5 * step]) / 3f;
                                float ideal = u0 + (v0 - u0) * f;
                                target[c] = (byte)MathF.Round(target[c] + (ideal - target[c]) * alpha);
                            }
                        }
                    }
                }
            }
        }
    }

    private static unsafe bool Clean(byte* m, int start, int dir, int sm, int am, int limit, out int pos)
    {
        pos = start;
        for (int k = 0; k < 7; k++, pos += dir)
        {
            if (pos < 5 || pos >= limit - 5 || m[pos * sm] != 0) return false;
            bool free = true;
            for (int j = -8; j <= 8; j++)
                if (m[pos * sm + j * am] != 0 || m[(pos + 2 * dir) * sm + j * am] != 0 || m[(pos + 5 * dir) * sm + j * am] != 0) { free = false; break; }
            if (free) return true;
        }
        return false;
    }
}
