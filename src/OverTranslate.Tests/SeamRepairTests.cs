using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class SeamRepairTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void TwoExposedSectionsOfADiagonalRailStayConnected(int direction)
    {
        using var source = new ImageBuffer(240, 144, PixelType.U8C3);
        using var mask = new ImageBuffer(source.Size, PixelType.U8C1);
        var box = new Rectangle(26, 48, 188, 48);
        int Rail(int x) => 72 + direction * ((x - 120) / 3);

        // Two shaded surfaces meet at a dark rail. Small gaps between letters
        // show the rail on either side of the stroke covering its centre.
        for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
            {
                int dy = y - Rail(x);
                int tone = Math.Abs(dy) <= 4 ? 30 : dy > 0 ? 110 + x / 3 : 195 - y / 3;
                bool visible = Math.Abs(dy) <= 3 && Math.Abs(x - 120) is >= 9 and <= 15;
                if (box.Contains(x, y) && !visible)
                {
                    mask.RowSpan(y)[x] = 255;
                    if (Math.Abs(x - 120) <= 4 && Math.Abs(y - 72) <= 18) tone = 235;
                }
                source.RowSpan(y).Slice(3 * x, 3).Fill((byte)tone);
            }

        using var output = CpuHoleRepair.Repair(source, mask);
        foreach (int x in new[] { 108, 132 })
            Assert.Equal(30, output.Image.RowSpan(Rail(x))[3 * x]);
        for (int x = 112; x <= 128; x++)
        {
            int y = Rail(x);
            Assert.InRange((int)output.Image.RowSpan(y)[3 * x], 0, 90);
            Assert.InRange((int)output.Image.RowSpan(y - 12)[3 * x], 100, 210);
            Assert.InRange((int)output.Image.RowSpan(y + 12)[3 * x], 100, 210);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void RepairDoesNotAddACutAcrossSlopingBands(int direction)
    {
        using var pixels = new ImageBuffer(253, 152, PixelType.U8C3);
        using var plane = new ImageBuffer(249, 151, PixelType.U8C1);
        using var source = new ImageBuffer(pixels, new Rectangle(7, 4, 240, 144));
        using var mask = new ImageBuffer(plane, new Rectangle(3, 5, 240, 144));
        var box = new Rectangle(26, 48, 188, 48);
        for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
            {
                int band = (x + direction * y / 2) / 21;
                int tone = band % 2 == 0 ? 193 : 43;
                if (box.Contains(x, y))
                {
                    mask.RowSpan(y)[x] = 255;
                    if (Math.Abs(y - 72) < 18 && x % 14 < 5) tone = 235;
                }
                source.RowSpan(y).Slice(3 * x, 3).Fill((byte)tone);
            }

        using var before = source.Clone();
        using var output = CpuHoleRepair.Repair(source, mask);
        Assert.InRange((int)output.Image.RowSpan(72)[3 * 126], 0, 220);
        int jumps = 0, flat = 0;
        foreach (int y in new[] { box.Top, box.Bottom })
            for (int x = box.Left; x < box.Right; x++)
            {
                // Count only places where the same stripe crosses the cut.
                int p = 3 * x;
                if (before.RowSpan(y)[p] != before.RowSpan(y - 1)[p]) continue;
                flat++;
                if (Math.Abs(output.Image.RowSpan(y)[p] - output.Image.RowSpan(y - 1)[p]) >= 36) jumps++;
            }
        Assert.True(jumps * 5 < flat, $"Introduced {jumps} sharp transitions in {flat} flat pairs.");
        for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
                if (!box.Contains(x, y))
                    Assert.True(output.Image.RowSpan(y).Slice(3 * x, 3).SequenceEqual(before.RowSpan(y).Slice(3 * x, 3)));
    }

    [Fact]
    public void AJoinAcrossTilesUsesTheSamePictureInEitherOrder()
    {
        using var picture = new ImageBuffer(280, 92, PixelType.U8C3);
        using var mask = new ImageBuffer(picture.Size, PixelType.U8C1);
        using var filled = picture.Clone();
        for (int y = 0; y < picture.Height; y++)
        for (int x = 0; x < picture.Width; x++)
        {
            byte level = Math.Abs(y - 46 + (x - 140) / 3) <= 5 ? (byte)35 : (byte)205;
            bool hidden = y is >= 39 and <= 54;
            if (hidden) mask.RowSpan(y)[x] = 255;
            picture.RowSpan(y).Slice(x * 3, 3).Fill(level);
            filled.RowSpan(y).Slice(x * 3, 3).Fill(hidden ? (byte)130 : level);
        }
        using var whole = filled.Clone();
        using var parts = filled.Clone();
        SeamBlend.Apply(picture, mask, filled, whole, new Rectangle(Point.Empty, filled.Size), default);
        // The split is in the middle of the rail. Each tile reads the immutable fill.
        SeamBlend.Apply(picture, mask, filled, parts, new Rectangle(139, 0, 141, 92), default);
        SeamBlend.Apply(picture, mask, filled, parts, new Rectangle(0, 0, 139, 92), default);
        Assert.NotEqual(filled.RowSpan(39)[140 * 3], whole.RowSpan(39)[140 * 3]);
        for (int y = 0; y < picture.Height; y++)
            Assert.True(whole.RowSpan(y).SequenceEqual(parts.RowSpan(y)));
    }

    [Fact]
    public void TiledRepairIsIdenticalWithOneOrTwoWorkers()
    {
        // The holes cross both a vertical and a horizontal grain tile boundary.
        using var source = new ImageBuffer(537, 242, PixelType.U8C3);
        using var mask = new ImageBuffer(source.Size, PixelType.U8C1);
        for (int y = 0; y < source.Height; y++)
        for (int x = 0; x < source.Width; x++)
        {
            bool hidden = x >= 13 && x < 526 && x % 33 < 21 && y % 53 is >= 8 and <= 37;
            if (hidden) mask.RowSpan(y)[x] = 255;
            var pixel = source.RowSpan(y).Slice(3 * x, 3);
            pixel[0] = (byte)(x * 19 + y * 7);
            pixel[1] = (byte)(x ^ y);
            pixel[2] = (byte)((x + y / 2) % 81 < 31 ? 215 : 63);
        }

        int saved = ParallelRows.Threads;
        try
        {
            ParallelRows.Threads = 1;
            using var serial = CpuHoleRepair.Repair(source, mask);
            Assert.True(serial.FullTiles + serial.ReducedTiles > 0);
            ParallelRows.Threads = 8;
            using var parallel = CpuHoleRepair.Repair(source, mask);
            for (int y = 0; y < source.Height; y++)
                Assert.True(serial.Image.RowSpan(y).SequenceEqual(parallel.Image.RowSpan(y)), $"Row {y}");
        }
        finally { ParallelRows.Threads = saved; }
    }
}
