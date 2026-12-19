using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

internal static partial class CpuTextMask
{
    // Dark strokes on a light outline over a non-white background. Avoid
    // selecting the neighbouring line art just because it has strong contrast.
    private static unsafe bool TryKeyline(ImageBuffer gray, Rectangle box, double glyph, ImageBuffer mask)
    {
        if (glyph < 15 || glyph > 100 || box.Width < 20 || box.Width > 4 * glyph ||
            box.Height < box.Width || box.Height < 55 || box.Height > 560 || box.Width > 245) return false;
        var a = box;
        a.Inflate(12, 12);
        a.Intersect(new Rectangle(Point.Empty, gray.Size));
        int w = a.Width, h = a.Height, left = box.Left - a.Left, top = box.Top - a.Top;
        int right = left + box.Width, bottom = top + box.Height;
        int bright = 0, dark = 0, samples = 0;
        for (int y = top; y < bottom; y += 2)
        {
            byte* row = gray.Row(a.Y + y) + a.X;
            for (int x = left; x < right; x += 2)
            {
                samples++;
                if (row[x] > 232) bright++;
                if (row[x] < 88) dark++;
            }
        }
        if (bright < samples * .045 || (bright > samples * .54 && !IsLightKeyline(gray, box)) || dark < samples * .021) return false;
        using var mark = new ImageBuffer(w, h, PixelType.U8C1);
        using var work = ImageBuffer.Uninitialized(w, h, PixelType.F32C1);
        int* q = (int*)work.Row(0);
        byte* m = mark.Row(0);
        int strokes = 0, mass = 0, lo = h, hi = -1;
        for (int y = Math.Max(2, top); y < Math.Min(h - 2, bottom); y++)
            for (int x = Math.Max(2, left); x < Math.Min(w - 2, right); x++)
            {
                int start = y * w + x;
                if (m[start] != 0 || gray.Row(a.Y + y)[a.X + x] > 90) continue;
                m[start] = 1;
                q[0] = start;
                int count = 1, rim = 0, light = 0, y0 = y, y1 = y, x0 = x, x1 = x;
                bool clipped = false;
                for (int j = 0; j < count; j++)
                {
                    int pos = q[j], u = pos % w, v = pos / w;
                    if (v < 2 || v >= h - 2 || u < 2 || u >= w - 2) { clipped = true; continue; }
                    x0 = Math.Min(u, x0); x1 = Math.Max(u, x1);
                    y0 = Math.Min(v, y0); y1 = Math.Max(v, y1);
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        var row = gray.Row(a.Y + v + dy) + a.X + u;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int next = pos + dy * w + dx;
                            if (row[dx] >= 139)
                            {
                                rim++;
                                if (row[dx] > 210 || gray.Row(a.Y + v + 2 * dy)[a.X + u + 2 * dx] > 215) light++;
                            }
                            else if (m[next] == 0) { m[next] = 1; q[count++] = next; }
                        }
                    }
                }
                if (clipped || count < 2 || rim < 4 || light < rim * .72 || x1 - x0 > glyph * 1.6 || y1 - y0 > glyph * 2.6) continue;
                for (int j = 0; j < count; j++) m[q[j]] = 2;
                mass += count; strokes++;
                lo = Math.Min(lo, y0); hi = Math.Max(hi, y1);
            }
        if (mass < box.Width * box.Height * .019 || hi - lo < box.Height * .59 || strokes < 3) return false;
        // Grow the bright outline outward from the enclosed ink. A connected
        // band escaping the neighbourhood belongs to the illustration.
        int len = 0;
        for (int i = 0; i < w * h; i++) if (m[i] == 2) q[len++] = i;
        for (int j = 0; j < len; j++)
        {
            int pos = q[j], u = pos % w, v = pos / w;
            if (u < 2 || v < 2 || u >= w - 2 || v >= h - 2) return false;
            for (int dy = -1; dy <= 1; dy++)
            {
                var row = gray.Row(a.Y + v + dy) + a.X + u;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int next = pos + dy * w + dx;
                    if (m[next] < 2 && row[dx] > 205)
                    {
                        m[next] = 3;
                        q[len++] = next;
                    }
                }
            }
        }
        if (len < mass * 1.32 || len > box.Width * box.Height * .85) return false;
        // A halo grows *out* of a dark stroke. A light island bordered by
        // dark ink on almost every side is likely the inside of a balloon.
        int contacts = 0, black = 0;
        for (int j = 0; j < len; j++)
        {
            int pos = q[j], u = pos % w, v = pos / w;
            for (int d = 0; d < 4; d++)
            {
                int dx = d == 0 ? -1 : d == 1 ? 1 : 0, dy = d == 2 ? -1 : d == 3 ? 1 : 0;
                if (m[pos + dy * w + dx] >= 2) continue;
                contacts++;
                if (gray.Row(a.Y + v + dy)[a.X + u + dx] < 85 ||
                    gray.Row(a.Y + v + 2 * dy)[a.X + u + 2 * dx] < 65) black++;
            }
        }
        if (black > contacts * .47) return false;
        // The perimeter above also counts interior holes in the strokes.
        // Inspect only the exterior silhouette before dilating or filling
        // those holes. A wide, light island between two sustained dark walls
        // is likely paper. Never hand the entire island to general inpainting.
        int wide = 0, paired = 0;
        for (int y = top; y < bottom; y++)
        {
            byte* line = m + y * w;
            int l = 0, r = w - 1;
            while (l <= r && line[l] < 2) l++;
            if (l > r) continue;
            while (r > l && line[r] < 2) r--;
            if (r - l < glyph * .65) continue;
            wide++;
            var row = gray.Row(a.Y + y) + a.X;
            bool west = false, east = false;
            for (int d = 1; d <= 3; d++)
            {
                if (l >= d && row[l - d] < 65) west = true;
                if (r + d < w && row[r + d] < 65) east = true;
            }
            if (west && east) paired++;
        }
        if (paired > box.Height * .44 && paired > wide * .62) return false;
        for (int j = 0; j < w * h; j++) m[j] = (byte)(m[j] >= 2 ? 255 : 0);
        Morphology.Dilate(mark, mark, StructuringElement.Ellipse(7, 7));
        // Islands inside a keyline may be dark strokes missed by the
        // initial component test. They are never a valid inpaint donor.
        int outside = 0;
        for (int v = 0; v < h; v++)
            for (int u = 0; u < w; u++)
            {
                if (v != 0 && v != h - 1 && u != 0 && u != w - 1) continue;
                int i = v * w + u;
                if (m[i] == 0) { q[outside++] = i; m[i] = 1; }
            }
        for (int j = 0; j < outside; j++)
        {
            int pos = q[j], u = pos % w, v = pos / w;
            if (v > 0 && m[pos - w] == 0) { m[pos - w] = 1; q[outside++] = pos - w; }
            if (v < h - 1 && m[pos + w] == 0) { m[pos + w] = 1; q[outside++] = pos + w; }
            if (u > 0 && m[pos - 1] == 0) { m[pos - 1] = 1; q[outside++] = pos - 1; }
            if (u < w - 1 && m[pos + 1] == 0) { m[pos + 1] = 1; q[outside++] = pos + 1; }
        }
        for (int i = 0; i < w * h; i++) m[i] = (byte)(m[i] == 1 ? 0 : 255);
        int suspicious = 0;
        for (int y = top; y < bottom; y++)
        {
            byte* row = gray.Row(a.Y + y) + a.X;
            for (int x = left; x < right; x++)
                if (m[y * w + x] == 0 && row[x] > 233 && ++suspicious > bright * .018) return false;
        }
        using var dst = new ImageBuffer(mask, a);
        Arithmetic.Or(dst, mark, dst);
        return true;
    }

    // Both diagonals of the screen must agree on pitch in the surrounding ring.
    private static unsafe bool TryScreen(ImageBuffer source, ImageBuffer gray, Rectangle box, double glyph)
    {
        if (glyph < 14 || box.Width < 30 || box.Height < 60 || box.Width > 3.3 * glyph ||
            box.Height < box.Width || box.Height > 400 || box.Width > 180) return false;
        int pad = 18;
        Rectangle area = box;
        area.Inflate(pad, pad);
        if (area.Left < 1 || area.Top < 1 || area.Right >= gray.Width || area.Bottom >= gray.Height) return false;
        int w = area.Width, h = area.Height, n = w + h;
        int count = 0, bright = 0, dark = 0, rough = 0;
        for (int y = box.Top; y < box.Bottom; y += 3)
        {
            var row = gray.Row<byte>(y);
            var rgb = source.Row<byte>(y);
            for (int x = box.Left; x < box.Right; x += 3)
            {
                if (Math.Abs(rgb[x * 3] - rgb[x * 3 + 2]) > 5 || Math.Abs(rgb[x * 3] - rgb[x * 3 + 1]) > 5) return false;
                count++;
                if (row[x] > 237) bright++;
                if (row[x] < 70) dark++;
                if (Math.Abs(row[x] - row[x + 1]) > 30) rough++;
            }
        }
        if (bright < count * .045 || bright > count * .54 || dark < count * .025 || rough < count * .04) return false;
        Span<double> plus = stackalloc double[n], minus = stackalloc double[n];
        plus.Clear(); minus.Clear();
        double energy = 0; int samples = 0;
        for (int y = 0; y < h; y++)
        {
            var a = gray.Row<byte>(area.Y + y) + area.X;
            for (int x = 0; x < w; x++)
            {
                if (y >= pad - 3 && y < h - pad + 3 && x >= pad - 3 && x < w - pad + 3) continue;
                double d = a[x] - (a[x - 1] + a[x + 1] + a[x - gray.Stride] + a[x + gray.Stride]) * .25;
                plus[x + y] += d; minus[x - y + h] += d;
                energy += d * d; samples++;
            }
        }
        if (energy < samples * 100) return false;
        double peak = 0, freq = 0, ac = 0, ad = 0, bc = 0, bd = 0;
        double delta = .5 / n;
        for (int scan = 0; scan < 2; scan++)
        {
            double low = scan == 0 ? .16 : freq - delta, high = scan == 0 ? .43 : freq + delta;
            if (scan == 1) delta /= 10;
            for (double f = low; f <= high; f += delta)
            {
                var (s, c) = Math.SinCos(Math.Tau * f);
                double a = 0, b = 0, e = 0, d = 0, u = 1, v = 0;
                for (int i = 0; i < n; i++)
                {
                    a += plus[i] * u; b += plus[i] * v; e += minus[i] * u; d += minus[i] * v;
                    (u, v) = (u * c - v * s, v * c + u * s);
                }
                double first = a * a + b * b, second = e * e + d * d;
                if (first + second > peak && Math.Min(first, second) > .15 * (first + second))
                    (peak, freq, ac, ad, bc, bd) = (first + second, f, a, b, e, d);
            }
        }
        if (peak * 2 < .29 * energy * samples) return false;
        // Isolate ink enclosed in a white keyline. Keep the rest of the screen,
        // in particular page dividers and the texture running between characters.
        using var seed = new ImageBuffer(w, h, PixelType.U8C1);
        using var visited = new ImageBuffer(w, h, PixelType.U8C1);
        using var todo = ImageBuffer.Uninitialized(w, h, PixelType.F32C1);
        int* q = (int*)todo.Row<byte>(0);
        byte* seen = visited.Row<byte>(0);
        int mass = 0, top = h, bot = 0;
        for (int y = pad; y < h - pad; y++)
            for (int x = pad; x < w - pad; x++)
            {
                int pos = y * w + x;
                if (seen[pos] != 0 || gray.Row<byte>(area.Y + y)[area.X + x] >= 118) continue;
                int end = 1, hot = 0, total = 0, lo = x, hi = x, last = y;
                q[0] = pos; seen[pos] = 1;
                for (int j = 0; j < end; j++)
                {
                    int xx = q[j] % w, yy = q[j] / w;
                    lo = Math.Min(lo, xx); hi = Math.Max(hi, xx); last = Math.Max(last, yy);
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        var r = gray.Row<byte>(area.Y + yy + dy) + area.X;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int i = q[j] + dy * w + dx;
                            if (r[xx + dx] >= 118)
                            {
                                total++;
                                if (gray.Row<byte>(area.Y + yy + 2 * dy)[area.X + xx + 2 * dx] > 202) hot++;
                            }
                            else if (seen[i] == 0 && xx + dx >= pad && xx + dx < w - pad && yy + dy >= pad && yy + dy < h - pad)
                            { seen[i] = 1; q[end++] = i; }
                        }
                    }
                }
                if (end < 3 || total == 0 || hot < total * .58 || hi - lo > glyph * 1.6 || last - y > glyph * 1.7) continue;
                for (int j = 0; j < end; j++) seed.Row<byte>(0)[q[j]] = 255;
                top = Math.Min(y, top); bot = Math.Max(bot, last); mass += end;
            }
        if (mass < box.Width * box.Height * .021 || bot - top < box.Height * .44) return false;
        int reach = Math.Clamp((int)Math.Round(glyph * .19), 4, 10);
        Morphology.Dilate(seed, seed, StructuringElement.Ellipse(reach * 2 + 1, reach * 2 + 1));
        Morphology.Dilate(seed, seed, StructuringElement.Ellipse(5, 5));
        Morphology.Erode(seed, seed, StructuringElement.Ellipse(5, 5));
        // The white keyline may be wider than the estimated stroke. Measure
        // how much white is left directly outside the proposed repair and
        // grow only if the keyline would be sampled as the background.
        for (int step = 0; step < 4; step++)
        {
            int rim = 0, hot = 0;
            for (int y = 1; y < h - 1; y++)
            {
                byte* row = seed.Row<byte>(y);
                byte* values = gray.Row<byte>(area.Y + y) + area.X;
                for (int x = 1; x < w - 1; x++)
                {
                    if (row[x] != 0 || (row[x - 1] | row[x + 1] | row[x - w] | row[x + w]) == 0) continue;
                    rim++;
                    if (values[x] > 234) hot++;
                }
            }
            if (hot < .22 * rim) break;
            if (step == 3) return false;
            Morphology.Dilate(seed, seed, StructuringElement.Ellipse(3, 3));
        }
        // Reject incomplete selections with an unclaimed white-bordered stroke.
        int doubts = 0, crosses = 0, stripes = 0;
        for (int y = pad; y < h - pad; y++)
        {
            byte* row = gray.Row<byte>(area.Y + y) + area.X;
            for (int x = pad; x < w - pad; x++)
            {
                if (seed.Row(y)[x] != 0) continue;
                if (row[x] < 65 && row[x - 2] > 222 && row[x + 2] > 222 && row[x + 3] > 222 && row[x - 3] > 222 && ++doubts > 4) return false;
                // A solid light region alone might be a cloud. Also require
                // dark strokes pinched between two bright shoulders.
                if (row[x] > 238 && row[x - 1] > 238 && row[x + 1] > 238 &&
                    row[x - gray.Stride] > 238 && row[x + gray.Stride] > 238) crosses++;
                if (row[x] < 85 && row[x - 2] > 230 && row[x + 2] > 230) stripes++;
                if (crosses > 0 && stripes >= 4) return false;
            }
        }
        // Blur reads two pixels into the hole. Do not let the keyline leak
        // back into the sample from which the background will be propagated.
        Morphology.Dilate(seed, seed, StructuringElement.Ellipse(5, 5));
        using var tile = new ImageBuffer(source, area);
        using var lowpass = ImageBuffer.Uninitialized(w, h, PixelType.U8C3);
        using var input = new ImageBuffer(gray, area);
        using var tone = ImageBuffer.Uninitialized(w, h, PixelType.U8C1);
        Filters.Blur(input, tone, 5);
        for (int y = 0; y < h; y++)
        {
            byte* row = lowpass.Row<byte>(y);
            for (int x = 0; x < w; x++) row[x * 3] = row[x * 3 + 1] = row[x * 3 + 2] = tone.Row<byte>(y)[x];
        }
        using var smooth = Inpaint.NavierStokes(lowpass, seed, 3);
        int tooBright = 0, filled = 0, known = 0; long baseline = 0, restored = 0;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (seed.Row<byte>(y)[x] == 0)
                {
                    if (x >= pad && y >= pad && x < w - pad && y < h - pad)
                    {
                        known++;
                        baseline += tone.Row<byte>(y)[x];
                    }
                    continue;
                }
                restored += smooth.Row<byte>(y)[3 * x];
                if (smooth.Row<byte>(y)[3 * x] >= 211) tooBright++;
                filled++;
            }
        if (tooBright > filled * .12 || known < box.Width * box.Height * .15 ||
            restored * known > (baseline + 22L * known) * filled) return false;
        double norm = 2 / (samples * (1 - Math.Cos(Math.Tau * freq)));
        for (int i = 0; i < n; i++)
        {
            var (s, c) = Math.SinCos(Math.Tau * freq * i);
            plus[i] = (ac * c + ad * s) * norm;
            minus[i] = (bc * c + bd * s) * norm;
        }
        for (int y = 0; y < h; y++)
        {
            var dst = tile.Row<byte>(y);
            var mean = smooth.Row<byte>(y);
            for (int x = 0; x < w; x++)
            {
                if (seed.Row<byte>(y)[x] == 0) continue;
                double detail = plus[x + y] + minus[x - y + h];
                for (int ch = 3 * x; ch < 3 * x + 3; ch++) dst[ch] = (byte)Math.Clamp(Math.Round(mean[ch] + detail), 0, 255);
            }
        }
        return true;
    }

    private static unsafe bool IsLightKeyline(ImageBuffer gray, Rectangle box)
    {
        // A white stroke on a mid-tone background can occupy most of a
        // tight OCR box. Treating it as paper leaves a solid white silhouette.
        int left = box.Left - 4, right = box.Right + 3;
        if (left < 0 || right >= gray.Width) return false;
        int mid = 0, samples = 0;
        for (int y = box.Top; y < box.Bottom; y += 2)
        {
            var row = gray.Row(y);
            if (row[left] is > 56 and < 214) mid++;
            if (row[right] is > 56 and < 214) mid++;
            samples += 2;
        }
        if (mid < samples * .82) return false;
        // A real outline separating a balloon from the drawing is a long
        // high-contrast run. Sample inward from both sides, stopping at paper.
        int border = 0;
        for (int y = box.Top; y < box.Bottom; y += 2)
        {
            var row = gray.Row(y);
            for (int x = left; x < right && row[x] < 228; x++)
                if (row[x] < 68) { border++; break; }
            for (int x = right; x > left && row[x] < 228; x--)
                if (row[x] < 68) { border++; break; }
        }
        return border < samples * .16;
    }
}
