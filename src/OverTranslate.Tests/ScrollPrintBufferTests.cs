using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class ScrollPrintBufferTests
{
    private static Bitmap Page(int width, int height, int left)
    {
        var frame = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(frame);
        g.Clear(Color.SteelBlue);
        var random = new Random(19);
        for (int k = 0; k < width * height / 160; k++)
        {
            using var brush = new SolidBrush(Color.FromArgb(random.Next(256), random.Next(256), random.Next(256)));
            g.FillRectangle(brush, random.Next(width + 80) - left, random.Next(height), 24, 18);
        }
        return frame;
    }

    [Fact]
    public void AStillFrameDoesNotAllocateAFreshSetOfLaneMarks()
    {
        var follow = new RealtimeScrollFollow(0, (_, _) => { });
        using var frame = Page(900, 394, 0);
        long step = Stopwatch.Frequency / 6;
        for (int i = 0; i < 5; i++) follow.Observe(frame, i * step);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 5; i < 45; i++) follow.Observe(frame, i * step);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.True(bytes < 128 * 1024, $"Allocated {bytes:N0} bytes over 40 still frames");
    }

    [Fact]
    public void ChangesSurviveRepeatedFramesDirectionReversalsAndRegionResizes()
    {
        var follow = new RealtimeScrollFollow(0, (_, _) => { });
        long t = 0, step = Stopwatch.Frequency / 6;
        foreach (var (width, height) in new[] { (640, 360), (301, 185), (639, 372), (640, 360) })
        {
            using var a = Page(width, height, 0);
            using var b = Page(width, height, 31);
            Assert.Equal(ScrollPace.Readable, follow.Observe(a, t += step));
            for (int j = 0; j < 3; j++)
            {
                Assert.Equal(ScrollPace.Scrolling, follow.Observe(b, t += step));
                Assert.Equal(ScrollPace.Readable, follow.Observe(b, t += step));
                Assert.Equal(ScrollPace.Readable, follow.Observe(b, t += step));
                Assert.Equal(ScrollPace.Scrolling, follow.Observe(a, t += step));
                Assert.Equal(ScrollPace.Readable, follow.Observe(a, t += step));
            }
        }
    }
}
