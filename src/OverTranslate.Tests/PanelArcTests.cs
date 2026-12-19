using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public sealed class PanelArcTests
{
    private static readonly CpuTextRegion Row = new(30, 54, 380, 56, null);

    // The end of a label touches the arc above a shaded list row.
    private static ImageBuffer Panel(bool label, bool mirror, bool warm, string? obstacle = null)
    {
        var image = new ImageBuffer(440, 152, PixelType.U8C3);
        for (int y = 0; y < image.Height; y++)
        for (int x = 0; x < image.Width; x++)
        {
            int u = mirror ? image.Width - 1 - x : x;
            int curve = 58 - (424 - u) * (424 - u) / 360;
            int width = obstacle == "thick" ? 9 : 2;
            var pixel = image.RowSpan(y).Slice(x * 3, 3);
            int fade = y / 3;
            pixel[0] = (byte)((warm ? 110 : 230) - fade);
            pixel[1] = (byte)(206 - fade);
            pixel[2] = (byte)((warm ? 230 : 132) - fade);
            if (obstacle == "varying") pixel[0] -= (byte)(u / 6);
            if (y < curve) pixel.Fill(255);
            else if (y < curve + width && !(obstacle == "open" && u is > 386 and < 394)) pixel.Clear();
            if (label && y >= curve + width && u is >= 39 and < 405 && y is >= 55 and < 108)
            {
                int pos = (u - 39) % 35;
                if (pos < 6 || pos is >= 13 and < 18 || (pos < 18 && y is >= 74 and < 80)) pixel.Clear();
            }
            if (obstacle == "divider" && y == 92) pixel.Clear();
            if (obstacle == "icon" && u is >= 200 and <= 219 && y is >= 84 and <= 100) pixel[1] = 0;
            if (obstacle == "white" && u is >= 200 and <= 219 && y is >= 84 and <= 100) pixel.Fill(255);
        }
        return image;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TheLabelIsClearedWithoutDraggingTheArcIntoTheGradient(bool mirror, bool warm)
    {
        using var plain = Panel(false, mirror, warm);
        using var page = Panel(true, mirror, warm);
        using var mask = CpuTextMask.Prepare(page, [Row]);
        Assert.Equal(0, Statistics.CountNonZero(mask));
        for (int y = 0; y < page.Height; y++)
            Assert.True(plain.RowSpan(y).SequenceEqual(page.RowSpan(y)));
    }

    [Theory]
    [InlineData("thick")]
    [InlineData("open")]
    [InlineData("icon")]
    [InlineData("white")]
    [InlineData("divider")]
    [InlineData("varying")]
    public void IncompleteArcsAndMixedContentUseTheOrdinaryMask(string obstacle)
    {
        using var page = Panel(true, false, false, obstacle);
        using var original = page.Clone();
        using var mask = CpuTextMask.Prepare(page, [Row]);
        Assert.True(Statistics.CountNonZero(mask) > 0);
        for (int y = 0; y < page.Height; y++)
            Assert.True(original.RowSpan(y).SequenceEqual(page.RowSpan(y)));
    }
}
