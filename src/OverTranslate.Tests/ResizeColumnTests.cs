using System.Drawing;
using OverTranslate.Services;
using Xunit;
using Colors = System.Windows.Media.Colors;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace OverTranslate.Tests;

public sealed class ResizeColumnTests
{
    [Theory]
    [InlineData(255, 12)]
    [InlineData(22, 12)]
    [InlineData(22, 94)]
    public void AResizedFrameCannotSupplyTheWholePreviousColumn(int value, int x)
    {
        using var frame = new Bitmap(56, 72);
        using (var g = Graphics.FromImage(frame)) g.Clear(Color.FromArgb(value, value, value));
        var update = CaptureBubbleBackdrop.FromRepaired(frame)!;
        var area = new Rectangle(x, 20, 90, 80);
        var cells = new Rectangle(x + 8, 30, 20, 25);
        var ink = value == 255 ? Colors.Black : Colors.White;
        var result = Assert.IsType<SolidColorBrush>(update.RepaintColumn(area, cells, ink));
        Assert.True(result.IsFrozen);
        Assert.True(OverlayTextColor.ContrastRatio(ink, result.Color) >= 4.5);
    }
}
