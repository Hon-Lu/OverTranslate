using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

/// <summary>Continue a repeating panel or halftone only when both sides and every
/// visible pixel between them agree on the same pattern and phase.</summary>
internal static class PatternFill
{
    // A clipped halftone can have several strong harmonics. Look for a
    // translation that agrees on *both* side bands. Cross-check independent
    // left and right samples behind the entire hole before publishing.
    private static unsafe ImageBuffer? Halftone(ImageBuffer source, ImageBuffer mask, Rectangle b)
    {
        if (b.Width < 16 || b.Width > 150 || b.Height < 40 || b.Height > 450 ||
            b.Width > b.Height || b.Top < 5 || b.Bottom > source.Height - 5) return null;
        int limit = Math.Min(b.Left, source.Width - b.Right) - 4;
        if (limit < b.Width + 8) return null;
        int edges = 0, tested = 0;
        for (int y = b.Top; y < b.Bottom; y += 3)
        {
            byte* p = source.Row(y);
            for (int side = 0; side < 2; side++)
            {
                int x = side == 0 ? b.Left - 4 : b.Right;
                for (int i = 3 * x; i < 3 * x + 9; i += 3)
                {
                    if (p[i] != p[i + 1] || p[i] != p[i + 2]) return null;
                    if (Math.Abs(p[i] - p[i + 3]) > 38) edges++;
                    tested++;
                }
            }
        }
        if (edges < tested * .22) return null;
        int period = 0, best = 12 * tested;
        for (int d = b.Width + 5; d <= Math.Min(limit, b.Width + 80); d++)
        {
            int sum = 0;
            for (int y = b.Top; y < b.Bottom && sum < best; y += 3)
            {
                byte* p = source.Row(y);
                for (int i = 0; i < 3; i++)
                {
                    int l = (b.Left - 4 + i) * 3, r = (b.Right + i) * 3;
                    sum += Math.Abs(p[l] - p[l - 3 * d]) + Math.Abs(p[r] - p[r + 3 * d]);
                }
            }
            if (sum < best) { best = sum; period = d; }
        }
        if (period == 0) return null;
        int shift = period * 3;
        long cost = 0, seen = 0, discrepancy = 0;
        for (int y = b.Top - 4; y < b.Bottom + 4; y++)
        {
            byte* p = source.Row(y);
            byte* m = mask.Row(y);
            for (int x = b.Left - 4; x < b.Right + 4; x++)
            {
                int pos = 3 * x;
                byte* left = p + pos - shift;
                byte* right = p + pos + shift;
                if (left[0] != left[1] || left[0] != left[2] || right[0] != right[1] || right[0] != right[2]) return null;
                int diff = Math.Abs(left[0] - right[0]);
                if (diff > 76) return null;
                discrepancy += diff;
                if (m[x] != 0) continue;
                int err = Math.Abs(2 * p[pos] - left[0] - right[0]);
                if (err > 74 || p[pos] != p[pos + 1] || p[pos] != p[pos + 2]) return null;
                cost += err;
                seen++;
            }
        }
        if (cost > 9 * seen || discrepancy > 15L * (b.Width + 8) * (b.Height + 8)) return null;
        var result = source.Clone();
        for (int y = b.Top; y < b.Bottom; y++)
        {
            byte* p = source.Row(y), dst = result.Row(y), m = mask.Row(y);
            for (int x = b.Left; x < b.Right; x++)
            {
                if (m[x] == 0) continue;
                int i = 3 * x;
                dst[i] = dst[i + 1] = dst[i + 2] = (byte)((p[i - shift] + p[i + shift] + 1) / 2);
            }
        }
        return result;
    }

    // Estimate the two diagonal fundamentals on an outer band. Printed dots
    // are often clipped to a paper/ink plateau; an unbounded pair of waves
    // would wash out these plateaus and turn sharp dots into a grey mesh.
    // Fit only the midtones and verify the entire withheld inner band first.
    private static ImageBuffer? DiagonalPrint(ImageBuffer src, ImageBuffer mask, Rectangle hole, CancellationToken token)
    {
        const int margin = 16;
        if (hole.Width < 16 || hole.Width > 155 || hole.Height < 40 || hole.Height > 360 ||
            hole.Width > hole.Height || hole.Top < margin || hole.Left < margin ||
            hole.Right > src.Width - margin || hole.Bottom > src.Height - margin) return null;
        var area = Rectangle.Inflate(hole, margin, margin);
        int w = area.Width, h = area.Height, n = w + h;
        int edges = 0;
        for (int y = hole.Top; y < hole.Bottom; y += 3)
        {
            var row = src.RowSpan(y);
            for (int x = hole.Left - 10; x < hole.Left - 6; x++)
            {
                int j = x * 3;
                if (row[j] != row[j + 1] || row[j] != row[j + 2]) return null;
                if (Math.Abs(row[j] - row[j + 3]) > 36) edges++;
            }
        }
        if (edges < hole.Height / 5) return null;
        token.ThrowIfCancellationRequested();
        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        int samples = 0;
        double sum = 0, squares = 0;
        const int train = 9;
        for (int y = 0; y < h; y++)
        {
            var row = src.RowSpan(area.Y + y).Slice(area.X * 3, w * 3);
            for (int x = 0; x < w; x++)
            {
                int t = row[3 * x];
                if (t != row[3 * x + 1] || t != row[3 * x + 2]) return null;
                if (x >= train && x < w - train && y >= train && y < h - train) continue;
                histogram[t]++;
                samples++;
                sum += t;
                squares += t * t;
            }
        }
        double mean = sum / samples, variance = squares - mean * sum;
        if (variance < 38 * 38 * samples) return null;
        static int Plateau(ReadOnlySpan<int> bins, int center)
        {
            int count = 0, weighted = 0;
            for (int i = Math.Max(0, center - 2); i <= Math.Min(255, center + 2); i++)
            {
                count += bins[i];
                weighted += bins[i] * i;
            }
            return count == 0 ? center : (weighted + count / 2) / count;
        }
        // A narrow plateau may occupy several levels after quantization.
        int lo = 0, hi = 255;
        int lower = 0, upper = 0;
        for (int i = 2; i <= 253; i++)
        {
            int center = histogram[i];
            int mass = center + histogram[i - 2] + histogram[i - 1] + histogram[i + 1] + histogram[i + 2];
            if (i < mean - 42 && (mass > lower || mass == lower && center > histogram[lo])) { lo = i; lower = mass; }
            if (i > mean + 15 && (mass > upper || mass == upper && center > histogram[hi])) { hi = i; upper = mass; }
        }
        lo = Plateau(histogram, lo);
        hi = Plateau(histogram, hi);
        if (hi - lo < 122 || lower < .023 * samples || upper < .083 * samples || lower + upper < .26 * samples) return null;

        Span<double> plus = stackalloc double[n], minus = stackalloc double[n];
        plus.Clear();
        minus.Clear();
        for (int y = 0; y < h; y++)
        {
            var row = src.RowSpan(area.Y + y).Slice(area.X * 3);
            for (int x = 0; x < w; x++)
            {
                if (x >= train && x < w - train && y >= train && y < h - train) continue;
                double d = row[3 * x] - mean;
                plus[x + y] += d;
                minus[x - y + h] += d;
            }
        }
        double peak = 0, pitch = 0, step = .5 / n;
        for (int pass = 0; pass < 2; pass++)
        {
            double from = pass == 0 ? .075 : pitch - step;
            double to = pass == 0 ? .37 : pitch + step;
            if (pass == 1) step /= 12;
            for (double f = from; f <= to; f += step)
            {
                var (sin, cos) = Math.SinCos(Math.Tau * f);
                double a = 0, b = 0, c = 0, d = 0, u = 1, v = 0;
                for (int k = 0; k < n; k++)
                {
                    a += plus[k] * u; b += plus[k] * v;
                    c += minus[k] * u; d += minus[k] * v;
                    (u, v) = (u * cos - v * sin, u * sin + v * cos);
                }
                double first = a * a + b * b, second = c * c + d * d;
                if (first + second > peak && Math.Min(first, second) > .19 * (first + second))
                    (peak, pitch) = (first + second, f);
            }
        }
        if (2 * peak < .32 * variance * samples) return null;
        double omega = Math.Tau * pitch;
        Span<double> matrix = stackalloc double[42], basis = stackalloc double[6];
        Span<double> beta = stackalloc double[5];
        beta.Clear();
        // The sixth parameter is a linearized frequency correction. A second
        // wave with a different pitch will fail the independent check below.
        for (int pass = 0; pass < 4; pass++)
        {
            token.ThrowIfCancellationRequested();
            int dim = pass is 1 or 2 ? 6 : 5;
            int count = 0;
            matrix.Clear();
            for (int i = 0; i < n; i++)
                (minus[i], plus[i]) = Math.SinCos((i - n * .5) * omega);
            for (int y = 0; y < h; y++)
            {
                var row = src.RowSpan(area.Y + y).Slice(area.X * 3);
                for (int x = 0; x < w; x++)
                {
                    if (x >= train && x < w - train && y >= train && y < h - train) continue;
                    int tone = row[x * 3];
                    if (tone <= lo + 3 || tone >= hi - 3) continue;
                    int p = x + y, m = x - y + h;
                    basis[0] = 1;
                    basis[1] = plus[p]; basis[2] = minus[p];
                    basis[3] = plus[m]; basis[4] = minus[m];
                    if (dim == 6)
                        basis[5] = ((beta[2] * plus[p] - beta[1] * minus[p]) * (p - n * .5) +
                                    (beta[4] * plus[m] - beta[3] * minus[m]) * (m - n * .5)) / n;
                    for (int i = 0; i < dim; i++)
                    {
                        for (int j = 0; j < dim; j++) matrix[i * 7 + j] += basis[i] * basis[j];
                        matrix[i * 7 + 6] += basis[i] * tone;
                    }
                    count++;
                }
            }
            if (count < .07 * samples) return null;
            for (int i = 0; i < dim; i++)
            {
                double pivot = matrix[7 * i + i];
                if (pivot < .00001 * count) return null;
                for (int j = i; j <= 6; j++) matrix[i * 7 + j] /= pivot;
                for (int k = 0; k < dim; k++)
                {
                    if (k == i) continue;
                    double factor = matrix[k * 7 + i];
                    for (int j = i; j <= 6; j++) matrix[k * 7 + j] -= factor * matrix[i * 7 + j];
                }
            }
            for (int i = 0; i < 5; i++)
            {
                beta[i] = matrix[i * 7 + 6];
                if (!double.IsFinite(beta[i]) || Math.Abs(beta[i]) > 1024) return null;
            }
            if (dim == 6)
            {
                if (!double.IsFinite(matrix[41]) || Math.Abs(matrix[41]) > 1.5) return null;
                omega += matrix[41] / n;
            }
        }
        for (int k = 0; k < n; k++)
        {
            double c = plus[k], s = minus[k];
            plus[k] = beta[0] + beta[1] * c + beta[2] * s;
            minus[k] = beta[3] * c + beta[4] * s;
        }
        int valid = 0, total = 0, outliers = 0;
        for (int y = train; y < h - train; y++)
        {
            var row = src.RowSpan(area.Y + y).Slice(area.X * 3);
            var holes = mask.RowSpan(area.Y + y).Slice(area.X);
            for (int x = train; x < w - train; x++)
            {
                if (holes[x] != 0) continue;
                int prediction = Math.Clamp((int)Math.Round(plus[x + y] + minus[x - y + h]), lo, hi);
                int delta = Math.Abs(row[3 * x] - prediction);
                if (delta > 26)
                {
                    // A residual antialiased keyline immediately at the rim
                    // is not a texture sample. Reject distant contradictions.
                    if (x < margin - 3 || x >= w - margin + 3 || y < margin - 3 || y >= h - margin + 3) return null;
                    outliers++;
                }
                total += delta;
                valid++;
            }
        }
        if (total > 3 * valid || outliers > .01 * valid) return null;
        var result = src.Clone();
        for (int y = margin; y < h - margin; y++)
        {
            var row = result.RowSpan(area.Y + y).Slice(area.X * 3);
            var holes = mask.RowSpan(area.Y + y).Slice(area.X);
            for (int x = margin; x < w - margin; x++)
            {
                if (holes[x] == 0) continue;
                var t = (byte)Math.Clamp((int)Math.Round(plus[x + y] + minus[x - y + h]), lo, hi);
                row[x * 3] = row[x * 3 + 1] = row[x * 3 + 2] = t;
            }
        }
        return result;
    }

    public static ImageBuffer? TryRepair(ImageBuffer source, ImageBuffer mask, Rectangle bounds, CancellationToken token)
    {
        if ((long)bounds.Width * bounds.Height > 1_300_000) return null;
        if (FlatInterior(source, mask, bounds) is { } flat) return flat;
        if (Balloon.TryFill(source, mask, bounds) is { } oval) return oval;
        if (Halftone(source, mask, bounds) is { } dots) return dots;
        if (DiagonalPrint(source, mask, bounds, token) is { } screen) return screen;
        // A single noisy pixel must not turn a strong halftone into a blur.
        // Validate all visible pixels on both sides, inside and along both
        // rails. Allow small departures only for high-contrast patterns.
        if (bounds.Width > 4096 || bounds.Height > 4096 || bounds.Width * bounds.Height > 160_000)
            return null;
        for (int pass = 0; pass < 2; pass++)
        {
            bool down = pass == 0;
            int start = down ? bounds.Top : bounds.Left;
            int end = down ? bounds.Bottom : bounds.Right;
            int room = Math.Min(start, (down ? source.Height : source.Width) - end);
            if (room < 6) continue;
            int budget = 200_000;
            // A thin rule can stop and start again underneath a long label.
            // Across a long gap require an actual panel transition across the
            // stripe, not just matching endpoints on one uniform background.
            if (end - start > 64)
            {
                var left = source.RowSpan(down ? start - 1 : bounds.Top)
                    .Slice(3 * (down ? bounds.Left : start - 1), 3);
                var right = source.RowSpan(down ? start - 1 : bounds.Bottom - 1)
                    .Slice(3 * (down ? bounds.Right - 1 : start - 1), 3);
                if (Math.Abs(left[0] - right[0]) + Math.Abs(left[1] - right[1]) + Math.Abs(left[2] - right[2]) < 45)
                    continue;
            }
            int period = 0;
            double best = 4;
            for (int p = 1; p <= Math.Min(24, room / 2) && budget > 0; p++)
            {
                token.ThrowIfCancellationRequested();
                double error = MatchError(source, mask, bounds, down, p, ref budget);
                if (error >= best) continue;
                period = p;
                best = error;
                if (error == 0) break;
            }
            if (period != 0)
            {
                var result = source.Clone();
                for (int y = bounds.Top; y < bounds.Bottom; y++)
                {
                    var row = result.RowSpan(y);
                    var donor = source.RowSpan(down ? start - period + (y - start) % period : y);
                    var holes = mask.RowSpan(y);
                    for (int x = bounds.Left; x < bounds.Right; x++)
                    {
                        if (holes[x] == 0) continue;
                        int sx = down ? x : start - period + (x - start) % period;
                        donor.Slice(sx * 3, 3).CopyTo(row.Slice(x * 3));
                    }
                }
                return result;
            }
        }
        return null;
    }

    private static unsafe double MatchError(ImageBuffer source, ImageBuffer mask, Rectangle b,
        bool down, int period, ref int budget)
    {
        int start = down ? b.Top : b.Left;
        int end = down ? b.Bottom : b.Right;
        int first = Math.Max(0, (down ? b.Left : b.Top) - 1);
        int last = Math.Min(down ? source.Width : source.Height, (down ? b.Right : b.Bottom) + 1);
        int samples = Math.Max(6, 2 * period);
        int step = down ? source.Stride : 3;
        int mStep = down ? mask.Stride : 1;
        int error = 0, compared = 0;
        bool contrast = false;
        var seed = source.RowSpan(b.Top - (down ? 1 : 0)).Slice((b.Left - (down ? 0 : 1)) * 3, 3);
        for (int a = first; a < last; a++)
        {
            byte* p = source.Row(down ? 0 : a) + (down ? 3 * a : 0);
            byte* m = mask.Row(down ? 0 : a) + (down ? a : 0);
            int phase = 0;
            for (int i = start - samples; i < end + samples; i++)
            {
                if (--budget < 0) return double.PositiveInfinity;
                byte* expected = p + (start - samples + phase) * step;
                if (++phase == period) phase = 0;
                if (m[i * mStep] != 0) continue;
                byte* pixel = p + i * step;
                compared++;
                if (!contrast && Math.Abs(pixel[0] - seed[0]) + Math.Abs(pixel[1] - seed[1]) +
                    Math.Abs(pixel[2] - seed[2]) >= 72) contrast = true;
                if (pixel[0] == expected[0] && pixel[1] == expected[1] && pixel[2] == expected[2]) continue;
                for (int c = 0; c < 3; c++)
                {
                    int d = Math.Abs(pixel[c] - expected[c]);
                    if (d > 12) return double.PositiveInfinity;
                    error += d;
                }
            }
        }
        if (error == 0) return 0;
        return contrast ? error / (3.0 * compared) : double.PositiveInfinity;
    }

    // A narrow, nearly constant rim is better evidence for a flat fill than a wider
    // neighbourhood which can include the outline of the balloon or the next control.
    private static unsafe ImageBuffer? FlatInterior(ImageBuffer source, ImageBuffer mask, Rectangle bounds)
    {
        if (bounds.Left == 0 || bounds.Top == 0 || bounds.Right == mask.Width || bounds.Bottom == mask.Height)
            return null;
        int count = 0;
        long blue = 0, green = 0, red = 0;
        int minB = 255, minG = 255, minR = 255, maxB = 0, maxG = 0, maxR = 0;
        for (int y = bounds.Top - 1; y <= bounds.Bottom; y++)
        {
            var row = mask.Row(y);
            for (int x = bounds.Left - 1; x <= bounds.Right; x++)
            {
                if (row[x] != 0) continue;
                if ((x == 0 || row[x - 1] == 0) && (x + 1 == mask.Width || row[x + 1] == 0)
                    && (y == 0 || mask.Row(y - 1)[x] == 0) && (y + 1 == mask.Height || mask.Row(y + 1)[x] == 0)) continue;
                byte* p = source.Row(y) + 3 * x;
                minB = Math.Min(minB, p[0]); maxB = Math.Max(maxB, p[0]);
                minG = Math.Min(minG, p[1]); maxG = Math.Max(maxG, p[1]);
                minR = Math.Min(minR, p[2]); maxR = Math.Max(maxR, p[2]);
                if (minB < 240 || minG < 240 || minR < 240) return null;
                blue += p[0]; green += p[1]; red += p[2]; count++;
            }
        }
        if (count < 12 || Math.Min(blue, Math.Min(green, red)) < 254L * count && (maxB - minB > 2 || maxG - minG > 2 || maxR - minR > 2)) return null;
        byte b = (byte)((blue + count / 2) / count), g = (byte)((green + count / 2) / count), r = (byte)((red + count / 2) / count);
        var output = source.Clone();
        for (int y = bounds.Top; y < bounds.Bottom; y++)
        {
            var row = output.Row(y);
            var holes = mask.Row(y);
            for (int x = bounds.Left; x < bounds.Right; x++)
                if (holes[x] != 0) { row[3 * x] = b; row[3 * x + 1] = g; row[3 * x + 2] = r; }
        }
        return output;
    }

}
