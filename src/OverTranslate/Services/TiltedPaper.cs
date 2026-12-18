using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Controls;
using ImageBuffer = OverTranslate.Imaging.ImageBuffer;
using OverTranslate.Layout;
using OverTranslate.Services.Ocr;
using Point = System.Windows.Point;
using Rectangle = System.Drawing.Rectangle;

namespace OverTranslate.Services;

/// <summary>
/// A light page viewed in the text's own axes. The OCR quad includes margin (sometimes a
/// ruled edge or a seal). A blur of its upright bounds borrows the picture outside that
/// page. Show the actual repair at its original pixel registration, clipped to the writing.
/// </summary>
internal sealed record TiltedPaper(Rect Room, Point[] Outline, Rectangle Pixels)
{
    internal Border Surface(CaptureBubbleBackdrop page, Func<Point, Point> toCanvas)
    {
        var left = toCanvas(new Point(Pixels.Left, Pixels.Top));
        var right = toCanvas(new Point(Pixels.Right, Pixels.Bottom));
        var surface = new Border
        {
            Background = page.CropBrush(Pixels),
            Width = right.X - left.X,
            Height = right.Y - left.Y,
            Clip = TiltedPlacement.Shape([Outline], toCanvas, left.X, left.Y),
        };
        Canvas.SetLeft(surface, left.X);
        Canvas.SetTop(surface, left.Y);
        return surface;
    }

    internal static unsafe TiltedPaper? Find(TiltedText tilt, BitmapData raw, ImageBuffer repaired)
    {
        if (raw.Width != repaired.Width || raw.Height != repaired.Height || repaired.Type != Imaging.PixelType.U8C3)
            return null;
        var box = tilt.Box;
        if (box.IsEmpty || !double.IsFinite(box.X + box.Y + box.Width + box.Height + tilt.Degrees) ||
            box.Width < 16 || box.Height < 16 || box.Width * box.Height > 350000) return null;

        var shape = tilt.Outline;
        if (shape.Any(p => !double.IsFinite(p.X + p.Y) ||
            p.X < 1 || p.Y < 1 || p.X >= raw.Width - 1 || p.Y >= raw.Height - 1)) return null;
        int width = (int)box.Width, height = (int)box.Height;
        var right = (shape[1] - shape[0]) / box.Width;
        var down = (shape[3] - shape[0]) / box.Height;
        var origin = shape[0] + (right + down) * 0.5;

        // Require a clearly separated dark ink and light paper. Estimate the ink floor
        // within the actual quad, never from the triangular areas outside the turn.
        Span<int> histogram = stackalloc int[64];
        histogram.Clear();
        int paper = 0, white = 0, count = width * height;
        for (int y = 0; y < height; y++)
        {
            var p = origin + down * y;
            for (int x = 0; x < width; x++, p += right)
            {
                int i = (int)p.X * 3;
                byte* before = (byte*)raw.Scan0 + (long)(int)p.Y * raw.Stride + i;
                int high = Max(before);
                if (high < histogram.Length) histogram[high]++;
                if (Min(before) >= 145) paper++;
                if (Min(repaired.Row<byte>((int)p.Y) + i) >= 205) white++;
            }
        }
        if (paper * 10 < count * 7) return null;
        int ink = 0, threshold = 0;
        while (threshold < histogram.Length && ink * 100 < count) ink += histogram[threshold++];
        if (ink * 100 < count) return null;

        // Keep punctuation (including thin terminal dots) on unobstructed sheets. On
        // illustrated stock require a stroke core, not scattered speckles in the margin.
        var room = box;
        if (white * 100 < count * 99)
        {
            // A sheared or horizontal block may contain a number of unrelated lines.
            // Only tighten a column group whose measured ink spans both dimensions.
            if (!tilt.Column) return null;
            int first = width, last = -1, top = height, bottom = -1;
            // A little colour variation above the darkest 1% accommodates antialiasing.
            threshold += 12;
            for (int y = 0; y < height; y++)
            {
                var p = origin + down * y;
                for (int x = 0; x < width; x++, p += right)
                {
                    byte* before = (byte*)raw.Scan0 + (long)(int)p.Y * raw.Stride + (int)p.X * 3;
                    if (Max(before) >= threshold) continue;
                    int hits = 0;
                    for (int j = -1; j <= 1; j++)
                        for (int i = -1; i <= 1; i++)
                            if (Max(before + j * raw.Stride + i * 3) < threshold) hits++;
                    if (hits < 5) continue;
                    first = Math.Min(first, x);
                    top = Math.Min(top, y);
                    last = Math.Max(last, x);
                    bottom = Math.Max(bottom, y);
                }
            }

            if (last - first < width / 3 || bottom - top < height / 3) return null;
            room = new Rect(box.Left + first, box.Top + top, last - first + 1, bottom - top + 1);
            room.Inflate(6, 6);
            room.Intersect(box);

            // A remaining dark band is not a safe place for dark type.
            int dim = 0;
            for (int y = (int)(room.Top - box.Top); y < room.Bottom - box.Top; y++)
            {
                var p = origin + down * y + right * (room.Left - box.Left);
                for (int x = 0; x < (int)room.Width; x++, p += right)
                    if (Min(repaired.Row<byte>((int)p.Y) + (int)p.X * 3) < 145) dim++;
            }
            if (dim * 100 > room.Width * room.Height) return null;
        }

        var corners = tilt.Corners(room);
        var bounds = TiltedText.Enclosing(corners);
        return new TiltedPaper(room, corners, Rectangle.FromLTRB(
            (int)Math.Floor(bounds.Left), (int)Math.Floor(bounds.Top),
            (int)Math.Ceiling(bounds.Right), (int)Math.Ceiling(bounds.Bottom)));

        static int Min(byte* bgr) => Math.Min(bgr[0], Math.Min(bgr[1], bgr[2]));
        static int Max(byte* bgr) => Math.Max(bgr[0], Math.Max(bgr[1], bgr[2]));
    }
}
