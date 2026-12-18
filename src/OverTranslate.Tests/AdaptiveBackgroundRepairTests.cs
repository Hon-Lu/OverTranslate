using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class AdaptiveBackgroundRepairTests
{
    [Fact]
    public void PrepareRejectsSingleChannelScratchBeforeTracing()
    {
        using var gray = new ImageBuffer(96, 160, PixelType.U8C1);
        Assert.Throws<ArgumentException>(() => CpuTextMask.Prepare(gray, [new(20, 12, 32, 110, 22)]));
    }

    [Fact]
    public void PrepareHonoursCancellationBeforeWritingToScratch()
    {
        using var frame = ImageBuffer.Solid(new Size(96, 160), 240, 240, 240);
        var token = new CancellationToken(canceled: true);
        var error = Assert.Throws<OperationCanceledException>(() =>
            CpuTextMask.Prepare(frame, [new(20, 12, 32, 110, 22)], token));
        Assert.Equal(token, error.CancellationToken);
        for (int y = 0; y < frame.Height; y++)
            Assert.Equal(-1, frame.RowSpan(y).IndexOfAnyExcept((byte)240));
    }

    [Fact]
    public void TileDecisionMatchesChamferOnStridedMasksAndFrameEdges()
    {
        var rng = new Random(85461);
        for (int i = 0; i < 250; i++)
        {
            int width = rng.Next(1, 185), height = rng.Next(1, 110);
            using var parent = new ImageBuffer(width + 8, height + 7, PixelType.U8C1);
            using var mask = new ImageBuffer(parent, new Rectangle(2, 4, width, height));
            for (int n = 0; n < 15; n++)
            {
                int x = rng.Next(width), w = rng.Next(1, Math.Min(25, width - x) + 1);
                int y = rng.Next(height), h = rng.Next(1, Math.Min(22, height - y) + 1);
                for (int j = y; j < y + h; j++) mask.RowSpan(j).Slice(x, w).Fill(255);
            }
            using var field = DistanceTransform.Chamfer3(mask);
            for (int y = 0; y < height; y += 11)
                for (int x = 0; x < width; x += 13)
                {
                    var block = new Rectangle(x, y, Math.Min(13, width - x), Math.Min(11, height - y));
                    using var tile = new ImageBuffer(field, block);
                    Assert.Equal(Statistics.MinMax(tile).Max > 5, CpuHoleRepair.HasDeepPixel(mask, block));
                }
        }
    }

    [Fact]
    public void TintedBalloonRestoresLocalColourAndKeepsItsOutline()
    {
        using var page = new Bitmap(201, 241);
        using var paper = new SolidBrush(Color.FromArgb(248, 216, 187));
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.Gray);
            g.FillEllipse(paper, 52, 22, 96, 196);
            using var pen = new Pen(Color.Black, 3);
            g.DrawEllipse(pen, 52, 22, 96, 196);
            for (int y = 48; y < 180; y += 28)
            {
                g.FillRectangle(Brushes.Black, 92, y, 5, 21);
                g.FillRectangle(Brushes.Black, 85, y + 6, 23, 4);
            }
        }
        var block = new TranslatedBlock("語", "文", new(80, 38, 66, 165), RenderGlyphHeight: 30);
        using var b = RealtimeCpuBackground.Repair(page, [block]);
        Assert.Equal(paper.Color.ToArgb(), b.GetPixel(94, 51).ToArgb());
        Assert.Equal(Color.Black.ToArgb(), b.GetPixel(148, 120).ToArgb());
        Assert.Equal(Color.Black.ToArgb(), page.GetPixel(94, 51).ToArgb());
    }

    [Fact]
    public void UprightColumnDoesNotFlattenAnIllustrationEnteringFromBelow()
    {
        using var page = new Bitmap(200, 260);
        using (var g = Graphics.FromImage(page))
        {
            g.Clear(Color.White);
            g.DrawRectangle(Pens.Black, 37, 11, 124, 223);
            for (int y = 41; y < 157; y += 22)
            {
                g.FillRectangle(Brushes.Black, 83, y, 4, 17);
                g.FillRectangle(Brushes.Black, 77, y + 6, 14, 3);
            }
            g.FillEllipse(Brushes.Black, 104, 183, 54, 76);
            g.FillRectangle(Brushes.White, 125, 207, 8, 6);
        }
        var block = new TranslatedBlock("語", "文", new(48, 28, 102, 184), RenderGlyphHeight: 23);
        using var b = RealtimeCpuBackground.Repair(page, [block]);
        Assert.Equal(Color.White.ToArgb(), b.GetPixel(85, 43).ToArgb());
        Assert.Equal(Color.Black.ToArgb(), b.GetPixel(124, 192).ToArgb());
        Assert.Equal(Color.White.ToArgb(), b.GetPixel(126, 210).ToArgb());
    }
}
