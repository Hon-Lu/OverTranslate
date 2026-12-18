using System.Windows;
using Rectangle = System.Drawing.Rectangle;
using Color = System.Windows.Media.Color;

namespace OverTranslate.Services;

internal sealed partial class CaptureBubbleBackdrop
{
    internal Rect? Partner(Rect read) => _coverage?.Partner(read);

    internal bool PaperPixel(int x, int y)
    {
        if ((uint)x >= _width || (uint)y >= _height) return false;
        int p = (y * _width + x) * 3;
        return _bgr[p] >= LightPaper.B && _bgr[p + 1] >= LightPaper.G && _bgr[p + 2] >= LightPaper.R;
    }

    internal static Color PaperInk(Color sampled) =>
        OverlayTextColor.EnsureContrast(sampled, LightPaper, ComfortableContrast);

    // Retain the established cell placement for upright targets. If the
    // cells don't all fit, keep their position and defer any backing to the
    // actual letters. Never lift a whole rectangle just to clear a corner.
    internal (Rectangle Area, int X, int Y) PlaceColumn(Rect read, Rect written, double pitch)
    {
        int x = 0, y = 0;
        var area = PaperArea(read, written);
        if (written.IsEmpty || Partner(read) != null || !double.IsFinite(pitch)) return (area, 0, 0);
        var cells = Round(written);
        var start = Clip(Rectangle.Inflate(Round(read), 4, 4));
        if (start.Contains(cells) && Clear(cells)) return (area, 0, 0);
        var room = Clip(Rectangle.Inflate(Round(read), 10, 10));
        int limit = Math.Clamp((int)Math.Ceiling(pitch * .5), 0, 20);
        if (limit > 0 && cells.Width is >= 6 and <= 180 && cells.Height is >= 6 and <= 480 &&
            FindPaper(cells, start, room, limit, out x, out y, out bool originalFit))
        {
            written.Offset(x, y);
            area = PaperArea(read, written);
            if (!originalFit) area = Rectangle.Union(area, Clip(Rectangle.Inflate(Round(read), 11, 11)));
            return (area, x, y);
        }
        return (area, 0, 0);
    }

    internal Rectangle PaperArea(Rect read, Rect written)
    {
        var rect = Rectangle.Inflate(Round(read), 4, 4);
        if (!written.IsEmpty) rect = Rectangle.Union(rect, Rectangle.Inflate(Round(written), 6, 6));
        return Clip(rect);
    }
}
