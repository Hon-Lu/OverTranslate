using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

internal static partial class CpuHoleRepair
{
    // Keep the original solve for panels and hard-edged graphics. A
    // soft transition between neutral ink and an opposite-polarity rim
    // inside the same hole is evidence for a rendered caption. Require
    // several such transitions in this tile before softening its centre.
    private static unsafe bool HasCaptionRim(ImageBuffer source, ImageBuffer mask, int x0, int y0)
    {
        int right = Math.Min(x0 + 64, source.Width - 2);
        int bottom = Math.Min(y0 + 64, source.Height);
        int count = 0;
        for (int y = y0; y < bottom; y += 2)
        {
            byte* m = mask.Row(y);
            byte* row = source.Row(y);
            for (int x = Math.Max(2, x0); x < right; x++)
            {
                if (m[x] == 0 || m[x - 2] == 0 || m[x + 2] == 0) continue;
                byte* p = row + 3 * x;
                if (p[1] < 64 || p[1] > 203 || Math.Abs(p[1] - p[0]) > 8 || Math.Abs(p[1] - p[2]) > 8) continue;
                for (int dir = -1; dir <= 1; dir += 2)
                {
                    byte* dark = p - 3 * dir;
                    if (dark[1] > 60) dark -= 3 * dir;
                    if (dark[0] > 60 || dark[1] > 60 || dark[2] > 60) continue;
                    byte* light = p + 3 * dir;
                    if (light[1] < 212) light += 3 * dir;
                    if (light[0] < 212 || light[1] < 212 || light[2] < 212) continue;
                    if (++count >= 8) return true;
                    break;
                }
            }
        }
        return false;
    }

    // A straight, high-contrast edge of a subtitle plate can be very
    // close to the text. Keep the compact stencil in its neighbourhood.
    private static unsafe bool HasPlateEdge(ImageBuffer source, int x0, int y0)
    {
        int left = Math.Max(0, x0 - 16);
        int right = Math.Min(source.Width, x0 + 80);
        int end = Math.Min(source.Height - 1, y0 + 88);
        for (int y = Math.Max(1, y0 - 24); y < end; y++)
        {
            byte* row = source.Row(y), above = source.Row(y - 1), below = source.Row(y + 1);
            int up = 0, down = 0;
            for (int k = left * 3 + 1; k < right * 3; k += 6)
            {
                int g = row[k];
                up = g <= 60 && above[k] - g >= 24 ? up + 1 : 0;
                down = g <= 60 && below[k] - g >= 24 ? down + 1 : 0;
                if (up >= 16 || down >= 16) return true;
            }
        }
        return false;
    }

    // Remove one high and one low outlier from each five-sample group.
    // A single bright donor on the edge of a subtitle should not wash
    // across the middle of the fill. A ramp still averages to its centre.
    private static int MiddleThree(int a, int b, int c, int d, int e)
    {
        int lo = Math.Min(c, Math.Min(Math.Min(a, b), Math.Min(d, e)));
        int hi = Math.Max(c, Math.Max(Math.Max(a, b), Math.Max(d, e)));
        return a + b + c + d + e - lo - hi;
    }

    // Reduce flicker where fronts of the coarse solve meet. Use the freed
    // input as a destination so every sample reads the same solved image.
    // Keep the rim intact. Only modify the interior of a broad hole.
    private static unsafe void RelaxFront(ImageBuffer filled, ImageBuffer mask, ImageBuffer target,
        ImageBuffer original, ImageBuffer holes)
    {
        int bands = (mask.Width + 31) / 32;
        Span<byte> state = bands <= 256 ? stackalloc byte[bands] : new byte[bands];
        for (int y = 0; y < mask.Height; y++)
        {
            if ((y & 31) == 0) state.Clear();
            byte* m = mask.Row(y);
            int x = 0;
            while (x < mask.Width)
            {
                int skip = new ReadOnlySpan<byte>(m + x, mask.Width - x).IndexOfAnyExcept((byte)0);
                if (skip < 0) break;
                x += skip;
                int length = new ReadOnlySpan<byte>(m + x, mask.Width - x).IndexOf((byte)0);
                int stop = length < 0 ? mask.Width : x + length;
                byte* dst = target.Row(y), mid = filled.Row(y);
                new ReadOnlySpan<byte>(mid + 3 * x, 3 * (stop - x)).CopyTo(new Span<byte>(dst + 3 * x, 3 * (stop - x)));
                if (y >= 2 && y + 2 < mask.Height)
                {
                    byte* a = filled.Row(y - 2), b = filled.Row(y + 2);
                    for (int i = x + 2; i < stop - 2; i++)
                    {
                        if (mask.Row(y - 1)[i] == 0 || mask.Row(y + 1)[i] == 0 ||
                            mask.Row(y - 2)[i] == 0 || mask.Row(y + 2)[i] == 0) continue;
                        ref byte active = ref state[i >> 5];
                        if (active == 0)
                        {
                            int left = (i >> 5) * 64, top = (y >> 5) * 64;
                            active = !HasCaptionRim(original, holes, left, top) ? (byte)1
                                   : HasPlateEdge(original, left, top) ? (byte)2 : (byte)3;
                        }
                        if (active == 1) continue;
                        // Two diagonals and a cross on the half-resolution
                        // solve. Reach farther above and below a caption than
                        // along it, where nearby letters hide more background.
                        // Retain the compact stencil next to the frame edge.
                        if (active == 3 && i >= 4 && i + 4 < mask.Width && y >= 8 && y + 8 < mask.Height)
                        {
                            byte* top = filled.Row(y - 8), bottom = filled.Row(y + 8);
                            byte* upper = filled.Row(y - 4), lower = filled.Row(y + 4);
                            for (int k = 3 * i; k < 3 * i + 3; k++)
                            {
                                int sum = MiddleThree(top[k - 12], upper[k - 6], mid[k], lower[k + 6], bottom[k + 12])
                                        + MiddleThree(top[k + 12], upper[k + 6], mid[k], lower[k - 6], bottom[k - 12])
                                        + MiddleThree(top[k], mid[k - 12], mid[k], mid[k + 12], bottom[k]);
                                dst[k] = (byte)((sum + 4) / 9);
                            }
                            continue;
                        }
                        for (int k = 3 * i; k < 3 * i + 3; k++)
                        {
                            int sum = a[k - 6] + a[k] + a[k + 6] + mid[k - 6] + mid[k] +
                                      mid[k + 6] + b[k - 6] + b[k] + b[k + 6];
                            dst[k] = (byte)((sum + 4) / 9);
                        }
                    }
                }
                x = stop;
            }
        }
    }

    // A few bright strokes over broad, neutral shadow are required.
    // A dark strip that carries on outside the repair is likely a
    // caption plate. Never pull its surround into the panel.
    private static unsafe bool HasDarkOutline(ImageBuffer source, ImageBuffer mask, int x0, int y0)
    {
        int right = Math.Min(x0 + 64, source.Width);
        int bottom = Math.Min(y0 + 64, source.Height);
        int dark = 0, inside = 0, outside = 0;
        Span<int> bins = stackalloc int[16];
        bins.Clear();
        for (int y = y0; y < bottom; y += 2)
        {
            byte* row = source.Row(y), m = mask.Row(y);
            for (int x = x0; x < right; x += 2)
            {
                if (m[x] == 0) continue;
                inside++;
                byte* p = row + x * 3;
                if (p[1] < 64 && Math.Abs(p[0] - p[1]) <= 5 && Math.Abs(p[2] - p[1]) <= 5)
                    dark = Math.Max(dark, ++bins[p[1] >> 2]);
            }
        }
        if (dark < 56 || dark * 5 < inside * 2) return false;
        int tone = bins.IndexOf(dark) * 4 + 2;
        int l = Math.Max(0, x0 - 12), r = Math.Min(source.Width, x0 + 76);
        int t = Math.Max(0, y0 - 12), b = Math.Min(source.Height, y0 + 76);
        for (int y = t; y < b; y += 2)
        {
            byte* row = source.Row(y), m = mask.Row(y);
            for (int x = l; x < r; x += 2)
            {
                if (m[x] != 0 || Math.Abs(row[3 * x + 1] - tone) > 3) continue;
                if (++outside > 40) return false;
            }
        }
        return true;
    }

    // High-contrast pixels immediately beside a large hole can influence
    // the entire fill. Mix in visible samples before propagating them.
    // All reads come from an immutable copy at half resolution.
    private static unsafe void TemperDonors(ImageBuffer small, ImageBuffer mask,
        ImageBuffer original, ImageBuffer holes)
    {
        const int radius = 6, step = 3;
        int bands = (mask.Width + 31) / 32;
        Span<byte> state = bands <= 256 ? stackalloc byte[bands] : new byte[bands];
        ImageBuffer? copy = null;
        try
        {
            for (int y = 1; y < mask.Height - 1; y++)
            {
                if ((y & 31) == 0 || y == 1) state.Clear();
                byte* row = mask.Row(y), up = mask.Row(y - 1), down = mask.Row(y + 1);
                byte* dest = small.Row(y);
                for (int x = 1; x < mask.Width - 1; x++)
                {
                    if (row[x] != 0 || (row[x - 1] | row[x + 1] | up[x] | down[x]) == 0) continue;
                    ref byte active = ref state[x >> 5];
                    if (active == 0)
                    {
                        int left = (x >> 5) * 64, top = (y >> 5) * 64;
                        active = !HasCaptionRim(original, holes, left, top)
                            || !HasDarkOutline(original, holes, left, top)
                            || HasPlateEdge(original, left, top) ? (byte)1 : (byte)2;
                    }
                    if (active != 2) continue;
                    copy ??= small.Clone();
                    byte* center = dest + 3 * x;
                    int brighter = 0, count = 0, b = 0, g = 0, r = 0;
                    for (int j = y - radius; j <= y + radius; j += step)
                    {
                        if ((uint)j >= (uint)mask.Height) continue;
                        byte* src = copy.Row(j), m = mask.Row(j);
                        for (int i = x - radius; i <= x + radius; i += step)
                        {
                            if ((uint)i >= (uint)mask.Width || m[i] != 0) continue;
                            if (src[i * 3 + 1] - center[1] > 32) brighter++;
                            b += src[i * 3];
                            g += src[i * 3 + 1];
                            r += src[i * 3 + 2];
                            count++;
                        }
                    }
                    // Preserve half of the centre unless most samples
                    // disagree in the direction of a dark fringe.
                    if (brighter * 2 <= count)
                    {
                        b += count * center[0];
                        g += count * center[1];
                        r += count * center[2];
                        count *= 2;
                    }
                    // The unmasked centre is always one of the samples.
                    center[0] = (byte)((b + count / 2) / count);
                    center[1] = (byte)((g + count / 2) / count);
                    center[2] = (byte)((r + count / 2) / count);
                }
            }
        }
        finally
        {
            copy?.Dispose();
        }
    }
}
