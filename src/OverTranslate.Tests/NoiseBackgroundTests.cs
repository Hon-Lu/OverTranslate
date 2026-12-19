using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class NoiseBackgroundTests
{
    [Fact]
    public void OneLevelPerturbationDoesNotCollapseARepeatedHalftone()
    {
        using var src = new ImageBuffer(224, 120, PixelType.U8C3);
        using var mask = new ImageBuffer(src.Size, PixelType.U8C1);
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                int dx = x % 6 - 3, dy = y % 6 - 3;
                src.RowSpan(y).Slice(3 * x, 3).Fill((byte)(dx * dx + dy * dy <= 2 ? 95 : 226));
            }
        var hole = new Rectangle(46, 40, 132, 38);
        using var truth = src.Clone();
        for (int y = hole.Top; y < hole.Bottom; y++)
        {
            src.RowSpan(y).Slice(hole.Left * 3, hole.Width * 3).Fill(0);
            mask.RowSpan(y).Slice(hole.Left, hole.Width).Fill(255);
        }
        src.RowSpan(hole.Top - 1)[68 * 3]++;
        using var result = CpuHoleRepair.Repair(src, mask);
        int error = 0;
        for (int y = hole.Top; y < hole.Bottom; y++)
            for (int c = hole.Left * 3; c < hole.Right * 3; c++)
                error += Math.Abs(result.Image.RowSpan(y)[c] - truth.RowSpan(y)[c]);
        Assert.InRange(error, 0, hole.Height);
    }
}
