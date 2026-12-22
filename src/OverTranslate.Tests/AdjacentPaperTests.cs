using System.Drawing;
using System.Drawing.Imaging;
using OverTranslate.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Colors = System.Windows.Media.Colors;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public sealed class AdjacentPaperTests
{
    // Two lobes of one balloon, recognised as separate vertical groups.
    // Both padded rectangles cross a contour. Their inner corners overlap.
    private static readonly Rect Upper = new(30, 30, 94, 150);
    private static readonly Rect Lower = new(104, 155, 94, 150);
    private static readonly TranslatedBlock First = new("第一段", "上方", Upper, [Upper], 20);
    private static readonly TranslatedBlock Second = new("第二段", "下方", Lower, [Lower], 20);

    private static Bitmap Page(bool text = true, int bridge = 208)
    {
        var image = new Bitmap(225, 340, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(image);
        g.Clear(Color.White);
        using var pen = new Pen(Color.Black, 2);
        g.DrawPolygon(pen, new Point[]
        {
            new(8, 57), new(65, 6), new(140, 45), new(140, 138), new(180, 138),
            new(213, 183), new(213, 291), new(155, 330), new(89, 288), new(89, 199),
            new(65, 199), new(8, 158),
        });
        if (!text) return image;

        // Three glyphs touch only in their faint resampling fringe.
        using var fringe = new SolidBrush(Color.FromArgb(bridge, bridge, bridge));
        g.FillRectangle(fringe, 76, 57, 2, 58);
        for (int i = 0; i < 6; i++)
        {
            foreach (var (x, y) in new[] { (77, 57 + i * 20), (151, 169 + i * 20) })
            {
                g.FillRectangle(Brushes.Black, x - 2, y, 4, 18);
                g.FillRectangle(Brushes.Black, x - 8, y + 6, 16, 4);
            }
        }
        return image;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AdjacentColumnsRetainBothContoursWithoutMovingEitherGrid(bool reverse)
    {
        using var input = Page();
        using var expected = Page(text: false);
        var coverage = new RealtimeCpuBackground.RepairCoverage();
        using var repaired = RealtimeCpuBackground.Repair(input, reverse ? [Second, First] : [First, Second],
            coverage: coverage);
        var backdrop = CaptureBubbleBackdrop.FromRepaired(repaired, coverage)!;
        foreach (var (box, cells) in new[] { (Upper, new Rect(67, 32, 20, 116)), (Lower, new Rect(141, 157, 20, 116)) })
        {
            var plate = backdrop.PaperColumn(box, cells, Colors.Black, 20)!.Value;
            Assert.Equal((0, 0), (plate.X, plate.Y));
            Assert.True(plate.Area.Contains(plate.Cells));
        }
        // A slight contact can be lifted in place. A deeper overlap cannot.
        var edge = backdrop.PaperColumn(Upper, new Rect(30, 30, 50, 126), Colors.Black, 20)!.Value;
        Assert.Equal((0, 0), (edge.X, edge.Y));
        Assert.Null(backdrop.PaperColumn(Upper, new Rect(26, 26, 22, 82), Colors.Black, 20));
        Assert.Equal(0, input.GetPixel(76, 60).R);
        for (int y = 0; y < input.Height; y++)
            for (int x = 0; x < input.Width; x++)
                Assert.Equal(expected.GetPixel(x, y), repaired.GetPixel(x, y));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Pale_screen_dots_do_not_change_the_layout_with_the_sampling_origin(int shift)
    {
        using var frame = Page();
        // The vertical screen is faint and sparse, but a 3px sample can count
        // every stripe or miss them all as the OCR box moves a single pixel.
        for (int x = 103; x < 200; x += 24)
        for (int y = 156; y < 305; y++)
            if (frame.GetPixel(x, y).R == 255) frame.SetPixel(x, y, Color.FromArgb(232, 232, 232));

        var other = Second with { Bounds = new Rect(104 + shift, 155, 94, 150), SourceLineBounds = null };
        var page = CaptureBubbleBackdrop.Create(frame, [First, other])!;
        Assert.True(page.HasPaper(Upper));
        Assert.Equal(other.Bounds, page.Partner(Upper));
        Assert.Equal(Upper, page.Partner(other.Bounds));
    }

    [Theory]
    [InlineData(148)]
    [InlineData(110)]
    public void HangingPunctuationNeedsUnreservedPaperBelowThePair(int x)
    {
        using var frame = Page();
        var cells = new Rect(148, 155, 12, 166);
        var backdrop = CaptureBubbleBackdrop.Create(frame, [First, Second])!;
        var plate = backdrop.PaperColumn(Lower, cells, Colors.Black, 20)!.Value;
        Assert.Equal((0, 0), (plate.X, plate.Y));
        Assert.Equal(321, plate.Area.Bottom);
        Assert.Null(backdrop.PaperColumn(Lower, new Rect(148, 155, 12, 180), Colors.Black, 20));

        var below = new TranslatedBlock("7", "7", new Rect(x, 318, 14, 20)) { Hidden = true };
        var reserved = CaptureBubbleBackdrop.Create(frame, [First, Second, below])!;
        Assert.True(reserved.HasPaper(Lower));
        Assert.Null(reserved.PaperColumn(Lower, cells, Colors.Black, 20));
    }

    [Fact]
    public void ContinuousDarkStrokeIsNotAStackOfPrintedGlyphs()
    {
        using var frame = Page(bridge: 0);
        var backdrop = CaptureBubbleBackdrop.Create(frame, [First, Second])!;
        Assert.False(backdrop.HasPaper(Upper));
        Assert.False(backdrop.HasPaper(Lower));
    }

    [Theory]
    [InlineData(226, false)]
    [InlineData(255, true)]
    public void SharedInkOrTintedPaperCannotQualifyBothColumns(int tone, bool sharedOnly)
    {
        using var page = new Bitmap(225, 340, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.FromArgb(tone, tone, tone));
            g.FillRectangle(Brushes.Black, 105, 156, 16, 20);
            if (!sharedOnly)
            {
                g.FillRectangle(Brushes.Black, 60, 50, 14, 40);
                g.FillRectangle(Brushes.Black, 145, 185, 14, 40);
            }
        }
        using var direct = ImageBuffer.Solid(page.Size, 255, 255, 255);
        using var mask = new ImageBuffer(page.Size, PixelType.U8C1);
        var coverage = new RealtimeCpuBackground.RepairCoverage();
        coverage.Measure(mask, direct, page, [First, Second]);
        Assert.False(coverage.Paper(Upper));
        Assert.False(coverage.Paper(Lower));
    }

    [Fact]
    public void HiddenMissingOrUnrelatedNeighboursStillReserveTheirPixels()
    {
        using var frame = Page();
        foreach (var other in new[]
        {
            Second with { Hidden = true }, Second with { OriginalText = "123" },
            Second with { RunsAcross = true }, Second with { TranslatedText = " " },
        })
        {
            var backdrop = CaptureBubbleBackdrop.Create(frame, [First, other])!;
            Assert.False(backdrop.HasPaper(Upper));
            Assert.False(backdrop.HasPaper(Lower));
        }
        var third = new TranslatedBlock("7", "7", new Rect(202, 180, 16, 20)) { Hidden = true };
        var crowded = CaptureBubbleBackdrop.Create(frame, [First, Second, third])!;
        Assert.False(crowded.HasPaper(Upper));
        Assert.False(crowded.HasPaper(Lower));
        var coverage = new RealtimeCpuBackground.RepairCoverage { Obstacles = [First, Second] };
        using var current = RealtimeCpuBackground.Repair(frame, [First], coverage: coverage);
        Assert.False(coverage.Paper(Upper));
    }
}
