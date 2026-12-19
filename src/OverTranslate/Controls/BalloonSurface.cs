using System.Buffers;
using Rectangle = System.Drawing.Rectangle;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverTranslate.Services;
using Color = System.Windows.Media.Color;

namespace OverTranslate.Controls;

/// <summary>
/// The unblurred, repaired paper. A balloon edge can run through the bounding box
/// without running through a single letter. Only the latter needs a local backing.
/// </summary>
internal sealed class BalloonSurface : Border
{
    internal const int Radius = 6;
    internal const int MaxPixels = 512 * 1024;
    private static readonly (int X, int Y, byte Floor)[] Feather = CreateFeather();

    internal static BalloonSurface Place(CaptureBubbleBackdrop page, Rectangle area,
        double dpiX, double dpiY, double originX = 0, double originY = 0,
        IReadOnlyList<TranslatedBlock>? capture = null)
    {
        var surface = new BalloonSurface
        {
            Background = page.CropBrush(area),
            Width = area.Width / dpiX,
            Height = area.Height / dpiY,
        };
        Canvas.SetLeft(surface, (area.X + originX) / dpiX);
        Canvas.SetTop(surface, (area.Y + originY) / dpiY);
        if (capture is not null)
        {
            // A screenshot reuses its repair when the number filter changes.
            // Do not expose the repaired image over a newly hidden neighbour.
            var bounds = new Rect(area.X, area.Y, area.Width, area.Height);
            foreach (var other in capture)
            {
                if (!other.Hidden || !bounds.IntersectsWith(other.Bounds)) continue;
                var hole = new Rect((other.Bounds.X - area.X) / dpiX, (other.Bounds.Y - area.Y) / dpiY,
                    other.Bounds.Width / dpiX, other.Bounds.Height / dpiY);
                var full = surface.Clip ?? new RectangleGeometry(new Rect(0, 0, surface.Width, surface.Height));
                surface.Clip = new CombinedGeometry(GeometryCombineMode.Exclude, full, new RectangleGeometry(hole));
            }
        }
        return surface;
    }

    // Only horizontal source rows can move here. Column groups already had
    // a joint layout pass. Keep this move inside the crop and clear of any
    // other source, even one temporarily hidden by a filter.
    private int _above, _below;
    internal void Reserve(Rect band, Rect source, IReadOnlyList<TranslatedBlock> blocks)
    {
        double up = Math.Min(28, source.Height * .45), down = up;
        foreach (var b in blocks)
        {
            if (b.Bounds == source || b.Bounds.Right <= band.Left || b.Bounds.Left >= band.Right) continue;
            if (b.Bounds.Top < source.Top) up = Math.Min(up, band.Top - b.Bounds.Bottom - 3);
            else down = Math.Min(down, b.Bounds.Top - band.Bottom - 3);
        }
        _above = (int)Math.Max(0, up);
        _below = (int)Math.Max(0, down);
    }

    // Return the nearest vertical move that clears the final ink. Avoid
    // trading one crossing for another, or changing any wrap or type size.
    internal int ClearOffset(BitmapSource image, byte[] mask, int width, int height)
    {
        if ((_above | _below) == 0 || !CanRead(image, mask, width, height)) return 0;
        int bpp = image.Format.BitsPerPixel / 8;
        var pixels = ArrayPool<byte>.Shared.Rent(mask.Length * bpp);
        var ink = ArrayPool<int>.Shared.Rent(mask.Length);
        try
        {
            image.CopyPixels(pixels, width * bpp, 0);
            int count = 0;
            for (int i = 0; i < mask.Length; i++)
                if (mask[i] >= 12) ink[count++] = i;
            if (count == 0 || Clear(0)) return 0;
            int up = Math.Min(_above, ink[0] / width - 2);
            int down = Math.Min(_below, height - 3 - ink[count - 1] / width);
            for (int d = 1; d <= Math.Max(up, down); d++)
            {
                if (d <= up && Clear(-d)) return -d;
                if (d <= down && Clear(d)) return d;
            }
            return 0;

            bool Clear(int dy)
            {
                for (int i = 0; i < count; i++)
                {
                    int p = (ink[i] + dy * width) * bpp;
                    if (pixels[p] < 170 || pixels[p + 1] < 190 || pixels[p + 2] < 190) return false;
                }
                return true;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(ink);
            ArrayPool<byte>.Shared.Return(pixels);
        }
    }

    private static bool CanRead(BitmapSource image, byte[] mask, int width, int height) =>
        image.PixelWidth == width && image.PixelHeight == height && mask.Length == (long)width * height &&
        mask.Length <= MaxPixels && (image.Format == PixelFormats.Bgr24 ||
            image.Format == PixelFormats.Bgr32 || image.Format == PixelFormats.Bgra32);

    private static (int, int, byte)[] CreateFeather()
    {
        var ramp = new List<(int, int, byte)>();
        for (int y = -Radius; y <= Radius; y++)
        for (int x = -Radius; x <= Radius; x++)
        {
            double t = Math.Clamp((Radius - Math.Sqrt(x * x + y * y)) / (Radius - 1.75), 0, 1);
            if (t > 0) ramp.Add((x, y, (byte)Math.Round(245 * t * t * (3 - 2 * t))));
        }
        return [.. ramp];
    }

    // Use the actual WPF ink coverage, not the source OCR shape or a filled cell.
    // The backing changes the image sampled for contrast, never the glyph face.
    internal BitmapSource Protect(BitmapSource image, byte[] mask, int width, int height, Color text)
    {
        if (!CanRead(image, mask, width, height) ||
            OverlayTextColor.ContrastRatio(text, Colors.White) < 3) return image;

        int bpp = image.Format.BitsPerPixel / 8;
        var pixels = ArrayPool<byte>.Shared.Rent(mask.Length * bpp);
        try
        {
            image.CopyPixels(pixels, width * bpp, 0);
            bool changed = false;
            var buffer = ArrayPool<byte>.Shared.Rent(mask.Length);
            try
            {
                var lift = buffer.AsSpan(0, mask.Length);
                lift.Clear();
                for (int i = 0; i < mask.Length; i++)
                {
                    if (mask[i] < 12) continue;
                    int p = i * bpp;
                    if (pixels[p] >= 170 && pixels[p + 1] >= 190 && pixels[p + 2] >= 190) continue;
                    int x = i % width, y = i / width;
                    foreach (var (dx, dy, floor) in Feather)
                    {
                        if ((uint)(x + dx) >= width || (uint)(y + dy) >= height) continue;
                        int j = i + dy * width + dx;
                        lift[j] = Math.Max(lift[j], floor);
                    }
                    changed = true;
                }
                if (!changed) return image;
                for (int i = 0; i < lift.Length; i++)
                {
                    if (lift[i] == 0) continue;
                    int p = i * bpp;
                    for (int j = p; j < p + 3; j++) pixels[j] = Math.Max(pixels[j], lift[i]);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            var paper = BitmapSource.Create(width, height, 96, 96, image.Format, null, pixels, width * bpp);
            var brush = new ImageBrush(paper);
            brush.Freeze();
            Background = brush;
            return paper;
        }
        finally { ArrayPool<byte>.Shared.Return(pixels); }
    }
}
