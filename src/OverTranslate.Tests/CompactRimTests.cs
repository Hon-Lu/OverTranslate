using System.Drawing;
using System.Drawing.Drawing2D;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class CompactRimTests
{
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    [InlineData(true, 5)]
    public void TheRimOfSmallCaptionsIsNotLeftAsAnInpaintDonor(bool inverse, int radius)
    {
        using var frame = new Bitmap(380, 120);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(inverse ? Color.FromArgb(220, 221, 211) : Color.FromArgb(54, 58, 69));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var family = new FontFamily("Segoe UI");
            using var path = new GraphicsPath();
            using var pen = new Pen(inverse ? Color.White : Color.Black, 2 * radius) { LineJoin = LineJoin.Round };
            for (int y = 24; y < 80; y += 33)
                path.AddString("The next stop is here.", family, (int)FontStyle.Bold, 25,
                    new PointF(40, y), StringFormat.GenericTypographic);
            g.DrawPath(pen, path);
            g.FillPath(inverse ? Brushes.Black : Brushes.White, path);
        }

        using var source = ImageBuffer.Uninitialized(frame.Size, PixelType.U8C3);
        for (int y = 0; y < frame.Height; y++)
        for (int x = 0; x < frame.Width; x++)
            source.RowSpan(y).Slice(x * 3, 3).Fill(frame.GetPixel(x, y).G);

        using var mask = CpuTextMask.Build(source, [
            new CpuTextRegion(34, 22, 280, 38, 20), new CpuTextRegion(34, 55, 280, 38, 20),
        ]);
        // The unprinted part of the OCR box stays intact.
        Assert.Equal(0, mask.RowSpan(40)[308]);
        Assert.Equal(0, mask.RowSpan(73)[308]);
        int missing = 0;
        for (int y = 0; y < frame.Height; y++)
        for (int x = 0; x < frame.Width; x++)
        {
            int gray = source.RowSpan(y)[x * 3];
            if ((inverse ? gray >= 248 : gray <= 7) && mask.RowSpan(y)[x] == 0) missing++;
        }
        Assert.True(missing <= 8, $"Left {missing} solid rim pixels.");
    }
}
