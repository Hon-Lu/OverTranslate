using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class StepBridgeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DividerCanRunAlongTheLongAxisOfAWord(bool down)
    {
        int w = down ? 96 : 260, h = down ? 260 : 96;
        using var storage = new ImageBuffer(w + 11, h + 18, PixelType.U8C3);
        using var plane = new ImageBuffer(w + 22, h + 7, PixelType.U8C1);
        using var src = new ImageBuffer(storage, new Rectangle(7, 2, w, h));
        using var mask = new ImageBuffer(plane, new Rectangle(5, 4, w, h));
        using var result = ImageBuffer.Solid(src.Size, 112, 112, 112);
        var box = down ? new Rectangle(32, 50, 32, 160) : new Rectangle(50, 32, 160, 32);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte value = (down ? x : y) <= 47 ? (byte)212 : (byte)24;
                if (box.Contains(x, y))
                {
                    value = 255;
                    mask.RowSpan(y)[x] = 255;
                }
                src.RowSpan(y).Slice(3 * x, 3).Fill(value);
            }
        StepBridge.Apply(src, mask, result, box, default);
        Assert.Equal(24, result.RowSpan(h / 2)[w / 2 * 3]);
        Assert.Equal(212, result.RowSpan(h / 2 - 1)[(w / 2 - 1) * 3]);
        Assert.Equal(112, result.RowSpan(0)[0]);
        Assert.Equal(112, result.RowSpan(box.Top - 1)[box.Left * 3]);

        // The exposed centre disagrees with the strong transition seen at
        // both ends. Keep the previous result instead of connecting it.
        for (int y = h / 2 - 7; y <= h / 2 + 7; y++)
            for (int x = w / 2 - 7; x <= w / 2 + 7; x++)
            {
                mask.RowSpan(y)[x] = 0;
                src.RowSpan(y).Slice(3 * x, 3).Fill(77);
            }
        using var rejected = ImageBuffer.Solid(src.Size, 112, 112, 112);
        StepBridge.Apply(src, mask, rejected, box, default);
        Assert.Equal(112, rejected.RowSpan(h / 2 - (down ? 15 : 0))[(w / 2 - (down ? 0 : 15)) * 3]);
    }

    [Fact]
    public void AThinRuleIsNotAChangeOfPanel()
    {
        using var src = ImageBuffer.Solid(new Size(300, 120), 30, 30, 30);
        using var dst = ImageBuffer.Solid(src.Size, 80, 80, 80);
        using var mask = new ImageBuffer(src.Size, PixelType.U8C1);
        var box = new Rectangle(80, 38, 140, 44);
        for (int y = 57; y <= 62; y++) src.RowSpan(y).Fill(222);
        for (int y = box.Top; y < box.Bottom; y++)
            mask.RowSpan(y).Slice(box.Left, box.Width).Fill(255);
        StepBridge.Apply(src, mask, dst, box, default);
        Assert.Equal(80, dst.RowSpan(60)[150 * 3]);
    }
}
