using System.Buffers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverTranslate.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace OverTranslate.Controls;

/// <summary>
/// Colour is decided after WPF has fitted the translation to the surface. All the lines
/// and vertical cells of a single block share a decision. Keep only the small coverage
/// map when a moving picture calls for another decision under the same layout.
/// </summary>
internal sealed class OverlayInkPlan
{
    private readonly GlyphOutline[] _labels;
    private readonly Color _source;
    private readonly Border _surface;
    private readonly Rect _sampleBounds;
    private OverlayInk? _last;
    private OverlayInkPlan? _otherRow;
    private byte[]? _mask;
    private int _width, _height;

    private OverlayInkPlan(Border surface, GlyphOutline[] labels, Color source, Rect? sampleBounds)
    {
        _surface = surface;
        _sampleBounds = sampleBounds ?? new Rect(surface.RenderSize);
        _labels = labels;
        _source = source;
    }

    internal OverlayInk? Displayed => _last;

    public static OverlayInkPlan? Create(Border surface, IEnumerable<FrameworkElement> elements,
        BitmapSource? underneath = null, OverlayInk? previous = null, Rect? sampleBounds = null)
    {
        // Arrange only the new children, just as their Canvas will. In particular a
        // Viewbox's final scale and a turned line's actual angle are now available.
        Arrange(surface);
        FrameworkElement? root = null;
        var labels = new List<GlyphOutline>();
        foreach (var element in elements)
        {
            root = element;
            Arrange(element);
            Collect(element, labels);
        }
        if (labels.Count == 0 || labels[0].Label.Foreground is not SolidColorBrush body) return null;

        var plan = new OverlayInkPlan(surface, [.. labels], body.Color, sampleBounds);
        if (surface is BalloonSurface paper && root is not null && labels.Count == 1 &&
            surface.Background is ImageBrush { ImageSource: BitmapSource image } &&
            double.IsFinite(Canvas.GetTop(root)))
        {
            plan.BuildMask(image);
            int dy = paper.ClearOffset(image, plan._mask!, plan._width, plan._height);
            if (dy != 0)
            {
                Canvas.SetTop(root, Canvas.GetTop(root) + dy * surface.RenderSize.Height / plan._height);
                Arrange(root);
                plan._mask = null;
            }
        }
        if (previous is { } held)
        {
            // Rebuilding a neighbouring line also recreates this group. Carry
            // only its displayed ink, never a mask tied to its old geometry.
            plan.Paint(held);
            plan.Refresh(surface.Background, underneath);
        }
        else plan.Update(surface.Background, underneath);
        return plan;
    }

    // The second row started with the first row's ink. A contrast check on
    // either backing may have added a rim. Keep it on both rows from now on.
    internal void JoinFirstRow(OverlayInkPlan first)
    {
        _otherRow = first;
        first._otherRow = this;
        if (_last is { } ink) first.PaintRow(ink);
    }

    private static void Arrange(FrameworkElement element)
    {
        element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double x = Canvas.GetLeft(element), y = Canvas.GetTop(element);
        element.Arrange(new Rect(new Point(double.IsNaN(x) ? 0 : x, double.IsNaN(y) ? 0 : y), element.DesiredSize));
    }

    private static void Collect(DependencyObject visual, List<GlyphOutline> labels)
    {
        if (visual is GlyphOutline label) labels.Add(label);
        else
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
                Collect(VisualTreeHelper.GetChild(visual, i), labels);
    }

    internal void Update(Brush? brush, BitmapSource? underneath = null)
    {
        if (Read(brush, underneath, _source) is { } ink) Paint(ink);
    }

    // A cut or a pause is not a new caption. Once the visible face loses
    // contrast, protect the whole group until the text changes. After that
    // no frame can improve this decision, so stop sampling the moving patch.
    internal void Refresh(Brush? brush, BitmapSource? underneath = null)
    {
        if (_last is not { } held)
        {
            Update(brush, underneath);
            return;
        }
        if (held.Edge is not null)
        {
            // Keep the chosen ink, but the backing belongs to the new
            // frame. A retained rim must not skip its local repair.
            if (_surface is BalloonSurface paper && brush is ImageBrush { ImageSource: BitmapSource image })
            {
                if (_mask is null) BuildMask(image);
                paper.Protect(image, _mask!, _width, _height, held.Text);
            }
            return;
        }
        if (Read(brush, underneath, held.Text) is not { } next) return;
        if (next.Text != held.Text)
        {
            // Only neutral ink would change polarity. Instead keep its face
            // and give it the contrasting rim. Coloured ink keeps its own rule.
            var rim = OverlayTextColor.ContrastRatio(held.Text, Colors.White) >
                OverlayTextColor.ContrastRatio(held.Text, Colors.Black) ? Colors.White : Colors.Black;
            Paint(new OverlayInk(held.Text, rim));
        }
        else if (next.Edge is not null) Paint(next);
    }

    private void Paint(OverlayInk chosen)
    {
        PaintRow(chosen);
        _otherRow?.PaintRow(chosen);
    }

    private void PaintRow(OverlayInk chosen)
    {
        if (chosen == _last) return;
        foreach (var label in _labels) label.Paint(chosen);
        _last = chosen;
    }

    private OverlayInk? Read(Brush? brush, BitmapSource? underneath, Color source)
    {
        if (brush is SolidColorBrush flat && (flat.Color.A == 255 || underneath is null))
            return OverlayInk.OnSolid(source, flat.Color, _last);

        var image = (brush as ImageBrush)?.ImageSource as BitmapSource ?? underneath;
        if (image is null || _surface.RenderSize.IsEmpty || _surface.RenderSize.Width <= 0 ||
            _surface.RenderSize.Height <= 0) return null;

        if (_mask is null) BuildMask(image);
        if (_surface is BalloonSurface paper)
            image = paper.Protect(image, _mask!, _width, _height, source);
        var choice = Evaluate(image, (brush as SolidColorBrush)?.Color ?? default, source);
        // A mostly transparent backing may show both dark and light content
        // through the same word. If a rim is needed, separate it from the
        // face itself so the word can be read over either part.
        if (brush is SolidColorBrush { Color.A: < 128 } && choice.Edge is { } edge &&
            OverlayTextColor.ContrastRatio(choice.Text, edge) < OverlayTextColor.MinimumContrast)
            return choice with { Edge = edge == Colors.White ? Colors.Black : Colors.White, FineRim = edge == Colors.White };
        return choice;
    }

    private void BuildMask(BitmapSource image)
    {
        // A stretched, even single-pixel, brush can be the first frame. Keep
        // enough resolution for the laid-out strokes when caching their mask.
        _width = Math.Clamp((Math.Max(image.PixelWidth, (int)_sampleBounds.Width) + 1) / 2, 1, 512);
        _height = Math.Clamp((Math.Max(image.PixelHeight, (int)_sampleBounds.Height) + 1) / 2, 1, 384);
        if (_surface is BalloonSurface && (long)image.PixelWidth * image.PixelHeight <= BalloonSurface.MaxPixels)
        {
            _width = image.PixelWidth;
            _height = image.PixelHeight;
        }
        double sx = _width / _sampleBounds.Width, sy = _height / _sampleBounds.Height;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new MatrixTransform(sx, 0, 0, sy, -_sampleBounds.X * sx, -_sampleBounds.Y * sy));
            foreach (var item in _labels)
            {
                var label = item.Label;
                if (label.TransformToVisual(_surface) is not Transform transform ||
                    VisualTreeHelper.GetDrawing(label) is not { } drawing) continue;
                context.PushTransform(transform);
                context.DrawDrawing(drawing);
                context.Pop();
            }
            context.Pop();
        }
        var mask = new RenderTargetBitmap(_width, _height, 96, 96, PixelFormats.Pbgra32);
        mask.Render(visual);
        _mask = new byte[_width * _height];
        var bytes = ArrayPool<byte>.Shared.Rent(_mask.Length * 4);
        try
        {
            mask.CopyPixels(bytes, _width * 4, 0);
            for (int i = 0; i < _mask.Length; i++) _mask[i] = bytes[4 * i + 3];
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    private OverlayInk Evaluate(BitmapSource image, Color wash, Color source)
    {
        int w = image.PixelWidth, h = image.PixelHeight;
        if (image.Format != PixelFormats.Bgra32 && image.Format != PixelFormats.Bgr24 &&
            image.Format != PixelFormats.Bgr32)
            image = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int bpp = image.Format.BitsPerPixel / 8;
        int stride = w * bpp;
        bool hasAlpha = image.Format == PixelFormats.Bgra32;
        var result = new OverlayInk.Contrast(source);
        // Read a strip at a time so no allocation scales with the full screen area.
        // Coloured ink tolerates weaker contrast overall. Keep its local
        // samples small enough to catch a lost stroke on a busy patch.
        int tile = result.TileSize;
        // Batch up to four tile rows per WPF call. Aim for 64 KiB of
        // source pixels, falling back to one tile row on very wide patches.
        int sourceRows = 64 * 1024 / stride;
        int strip = tile * Math.Clamp(sourceRows * _height / h / tile, 1, 4);
        var bytes = ArrayPool<byte>.Shared.Rent(checked(stride * Math.Min(h, 1 + (strip * h + _height - 1) / _height)));
        try
        {
            int start = 0;
            for (int y = 0; y < _height; y += tile)
            {
                int bottom = Math.Min(y + tile, _height);
                // A refreshed patch can have a different physical size. Include both
                // centre samples even when several mask rows share one source row.
                if (y % strip == 0)
                {
                    start = (2 * y + 1) * h / (2 * _height);
                    int limit = Math.Min(y + strip, _height);
                    int end = (2 * limit - 1) * h / (2 * _height) + 1;
                    image.CopyPixels(new Int32Rect(0, start, w, end - start), bytes, stride, 0);
                }
                for (int x = 0; x < _width; x += tile)
                {
                    int right = Math.Min(x + tile, _width);
                    for (int v = y; v < bottom; v++)
                    for (int u = x; u < right; u++)
                    {
                        byte coverage = _mask![v * _width + u];
                        if (coverage < 18) continue;
                        int p = ((2 * v + 1) * h / (2 * _height) - start) * stride +
                                (2 * u + 1) * w / (2 * _width) * bpp;
                        if (hasAlpha && bytes[p + 3] < 128) continue;
                        int r = bytes[p + 2], g = bytes[p + 1], b = bytes[p];
                        if (wash.A != 0)
                        {
                            r = (r * (255 - wash.A) + wash.R * wash.A + 127) / 255;
                            g = (g * (255 - wash.A) + wash.G * wash.A + 127) / 255;
                            b = (b * (255 - wash.A) + wash.B * wash.A + 127) / 255;
                        }
                        result.Sample(r, g, b, coverage / 255.0);
                    }
                    result.EndTile();
                }
            }
            return result.Choose(_last);
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }
}
