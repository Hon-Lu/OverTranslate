using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class StripBackgroundTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlignedShadeBoundaryCanCrossAShortGap(bool down)
    {
        int w = down ? 224 : 96, h = down ? 96 : 224;
        var box = down ? new Rectangle(44, 28, 136, 40) : new Rectangle(28, 44, 40, 136);
        using var storage = new ImageBuffer(w + 7, h + 12, PixelType.U8C3);
        using var plane = new ImageBuffer(w + 14, h + 8, PixelType.U8C1);
        using var src = new ImageBuffer(storage, new Rectangle(4, 6, w, h));
        using var mask = new ImageBuffer(plane, new Rectangle(3, 1, w, h));
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                byte shade = (byte)(((down ? x : y) >= 112 ? 45 : 194) + (down ? y : x) / 2);
                src.RowSpan(y).Slice(3 * x, 3).Fill(shade);
                if (box.Contains(x, y)) mask.RowSpan(y)[x] = 255;
            }
        using var dst = ImageBuffer.Solid(src.Size, 128, 128, 128);
        StripBridge.Apply(src, mask, dst, box, default);
        Assert.InRange((int)dst.RowSpan(h / 2)[w / 2 * 3], 67, 71);
        Assert.Equal(128, dst.RowSpan(0)[0]);
        Assert.Equal(128, dst.RowSpan(w > h ? 10 : 112)[3 * (w > h ? 112 : 10)]);

        // A visible interruption disproves continuity for this column.
        int midX = down ? 112 : 35, midY = down ? 35 : 112;
        src.RowSpan(midY).Slice(3 * midX, 3).Fill(255);
        mask.RowSpan(midY)[midX] = 0;
        using var unchanged = ImageBuffer.Solid(src.Size, 128, 128, 128);
        StripBridge.Apply(src, mask, unchanged, box, default);
        Assert.Equal(128, unchanged.RowSpan(h / 2)[w / 2 * 3]);
    }
}
