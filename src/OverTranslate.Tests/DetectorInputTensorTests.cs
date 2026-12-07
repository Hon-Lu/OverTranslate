using System.Reflection;
using Microsoft.ML.OnnxRuntime.Tensors;
using OverTranslate.Services.Ocr;
using RapidOcrNet;
using SkiaSharp;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>
/// The detector's input built in reused memory: the library's values to the bit, whatever the size
/// or the order sizes come in, and no new large array for every detection of a size already seen.
/// </summary>
/// <remarks>Alone, because the kept block is one for the whole process and OCR elsewhere would use it.</remarks>
[Collection(nameof(DetectorInputTensorCollection))]
public class DetectorInputTensorTests
{
    // The detector's own statistics (TextDetector's defaults).
    private static readonly float[] Mean = [123.675f, 116.28f, 103.53f];
    private static readonly float[] Norm = [0.017124753f, 0.017507002f, 0.017429195f];

    private static readonly MethodInfo LibraryNormalize =
        typeof(RapidOcr).Assembly.GetType("RapidOcrNet.OcrUtils")!
            .GetMethod("SubtractMeanNormalize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

    private static float[] Library(SKBitmap bitmap) =>
        ((DenseTensor<float>)LibraryNormalize.Invoke(null, [bitmap, Mean, Norm])!).Buffer.ToArray();

    private static SKBitmap Noise(int width, int height, SKColorType type, int seed, int rowPadding = 0)
    {
        var info = new SKImageInfo(width, height, type, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info, info.RowBytes + rowPadding);
        var random = new Random(seed);
        random.NextBytes(bitmap.GetPixelSpan());
        return bitmap;
    }

    private static void AssertSame(float[] expected, DetectorInputTensor actual)
    {
        Assert.Equal(expected.Length, actual.Tensor.Buffer.Length);
        var span = actual.Tensor.Buffer.Span;
        for (int i = 0; i < expected.Length; i++)
            if (BitConverter.SingleToInt32Bits(expected[i]) != BitConverter.SingleToInt32Bits(span[i]))
                Assert.Fail($"Value {i} is {span[i]}, the library's is {expected[i]}");
    }

    [Theory]
    [InlineData(SKColorType.Bgra8888, 37, 23, 0)]
    [InlineData(SKColorType.Bgra8888, 64, 32, 12)]
    [InlineData(SKColorType.Gray8, 37, 23, 0)]
    [InlineData(SKColorType.Gray8, 61, 9, 3)]
    public void TheValues_AreTheLibrarys_ToTheBit(SKColorType type, int width, int height, int rowPadding)
    {
        using var bitmap = Noise(width, height, type, seed: width * height, rowPadding);

        using var input = DetectorInputTensor.From(bitmap, Mean, Norm);

        Assert.Equal(new[] { 1, 3, height, width }, input.Tensor.Dimensions.ToArray());
        AssertSame(Library(bitmap), input);
    }

    // A block resized in the middle of a session: the memory a size left behind is not what the next
    // size reads, larger or smaller.
    [Fact]
    public void ASizeChange_StillGivesTheLibrarysValues()
    {
        foreach (var (width, height, seed) in new[] { (1696, 960, 1), (800, 448, 2), (1696, 960, 3), (1920, 1088, 4) })
        {
            using var bitmap = Noise(width, height, SKColorType.Bgra8888, seed);
            using var input = DetectorInputTensor.From(bitmap, Mean, Norm);
            AssertSame(Library(bitmap), input);
        }
    }

    // Two detections at once — two regions, or the gate beside a read — each get their own memory.
    [Fact]
    public void TwoAtOnce_DoNotShareMemory()
    {
        using var first = Noise(640, 352, SKColorType.Bgra8888, seed: 5);
        using var second = Noise(640, 352, SKColorType.Bgra8888, seed: 6);

        using var a = DetectorInputTensor.From(first, Mean, Norm);
        using var b = DetectorInputTensor.From(second, Mean, Norm);

        AssertSame(Library(first), a);
        AssertSame(Library(second), b);
    }

    // What this is for. The library asks the managed heap for 3×W×H floats on every detection —
    // 19.5 MB at this size, every one of them on the large object heap.
    [Fact]
    public void TheSameSize_AgainAndAgain_AllocatesNoLargeArray()
    {
        using var bitmap = Noise(1696, 960, SKColorType.Bgra8888, seed: 7);
        using (DetectorInputTensor.From(bitmap, Mean, Norm))
        {
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
            using (DetectorInputTensor.From(bitmap, Mean, Norm))
            {
            }
        long perDetection = (GC.GetAllocatedBytesForCurrentThread() - before) / 10;

        Assert.True(perDetection < 4096, $"{perDetection} bytes a detection");
    }

    [Fact]
    public void APictureTheLibraryRefuses_IsRefused()
    {
        using var bitmap = Noise(8, 8, SKColorType.Rgba8888, seed: 8);

        Assert.Throws<ArgumentException>(() => DetectorInputTensor.From(bitmap, Mean, Norm));
    }

    // A realtime block alternates between the read's size and the gate's smaller one: the larger
    // block is kept and serves both, rather than the two trading places.
    [Fact]
    public void TheLargestBlock_IsKept_AndServesSmallerDetections()
    {
        using var large = Noise(1696, 960, SKColorType.Bgra8888, seed: 9);
        using var small = Noise(640, 352, SKColorType.Bgra8888, seed: 10);
        using (DetectorInputTensor.From(large, Mean, Norm))
        {
        }
        long kept = DetectorInputTensor.KeptBytes;

        using (var input = DetectorInputTensor.From(small, Mean, Norm))
        {
            Assert.Equal(0, DetectorInputTensor.KeptBytes);
            AssertSame(Library(small), input);
        }

        Assert.True(kept >= 3L * 1696 * 960 * sizeof(float), $"{kept} bytes kept");
        Assert.Equal(kept, DetectorInputTensor.KeptBytes);
    }

    // A screenshot translation does not leave its detector input behind: once nothing has asked for
    // a whole check, the block goes.
    [Fact]
    public void AnIdleBlock_IsFreed()
    {
        using var bitmap = Noise(320, 160, SKColorType.Bgra8888, seed: 11);
        using (DetectorInputTensor.From(bitmap, Mean, Norm))
        {
        }
        Assert.NotEqual(0, DetectorInputTensor.KeptBytes);

        DetectorInputTensor.ReleaseIfIdle(); // asked for since the last check: kept
        Assert.NotEqual(0, DetectorInputTensor.KeptBytes);
        DetectorInputTensor.ReleaseIfIdle(); // not asked for since: freed
        Assert.Equal(0, DetectorInputTensor.KeptBytes);
    }
}

[CollectionDefinition(nameof(DetectorInputTensorCollection), DisableParallelization = true)]
public sealed class DetectorInputTensorCollection;
