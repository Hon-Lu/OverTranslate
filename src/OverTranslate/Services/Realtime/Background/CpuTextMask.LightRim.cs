using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

internal static partial class CpuTextMask
{
    // A pale outline on tinted paper can be much fainter than the ink it encloses.
    // Look for narrow bright peaks between dark strokes and a flat light shoulder.
    private static unsafe bool HasLightRim(ImageBuffer gray, ImageBuffer mask, Rectangle box, out Rectangle b)
    {
        b = default;
        if (gray.Width < 16 || gray.Height < 16 || box.Height > 112 || box.Width > 1200) return false;
        b = Rectangle.Intersect(box, new Rectangle(8, 8, gray.Width - 16, gray.Height - 16));
        if (b.Width < 40 || b.Height < 18) return false;

        int up = 0, down = 0, left = b.Right, right = b.Left;
        for (int y = b.Top; y < b.Bottom; y++)
        {
            byte* row = gray.Row(y);
            for (int x = b.Left; x < b.Right; x++)
            {
                if (row[x] < 242 || mask.Row(y)[x] != 0) continue;
                bool above = Peak(row + x, -gray.Stride);
                if (!above && !Peak(row + x, gray.Stride)) continue;
                if (above) up++;
                else down++;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
            }
        }
        return Math.Min(up, down) >= Math.Max(5, b.Width / 16) &&
            up + down >= b.Width / 3 && right - left >= b.Width / 2;
    }

    private static unsafe void CompleteLightRim(ImageBuffer gray, ImageBuffer mask, Rectangle b)
    {
        for (int y = b.Top; y < b.Bottom; y++)
        {
            byte* row = gray.Row(y);
            for (int x = b.Left; x < b.Right; x++)
            {
                if (row[x] < 241) continue;
                if (!Peak(row + x, gray.Stride) && !Peak(row + x, -gray.Stride) &&
                    !Peak(row + x, 1) && !Peak(row + x, -1)) continue;
                for (int j = -2; j <= 2; j++)
                    mask.RowSpan(y + j).Slice(x - 2, 5).Fill(255);
            }
        }
    }

    private static unsafe bool Peak(byte* p, int step)
    {
        int outer = p[step * 5];
        if (outer < 162 || p[0] - outer < 9 || Math.Abs(outer - p[step * 8]) > 5) return false;
        if (p[step] < outer - 5 || p[2 * step] < outer - 5 || p[3 * step] < outer - 5) return false;
        return p[-2 * step] < 114 || p[-3 * step] < 114 || p[-4 * step] < 114 || p[-5 * step] < 114;
    }
}
