using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverTranslate.Controls;
using OverTranslate.Layout;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using OverTranslate.Views.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class RealtimeAutoFitTests
{
    [Fact]
    public void ASharedGapCanBeBoughtWithPositionAlone()
    {
        var room = new Rect(0, 0, 200, 28);
        RealtimeAutoFit.Item Row(double x) => new(new Rect(x, 5, 70, 18), room,
            new Rect(x, 4, 65, 20), .65, 20, false, false);
        var result = RealtimeAutoFit.Fit([Row(20), Row(75)], 3);
        Assert.NotNull(result);
        Assert.All(result, p => Assert.Equal(1, p.Scale));
        Assert.True(result[0].Ink.Right + 3 <= result[1].Ink.Left);
    }

    [Fact]
    public void A_short_anchor_beside_the_frame_can_fit_above_the_minimum_scale()
    {
        var first = new RealtimeAutoFit.Item(new Rect(4, 2, 160, 17), new Rect(0, 0, 170, 24),
            new Rect(0, 0, 20, 24), .5, 25, false, false);
        var next = new RealtimeAutoFit.Item(new Rect(130, 2, 80, 17), new Rect(125, 0, 90, 24),
            new Rect(130, 0, 80, 24), .5, 25, false, false);
        var result = RealtimeAutoFit.Fit([first, next], 1);
        Assert.NotNull(result);
        Assert.True(result[0].Scale >= .75);
        Assert.True(result[0].Ink.Right + 1 <= result[1].Ink.Left);
        Assert.True(first.Room.Contains(result[0].Ink));
        Assert.True(Rect.Intersect(first.Source, result[0].Ink).Width >= 5.6);
    }

    [Fact]
    public void FallingBelowTheMinimumAbandonsTheWholeRun()
    {
        var room = new Rect(0, 0, 80, 25);
        var first = new RealtimeAutoFit.Item(new Rect(0, 0, 70, 24), room, room, .7, 30, false, false);
        Assert.Null(RealtimeAutoFit.Fit([first, first], 2));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public void NeighbouringCaptionsKeepTheirBackingAndFitTheirActualInk(double dpi) => OnSta(() =>
    {
        var rows = new[] { Line(89, 52, 78, 24, "開啟角色設定"), Line(177, 52, 78, 24, "調整顯示比例") };
        var frame = Draw(rows, dpi);
        Assert.Equal(2, frame.Labels.Length);
        Assert.Equal(2, frame.Plates.Length);
        Assert.All(frame.Labels, label => Assert.InRange(label.Em, 8.49, 24));
        Assert.True(frame.Labels[0].Pixels.Right < frame.Labels[1].Pixels.Left);
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.True(frame.Plates[i].Contains(frame.Labels[i].Pixels));
            Assert.Equal(rows[i].TranslatedText, frame.Labels[i].Text);
            Assert.Equal(0, frame.Plates[i].X + frame.Plates[i].Width / 2 -
                rows[i].Bounds.X - rows[i].Bounds.Width / 2, 3);
        }
    });

    [Fact]
    public void CaptionsWithHardBreaksRemainInReadingOrderEvenIfReceivedBackwards() => OnSta(() =>
    {
        var first = Line(150, 44, 132, 17, "第一站：\n出發大廳");
        var second = Line(151, 63, 126, 16, "第二站：\r\n中央車站");
        var last = Line(151, 84, 135, 19, "第三站：終點");
        var labels = Draw([last, second, first], 1.25).Labels;
        Assert.Equal(new[] { last.TranslatedText, second.TranslatedText, first.TranslatedText },
            labels.Select(l => l.Text));
        Assert.True(labels[2].Pixels.Bottom < labels[1].Pixels.Top);
        Assert.True(labels[1].Pixels.Bottom < labels[0].Pixels.Top);
    });

    [Fact]
    public void EmptyMarginsCanOverlapWithoutMovingTheInk_AndFixedTextKeepsItsSize() => OnSta(() =>
    {
        var clear = Draw([Line(105, 55, 66, 22, "甲"), Line(175, 55, 66, 22, "乙")], 1);
        Assert.True(clear.Plates[0].IntersectsWith(clear.Plates[1]));
        Assert.All(clear.Labels, label => Assert.Equal(1, label.Scale));
        var large = Draw([Line(89, 52, 78, 24, "開啟角色設定"), Line(177, 52, 78, 24, "調整顯示比例")], 1, 19);
        Assert.All(large.Labels, label => Assert.Equal(19, label.Em));
    });

    [Fact]
    public void APanelCanKeepItsSharedBackingAndClearTheFollowingItem() => OnSta(() =>
    {
        var paragraph = new TranslatedBlock("Details", "帳號資訊與裝備設定，返回選擇。",
            new Rect(87, 48, 157, 50), [new Rect(87, 48, 157, 25), new Rect(87, 73, 157, 25)]);
        var next = Line(94, 79, 149, 24, "整理背包");
        var frame = Draw([paragraph, next], 1.25, panel: true);
        Assert.Equal(2, frame.Plates.Length);
        Assert.Equal(3, frame.Labels.Length);
        Assert.Equal(paragraph.TranslatedText, frame.Labels[0].Text + frame.Labels[1].Text);
        Assert.Equal(next.TranslatedText, frame.Labels[2].Text);
        Assert.True(frame.Labels[1].Pixels.Bottom < frame.Labels[2].Pixels.Top);
    });

    [Fact]
    public void A_nearby_subtitle_cannot_shrink_only_the_last_row_of_a_panel() => OnSta(() =>
    {
        var paragraph = new TranslatedBlock("Details", "帳號資訊與裝備設定，返回選擇。",
            new Rect(87, 48, 157, 50), [new Rect(87, 48, 157, 25), new Rect(87, 73, 157, 25)])
            { ReadAs = RealtimeBlockMode.Panel };
        var next = Line(90, 99, 145, 24, "整理背包\n清點物品\n出發") with { ReadAs = RealtimeBlockMode.Subtitle };
        var frame = Draw([paragraph, next], 1.25, automaticColour: true, mixed: true);
        Assert.Equal(2, frame.Plates.Length);
        Assert.Equal(3, frame.Labels.Length);
        Assert.Equal(frame.Labels[0].Em, frame.Labels[1].Em, 1);
        Assert.True(frame.Labels[1].Pixels.Bottom < frame.Labels[2].Pixels.Top);
    });

    [Fact]
    public void AutomaticColourKeepsItsOutlineAndAHiddenNumberKeepsItsPlace() => OnSta(() =>
    {
        var hidden = Line(324, 52, 54, 24, "32") with { Hidden = true };
        var frame = Draw([Line(89, 52, 78, 24, "開啟角色設定"), hidden,
            Line(177, 52, 78, 24, "調整顯示比例")], 1.5, automaticColour: true);
        Assert.Equal(2, frame.Labels.Length);
        Assert.True(frame.Labels[0].Pixels.Right < frame.Labels[1].Pixels.Left);
        Assert.True(frame.Labels[1].Pixels.Right < hidden.Bounds.Left);
    });

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public void ATransparentCaptionCanWrapWiderWithoutMovingTheBacking(double dpi) => OnSta(() =>
    {
        var paragraph = new TranslatedBlock("Details", "請先打開選單，檢查所有設定是否正確，然後回到主畫面重新開始遊戲，記得先存檔。",
            new Rect(132.4, 49.7, 93.2, 29), [new Rect(132.4, 49.7, 93.2, 14.5), new Rect(132.4, 64.2, 93.2, 14.5)]);
        var next = Line(133, 80, 92, 21, "準備開始");
        var frame = Draw([paragraph, next], dpi, automaticColour: true, opacity: 0);
        Assert.Equal(2, frame.Plates.Length);
        Assert.Equal(2, frame.Labels.Length);
        Assert.Equal(paragraph.TranslatedText, frame.Labels[0].Text);
        Assert.True(frame.Labels[0].Pixels.Width > frame.Plates[0].Width);
        Assert.True(frame.Labels[0].Pixels.Bottom < frame.Labels[1].Pixels.Top);
        Assert.All(frame.Labels, label => Assert.True(label.Em >= 8.49));

        // The original rectangle is entirely white. Ink that wraps wider
        // must still be readable on the black beyond it, also on a vertical page.
        foreach (bool vertical in new[] { false, true })
        {
            var mixed = Draw([paragraph with { RunsAcross = vertical }, next with { RunsAcross = vertical }],
                dpi, automaticColour: true, opacity: 0, vertical: vertical, whiteStrip: true);
            Assert.True(mixed.Labels[0].Edge);
        }
    });

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public void AChineseBalloonCanReflowWhenItMustClearTheNextRow(double dpi) => OnSta(() =>
    {
        var balloon = new TranslatedBlock("Directions", "請先打開選單，檢查所有設定是否正確，然後回到主畫面重新開始遊戲，記得先存檔。",
            new Rect(132.4, 49.7, 93.2, 29), [new Rect(132.4, 49.7, 93.2, 14.5), new Rect(132.4, 64.2, 93.2, 14.5)])
            { IsSpeechBalloon = true };
        var next = Line(133, 80, 92, 21, "準備開始");
        var frame = Draw([balloon, next], dpi, automaticColour: true, opacity: 0);
        Assert.Equal(balloon.TranslatedText, frame.Labels[0].Text);
        Assert.True(frame.Labels[0].Pixels.Width > frame.Plates[0].Width);
        Assert.True(frame.Labels[0].Pixels.Bottom < frame.Labels[1].Pixels.Top);
    });

    [Theory]
    [InlineData("遇到", true)]
    [InlineData("A\u0302\u0323\u0301\u0332g\u0332", false)]
    [InlineData("Åg", false)]
    [InlineData("الع", false)]
    [InlineData("🧭😅", false)]
    public void TightLeadingRequiresClearanceForEveryShapedRow(string middle, bool fits) => OnSta(() =>
    {
        var paragraph = new TranslatedBlock("Directions",
            $"請沿著山裡的小徑往前走，{middle}岔路就左轉，轉角有一家小店，店主會告訴你接下來的事情。",
            new Rect(154.6, 47.3, 97.4, 26.5), [new Rect(154.6, 47.3, 97.4, 13.25), new Rect(154.6, 60.55, 97.4, 13.25)]);
        var next = Line(152, 75.8, 94, 22, "我馬上回來。");
        var labels = Draw([paragraph, next], 1.5).Labels;
        Assert.Equal(paragraph.TranslatedText, labels[0].Text);
        Assert.True(labels[0].Em >= 8.49);
        if (fits)
        {
            Assert.True(labels[0].Pixels.Bottom < labels[1].Pixels.Top);
            Assert.True(double.IsFinite(labels[0].LineHeight));
        }
        else Assert.True(double.IsNaN(labels[0].LineHeight));
    });

    [Theory]
    [InlineData(1.5, 118)]
    [InlineData(2, 124)]
    public void Wider_wrapping_cannot_move_ink_over_an_empty_neighbour(double dpi, double width) => OnSta(() =>
    {
        const string text = "換上旅行服，搭乘北行列車到終點。到了山腳通知接待人員等候。";
        var paragraph = new TranslatedBlock("Train", text, new Rect(129.4, 47.7, width, 32),
            [new Rect(129.4, 47.7, width, 16), new Rect(129.4, 63.7, width, 16)]);
        var empty = Line(129.4 + width - 1.25, 50, 31, 18, "");
        var next = Line(130.4, 81.25, width, 21, "準備啟程");
        var labels = Draw([paragraph, empty, next], dpi, automaticColour: true, opacity: 0).Labels;
        Assert.Equal(2, labels.Length);
        Assert.True(labels[0].Pixels.Right <= Math.Ceiling(empty.Bounds.Left));
        Assert.Equal(text, labels[0].Text);
    });

    [Fact]
    public void Moving_a_repaired_menu_label_keeps_clear_of_the_outer_margin() => OnSta(() =>
    {
        var name = Line(16, 47.35, 156, 26.3, "往山裡尋找失落的寶");
        var count = Line(212, 50.16, 27, 19.68, "3");
        var frame = Draw([name, count], 1, automaticColour: true, natural: true);
        Assert.Equal(2, frame.Labels.Length);
        Assert.True(frame.Labels[0].Pixels.Right < frame.Labels[1].Pixels.Left);
        Assert.True(frame.Labels[0].Pixels.Left >= 9, frame.Labels[0].ToString());
        Assert.True(frame.Labels[0].Em >= 20);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Independent_menu_commands_do_not_read_as_one_phrase(bool natural) => OnSta(() =>
    {
        var save = new TranslatedBlock("Save", "儲存目前遊戲進度", new Rect(139, 78, 74, 31));
        var load = new TranslatedBlock("Load", "讀取最近一次存檔", new Rect(232, 71, 80, 41));
        var frame = Draw([load, save], 1.25, automaticColour: true, natural: natural);
        Assert.Equal(2, frame.Labels.Length);
        double space = frame.Labels[0].Pixels.Left - frame.Labels[1].Pixels.Right;
        Assert.True(space >= 10, $"Only {space} pixels between the two commands");
        Assert.All(frame.Labels, label => Assert.True(label.Em >= 12));
    });

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public void A_second_collision_reuses_an_empty_surface(double dpi) => OnSta(() =>
    {
        var rows = new[] { Line(89, 52, 78, 24, "開啟角色設定"), Line(177, 52, 78, 24, "調整顯示比例") };
        Assert.Equal(Draw(rows, dpi).Labels, Draw(rows, dpi, repeat: true).Labels);
    });

    private static TranslatedBlock Line(double x, double y, double width, double height, string text) =>
        new("Item", text, new Rect(x, y, width, height));

    private sealed record Label(string Text, Rect Pixels, double Em, double Scale, double LineHeight, bool Edge);

    // Use WPF's painted coverage, independently of the solver's own design bounds.
    private static (Label[] Labels, Rect[] Plates) Draw(TranslatedBlock[] rows, double dpi,
        double? fixedSize = null, bool panel = false, bool automaticColour = false,
        int opacity = RealtimeSubtitleColors.DefaultScrimOpacity, bool vertical = false, bool whiteStrip = false,
        bool mixed = false, bool natural = false, bool repeat = false)
    {
        const int width = 460, height = 170;
        System.Drawing.Bitmap? Grab(System.Drawing.Rectangle region)
        {
            if (!automaticColour) return null;
            var frame = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            if (whiteStrip)
            {
                using var g = System.Drawing.Graphics.FromImage(frame);
                g.FillRectangle(System.Drawing.Brushes.White, 124, 0, 112, height);
            }
            return frame;
        }
        var window = new RealtimeBlockWindow(0, new System.Drawing.Rectangle(0, 0, width, height), Grab,
            panel ? "EN" : "JA", "ZH-HANT", RealtimeSubtitleColors.DefaultText, RealtimeSubtitleColors.DefaultScrim,
            opacity, sampleTextColor: automaticColour, fixedFontSize: fixedSize, naturalBackground: natural,
            orientation: vertical ? RealtimeTextOrientation.Vertical : RealtimeTextOrientation.Horizontal,
            mode: mixed ? RealtimeBlockMode.Auto : panel ? RealtimeBlockMode.Panel : RealtimeBlockMode.Subtitle,
            align: RealtimeTextAlign.Auto);
        try
        {
            var root = (Grid)window.FindName("Root");
            window.Content = null;
            VisualTreeHelper.SetRootDpi(root, new DpiScale(dpi, dpi));
            void Set(string field, object value) => typeof(RealtimeBlockWindow)
                .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, value);
            Set("_isLoaded", true);
            Set("_dpiX", dpi);
            Set("_dpiY", dpi);
            window.SetLines(rows);
            if (repeat)
            {
                var field = typeof(RealtimeBlockWindow).GetField("_inkBuffer", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var buffer = Assert.IsType<RenderTargetBitmap>(field.GetValue(window));
                window.SetLines([]);
                window.SetLines(rows);
                Assert.Same(buffer, field.GetValue(window));
                byte[] data = new byte[buffer.PixelHeight * buffer.PixelWidth * 4];
                buffer.CopyPixels(data, buffer.PixelWidth * 4, 0);
                Assert.Equal(-1, data.AsSpan().IndexOfAnyExcept((byte)0));
            }
            var size = new Size(width / dpi, height / dpi);
            root.Measure(size);
            root.Arrange(new Rect(size));

            Label Read(Border box)
            {
                var child = panel || mixed && box.Child is Viewbox ? Assert.IsType<Viewbox>(box.Child).Child : box.Child;
                var label = automaticColour ? Assert.IsType<GlyphOutline>(child).Label : Assert.IsType<TextBlock>(child);
                var target = new RenderTargetBitmap(width, height, dpi * 96, dpi * 96, PixelFormats.Pbgra32);
                target.Render(box);
                byte[] pixels = new byte[width * height * 4];
                target.CopyPixels(pixels, width * 4, 0);
                var ink = Rect.Empty;
                for (int i = 0; i < width * height; i++)
                    if (pixels[i * 4 + 3] >= 64) ink.Union(new Rect(i % width, i / width, 1, 1));
                Assert.False(ink.IsEmpty);
                double scale = ((Transform)label.TransformToAncestor(root)).Value.Transform(new Vector(0, 1)).Length;
                return new Label(label.Text, ink, label.FontSize * scale, scale, label.LineHeight,
                    child is GlyphOutline { HasEdge: true });
            }

            var texts = root.Children.OfType<Canvas>().Single(c => c.Name == "TextCanvas");
            var scrims = root.Children.OfType<Canvas>().Single(c => c.Name == "ScrimCanvas");
            return (texts.Children.Cast<Border>().Select(Read).ToArray(),
                scrims.Children.Cast<Border>().Select(b => new Rect(Canvas.GetLeft(b) * dpi, Canvas.GetTop(b) * dpi,
                    b.Width * dpi, b.Height * dpi)).ToArray());
        }
        finally { window.Close(); }
    }

    private static void OnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
