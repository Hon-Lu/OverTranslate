using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class PaleOutlineTests
{
    [Fact]
    public void TouchingRowsStillCoverTheWhiteRimWithoutTakingTheDivider()
    {
        using var source = ImageBuffer.Solid(new Size(296, 164), 238, 238, 238);
        for (int row = 0; row < 2; row++)
        {
            for (int j = 0; j < 8; j++)
            {
                int x = 38 + j * 28, top = 30 + row * 64;
                for (int y = top - 4; y < top + 36; y++)
                {
                    source.RowSpan(y).Slice((x - 4) * 3, 24 * 3).Fill(254);
                    if (y >= top && y < top + 32)
                        source.RowSpan(y).Slice(x * 3, 16 * 3).Fill(36);
                }
            }
        }
        source.RowSpan(78).Fill(251);
        CpuTextRegion a = new(26, 14, 242, 64, 39), b = a with { Y = 78 };
        using var mask = CpuTextMask.Prepare(source, [a, b]);
        using var reverse = CpuTextMask.Prepare(source, [b, a]);
        for (int y = 0; y < source.Height; y++)
            Assert.True(mask.RowSpan(y).SequenceEqual(reverse.RowSpan(y)));
        for (int j = 0; j < 8; j++)
        {
            int center = 46 + j * 28;
            foreach (int y in new[] { 26, 65, 90, 129 }) Assert.NotEqual(0, mask.RowSpan(y)[center]);
            Assert.Equal(0, mask.RowSpan(78)[center]);
        }
    }
}
