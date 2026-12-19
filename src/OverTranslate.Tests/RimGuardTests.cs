using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class RimGuardTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACommonBaselineDoesNotTurnSeparateOutlinesIntoASolidPlate(bool plate)
    {
        using var src = ImageBuffer.Solid(new Size(304, 120), 146, 146, 146);
        // Ten glyphs, with edges on the same baseline but gaps between
        // their rounded feet. A rectangular plate covers the gaps.
        const int bottom = 76;
        for (int j = 0; j < 10; j++)
        {
            int left = 42 + 22 * j;
            int top = 38 + (j % 3) * 4;
            for (int y = top - 9; y < bottom + 9; y++)
            {
                int gap = y < top || y >= bottom ? 6 : 9;
                if (y == bottom + 8 || y == top - 9) gap = 2;
                for (int dx = -gap; dx < 10 + gap; dx++)
                {
                    int shade = y >= top && y < bottom && dx >= 0 && dx < 10 ? 251 : 18;
                    src.RowSpan(y).Slice((left + dx) * 3, 3).Fill((byte)shade);
                }
            }
        }
        if (plate)
            for (int y = bottom; y < bottom + 9; y++)
                src.RowSpan(y).Slice(34 * 3, 224 * 3).Fill(18);
        using var mask = CpuTextMask.Build(src, [new CpuTextRegion(42, 38, 208, 38, null)]);
        int covered = 0;
        for (int j = 0; j < 10; j++)
            if (mask.RowSpan(bottom + 8)[47 + 22 * j] != 0) covered++;
        Assert.Equal(plate ? 0 : 10, covered);
    }
}
