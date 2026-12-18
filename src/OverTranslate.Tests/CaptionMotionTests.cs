using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class CaptionMotionTests
{
    [Theory]
    [InlineData(24, 0, 0, false)]
    [InlineData(24, 12, 4, false)]
    [InlineData(164, 0, 0, false)]
    [InlineData(164, 12, -4, false)]
    [InlineData(24, 0, 0, true)]
    public void DenseDisconnectedFeetRemainPartOfTheCaption(byte backdrop, int padding, int shift, bool rule)
    {
        // The feet cover over 80% of a scan line. The gaps are real background,
        // even on a near-black scene where a fixed dark threshold loses them.
        using var src = ImageBuffer.Solid(new Size(440, 108), backdrop, backdrop, backdrop);
        const int pitch = 32, count = 12, left = 36, bottom = 70;
        for (int j = 0; j < count; j++)
        {
            int x = left + j * pitch, top = 28 + j % 3 * 4;
            for (int y = top - 7; y < bottom + 9; y++)
            for (int dx = -7; dx < 21; dx++)
            {
                int d = Math.Min(Math.Min(dx, 13 - dx), Math.Min(y - top, bottom - 1 - y));
                byte shade = d >= 0 ? (byte)248 : d == -1 ? (byte)102 : (byte)((x + dx + y) % 12);
                src.RowSpan(y).Slice((x + dx) * 3, 3).Fill(shade);
            }
        }
        // A separator just outside the rim should bound the repair.
        if (rule)
            for (int y = bottom + 14; y < bottom + 18; y++) src.RowSpan(y).Fill(5);
        using var mask = CpuTextMask.Build(src, [
            new CpuTextRegion(left - padding, 28 - padding + shift,
                (count - 1) * pitch + 14 + 2 * padding, 42 + 2 * padding, 42),
        ]);
        for (int j = 0; j < count; j++)
        {
            int x = left + j * pitch + 7;
            Assert.Equal(255, mask.RowSpan(bottom + 8)[x]);
            Assert.Equal(255, mask.RowSpan(21 + j % 3 * 4)[x]);
            Assert.Equal(0, mask.RowSpan(bottom + 17)[x]);
        }
    }

    [Fact]
    public void DarkTilesOfDifferentSizesAreNotACommonOutline()
    {
        // Identical labels on a row of dark HUD tiles. Many pixels near each
        // label are dark, but the tile edges do not follow the lettering.
        using var src = ImageBuffer.Solid(new Size(660, 112), 24, 24, 24);
        for (int j = 0; j < 12; j++)
        {
            int x = 38 + 52 * j, margin = 4 + j;
            for (int y = 38 - margin; y < 70 + margin; y++)
            for (int u = -margin; u < 14 + margin; u++)
            {
                byte shade = y >= 38 && y < 70 && u >= 0 && u < 14 ? (byte)248 : (byte)8;
                src.RowSpan(y).Slice((x + u) * 3, 3).Fill(shade);
            }
        }
        using var mask = CpuTextMask.Build(src, [new CpuTextRegion(35, 35, 592, 38, 32)]);
        Assert.Equal(255, mask.RowSpan(54)[617]);
        Assert.Equal(0, mask.RowSpan(81)[617]);
    }

    [Theory]
    [InlineData(false, 146, 0, 18)]
    [InlineData(true, 146, 0, 18)]
    [InlineData(false, 52, 26, 34)]
    [InlineData(true, 52, 26, 34)]
    public void ScatteredPointsOutsideAnOutlineAreDifferentFromContinuousSides(bool plate, byte scene, int pad, byte outline)
    {
        // The taller box has more dark scenery than outline. Use low contrast
        // so the initial mask alone does not already cover both outer edges.
        using var src = ImageBuffer.Solid(new Size(304, 120), scene, scene, scene);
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
                    int shade = y >= top && y < bottom && dx >= 0 && dx < 10 ? 251 : outline;
                    src.RowSpan(y).Slice((left + dx) * 3, 3).Fill((byte)shade);
                }
            }
        }
        // A few high-contrast pixels cross the horizontal limits of a
        // subtitle. Only vertical continuity is evidence of a plate here.
        for (int y = 34 - pad; y < 80 + pad; y += plate ? 1 : 2)
        {
            src.RowSpan(y).Slice(27 * 3, 3).Fill(outline);
            src.RowSpan(y).Slice(265 * 3, 3).Fill(outline);
        }
        using var mask = CpuTextMask.Build(src, [new CpuTextRegion(42, 38 - pad, 208, 38 + 2 * pad, 38)]);
        int covered = 0;
        for (int j = 0; j < 10; j++)
            if (mask.RowSpan(bottom + 8)[47 + 22 * j] != 0) covered++;
        Assert.Equal(plate ? 0 : 10, covered);
    }

    [Theory]
    [InlineData(3, 6, false)]
    [InlineData(4, 7, false)]
    [InlineData(6, 9, false)]
    [InlineData(9, 11, false)]
    [InlineData(6, 9, true)]
    public void OverlappingRecognitionRowsKeepTheirOwnThickOutlines(int top, int bottom, bool plate)
    {
        // A compressed caption has a thicker lower edge and a one-pixel
        // transition at the faces. The two OCR rectangles overlap in the gap.
        using var src = ImageBuffer.Solid(new Size(540, 190), 46, 46, 46);
        // The right part of the caption crosses a light-coloured shirt.
        for (int y = 0; y < src.Height; y++)
            src.RowSpan(y)[(3 * 325)..].Fill(184);
        const int pitch = 40;
        for (int row = 0; row < 2; row++)
        for (int j = 0; j < 12; j++)
        {
            int x = 36 + j * pitch, a = 25 + 76 * row + j % 3 * 6, b = 69 + 76 * row - j % 4 * 3;
            for (int y = a - top; y < b + bottom; y++)
            for (int u = -top; u < 13 + top; u++)
            {
                int d = Math.Min(Math.Min(u, 12 - u), Math.Min(y - a, b - 1 - y));
                byte shade = d >= 0 ? (byte)245 : d == -1 ? (byte)103 : (byte)((y + u) % 14);
                src.RowSpan(y).Slice((x + u) * 3, 3).Fill(shade);
            }
        }
        if (plate)
            for (int y = 69; y < 78; y++)
                src.RowSpan(y).Slice(24 * 3, 480 * 3).Fill(8);
        using var mask = CpuTextMask.Build(src, [
            new CpuTextRegion(19, 9, 495, 80, 42),
            new CpuTextRegion(19, 85, 495, 80, 42),
        ]);
        // A continuous bar under the first row is not its rim.
        if (plate) Assert.Equal(0, mask.RowSpan(76)[42]);
        for (int row = plate ? 1 : 0; row < 2; row++)
        for (int j = 0; j < 12; j++)
        {
            int x = 42 + j * pitch;
            Assert.Equal(255, mask.RowSpan(25 + row * 76 + j % 3 * 6 - top)[x]);
            Assert.Equal(255, mask.RowSpan(68 + row * 76 - j % 4 * 3 + bottom)[x]);
        }
        // Sample the gap over both the dark and the light parts of the scene.
        Assert.Equal(0, mask.RowSpan(85)[42]);
        Assert.Equal(0, mask.RowSpan(85)[42 + 11 * pitch]);
    }

    [Fact]
    public void ADarkLineAtTheBoundaryCannotFillTheInteriorOfAThickCaption()
    {
        const int w = 99, h = 65;
        using var parent = new ImageBuffer(w + 11, h + 8, PixelType.U8C3);
        using var plane = new ImageBuffer(w + 13, h + 6, PixelType.U8C1);
        using var source = new ImageBuffer(parent, new Rectangle(4, 5, w, h));
        using var mask = new ImageBuffer(plane, new Rectangle(7, 2, w, h));
        long total = 0, delta = 0;
        int samples = 0;
        var previous = new byte[h * w];
        for (int frame = 0; frame < 12; frame++)
        {
            int left = 20 + frame * 3;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    bool covered = x >= 8 && x < 91 && y >= 16 && y < 48;
                    mask.RowSpan(y)[x] = covered ? (byte)255 : (byte)0;
                    int value = y >= 12 && y < 14 && x >= left && x < left + 14 ? 16 : 168;
                    if (covered) value = (x % 18) switch { < 5 => 240, 5 => 132, _ => 18 };
                    source.RowSpan(y).Slice(3 * x, 3).Fill((byte)value);
                }

            using var repaired = CpuHoleRepair.RepairReduced(source, mask);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    var pixel = repaired.RowSpan(y).Slice(3 * x, 3);
                    if (mask.RowSpan(y)[x] == 0)
                        Assert.True(pixel.SequenceEqual(source.RowSpan(y).Slice(3 * x, 3)));
                    if (x < 12 || x >= 85 || y < 20 || y >= 42) continue;
                    total += Math.Abs(pixel[0] - 168);
                    if (frame > 0) delta += Math.Abs(pixel[0] - previous[y * w + x]);
                    previous[y * w + x] = pixel[0];
                    samples++;
                }
        }

        Assert.True(total < 5 * samples, $"Average level error {total / (double)samples:F2}");
        int transitions = samples - samples / 12;
        Assert.True(delta < transitions, $"Average frame difference {delta / (double)transitions:F2}");
    }
}
