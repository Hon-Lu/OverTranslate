using System.IO;
using OverTranslate.Services.Ocr;
using RapidOcrNet;
using SkiaSharp;
using Xunit;

namespace OverTranslate.Tests;

[Collection(nameof(DetectorInputTensorCollection))]
public class RecognizerLinesTests
{
    [Theory]
    [InlineData("cjk", SKColorType.Bgra8888)]
    [InlineData("cjk", SKColorType.Gray8)]
    [InlineData("korean", SKColorType.Bgra8888)]
    public void SameReadingsWithoutAllocatingAnIndexForEveryScore(string model, SKColorType type)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "ocrmodels", "onnx", model);
        using var recognizer = new TextRecognizer();
        recognizer.InitModel(Path.Combine(folder, "rec.onnx"), Path.Combine(folder, "dict.txt"), 1);
        using var wide = Line("Balloon 1221", 287, 51, type);
        using var narrow = Line("4", 43, 55, type);
        SKBitmap[] parts = [wide, narrow, wide];
        var expected = recognizer.GetTextLines(parts);
        Assert.NotEmpty(expected[0].Chars!);
        RecognizerLines.Read(recognizer, parts);
        long start = GC.GetAllocatedBytesForCurrentThread();
        var actual = RecognizerLines.Read(recognizer, parts);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            Assert.Equal(expected[i].Chars, actual[i].Chars);
            Assert.Equal(expected[i].CharScores, actual[i].CharScores);
            Assert.Equal(expected[i].CharCols, actual[i].CharCols);
            Assert.Equal(expected[i].ColCount, actual[i].ColCount);
        }
        Assert.True(allocated < 1024 * 1024, $"Allocated {allocated:N0} bytes on three lines");
    }

    [Fact]
    public void TiesKeepTheFirstClassAndBlanksSeparateRepeats()
    {
        var scores = new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(new float[]
        {
            0, 1, 1, 0,
            0, 1, 0, 0,
            1, 0, 0, 0,
            0, .9f, 0, 0,
            0, 0, 0, 1,
            0, .8f, 0, 0,
            0, 0, 1, 0,
        }, [1, 7, 4]);
        var line = RecognizerLines.Decode(scores, ["#", "a", "b"]);
        Assert.Equal(new[] { "a", "a", "a", "b" }, line.Chars);
        Assert.Equal(new[] { 0, 3, 5, 6 }, line.CharCols);
        Assert.Equal(new[] { 1f, .9f, .8f, 1f }, line.CharScores);
    }

    private static SKBitmap Line(string text, int width, int height, SKColorType type)
    {
        var image = new SKBitmap(width, height, type, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(image);
        canvas.Clear(SKColors.White);
        using var font = new SKFont(SKTypeface.Default, 35);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        canvas.DrawText(text, 4, 39, SKTextAlign.Left, font, paint);
        return image;
    }
}
