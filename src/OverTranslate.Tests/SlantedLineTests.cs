using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class SlantedLineTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, -1)]
    [InlineData(true, 1)]
    [InlineData(true, -1)]
    public void JoinOnlyWhereTheExposedMiddleAgrees(bool vertical, int sign)
    {
        int width = vertical ? 120 : 260, height = vertical ? 260 : 120;
        using var image = ImageBuffer.Solid(new Size(width + 20, height + 20), 42, 42, 42);
        using var plane = new ImageBuffer(width + 8, height + 8, PixelType.U8C1);
        using var source = new ImageBuffer(image, new Rectangle(6, 8, width, height));
        using var mask = new ImageBuffer(plane, new Rectangle(3, 4, width, height));
        var box = vertical ? new Rectangle(36, 40, 48, 180) : new Rectangle(40, 36, 180, 48);
        for (int t = 0; t < 120; t++)
        {
            int center = 130 + sign * (t - 60) / 2;
            for (int u = center - 1; u <= center + 1; u++)
                source.RowSpan(vertical ? u : t).Slice((vertical ? t : u) * 3, 3).Fill(230);
            if (t < 36 || t >= 84 || t is >= 55 and <= 65) continue;
            for (int u = 40; u < 220; u++)
                mask.RowSpan(vertical ? u : t)[vertical ? t : u] = 255;
        }

        int x = vertical ? 44 : 130 - sign * 8, y = vertical ? 130 - sign * 8 : 44;
        using var repaired = ImageBuffer.Solid(source.Size, 42, 42, 42);
        SlantedLine.Apply(source, mask, repaired, box, default);
        Assert.Equal(230, repaired.RowSpan(y)[x * 3]);

        for (int t = 57; t <= 63; t++)
            for (int u = 120; u <= 140; u++)
                source.RowSpan(vertical ? u : t).Slice((vertical ? t : u) * 3, 3).Fill(42);
        using var blocked = ImageBuffer.Solid(source.Size, 42, 42, 42);
        SlantedLine.Apply(source, mask, blocked, box, default);
        Assert.Equal(42, blocked.RowSpan(y)[x * 3]);
    }
}
