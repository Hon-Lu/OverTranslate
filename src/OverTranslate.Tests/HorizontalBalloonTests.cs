using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public sealed class HorizontalBalloonTests
{
    private static ImageBuffer Paper(int rx, int ry, byte outside, byte tone = 255, bool square = false)
    {
        var page = ImageBuffer.Solid(new Size(256, 224), outside, outside, outside);
        for (int y = 0; y < page.Height; y++)
        for (int x = 0; x < page.Width; x++)
        {
            int dx = Math.Abs(x - 128), dy = Math.Abs(y - 112);
            bool Inside(int inset) => square
                ? dx < rx - inset && dy < ry - inset
                : (double)(dx * dx) / ((rx - inset) * (rx - inset)) +
                    (double)(dy * dy) / ((ry - inset) * (ry - inset)) < 1;
            if (Inside(0)) page.RowSpan(y).Slice(x * 3, 3).Fill(Inside(3) ? tone : (byte)16);
        }
        return page;
    }

    // Detached strokes with two stems. The first stem can meet a wall.
    private static void Print(ImageBuffer page, int left, int y, int count)
    {
        for (int j = 0; j < count; j++)
        for (int dy = -8; dy <= 8; dy++)
        {
            int x = left + j * 19;
            var row = page.RowSpan(y + dy);
            row.Slice(x * 3, 9).Clear();
            row.Slice((x + 11) * 3, 9).Clear();
            if (Math.Abs(dy) <= 1) row.Slice(x * 3, 42).Clear();
        }
    }

    [Theory]
    [InlineData(163)]
    [InlineData(255)]
    public void FourLinesPreserveBothArcsEvenWhenOnlyTheOuterRowsReachThem(byte outside)
    {
        using var plain = Paper(76, 99, outside);
        using var page = plain.Clone();
        Print(page, 103, 73, 3);
        Print(page, 93, 99, 4);
        Print(page, 84, 125, 5);
        Print(page, 84, 151, 5);

        using var mask = CpuTextMask.Prepare(page, [
            new(72, 29, 112, 57, 20), new(72, 86, 112, 26, 20),
            new(72, 112, 112, 26, 20), new(72, 138, 112, 57, 20),
        ]);
        Assert.Equal(0, Statistics.CountNonZero(mask));
        for (int y = 0; y < page.Height; y++)
            Assert.True(plain.RowSpan(y).SequenceEqual(page.RowSpan(y)));
    }

    [Theory]
    [InlineData(108, 163)]
    [InlineData(108, 255)]
    [InlineData(86, 163)]
    [InlineData(86, 255)]
    public void PreserveAClosedOutlineWithoutRetainingTheFirstLetter(int radius, byte outside)
    {
        using var plain = Paper(radius, 40, outside);
        using var page = plain.Clone();
        Print(page, 46, 112, 8);
        using var mask = CpuTextMask.Prepare(page, [new(29, 88, 198, 48, 22)]);
        Assert.Equal(0, Statistics.CountNonZero(mask));
        int lost = 0, left = 0;
        for (int y = 0; y < page.Height; y++)
        for (int x = 0; x < page.Width; x++)
        {
            int before = plain.RowSpan(y)[x * 3], after = page.RowSpan(y)[x * 3];
            if (before < 40 && after > 200) lost++;
            if (before > 200 && after < 40) left++;
        }
        Assert.InRange(lost, 0, 2);
        Assert.InRange(left, 0, 2);
    }

    [Theory]
    [InlineData("tinted")]
    [InlineData("panel")]
    [InlineData("dark")]
    [InlineData("tilted")]
    public void UncertainRowsStillUseTheNormalMask(string surface)
    {
        using var page = Paper(108, 40, surface == "dark" ? (byte)8 : (byte)163,
            surface == "tinted" ? (byte)212 : (byte)255, square: surface == "panel");
        Print(page, 46, 112, 8);
        using var original = page.Clone();
        var line = new CpuTextRegion(29, 88, 198, 48, 22, surface == "tilted"
            ? [[new(35, 87), new(218, 95), new(218, 137), new(35, 129)]] : null);
        using var mask = CpuTextMask.Prepare(page, [line]);
        Assert.True(Statistics.CountNonZero(mask) > 0);
        for (int y = 0; y < page.Height; y++)
            Assert.True(original.RowSpan(y).SequenceEqual(page.RowSpan(y)));
    }
}
