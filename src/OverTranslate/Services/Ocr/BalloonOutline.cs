using System.Drawing;
using System.Drawing.Imaging;
using Rect = System.Windows.Rect;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// Reads the outline outside a potential stack of lettering. A speech balloon has sides
/// that follow the writing, then draw in above AND below it. A box around each menu item,
/// the edges of the screen and the lack of a background are not evidence to join anything.
/// </summary>
internal static class BalloonOutline
{
    // Side positions are sampled in line-height units. Use a strip local to the lettering,
    // never a full-frame conversion in the live path.
    internal static bool Encloses(Bitmap image, List<OcrTextBlock> lines, Rect box, double height)
    {
        try
        {
            if (box.Left < 0 || box.Top < 0 || box.Right > image.Width || box.Bottom > image.Height)
                return false;
            int pad = (int)Math.Ceiling(height * 3.5);
            var area = Rectangle.FromLTRB(
                Math.Max(0, (int)box.Left - pad), Math.Max(0, (int)box.Top - pad),
                Math.Min(image.Width, (int)Math.Ceiling(box.Right) + pad),
                Math.Min(image.Height, (int)Math.Ceiling(box.Bottom) + pad));
            var data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                return Measure(data, area, lines, box, height);
            }
            finally
            {
                image.UnlockBits(data);
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            // A frame already in use offers no evidence.
            return false;
        }
    }

    private static unsafe bool Measure(BitmapData pixels, Rectangle area,
        List<OcrTextBlock> lines, Rect box, double height)
    {
        int width = area.Width;
        int step = Math.Max(1, (int)Math.Round(height / 12));
        int centre = (int)Math.Round(box.Left + box.Width / 2) - area.Left;
        byte* Row(int y) => (byte*)pixels.Scan0 + (long)(y - area.Top) * pixels.Stride;
        static int Shade(byte* p) => (p[2] * 77 + p[1] * 150 + p[0] * 29) >> 8;

        // Estimate the paper level inside the stack. Either polarity of ink is fine.
        Span<int> histogram = stackalloc int[16];
        histogram.Clear();
        int paper = 0;
        for (int y = (int)box.Top; y < box.Bottom; y += step)
        {
            var row = Row(y);
            for (int x = (int)box.Left; x < box.Right; x += step)
            {
                int bin = Shade(row + 4 * (x - area.Left)) >> 4;
                if (++histogram[bin] > histogram[paper]) paper = bin;
            }
        }
        paper = paper * 16 + 8;
        int contrast = paper < 64 ? 24 : 40;

        int Edge(byte* row, int start, int sign)
        {
            int stop = sign < 0 ? centre : width - 1 - centre;
            for (int i = start; i <= stop; i++)
                if (Math.Abs(Shade(row + (centre + sign * i) * 4) - paper) >= contrast)
                    return i;
            return -1;
        }

        // The detector pads its boxes. Start the search just inside their ends.
        int first = (int)(lines[0].LayoutBounds.Top + lines[0].LayoutBounds.Height * .3);
        int last = (int)(lines[^1].LayoutBounds.Bottom - lines[^1].LayoutBounds.Height * .3);
        int samples = (area.Height - 1) / step + 1;
        if (samples > 512) return false;
        Span<int> left = stackalloc int[samples];
        Span<int> right = stackalloc int[samples];
        Span<int> radii = stackalloc int[samples];
        int count = 0;
        for (int j = 0; j < samples; j++)
        {
            int y = area.Top + j * step;
            int start = 1;
            foreach (var line in lines)
            {
                var r = line.LayoutBounds;
                if (Math.Abs(y - r.Top - r.Height * .5) <= r.Height * .32)
                    start = Math.Max(start, (int)(r.Width * .5 - height * .1));
            }

            var row = Row(y);
            left[j] = Edge(row, start, -1);
            right[j] = Edge(row, start, 1);
            int near = Math.Min(left[j], right[j]);
            int far = Math.Max(left[j], right[j]);
            if (y >= first && y <= last && near * 1.55 >= far && far >= box.Width * .40)
                radii[count++] = (near + far) / 2;
        }
        if (count == 0) return false;
        radii[..count].Sort();
        int radius = radii[count / 2];

        int rows = 0, both = 0, onLeft = 0, onRight = 0;
        int topLeft = 0, topRight = 0, bottomLeft = 0, bottomRight = 0;
        int top = 0, bottom = 0;
        bool Side(int d) => d >= radius * .72 && d <= radius * 1.30;
        bool Taper(int d) => d >= radius * .2 && d <= radius * .88;
        for (int j = 0; j < samples; j++)
        {
            int y = area.Top + j * step;
            int far = Math.Max(left[j], right[j]);
            bool paired = far <= Math.Min(left[j], right[j]) * 1.55;
            bool together = paired && Taper(far);
            if (y >= first && y <= last)
            {
                rows++;
                if (Side(left[j])) onLeft++;
                if (Side(right[j])) onRight++;
                if (paired && Side(far)) both++;
            }
            else if (y < first)
            {
                if (together) top++;
                if (Taper(left[j])) topLeft++;
                if (Taper(right[j])) topRight++;
            }
            else
            {
                if (together) bottom++;
                if (Taper(left[j])) bottomLeft++;
                if (Taper(right[j])) bottomRight++;
            }
        }
        if (rows == 0) return false;

        // In linked balloons the shared side can be open. Require the other
        // side to outline the whole stack, including both ends, and keep
        // some bilateral evidence. A single vertical edge is not sufficient.
        bool leftBends = Math.Min(topLeft, bottomLeft) * step >= .20 * height;
        bool rightBends = Math.Min(topRight, bottomRight) * step >= .20 * height;
        if (both >= rows * .60 && Math.Min(top, bottom) * step >= .16 * height) return true;
        return lines.Count >= 3 && box.Width <= box.Height * 1.1 && both >= rows * .20 &&
            ((leftBends && onLeft >= rows * .85) || (rightBends && onRight >= rows * .85));
    }
}
