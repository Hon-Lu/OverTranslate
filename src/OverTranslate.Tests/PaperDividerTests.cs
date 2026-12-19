using System.Drawing;
using System.Drawing.Imaging;
using OverTranslate.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public sealed class PaperDividerTests
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(4, true)]
    [InlineData(6, false)]
    public void HorizontalInkAboveAPanelDoesNotPullThePictureOntoThePage(int gap, bool across)
    {
        using var input = new Bitmap(424, 112, PixelFormat.Format24bppRgb);
        int split = 48 + gap;
        using (var g = Graphics.FromImage(input))
        {
            g.Clear(Color.White);
            g.FillRectangle(Brushes.LightGray, 4, split, 140, 58);
            g.FillRectangle(Brushes.Black, 4, split, 412, 2);
            g.FillRectangle(Brushes.Black, 144, split, 272, 58);
            g.FillRectangle(Brushes.White, 332, split, 9, 58);
            for (int x = 16; x < 390; x += 27)
            {
                g.FillRectangle(Brushes.Black, x + 7, 18, 4, 30);
                g.FillRectangle(Brushes.Black, x, 25 + x % 7 * 2, 21, 3);
                g.FillRectangle(Brushes.Black, x + 15, 20, 3, 27);
            }
        }
        var area = new Rect(13, 16, 397, 32);
        var line = new TranslatedBlock("heading", "標題", area, [area]) { RunsAcross = across };
        using var repaired = RealtimeCpuBackground.Repair(input, [line]);
        for (int y = 14; y < split + 4; y++)
            for (int x = 9; x < 414; x++)
                Assert.Equal((y < split ? Color.White : input.GetPixel(x, y)).ToArgb(), repaired.GetPixel(x, y).ToArgb());
    }

    [Theory]
    [InlineData("no gap")]
    [InlineData("coloured art")]
    [InlineData("side border")]
    [InlineData("crossing line")]
    [InlineData("no panel")]
    [InlineData("next text row")]
    [InlineData("tilted")]
    public void Direct_paper_fill_requires_an_isolated_neutral_line_and_a_separate_panel(string obstacle)
    {
        using var image = new ImageBuffer(256, 80, PixelType.U8C3);
        for (int y = 0; y < image.Height; y++) image.RowSpan(y).Fill(255);
        for (int y = 17; y < 42; y++)
            for (int x = 28; x < 220; x += 13)
                image.RowSpan(y).Slice(3 * x, 9).Clear();

        if (obstacle == "next text row")
        {
            // Many adjacent capitals can darken most of one scanline at once.
            for (int x = 20; x < 225; x += 19) image.RowSpan(45).Slice(3 * x, 39).Clear();
        }
        else if (obstacle != "no panel")
            image.RowSpan(obstacle == "no gap" ? 42 : 45).Clear();
        if (obstacle == "side border") image.RowSpan(20).Slice(0, 84).Clear();
        if (obstacle == "coloured art") image.RowSpan(23)[3 * 50] = 0;
        if (obstacle == "crossing line") image.RowSpan(24).Slice(3 * 120, 3 * 71).Clear();

        var line = new CpuTextRegion(22, 15, 208, 27, null, obstacle == "tilted"
            ? [[new(22, 16), new(230, 14), new(230, 41), new(22, 43)]] : null);
        using var original = image.Clone();
        using var mask = CpuTextMask.Prepare(image, [line]);
        for (int y = 0; y < image.Height; y++)
            Assert.True(original.RowSpan(y).SequenceEqual(image.RowSpan(y)));
    }
}
