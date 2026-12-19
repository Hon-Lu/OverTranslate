using System.Drawing;
using OverTranslate.Imaging;
using Xunit;

namespace OverTranslate.Tests.Imaging;

public class MorphologyTailTests
{
    [Fact]
    public void PartialByteVectorsAgreeWithANeighbourhoodScan()
    {
        // Widen skips both endpoints and can see the parent of a view.
        // Combine covers only the output width, including those endpoints.
        var kernel = StructuringElement.Ellipse(7, 7);
        for (int width = 1; width <= 70; width++)
        {
            using var source = new ImageBuffer(width + 4, 9, PixelType.U8C1);
            for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
                source.RowSpan(y)[x] = (byte)((x * 47 + y * 19 + x * y * 31) % 256);

            var bounds = new Rectangle(1, 2, width, 6);
            using var view = new ImageBuffer(source, bounds);
            using var min = new ImageBuffer(view.Size, PixelType.U8C1);
            using var max = new ImageBuffer(view.Size, PixelType.U8C1);
            Morphology.Erode(view, min, kernel);
            Morphology.Dilate(view, max, kernel);
            for (int y = 0; y < view.Height; y++)
            for (int x = 0; x < view.Width; x++)
            {
                byte low = 255, high = 0;
                for (int row = 0; row < kernel.Height; row++)
                {
                    int sy = bounds.Y + y + row - kernel.AnchorY;
                    if ((uint)sy >= source.Height) continue;
                    int half = kernel.HalfWidths[row];
                    for (int dx = -half; dx <= half; dx++)
                    {
                        int sx = bounds.X + x + dx;
                        if ((uint)sx >= source.Width) continue;
                        byte value = source.RowSpan(sy)[sx];
                        low = Math.Min(low, value);
                        high = Math.Max(high, value);
                    }
                }
                Assert.Equal(low, min.RowSpan(y)[x]);
                Assert.Equal(high, max.RowSpan(y)[x]);
            }
        }
    }
}
