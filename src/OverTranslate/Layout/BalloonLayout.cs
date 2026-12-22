using System.Buffers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FlowDirection = System.Windows.FlowDirection;
using Size = System.Windows.Size;

namespace OverTranslate.Layout;

/// <summary>
/// Place a horizontal translation on a known patch of paper. Bounds, limits and the paper
/// predicate use capture pixels. Fits remain in DIPs relative to each source column group.
/// </summary>
internal static class BalloonLayout
{
    // Keep the ordinary move, rewrap and 6% adjustment first. Smaller automatic
    // sizes are useful only if they actually clear the edge, not to reduce its score.
    private static readonly double[] RescueScales = [.90, .86, .82, .78, .74, .70, .66];
    private const int OrdinaryPasses = 3;

    internal readonly record struct Run(Rect Bounds, AcrossInColumnsFit Fit, string Text, FlowDirection Direction);

    internal static bool TryPair(
        Run first, Run second, Typeface face, double dpiX, double dpiY, double minSize,
        Rect limit, Func<int, int, bool> isPaper, out AcrossInColumnsFit fit1, out AcrossInColumnsFit fit2)
    {
        fit1 = first.Fit;
        fit2 = second.Fit;
        if (!Valid(first) || !Valid(second) || !ValidScale(dpiX, dpiY)) return false;
        var region = Rect.Union(SearchArea(first, dpiX, dpiY), SearchArea(second, dpiX, dpiY));
        using var paper = Paper.Create(region, limit, isPaper);
        if (paper == null || paper.Blocked) return false;
        var a = new Search(first, face, dpiX, dpiY, paper);
        var b = new Search(second, face, dpiX, dpiY, paper);
        if (!a.Measured || !b.Measured) return false;
        Pair? origin = a.Original is { } firstChoice && b.Original is { } secondChoice
            ? new Pair(firstChoice, secondChoice) : null;
        if (origin is { Clear: true } start && start.Separate()) return false;

        // A changed width is centred on the existing fit. Projecting both offsets onto
        // the line between centres keeps the two paragraphs in their original order.
        double dx = second.Bounds.X - first.Bounds.X + dpiX *
            (second.Fit.Left - first.Fit.Left + (second.Fit.Width - first.Fit.Width) / 2);
        double dy = second.Bounds.Y - first.Bounds.Y + dpiY *
            (second.Fit.Top - first.Fit.Top + (second.Fit.Height - first.Fit.Height) / 2);

        Pair? best = null, fallback = null;
        for (int pass = 0; pass < OrdinaryPasses + RescueScales.Length; pass++)
        {
            bool expandedA = a.Expand(pass, minSize);
            bool expandedB = b.Expand(pass, minSize);
            if (!expandedA && !expandedB) break;
            // From here on require two fully clear paragraphs. Keep the
            // original best effort if even the smallest readable pair fails.
            if (pass == OrdinaryPasses)
            {
                fallback = best;
                best = null;
            }
            foreach (var optionA in a.Options)
            {
                if (best.HasValue && optionA.Cost >= best.Value.Cost) break;
                foreach (var optionB in b.Options)
                {
                    var pair = new Pair(optionA, optionB);
                    if (best.HasValue && pair.Cost >= best.Value.Cost) break;

                    if ((dx + optionB.X - optionA.X) * dx + (dy + optionB.Y - optionA.Y) * dy >= 0 && pair.Separate())
                    {
                        best = pair;
                        break;
                    }
                }
            }
            if (best is { Clear: true }) break;
        }
        if ((best ?? fallback) is not { } found) return false;
        if (!found.Clear && origin is { } initial && initial.Separate() &&
            (found.Cost >= initial.Cost || found.Dark > initial.Dark * .8)) return false;
        fit1 = found.A.Move(dpiX, dpiY);
        fit2 = found.B.Move(dpiX, dpiY);
        return fit1 != first.Fit || fit2 != second.Fit;
    }

    internal static bool TrySingle(
        Run line, Typeface face, double dpiX, double dpiY, double minSize,
        Rect limit, Func<int, int, bool> isPaper, out AcrossInColumnsFit fit)
    {
        fit = line.Fit;
        if (!Valid(line) || !ValidScale(dpiX, dpiY)) return false;
        using var paper = Paper.Create(SearchArea(line, dpiX, dpiY), limit, isPaper);
        if (paper == null || paper.Blocked) return false;
        var search = new Search(line, face, dpiX, dpiY, paper);
        if (!search.Measured || search.Original is { Dark: 0 }) return false;
        Choice? best = null;
        for (int pass = 0; pass < OrdinaryPasses + RescueScales.Length; pass++)
        {
            if (!search.Expand(pass, minSize)) break;
            if (search.Options.Count == 0) continue;
            best = search.Options[0];
            if (best.Value.Dark == 0) break;
        }
        if (best is not { } found ||
            search.Original is { } original && found.Dark > original.Dark * .8) return false;
        fit = found.Move(dpiX, dpiY);
        return fit != line.Fit;
    }

    private static bool ValidScale(double x, double y) => x > 0 && y > 0 && double.IsFinite(x + y);

    private static bool Valid(Run line) =>
        line.Text is { Length: > 0 and <= 512 } && !line.Bounds.IsEmpty &&
        line.Fit.Width > 0 && line.Fit.Height > 0 && line.Fit.FontSize is > 0 and <= 512 &&
        double.IsFinite(line.Bounds.Left + line.Bounds.Top + line.Bounds.Width + line.Bounds.Height) &&
        double.IsFinite(line.Fit.Left + line.Fit.Top + line.Fit.Width + line.Fit.Height + line.Fit.FontSize);

    private static int Radius(double pixels) => (int)Math.Min(46, Math.Ceiling(pixels * 1.55));

    private static Rect SearchArea(Run line, double dpiX, double dpiY)
    {
        var fit = line.Fit;
        var area = new Rect(line.Bounds.X + fit.Left * dpiX, line.Bounds.Y + fit.Top * dpiY,
            fit.Width * dpiX, fit.Height * dpiY);
        int radius = Radius(fit.FontSize * dpiY);
        area.Inflate(radius + area.Width * .08 + 8, radius + 8);
        return area;
    }

    private readonly record struct Band(int Left, int Top, int Right, int Bottom);
    private sealed record Shape(AcrossInColumnsFit Fit, Band[] Ink);
    private readonly record struct Choice(Shape Shape, int X, int Y, int Dark, double Cost)
    {
        public AcrossInColumnsFit Move(double dpiX, double dpiY) =>
            Shape.Fit with { Left = Shape.Fit.Left + X / dpiX, Top = Shape.Fit.Top + Y / dpiY };
    }

    private readonly record struct Pair(Choice A, Choice B)
    {
        public double Cost => A.Cost + B.Cost;
        public int Dark => A.Dark + B.Dark;
        public bool Clear => Dark == 0;

        public bool Separate()
        {
            // Check the visible rows rather than forcing both complete boxes to stack.
            // Two lobes often sit diagonally and the last line can be much shorter.
            int dx = B.X - A.X, dy = B.Y - A.Y;
            const int gap = 9;
            foreach (var a in A.Shape.Ink)
            foreach (var b in B.Shape.Ink)
                if (a.Bottom + gap > b.Top + dy && b.Bottom + gap + dy > a.Top &&
                    a.Right + gap > b.Left + dx && b.Right + gap + dx > a.Left) return false;
            return true;
        }
    }

    private sealed class Search
    {
        private readonly Run _line;
        private readonly TextBlock _label;
        private readonly double _dpiX, _dpiY;
        private readonly Paper _paper;
        private readonly Band[]? _initial;
        public bool Measured => _initial != null;
        public Choice? Original { get; }
        public List<Choice> Options { get; } = [];

        public Search(Run line, Typeface face, double dpiX, double dpiY, Paper paper)
        {
            _line = line;
            _dpiX = dpiX;
            _dpiY = dpiY;
            _paper = paper;
            _label = new TextBlock
            {
                Text = line.Text,
                FontFamily = face.FontFamily,
                FontWeight = face.Weight,
                FontStyle = face.Style,
                FontStretch = face.Stretch,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                FlowDirection = line.Direction,
            };
            VisualTreeHelper.SetRootDpi(_label, new DpiScale(dpiX, dpiY));
            var fit = line.Fit;
            _initial = Measure(ref fit);
            if (_initial == null) return;
            Original = Evaluate(new Shape(line.Fit, _initial), 0, 0, 0);
        }

        public bool Expand(int pass, double minSize)
        {
            var f = _line.Fit;
            if (pass == OrdinaryPasses) Options.RemoveAll(static option => option.Dark != 0);
            if (pass == 0)
            {
                if (Original is { } origin) Options.Add(origin);
                Add(f, _initial!, 0);
            }
            else if (pass == 1)
            {
                Variant(f.FontSize, f.Width * 1.05, 3);
                if (double.IsPositiveInfinity(minSize)) Variant(f.FontSize, f.Width * 1.15, 9);
            }
            else if (minSize >= f.FontSize) return false;
            else if (pass == 2)
            {
                double size = Math.Max(minSize, f.FontSize * .94);
                Variant(size, f.Width, 60);
                Variant(size, f.Width * 1.05, 72);
            }
            else
            {
                int index = pass - OrdinaryPasses;
                if (minSize >= f.FontSize * (index == 0 ? .94 : RescueScales[index - 1])) return false;
                double size = Math.Max(minSize, f.FontSize * RescueScales[index]);
                // Start by keeping the existing breaks. A wider measure can
                // turn a paragraph into fewer rows, but costs another WPF
                // layout. Reserve it for paragraphs still in trouble.
                double width = Math.Min(f.Width, f.Width * size / f.FontSize + 1);
                Variant(size, width, 90 + index * 30);
                if (index > 0 && _initial!.Length > 2 && width < f.Width)
                    Variant(size, f.Width, 93 + index * 30);
                Options.RemoveAll(static option => option.Dark != 0);
            }
            Options.Sort(static (a, b) => a.Cost.CompareTo(b.Cost));
            return true;

            void Variant(double size, double width, double penalty)
            {
                var fit = f with { FontSize = size, Width = width, Left = f.Left + (f.Width - width) / 2 };
                var ink = Measure(ref fit);
                if (ink != null && fit.Height <= f.Height + 1) Add(fit, ink, penalty);
            }
        }

        // Arrange the same WPF control used by the overlay. Its retained drawing exposes
        // the ink bounds of each shaped line without rendering or copying a bitmap.
        private Band[]? Measure(ref AcrossInColumnsFit fit)
        {
            _label.Width = fit.Width;
            _label.FontSize = fit.FontSize;
            _label.Measure(new Size(fit.Width, double.PositiveInfinity));
            _label.Arrange(new Rect(_label.DesiredSize));
            if (VisualTreeHelper.GetDrawing(_label) is not { } drawing ||
                drawing.Children.Count is 0 or > 24) return null;
            double height = _label.ActualHeight;
            fit = fit with { Top = _line.Fit.Top + (_line.Fit.Height - height) / 2, Height = height };
            double x = _line.Bounds.X + fit.Left * _dpiX;
            double y = _line.Bounds.Y + fit.Top * _dpiY;
            var bands = new Band[drawing.Children.Count];
            int count = 0;
            foreach (var child in drawing.Children)
            {
                var r = child.Bounds;
                if (r.IsEmpty) continue;
                double left = _line.Direction == FlowDirection.RightToLeft ? fit.Width - r.Right : r.Left;
                bands[count++] = new Band(
                    (int)Math.Floor(x + left * _dpiX), (int)Math.Floor(y + r.Top * _dpiY),
                    (int)Math.Ceiling(x + (left + r.Width) * _dpiX), (int)Math.Ceiling(y + r.Bottom * _dpiY));
            }
            if (count == 0) return null;
            if (count < bands.Length) Array.Resize(ref bands, count);
            return bands;
        }

        // Keep only the best point on each horizontal and vertical sweep. The pair search
        // can still trade a small move by one paragraph for a larger improvement by the other.
        private void Add(AcrossInColumnsFit fit, Band[] ink, double penalty)
        {
            int radius = Radius(fit.FontSize * _dpiY);
            var shape = new Shape(fit, ink);
            var columns = new Choice?[radius * 2 + 1];
            for (int y = -radius; y <= radius; y += 3)
            {
                Choice? row = null;
                int reach = (int)Math.Sqrt(radius * radius - y * y);
                for (int x = -reach; x <= reach; x += 2)
                {
                    if (Evaluate(shape, x, y, penalty) is not { } choice) continue;
                    if (row == null || choice.Cost < row.Value.Cost) row = choice;
                    ref var column = ref columns[x + radius];
                    if (column == null || choice.Cost < column.Value.Cost) column = choice;
                }
                if (row.HasValue) Options.Add(row.Value);
            }
            for (int j = 0; j < columns.Length; j += 8)
                if (columns[j] is { } column) Options.Add(column);
        }

        private Choice? Evaluate(Shape shape, int dx, int dy, double penalty)
        {
            int dark = 0, near = 0;
            foreach (var row in shape.Ink)
            {
                int l = row.Left + dx, t = row.Top + dy, r = row.Right + dx, b = row.Bottom + dy;
                if (l < _paper.Left + 4 || t < _paper.Top + 4 ||
                    r > _paper.Right - 4 || b > _paper.Bottom - 4) return null;
                dark += _paper.Count(l - 1, t - 1, r + 1, b + 1);
                near += _paper.Count(l - 4, t - 4, r + 4, b + 4);
            }
            // A nearby contour is only a preference. A contour through a row of ink
            // matters even when the shift needed to avoid it is several pixels larger.
            double cost = Math.Sqrt(dx * dx + dy * dy) + penalty + dark * 6 + near * .04;
            return new Choice(shape, dx, dy, dark, cost);
        }
    }

    /// <summary>A bounded integral image of obstacles in the local search region.</summary>
    private sealed class Paper : IDisposable
    {
        public readonly int Left, Top, Right, Bottom;
        private readonly int _stride;
        private readonly int[] _sum;

        public static Paper? Create(Rect region, Rect limit, Func<int, int, bool> isPaper)
        {
            region.Intersect(limit);
            if (region.IsEmpty || region.Width < 10 || region.Height < 10 ||
                !(region.Width * region.Height <= 512 * 1024)) return null;
            var paper = new Paper(region);
            try
            {
                paper.Fill(isPaper);
                return paper;
            }
            catch
            {
                paper.Dispose();
                throw;
            }
        }

        private Paper(Rect region)
        {
            Left = (int)Math.Ceiling(region.Left);
            Top = (int)Math.Ceiling(region.Top);
            Right = (int)Math.Floor(region.Right);
            Bottom = (int)Math.Floor(region.Bottom);
            _stride = Right - Left + 1;
            _sum = ArrayPool<int>.Shared.Rent(_stride * (Bottom - Top + 1));
        }

        private void Fill(Func<int, int, bool> isPaper)
        {
            Array.Clear(_sum, 0, _stride);
            int i = _stride;
            for (int y = Top; y < Bottom; y++)
            {
                int row = 0;
                _sum[i++] = 0;
                for (int x = Left; x < Right; x++, i++)
                {
                    if (!isPaper(x, y)) row++;
                    _sum[i] = _sum[i - _stride] + row;
                }
            }
        }

        private int Obstacles => _sum[_stride * (Bottom - Top + 1) - 1];
        public bool Blocked => Obstacles == (Bottom - Top) * (Right - Left);

        public int Count(int l, int t, int r, int b)
        {
            int top = (t - Top) * _stride - Left, bottom = (b - Top) * _stride - Left;
            return _sum[bottom + r] - _sum[bottom + l] - _sum[top + r] + _sum[top + l];
        }

        public void Dispose() => ArrayPool<int>.Shared.Return(_sum);
    }
}
