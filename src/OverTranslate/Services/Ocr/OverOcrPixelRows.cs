using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using TextBox = RapidOcrNet.TextBox;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// OverOCR's pixel detector works on one RGB sample per logical pixel. Map the rows back onto
/// the same smoothed detector frame used by the recognizer and OT's existing layout pipeline.
/// </summary>
internal static class OverOcrPixelRows
{
    private const int Context = 6;
    private static readonly double MinLogit = Math.Log(0.52 / (1 - 0.52));

    // Bound the extra CNN and flood-fill buffers on very large integer-scaled surfaces.
    // The shared detector already has its own size limit and can read the same smoothed frame.
    internal static bool Fits(int width, int height, PixelArtSmoothing.Grid grid) =>
        ((long)width / grid.BlockX + 2) * ((long)height / grid.BlockY + 2) <= 1024 * 1024;

    internal static IReadOnlyList<TextBox> Detect(InferenceSession model, SKBitmap source,
        PixelArtSmoothing.Grid grid, double ratioX, double ratioY, int padding, System.Drawing.Point offset)
    {
        int bx = grid.BlockX, by = grid.BlockY;
        int u = (bx - grid.PhaseX) % bx, v = (by - grid.PhaseY) % by;
        int columns = (source.Width + u + bx - 1) / bx, rows = (source.Height + v + by - 1) / by;
        // Align whole logical cells relative to the original crop, accounting for partial blocks.
        int px = Context + OverOcrAlignment.Mod((int)Math.Ceiling((double)(offset.X - u) / bx), 4);
        int py = Context + OverOcrAlignment.Mod((int)Math.Ceiling((double)(offset.Y - v) / by), 4);
        int width = (columns + Context + px + 3) & ~3, height = (rows + Context + py + 3) & ~3;
        var input = new DenseTensor<float>([1, 3, height, width]);
        var data = input.Buffer.Span;
        var raw = source.GetPixelSpan();
        int plane = width * height;
        for (int y = 0; y < height; y++)
        {
            int line = source.RowBytes * Math.Clamp((y - py) * by + by / 2 - v, 0, source.Height - 1);
            for (int x = 0, i = y * width; x < width; x++, i++)
            {
                int j = line + 4 * Math.Clamp((x - px) * bx + bx / 2 - u, 0, source.Width - 1);
                data[i] = raw[j + 2] * (2f / 255) - 1;
                data[plane + i] = raw[j + 1] * (2f / 255) - 1;
                data[2 * plane + i] = raw[j] * (2f / 255) - 1;
            }
        }

        using var output = model.Run([NamedOnnxValue.CreateFromTensor("image", input)]);
        var map = (DenseTensor<float>)output[0].AsTensor<float>();
        if (!map.Dimensions.SequenceEqual([1, 5, height / 2, width / 2]))
            throw new InvalidOperationException("Unexpected OverOCR pixel detector shape");

        int X(double cell) => padding + (int)Math.Round(Math.Clamp((cell - px) * bx - u, 0, source.Width - 1) * ratioX);
        int Y(double cell) => padding + (int)Math.Round(Math.Clamp((cell - py) * by - v, 0, source.Height - 1) * ratioY);

        var result = new List<TextBox>();
        int nx = width / 2, ny = height / 2, size = nx * ny;
        var scores = map.Buffer.Span;
        var seen = new bool[size];
        var queue = new int[size];
        for (int start = 0; start < size; start++)
        {
            if (seen[start] || scores[start] < MinLogit) continue;
            int count = Collect(start, scores, nx, ny, seen, queue);
            if (count < 3) continue;

            // Five channels: probability logit, vertical offset, log height, left and right spans.
            // A row's score weights its centre and height. Only its end cells vote for either end.
            int lo = nx, hi = -1;
            double centerSum = 0, heightSum = 0, sum = 0, peak = 0;
            for (int i = 0; i < count; i++)
            {
                int j = queue[i], x = j % nx, y = j / nx;
                lo = Math.Min(lo, x);
                hi = Math.Max(hi, x);
                double confidence = 1 / (1 + Math.Exp(-scores[j]));
                sum += confidence;
                peak = Math.Max(peak, confidence);
                centerSum += confidence * (2 * y + 1 + 5 * scores[size + j]);
                heightSum += confidence * 10 * Math.Exp(Math.Clamp(scores[2 * size + j], -1.4f, 1.4f));
            }
            if (hi == lo || sum / count < 0.63 || peak < 0.69) continue;
            double center = centerSum / sum, rowHeight = heightSum / sum;
            if (rowHeight < 4 || center < py || center >= rows + py) continue;

            double left = 0, right = 0;
            int leftCount = 0, rightCount = 0;
            for (int i = 0; i < count; i++)
            {
                int j = queue[i], x = j % nx;
                if (x - lo <= 1)
                {
                    left += x * 2 + 1 - Math.Clamp(scores[3 * size + j] * 12, 0, 11);
                    leftCount++;
                }
                if (hi - x <= 1)
                {
                    right += x * 2 + 1 + Math.Clamp(scores[4 * size + j] * 12, 0, 11);
                    rightCount++;
                }
            }
            left /= leftCount;
            right /= rightCount;
            if (right - left < 0.48 * rowHeight || left >= columns + px || right < px) continue;

            double dx = rowHeight * 0.17 + 0.45, dy = rowHeight * 0.62;
            int x0 = X(left - dx), x1 = X(right + dx), y0 = Y(center - dy), y1 = Y(center + dy);
            if (x1 - x0 < 5 || y1 - y0 < 4) continue;
            result.Add(new TextBox
            {
                Score = (float)(sum / count),
                BoxPoints = [new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)],
            });
        }
        return result.OrderByDescending(r => r.Score).Take(256)
            .OrderBy(r => r.BoxPoints[0].Y).ThenBy(r => r.BoxPoints[0].X).ToList();
    }

    private static int Collect(int start, ReadOnlySpan<float> scores, int nx, int ny, bool[] seen, int[] queue)
    {
        queue[0] = start;
        seen[start] = true;
        int count = 1;
        for (int i = 0; i < count; i++)
        {
            int j = queue[i], x = j % nx, y = j / nx;
            for (int row = Math.Max(0, y - 1); row <= Math.Min(ny - 1, y + 1); row++)
            for (int col = Math.Max(0, x - 1); col <= Math.Min(nx - 1, x + 1); col++)
            {
                int index = row * nx + col;
                if (seen[index] || scores[index] < MinLogit) continue;
                seen[index] = true;
                queue[count++] = index;
            }
        }
        return count;
    }
}
