using System.Drawing;
using System.Windows.Media.Imaging;
using OverTranslate.Services;
using Xunit;
using Color = System.Drawing.Color;
using MediaColor = System.Windows.Media.Color;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class GradientCardTests
{
    private static readonly Rect Area = new(10, 10, 264, 144);
    private static readonly MediaColor Wash = MediaColor.FromRgb(227, 227, 227);
    private static readonly MediaColor Ink = MediaColor.FromRgb(64, 24, 24);

    // A gradient mostly contained within two four-bit colour bins.
    private static Bitmap Paper(bool reverse)
    {
        var bitmap = new Bitmap(284, 164);
        using var g = Graphics.FromImage(bitmap);
        for (int y = 0; y < bitmap.Height; y++)
        {
            int level = 215 + (reverse ? bitmap.Height - y : y) / 6;
            using var pen = new Pen(Color.FromArgb(level, level, level));
            g.DrawLine(pen, 0, y, bitmap.Width, y);
        }
        return bitmap;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShortTranslationOverSeveralLinesKeepsThePaperShading(bool reverse)
    {
        using var frame = Paper(reverse);
        var backdrop = CaptureBubbleBackdrop.FromRepaired(frame)!;
        var plate = backdrop.Plate(Area, Wash, Ink, 40, 30);
        Assert.True(plate.HasValue);
        var image = (BitmapSource)plate.Value.Brush.ImageSource;
        var stride = 4 * image.PixelWidth;
        var bytes = new byte[stride * image.PixelHeight];
        image.CopyPixels(bytes, stride, 0);
        foreach (int y in new[] { 20, 120 })
        {
            var p = y * stride + 4 * 100;
            Assert.Equal(255, bytes[p + 3]);
            Assert.InRange(Math.Abs(frame.GetPixel(110, 10 + y).G - bytes[p + 1]), 0, 2);
        }
        Assert.True(bytes[3] < 4);
        Assert.Equal(Ink, plate.Value.Text);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(2, false)]
    public void AllowAnOutlineTouchingOnlyTheOutermostFade(int depth, bool expected)
    {
        using var frame = Paper(false);
        frame.SetPixel(10 + depth, 10 + depth, Color.DimGray);
        var backdrop = CaptureBubbleBackdrop.FromRepaired(frame)!;
        Assert.Equal(expected, backdrop.Plate(Area, Wash, Ink, 40, 30).HasValue);
    }

    [Theory]
    [InlineData("separator")]
    [InlineData("column")]
    [InlineData("panel")]
    [InlineData("label")]
    [InlineData("full")]
    public void PreserveTheCardForInterfaceDetailsAndFullHeightText(string feature)
    {
        using var frame = Paper(false);
        using (var g = Graphics.FromImage(frame))
        {
            if (feature == "separator") g.DrawLine(Pens.DimGray, 18, 74, 265, 74);
            if (feature == "column") g.DrawLine(Pens.DimGray, 57, 18, 57, 143);
            if (feature == "panel")
            {
                g.Clear(Color.Gainsboro);
                g.FillRectangle(Brushes.WhiteSmoke, 0, 80, 284, 84);
            }
            if (feature == "label") g.FillRectangle(Brushes.Coral, 48, 72, 15, 5);
        }
        var backdrop = CaptureBubbleBackdrop.FromRepaired(frame)!;
        Assert.Null(backdrop.Plate(Area, Wash, Ink, 40, feature == "full" ? 120 : 30));
    }
}
