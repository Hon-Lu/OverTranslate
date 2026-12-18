using System.Drawing;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class KeylineBackgroundTests
{
    [Fact]
    public void WhiteOutlineFillingTheColumnIsNotBubblePaper()
    {
        using var frame = new Bitmap(159, 211);
        var gray = Color.FromArgb(140, 140, 140);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(gray);
            g.FillRectangle(Brushes.White, 67, 45, 26, 126);
            for (int y = 50; y < 161; y += 22)
            {
                g.FillRectangle(Brushes.Black, 77, y, 3, 14);
                g.FillRectangle(Brushes.Black, 71, y + 4, 15, 3);
            }
        }
        var block = new TranslatedBlock("語", "文", new(66, 44, 28, 128), RenderGlyphHeight: 20);
        using var b = RealtimeCpuBackground.Repair(frame, [block]);
        for (int y = 45; y < 171; y++)
            for (int x = 67; x < 93; x++)
                Assert.InRange(b.GetPixel(x, y).R, 136, 144);
    }
}
