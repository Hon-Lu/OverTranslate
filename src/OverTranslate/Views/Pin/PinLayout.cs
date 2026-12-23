using System.Drawing;
using OverTranslate.Services;

namespace OverTranslate.Views.Pin;

/// <summary>All positions and picture sizes are in physical pixels. Only chrome uses monitor DPI.</summary>
internal static class PinLayout
{
    internal const double MinScale = .25;
    internal const double MaxScale = 4;
    internal const double MinOpacity = .2;

    // The compact bar has one 28 DIP button, 3 DIP padding and a 1 DIP border on each side.
    private const int ToolbarSide = 36;
    private const int ToolbarInset = 3;
    private const int MinimumSide = ToolbarSide + 2 * ToolbarInset;

    public static double ClampOpacity(double requested) => Math.Clamp(requested, MinOpacity, 1);

    public static int FrameWidth(double dpi) => Math.Max(1, (int)Math.Round(dpi));

    // Return the required side in capture pixels only when the initial picture would be too small.
    // Later zooming keeps its own limits and can shrink the toolbar with the picture.
    public static int? RequiredSelectionSide(Size pixels, Rectangle work, double dpi)
    {
        int minimum = (int)Math.Ceiling(MinimumSide * dpi);
        double scale = Math.Min(1, Fit(pixels, work, FrameWidth(dpi)));
        if (scale is > 0 and < 1)
        {
            // Invert the pixel rounding in Place for a long selection fitted to the work area.
            int side = (int)Math.Ceiling((minimum - .5) / scale);
            minimum = Math.Round(side * scale) < minimum ? side + 1 : side;
        }
        return pixels.Width < minimum || pixels.Height < minimum ? minimum : null;
    }

    public static double Fit(Size pixels, Rectangle work, int border) =>
        Math.Min(MaxScale, Math.Min((work.Width - 2d * border) / pixels.Width,
                                     (work.Height - 2d * border) / pixels.Height));

    public static double ClampScale(double requested, double fit) =>
        Math.Clamp(requested, Math.Min(MinScale, fit), fit);

    // The two edges are allowed to touch the desktop. A fixed extra margin can push a nearly
    // full-width selection off the far edge even when it fits.
    public static Rectangle Place(Size pixels, Rectangle work, int border, double scale, Point origin)
    {
        int width = Math.Min(work.Width, Math.Max(1, (int)Math.Round(pixels.Width * scale)) + 2 * border);
        int height = Math.Min(work.Height, Math.Max(1, (int)Math.Round(pixels.Height * scale)) + 2 * border);
        return new Rectangle(
            Math.Clamp(origin.X, work.Left, work.Right - width),
            Math.Clamp(origin.Y, work.Top, work.Bottom - height),
            width, height);
    }

    public static Point KeepAnchor(Rectangle previous, Size next, Point cursor) => new(
        cursor.X - (int)Math.Round((cursor.X - previous.Left) * (double)next.Width / previous.Width),
        cursor.Y - (int)Math.Round((cursor.Y - previous.Top) * (double)next.Height / previous.Height));

    public static Point Centre(Rectangle rect) => new(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);

    // Keep the opening edge as the anchor even when zoom moves the picture behind the menu.
    public static Point Menu(Rectangle bar, Rectangle work, Size menu, double dpi)
    {
        int gap = (int)Math.Round(5 * dpi);
        int left = bar.Right - menu.Width;
        int top = bar.Bottom + gap;
        if (top + menu.Height > work.Bottom)
        {
            if (bar.Top - gap - menu.Height >= work.Top)
                top = bar.Top - gap - menu.Height;
            else if (bar.Left - gap - menu.Width >= work.Left)
                left = bar.Left - gap - menu.Width;
            else if (bar.Right + gap + menu.Width <= work.Right)
                left = bar.Right + gap;
        }
        return new Point(
            Math.Clamp(left, work.Left, Math.Max(work.Left, work.Right - menu.Width)),
            Math.Clamp(top, work.Top, Math.Max(work.Top, work.Bottom - menu.Height)));
    }

    public static (bool Full, bool Close, int Edge, double Scale) Toolbar(Size image, double dpi, bool translated)
    {
        double room = Math.Min(image.Width, image.Height) / dpi;
        double fullWidth = translated ? 122 : 94;
        bool full = room >= MinimumSide && image.Width >= (fullWidth + 2 * ToolbarInset) * dpi;
        bool close = room >= MinimumSide && image.Width >= 72 * dpi;
        int edge = full && image.Width >= (fullWidth + 12) * dpi && room >= 48 ? 6 :
            Math.Clamp((int)((room - ToolbarSide) / 2), 0, ToolbarInset);
        return (full, close, edge, Math.Min(1, room / ToolbarSide));
    }
}

/// <summary>High resolution wheel devices can send a single notch in several small deltas.</summary>
internal sealed class PinWheel
{
    private int _size, _opacity;

    public int Notches(int delta, bool opacity) => opacity
        ? MouseWheelHook.Accumulate(ref _opacity, delta)
        : MouseWheelHook.Accumulate(ref _size, delta);
}

internal enum PinCloseSource { Toolbar, Menu, Escape }

/// <summary>Confirmation belongs to this picture and the control that received the first click.</summary>
internal sealed class PinCloseGuard
{
    public const int TimeoutMs = 3000;
    private PinCloseSource? _pending;
    private long _deadline;

    public bool Enabled { get; set; }
    public PinCloseSource? Pending(long now) => now < _deadline ? _pending : null;

    public bool Request(PinCloseSource source, long now)
    {
        if (!Enabled) return true;
        if (source == PinCloseSource.Escape)
        {
            Cancel();
            return false;
        }
        if (Pending(now) == source) return true;
        _pending = source;
        _deadline = now + TimeoutMs;
        return false;
    }

    public void Cancel() => _pending = null;
}
