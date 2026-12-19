using System.Drawing;
using System.Drawing.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public sealed class CellColumnRepairTests
{
    private static readonly Rect Column = new(45, 21, 50, 177);

    private static TranslatedBlock SplitColumn()
    {
        const int count = 5;
        var cells = Enumerable.Range(0, count).Select(i =>
            new Rect(Column.Left, Column.Top + i * Column.Height / count,
                Column.Width, Column.Height / count)).ToArray();
        return new TranslatedBlock("甲乙丙丁戊", "回家吧", Column, cells, Column.Height / count);
    }

    private static Bitmap Frame(Color paper, bool letters)
    {
        var frame = new Bitmap(140, 220, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(frame);
        g.Clear(paper);
        using var outline = new Pen(Color.Black, 3);
        g.DrawEllipse(outline, 15, 10, 110, 204);
        if (letters)
        {
            for (int y = 38; y < 195; y += 35)
            {
                g.FillRectangle(Brushes.Black, 68, y - 11, 4, 22);
                g.FillRectangle(Brushes.Black, 59, y - 2, 22, 4);
            }
        }
        return frame;
    }

    [Theory]
    [InlineData(248)]
    [InlineData(250)]
    [InlineData(255)]
    public void EqualCellsRetainTheBubbleAndItsActualPaperTone(int tone)
    {
        var paper = Color.FromArgb(tone, tone, tone);
        using var source = Frame(paper, letters: true);
        using var expected = Frame(paper, letters: false);
        var coverage = new RealtimeCpuBackground.RepairCoverage();
        using var result = RealtimeCpuBackground.Repair(source, [SplitColumn()], coverage: coverage);
        Assert.True(coverage.Paper(Column));
        for (int y = 0; y < result.Height; y++)
            for (int x = 0; x < result.Width; x++)
                Assert.Equal(expected.GetPixel(x, y), result.GetPixel(x, y));
        Assert.Equal(Color.Black.ToArgb(), source.GetPixel(69, 38).ToArgb());
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void AGapSidewaysTextOrColourKeepsTheCellMasks(bool gap, bool sideways, bool colour)
    {
        var block = SplitColumn() with { RunsAcross = sideways };
        if (gap)
        {
            var cells = block.SourceLineBounds!.ToArray();
            cells[2].Offset(0, 1);
            block = block with { SourceLineBounds = cells };
        }
        using var frame = Frame(colour ? Color.LightCyan : Color.White, letters: true);
        var coverage = new RealtimeCpuBackground.RepairCoverage();
        using var result = RealtimeCpuBackground.Repair(frame, [block], coverage: coverage);
        Assert.False(coverage.Paper(Column));
    }
}
