using System;
using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class CroppedTextRepairTests
{
    [Theory]
    [InlineData(false, 240, true)]
    [InlineData(true, 240, true)]
    [InlineData(false, 238, true)]
    [InlineData(true, 238, true)]
    [InlineData(true, 237, true)]
    [InlineData(false, 237, true)]
    [InlineData(false, 238, false)]
    [InlineData(true, 238, false)]
    public void CroppedLineRepairsOnlyMatchingLastDot(bool mirror, int width, bool aligned)
    {
        using var source = ImageBuffer.Solid(new Size(width, 100), 27, 27, 27);
        int X(int x) => mirror ? width - 1 - x : x;
        for (int n = 0; n <= 6; n++)
        {
            int cx = 235 - n * 16, cy = n == 0 && !aligned ? 56 : 50;
            for (int y = -3; y <= 3; y++)
                for (int x = -3; x <= 3; x++)
                    if (x * x + y * y <= 9 && cx + x < width)
                        source.RowSpan(cy + y).Slice(X(cx + x) * 3, 3).Fill(253);
        }
        using var mask = CpuTextMask.Prepare(source,
            [new CpuTextRegion(mirror ? width - 226 : 38, 27, 188, 46, null)]);
        using var result = CpuHoleRepair.Repair(source, mask);
        Assert.Equal(aligned, mask.RowSpan(aligned ? 50 : 56)[X(235)] != 0);
        Assert.Equal(aligned, result.Image.RowSpan(aligned ? 50 : 56)[X(235) * 3] < 80);
    }

    [Theory]
    [InlineData(246, 246, 246)]
    [InlineData(218, 238, 247)]
    [InlineData(19, 19, 19)]
    public void BorderlessSpeechKeepsTheSurfaceAndTheHatchedPage(int b, int g, int r)
    {
        int[] tone = [b, g, r];
        using var raw = new ImageBuffer(148, 200, PixelType.U8C3);
        for (int y = 0; y < 200; y++)
            for (int x = 0; x < 148; x++)
            {
                double u = x - 74 - (y - 100) * .12;
                int v = y - 100;
                bool sheet = u * u / (24 * 24) + v * v / (73.0 * 73) < 1;
                bool ink = Math.Abs(v) < 48 && Math.Abs(x - 74) <= 8 &&
                    (Math.Abs(x - 74) < 2 || Math.Abs((y + 10) % 20 - 10) < 2);
                for (int c = 0; c < 3; c++) raw.RowSpan(y)[3 * x + c] = (byte)(!sheet ?
                    ((x + y / 3) % 9 < 3 ? 51 : 148) : ink ? (r > 128 ? 11 : 242) : tone[c]);
            }
        using var blurred = Filters.GaussianBlur(raw, .72);
        using var before = blurred.Clone();
        using var mask = CpuTextMask.Prepare(blurred, [new CpuTextRegion(53, 48, 37, 104, 20)]);
        using var output = CpuHoleRepair.Repair(blurred, mask);
        for (int y = 55; y <= 145; y++)
        {
            for (int x = 66; x <= 82; x++)
                for (int c = 0; c < 3; c++)
                    Assert.InRange(Math.Abs(output.Image.RowSpan(y)[3 * x + c] - tone[c]), 0, 6);
            for (int x = 40; x <= 108; x++)
            {
                double u = x - 74 - (y - 100) * .12;
                if (u * u / (24 * 24) + (y - 100) * (y - 100) / (73.0 * 73) < 1) continue;
                Assert.Equal(before.RowSpan(y)[3 * x], output.Image.RowSpan(y)[3 * x]);
            }
        }
    }

    [Theory]
    [InlineData(41)]
    [InlineData(151)]
    public void RepeatedThickWhiteRimsOverFlatShadeAreNotPaper(int tone)
    {
        using var source = ImageBuffer.Solid(new Size(100, 140), (byte)tone, (byte)tone, (byte)tone);
        for (int y = 0; y < 140; y++)
            for (int x = 0; x < 100; x++)
            {
                int dx = Math.Abs(x - 50), dy = 100;
                for (int j = 0; j < 4; j++) dy = Math.Min(dy, Math.Abs(y - 46 - 16 * j));
                if (Math.Pow(Math.Max(0, dx - 6), 2) + Math.Pow(Math.Max(0, dy - 5), 2) > 64) continue;
                source.RowSpan(y).Slice(3 * x, 3).Fill((byte)(dx <= 6 && dy <= 5 && (dx >= 5 || dy >= 4 || dx == 0) ? 12 : 255));
            }
        using var mask = CpuTextMask.Prepare(source, [new CpuTextRegion(39, 38, 23, 64, 16)]);
        using var result = CpuHoleRepair.Repair(source, mask);
        for (int y = 33; y <= 107; y++)
            for (int x = 36; x <= 64; x++)
                Assert.InRange(Math.Abs(result.Image.RowSpan(y)[3 * x] - tone), 0, 10);
    }

    [Fact]
    public void LightRimAlongTheTextIsNotAWhiteColumn()
    {
        using var source = ImageBuffer.Solid(new Size(100, 164), 135, 135, 135);
        for (int y = 24; y <= 139; y++)
            for (int x = 35; x <= 64; x++)
            {
                int line = (y - 24) % 23, dx = Math.Abs(x - 50);
                if (dx <= (line is >= 4 and <= 18 ? 14 : 11))
                    source.RowSpan(y).Slice(x * 3, 3).Fill((byte)(dx < 7 && line is >= 6 and <= 16 ? 12 : 255));
            }
        using var mask = CpuTextMask.Prepare(source, [new CpuTextRegion(34, 23, 32, 116, 23)]);
        using var output = CpuHoleRepair.Repair(source, mask);
        Assert.InRange((int)output.Image.RowSpan(80)[150], 100, 176);
    }
}
