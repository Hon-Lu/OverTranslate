using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

internal static partial class CpuTextMask
{
    // A balloon outline can be only one clear pixel from the lettering. The
    // ordinary mask grows beyond that gap. When a whole OCR row has an intact
    // ring of identical paper, remove its strokes directly inside the ring.
    private static bool TryBalloonRow(ImageBuffer source, ImageBuffer gray, CpuTextRegion line)
    {
        if (line.Within is not null || line.Height is < 10 or > 96 || line.Width < 1.5 * line.Height ||
            line.Width * line.Height > 100_000) return false;
        var box = Clip(line.X, line.Y, line.X + line.Width, line.Y + line.Height, source.Size);
        if (box.Left < 1 || box.Top < 1 || box.Right >= source.Width || box.Bottom >= source.Height) return false;

        byte paper = gray.RowSpan(box.Top - 1)[box.Left];
        if (paper is > 20 and < 235) return false;
        int plain = 0, ink = 0, written = 0;
        for (int y = box.Top - 1; y <= box.Bottom; y++)
        {
            var row = gray.RowSpan(y);
            var bgr = source.RowSpan(y);
            int runs = 0, length = 0;
            for (int x = box.Left - 1; x <= box.Right; x++)
            {
                // The original luma must agree with every channel of the working
                // copy. A neighbouring repair cannot supply evidence of paper.
                byte value = row[x];
                if (bgr[3 * x] != value || bgr[3 * x + 1] != value || bgr[3 * x + 2] != value) return false;
                if (value == paper)
                {
                    if (box.Contains(x, y)) plain++;
                    length = 0;
                    continue;
                }
                if (!box.Contains(x, y) || ++length > box.Height) return false;
                if (length == 1) runs++;
                if (Math.Abs(value - paper) >= 128) ink++;
                else if (!BesideInk(gray, box, x, y, paper)) return false;
            }
            if (runs >= 3) written++;
        }

        int area = box.Width * box.Height;
        if (plain * 2 < area || ink * 25 < area || written * 4 < box.Height) return false;
        for (int y = box.Top; y < box.Bottom; y++)
            source.RowSpan(y).Slice(3 * box.Left, 3 * box.Width).Fill(paper);
        return true;
    }

    // Allow antialiasing beside a stroke, never a gradient or isolated shading.
    private static bool BesideInk(ImageBuffer gray, Rectangle box, int x, int y, byte paper)
    {
        int left = Math.Max(box.Left, x - 2), right = Math.Min(box.Right, x + 3);
        for (int v = Math.Max(box.Top, y - 2); v < Math.Min(box.Bottom, y + 3); v++)
        {
            var row = gray.RowSpan(v);
            for (int u = left; u < right; u++)
                if (Math.Abs(row[u] - paper) >= 128) return true;
        }
        return false;
    }
}
