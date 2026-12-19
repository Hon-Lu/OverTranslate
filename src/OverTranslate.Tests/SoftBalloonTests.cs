using System;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class SoftBalloonTests
{
    [Theory]
    [InlineData(255, 255, 255)]
    [InlineData(195, 244, 238)]
    public void SoftVerticalColumnKeepsPaperColourAndBothWalls(int blue, int green, int red)
    {
        // The OCR box overlaps the two sides. Repeated cross strokes make
        // this test independent of fonts, detectors, and local manga pages.
        int[] paper = [blue, green, red];
        using var page = new ImageBuffer(120, 152, PixelType.U8C3);
        for (int y = 0; y < page.Height; y++)
            for (int x = 0; x < page.Width; x++)
            {
                int u = x - 60, v = y - 76;
                bool inside = u * u / 324.0 + v * v / 3249.0 < 1;
                bool outside = u * u / 441.0 + v * v / 3600.0 > 1;
                int stroke = Math.Abs((y + 5) % 18 - 9);
                bool ink = Math.Abs(v) < 44 && Math.Abs(u) <= 6 && stroke <= 6 &&
                    (Math.Abs(u) <= 1 || stroke <= 1);
                for (int channel = 0; channel < 3; channel++)
                    page.RowSpan(y)[3 * x + channel] = (byte)(outside ? 140 : inside && !ink ? paper[channel] : 12);
            }
        using var source = Filters.GaussianBlur(page, .74);
        var random = new Random(6421);
        for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
            {
                int noise = random.Next(-3, 4);
                var pixel = source.RowSpan(y).Slice(3 * x, 3);
                for (int i = 0; i < 3; i++) pixel[i] = (byte)Math.Clamp(pixel[i] + noise, 0, 255);
            }

        using var scratch = source.Clone();
        using var mask = CpuTextMask.Prepare(scratch, [new CpuTextRegion(42, 29, 36, 94, 18)]);
        using var result = CpuHoleRepair.Repair(scratch, mask);
        for (int y = 36; y <= 116; y++)
        {
            for (int x = 54; x <= 66; x++)
                for (int channel = 0; channel < 3; channel++)
                    Assert.InRange(Math.Abs(result.Image.RowSpan(y)[3 * x + channel] - paper[channel]), 0, 5);
            for (int x = 35; x <= 85; x++)
            {
                if (source.RowSpan(y)[3 * x] >= 60 || Math.Abs(x - 60) < 11) continue;
                for (int channel = 0; channel < 3; channel++)
                    Assert.Equal(source.RowSpan(y)[3 * x + channel], result.Image.RowSpan(y)[3 * x + channel]);
            }
        }
    }
}
