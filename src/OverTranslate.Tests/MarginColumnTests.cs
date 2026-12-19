using System.Drawing;
using System.Drawing.Imaging;
using OverTranslate.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;
using Colors = System.Windows.Media.Colors;

namespace OverTranslate.Tests;

public sealed class MarginColumnTests
{
    [Fact]
    public void OldStrokePastTheLowerOcrBoundaryStaysRepairedAfterAnUpwardMove()
    {
        Rect read = new(28, 30, 71, 158);
        var stroke = new Rectangle(54, 194, 16, 2);
        using var frame = new Bitmap(131, 230, PixelFormat.Format24bppRgb);
        using var empty = new ImageBuffer(frame.Size, PixelType.U8C1);
        using var repaired = ImageBuffer.Solid(frame.Size, 255, 255, 255);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.White);
            g.FillRectangle(Brushes.Black, 50, 45, 14, 110);
            g.FillRectangle(Brushes.Black, stroke);
        }
        var coverage = new RealtimeCpuBackground.RepairCoverage();
        coverage.Measure(empty, repaired, frame, [new("原文", "畫面", read, [read], 22)]);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.White);
            g.FillRectangle(Brushes.Black, 27, 174, 84, 12);
        }
        var background = CaptureBubbleBackdrop.FromRepaired(frame, coverage)!;
        var result = background.PaperColumn(read, new Rect(39, 30, 49, 151), Colors.Black, 22)!.Value;
        Assert.Equal((0, -7), (result.X, result.Y));
        Assert.True(result.Area.Contains(stroke));
        Assert.True(new Rectangle(16, 18, 95, 182).Contains(result.Area));
    }
}
