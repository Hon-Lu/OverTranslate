using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class InkGapsTests
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void CompletesOnlyMissingPixelsOfPartlyCoveredShadowCells(int step, bool sides)
    {
        using var source = ImageBuffer.Solid(new Size(50 * step, 14 * step), 126, 84, 31);
        using var mask = new ImageBuffer(source.Size, PixelType.U8C1);
        DrawPixelLine(source, mask, step, sides);
        using var expected = mask.Clone();
        for (int letter = 0; letter < 6; letter++)
            mask.RowSpan(11 * step - 1).Slice((8 + letter * 7) * step, step).Clear();

        InkGaps.Add(source, mask, [PixelLine(source)], default);
        AssertSame(expected, mask);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AShadowDirectlyBelowAStrokeNeedsTheSameOffsetAlongTheWholeLine(bool continuous)
    {
        const int step = 3, x = 4 * step, y = 11 * step - 1;
        using var source = ImageBuffer.Solid(new Size(50 * step, 14 * step), 126, 84, 31);
        using var mask = new ImageBuffer(source.Size, PixelType.U8C1);
        DrawPixelLine(source, mask, step, true);
        mask.RowSpan(y)[x] = 0;
        if (!continuous) source.RowSpan(y).Slice(3 * (x + 7 * step), 3).Fill(112);

        InkGaps.Add(source, mask, [PixelLine(source)], default);
        Assert.Equal(continuous ? 255 : 0, mask.RowSpan(y)[x]);
    }

    [Fact]
    public void TheFinalRepairCoversTheLastRowOfASharpShadowOnADarkBackground()
    {
        const int step = 4;
        using var source = ImageBuffer.Solid(new Size(50 * step, 14 * step), 88, 16, 16);
        using var mask = new ImageBuffer(source.Size, PixelType.U8C1);
        DrawPixelLine(source, mask, step, false);
        using var frame = new Bitmap(source.Width, source.Height);
        for (int y = 0; y < source.Height; y++)
        {
            var row = source.RowSpan(y);
            for (int x = 0; x < source.Width; x++)
                frame.SetPixel(x, y, Color.FromArgb(row[x * 3 + 2], row[x * 3 + 1], row[x * 3]));
        }

        var block = PixelLine(source) with { RenderGlyphHeight = 6 * step };
        using var repaired = RealtimeCpuBackground.Repair(frame, [block]);
        for (int x = 0; x < source.Width; x++)
            Assert.InRange(repaired.GetPixel(x, 11 * step - 1).B, 80, 96);
    }

    [Theory]
    [InlineData("rule")]
    [InlineData("tinted")]
    [InlineData("unmasked")]
    [InlineData("different-offset")]
    [InlineData("other-line")]
    public void ABlackEdgeOrIsolatedSpotIsNotProofOfAShadow(string situation)
    {
        const int step = 3, x = 8 * step, y = 11 * step - 1;
        using var source = ImageBuffer.Solid(new Size(50 * step, 14 * step), 126, 84, 31);
        using var mask = new ImageBuffer(source.Size, PixelType.U8C1);
        DrawPixelLine(source, mask, step, false);
        mask.RowSpan(y).Slice(x, step).Clear();
        var block = PixelLine(source);
        switch (situation)
        {
            case "rule":
                source.RowSpan(y).Fill(12);
                break;
            case "tinted":
                source.RowSpan(y)[3 * x] = 48;
                break;
            case "unmasked":
                for (int i = 1; i < step; i++) mask.RowSpan(y - i).Slice(x, step).Clear();
                break;
            case "different-offset":
                source.RowSpan(y).Slice((x + 7 * step) * 3, step * 3).Fill(112);
                break;
            case "other-line":
                block = block with { SourceLineBounds = [new Rect(0, 0, source.Width, y - step)] };
                break;
        }

        using var before = mask.Clone();
        InkGaps.Add(source, mask, [block], default);
        AssertSame(before, mask);
    }

    private static void DrawPixelLine(ImageBuffer source, ImageBuffer mask, int step, bool sides)
    {
        string[] letters = ["###.", "#..#", "#..#", "###.", "#...", "#...", "####"];
        for (int pass = 3; pass >= 0; pass--)
        {
            if (!sides && pass is 1 or 2) continue;
            for (int i = 0; i < 6; i++)
                for (int row = 0; row < letters.Length; row++)
                    for (int col = 0; col < letters[row].Length; col++)
                    {
                        if (letters[row][col] == '.') continue;
                        int x = (4 + i * 7 + col + (pass & 1)) * step;
                        int y = (3 + row + (pass >> 1)) * step;
                        for (int v = y; v < y + step; v++)
                        {
                            source.RowSpan(v).Slice(3 * x, 3 * step).Fill(pass == 0 ? (byte)232 : (byte)12);
                            mask.RowSpan(v).Slice(x, step).Fill(255);
                        }
                    }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FillsASmallHoleSurroundedByRepeatedColouredStrokes(bool cool)
    {
        using var source = ImageBuffer.Solid(new Size(180, 36), 20, 24, 29);
        using var mask = new ImageBuffer(source.Size, PixelType.U8C1);
        DrawDenseLine(source, mask, cool);
        using var expected = mask.Clone();
        for (int y = 15; y < 21; y++) mask.RowSpan(y).Slice(88, 5).Clear();

        InkGaps.Add(source, mask, [DenseLine], default);
        AssertSame(expected, mask);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("icon")]
    [InlineData("frame")]
    [InlineData("backdrop")]
    [InlineData("isolated")]
    [InlineData("hidden")]
    [InlineData("pending")]
    public void LeavesOpenGapsFramesAndUnrelatedColourAlone(string situation)
    {
        using var source = ImageBuffer.Solid(new Size(180, 36), 20, 24, 29);
        using var mask = new ImageBuffer(source.Size, PixelType.U8C1);
        DrawDenseLine(source, mask, false, situation == "icon");
        for (int y = 15; y < 21; y++) mask.RowSpan(y).Slice(88, 5).Clear();
        var block = DenseLine;
        switch (situation)
        {
            case "open":
                for (int i = 1; i <= 9; i++) mask.RowSpan(15 - i)[88 - i] = 0;
                break;
            case "frame":
            case "backdrop":
                int row = situation == "frame" ? 31 : 10;
                for (int x = 50; x <= 130; x++) Paint(source, x, row, false);
                break;
            case "isolated":
                for (int y = 0; y < mask.Height; y++) mask.RowSpan(y)[110..].Clear();
                break;
            case "hidden":
                block = block with { Hidden = true };
                break;
            case "pending":
                block = block with { TranslatedText = " " };
                break;
        }

        using var before = mask.Clone();
        InkGaps.Add(source, mask, [block], default);
        AssertSame(before, mask);
    }

    private static void DrawDenseLine(ImageBuffer source, ImageBuffer mask, bool cool, bool icon = false)
    {
        for (int y = 9; y < 27; y++)
        {
            int radius = icon ? 7 : 5 + y / 3 % 3;
            for (int x = 15; x < 165; x++)
            {
                if (Math.Abs(x - 90) > radius && (Math.Abs(x - 90) < 20 || x % 10 > 3)) continue;
                Paint(source, x, y, cool);
                mask.RowSpan(y)[x] = 255;
            }
        }
    }

    private static void Paint(ImageBuffer source, int x, int y, bool cool)
    {
        var pixel = source.RowSpan(y).Slice(3 * x, 3);
        pixel[0] = cool ? (byte)190 : (byte)10;
        pixel[1] = (byte)(110 + y % 15);
        pixel[2] = cool ? (byte)10 : (byte)190;
    }

    private static TranslatedBlock DenseLine => new("Source text", "譯文", new Rect(0, 8, 180, 20));

    private static TranslatedBlock PixelLine(ImageBuffer image) =>
        new("Source text", "譯文", new Rect(0, 0, image.Width, image.Height));

    private static void AssertSame(ImageBuffer expected, ImageBuffer actual)
    {
        for (int y = 0; y < expected.Height; y++)
            Assert.True(expected.RowSpan(y).SequenceEqual(actual.RowSpan(y)), $"Unexpected mask change at y={y}");
    }
}
