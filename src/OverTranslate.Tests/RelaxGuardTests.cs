using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class RelaxGuardTests
{
    [Fact]
    public void SoftCaptionEdgesOnlyChangeTheInteriorOfTheLocalHole()
    {
        using var parent = new ImageBuffer(211, 111, PixelType.U8C3);
        using var plane = new ImageBuffer(211, 111, PixelType.U8C1);
        using var src = new ImageBuffer(parent, new Rectangle(4, 6, 193, 97));
        using var mask = new ImageBuffer(plane, new Rectangle(5, 5, 193, 97));
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                var p = src.RowSpan(y).Slice(3 * x, 3);
                p.Fill((byte)((x + 3 * y) % 25 < 10 ? 183 : 72));
                if (y < 8 || y >= 54 || x < 8 || x >= 184 || (x >= 56 && x < 134)) continue;
                mask.RowSpan(y)[x] = 255;
                p.Fill((byte)(x % 12 < 5 ? 240 : 20));
            }

        using var hard = CpuHoleRepair.RepairReduced(src, mask);
        for (int y = 8; y < 54; y++)
            for (int x = 8; x < 56; x++)
                if (x % 12 == 5) src.RowSpan(y).Slice(x * 3, 3).Fill(130);
        using var soft = CpuHoleRepair.RepairReduced(src, mask);
        int inside = 0;
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                var a = hard.RowSpan(y).Slice(3 * x, 3);
                var b = soft.RowSpan(y).Slice(3 * x, 3);
                if (mask.RowSpan(y)[x] == 0)
                    Assert.True(b.SequenceEqual(src.RowSpan(y).Slice(3 * x, 3)));
                if (x >= 64) Assert.True(a.SequenceEqual(b));
                else if (!a.SequenceEqual(b)) inside++;
            }
        Assert.True(inside > 0);
    }
}
