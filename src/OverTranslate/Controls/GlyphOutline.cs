using System.Buffers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverTranslate.Services;
using Color = System.Windows.Media.Color;

namespace OverTranslate.Controls;

/// <summary>One WPF text layout. Paint only its outside colour behind the original glyphs.</summary>
internal sealed class GlyphOutline : Decorator
{
    private Color? _edge;
    private bool _fineRim;

    private GlyphOutline(TextBlock text)
    {
        Child = text;
        Canvas.SetLeft(this, Canvas.GetLeft(text));
        Canvas.SetTop(this, Canvas.GetTop(text));
    }

    // Keep the original text visual for a fixed colour. An automatic label may gain or
    // lose its edge on refresh without reparenting or reflowing its layout.
    internal static FrameworkElement Automatic(TextBlock text, bool enabled) =>
        enabled ? new GlyphOutline(text) : text;

    internal TextBlock Label => (TextBlock)Child;
    internal bool HasEdge => _edge != null;

    internal void Paint(OverlayInk ink)
    {
        if (Label.Foreground is not SolidColorBrush body || body.Color != ink.Text)
        {
            var brush = new SolidColorBrush(ink.Text);
            brush.Freeze();
            Label.Foreground = brush;
        }
        bool fine = (ink.Edge == Colors.White || ink.FineRim) && OverlayInk.IsColoured(ink.Text);
        if (_edge == ink.Edge && _fineRim == fine) return;
        _edge = ink.Edge;
        _fineRim = fine;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        if (_edge is not { } edge || VisualTreeHelper.GetDrawing(Child) is not { } drawing ||
            drawing.Bounds.IsEmpty) return;

        // Rasterise the shaped runs just once at higher resolution. A single distance
        // contour avoids both a path expansion per glyph and overlapping offset copies.
        // The child still paints its original hinted text on top, once.
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        Visual root = this;
        while (VisualTreeHelper.GetParent(root) is Visual parent) root = parent;
        if (root != this && TransformToAncestor(root) is Transform fit)
            scale *= fit.Value.Transform(new Vector(0, 1)).Length;
        scale = Math.Max(scale, .01);
        // On small coloured type a full-width contour can fill the counters.
        // Keep a fine rim thin even if it has been recoloured for contrast.
        double radius = Math.Clamp(Label.FontSize * scale * .0565, _fineRim ? .7 : 1.16, 1.73);
        var bounds = drawing.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0 || !double.IsFinite(bounds.Width + bounds.Height)) return;
        // Include the soft outer pixel and allow rotated punctuation outside the advance.
        double pad = (radius + 1) / scale;
        bounds.Inflate(pad, pad);
        var transform = Child.TransformToAncestor(this) as Transform;
        if (transform is not null) context.PushTransform(transform);
        context.DrawImage(Contour(drawing, bounds, scale, radius, edge), bounds);
        if (transform is not null) context.Pop();
    }

    private static BitmapSource Contour(DrawingGroup drawing, Rect bounds, double scale, double radius, Color edge)
    {
        // Bound work for unusually long labels. Distances are in sixteenths of
        // a supersampled pixel and saturate outside the only band we will draw.
        double zoom = Math.Min(2, Math.Min(4096 / (bounds.Width * scale), 2048 / (bounds.Height * scale)));
        zoom = Math.Min(zoom, Math.Sqrt(1_500_000 / (bounds.Width * bounds.Height)) / scale);
        int w = Math.Max(4, (int)Math.Ceiling(bounds.Width * scale * zoom));
        int h = Math.Max(4, (int)Math.Ceiling(bounds.Height * scale * zoom));
        var glyphs = new DrawingVisual();
        TextOptions.SetTextRenderingMode(glyphs, TextRenderingMode.Grayscale);
        TextOptions.SetTextHintingMode(glyphs, TextHintingMode.Animated);
        using (var dc = glyphs.RenderOpen())
        {
            double x = w / bounds.Width, y = h / bounds.Height;
            dc.PushTransform(new MatrixTransform(x, 0, 0, y, -bounds.X * x, -bounds.Y * y));
            dc.DrawDrawing(drawing);
            dc.Pop();
        }
        var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        target.Render(glyphs);
        var data = ArrayPool<byte>.Shared.Rent(4 * w * h);
        try
        {
            target.CopyPixels(data, 4 * w, 0);
            // The transparent padding is a sentinel for both passes. Axial and
            // diagonal steps cost 16 and round(16 * sqrt(2)). A partial source
            // pixel seeds a fractional distance. Store it behind the unread BGRA.
            int last = (h - 1) * w;
            data.AsSpan(0, w).Fill(255);
            for (int y = w; y < last; y += w)
            {
                int end = y + w - 1;
                data[y] = data[end] = 255;
                for (int p = y + 1; p < end; p++)
                {
                    int a = data[4 * p + 3];
                    int d = a <= 8 ? 255 : (255 - a + 8) / 16;
                    int straight = Math.Min(data[p - 1], data[p - w]) + 16;
                    int diagonal = Math.Min(data[p - w - 1], data[p - w + 1]) + 23;
                    data[p] = (byte)Math.Min(d, Math.Min(straight, diagonal));
                }
            }
            data.AsSpan(last, w).Fill(255);
            for (int y = last - w; y >= w; y -= w)
            for (int p = y + w - 2; p > y; p--)
            {
                int straight = Math.Min(data[p + 1], data[p + w]) + 16;
                int diagonal = Math.Min(data[p + w - 1], data[p + w + 1]) + 23;
                data[p] = (byte)Math.Min(data[p], Math.Min(straight, diagonal));
            }

            // One soft boundary. The native child supplies all the ink, including
            // its own antialiasing, so the rim never thickens the actual stems.
            int boundary = (int)Math.Round((radius * zoom + .5) * 16);
            for (int p = 0; p < w * h; p++)
                data[p] = (byte)Math.Clamp(120 + (boundary - data[p]) * 10, 0, 240);
            var palette = edge == Colors.Black ? Black : White;
            var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Indexed8, palette, data, w);
            source.Freeze();
            return source;
        }
        finally { ArrayPool<byte>.Shared.Return(data); }
    }

    private static readonly BitmapPalette White = Palette(255);
    private static readonly BitmapPalette Black = Palette(0);

    private static BitmapPalette Palette(byte value) => new(Enumerable.Range(0, 256)
        .Select(a => System.Windows.Media.Color.FromArgb((byte)a, value, value, value)).ToList());
}
