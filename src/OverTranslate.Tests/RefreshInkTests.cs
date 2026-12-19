using System.Drawing;
using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Media.Imaging;
using OverTranslate.Services;
using Xunit;
using Ink = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;

namespace OverTranslate.Tests;

public sealed class RefreshInkTests
{
    private static readonly Rect Area = new(12, 12, 80, 120);

    private static CaptureBubbleBackdrop Frame(Color color)
    {
        using var frame = new Bitmap(104, 144, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(frame)) g.Clear(color);
        return CaptureBubbleBackdrop.FromRepaired(frame)!;
    }

    [Fact]
    public void RepaintCardKeepsTheInkAlreadyOnScreen()
    {
        var next = Frame(Color.Black);
        var card = next.Card(Area, Colors.Black, fixedInk: true)!.Value;
        Assert.Equal(Colors.Black, card.Text);
        Assert.True(OverlayTextColor.ContrastRatio(card.Background, card.Text) >= OverlayTextColor.MinimumContrast);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepaintPlateSurvivesAFlatFrameAndKeepsContrast(bool light)
    {
        var next = Frame(light ? Color.White : Color.Black);
        var ink = light ? Colors.White : Colors.Black;
        Assert.Null(next.Plate(Area, ink, ink, 20, 80));
        var plate = next.Plate(Area, ink, ink, 20, 80, fixedInk: true)!.Value;
        Assert.Equal(ink, plate.Text);
        var image = Assert.IsAssignableFrom<BitmapSource>(plate.Brush.ImageSource);
        var pixel = new byte[4];
        image.CopyPixels(new Int32Rect(image.PixelWidth / 2, image.PixelHeight / 2, 1, 1), pixel, 4, 0);
        Assert.Equal(255, pixel[3]);
        var center = Ink.FromRgb(pixel[2], pixel[1], pixel[0]);
        Assert.True(OverlayTextColor.ContrastRatio(center, ink) >= 4.5);
    }
}
