using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

internal static class Balloon
{
    public static unsafe ImageBuffer? TryFill(ImageBuffer src, ImageBuffer mask, Rectangle b)
    {
        if (b.Width < 48 || b.Height < 14 || b.Height > 480 || b.Width > 1200 ||
            b.Left < 2 || b.Top < 2 || b.Right >= src.Width - 1 || b.Bottom >= src.Height - 1) return null;
        int rim = 0, white = 0, sum = 0;
        for (int y = b.Top - 1; y <= b.Bottom; y++)
        {
            var m = mask.Row(y);
            for (int x = b.Left - 1; x <= b.Right; x++)
            {
                if (m[x] != 0 || (m[x - 1] | m[x + 1] | mask.Row(y - 1)[x] | mask.Row(y + 1)[x]) == 0) continue;
                var p = src.Row(y) + 3 * x;
                rim++;
                if (p[0] >= 240 && p[1] >= 240 && p[2] >= 240) { white++; sum += p[0] + p[1] + p[2]; }
                if (rim == 64 && white < 22) return null;
            }
        }
        if (white < 100 || white < rim * .72 || white == rim) return null;
        int paper = (int)Math.Round(sum / (3.0 * white));
        double cx = b.Left + (b.Width - 1) * .5, cy = b.Top + (b.Height - 1) * .5;
        const int rays = 80;
        Span<(double x, double y, double width, int tone)> points = stackalloc (double, double, double, int)[rays];
        int count = 0;
        Span<double> matrix = stackalloc double[30]; matrix.Clear();
        Span<double> v = stackalloc double[6];
        for (int i = 0; i < rays; i++)
        {
            double angle = i * 2 * Math.PI / rays;
            double dx = Math.Cos(angle) * b.Width, dy = Math.Sin(angle) * b.Height;
            double norm = Math.Sqrt(dx * dx + dy * dy); dx /= norm; dy /= norm;
            int start = 0, shade = 255, quiet = 0;
            for (int k = 1; k < Math.Min(900, norm * 3); k++)
            {
                int x = (int)Math.Round(cx + k * dx), y = (int)Math.Round(cy + k * dy);
                if ((uint)x >= (uint)src.Width || (uint)y >= (uint)src.Height) break;
                if (mask.Row(y)[x] != 0) { quiet = 0; start = 0; continue; }
                var p = src.Row(y) + x * 3;
                int value = (p[0] + p[1] + p[2]) / 3;
                if (start == 0)
                {
                    if (value >= 233) { quiet++; continue; }
                    if (quiet < 3) break;
                    if (value > 130) continue;
                    start = k;
                }
                if (value <= 130) { shade = Math.Min(shade, value); continue; }
                if (k - start < 2 || k - start > 22 || shade > 65) break;
                double radius = (start + k - 1) * .5;
                double u = radius * dx / b.Width, w = radius * dy / b.Height;
                points[count++] = (u, w, k - start, shade);
                v[0] = u * u; v[1] = u * w; v[2] = w * w; v[3] = u; v[4] = w; v[5] = 1;
                for (int r = 0; r < 5; r++) for (int c = 0; c < 6; c++) matrix[r * 6 + c] += v[r] * v[c];
                break;
            }
        }
        if (count < rays * .54) return null;
        // Solve A x² + B xy + C y² + D x + E y = 1 in normalised coordinates.
        for (int k = 0; k < 5; k++)
        {
            double pivot = matrix[k * 6 + k];
            if (pivot < 1e-5) return null;
            for (int c = k; c < 6; c++) matrix[k * 6 + c] /= pivot;
            for (int r = 0; r < 5; r++) if (r != k)
            {
                double f = matrix[r * 6 + k];
                for (int c = k; c < 6; c++) matrix[r * 6 + c] -= f * matrix[k * 6 + c];
            }
        }
        double A = matrix[5] / (b.Width * b.Width), B = matrix[11] / (b.Width * b.Height), C = matrix[17] / (b.Height * b.Height);
        double D = matrix[23] / b.Width, E = matrix[29] / b.Height;
        if (A <= 0 || C <= 0 || B * B >= 3.95 * A * C) return null;
        Span<double> widths = stackalloc double[count];
        Span<int> tones = stackalloc int[count];
        double residual = 0;
        int quadrants = 0;
        for (int i = 0; i < count; i++)
        {
            var point = points[i]; double x = point.x * b.Width, y = point.y * b.Height;
            quadrants |= 1 << ((x > 0 ? 1 : 0) + (y > 0 ? 2 : 0));
            double gx = 2 * A * x + B * y + D, gy = 2 * C * y + B * x + E;
            double g = Math.Sqrt(gx * gx + gy * gy);
            double error = (A * x * x + B * x * y + C * y * y + D * x + E * y - 1) / g;
            if (!double.IsFinite(error) || Math.Abs(error) > 1.65) return null;
            residual += error * error;
            widths[i] = point.width * (x * gx + y * gy) / (g * Math.Sqrt(x * x + y * y)); tones[i] = point.tone;
        }
        if (quadrants != 15 || residual > count * .42) return null;
        widths.Sort(); tones.Sort();
        double half = widths[count / 2] * .5;
        if (half < .8 || widths[count * 9 / 10] - widths[count / 10] > 2.25 || tones[count * 9 / 10] - tones[count / 10] > 22) return null;
        // Do not paint a guessed contour over visible artwork or a tail.
        int disagreement = 0, checkedPixels = 0;
        for (int y = b.Top - 1; y <= b.Bottom; y++)
            for (int x = b.Left - 1; x <= b.Right; x++)
            {
                double d = Distance(x - cx, y - cy);
                if (mask.Row(y)[x] != 0)
                {
                    if (d <= half + .5) continue;
                    // The outside of a speech balloon may be a drawing. White is only a
                    // defensible continuation if an outward sample confirms the same paper.
                    int sx = x, sy = y;
                    double nx = 2 * A * (x - cx) + B * (y - cy) + D, ny = 2 * C * (y - cy) + B * (x - cx) + E;
                    double norm = Math.Max(Math.Abs(nx), Math.Abs(ny));
                    if (norm < 1e-8) return null;
                    for (int k = 1; k <= 16 && mask.Row(sy)[sx] != 0; k++)
                    {
                        sx = x + (int)Math.Round(k * nx / norm); sy = y + (int)Math.Round(k * ny / norm);
                        if ((uint)sx >= (uint)src.Width || (uint)sy >= (uint)src.Height) return null;
                    }
                    byte* exterior = src.Row(sy) + 3 * sx;
                    if (mask.Row(sy)[sx] != 0 || Math.Min(exterior[0], Math.Min(exterior[1], exterior[2])) < 236) return null;
                    continue;
                }
                if (d > half + 1) continue;
                var p = src.Row(y) + 3 * x;
                if ((d < -half - 1 && Math.Min(p[0], Math.Min(p[1], p[2])) < 226) ||
                    (Math.Abs(d) < half - .9 && Math.Max(p[0], Math.Max(p[1], p[2])) > 132)) disagreement++;
                checkedPixels++;
            }
        if (checkedPixels < 15 || disagreement > checkedPixels * .005) return null;
        var output = src.Clone();
        for (int y = b.Top; y < b.Bottom; y++)
            for (int x = b.Left; x < b.Right; x++)
            {
                if (mask.Row(y)[x] == 0) continue;
                double dist = Distance(x - cx, y - cy);
                double alpha = Math.Clamp(half + .5 - Math.Abs(dist), 0, 1);
                int value = (int)Math.Round(paper + (tones[count / 2] - paper) * alpha);
                byte* p = output.Row(y) + 3 * x;
                p[0] = p[1] = p[2] = (byte)value;
            }
        return output;
        double Distance(double x, double y)
        {
            double gx = 2 * A * x + B * y + D, gy = 2 * C * y + B * x + E;
            return (A * x * x + B * x * y + C * y * y + D * x + E * y - 1) / Math.Max(1e-9, Math.Sqrt(gx * gx + gy * gy));
        }
    }
}
