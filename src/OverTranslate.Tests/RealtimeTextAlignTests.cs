using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using OverTranslate.Layout;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using OverTranslate.Views.Realtime;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>
/// 譯文對齊: reading a group's alignment off its rows, what each value comes to on a group, the
/// value as a mode stores it, and the overlay drawing by it — with the two presets that read one
/// way only drawing exactly as before the value existed.
/// </summary>
public class RealtimeTextAlignTests
{
    // Three rows of 30px type, set flush left, centred and flush right on x = 100…500.
    private static readonly Rect[] FlushLeft = [new(100, 0, 400, 30), new(100, 40, 260, 30), new(100, 80, 330, 30)];
    private static readonly Rect[] Centred = [new(100, 0, 400, 30), new(170, 40, 260, 30), new(135, 80, 330, 30)];
    private static readonly Rect[] FlushRight = [new(100, 0, 400, 30), new(240, 40, 260, 30), new(170, 80, 330, 30)];

    // ── Reading the source ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void RowsThatLineUpOnTheLeftOrCentre_AreReadAsThat()
    {
        Assert.Equal(SourceAlignment.Left, RealtimeSourceAlignment.Of(FlushLeft));
        Assert.Equal(SourceAlignment.Center, RealtimeSourceAlignment.Of(Centred));
    }

    [Fact]
    public void RowsThatLineUpOnTheRight_SayNothing()
    {
        // No 靠右 to choose, so none to guess; and not taken for centred either.
        Assert.Null(RealtimeSourceAlignment.Of(FlushRight));
    }

    [Fact]
    public void EdgesAStrokeOrTwoApart_StillLineUp()
    {
        // 0.3 of a 30px row is 9px: a box drawn a few pixels off by recognition is still the margin.
        Rect[] rows = [new(100, 0, 400, 30), new(106, 40, 250, 30), new(97, 80, 330, 30)];
        Assert.Equal(SourceAlignment.Left, RealtimeSourceAlignment.Of(rows));
    }

    [Fact]
    public void RowsOfOneWidth_SayNothing()
    {
        Rect[] rows = [new(100, 0, 400, 30), new(104, 40, 396, 30)];
        Assert.Null(RealtimeSourceAlignment.Of(rows));
    }

    [Fact]
    public void RaggedRows_SayNothing()
    {
        // A name plate joined to its line: neither edge nor centre agree.
        Rect[] rows = [new(100, 0, 120, 30), new(180, 40, 500, 30)];
        Assert.Null(RealtimeSourceAlignment.Of(rows));
    }

    [Fact]
    public void ASingleRow_SaysNothing_EvenInPieces()
    {
        Assert.Null(RealtimeSourceAlignment.Of(null));
        Assert.Null(RealtimeSourceAlignment.Of([new Rect(100, 0, 400, 30)]));
        // Two pieces side by side are one row, not two.
        Assert.Null(RealtimeSourceAlignment.Of([new Rect(100, 0, 150, 30), new Rect(300, 2, 200, 28)]));
    }

    [Fact]
    public void BrokenBoxes_AreLeftOut()
    {
        Assert.Null(RealtimeSourceAlignment.Of([new Rect(100, 0, 400, 30), Rect.Empty]));
        Assert.Equal(SourceAlignment.Left, RealtimeSourceAlignment.Of([.. FlushLeft, new Rect(0, 0, 0, 30)]));
    }

    // ── What each value comes to ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(RealtimeBlockMode.Subtitle)]
    [InlineData(RealtimeBlockMode.Panel)]
    public void Automatic_FollowsTheRows_AndLeavesTheRestAsDrawn(RealtimeBlockMode drawnAs)
    {
        Assert.Equal(SourceAlignment.Left, RealtimeSourceAlignment.For(RealtimeTextAlign.Auto, drawnAs, FlushLeft));
        Assert.Equal(SourceAlignment.Center, RealtimeSourceAlignment.For(RealtimeTextAlign.Auto, drawnAs, Centred));
        Assert.Null(RealtimeSourceAlignment.For(RealtimeTextAlign.Auto, drawnAs, FlushRight));
        Assert.Null(RealtimeSourceAlignment.For(RealtimeTextAlign.Auto, drawnAs, [new Rect(100, 0, 400, 30)]));
        Assert.Null(RealtimeSourceAlignment.For(RealtimeTextAlign.Auto, drawnAs, null));
    }

    [Fact]
    public void AnAskedForValue_IgnoresTheRows()
    {
        foreach (var rows in new[] { FlushLeft, Centred, FlushRight, [new Rect(100, 0, 400, 30)] })
        {
            Assert.Equal(SourceAlignment.Center, RealtimeSourceAlignment.For(RealtimeTextAlign.Center, RealtimeBlockMode.Subtitle, rows));
            Assert.Equal(SourceAlignment.Center, RealtimeSourceAlignment.For(RealtimeTextAlign.Center, RealtimeBlockMode.Panel, rows));
            Assert.Equal(SourceAlignment.Left, RealtimeSourceAlignment.For(RealtimeTextAlign.Left, RealtimeBlockMode.Subtitle, rows));
            // A panel too, so the band it falls back to follows 靠左 (the user agreed, 2026-11-19).
            Assert.Equal(SourceAlignment.Left, RealtimeSourceAlignment.For(RealtimeTextAlign.Left, RealtimeBlockMode.Panel, rows));
        }
    }

    // ── The value in a mode ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void ThePresets_HoldWhatTheyDrewWith()
    {
        Assert.Equal(RealtimeTextAligns.Auto, RealtimePresets.Create(RealtimePresets.StandardId).Align);
        Assert.Equal(RealtimeTextAligns.Center, RealtimePresets.Create(RealtimePresets.SubtitleId).Align);
        Assert.Equal(RealtimeTextAligns.Left, RealtimePresets.Create(RealtimePresets.InterfaceId).Align);
        Assert.Equal(RealtimeTextAlign.Auto, ResolvedProfile.Standard.Align);
        Assert.Equal(RealtimeTextAlign.Center, ResolvedProfile.Subtitle.Align);
        Assert.Equal(RealtimeTextAlign.Left, ResolvedProfile.Interface.Align);
    }

    [Theory]
    [InlineData(null, RealtimePresets.SubtitleId, RealtimeTextAligns.Center)]
    [InlineData("left", RealtimePresets.SubtitleId, RealtimeTextAligns.Left)]
    [InlineData(" CENTER ", RealtimePresets.StandardId, RealtimeTextAligns.Center)]
    [InlineData("auto", RealtimePresets.InterfaceId, RealtimeTextAligns.Auto)]
    [InlineData("Right", RealtimePresets.InterfaceId, RealtimeTextAligns.Left)]
    [InlineData("", RealtimePresets.StandardId, RealtimeTextAligns.Auto)]
    public void AStoredValue_IsReadOrFollowsThePreset(string? stored, string basedOn, string expected)
    {
        var mode = new RealtimeProfile { Id = "m", BasedOn = basedOn, Align = stored };
        Assert.Equal(expected, mode.Filled().Align);
    }

    [Fact]
    public void AFileWithoutTheValue_FollowsThePreset()
    {
        var settings = SettingsService.Parse(
            """
            {"Realtime":{"Profiles":[{"Id":"a","Name":"A","BasedOn":"interface","SentenceMerge":"Passage"},{"Id":"b","Name":"B","BasedOn":"subtitle","Align":"Left"}]}}
            """);

        Assert.Null(settings.Realtime.Profiles[0].Align);
        Assert.Equal(RealtimeTextAlign.Left, settings.Realtime.ResolveProfile("a").Align);
        Assert.Equal(RealtimeTextAlign.Left, settings.Realtime.ResolveProfile("b").Align);
        Assert.Contains("\"Align\": \"Left\"", SettingsService.Serialize(settings).Replace("\":\"", "\": \""));
    }

    [Fact]
    public void TheValue_IsModifiedAndPutBackLikeAnyOther()
    {
        var mode = new RealtimeProfile { Id = "m", BasedOn = RealtimePresets.SubtitleId, Align = RealtimeTextAligns.Center };
        // The preset's own value is stored as following it.
        Assert.False(RealtimeProfileEditing.IsSet(RealtimeProfileEditing.WithoutTemplateValues(mode), ProfileParam.Align));

        mode.Align = RealtimeTextAligns.Left;
        var tidy = RealtimeProfileEditing.WithoutTemplateValues(mode);
        Assert.True(RealtimeProfileEditing.IsSet(tidy, ProfileParam.Align));
        Assert.Equal(1, RealtimeProfileEditing.ModifiedCount(tidy));
        Assert.DoesNotContain(ProfileParam.Align, RealtimeProfileEditing.Advanced);
        Assert.True(RealtimeProfileEditing.IsHorizontalOnly(ProfileParam.Align));

        RealtimeProfileEditing.Clear(tidy, ProfileParam.Align);
        Assert.Null(tidy.Align);
        Assert.Null(RealtimeProfileEditing.ResetAll(mode).Align);
    }

    [Fact]
    public void AChangeOfAlignmentAlone_ReadsNothingAgain()
    {
        var left = ResolvedProfile.Standard with { Align = RealtimeTextAlign.Left };
        Assert.True(left.ReadsLike(ResolvedProfile.Standard));
        Assert.NotEqual(ResolvedProfile.Standard, left);
        Assert.False((left with { IgnoreSmallFraction = 0.2 }).ReadsLike(ResolvedProfile.Standard));
        // Not in the line the replay reports open with, so they stay byte for byte as before.
        Assert.Equal(ResolvedProfile.Standard.Describe(), left.Describe());
    }

    // ── Drawing ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 字幕・漫畫 draws every group as a band round its source's centre, as before 譯文對齊 — a flush
    /// left passage included: what it draws is what the same group drawn with no alignment at all,
    /// the band's old path, comes to.
    /// </summary>
    [Fact]
    public void SubtitlesDrawAsBefore() => OnSta(() =>
    {
        TranslatedBlock[] groups =
        [
            Group("左揃えの対話", "靠左的對話框。", FlushLeft),
            Group("中央の字幕", "置中的字幕。", Centred),
            Group("右の説明", "靠右的說明。", FlushRight),
            new("一行", "單行字幕", new Rect(200, 150, 300, 30)),
        ];
        var drawn = Draw(RealtimeBlockMode.Subtitle, ResolvedProfile.Subtitle.Align, groups);
        var before = DrawLines(groups, alignment: null);
        Assert.Equal(before, drawn);
    });

    /// <summary>
    /// 遊戲介面・聊天室 splits each group back into its rows, each from its source row's left edge, as
    /// before 譯文對齊, whichever way the source is set; a group it cannot split is a band set from
    /// its source's left edge, as 靠左 sets any band.
    /// </summary>
    /// <remarks>
    /// That band was centred, as before 譯文對齊, until the user agreed (2026-11-19) to it following
    /// 靠左 once the corpus showed it to be rare — see <see cref="RealtimeSourceAlignment.For"/>.
    /// The rows are still exactly as before.
    /// </remarks>
    [Fact]
    public void InterfaceDrawsItsRowsAsBefore_AndItsBandFromTheLeft() => OnSta(() =>
    {
        foreach (var rows in new[] { FlushLeft, Centred, FlushRight })
        {
            var group = Group("ui", "第一列項目 第二列 第三列項目", rows);
            var drawn = Texts(RealtimeBlockMode.Panel, ResolvedProfile.Interface.Align, [group]);
            Assert.Equal(3, drawn.Count);
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(rows[i].X, Canvas.GetLeft(drawn[i]), 6);
                Assert.Equal(HorizontalAlignment.Left, Assert.IsType<Viewbox>(drawn[i].Child).HorizontalAlignment);
            }
        }

        // Rows it cannot flow the translation through (one of them has no width): drawn as the
        // band, from the source's left edge as 靠左 sets one, no longer round its centre.
        var whole = Group("ui", "第一列項目 第二列 第三列項目", [.. FlushLeft, new Rect(100, 120, 0, 30)]);
        var band = Assert.Single(Texts(RealtimeBlockMode.Panel, ResolvedProfile.Interface.Align, [whole]));
        Assert.Equal(DrawLines([whole], alignment: SourceAlignment.Left), Draw(RealtimeBlockMode.Panel, ResolvedProfile.Interface.Align, [whole]));
        Assert.NotEqual(DrawLines([whole], alignment: null), Draw(RealtimeBlockMode.Panel, ResolvedProfile.Interface.Align, [whole]));
        Assert.Equal(HorizontalAlignment.Left, Assert.IsType<TextBlock>(band.Child).HorizontalAlignment);
        Assert.Equal(100 - band.Padding.Left, Canvas.GetLeft(band), 6);
    });

    [Fact]
    public void Automatic_SetsAFlushLeftPassageFromItsLeftEdge() => OnSta(() =>
    {
        var group = Group("左揃えの対話", "短譯文。", FlushLeft) with { ReadAs = RealtimeBlockMode.Subtitle };
        var text = Assert.Single(Texts(RealtimeBlockMode.Auto, RealtimeTextAlign.Auto, [group]));
        Assert.Equal(100 - text.Padding.Left, Canvas.GetLeft(text), 6);
        Assert.Equal(HorizontalAlignment.Left, Assert.IsType<TextBlock>(text.Child).HorizontalAlignment);
        Assert.Equal(TextAlignment.Left, ((TextBlock)text.Child).TextAlignment);

        // Centred rows, rows set flush right, one row, rows of one width: the band as it always was.
        TranslatedBlock[] asBefore =
        [
            Group("中央の字幕", "置中的字幕。", Centred) with { ReadAs = RealtimeBlockMode.Subtitle },
            Group("右の説明", "短譯文。", FlushRight) with { ReadAs = RealtimeBlockMode.Subtitle },
            new("一行", "單行", new Rect(200, 150, 300, 30)) { ReadAs = RealtimeBlockMode.Subtitle },
            Group("同じ幅", "同寬兩列。", [new Rect(100, 0, 400, 30), new Rect(102, 40, 398, 30)]) with { ReadAs = RealtimeBlockMode.Subtitle },
        ];
        Assert.Equal(DrawLines(asBefore, alignment: null), Draw(RealtimeBlockMode.Auto, RealtimeTextAlign.Auto, asBefore));
    });

    [Fact]
    public void AComicTranslationCentresEachWrappedLineUnlessSetToLeft() => OnSta(() =>
    {
        Rect[] rows = [new(128, 40, 44, 30), new(92, 66, 116, 30), new(112, 92, 76, 30)];
        var source = new OcrTextBlock("OUT ON THE RIVER!", rows.Aggregate(Rect.Union), rows, 20)
        {
            ReadAs = RealtimeBlockMode.Subtitle,
            IsSpeechBalloon = true,
        };
        var line = RealtimeTranslationSession.ForOverlay(source, "小船已經開到河中央了！", filter: false);
        foreach (var mode in new[] { RealtimeBlockMode.Auto, RealtimeBlockMode.Subtitle })
        {
            var band = Assert.Single(Texts(mode, RealtimeTextAlign.Auto, [line], "EN"));
            var text = Assert.IsType<TextBlock>(band.Child);
            Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
            Assert.Equal(TextAlignment.Center, text.TextAlignment);
            Assert.Equal(150, Canvas.GetLeft(band) + band.Width / 2, 6);
            text.Measure(new Size(band.Width - band.Padding.Left - band.Padding.Right, double.PositiveInfinity));
            Assert.True(text.DesiredSize.Height > text.FontSize * 1.5);
            Assert.True(text.DesiredSize.Height <= band.Height - band.Padding.Top - band.Padding.Bottom);

            var left = Assert.Single(Texts(mode, RealtimeTextAlign.Left, [line], "EN"));
            Assert.Equal(TextAlignment.Left, Assert.IsType<TextBlock>(left.Child).TextAlignment);
        }
    });

    [Fact]
    public void AComicTranslationUpdatesItsAlignmentEvenWhenTheWordsAndBoundsStayPut() => OnSta(() =>
    {
        var window = Window(RealtimeBlockMode.Subtitle, RealtimeTextAlign.Auto, "EN");
        try
        {
            ((FrameworkElement)window.FindName("Root")).RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            var canvas = (Canvas)window.FindName("TextCanvas");
            var line = Group("ON THE BRIDGE!", "我們已經走到橋上了！",
                [new(120, 40, 60, 30), new(90, 68, 120, 30), new(110, 96, 80, 30)]);
            foreach (bool balloon in new[] { false, true, false })
            {
                window.SetLines([line with { IsSpeechBalloon = balloon }]);
                var text = Assert.IsType<TextBlock>(Assert.Single(canvas.Children.Cast<Border>()).Child);
                Assert.Equal(balloon ? TextAlignment.Center : TextAlignment.Left, text.TextAlignment);
            }
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(1.0, "湖面上有好多小星星")]
    [InlineData(1.5, "「好天氣，去散步吧！」")]
    [InlineData(2.0, "走過小橋，看看湖面。")]
    [InlineData(1.25, "看見A12號小船了嗎")]
    public void AChineseBalloonBalancesRowsWithinItsMeasuredHeight(double scale, string text) => OnSta(() =>
    {
        const double size = 18;
        var dpi = new DpiScale(scale, scale);
        var label = new TextBlock
        {
            FontFamily = TranslatedTextFont.For("ZH-HANT"), FontSize = size,
            FontWeight = TranslatedTextFont.WeightFor("ZH-HANT"), Text = text,
            TextWrapping = TextWrapping.Wrap,
        };
        System.Windows.Media.VisualTreeHelper.SetRootDpi(label, dpi);
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        // A lone final glyph in the plain case. Leave several glyphs to wrap
        // in the punctuation cases, where WPF can hang a mark at the margin.
        double width = label.DesiredSize.Width * (text.Contains('，') ? .72 : .90);
        var available = new Size(width, double.PositiveInfinity);
        label.Measure(available);
        var room = new Size(width, label.DesiredSize.Height);
        var face = new System.Windows.Media.Typeface(label.FontFamily, label.FontStyle, label.FontWeight, label.FontStretch);
        var layout = new RealtimeBalloonText();
        string wrapped = layout.Wrap(text, face, size, room, dpi);
        var rows = wrapped.Split('\n');
        Assert.Equal(2, rows.Length);
        Assert.Equal(text, string.Concat(rows));
        Assert.All(rows, row =>
        {
            Assert.True(row.Count(char.IsLetter) >= 2);
            Assert.DoesNotContain(row[0], "，。！」");
            Assert.DoesNotContain(row[^1], "「");
        });
        if (text.Contains('，')) Assert.EndsWith("，", rows[0]);
        if (text.Contains("A12")) Assert.Contains("A12", wrapped);
        label.Text = wrapped;
        label.Measure(available);
        Assert.True(label.DesiredSize.Height <= room.Height);
        Assert.True(label.DesiredSize.Width <= room.Width);
        Assert.Equal(wrapped, layout.Wrap(wrapped, face, size, room, dpi));
        Assert.Same(wrapped, layout.Wrap(text, face, size, room, dpi));
        Assert.Equal(text, layout.Wrap(text, face, size, new Size(width * 2, room.Height), dpi));
        const string connected = "前往Team\u00A0A營地";
        Assert.Equal(connected, layout.Wrap(connected, face, size, room, dpi));
    });

    [Theory]
    [InlineData(null)]
    [InlineData(18.0)]
    public void NeighbouringBalloonsKeepTheirSizeAndDoNotShareSpace(double? fixedSize) => OnSta(() =>
    {
        var window = new RealtimeBlockWindow(0, new System.Drawing.Rectangle(0, 0, 390, 200),
            _ => null, "EN", "ZH-HANS", "#FFFFFF", "#000000", 70,
            fixedFontSize: fixedSize, align: RealtimeTextAlign.Auto);
        try
        {
            ((FrameworkElement)window.FindName("Root")).RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            var canvas = (Canvas)window.FindName("TextCanvas");
            var left = Group("THE LAKE IS BLUE.", "湖水今天看起来好蓝啊",
                [new(46, 35, 104, 34), new(18, 65, 160, 34), new(50, 95, 96, 34)]);
            var right = Group("THE SKY IS CLEAR.", "天空今天看起来很晴朗",
                [new(242, 35, 100, 34), new(212, 65, 160, 34), new(244, 95, 96, 34)]);
            window.SetLines([left, right]);
            var ordinary = canvas.Children.Cast<Border>().ToArray();
            window.SetLines([left with { IsSpeechBalloon = true }, right with { IsSpeechBalloon = true }]);
            var bands = canvas.Children.Cast<Border>().ToArray();
            Assert.Equal(2, bands.Length);
            Assert.True(Canvas.GetLeft(bands[0]) + bands[0].Width <= Canvas.GetLeft(bands[1]));
            for (int i = 0; i < bands.Length; i++)
            {
                var before = Assert.IsType<TextBlock>(ordinary[i].Child);
                var text = Assert.IsType<TextBlock>(bands[i].Child);
                Assert.Equal(before.Text, text.Text.ReplaceLineEndings(""));
                Assert.Equal(fixedSize ?? before.FontSize, text.FontSize);
                Assert.Equal(before.FontWeight, text.FontWeight);
                Assert.Equal(TextAlignment.Center, text.TextAlignment);
                Assert.Equal(ordinary[i].Width, bands[i].Width);
                Assert.Equal(ordinary[i].Height, bands[i].Height);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Automatic_SetsACentredPanelRoundEachRow() => OnSta(() =>
    {
        var group = Group("ui", "第一列項目 第二列 第三列項目", Centred) with { ReadAs = RealtimeBlockMode.Panel };
        var drawn = Texts(RealtimeBlockMode.Auto, RealtimeTextAlign.Auto, [group]);
        Assert.Equal(3, drawn.Count);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(Centred[i].X + Centred[i].Width / 2, Canvas.GetLeft(drawn[i]) + drawn[i].Width / 2, 6);
            Assert.Equal(HorizontalAlignment.Center, Assert.IsType<Viewbox>(drawn[i].Child).HorizontalAlignment);
        }
    });

    [Fact]
    public void Centred_SetsEveryPanelRowRoundItsSourceRow() => OnSta(() =>
    {
        var drawn = Texts(RealtimeBlockMode.Panel, RealtimeTextAlign.Center, [Group("ui", "第一列項目 第二列 第三列項目", FlushLeft)]);
        Assert.Equal(3, drawn.Count);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(FlushLeft[i].X + FlushLeft[i].Width / 2, Canvas.GetLeft(drawn[i]) + drawn[i].Width / 2, 6);
            Assert.Equal(HorizontalAlignment.Center, Assert.IsType<Viewbox>(drawn[i].Child).HorizontalAlignment);
        }
    });

    [Fact]
    public void Left_SetsABandFromItsSourcesLeftEdge() => OnSta(() =>
    {
        // One row, read as a passage: a short translation starts where the source did, and a long
        // one grows to the right of it.
        var shortLine = new TranslatedBlock("A line", "短", new Rect(100, 150, 300, 30));
        var text = Assert.Single(Texts(RealtimeBlockMode.Subtitle, RealtimeTextAlign.Left, [shortLine]));
        Assert.Equal(100 - text.Padding.Left, Canvas.GetLeft(text), 6);
        Assert.Equal(HorizontalAlignment.Left, Assert.IsType<TextBlock>(text.Child).HorizontalAlignment);

        var longLine = shortLine with { TranslatedText = "這一句譯文比它所取代的原文長上許多" };
        var grown = Assert.Single(Texts(RealtimeBlockMode.Subtitle, RealtimeTextAlign.Left, [longLine]));
        Assert.Equal(100 - grown.Padding.Left, Canvas.GetLeft(grown), 6);
        Assert.True(grown.Width > 300 + grown.Padding.Left + grown.Padding.Right);
    });

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    private static TranslatedBlock Group(string source, string translation, Rect[] rows) =>
        new(source, translation, rows.Aggregate(Rect.Union), rows, 22);

    private static RealtimeBlockWindow Window(RealtimeBlockMode mode, RealtimeTextAlign? align, string source = "JA") =>
        new(0, new System.Drawing.Rectangle(0, 0, 700, 240), _ => null, source, "ZH-HANT", "#FFFFFF", "#000000", 70,
            mode: mode, align: align);

    private static List<Border> Texts(RealtimeBlockMode mode, RealtimeTextAlign? align,
        IReadOnlyList<TranslatedBlock> lines, string source = "JA")
    {
        var window = Window(mode, align, source);
        try
        {
            var type = typeof(RealtimeBlockWindow);
            type.GetField("_lines", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, lines);
            type.GetMethod("Rebuild", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            return ((Canvas)window.FindName("TextCanvas")).Children.Cast<Border>().ToList();
        }
        finally { window.Close(); }
    }

    /// <summary>Where and how every box of the drawing is set, as text to compare two drawings by.</summary>
    private static List<string> Draw(RealtimeBlockMode mode, RealtimeTextAlign? align, IReadOnlyList<TranslatedBlock> lines)
    {
        var window = Window(mode, align);
        try
        {
            var type = typeof(RealtimeBlockWindow);
            type.GetField("_lines", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, lines);
            type.GetMethod("Rebuild", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            return Describe((Canvas)window.FindName("ScrimCanvas"), (Canvas)window.FindName("TextCanvas"));
        }
        finally { window.Close(); }
    }

    /// <summary>The same lines through BuildLine one by one with no alignment: the band's own path.</summary>
    private static List<string> DrawLines(IReadOnlyList<TranslatedBlock> lines, SourceAlignment? alignment)
    {
        var window = Window(RealtimeBlockMode.Subtitle, null);
        try
        {
            var type = typeof(RealtimeBlockWindow);
            // Rebuilt once first for the sizes it settles the lines at, which are what is drawn.
            type.GetField("_lines", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, lines);
            type.GetMethod("Rebuild", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            var settled = (IReadOnlyList<TranslatedBlock>)type.GetField("_layoutLines", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            var build = type.GetMethod("BuildLine", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var backgrounds = new Canvas();
            var texts = new Canvas();
            foreach (var line in settled)
            {
                var visual = build.Invoke(window, [line, 700.0, 240.0, null, null, alignment, null])!;
                var background = (Border?)visual.GetType().GetProperty("Background")!.GetValue(visual);
                if (background is not null) backgrounds.Children.Add(background);
                texts.Children.Add((UIElement)visual.GetType().GetProperty("Text")!.GetValue(visual)!);
            }
            return Describe(backgrounds, texts);
        }
        finally { window.Close(); }
    }

    private static List<string> Describe(Canvas backgrounds, Canvas texts) =>
        [
            .. backgrounds.Children.Cast<Border>().Select(b =>
                FormattableString.Invariant($"bg {Canvas.GetLeft(b):0.###},{Canvas.GetTop(b):0.###} {b.Width:0.###}x{b.Height:0.###} r{b.CornerRadius.TopLeft}")),
            .. texts.Children.Cast<Border>().Select(b =>
            {
                var child = b.Child is Viewbox fit ? fit.Child : b.Child;
                var block = (TextBlock)child;
                var place = b.Child is Viewbox box ? box.HorizontalAlignment : block.HorizontalAlignment;
                return FormattableString.Invariant(
                    $"text {Canvas.GetLeft(b):0.###},{Canvas.GetTop(b):0.###} {b.Width:0.###}x{b.Height:0.###} {place} {block.TextAlignment} {block.TextWrapping} {block.FontSize:0.###} {block.Text}");
            }),
        ];

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
