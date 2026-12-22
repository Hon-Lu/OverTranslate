using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OverTranslate.Layout;
using OverTranslate.Services;
using OverTranslate.Views.Overlay;
using Xunit;
using Run = OverTranslate.Layout.BalloonLayout.Run;

namespace OverTranslate.Tests;

public class BalloonLayoutTests
{
    private static readonly Rect Page = new(24, 23, 480, 436);
    private static Typeface Face => new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private static Run Label(double x, double y, string text = "HELLO", double dpi = 1)
    {
        var label = new TextBlock
        {
            Width = 130,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            FontFamily = Face.FontFamily,
            FontWeight = Face.Weight,
            FontSize = 20,
            Text = text,
        };
        VisualTreeHelper.SetRootDpi(label, new DpiScale(dpi, dpi));
        label.Measure(new Size(label.Width, double.PositiveInfinity));
        return new Run(new Rect(x, y, 100 * dpi, 100 * dpi),
            new AcrossInColumnsFit(20, -15, 0, label.Width, label.DesiredSize.Height), text, FlowDirection.LeftToRight);
    }

    [Fact]
    public void Clean_rows_keep_both_original_fits() => OnSta(() =>
    {
        var a = Label(130, 110);
        var b = Label(120, 240, "ВТОРАЯ");
        Assert.False(BalloonLayout.TryPair(a, b, Face, 1, 1, 8.5, Page,
            (_, _) => true, out var first, out var second));
        Assert.Equal(a.Fit, first);
        Assert.Equal(b.Fit, second);
    });

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public void A_vertical_edge_moves_a_fixed_label_in_capture_pixels(double dpi) => OnSta(() =>
    {
        var row = Label(115, 115, dpi: dpi);
        double wall = row.Bounds.X + 28 * dpi;
        bool Paper(int x, int y)
        {
            if (!Page.Contains(x, y)) throw new InvalidOperationException("Sample outside selection.");
            return x >= wall;
        }
        Assert.True(BalloonLayout.TrySingle(row, Face, dpi, dpi, double.PositiveInfinity, Page, Paper, out var placed));
        Assert.Equal(row.Fit.FontSize, placed.FontSize);
        Assert.InRange((placed.Left - row.Fit.Left) * dpi, 4, 35);
    });

    [Fact]
    public void Both_fixed_paragraphs_can_move_to_open_a_gap_and_keep_reading_order() => OnSta(() =>
    {
        var upper = Label(115, 115);
        var lower = Label(115, 130, "WORLD");
        Assert.True(BalloonLayout.TryPair(lower, upper, Face, 1, 1, double.PositiveInfinity, Page,
            (_, _) => true, out var second, out var first));
        Assert.Equal(upper.Fit.FontSize, first.FontSize);
        Assert.Equal(lower.Fit.FontSize, second.FontSize);
        Assert.True(lower.Bounds.Top + second.Top >= upper.Bounds.Top + first.Top + first.Height - 1);
    });

    [Theory]
    [InlineData(8.5)]
    [InlineData(19.5)]
    public void Very_narrow_paper_can_clear_the_edge_but_never_goes_below_the_size_floor(double minimum) => OnSta(() =>
    {
        var row = Label(125, 130, "MMMMMM");
        Assert.True(BalloonLayout.TrySingle(row, Face, 1, 1, minimum, Page,
            (x, _) => x >= 124 && x < 226, out var placed));
        Assert.InRange(placed.FontSize, minimum, row.Fit.FontSize);
        Assert.True(placed.FontSize < row.Fit.FontSize);
        if (minimum < 19)
        {
            var ink = Ink(row.Bounds, row.Text, placed, 1).Single();
            Assert.True(ink.Left >= 125 && ink.Right <= 225);
        }
    });

    [Fact]
    public void No_extra_shrink_when_the_obstacle_cannot_be_cleared() => OnSta(() =>
    {
        var row = Label(125, 130, "MMMMMM");
        BalloonLayout.TrySingle(row, Face, 1, 1, 8.5, Page, (x, _) => x is < 165 or >= 185, out var placed);
        Assert.InRange(placed.FontSize, row.Fit.FontSize * .94, row.Fit.FontSize);
    });

    [Fact]
    public void No_paper_and_outsize_jobs_do_not_change_the_fit() => OnSta(() =>
    {
        var row = Label(120, 110);
        Assert.False(BalloonLayout.TrySingle(row, Face, 1, 1, 8.5, Page, (_, _) => false, out var unchanged));
        Assert.Equal(row.Fit, unchanged);
        var huge = row with { Fit = row.Fit with { Width = 990, Height = 1250 } };
        Assert.False(BalloonLayout.TrySingle(huge, Face, 1, 1, 8.5, new Rect(0, 0, 2000, 2000),
            (_, _) => throw new InvalidOperationException(), out unchanged));
        Assert.Equal(huge.Fit, unchanged);
    });

    [Fact]
    public void Narrow_balloon_clears_both_arcs_without_breaking_the_words() => OnSta(() =>
    {
        const double dpi = 1.5;
        var row = new Run(new Rect(211, 50, 49.5, 112),
            new AcrossInColumnsFit(13, -13.5, 20, 60, 34.58), "Condition achieved?", FlowDirection.LeftToRight);
        Assert.True(BalloonLayout.TrySingle(row, Face, dpi, dpi, 8.5, Page,
            (x, _) => x >= 198 && x < 267, out var placed));
        var lines = Ink(row.Bounds, row.Text, placed, dpi);
        Assert.Equal(2, lines.Length);
        Assert.All(lines, r =>
        {
            Assert.True(r.Left >= 199 && r.Right <= 266, r.ToString());
            Assert.InRange(placed.FontSize, 8.5, row.Fit.FontSize);
        });
    });

    [Fact]
    public void Rows_partly_outside_the_selection_can_move_back_in() => OnSta(() =>
    {
        var row = Label(0, 140);
        Assert.True(BalloonLayout.TrySingle(row, Face, 1, 1, double.PositiveInfinity, Page,
            (_, _) => true, out var placed));
        Assert.Equal(row.Fit.FontSize, placed.FontSize);
        Assert.True(Ink(row.Bounds, row.Text, placed, 1).Single().Left >= Page.Left + 4);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Two_touching_column_groups_are_separated_even_without_paper(bool reverse) => OnSta(() =>
    {
        var a = new TranslatedBlock("A", "Evasion and parrying can be compensated for with your own player skill, " +
            "so you can still fight effectively even with a level difference.", new Rect(296, 681.5, 143.75, 206.5));
        var b = new TranslatedBlock("B", "This makes me want to try out all sorts of different fighting styles!",
            new Rect(216.375, 817.5, 109.625, 167.5));
        const double dpi = 1.5;
        int calls = 0;
        AcrossInColumnsFit Measure(TranslatedBlock block)
        {
            calls++;
            return block == a ? new(11.82, 0, 5.94, 110.61, 125.79) : new(11.7, 0, 1.36, 73.08, 108.94);
        }
        var flow = new BalloonFlow();
        AcrossInColumnsFit Place(TranslatedBlock block) => flow.Place(block, [a, b], null, Face, dpi, dpi,
            8.5, new Rect(6, 6, 738, 1066), "EN", Measure);
        var first = Place(reverse ? b : a);
        var second = Place(reverse ? a : b);
        Assert.Equal(2, calls);
        var upper = Ink(a.Bounds, a.TranslatedText, reverse ? second : first, dpi);
        var lower = Ink(b.Bounds, b.TranslatedText, reverse ? first : second, dpi);
        Assert.True(upper[0].Top < lower[0].Top);
        Assert.All(upper, r => Assert.DoesNotContain(lower, other => Rect.Inflate(r, 8, 8).IntersectsWith(other)));
    });

    [Fact]
    public void Hidden_mixed_and_ambiguous_groups_do_not_share_a_fit() => OnSta(() =>
    {
        var a = new TranslatedBlock("A", "First", new Rect(100, 80, 100, 130));
        var b = new TranslatedBlock("B", "Second", new Rect(185, 140, 110, 110));
        var c = new TranslatedBlock("C", "Third", new Rect(280, 200, 95, 120));
        var original = new AcrossInColumnsFit(18, -10, 20, 120, 48);
        foreach (var group in new[]
        {
            new[] { a, b with { Hidden = true } }, new[] { a, b with { RunsAcross = true } },
            new[] { a, b, c }, new[] { a, b with { Bounds = new Rect(104, 84, 100, 120) } },
        })
        {
            var fit = new BalloonFlow().Place(a, group, null, Face, 1, 1, 8.5, Page, "EN", block =>
            {
                Assert.Same(a, block);
                return original;
            });
            Assert.Equal(original, fit);
        }
    });

    [Fact]
    public void A_wide_caption_can_cross_the_column_beside_it_but_not_the_one_above()
    {
        var caption = new TranslatedBlock("A", "Caption", new Rect(296, 83, 129, 51)) { RunsAcross = true };
        var column = new TranslatedBlock("B", "Condition", new Rect(211, 35, 50, 112));
        Assert.True(BalloonFlow.CrossesColumn(caption, [column], 221));
        Assert.False(BalloonFlow.CrossesColumn(caption, [column], 170));
        Assert.False(BalloonFlow.CrossesColumn(caption, [column with { RunsAcross = true }], 221));
        Assert.False(BalloonFlow.CrossesColumn(caption, [column with { Bounds = new Rect(211, 35, 50, 40) }], 221));
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void A_caption_on_a_vertical_page_wraps_clear_of_the_next_column_at_high_dpi(double dpi) => OnSta(() =>
    {
        var column = new TranslatedBlock("条件達成?", "Condition achieved?", new Rect(211, 35, 50, 112),
            RenderGlyphHeight: 23, LayoutIntent: OverlayLayoutIntent.AcrossInColumns);
        var right = new TranslatedBlock("武器", "Weapon", new Rect(517, 39, 161, 164),
            RenderGlyphHeight: 21, LayoutIntent: OverlayLayoutIntent.AcrossInColumns);
        var box = new Rect(296, 83, 129, 51);
        var caption = new TranslatedBlock("フラッシュカウンターを覚えました", "I learned about flash counters.",
            box, [box], 14) { RunsAcross = true };
        var window = new OverlayWindow([], [], 0, 0, 750, 1078, "JA", "EN", true);
        try
        {
            void Set(string name, object value) =>
                typeof(OverlayWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, value);
            Set("_dpiX", dpi);
            Set("_dpiY", dpi);
            Set("_physBounds", new System.Drawing.Rectangle(0, 0, 750, 1078));
            Set("_isLoaded", true);
            var root = (FrameworkElement)window.Content;
            VisualTreeHelper.SetRootDpi(root, new DpiScale(dpi, dpi));
            window.UpdateBlocks([column, caption, right], [], 0, 0, 750, 1078, "JA", "EN", true);

            var layer = (Canvas)window.FindName("BubbleTextCanvas");
            var card = Assert.Single(layer.Children.OfType<Border>());
            var text = Assert.IsType<TextBlock>(card.Child);
            Assert.Equal(caption.TranslatedText, text.Text);
            Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
            Assert.True(Canvas.GetLeft(card) * dpi >= column.Bounds.Right);
            Assert.True(card.Width * dpi <= box.Width + 4 * dpi);
            double width = card.Width - card.Padding.Left - card.Padding.Right;
            text.Measure(new Size(width, double.PositiveInfinity));
            Assert.True(text.DesiredSize.Height <= card.Height - card.Padding.Top - card.Padding.Bottom);
        }
        finally { window.Close(); }
    });

    private static Rect[] Ink(Rect bounds, string text, AcrossInColumnsFit fit, double dpi)
    {
        var label = new TextBlock
        {
            Width = fit.Width, Text = text, FontSize = fit.FontSize,
            FontFamily = Face.FontFamily, FontWeight = Face.Weight,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        };
        VisualTreeHelper.SetRootDpi(label, new DpiScale(dpi, dpi));
        label.Measure(new Size(fit.Width, double.PositiveInfinity));
        label.Arrange(new Rect(label.DesiredSize));
        return VisualTreeHelper.GetDrawing(label).Children.Select(child =>
        {
            var r = child.Bounds;
            r.Offset(fit.Left, fit.Top);
            r.Scale(dpi, dpi);
            r.Offset(bounds.Left, bounds.Top);
            return r;
        }).ToArray();
    }

    private static void OnSta(Action run)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { run(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
