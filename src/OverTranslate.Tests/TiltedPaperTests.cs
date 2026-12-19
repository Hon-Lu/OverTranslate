using System.Drawing;
using System.Drawing.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using Xunit;
using ImageBuffer = OverTranslate.Imaging.ImageBuffer;
using ImageBrush = System.Windows.Media.ImageBrush;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Colors = System.Windows.Media.Colors;

namespace OverTranslate.Tests;

public class TiltedPaperTests
{
    private static TiltedText Turn(bool column)
    {
        var box = column ? new Rect(88, 38, 64, 164) : new Rect(38, 88, 164, 64);
        var tilt = new TiltedText(column ? -7 : 9, false, new Point(120, 120), box, []);
        var q = tilt.Outline;
        return column ? TiltedText.FromColumns(tilt.Degrees, [[q[1], q[2], q[3], q[0]]])!
                      : tilt with { LineQuads = [q] };
    }

    private static Bitmap Draw(TiltedText tilt, int tone, bool letters = true, bool overhead = false)
    {
        var bitmap = new Bitmap(240, 240, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.FromArgb(tone, tone, tone));
        g.TranslateTransform(120, 120);
        g.RotateTransform((float)tilt.Degrees);
        if (!tilt.Column) g.RotateTransform(90);
        // The frame is in the padded erase quad, outside the actual lettering.
        g.FillRectangle(Brushes.Black, 34, -83, 2, 166);
        if (overhead) g.FillEllipse(Brushes.DimGray, -24, -74, 48, 22);
        if (letters)
            for (int y = -42; y < 68; y += 22)
            {
                g.FillRectangle(Brushes.Black, -15, y, 30, 4);
                g.FillRectangle(Brushes.Black, -8, y, 5, 16);
            }
        return bitmap;
    }

    private static TiltedPaper? Measure(TiltedText tilt, Bitmap bitmap, byte repairedTone)
    {
        using var repaired = ImageBuffer.Solid(bitmap.Size, repairedTone, repairedTone, repairedTone);
        var raw = bitmap.LockBits(new Rectangle(System.Drawing.Point.Empty, bitmap.Size),
            ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try { return TiltedPaper.Find(tilt, raw, repaired); }
        finally { bitmap.UnlockBits(raw); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFrameInsideTheEraseMarginIsOutsideTheDisplayedRepair(bool column)
    {
        var tilt = Turn(column);
        using var source = Draw(tilt, 252);
        var page = Assert.IsType<TiltedPaper>(Measure(tilt, source, 252));
        var edge = tilt.ToImage(column ? new Point(155, 120) : new Point(120, 155));
        Assert.True(TiltedText.Inside(tilt.EraseQuads.Single(), edge.X, edge.Y));
        Assert.False(TiltedText.Inside(page.Outline, edge.X, edge.Y));
        Assert.True(TiltedText.Inside(page.Outline, 120, 120));
        Assert.Equal(tilt.Box, page.Room);
    }

    [Fact]
    public void TheSealInTheTopMarginIsNotPartOfTheInkRun()
    {
        var tilt = Turn(true);
        using var source = Draw(tilt, 194, overhead: true);
        var paper = Assert.IsType<TiltedPaper>(Measure(tilt, source, 194));
        Assert.True(paper.Room.Top > 68);
        Assert.True(paper.Room.Contains(new Rect(105, 78, 30, 104)));
        Assert.True(tilt.Box.Contains(paper.Room));
    }

    [Fact]
    public void DarkSignsUnrepairedInkAndEmptyPaperKeepTheirOrdinarySurface()
    {
        var tilt = Turn(true);
        using var sign = Draw(tilt, 30);
        using var blank = Draw(tilt, 252, letters: false);
        using var paper = Draw(tilt, 252);
        Assert.Null(Measure(tilt, sign, 30));
        Assert.Null(Measure(tilt, blank, 252));
        Assert.Null(Measure(tilt, paper, 20));
        Assert.Null(Measure(tilt with { Centre = new Point(8000, 8000) }, paper, 252));
    }

    [Fact]
    public void RefreshRecropsTheCurrentPageAndFallsBackForMissingOrDarkPixels()
    {
        var tilt = Turn(true);
        using var source = Draw(tilt, 252);
        var paper = Assert.IsType<TiltedPaper>(Measure(tilt, source, 252));
        using var light = Draw(tilt, 239, letters: false);
        using var dark = Draw(tilt, 10, letters: false);
        using var small = new Bitmap(16, 16);
        var normal = CaptureBubbleBackdrop.FromRepaired(light)!;
        Assert.IsType<ImageBrush>(normal.RepaintTilted(paper, Colors.Black));
        foreach (var frame in new[] { dark, small })
        {
            var backdrop = CaptureBubbleBackdrop.FromRepaired(frame)!;
            var card = Assert.IsType<SolidColorBrush>(backdrop.RepaintTilted(paper, Colors.Black));
            Assert.True(OverlayTextColor.ContrastRatio(card.Color, Colors.Black) >= 6.9);
        }
    }
}
