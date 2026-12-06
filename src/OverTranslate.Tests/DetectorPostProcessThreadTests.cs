using System.Buffers;
using OverTranslate.Services.Ocr;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>
/// The detector's post-processing runs on one thread whatever thread asks, so the working array the
/// library takes from the shared pool is found again instead of allocated for every detection.
/// </summary>
public class DetectorPostProcessThreadTests
{
    [Fact]
    public async Task EveryCaller_IsServedOnTheSameThread()
    {
        var threads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            DetectorPostProcessThread.Run(() => Environment.CurrentManagedThreadId))));

        Assert.Single(threads.Distinct());
        Assert.NotEqual(Environment.CurrentManagedThreadId, threads[0]);
    }

    [Fact]
    public void AFailure_IsThrownToTheCaller()
    {
        var thrown = Assert.Throws<InvalidOperationException>(() =>
            DetectorPostProcessThread.Run<int>(() => throw new InvalidOperationException("boxes")));

        Assert.Equal("boxes", thrown.Message);
        Assert.Equal(7, DetectorPostProcessThread.Run(() => 7)); // still serving
    }

    // What it is for: the contour search's 1.6-million-int array (a 1696×960 map), rented and given
    // back by detections arriving on different pool threads. Off the thread, a thread whose pool slot
    // is empty allocates the array again; on it, only the first rent does.
    [Fact]
    public async Task TheSearchArray_IsReused_AcrossCallersOnDifferentThreads()
    {
        const int pixels = 1696 * 960;
        static long RentAndReturn() => DetectorPostProcessThread.Run(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var array = ArrayPool<int>.Shared.Rent(pixels);
            ArrayPool<int>.Shared.Return(array);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        });

        RentAndReturn();
        var allocated = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(RentAndReturn)));

        Assert.All(allocated, bytes => Assert.True(bytes < 4096, $"{bytes} bytes for one search"));
    }
}
