using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class MotionGuardTests
{
    [Fact]
    public void AGlintMovingAboveACaptionDoesNotSpreadFarIntoTheRepair()
    {
        const int w = 99, h = 65;
        using var parent = new ImageBuffer(w + 11, h + 8, PixelType.U8C3);
        using var plane = new ImageBuffer(w + 13, h + 6, PixelType.U8C1);
        using var source = new ImageBuffer(parent, new Rectangle(4, 5, w, h));
        using var mask = new ImageBuffer(plane, new Rectangle(7, 2, w, h));
        long total = 0, delta = 0;
        int samples = 0;
        var previous = new byte[h * w];
        for (int frame = 0; frame < 12; frame++)
        {
            int left = 20 + frame * 3;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    bool covered = x >= 8 && x < 91 && y >= 16 && y < 48;
                    mask.RowSpan(y)[x] = covered ? (byte)255 : (byte)0;
                    int value = y >= 6 && y < 16 && x >= left && x < left + 6 ? 248 : 48;
                    if (covered) value = (x % 12) switch { < 5 => 240, 5 => 132, _ => 18 };
                    source.RowSpan(y).Slice(3 * x, 3).Fill((byte)value);
                }

            using var repaired = CpuHoleRepair.RepairReduced(source, mask);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    var pixel = repaired.RowSpan(y).Slice(3 * x, 3);
                    if (mask.RowSpan(y)[x] == 0)
                        Assert.True(pixel.SequenceEqual(source.RowSpan(y).Slice(3 * x, 3)));
                    if (x < 12 || x >= 85 || y < 20 || y >= 42) continue;
                    total += Math.Abs(pixel[0] - 48);
                    if (frame > 0) delta += Math.Abs(pixel[0] - previous[y * w + x]);
                    previous[y * w + x] = pixel[0];
                    samples++;
                }
        }
        Assert.True(total < 10 * samples, $"Average level error {total / (double)samples:F2}");
        int transitions = samples - samples / 12;
        Assert.True(delta < 3 * transitions, $"Average frame difference {delta / (double)transitions:F2}");
    }
}
