using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class BandIsolationTests
{
    [Theory]
    [InlineData(20, true)]
    [InlineData(19, false)]
    public void SecondLabelMustNotSupplyColourToTheFirst(int cleanRows, bool enoughRoom)
    {
        using var storage = new ImageBuffer(357, 262, PixelType.U8C3);
        using var plane = new ImageBuffer(354, 260, PixelType.U8C1);
        using var src = new ImageBuffer(storage, new Rectangle(3, 8, 336, 240));
        using var mask = new ImageBuffer(plane, new Rectangle(4, 1, 336, 240));
        using var dst = ImageBuffer.Solid(src.Size, 128, 128, 128);
        var first = new Rectangle(80, 42, 180, 46);
        var second = new Rectangle(64, first.Bottom + cleanRows, 160, 56);
        var union = Rectangle.Union(first, second);
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                double d = y - 65 - (x - 170) / 8.0;
                var a = Math.Clamp(-d - 2.25, 0, 1);
                var b = Math.Clamp(d - 2.25, 0, 1);
                src.RowSpan(y).Slice(3 * x, 3).Fill((byte)Math.Round(a * 31 + b * 103 + (1 - a - b) * 228));
                if (first.Contains(x, y) || second.Contains(x, y))
                {
                    mask.RowSpan(y)[x] = 255;
                    src.RowSpan(y).Slice(3 * x, 3).Fill(255);
                }
            }
        SeparateBands.Apply(src, mask, dst, union, default);
        Assert.Equal(enoughRoom ? 228 : 128, dst.RowSpan(65)[170 * 3]);
        Assert.Equal(128, dst.RowSpan(first.Bottom)[170 * 3]);
        Assert.Equal(128, dst.RowSpan(second.Top + 7)[170 * 3]);
    }
}
