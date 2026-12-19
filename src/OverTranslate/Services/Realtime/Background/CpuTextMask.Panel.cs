using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

internal static partial class CpuTextMask
{
    // A balloon above a coloured list can dip into the top corner of a label.
    // Leaving the arc unmasked still lets its black edge bleed into the fill.
    // Instead follow the exposed profile of the panel down the opposite side,
    // but only when the pixels of the entire row support that reconstruction.
    private static bool TryPanelBelowArc(ImageBuffer source, ImageBuffer gray, Rectangle box)
    {
        int h = box.Height;
        if (h is < 30 or > 120 || box.Width > 1200 || box.Width < 3 * h ||
            box.Top < h / 3 || box.Left < 6 || box.Right + 6 > source.Width) return false;
        int left = box.Left - 5, right = box.Right + 4;
        var above = gray.RowSpan(box.Top - 3);
        int inward = above[left] >= 242 && above[right] <= 218 ? 1 :
            above[right] >= 242 && above[left] <= 218 ? -1 : 0;
        if (inward == 0) return false;
        int plain = inward < 0 ? left : right, side = inward < 0 ? right : left;
        Span<int> start = stackalloc int[box.Width];
        if (!TracePanelArc(gray, box, side, inward, start)) return false;

        Span<byte> profile = stackalloc byte[3 * h];
        int dark = 0, broken = 0;
        for (int y = box.Top; y < box.Bottom; y++)
        {
            var row = source.RowSpan(y);
            var value = gray.RowSpan(y);
            int v = value[plain];
            if (v is < 105 or > 222) return false;
            var tone = profile.Slice((y - box.Top) * 3, 3);
            for (int c = 0; c < 3; c++)
            {
                int u = 3 * plain + c;
                tone[c] = (byte)((row[u - 3] + row[u] + row[u + 3] + 1) / 3);
                if (y != box.Top && Math.Abs(profile[(y - box.Top - 1) * 3 + c] - tone[c]) > 10) return false;
                if (y >= box.Top + h / 4 && Math.Abs(tone[c] - row[3 * side + c]) > 14) return false;
            }
            if (Math.Max(tone[0], Math.Max(tone[1], tone[2])) - Math.Min(tone[0], Math.Min(tone[1], tone[2])) < 28)
                return false;

            // Allow dark lettering and its antialiasing on the measured colour.
            // A bright icon, a rule or a second colour makes the panel unsafe.
            int seen = 0, similar = 0, run = 0, runs = 0;
            for (int i = 0; i < start.Length; i++)
            {
                if (y < start[i]) continue;
                int x = box.X + i;
                if (value[x] >= 236) return false;
                int change = 0;
                for (int c = 0; c < 3; c++)
                {
                    int channel = row[x * 3 + c];
                    if (Math.Abs(channel * v - tone[c] * value[x]) > 48 * v) return false;
                    change = Math.Max(change, Math.Abs(channel - tone[c]));
                }
                if (change <= 16) similar++;
                seen++;
                if (value[x] >= 96) { run = 0; continue; }
                if (y == box.Top || y == box.Bottom - 1 || i == 0 || i == box.Width - 1 || ++run > h) return false;
                if (run == 1) runs++;
                dark++;
            }
            if (similar < seen * .42) return false;
            if (runs >= 4) broken++;
        }
        if (dark < box.Width * h * .05 || broken < h * .22) return false;
        for (int y = box.Top; y < box.Bottom; y++)
        {
            var row = source.RowSpan(y);
            var tone = profile.Slice((y - box.Top) * 3, 3);
            for (int i = 0; i < start.Length; i++)
            {
                if (y < start[i]) continue;
                var pixel = row.Slice((box.X + i) * 3, 3);
                if (Math.Abs(pixel[0] - tone[0]) > 8 || Math.Abs(pixel[1] - tone[1]) > 8 ||
                    Math.Abs(pixel[2] - tone[2]) > 8) tone.CopyTo(pixel);
            }
        }
        return true;
    }

    // Follow a continuous thin stroke from outside the box up to clear paper
    // above the row. Where a letter touches, use the unobstructed stroke width.
    private static bool TracePanelArc(ImageBuffer gray, Rectangle box, int side, int inward, Span<int> start)
    {
        int h = box.Height, limit = box.Top - h / 4;
        int count = 0, prev = 0, first = 0, thin = 0, total = 0, panel = 0;
        start.Fill(box.Top);
        Span<int> thickness = stackalloc int[box.Width];
        thickness.Clear();
        for (int x = side; Math.Abs(x - side) <= 2 * h; x += inward)
        {
            int y = limit;
            while (y < box.Top + h / 4 && gray.RowSpan(y)[x] >= 100) y++;
            if (y < limit + 3 || y >= box.Top + h / 4 || gray.RowSpan(y - 3)[x] < 235 ||
                (count > 0 && Math.Abs(y - prev) > 1)) break;
            if (count == 0) first = y;
            prev = y;
            count++;
            int end = y + 1;
            while (end <= y + 5 && gray.RowSpan(end)[x] < 115) end++;
            int width = end - y;
            if (width <= 4)
            {
                thin++; total += width;
                if (gray.RowSpan(end + 1)[x] is >= 130 and <= 224) panel++;
            }
            if (x < box.Left || x >= box.Right) continue;
            start[x - box.X] = y;
            thickness[x - box.X] = width;
        }
        if (count < h * .7 || first < box.Top + 3 || prev > box.Top - 3 ||
            first - prev < h * .13 || thin < count * .72 || panel < count * .51) return false;
        int typical = (total + thin - 1) / thin;
        for (int i = 0; i < start.Length; i++)
            start[i] += thickness[i] <= 4 ? thickness[i] : typical;
        return true;
    }
}
