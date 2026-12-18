using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OverTranslate.Layout;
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
    public void Very_narrow_paper_obeys_the_size_floor_and_the_six_percent_budget(double minimum) => OnSta(() =>
    {
        var row = Label(125, 130, "MMMMMM");
        Assert.True(BalloonLayout.TrySingle(row, Face, 1, 1, minimum, Page,
            (x, _) => x >= 124 && x < 226, out var placed));
        Assert.InRange(placed.FontSize, Math.Max(minimum, row.Fit.FontSize * .94), row.Fit.FontSize);
        Assert.True(placed.FontSize < row.Fit.FontSize);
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
