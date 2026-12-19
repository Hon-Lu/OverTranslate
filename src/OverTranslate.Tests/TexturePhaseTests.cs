using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class TexturePhaseTests
{
    [Fact]
    public void ClippedDiagonalScreenDoesNotBecomeHorizontalRules()
    {
        // The pitch is close to five pixels. Sampling along just one axis
        // can make the dots behind a vertical caption look like lines.
        var hole = new Rectangle(34, 32, 49, 92);
        using var src = new ImageBuffer(117, 156, PixelType.U8C3);
        using var mask = new ImageBuffer(src.Size, PixelType.U8C1);
        const double omega = Math.Tau * .18173;
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                double tone = 251 + 157 * Math.Cos(omega * (x + y) + .8)
                    + 169 * Math.Sin(omega * (x - y) - .2);
                src.RowSpan(y).Slice(x * 3, 3).Fill((byte)Math.Clamp(tone, 19, 241));
            }
        using var expected = src.Clone();
        for (int y = hole.Top; y < hole.Bottom; y++)
        {
            src.RowSpan(y).Slice(hole.Left * 3, hole.Width * 3).Fill(255);
            mask.RowSpan(y).Slice(hole.Left, hole.Width).Fill(255);
        }
        using var output = CpuHoleRepair.Repair(src, mask);
        long error = 0;
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
                for (int c = 3 * x; c < 3 * x + 3; c++)
                {
                    byte got = output.Image.RowSpan(y)[c];
                    byte want = expected.RowSpan(y)[c];
                    if (hole.Contains(x, y)) error += Math.Abs(got - want);
                    else Assert.Equal(want, got);
                }
        Assert.True(error < 3L * hole.Width * hole.Height, $"Absolute error was {error}.");
        Assert.Equal(255, src.RowSpan(hole.Top)[hole.Left * 3]);
    }
}
