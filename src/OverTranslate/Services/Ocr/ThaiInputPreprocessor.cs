using SkiaSharp;

namespace OverTranslate.Services.Ocr;

internal static class ThaiInputPreprocessor
{
    public static SKBitmap ForRecognition(SKBitmap source)
    {
        var target = new SKBitmap(new SKImageInfo(
            source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        try
        {
            var histogram = new int[256];
            var sourcePixels = source.GetPixelSpan();
            var targetPixels = target.GetPixelSpan();
            for (var y = 0; y < source.Height; y++)
            {
                var sourceRow = y * source.RowBytes;
                var targetRow = y * target.RowBytes;
                for (var x = 0; x < source.Width; x++)
                {
                    var from = sourceRow + x * 4;
                    var to = targetRow + x * 4;
                    var gray = (sourcePixels[from] * 114 + sourcePixels[from + 1] * 587 +
                                sourcePixels[from + 2] * 299 + 500) / 1000;
                    targetPixels[to] = targetPixels[to + 1] = targetPixels[to + 2] = (byte)gray;
                    targetPixels[to + 3] = sourcePixels[from + 3];
                    histogram[gray]++;
                }
            }

            var midpoint = (source.Width * source.Height + 1) / 2;
            var seen = 0;
            var median = 255;
            for (var value = 0; value < histogram.Length; value++)
            {
                seen += histogram[value];
                if (seen < midpoint) continue;
                median = value;
                break;
            }

            if (median < 128)
            {
                for (var y = 0; y < target.Height; y++)
                {
                    var row = y * target.RowBytes;
                    for (var x = 0; x < target.Width; x++)
                    {
                        var at = row + x * 4;
                        targetPixels[at] = targetPixels[at + 1] = targetPixels[at + 2] =
                            (byte)(255 - targetPixels[at]);
                    }
                }
            }

            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }
}
