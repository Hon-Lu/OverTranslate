using System.Buffers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverTranslate.Controls;
using OverTranslate.Layout;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Size = System.Windows.Size;

namespace OverTranslate.Views.Realtime;

public partial class RealtimeBlockWindow
{
    // One bounded scratch surface per window. Clear both ink masks after
    // each probe so later frames can reuse the storage, never the pixels.
    private RenderTargetBitmap? _inkBuffer;

    // The backing already belongs to the source, including any guard or repair.
    // Adjust only the text, before OverlayInkPlan samples the final glyph positions.
    private void FitAutomaticText(List<LineVisual> visuals, IReadOnlySet<int> leftOut)
    {
        if (_fixedFontSize is not null || visuals.Count is 0 or > 128) return;

        var frame = new Rect(0, 0, _sourceBounds.Width / _dpiX, _sourceBounds.Height / _dpiY);
        int count = visuals.Count;
        var boxes = new Rect[count];
        var near = new bool[count];
        for (int i = 0; i < count; i++)
        {
            boxes[i] = TextBounds(visuals[i].Text);
            if (!frame.Contains(boxes[i])) near[i] = true;
            for (int j = 0; j < i; j++)
                if (Intersects(boxes[i], boxes[j])) near[i] = near[j] = true;
        }
        if (!near.Contains(true)) return;

        // Both the number of detached layouts and the size of the ink probes
        // are bounded. A wall of text must not stall the next capture.
        int layouts = 40, probes = 32, pixels = 120_000;
        var bands = new List<AutoBand>();
        var dpi = new DpiScale(_dpiX, _dpiY);
        var occupied = (Rect[])boxes.Clone();
        Rect plate = Rect.Empty;
        for (int i = 0; i < count; i++)
        {
            var visual = visuals[i];
            if (!visual.JoinsPrevious || visual.Background is not null || i == 0 ||
                visual.SourceIndex != visuals[i - 1].SourceIndex)
                plate = Rect.Intersect(frame, TextRoom(visual.Background));
            if (!near[i] || boxes[i].IsEmpty || plate.IsEmpty || visual.SourceIndex < 0) continue;
            var line = _lines[visual.SourceIndex];
            if (line.Tilt is not null || !HorizontalRow(line)) continue;

            // A split panel has one source index and several row anchors. A
            // row that fell outside the viewport may be absent from visuals.
            var source = Dip(line.Bounds);
            if (visual.Text.Child is Viewbox && line.SourceLineBounds is { Count: > 1 } rows)
                source = Dip(rows.MinBy(r => Math.Abs(MidY(r) - MidY(boxes[i]) * _dpiY)));
            if (layouts <= 0) break;
            if (MeasureLabel(visual.Text, dpi, ref layouts) is not { } shape) continue;

            var band = new AutoBand(i, visual, source, plate, shape);
            foreach (var other in bands)
            {
                if (probes <= 0) break;
                if (!Intersects(shape.Ink, other.Shape.Ink) || !Intersects(boxes[i], boxes[other.Index])) continue;
                var area = Rect.Intersect(Rect.Intersect(shape.Ink, other.Shape.Ink),
                    Rect.Intersect(boxes[i], boxes[other.Index]));
                probes--;
                if (!InkOverlaps(shape, other.Shape, Rect.Intersect(frame, area), dpi, ref pixels)) continue;
                (band.Neighbours ??= []).Add(other);
                (other.Neighbours ??= []).Add(band);
            }
            bands.Add(band);
            occupied[i] = shape.Ink;
        }

        foreach (var seed in bands)
        {
            if (seed.Visited || seed.Neighbours is null && !OffScreen(seed.Shape)) continue;
            var group = new List<AutoBand> { seed };
            seed.Visited = true;
            for (int k = 0; k < group.Count; k++)
            {
                if (group[k].Neighbours is not { } neighbours) continue;
                foreach (var other in neighbours)
                {
                    if (other.Visited) continue;
                    other.Visited = true;
                    group.Add(other);
                }
            }
            FitGroup(group, occupied, leftOut, dpi, ref layouts);
        }
        KeepPanelSize(visuals);

        bool OffScreen(LabelShape shape)
        {
            var r = shape.Ink;
            if (frame.Contains(r)) return false;
            bool Painted(Rect strip) => probes-- > 0 && InkOverlaps(shape, shape, strip, dpi, ref pixels);
            return r.Left < 0 && Painted(new Rect(r.X, r.Y, -r.X, r.Height)) ||
                r.Top < 0 && Painted(new Rect(r.X, r.Y, r.Width, -r.Y)) ||
                r.Right > frame.Right && Painted(new Rect(frame.Right, r.Y, r.Right - frame.Right, r.Height)) ||
                r.Bottom > frame.Bottom && Painted(new Rect(r.X, frame.Bottom, r.Width, r.Bottom - frame.Bottom));
        }
    }

    // BuildPanelLine chooses one font for a whole paragraph. If its last
    // row had to shrink for a nearby subtitle, keep that size on its siblings.
    // Contract around the alignment point, inside the space already reserved.
    private static void KeepPanelSize(List<LineVisual> visuals)
    {
        for (int i = 0; i < visuals.Count; i++)
        {
            if (visuals[i].Text.Child is not Viewbox) continue;
            int start = i;
            double scale = visuals[i].Text.RenderTransform.Value.M11;
            while (i + 1 < visuals.Count && visuals[i + 1].JoinsPrevious &&
                visuals[i + 1].SourceIndex == visuals[start].SourceIndex && visuals[i + 1].Text.Child is Viewbox)
                scale = Math.Min(scale, visuals[++i].Text.RenderTransform.Value.M11);
            if (start == i || scale >= 1) continue;
            for (int j = start; j <= i; j++)
            {
                var text = visuals[j].Text;
                double offset = (text.RenderTransform.Value.M11 - scale) / 2;
                if (offset <= 0) continue;
                if (((Viewbox)text.Child).HorizontalAlignment == HorizontalAlignment.Center)
                    Canvas.SetLeft(text, Canvas.GetLeft(text) + text.Width * offset);
                Canvas.SetTop(text, Canvas.GetTop(text) + text.Height * offset);
                text.RenderTransform = new ScaleTransform(scale, scale);
            }
        }
    }

    private sealed class AutoBand(int index, LineVisual visual, Rect source, Rect plate, LabelShape shape)
    {
        public int Index { get; } = index;
        public LineVisual Visual { get; } = visual;
        public Rect Source { get; } = source;
        public Rect Plate { get; } = plate;
        public LabelShape Shape { get; } = shape;
        public List<AutoBand>? Neighbours;
        public bool Visited;
    }

    // Normalise distances by the source dimensions. A short chat reply below a
    // long one can have a much greater horizontal than vertical centre offset.
    private void FitGroup(List<AutoBand> group, Rect[] occupied, IReadOnlySet<int> leftOut, DpiScale dpi, ref int layouts)
    {
        double dx = group.Max(b => MidX(b.Source)) - group.Min(b => MidX(b.Source));
        double dy = group.Max(b => MidY(b.Source)) - group.Min(b => MidY(b.Source));
        bool stack = dy * group.Sum(b => b.Source.Width) > dx * group.Sum(b => b.Source.Height);
        Rect Along(Rect r) => !stack || r.IsEmpty ? r : new Rect(r.Y, r.X, r.Height, r.Width);
        group.Sort((a, b) => MidX(Along(a.Source)).CompareTo(MidX(Along(b.Source))));
        double pixel = 1 / Math.Min(_dpiX, _dpiY);
        // Coincident OCR groups have no trustworthy reading order.
        for (int i = 1; i < group.Count; i++)
            if (MidX(Along(group[i].Source)) - MidX(Along(group[i - 1].Source)) < pixel) return;

        // Allow for a possible contour on the *next* background refresh too.
        double padding = (_sampleTextColor ? 2.5 : .5) * pixel;
        double gap = 2 * padding;
        var members = group.Select(b => b.Index).ToHashSet();
        var items = group.Select(b => Item(b, b.Shape)).ToArray();
        var placed = RealtimeAutoFit.Fit(items, gap);
        if (!stack && placed is not null && group.Count > 1)
        {
            // Two distinct commands can still read as a single phrase if
            // only the outlines clear. Preserve some of the original gap
            // when the cost is at most five percent of each label's size.
            double space = double.PositiveInfinity;
            for (int i = 0; i < group.Count; i++)
            {
                space = Math.Min(space, group[i].Shape.Size * placed[i].Scale * .75);
                if (i > 0) space = Math.Min(space, items[i].Source.Left - items[i - 1].Source.Right);
            }
            if (space > gap + pixel && RealtimeAutoFit.Fit(items, space) is { } separated &&
                separated.Zip(placed).All(p => p.First.Scale >= p.Second.Scale * .95))
                placed = separated;
        }

        LabelShape?[]? replacements = null;
        if (placed is null || stack && placed.Any(p => p.Scale < .9))
            TryWrap(false, ref layouts);
        // A completely transparent, borderless caption can wrap wider without
        // covering more of the picture. Keep its vertical limits and obstacles.
        if (placed is null && stack && !_naturalBackground && !_border && _scrimBrush.Color.A == 0)
            TryWrap(true, ref layouts);
        if (placed is null) return;

        for (int i = 0; i < group.Count; i++)
        {
            var band = group[i];
            var target = Along(placed[i].Ink);
            var shape = replacements?[i] ?? band.Shape;
            shape.Apply(band.Visual.Text, target, placed[i].Scale);
            occupied[band.Index] = target;
        }

        // Recover a single line from a soft wrap, or try a better wrap for the
        // available space. Never change hard breaks or resplit a panel.
        void TryWrap(bool wider, ref int budget)
        {
            RealtimeAutoFit.Item[]? alternatives = null;
            LabelShape?[]? shapes = null;
            for (int i = 0; i < group.Count && budget > 0; i++)
            {
                var band = group[i];
                var shape = band.Shape;
                if (band.Visual.Text.Child is Viewbox) continue;
                bool wrap = shape.Label.TextWrapping == TextWrapping.Wrap;
                double width;
                double? compactHeight = null;
                if (wider)
                {
                    if (!wrap || band.Visual.Background is not
                        { Clip: null, Background: SolidColorBrush { Color.A: 0 } }) continue;
                    width = Math.Min(_sourceBounds.Width / _dpiX - gap - pixel, band.Plate.Width + 6 * shape.Size);
                    if (width <= band.Plate.Width) continue;
                }
                else if (!stack)
                {
                    if (wrap) continue;
                    width = (shape.Ink.Width + shape.Size) / 2 + pixel;
                }
                else if (wrap && _lines[band.Visual.SourceIndex].SourceLineBounds is not { Count: > 1 })
                {
                    if ((band.Visual.ReflowText ?? shape.Label.Text).IndexOfAny(['\r', '\n', '\u2028', '\u2029']) >= 0) continue;
                    width = double.PositiveInfinity;
                }
                else
                {
                    if (!wrap && (placed is not null || shape.Ink.Height <= 1.5 * shape.Size)) continue;
                    width = band.Plate.Width - gap - pixel;
                    if (!_sampleTextColor) compactHeight = items[i].Room.Width / items[i].MinimumScale;
                }
                if (width < MinFontSize) continue;
                // Breaks balanced for the previous width can no longer be
                // treated as hard breaks when fitting around a neighbour.
                var next = MeasureLabel(band.Visual.Text, dpi, ref budget, width, compactHeight, band.Visual.ReflowText);
                if (next is null || Along(next.Ink).Width >= items[i].Ink.Width) continue;
                var item = Item(band, next, wider);
                if (item.Room.IsEmpty || item.Ink.Height * item.MinimumScale > item.Room.Height) continue;
                (alternatives ??= (RealtimeAutoFit.Item[])items.Clone())[i] = item;
                (shapes ??= new LabelShape?[group.Count])[i] = next;
            }
            if (alternatives is not null && RealtimeAutoFit.Fit(alternatives, gap) is { } better &&
                (placed is null || better.Min(p => p.Scale) > placed.Min(p => p.Scale) + .035))
            {
                placed = better;
                replacements = shapes;
            }
        }

        RealtimeAutoFit.Item Item(AutoBand band, LabelShape shape, bool allowWider = false)
        {
            var anchor = Along(band.Source);
            var initial = Along(band.Shape.Ink);
            var ink = Along(shape.Ink);
            var area = allowWider
                ? new Rect(0, band.Plate.Top, _sourceBounds.Width / _dpiX, band.Plate.Height)
                : band.Plate;
            var room = Rect.Inflate(Along(area), -padding, -padding);
            double start = room.Left, end = room.Right;
            // The padding of a repair patch can include a menu frame. When
            // separating columns, keep up to half an em of the source inset
            // at the viewport edge instead of pushing ink onto that frame.
            if (!stack && _naturalBackground && group.Count > 1)
            {
                double width = _sourceBounds.Width / _dpiX;
                start = Math.Max(start, Math.Min(anchor.Left, shape.Size / 2));
                end = Math.Min(end, Math.Max(anchor.Right, width - shape.Size / 2));
            }
            // Placement may clamp the label to a frame edge. Check the
            // corridor it will actually occupy, including that adjustment.
            double top = Math.Max(room.Top, Math.Min(ink.Top, room.Bottom - ink.Height));
            double bottom = Math.Min(room.Bottom, top + ink.Height);
            void Exclude(Rect other, double space)
            {
                if (other.IsEmpty || other.Bottom + space <= top || other.Top - space >= bottom) return;
                if (MidX(other) < MidX(anchor)) start = Math.Max(start, other.Right + space);
                else end = Math.Min(end, other.Left - space);
            }

            for (int j = 0; j < occupied.Length; j++)
                if (!members.Contains(j)) Exclude(Along(occupied[j]), gap);

            for (int j = 0; j < _lines.Count; j++)
            {
                if (j == band.Visual.SourceIndex) continue;
                var line = _lines[j];
                // An empty result has no visual to collide with. Its original
                // is still on screen, even when the detection boxes touch.
                bool originalVisible = leftOut.Contains(j) || string.IsNullOrWhiteSpace(line.TranslatedText);
                foreach (var row in line.SourceLineBounds is { Count: > 0 } rows ? rows : [line.Bounds])
                {
                    var other = Along(Dip(row));
                    if (originalVisible || !Intersects(initial, other))
                        Exclude(other, originalVisible || _sampleTextColor ? padding : 0);
                    else if (!Intersects(anchor, other))
                    {
                        // Only the outer margin of an already crossed, drawn source
                        // may still be shared. Keep its centre under its own translation.
                        other.Inflate(-Math.Min(other.Width * .35, Rect.Intersect(initial, other).Width + padding), 0);
                        Exclude(other, padding);
                    }
                }
            }
            bool left = !stack && shape.Left;
            double reach = shape.Size * (left ? .45 : 1.6);
            room = start < end ? new Rect(start, room.Top, end - start, room.Height) : Rect.Empty;
            return new(ink, room, anchor, Math.Min(1, MinFontSize / shape.Size), reach, left, stack && shape.Left);
        }
    }

    private Rect Dip(Rect r) => r.IsEmpty ? r : new Rect(r.X / _dpiX, r.Y / _dpiY, r.Width / _dpiX, r.Height / _dpiY);
    private static double MidX(Rect r) => r.X + r.Width / 2;
    private static double MidY(Rect r) => r.Y + r.Height / 2;
    private static bool Intersects(Rect a, Rect b) =>
        a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    // A repaired panel may be clipped to the original surface with a few
    // additional end marks. Those strips are not available to the translation.
    private static Rect TextRoom(Border? surface)
    {
        if (surface is null or BalloonSurface) return Rect.Empty;
        var room = TextBounds(surface);
        Geometry? shape = surface is RowBand band ? band.Shape : surface.Clip;
        if (shape is GeometryGroup { Children: [RectangleGeometry core, ..] })
        {
            var bounds = core.Bounds;
            bounds.Offset(room.Left, room.Top);
            room.Intersect(bounds);
        }
        else if (shape is not null) return Rect.Empty;
        double border = surface.BorderThickness.Left;
        if (border > 0 && !room.IsEmpty) room.Inflate(-border, -border);
        return room;
    }

    private static Rect TextBounds(FrameworkElement element)
    {
        double x = Canvas.GetLeft(element), y = Canvas.GetTop(element);
        if (!double.IsFinite(x + y + element.Width + element.Height)) return Rect.Empty;
        var r = element.RenderTransform.TransformBounds(new Rect(0, 0, element.Width, element.Height));
        r.Offset(x, y);
        return r;
    }

    private sealed record LabelShape(Rect Ink, double Size, bool Left, Drawing Drawing, Matrix Transform,
        Rect Box, TextBlock Label, Thickness? Pad, TextWrapping Wrap, double Leading, string? ReflowText)
    {
        public void Apply(Border text, Rect target, double scale)
        {
            if (Pad is { } padding)
            {
                text.Padding = padding;
                text.Width = Box.Width;
                text.Height = Box.Height;
                if (ReflowText is not null) Label.Text = ReflowText;
                Label.TextWrapping = Wrap;
                if (Leading > 0)
                {
                    Label.LineHeight = Leading;
                    Label.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                }
            }
            // Scale the existing WPF layout uniformly. Measuring the same words
            // again at a smaller font can move the last word to another row.
            if (scale != 1) text.RenderTransform = new ScaleTransform(scale, scale);
            Canvas.SetLeft(text, target.Left - scale * (Ink.Left - Box.Left));
            Canvas.SetTop(text, target.Top - scale * (Ink.Top - Box.Top));
        }
    }

    // Arranging a live GlyphOutline here could cache its contour before WPF
    // propagates the monitor DPI. Measure a detached copy on this dispatcher.
    private static LabelShape? MeasureLabel(Border box, DpiScale dpi, ref int budget,
        double? width = null, double? compactHeight = null, string? reflowText = null)
    {
        var view = box.Child as Viewbox;
        var child = view?.Child ?? box.Child;
        var original = child is GlyphOutline edge ? edge.Label : child as TextBlock;
        if (original is null || original.Text.Length is 0 or > 384) return null;

        // Shaping long, mixed-script runs can dominate a frame. Charge per
        // 16 UTF-16 units, leaving room for two wrap attempts on a long pair.
        int cost = Math.Min(width.HasValue ? 5 : 10, 1 + (original.Text.Length - 1) / 16);
        if (cost > budget) return null;
        budget -= cost;

        var label = new TextBlock
        {
            Text = reflowText ?? original.Text, FontFamily = original.FontFamily, FontWeight = original.FontWeight,
            FontSize = original.FontSize, FontStyle = original.FontStyle, FontStretch = original.FontStretch,
            TextWrapping = original.TextWrapping, TextAlignment = original.TextAlignment,
            FlowDirection = original.FlowDirection, HorizontalAlignment = original.HorizontalAlignment,
            VerticalAlignment = original.VerticalAlignment,
        };
        UIElement item = child is GlyphOutline ? new Decorator { Child = label } : label;
        if (view is not null)
            item = new Viewbox
            {
                Child = item, HorizontalAlignment = view.HorizontalAlignment, VerticalAlignment = view.VerticalAlignment,
                Stretch = view.Stretch, StretchDirection = view.StretchDirection,
            };
        var copy = new Border { Width = box.Width, Height = box.Height, Padding = box.Padding, Child = item };
        VisualTreeHelper.SetRootDpi(copy, dpi);
        Rect location = TextBounds(box);
        if (width is { } target)
        {
            label.TextWrapping = double.IsFinite(target) ? TextWrapping.Wrap : TextWrapping.NoWrap;
            if (compactHeight.HasValue)
            {
                label.LineHeight = label.FontSize * 1.13;
                label.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            }
            double pad = 4 / dpi.DpiScaleY;
            copy.Padding = new Thickness(pad);
            copy.Width = double.IsFinite(target) ? target + 2 * pad : double.NaN;
            copy.Height = double.NaN;
        }
        var available = new Size(double.PositiveInfinity, double.PositiveInfinity);
        copy.Measure(available);
        if (compactHeight is { } limit && label.DesiredSize.Height > limit)
        {
            // Only a paragraph still too tall at its minimum size needs
            // the tighter pitch. Check the actual line gaps below.
            double lines = Math.Max(1, Math.Round(label.DesiredSize.Height / label.LineHeight));
            label.LineHeight = Math.Max(1.02 * label.FontSize, limit / lines);
            // The detached parent has no dispatcher layout pass of its own.
            copy.InvalidateMeasure();
            copy.Measure(available);
        }
        if (width.HasValue)
        {
            double dx = label.HorizontalAlignment == HorizontalAlignment.Left ? 0 : (box.Width - copy.DesiredSize.Width) / 2;
            location = new Rect(location.X + dx, location.Y + (box.Height - copy.DesiredSize.Height) / 2,
                copy.DesiredSize.Width, copy.DesiredSize.Height);
        }
        copy.Arrange(new Rect(copy.DesiredSize));
        if (VisualTreeHelper.GetDrawing(label) is not { } drawing || drawing.Bounds.IsEmpty ||
            label.TransformToAncestor(copy) is not Transform transform) return null;
        var bounds = drawing.Bounds;
        if (compactHeight.HasValue)
        {
            // WPF's ideal glyph bounds contain a one-DIP margin on each
            // side. Keep at least one DIP between the actual runs. Tall
            // accents and mixed fallback fonts can need the original pitch.
            double bottom = double.NegativeInfinity;
            foreach (var line in drawing.Children)
            {
                var row = line.Bounds;
                if (row.IsEmpty) continue;
                if (row.Top < bottom - 1 || row.Height > label.LineHeight + 1) return null;
                bottom = row.Bottom;
            }
            bounds.Inflate(0, -.75);
            if (bounds.IsEmpty) return null;
        }
        var matrix = transform.Value;
        matrix.Translate(location.X, location.Y);
        var ink = Rect.Transform(bounds, matrix);
        if (width.HasValue && !location.Contains(ink)) return null;
        double size = label.FontSize * matrix.Transform(new Vector(0, 1)).Length;
        return new LabelShape(ink, size, (view?.HorizontalAlignment ?? label.HorizontalAlignment) == HorizontalAlignment.Left,
            drawing, matrix, location, original, width is null ? null : copy.Padding, label.TextWrapping,
            label.LineHeight, reflowText);
    }

    // Ink bounds still include the white space between lines and words.
    // Rasterise only the shared rectangle, with both masks on one small target.
    private bool InkOverlaps(LabelShape a, LabelShape b, Rect overlap, DpiScale dpi, ref int budget)
    {
        if (overlap.IsEmpty) return false;
        double x = dpi.DpiScaleX, y = dpi.DpiScaleY;
        int left = (int)Math.Floor(overlap.Left * x), top = (int)Math.Floor(overlap.Top * y);
        int w = (int)Math.Ceiling(overlap.Right * x) - left, h = (int)Math.Ceiling(overlap.Bottom * y) - top;
        if (w is <= 0 or > 4096 || h is <= 0 or > 4096 || (long)w * h > budget) return false;
        budget -= w * h;
        var masks = new DrawingVisual();
        using (var dc = masks.RenderOpen())
        {
            Draw(a, 0);
            Draw(b, w);
            void Draw(LabelShape shape, int offset)
            {
                var m = shape.Transform;
                m.Translate((offset - left) / x, -top / y);
                dc.PushClip(new RectangleGeometry(new Rect(offset / x, 0, w / x, h / y)));
                dc.PushTransform(new MatrixTransform(m));
                dc.DrawDrawing(shape.Drawing);
                dc.Pop();
                dc.Pop();
            }
        }
        var bitmap = _inkBuffer;
        if (bitmap is null || bitmap.PixelWidth < w * 2 || bitmap.PixelHeight < h ||
            Math.Abs(bitmap.DpiX - 96 * x) > .001 || Math.Abs(bitmap.DpiY - 96 * y) > .001)
            _inkBuffer = bitmap = new RenderTargetBitmap(w * 2, h, 96 * x, 96 * y, PixelFormats.Pbgra32);
        byte[] data = ArrayPool<byte>.Shared.Rent(w * h * 8);
        try
        {
            bitmap.Render(masks);
            bitmap.CopyPixels(new Int32Rect(0, 0, w * 2, h), data, w * 8, 0);
            for (int row = 0; row < h; row++)
            for (int col = 0; col < w; col++)
            {
                int p = row * w * 8 + col * 4 + 3;
                if (data[p] >= 64 && data[p + 4 * w] >= 64) return true;
            }
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(data, clearArray: true);
            bitmap.Clear();
        }
    }
}
