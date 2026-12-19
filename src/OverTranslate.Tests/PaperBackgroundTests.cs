using System.Drawing;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class PaperBackgroundTests
{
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
