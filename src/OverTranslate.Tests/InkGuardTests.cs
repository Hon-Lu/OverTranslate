using System;
using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class InkGuardTests
{
    [Theory]
    [InlineData(-19)]
    [InlineData(19)]
    [InlineData(0)]
    public void OnlyDetachedMarksSurviveTheColumn(int offset)
    {
        using var image = ImageBuffer.Solid(new Size(156, 186), 250, 250, 250);
        for (int j = -2; j <= 2; j++)
        {
            if (j == 0) continue;
            int cy = 93 + 26 * j;
            for (int y = -10; y <= 10; y++)
                for (int x = -9; x <= 9; x++)
                    if (Math.Abs(x) < 2 || Math.Abs(y) < 2 || Math.Abs(y + 7) < 2)
                        image.RowSpan(cy + y).Slice(3 * (78 + x), 3).Fill(14);
        }
        int mx = 78 + offset;
        for (int j = -1; j <= 1; j++)
            for (int y = -3; y <= 3; y++)
                for (int x = -3; x <= 3; x++)
                {
                    if (x * x + y * y is < 3 or > 10) continue;
                    var pixel = image.RowSpan(93 + 9 * j + y).Slice(3 * (mx + x), 3);
                    pixel[0] = 98;
                    pixel[1] = 45;
                    pixel[2] = 245;
                }
        using var mask = CpuTextMask.Prepare(image, [new CpuTextRegion(53, 27, 50, 132, 24)]);
        using var output = CpuHoleRepair.Repair(image, mask);
        for (int j = -1; j <= 1; j++)
        {
            int green = output.Image.RowSpan(93 + 9 * j)[3 * (mx + 2) + 1];
            if (offset == 0) Assert.True(green > 210, $"Central colour remained at {green}");
            else Assert.Equal(45, green);
        }
        foreach (int j in new[] { -2, -1, 1, 2 })
            Assert.True(output.Image.RowSpan(93 + 26 * j)[3 * 78] > 220);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FaintRulingNeedsEvidenceOnBothSides(bool continuous)
    {
        using var image = ImageBuffer.Solid(new Size(160, 240), 125, 125, 125);
        for (int y = 0; y < 240; y++)
            for (int x = 0; x < 160; x++)
            {
                int dx = x - 80, dy = Math.Max(0, Math.Abs(y - 120) - 58);
                int rr = dx * dx + dy * dy;
                if (rr > 39 * 39) continue;
                int shade = rr > 36 * 36 ? 12 : 247;
                if (Math.Abs(dx) < 35 && (continuous || dx < -2) && Math.Abs(y - 120) <= 2)
                    shade = 247 - (2 - Math.Abs(y - 120)) * 14;
                if (Math.Abs(y - 120) < 59 && (Math.Abs(dx) <= 2 ||
                    (Math.Abs(dx) < 10 && (y + 10) % 24 < 4))) shade = 9;
                image.RowSpan(y).Slice(x * 3, 3).Fill((byte)shade);
            }
        using var mask = CpuTextMask.Prepare(image, [new CpuTextRegion(55, 58, 50, 124, 24)]);
        using var output = CpuHoleRepair.Repair(image, mask);
        int center = output.Image.RowSpan(120)[3 * 80];
        Assert.InRange(center, continuous ? 209 : 238, continuous ? 231 : 255);
        Assert.InRange((int)output.Image.RowSpan(100)[3 * 80], 238, 255);
        Assert.Equal(12, output.Image.RowSpan(120)[3 * 118]);
    }

    [Fact]
    public void RepeatedSoftGlyphCentresAreNotDrawings()
    {
        using var image = ImageBuffer.Solid(new Size(160, 240), 133, 133, 133);
        for (int y = 0; y < 240; y++)
            for (int x = 0; x < 160; x++)
            {
                int dx = Math.Abs(x - 80), dy = Math.Max(0, Math.Abs(y - 120) - 58);
                if (dx * dx + dy * dy > 31 * 31) continue;
                int shade = 245;
                if (dx <= 8 && Math.Abs(y - 120) < 60)
                {
                    int row = (y + 60) % 24;
                    if (row is >= 4 and <= 18) shade = 110 + (row + dx) % 4 * 16;
                    else if (row <= 2) shade = 17;
                }
                image.RowSpan(y).Slice(x * 3, 3).Fill((byte)shade);
            }
        using var mask = CpuTextMask.Prepare(image, [new CpuTextRegion(63, 56, 34, 128, 21)]);
        using var output = CpuHoleRepair.Repair(image, mask);
        for (int y = 72; y < 180; y += 24)
            Assert.InRange((int)output.Image.RowSpan(y)[3 * 80], 235, 255);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void NeutralPatchBesideTheColumnIsKept(int direction)
    {
        using var image = ImageBuffer.Solid(new Size(160, 240), 131, 131, 131);
        for (int y = 0; y < 240; y++)
            for (int x = 0; x < 160; x++)
            {
                int dx = (x - 80) * direction, dy = y - 120;
                if (dx * dx / 1296.0 + dy * dy / 10000.0 >= 1) continue;
                int tone = 247;
                if ((dx - 20) * (dx - 20) / 100.0 + dy * dy / 961.0 < 1) tone = 81;
                if (Math.Abs(dy) < 58 && (Math.Abs(dx) < 2 || (Math.Abs(dx) < 9 && y % 24 < 4))) tone = 15;
                image.RowSpan(y).Slice(x * 3, 3).Fill((byte)tone);
            }
        using var mask = CpuTextMask.Prepare(image, [new CpuTextRegion(55, 58, 50, 124, 24)]);
        using var output = CpuHoleRepair.Repair(image, mask);
        Assert.Equal(81, output.Image.RowSpan(120)[3 * (80 + 20 * direction)]);
        Assert.InRange((int)output.Image.RowSpan(120)[3 * 80], 235, 255);
    }
}
