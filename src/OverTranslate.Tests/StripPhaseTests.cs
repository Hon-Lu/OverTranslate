using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class StripPhaseTests
{
    [Fact]
    public void DotsCoincidingAtTwoDistancesAreNotDrawnAsContinuousStripes()
    {
        using var src = ImageBuffer.Solid(new Size(180, 96), 220, 220, 220);
        using var mask = new ImageBuffer(src.Size, PixelType.U8C1);
        var box = new Rectangle(48, 25, 84, 46);
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                if (box.Contains(x, y)) mask.RowSpan(y)[x] = 255;
                int d = y < box.Top ? box.Top - 1 - y : y - box.Bottom;
                if (d >= 0 && d % 6 <= 2 && x % 6 <= 2)
                    src.RowSpan(y).Slice(3 * x, 3).Fill(90);
            }
        using var fallback = ImageBuffer.Solid(src.Size, 160, 160, 160);
        using var dst = fallback.Clone();
        StripBridge.Apply(src, mask, dst, box, default);
        for (int y = 0; y < src.Height; y++)
            Assert.True(dst.RowSpan(y).SequenceEqual(fallback.RowSpan(y)), $"row {y}");
    }
}
