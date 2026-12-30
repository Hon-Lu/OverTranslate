using System.Drawing;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class PaperBackgroundTests
{
    [Theory]
    [InlineData(255, 255)]
    [InlineData(236, 224)]
    public void Horizontal_caption_leaves_the_frame_and_the_cream_paper_intact(int light, int blue)
    {
        var paper = Color.FromArgb(light, light, blue);
        var ink = Color.FromArgb(32, 34, 42);
        using var page = new Bitmap(320, 120);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(paper);
            using var pen = new Pen(ink, 2);
            g.DrawRectangle(pen, 28, 26, 264, 47);
            // Two isolated indicators inside the frame, level with the
            // centre of the row. Neither belongs to the lettering.
            using var brush = new SolidBrush(ink);
            g.FillRectangle(brush, 35, 50, 2, 5);
            g.FillRectangle(brush, 282, 51, 3, 3);
        }
        using var empty = (Bitmap)page.Clone();
        using (var g = Graphics.FromImage(page))
        {
            using var brush = new SolidBrush(ink);
            for (int x = 41; x < 280; x += 24)
            {
                g.FillRectangle(brush, x, 38, 15, 3);
                g.FillRectangle(brush, x + 6, 41, 3, 27);
                g.FillRectangle(brush, x, 53, 16, 3);
            }
        }
        var line = new TranslatedBlock("字幕", "誰會先到車站？", new(33, 37.25, 254, 30.5));
        using var output = RealtimeCpuBackground.Repair(page, [line]);
        for (int y = 0; y < page.Height; y++)
            for (int x = 0; x < page.Width; x++)
                Assert.Equal(empty.GetPixel(x, y).ToArgb(), output.GetPixel(x, y).ToArgb());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UprightColumnKeepsBubbleAndErasesAllInk(bool negative)
    {
        using var page = new Bitmap(161, 213);
        var ink = negative ? Color.White : Color.Black;
        var paper = negative ? Color.Black : Color.White;
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(paper);
            using var pen = new Pen(ink, 2);
            g.DrawEllipse(pen, 34, 19, 92, 170);
        }
        using var original = (Bitmap)page.Clone();
        using (var g = Graphics.FromImage(page))
        {
            using var brush = new SolidBrush(ink);
            for (int y = 41; y < 155; y += 23)
            {
                g.FillRectangle(brush, 74, y, 4, 18);
                g.FillRectangle(brush, 68, y + 4, 17, 4);
            }
            g.FillRectangle(brush, 84, 160, 3, 3);
        }
        var group = new TranslatedBlock("文", "字", new(42, 29, 76, 148), RenderGlyphHeight: 23);
        using var output = RealtimeCpuBackground.Repair(page, [group]);
        Assert.Equal(ink.ToArgb(), page.GetPixel(75, 45).ToArgb());
        for (int y = 0; y < page.Height; y++)
            for (int x = 0; x < page.Width; x++)
                Assert.Equal(original.GetPixel(x, y).ToArgb(), output.GetPixel(x, y).ToArgb());
    }
}
