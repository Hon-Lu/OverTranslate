using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class OutlineBackgroundTests
{
    [Theory]
    [InlineData(false, 6, 0, true)]
    [InlineData(true, 6, 0, true)]
    [InlineData(false, 2, 0, false)]
    [InlineData(false, 6, 6, false)]
    [InlineData(true, 6, 6, false)]
    public void LineEdgeOnlyExtendsARegularEllipsis(bool mirror, int count, int offset, bool expected)
    {
        const int width = 320;
        using var source = ImageBuffer.Solid(new Size(width, 100), 28, 28, 28);
        int X(int x) => mirror ? width - 1 - x : x;
        void Dot(int x, int cy)
        {
            for (int y = cy - 3; y <= cy + 3; y++)
                for (int dx = -3; dx <= 3; dx++)
                    if (dx * dx + (y - cy) * (y - cy) <= 9)
                        source.RowSpan(y).Slice(3 * X(x + dx), 3).Fill(253);
        }

        for (int i = 0; i < count; i++) Dot(219 - 16 * i, 50);
        Dot(235, 50 + offset);
        using var mask = CpuTextMask.Build(source, [new CpuTextRegion(mirror ? 94 : 38, 27, 188, 46, null)]);
        Assert.Equal(expected, mask.RowSpan(50 + offset)[X(235)] != 0);
        for (int y = 0; y < 100; y++)
            for (int x = 241; x < width; x++)
                Assert.Equal((byte)0, mask.RowSpan(y)[X(x)]);
    }
}
