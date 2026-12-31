using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

internal static class PixelShadow
{
    // Infer the grid from the narrowest bright stroke of an integer-scaled font.
    // Mixed face shades, one-pixel strokes and unmasked faces are inconclusive.
    internal static void Complete(ImageBuffer source, ImageBuffer mask, Rectangle box)
    {
        int step = int.MaxValue, face = -1, runs = 0;
        int left = box.Right, top = box.Bottom, right = box.Left, bottom = box.Top;
        for (int y = box.Top; y < box.Bottom; y++)
        {
            var row = source.RowSpan(y);
            var ink = mask.RowSpan(y);
            for (int x = box.Left; x < box.Right;)
            {
                if (row[x * 3] < 208 || Shade(row, x) < 208) { x++; continue; }
                if (face < 0) face = row[x * 3];
                int start = x;
                do
                {
                    if (ink[x] == 0 || row[x * 3] != face) return;
                    x++;
                } while (x < box.Right && Shade(row, x) >= 208);
                if (x - start == 1) return;
                step = Math.Min(step, x - start);
                left = Math.Min(left, start);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = y + 1;
                runs++;
            }
        }
        if (step > 6 || runs < step * 12 || right - left < 2 * box.Height ||
            (right - left) % step != 0 || (bottom - top) % step != 0) return;
        var area = Rectangle.FromLTRB(left, top, right + step, bottom + step);
        if (!box.Contains(Rectangle.Inflate(area, 1, 1))) return;
        if (!Verify(source, mask, area, face, step, out int dark)) return;
        for (int y = area.Top; y < area.Bottom; y++)
        {
            var row = source.RowSpan(y);
            var ink = mask.RowSpan(y);
            for (int x = area.Left; x < area.Right; x++)
                if (Shade(row, x) == dark) ink[x] = 255;
        }
    }

    // Every bright pixel must project to a matching dark copy or another stroke.
    // Unsupported dark pixels, even a rule touching the outside, veto the row.
    private static bool Verify(ImageBuffer source, ImageBuffer mask, Rectangle area, int face, int step, out int dark)
    {
        dark = -1;
        int total = 0, missing = 0;
        bool completeDrop = true, needsDrop = false;
        bool Ink(int value) => value == face || value is >= 0 and <= 24;
        for (int y = area.Top - 1; y <= area.Bottom; y++)
        {
            var row = source.RowSpan(y);
            for (int x = area.Left - 1; x <= area.Right; x++)
            {
                int shade = Shade(row, x);
                if (shade == face)
                {
                    var below = source.RowSpan(y + step);
                    if (!Ink(Shade(below, x + step))) return false;
                    completeDrop &= Ink(Shade(below, x));
                    continue;
                }
                if (shade is < 0 or > 24) continue;
                if (dark < 0) dark = shade;
                if (shade != dark || !area.Contains(x, y)) return false;
                bool diagonal = x >= area.Left + step && y >= area.Top + step &&
                    Shade(source.RowSpan(y - step), x - step) == face;
                bool down = y >= area.Top + step && Shade(source.RowSpan(y - step), x) == face;
                if (!diagonal && !down && (x < area.Left + step || Shade(row, x - step) != face)) return false;
                total++;
                if (mask.RowSpan(y)[x] != 0) continue;
                // Some fonts fill the step below each stroke as well. Require
                // that second copy across the whole line before trusting it.
                if (!diagonal && !down) return false;
                needsDrop |= !diagonal;
                // Only finish a solid shadow cell already partly covered by this mask.
                int left = x - (x - area.Left) % step;
                int top = y - (y - area.Top) % step;
                bool covered = false;
                for (int v = top; v < top + step; v++)
                {
                    if (source.RowSpan(v).Slice(left * 3, step * 3).IndexOfAnyExcept((byte)dark) >= 0) return false;
                    covered |= mask.RowSpan(v).Slice(left, step).Contains((byte)255);
                }
                if (!covered) return false;
                missing++;
            }
        }
        return (!needsDrop || completeDrop) && total >= 16 * step * step && missing > 0 && missing * 4 <= total;
    }

    private static int Shade(ReadOnlySpan<byte> row, int x)
    {
        int i = 3 * x;
        return row[i] == row[i + 1] && row[i] == row[i + 2] ? row[i] : -1;
    }
}
