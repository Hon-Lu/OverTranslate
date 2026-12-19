using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class TextureBackgroundTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PeriodicRepairKeepsPhaseOnStridedInput(bool vertical)
    {
        using var frame = new ImageBuffer(182, 160, PixelType.U8C3);
        using var plane = new ImageBuffer(171, 158, PixelType.U8C1);
        using var src = new ImageBuffer(frame, new Rectangle(4, 6, 145, 147));
        using var mask = new ImageBuffer(plane, new Rectangle(7, 2, 145, 147));
        var hole = vertical ? new Rectangle(35, 25, 30, 97) : new Rectangle(24, 36, 97, 27);
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                int a = vertical ? x : y, b = vertical ? y : x;
                src.RowSpan(y).Slice(x * 3, 3).Fill((byte)(20 * (a % 7) + b % 89));
            }
        using var truth = src.Clone();
        for (int y = hole.Top; y < hole.Bottom; y++)
        {
            src.RowSpan(y).Slice(hole.Left * 3, hole.Width * 3).Fill(255);
            mask.RowSpan(y).Slice(hole.Left, hole.Width).Fill(255);
        }
        using var result = CpuHoleRepair.Repair(src, mask);
        for (int y = 0; y < src.Height; y++)
            Assert.True(result.Image.RowSpan(y).SequenceEqual(truth.RowSpan(y)));
        Assert.Equal(255, src.RowSpan(hole.Top)[hole.X * 3]);
    }

    [Fact]
    public void LongDisconnectedRuleIsNotJoinedAcrossAnOpaqueLabel()
    {
        using var src = ImageBuffer.Solid(new Size(320, 108), 65, 43, 32);
        using var mask = new ImageBuffer(src.Size, PixelType.U8C1);
        var hole = new Rectangle(78, 32, 164, 41);
        for (int y = 50; y <= 54; y++)
            src.RowSpan(y).Fill(195);
        for (int y = hole.Top; y < hole.Bottom; y++)
        {
            src.RowSpan(y).Slice(hole.X * 3, hole.Width * 3).Fill(255);
            mask.RowSpan(y).Slice(hole.X, hole.Width).Fill(255);
        }
        using var result = CpuHoleRepair.Repair(src, mask);
        Assert.True(result.Image.RowSpan(52)[160 * 3] < 105);
        Assert.Equal(195, result.Image.RowSpan(52)[70 * 3]);
    }

    [Fact]
    public void AContradictoryVisiblePixelRejectsExactCopy()
    {
        using var src = ImageBuffer.Solid(new Size(180, 120), 54, 52, 41);
        using var mask = new ImageBuffer(src.Size, PixelType.U8C1);
        var hole = new Rectangle(30, 44, 120, 30);
        for (int y = hole.Top; y < hole.Bottom; y++)
            mask.RowSpan(y).Slice(hole.X, hole.Width).Fill(255);
        mask.RowSpan(60)[80] = 0;
        src.RowSpan(60)[80 * 3] = 56;
        using var pattern = PatternFill.TryRepair(src, mask, hole, default);
        Assert.Null(pattern);
    }
}
