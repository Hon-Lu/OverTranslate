using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using OverTranslate.Views.Realtime;
using Xunit;
using Drawing = System.Drawing;

namespace OverTranslate.Tests;

public sealed class RealtimeFrameRecoveryTests
{
    private static readonly Drawing.Rectangle Region = new(720, 45, 360, 300);
    private static readonly Rect Column = new(196, 75, 28, 150);
    private static readonly TranslatedBlock Line = new("原文", "等等我", Column, [Column], 26);

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void Restoring_existing_lines_draws_the_first_readable_frame_once(int misses) => OnSta(async () =>
    {
        int calls = 0;
        var ready = Window(_ => Picture());
        var delayed = Window(_ => Interlocked.Increment(ref calls) <= misses ? null : Picture());
        try
        {
            Load(ready);
            Load(delayed);
            var expected = Read(ready);
            Assert.NotEqual(Colors.Red, expected.Ink);
            bool flashed = Text(delayed).Children.Count > 0 || Scrim(delayed).Children.Count > 0;
            delayed.SetLines([Line]);
            await Until(() =>
            {
                bool repaired = Repaired(delayed);
                flashed |= !repaired && (Text(delayed).Children.Count > 0 || Scrim(delayed).Children.Count > 0);
                return repaired;
            });
            Assert.Equal(expected, Read(delayed));
            Assert.False(flashed);
            var label = Text(delayed).Children[0];
            delayed.SetLines([Line]);
            await Until(() => Volatile.Read(ref calls) >= misses + 4);
            Assert.Same(label, Text(delayed).Children[0]);
        }
        finally
        {
            ready.Close();
            delayed.Close();
        }
    });

    [Theory]
    [InlineData("ZH-HANT", "等我回來", true, true, 72)]
    [InlineData("ZH-HANS", "等我回来", true, true, 0)]
    [InlineData("EN", "Wait for me", true, true, 100)]
    [InlineData("ZH-HANT", "等我回來", false, true, 100)]
    [InlineData("ZH-HANS", "等我回来", false, true, 72)]
    [InlineData("EN", "Wait for me", false, true, 0)]
    [InlineData("ZH", "等我回来", true, false, 72)]
    [InlineData("EN", "Wait for me", false, false, 100)]
    public void A_long_gap_uses_the_saved_colours_then_restores_automatic_ink_without_new_lines(
        string target, string translation, bool vertical, bool natural, int opacity) => OnSta(async () =>
    {
        var bounds = vertical ? Column : new Rect(105, 136, 150, 28);
        var line = new TranslatedBlock("待って", translation, bounds, [bounds], 26);
        RealtimeBlockWindow Create(Func<Drawing.Rectangle, Drawing.Bitmap?> grab) =>
            new(0, Region, grab, "JA", target, "#FF0000", "#FFFF00", opacity, natural, true,
                orientation: vertical ? RealtimeTextOrientation.Vertical : RealtimeTextOrientation.Horizontal);

        int calls = 0, available = 0;
        var ready = Create(_ => Picture(horizontal: !vertical));
        var window = Create(_ =>
        {
            Interlocked.Increment(ref calls);
            return Volatile.Read(ref available) == 0 ? null : Picture(horizontal: !vertical);
        });
        try
        {
            Load(ready, line);
            var expected = Read(ready);
            Assert.NotEqual(Colors.Red, expected.Ink);
            Load(window, line);
            await Until(() => Text(window).Children.Count > 0);
            var fallback = Assert.Single(Text(window).Children);
            var background = RealtimeSubtitleColors.Scrim("#FFFF00", opacity);
            Assert.Equal(background, Band(window).Color);
            CheckLabels(Colors.Red);

            int before = Volatile.Read(ref calls);
            await Task.Delay(550);
            Assert.InRange(Volatile.Read(ref calls) - before, 0, 1);
            Assert.Same(fallback, Text(window).Children[0]);
            Volatile.Write(ref available, 1);
            await Until(() => FirstLabel(window).Foreground is SolidColorBrush brush && brush.Color != Colors.Red);
            Assert.NotSame(fallback, Assert.Single(Text(window).Children));
            Assert.Equal(expected, Read(window));
            CheckLabels(expected.Ink);
            if (natural) Assert.True(Repaired(window));
            else Assert.Equal(background, Band(window).Color);
        }
        finally
        {
            ready.Close();
            window.Close();
        }

        void CheckLabels(Color ink)
        {
            var labels = Labels(Text(window)).ToArray();
            Assert.Equal(vertical && target != "EN" ? translation.Length : 1, labels.Length);
            Assert.Equal(translation, string.Concat(labels.Select(t => t.Text)));
            Assert.All(labels, t => Assert.Equal(ink, Assert.IsType<SolidColorBrush>(t.Foreground).Color));
        }
    });

    [Fact]
    public void Hidden_lines_wait_for_visibility_and_a_slow_retry_cannot_block_the_band() => OnSta(async () =>
    {
        using var release = new ManualResetEventSlim();
        int calls = 0;
        var window = Window(_ => Interlocked.Increment(ref calls) == 2 && release.Wait(TimeSpan.FromSeconds(5))
            ? Picture() : null);
        try
        {
            window.SetTranslationHidden(true);
            ((FrameworkElement)window.Content).RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            window.SetLines([Line]);
            await Task.Delay(1150);
            Assert.Empty(Text(window).Children);
            Assert.Equal(1, Volatile.Read(ref calls));

            window.SetTranslationHidden(false);
            await Until(() => Text(window).Children.Count > 0);
            Assert.Equal(2, Volatile.Read(ref calls));
            Assert.Equal(Colors.Yellow, Band(window).Color);
            Assert.Equal(Colors.Red, Read(window).Ink);
            release.Set();
            await Until(() => Repaired(window));
            Assert.NotEqual(Colors.Red, Read(window).Ink);
        }
        finally
        {
            release.Set();
            window.Close();
        }
    });

    [Fact]
    public void Changing_lines_share_the_grace_period_and_update_the_band_immediately() => OnSta(async () =>
    {
        var window = Window(_ => null);
        try
        {
            Load(window);
            foreach (string next in new[] { "甲", "乙", "丙", "丁", "戊", "己" })
            {
                await Task.Delay(300);
                window.SetLines([Line with { TranslatedText = next }]);
                if (next is "甲" or "乙" or "丙") continue;
                Assert.Equal(next, FirstLabel(window).Text);
                Assert.Equal(Colors.Red, Read(window).Ink);
                Assert.Equal(Colors.Yellow, Band(window).Color);
            }

            // Changing the saved palette while still missing frames must also take effect now.
            window.ApplyAppearance(new("#53C0D2", "#24304B", 40, true, true, false, null, null));
            Assert.Equal(Color.FromRgb(0x53, 0xC0, 0xD2), Read(window).Ink);
            Assert.Equal(Color.FromArgb(102, 0x24, 0x30, 0x4B), Band(window).Color);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void A_fixed_band_uses_the_only_available_frame_for_automatic_ink_then_stops() => OnSta(async () =>
    {
        int calls = 0, wrongBounds = 0, uiReads = 0;
        int ui = Environment.CurrentManagedThreadId;
        var window = Window(r =>
        {
            if (r != Region) Interlocked.Increment(ref wrongBounds);
            if (ui == Environment.CurrentManagedThreadId) uiReads++;
            return Interlocked.Increment(ref calls) == 3 ? Picture() : null;
        }, natural: false);
        try
        {
            Load(window);
            for (int i = 0; i < 10; i++) window.SetLines([Line with { SourceLineBounds = [Column] }]);
            await Until(() => Text(window).Children.Count > 0);
            Assert.NotEqual(Colors.Red, Read(window).Ink);
            Assert.Equal(Colors.Yellow, Band(window).Color);
            await Task.Delay(250);
            Assert.Equal(1, uiReads);
            Assert.Equal(3, Volatile.Read(ref calls));
            Assert.Equal(0, Volatile.Read(ref wrongBounds));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Compare_keeps_its_colours_and_a_manual_face_survives_recovery() => OnSta(async () =>
    {
        int compared = 0, calls = 0, wrongBounds = 0;
        var copy = Window(r =>
        {
            if (r != Region) Interlocked.Increment(ref wrongBounds);
            Interlocked.Increment(ref compared);
            return null;
        }, natural: false, sample: false, location: new Drawing.Point(0, 350));
        var source = Window(_ => Interlocked.Increment(ref calls) == 1 ? null : Picture(), sample: false);
        try
        {
            Load(copy);
            Assert.Equal(Colors.Red, Read(copy).Ink);
            Assert.Equal(Colors.Yellow, Band(copy).Color);
            Load(source);
            Assert.Equal(Colors.Red, Read(source).Ink);
            Assert.Equal(Colors.Yellow, Band(source).Color);
            var manual = Assert.Single(Text(source).Children);
            await Until(() => Volatile.Read(ref calls) >= 4);
            Assert.Same(manual, Assert.Single(Text(source).Children));
            Assert.Equal(Colors.Red, Read(source).Ink);
            Assert.IsType<ImageBrush>(Assert.IsType<Border>(Assert.Single(Scrim(source).Children)).Background);
            Assert.Equal(1, Volatile.Read(ref compared));
            Assert.Equal(0, Volatile.Read(ref wrongBounds));
        }
        finally
        {
            copy.Close();
            source.Close();
        }
    });

    [Theory]
    [InlineData("clear")]
    [InlineData("hide")]
    [InlineData("replace")]
    [InlineData("replace-missing")]
    [InlineData("restyle")]
    [InlineData("close")]
    public void A_late_capture_cannot_repaint_another_page_or_a_cancelled_view(string action) => OnSta(async () =>
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var returning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var late = Picture();
        int calls = 0;
        var ui = Environment.CurrentManagedThreadId;
        int retryThread = 0;
        var window = Window(_ =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1: return null;
                case 2:
                    retryThread = Environment.CurrentManagedThreadId;
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) return null;
                    returning.SetResult();
                    return late;
                default:
                    if (action != "replace-missing") return Picture();
                    // Another page with the same translation, also temporarily unavailable.
                    return Environment.CurrentManagedThreadId == ui ? null : Picture(dark: true);
            }
        });
        try
        {
            Load(window);
            await Until(() => entered.IsSet);
            Assert.NotEqual(ui, retryThread);
            switch (action)
            {
                case "clear": window.SetLines([]); break;
                case "hide": window.SetTranslationHidden(true); break;
                case "replace-missing":
                case "replace": window.SetLines([Line with { OriginalText = "換頁" }]); break;
                case "restyle": window.ApplyAppearance(new("#FF0000", "#FFFF00", 100, false, false, false, null, null)); break;
                case "close": window.Close(); break;
            }
            var next = Text(window).Children.OfType<UIElement>().SingleOrDefault();
            release.Set();
            await returning.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Allow the continuation to return the bitmap and the dispatcher to run any queued work.
            await Task.Delay(150);
            Assert.Throws<ArgumentException>(() => late.Width);
            if (action == "replace-missing")
            {
                Assert.Null(next);
                await Until(() => Text(window).Children.Count > 0);
                Assert.True(Read(window).Ink.G > 180, "The new dark page needs light ink.");
            }
            else if (action is "replace" or "restyle")
            {
                Assert.NotNull(next);
                Assert.Same(next, Assert.Single(Text(window).Children));
                if (action == "restyle") Assert.Equal(Colors.Red, Read(window).Ink);
            }
            else
            {
                Assert.Empty(Text(window).Children);
                Assert.Empty(Scrim(window).Children);
                Assert.Equal(2, Volatile.Read(ref calls));
            }

            if (action == "hide")
            {
                window.SetTranslationHidden(false);
                await Until(() => Text(window).Children.Count > 0);
                Assert.NotEqual(Colors.Red, Read(window).Ink);
            }
        }
        finally
        {
            release.Set();
            if (action != "close") window.Close();
        }
    });

    private static Drawing.Bitmap TallStrokes(Drawing.Rectangle region)
    {
        var frame = new Drawing.Bitmap(region.Width, region.Height);
        using var g = Drawing.Graphics.FromImage(frame);
        g.Clear(Drawing.Color.Black);
        for (int x = 45; x < 200; x += 24) g.FillRectangle(Drawing.Brushes.White, x, 24, 4, 42);
        return frame;
    }

    [Fact]
    public void A_real_result_matching_the_fallback_still_updates_its_backing() => OnSta(() =>
    {
        var window = new RealtimeBlockWindow(1, Region, TallStrokes, "EN", "ZH-HANT", "#FFFFFF", "#000000", 100);
        try
        {
            var row = new Rect(20, 20, 210, 48);
            var block = new OcrTextBlock("Young puppy", row, [row], 22);
            Load(window, RealtimeTranslationSession.ForOverlay(block, null, false));
            var before = Scrim(window).Children[0];
            window.SetLines([RealtimeTranslationSession.ForOverlay(block, block.Text, false)]);
            var band = Assert.IsAssignableFrom<Border>(Assert.Single(Scrim(window).Children));
            Assert.NotSame(before, band);
            Assert.True(Canvas.GetTop(band) + band.Height >= 66);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_taller_detection_can_restore_descenders_without_moving_the_translation(
        bool natural, bool border) => OnSta(() =>
    {
        var window = new RealtimeBlockWindow(1, Region, TallStrokes, "EN", "ZH-HANT", "#FFFFFF", "#000000", 100);
        try
        {
            var row = new Rect(20, 27, 210, 33);
            var line = new TranslatedBlock("Young puppy", "幼犬", row, [row], 22);
            double Bottom()
            {
                var border = Assert.IsAssignableFrom<Border>(Assert.Single(Scrim(window).Children));
                return Canvas.GetTop(border) + border.Height;
            }

            Load(window, line with { DetectedRow = new Rect(20, 24, 210, 40) });
            var before = Bottom();
            var label = Text(window).Children[0];
            var expanded = line with { DetectedRow = new Rect(20, 22, 210, 44) };
            if (natural || border)
            {
                window.ApplyAppearance(new("#FFFFFF", "#000000", 100, natural, false, border, null, null));
                var held = Text(window).Children[0];
                window.SetLines([expanded]);
                Assert.Same(held, Text(window).Children[0]);
                window.ApplyAppearance(new("#FFFFFF", "#000000", 100, false, false, false, null, null));
            }
            else window.SetLines([expanded]);
            Assert.True(Bottom() > before);
            Assert.Equal(Canvas.GetTop(label), Canvas.GetTop(Text(window).Children[0]));
            var after = Text(window).Children[0];
            window.SetLines([expanded with { DetectedRow = new Rect(20, 22, 210, 45) }]);
            Assert.Same(after, Text(window).Children[0]);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public void A_solid_backing_follows_a_real_pixel_move_but_ignores_ocr_jitter() => OnSta(() =>
    {
        int grabs = 0;
        using var image = TallStrokes(Region);
        Drawing.Bitmap PictureAt(Drawing.Rectangle bounds)
        {
            var bitmap = new Drawing.Bitmap(bounds.Width, bounds.Height);
            using var g = Drawing.Graphics.FromImage(bitmap);
            g.Clear(Drawing.Color.Black);
            g.DrawImageUnscaled(image, 0, grabs++ == 0 ? 0 : 1);
            return bitmap;
        }
        var window = new RealtimeBlockWindow(1, Region, PictureAt, "EN", "ZH-HANT", "#FFFFFF", "#000000", 100);
        try
        {
            var row = new Rect(20, 20, 210, 48);
            var moved = Rect.Offset(row, 0, 1);
            var line = new TranslatedBlock("Young puppy", "幼犬", row, [row], 22);
            var next = line with { Bounds = moved, SourceLineBounds = [moved] };
            Load(window, line);
            var before = Assert.IsAssignableFrom<Border>(Assert.Single(Scrim(window).Children));
            window.SetLines([next]);
            Assert.Same(before, Assert.Single(Scrim(window).Children));
            window.SetLines([next with { FollowedMotion = true }]);
            var after = Assert.IsAssignableFrom<Border>(Assert.Single(Scrim(window).Children));
            Assert.True(Canvas.GetTop(after) + after.Height >= 67);
            window.SetLines([next]);
            window.SetLines([next with { FollowedMotion = true }]);
            Assert.Same(after, Assert.Single(Scrim(window).Children));
            Assert.Equal(2, grabs);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public void A_steadied_type_size_does_not_shrink_the_source_being_covered() => OnSta(() =>
    {
        var window = new RealtimeBlockWindow(1, Region, TallStrokes, "EN", "ZH-HANT", "#FFFFFF", "#000000", 100);
        try
        {
            var small = new Rect(20, 106, 160, 32);
            var row = new Rect(20, 20, 210, 48);
            for (int i = 0; i < 5; i++)
            {
                var prior = new TranslatedBlock($"long prior words {i}", $"先前的文字 {i}", small, [small], 17);
                if (i == 0) Load(window, prior);
                else window.SetLines([prior]);
            }
            window.SetLines([new TranslatedBlock("Young puppy", "幼犬", row, [row], 22)]);
            var band = Assert.IsAssignableFrom<Border>(Assert.Single(Scrim(window).Children));
            Assert.True(Canvas.GetTop(band) <= 24);
            Assert.True(Canvas.GetTop(band) + band.Height >= 66);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    private static bool Repaired(RealtimeBlockWindow window) =>
        Scrim(window).Children.OfType<Border>().Any(b => b.Background is ImageBrush);

    private static SolidColorBrush Band(RealtimeBlockWindow window) =>
        Assert.IsType<SolidColorBrush>(Assert.IsType<Border>(Assert.Single(Scrim(window).Children)).Background);

    private static RealtimeBlockWindow Window(Func<Drawing.Rectangle, Drawing.Bitmap?> grab,
        bool natural = true, bool sample = true, Drawing.Point? location = null) =>
        new(0, Region, grab, "JA", "ZH-HANT", "#FF0000", "#FFFF00", 100, natural, sample,
            orientation: RealtimeTextOrientation.Vertical, displayLocation: location);

    // Trigger the real Loaded handler without showing a window or capturing the desktop.
    private static void Load(RealtimeBlockWindow window, TranslatedBlock? line = null)
    {
        window.SetLines([line ?? Line]);
        ((FrameworkElement)window.FindName("Root")).RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
    }

    private static Canvas Text(RealtimeBlockWindow window) => (Canvas)window.FindName("TextCanvas");
    private static Canvas Scrim(RealtimeBlockWindow window) => (Canvas)window.FindName("ScrimCanvas");

    private static (Color Ink, Rect Place, double Size) Read(RealtimeBlockWindow window)
    {
        var root = (FrameworkElement)window.Content;
        var size = new Size(Region.Width, Region.Height);
        root.Measure(size);
        root.Arrange(new Rect(size));
        var label = Assert.IsType<Border>(Assert.Single(Text(window).Children));
        var text = FirstLabel(window);
        return (((SolidColorBrush)text.Foreground).Color,
            label.TransformToAncestor(root).TransformBounds(new Rect(label.RenderSize)), text.FontSize);
    }

    private static TextBlock FirstLabel(RealtimeBlockWindow window) => Labels(Text(window)).First();

    private static IEnumerable<TextBlock> Labels(DependencyObject node)
    {
        if (node is TextBlock text) yield return text;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (var label in Labels(VisualTreeHelper.GetChild(node, i))) yield return label;
    }

    private static Drawing.Bitmap Picture(bool dark = false, bool horizontal = false)
    {
        var frame = new Drawing.Bitmap(Region.Width, Region.Height, Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var g = Drawing.Graphics.FromImage(frame);
        g.Clear(Drawing.Color.SlateGray);
        g.FillEllipse(dark ? Drawing.Brushes.Black : Drawing.Brushes.White, 45, 16, 270, 268);
        for (int i = 0; i < 5; i++)
            g.FillRectangle(dark ? Drawing.Brushes.White : Drawing.Brushes.Black,
                horizontal ? 108 + 30 * i : 201, horizontal ? 141 : 78 + 30 * i, 14, 18);
        return frame;
    }

    private static async Task Until(Func<bool> done)
    {
        var watch = Stopwatch.StartNew();
        while (!done() && watch.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
        Assert.True(done());
    }

    private static void OnSta(Func<Task> test)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await test(); }
                catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
                finally { dispatcher.InvokeShutdown(); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        error?.Throw();
    }
}
