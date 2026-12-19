using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Colors = System.Windows.Media.Colors;
using Xunit;
using System.Drawing;
using Canvas = System.Windows.Controls.Canvas;
using System.Windows.Threading;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using OverTranslate.Views.Realtime;
using Rectangle = System.Drawing.Rectangle;

namespace OverTranslate.Tests;

public sealed class RefreshGenerationTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void OldSurfacesCannotConsumeTheFirstRefreshOfANewLayout()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckRefresh(); }
            catch (Exception error) { failure = error; }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if (failure is not null) throw failure;
    }

    private static void CheckRefresh()
    {
        int ui = Environment.CurrentManagedThreadId;
        int ticks = 0, rebuilds = 0;
        bool overlap = false;
        using var firstTick = new ManualResetEventSlim();
        Bitmap Grab(Rectangle r)
        {
            var bitmap = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            bool foreground = Environment.CurrentManagedThreadId == ui;
            using (var g = System.Drawing.Graphics.FromImage(bitmap))
            {
                g.Clear(foreground ? Color.White : Color.SeaGreen);
                g.FillRectangle(Brushes.Black, 102, 105, 10, 12);
            }
            // Hold the second UI capture after the generation changes but before
            // the replacement patches are published. A worker observes the old
            // surface in that interval. All following frames are identical.
            if (foreground)
            {
                if (++rebuilds == 2)
                    overlap = firstTick.Wait(TimeSpan.FromSeconds(5));
            }
            else
            {
                Interlocked.Increment(ref ticks);
                firstTick.Set();
            }
            return bitmap;
        }
        var view = new RealtimeBlockWindow(1, new Rectangle(0, 0, 480, 240), Grab,
            "JA", "ZH-HANT", "#FAFAFA", "#000000", 72, naturalBackground: true, sampleTextColor: true,
            mode: RealtimeBlockMode.Subtitle, orientation: RealtimeTextOrientation.Horizontal);
        try
        {
            typeof(RealtimeBlockWindow).GetField("_isLoaded", Flags)!.SetValue(view, true);
            var box = new Rect(90, 95, 240, 36);
            TranslatedBlock line = new("原文", "翻譯一", box, [box], 28, Colors.White, Colors.Black);
            var bg = (Canvas)view.FindName("ScrimCanvas");
            view.SetLines([line]);
            var first = (Border)bg.Children[0];
            var old = first.Background;
            view.SetLines([line with { TranslatedText = "第二句" }]);
            var second = (Border)bg.Children[0];
            var current = second.Background;
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            timer.Tick += (_, _) =>
            {
                if (Volatile.Read(ref ticks) >= 5 || watch.Elapsed.TotalSeconds > 5) frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
            Assert.True(overlap);
            Assert.NotSame(first, second);
            Assert.True(ticks >= 5);
            Assert.Same(old, first.Background);
            Assert.NotSame(current, second.Background);
        }
        finally { view.Close(); }
    }
}
