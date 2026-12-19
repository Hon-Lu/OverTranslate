using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class PartitionBackgroundTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, -1)]
    [InlineData(true, -1)]
    public void StridedTiltedPanelKeepsBothColoursAndItsDivider(bool vertical, int sign)
    {
        int w = vertical ? 120 : 268, h = vertical ? 268 : 120;
        using var storage = new ImageBuffer(w + 7, h + 12, PixelType.U8C3);
        using var plane = new ImageBuffer(w + 14, h + 8, PixelType.U8C1);
        using var src = new ImageBuffer(storage, new Rectangle(4, 6, w, h));
        using var mask = new ImageBuffer(plane, new Rectangle(3, 1, w, h));
        var box = vertical ? new Rectangle(37, 44, 46, 180) : new Rectangle(44, 37, 180, 46);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double delta = (vertical ? x : y) - 60 - sign * ((vertical ? y : x) - 134) / 8.0;
                double a = Math.Clamp(-delta - 2.25, 0, 1);
                double b = Math.Clamp(delta - 2.25, 0, 1);
                src.RowSpan(y).Slice(3 * x, 3).Fill((byte)Math.Round(a * 31 + b * 103 + (1 - a - b) * 228));
            }
        using var truth = src.Clone();
        for (int y = box.Top; y < box.Bottom; y++)
        {
            src.RowSpan(y).Slice(3 * box.Left, 3 * box.Width).Fill(255);
            mask.RowSpan(y).Slice(box.Left, box.Width).Fill(255);
        }
        using var result = CpuHoleRepair.Repair(src, mask);
        for (int y = 0; y < h; y++)
            Assert.True(result.Image.RowSpan(y).SequenceEqual(truth.RowSpan(y)), $"row {y}");

        src.RowSpan(h / 2).Slice(w / 2 * 3, 3).Clear();
        mask.RowSpan(h / 2)[w / 2] = 0;
        using var blocked = PartitionLine.TryRepair(src, mask, box, default);
        Assert.Null(blocked);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => CpuHoleRepair.Repair(src, mask, cancelled.Token));
    }

    [Fact]
    public void ALongRuleBetweenIdenticalPanelsIsAmbiguous()
    {
        using var src = ImageBuffer.Solid(new Size(320, 120), 32, 45, 80);
        using var mask = new ImageBuffer(src.Size, PixelType.U8C1);
        var box = new Rectangle(80, 40, 160, 40);
        for (int x = 0; x < src.Width; x++)
        {
            int cy = 60 + (x - 160) / 8;
            for (int y = cy - 2; y <= cy + 2; y++) src.RowSpan(y).Slice(3 * x, 3).Fill(228);
        }
        for (int y = box.Top; y < box.Bottom; y++)
            mask.RowSpan(y).Slice(box.Left, box.Width).Fill(255);
        using var tilted = PartitionLine.TryRepair(src, mask, box, default);
        Assert.Null(tilted);
    }
}
