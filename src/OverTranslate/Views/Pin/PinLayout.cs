using System.Drawing;
using OverTranslate.Services;

namespace OverTranslate.Views.Pin;

/// <summary>All positions and picture sizes are in physical pixels. Only chrome uses monitor DPI.</summary>
internal static class PinLayout
{
    internal const double MinScale = .25;
    internal const double MaxScale = 4;
    internal const double MinOpacity = .2;

    public static double ClampOpacity(double requested) => Math.Clamp(requested, MinOpacity, 1);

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

    public static (bool Full, bool Close, int Edge, double Scale) Toolbar(Size image, double dpi, bool translated)
    {
        double room = Math.Min(image.Width, image.Height) / dpi;
        double fullWidth = translated ? 122 : 94;
        bool full = room >= 42 && image.Width >= (fullWidth + 6) * dpi;
        bool close = room >= 42 && image.Width >= 72 * dpi;
        int edge = full && image.Width >= (fullWidth + 12) * dpi && room >= 48 ? 6 :
            Math.Clamp((int)((room - 36) / 2), 0, 3);
        return (full, close, edge, Math.Min(1, room / 36));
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
