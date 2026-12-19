using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverTranslate.Controls;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using OverTranslate.Views.Overlay;
using OverTranslate.Views.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class GlyphOutlineTests
{
    [Fact]
    public void No_edge_keeps_the_original_text_visual() => OnSta(() =>
    {
        var text = new TextBlock { Text = "plain" };
        Assert.Same(text, GlyphOutline.Automatic(text, false));
    });

    [Theory]
    [InlineData(0, 1.0)]
    [InlineData(-6, 1.25)]
    [InlineData(90, 1.5)]
    public void A_single_wrapped_label_keeps_its_position_and_has_a_smooth_contrasting_rim(
        int angle, double scale) => OnSta(() =>
    {
        var text = new TextBlock
        {
            Text = "AB CD", Width = 50, FontSize = 24, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, Foreground = Brushes.Black,
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(angle),
        };
        Canvas.SetLeft(text, 60);
        Canvas.SetTop(text, 20);
        var canvas = new Canvas();
        var label = Assert.IsType<GlyphOutline>(GlyphOutline.Automatic(text, true));
        label.Paint(new OverlayInk(Colors.Black, Colors.White));
        canvas.Children.Add(label);
        VisualTreeHelper.SetRootDpi(canvas, new DpiScale(scale, scale));
        canvas.Measure(new Size(140, 100));
        canvas.Arrange(new Rect(0, 0, 140, 100));
        canvas.UpdateLayout();

        int width = (int)(140 * scale), height = (int)(100 * scale);
        var image = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        image.Render(canvas);
        var pixels = new byte[4 * width * height];
        image.CopyPixels(pixels, 4 * width, 0);
        int black = 0, white = 0, soft = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 3] < 4) continue;
            Assert.InRange(i / 4 % width / scale, 40, 130);
            // The rim tops out at 94% coverage (240 of 255).
            if (pixels[i + 3] < 235) soft++;
            else if (pixels[i] < 50) black++;
            else if (pixels[i] > 210) white++;
        }
        Assert.True(black > 100 && white > 100 && soft > 20, $"ink={black}, rim={white}, fringe={soft}");
        Assert.True(label.IsAncestorOf(text));
        Assert.Equal(text.DesiredSize, label.DesiredSize);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_the_split_surface_needs_an_edge_and_switching_to_fixed_removes_it(bool lightInk) => OnSta(() =>
    {
        using var frame = MixedBackgroundOutlineTests.Caption(lightInk, outlined: true, split: true);
        var bounds = new Rect(20, 22, 210, 40);
        var (paper, ink, edge) = SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, bounds);
        var block = new TranslatedBlock("Beyond the hill", "山的另一邊", bounds, [bounds], 24, paper, ink)
        {
            TextOutline = edge,
        };
        var live = new RealtimeBlockWindow(1, new System.Drawing.Rectangle(0, 0, 260, 84),
            _ => (System.Drawing.Bitmap)frame.Clone(), "EN", "ZH-HANT", "#FFCC00", "#000000", 70,
            naturalBackground: true, sampleTextColor: true);
        var capture = new OverlayWindow([], [], 0, 0, 260, 84, "EN", "ZH-HANT", false);
        try
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(OverlayWindow).GetField("_isLoaded", flags)!.SetValue(capture, true);
            capture.UpdateBlocks([block], [], 0, 0, 260, 84, "EN", "ZH-HANT", false,
                CaptureBubbleBackdrop.Create(frame, [block]));
            AssertInk((Canvas)capture.FindName("BubbleTextCanvas"), outlined: false);

            typeof(RealtimeBlockWindow).GetField("_isLoaded", flags)!.SetValue(live, true);
            live.SetLines([block]);
            var canvas = (Canvas)live.FindName("TextCanvas");
            AssertInk(canvas, outlined: true);
            var fixedInk = new RealtimeBlockAppearance("#FFCC00", "#000000", 70, true, false, false, null, null);
            live.ApplyAppearance(fixedInk);
            var text = Assert.Single(Descendants(canvas).OfType<TextBlock>());
            Assert.Empty(Descendants(canvas).OfType<GlyphOutline>());
            Assert.Equal(Color.FromRgb(255, 204, 0), ((SolidColorBrush)text.Foreground).Color);
            live.ApplyAppearance(fixedInk with { SampleTextColor = true });
            AssertInk(canvas, outlined: true);
        }
        finally
        {
            capture.Close();
            live.Close();
        }

        void AssertInk(Canvas layer, bool outlined)
        {
            var rim = Assert.Single(Descendants(layer).OfType<GlyphOutline>());
            Assert.Equal(outlined, rim.HasEdge);
            var label = Assert.IsType<TextBlock>(rim.Child);
            var colour = ((SolidColorBrush)label.Foreground).Color;
            Assert.True(lightInk ? colour.R > 220 : colour.R < 35);
        }
    });

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public void A_label_beside_a_recovered_subtitle_does_not_shrink_it_to_the_emergency_floor(double dpi) => OnSta(() =>
    {
        var lines = new[] { new Rect(148, 54, 640, 73), new Rect(184, 117, 542, 80) };
        var block = new TranslatedBlock("I have two lines of text", "兩行字幕測試", Rect.Union(lines[0], lines[1]), [.. lines], 40);
        var label = new TranslatedBlock("Tag", "標記", new Rect(84, 57, 60, 42));
        var capture = new OverlayWindow([], [], 0, 0, 900, 300, "EN", "ZH-HANT", false);
        try
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(OverlayWindow).GetField("_dpiX", flags)!.SetValue(capture, dpi);
            typeof(OverlayWindow).GetField("_dpiY", flags)!.SetValue(capture, dpi);
            typeof(OverlayWindow).GetField("_physBounds", flags)!.SetValue(capture, new System.Drawing.Rectangle(0, 0, 900, 300));
            typeof(OverlayWindow).GetField("_isLoaded", flags)!.SetValue(capture, true);
            var canvas = (Canvas)capture.FindName("BubbleTextCanvas");
            double FontWith(List<TranslatedBlock> blocks)
            {
                capture.UpdateBlocks(blocks, [], 0, 0, 900, 300, "EN", "ZH-HANT", false);
                return Descendants(canvas).OfType<TextBlock>().Single(t => t.Text == block.TranslatedText).FontSize;
            }

            double alone = FontWith([block]);
            Assert.True(alone > 20);
            Assert.Equal(alone, FontWith([block, label]));
        }
        finally { capture.Close(); }
    });

    [Fact]
    public void BlackSourceWithWhiteOutlineReadsAsPlainWhiteOnTheFinalBlackBand() => OnSta(() =>
    {
        using var frame = MixedBackgroundOutlineTests.Caption(false, outlined: true, split: true);
        var bounds = new Rect(20, 22, 210, 40);
        var source = RealtimeNaturalBackground.SampleText(frame, bounds, Colors.Lime);
        Assert.NotNull(source.Outline);
        var window = new RealtimeBlockWindow(1, new System.Drawing.Rectangle(0, 0, 260, 84),
            _ => (System.Drawing.Bitmap)frame.Clone(), "EN", "ZH-HANT", "#FFCC00", "#000000", 100,
            naturalBackground: false, sampleTextColor: true);
        try
        {
            typeof(RealtimeBlockWindow).GetField("_isLoaded", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(window, true);
            window.SetLines([new TranslatedBlock("Beyond the hill", "山的另一邊", bounds, [bounds], 24)]);
            var layer = (Canvas)window.FindName("TextCanvas");
            layer.Measure(new Size(260, 84));
            layer.Arrange(new Rect(0, 0, 260, 84));
            layer.UpdateLayout();
            var label = Assert.Single(Descendants(layer).OfType<TextBlock>());
            Assert.True(((SolidColorBrush)label.Foreground).Color.R > 220);
            var bitmap = new RenderTargetBitmap(260, 84, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(layer);
            var pixels = new byte[260 * 84 * 4];
            bitmap.CopyPixels(pixels, 260 * 4, 0);
            int ink = 0;
            for (int p = 0; p < pixels.Length; p += 4)
                if (pixels[p + 3] > 180)
                {
                    Assert.True(pixels[p] > pixels[p + 3] * .8, $"pixel={pixels[p]}/{pixels[p+3]}");
                    ink++;
                }
            Assert.True(ink > 50);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("小字 Bloom", -5, 1.0, false, true)]
    [InlineData("錯綜的邊緣", 0, 1.0, false)]
    [InlineData("Edge 08, Test", -5, 1.25, false)]
    [InlineData("Hello 世界", 0, 1.5, true)]
    [InlineData("山と海 한글", 0, 1.25, true)]
    public void Edge_never_repaints_the_native_body(string value, int angle, double scale, bool light,
        bool coloured = false) => OnSta(() =>
    {
        var face = coloured ? Color.FromRgb(232, 95, 0) : light ? Colors.White : Colors.Black;
        var text = new TextBlock
        {
            Text = value, FontFamily = new FontFamily("Microsoft JhengHei UI"), FontSize = coloured ? 15 : 22,
            Foreground = new SolidColorBrush(face), FontWeight = FontWeights.SemiBold,
            RenderTransform = new RotateTransform(angle),
        };
        var canvas = new Canvas();
        Canvas.SetLeft(text, 10);
        Canvas.SetTop(text, 24);
        canvas.Children.Add(text);
        VisualTreeHelper.SetRootDpi(canvas, new DpiScale(scale, scale));
        var original = Draw();

        canvas.Children.Remove(text);
        var label = Assert.IsType<GlyphOutline>(GlyphOutline.Automatic(text, true));
        canvas.Children.Add(label);
        Assert.Equal(original, Draw());
        label.Paint(new OverlayInk(face, light ? Colors.Black : Colors.White));
        var outlined = Draw();
        int extra = 0, ink = 0;
        for (int p = 0; p < original.Length; p += 4)
        {
            // In premultiplied BGRA white contributes its alpha to every channel.
            // With zero blue in the face, subtracting blue recovers its coverage even on partial strokes.
            int body = light ? outlined[p] : outlined[p + 3] - outlined[p];
            Assert.InRange(Math.Abs(body - original[p + 3]), 0, 1);
            if (original[p + 3] > 128) ink++;
            if (outlined[p + 3] - original[p + 3] > 128) extra++;
        }
        Assert.True(extra > 100 && ink > 100);
        label.Paint(new OverlayInk(face));
        Assert.Equal(original, Draw());

        byte[] Draw()
        {
            canvas.Measure(new Size(240, 80));
            canvas.Arrange(new Rect(0, 0, 240, 80));
            canvas.UpdateLayout();
            int width = (int)(240 * scale), height = (int)(80 * scale);
            var image = new RenderTargetBitmap(width, height, scale * 96, scale * 96, PixelFormats.Pbgra32);
            image.Render(canvas);
            var pixels = new byte[4 * width * height];
            image.CopyPixels(pixels, 4 * width, 0);
            return pixels;
        }
    });

    [Fact]
    public void Refresh_reads_only_the_turned_text_footprint_and_can_remove_the_edge_without_relayout() => OnSta(() =>
    {
        var layer = new Canvas();
        // The outer two thirds of the patch can change without ever touching the glyphs.
        var surface = new Border { Width = 300, Height = 64, Background = Patch(300, 64, 195) };
        layer.Children.Add(surface);
        var text = new TextBlock
        {
            Text = "Aa 測試", FontSize = 20, Foreground = Brushes.Black,
            RenderTransform = new RotateTransform(-4),
        };
        var label = Assert.IsType<GlyphOutline>(GlyphOutline.Automatic(text, true));
        Canvas.SetLeft(label, 110);
        Canvas.SetTop(label, 18);
        layer.Children.Add(label);
        var plan = Assert.IsType<OverlayInkPlan>(OverlayInkPlan.Create(surface, [label]));
        var size = label.DesiredSize;
        Check(Colors.White, false);
        plan.Update(Patch(300, 64, 140));
        Check(Colors.White, true, either: true);
        plan.Update(Patch(2, 1, 0));
        Check(Colors.Black, false);
        plan.Update(Patch(1, 1, 1));
        Check(Colors.White, false);
        plan.Update(new SolidColorBrush(Color.FromArgb(236, 255, 255, 255)), Patch(300, 64, 185).ImageSource as BitmapSource);
        Check(Colors.Black, false);

        void Check(Color expected, bool edge, bool either = false)
        {
            Assert.Same(text, label.Child);
            Assert.Equal(size, label.DesiredSize);
            Assert.Equal(edge, label.HasEdge);
            if (!either) Assert.Equal(expected, ((SolidColorBrush)text.Foreground).Color);
        }
    });

    [Fact]
    public void A_block_shares_one_polarity_across_cells_and_preserves_coloured_ink() => OnSta(() =>
    {
        var layer = new Canvas();
        var surface = new Border { Width = 190, Height = 54, Background = Patch(190, 54, 90) };
        layer.Children.Add(surface);
        var red = Color.FromRgb(219, 46, 59);
        var cells = new List<GlyphOutline>();
        foreach (int x in new[] { 10, 120 })
        {
            var body = new TextBlock { Text = "Aa", FontSize = 24, Foreground = new SolidColorBrush(red) };
            var cell = Assert.IsType<GlyphOutline>(GlyphOutline.Automatic(body, true));
            Canvas.SetLeft(cell, x);
            cells.Add(cell);
            layer.Children.Add(cell);
        }
        var plan = Assert.IsType<OverlayInkPlan>(OverlayInkPlan.Create(surface, cells));
        Assert.All(cells, cell => Assert.False(cell.HasEdge));
        plan.Update(new SolidColorBrush(red));
        Assert.All(cells, cell =>
        {
            Assert.True(cell.HasEdge);
            Assert.Equal(red, ((SolidColorBrush)cell.Label.Foreground).Color);
        });
        plan.Update(Brushes.White);
        Assert.All(cells, cell => Assert.False(cell.HasEdge));
    });

    [Theory]
    [InlineData(0, 1, "暮色降臨 Dusk")]
    [InlineData(-6, 1.25, "Beyond the hill")]
    [InlineData(0, 1.5, "花開了 Bloom")]
    public void Refresh_keeps_the_colour_and_removes_the_edge_on_readable_teal(double angle, double dpi, string message) => OnSta(() =>
    {
        var face = Color.FromRgb(255, 220, 104);
        var teal = Color.FromRgb(21, 155, 145);
        var layer = new Canvas();
        VisualTreeHelper.SetRootDpi(layer, new DpiScale(dpi, dpi));
        var surface = new Border { Width = 280, Height = 76, Background = new SolidColorBrush(teal) };
        layer.Children.Add(surface);
        var text = new TextBlock
        {
            Text = message, FontSize = 26, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(face), RenderTransform = new RotateTransform(angle),
        };
        var label = Assert.IsType<GlyphOutline>(GlyphOutline.Automatic(text, true));
        Canvas.SetLeft(label, 18);
        Canvas.SetTop(label, 24);
        layer.Children.Add(label);
        var plan = Assert.IsType<OverlayInkPlan>(OverlayInkPlan.Create(surface, [label]));
        var size = label.DesiredSize;
        Assert.False(label.HasEdge);

        var patch = new ImageBrush(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr24, null,
            new byte[] { teal.B, teal.G, teal.R }, 3));
        plan.Update(Brushes.White);
        Assert.True(label.HasEdge);
        plan.Update(patch);
        Assert.False(label.HasEdge);
        plan.Update(new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)), (BitmapSource)patch.ImageSource);
        Assert.True(label.HasEdge);
        plan.Update(surface.Background);
        Assert.False(label.HasEdge);
        Assert.Equal(face, ((SolidColorBrush)text.Foreground).Color);
        Assert.Same(text, label.Child);
        Assert.Equal(size, label.DesiredSize);
    });

    [Fact]
    public void Refresh_tracks_the_last_rows_across_different_patch_sizes() => OnSta(() =>
    {
        var surface = new Border { Width = 220, Height = 99, Background = Brushes.Black };
        var layer = new Canvas();
        layer.Children.Add(surface);
        var ink = new SolidColorBrush(Color.FromRgb(255, 220, 104));
        var text = new TextBlock { Text = "暮色 Dusk", FontSize = 16, Foreground = ink };
        var label = Assert.IsType<GlyphOutline>(GlyphOutline.Automatic(text, true));
        Canvas.SetTop(label, 72);
        layer.Children.Add(label);
        var plan = Assert.IsType<OverlayInkPlan>(OverlayInkPlan.Create(surface, [label]));

        foreach (var (w, h) in new[] { (1, 3), (317, 131), (1500, 327) })
        {
            int stride = w * 3, split = h * 2 / 3 * stride;
            var pixels = new byte[stride * h];
            ImageBrush Frame() => new(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, pixels, stride));

            Array.Fill<byte>(pixels, 255, 0, split);
            plan.Update(Frame());
            Assert.False(label.HasEdge);
            Array.Clear(pixels, 0, split);
            Array.Fill<byte>(pixels, 255, split, pixels.Length - split);
            plan.Update(Frame());
            Assert.True(label.HasEdge);
        }
    });

    [Fact]
    public void Moving_picture_does_not_recolour_or_toggle_the_edges_of_a_stationary_group() => OnSta(() =>
    {
        var layer = new Canvas();
        var surface = new Border { Width = 260, Height = 80, Background = Brushes.White };
        layer.Children.Add(surface);
        var cells = new List<GlyphOutline>();
        foreach (int y in new[] { 5, 38 })
        {
            var body = new TextBlock { Text = "第一行 Second", FontSize = 24, Foreground = Brushes.Black };
            var cell = Assert.IsType<GlyphOutline>(GlyphOutline.Automatic(body, true));
            Canvas.SetTop(cell, y);
            cells.Add(cell);
            layer.Children.Add(cell);
        }
        var plan = Assert.IsType<OverlayInkPlan>(OverlayInkPlan.Create(surface, cells));
        Assert.All(cells, cell => Assert.False(cell.HasEdge));
        var split = Patch(260, 80, 70);
        for (int i = 0; i < 16; i++)
        {
            plan.Refresh(i % 3 == 0 ? Brushes.Black : i % 3 == 1 ? Brushes.White : split);
            Assert.All(cells, cell =>
            {
                Assert.Equal(Colors.Black, ((SolidColorBrush)cell.Label.Foreground).Color);
                Assert.True(cell.HasEdge);
            });
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rebuilding_the_same_caption_preserves_ink_but_a_new_translation_can_change_it(bool natural) => OnSta(() =>
    {
        var paper = System.Drawing.Color.White;
        System.Drawing.Bitmap Grab(System.Drawing.Rectangle rect)
        {
            var image = new System.Drawing.Bitmap(rect.Width, rect.Height);
            using var g = System.Drawing.Graphics.FromImage(image);
            g.Clear(paper);
            return image;
        }
        var window = new RealtimeBlockWindow(1, new System.Drawing.Rectangle(0, 0, 500, 200), Grab,
            "EN", "ZH-HANT", "#000000", "#000000", 15, naturalBackground: natural, sampleTextColor: true,
            mode: RealtimeBlockMode.Auto, orientation: RealtimeTextOrientation.Horizontal);
        try
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(RealtimeBlockWindow).GetField("_isLoaded", flags)!.SetValue(window, true);
            // Suppress the background loop only for automatic repair. A fixed
            // band must stay still on its own, even with sampled text enabled.
            if (natural) window.SetTranslationHidden(true);
            var canvas = (Canvas)window.FindName("TextCanvas");
            GlyphOutline Only() => Assert.Single(Descendants(canvas).OfType<GlyphOutline>());
            var a = new Rect(90, 80, 310, 48);
            var b = new Rect(94, 80, 310, 48);
            var first = new TranslatedBlock("Still here", "同一句字幕", a, [a], 32);
            window.SetLines([first]);
            var initial = Only();
            Assert.False(initial.HasEdge);
            paper = System.Drawing.Color.Black;
            var same = first with { Bounds = b, SourceLineBounds = [b] };
            window.SetLines([same]);
            Assert.NotSame(initial, Only());
            Assert.Equal(Colors.Black, ((SolidColorBrush)Only().Label.Foreground).Color);
            Assert.True(Only().HasEdge);
            var top = new Rect(90, 10, 310, 40);
            var other = new TranslatedBlock("Unrelated", "另行顯示", top, [top], 28);
            window.SetLines([other, same]);
            var rows = Descendants(canvas).OfType<GlyphOutline>().ToArray();
            Assert.Equal(2, rows.Length);
            var preserved = Assert.Single(rows, c => c.Label.Text == first.TranslatedText);
            var independent = Assert.Single(rows, c => c.Label.Text == other.TranslatedText);
            Assert.Equal(Colors.Black, ((SolidColorBrush)preserved.Label.Foreground).Color);
            Assert.True(preserved.HasEdge);
            Assert.Equal(Colors.White, ((SolidColorBrush)independent.Label.Foreground).Color);
            Assert.False(independent.HasEdge);
            // A detector may crop a long subtitle differently between frames.
            // The same word on a different row must still get fresh ink.
            var drift = new Rect(118, 65, 286, 46);
            window.SetLines([same with { Bounds = drift, SourceLineBounds = [drift] }]);
            Assert.Equal(Colors.Black, ((SolidColorBrush)Only().Label.Foreground).Color);
            Assert.True(Only().HasEdge);
            window.SetLines([same with { Bounds = top, SourceLineBounds = [top] }]);
            Assert.Equal(Colors.White, ((SolidColorBrush)Only().Label.Foreground).Color);
            Assert.False(Only().HasEdge);
            paper = System.Drawing.Color.White;
            window.SetLines([same]);
            Assert.Equal(Colors.Black, ((SolidColorBrush)Only().Label.Foreground).Color);
            paper = System.Drawing.Color.Black;
            window.SetLines([same with { TranslatedText = "另一句譯文" }]);
            Assert.Equal(Colors.White, ((SolidColorBrush)Only().Label.Foreground).Color);
            Assert.False(Only().HasEdge);
            Assert.Null(typeof(RealtimeBlockWindow).GetField("_naturalRefreshCts", flags)!.GetValue(window));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void A_panel_group_in_auto_mode_keeps_its_ink_across_a_pause_and_resume() => OnSta(() =>
    {
        int dark = 0, captures = 0;
        System.Drawing.Bitmap Grab(System.Drawing.Rectangle rect)
        {
            var image = new System.Drawing.Bitmap(rect.Width, rect.Height);
            using var g = System.Drawing.Graphics.FromImage(image);
            g.Clear(Volatile.Read(ref dark) == 0 ? System.Drawing.Color.White : System.Drawing.Color.Black);
            Interlocked.Increment(ref captures);
            return image;
        }

        var window = new RealtimeBlockWindow(1, new System.Drawing.Rectangle(0, 0, 500, 200), Grab,
            "EN", "ZH-HANT", "#000000", "#000000", 72, naturalBackground: true, sampleTextColor: true,
            mode: RealtimeBlockMode.Auto, orientation: RealtimeTextOrientation.Horizontal);
        try
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(RealtimeBlockWindow).GetField("_isLoaded", flags)!.SetValue(window, true);
            var row = new Rect(90, 30, 250, 40);
            var lower = new Rect(90, 80, 250, 40);
            var group = new TranslatedBlock("Still here", "整段翻譯即使換行也應該要保持一致的字色與描邊",
                Rect.Union(row, lower), [row, lower], 30) { ReadAs = RealtimeBlockMode.Panel };
            window.SetLines([group]);
            var labels = Descendants((Canvas)window.FindName("TextCanvas")).OfType<GlyphOutline>().ToArray();
            Assert.Equal(2, labels.Length);
            Assert.All(labels, label => Assert.False(label.HasEdge));

            Volatile.Write(ref dark, 1);
            var loop = new System.Windows.Threading.DispatcherFrame();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            bool sawProtection = false, changed = false;
            int resumedAt = 0;
            timer.Tick += (_, _) =>
            {
                sawProtection |= labels[0].HasEdge;
                changed |= labels.Any(label => Face(label) != Colors.Black || label.HasEdge != sawProtection);
                int count = Volatile.Read(ref captures);
                if (resumedAt == 0 && count >= 9)
                {
                    window.SetTranslationHidden(true);
                    Volatile.Write(ref dark, 0);
                    window.SetTranslationHidden(false);
                    resumedAt = count;
                }
                if ((resumedAt > 0 && count >= resumedAt + 8) || watch.Elapsed.TotalSeconds > 6)
                    loop.Continue = false;
            };
            timer.Start();
            try { System.Windows.Threading.Dispatcher.PushFrame(loop); }
            finally { timer.Stop(); }

            Assert.True(resumedAt > 0 && Volatile.Read(ref captures) >= resumedAt + 8);
            Assert.True(sawProtection);
            Assert.False(changed);
        }
        finally { window.Close(); }

        static Color Face(GlyphOutline label) => ((SolidColorBrush)label.Label.Foreground).Color;
    });

    private static ImageBrush Patch(int width, int height, int blackTo)
    {
        var data = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
            Array.Fill<byte>(data, 255, (width * y + blackTo) * 3, (width - blackTo) * 3);
        return new ImageBrush(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, data, width * 3));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }

    private static void OnSta(Action run)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { run(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
