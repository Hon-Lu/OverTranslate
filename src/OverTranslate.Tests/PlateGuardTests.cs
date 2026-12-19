using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class PlateGuardTests
{
    [Fact]
    public void TheBrightAreaOutsideADarkCaptionPlateHasLimitedInfluence()
    {
        using var source = ImageBuffer.Solid(new Size(112, 64), 210, 210, 210);
        using var mask = new ImageBuffer(112, 64, PixelType.U8C1);
        for (int y = 16; y < 48; y++)
        {
            source.RowSpan(y).Fill(24);
            if (y < 20 || y >= 44) continue;
            for (int x = 8; x < 104; x++)
            {
                mask.RowSpan(y)[x] = 255;
                int tone = (x % 12) switch { < 5 => 240, 5 => 142, _ => 24 };
                source.RowSpan(y).Slice(x * 3, 3).Fill((byte)tone);
            }
        }

        using var result = CpuHoleRepair.RepairReduced(source, mask);
        int maximum = 0;
        for (int y = 20; y < 44; y++)
            for (int x = 12; x < 100; x++)
                maximum = Math.Max(maximum, result.RowSpan(y)[3 * x]);
        Assert.InRange(maximum, 24, 55);
    }
}
