using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using OverTranslate.Layout;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;
using OverTranslate.Views.Realtime;
using Xunit;
using Size = System.Windows.Size;

namespace OverTranslate.Tests;

/// <summary>
/// 顯示外觀 → 文字大小 → 固定 (#316): the size is the reader's, a sentence too long for it wraps,
/// and only one too long for the block shrinks.
/// </summary>
/// <remarks>
/// The ladder itself is checked against a made-up measure — every glyph one em wide, every line
/// 1.22 em tall — so each rung can be reached on purpose. The window is built for real only where
/// what is in question is how it uses the answer: what covers the source, and what a panel does.
/// </remarks>
public class RealtimeFixedFontSizeTests
{
    private const double MinFontSize = 8.5;

    [Fact]
    public void A_short_line_is_set_at_the_fixed_size_even_above_the_source()
    {
        // 32 over a 14px line: 自動 would hold it to 14 × 1.15. 固定 asked for larger text.
        var fit = RealtimeFixedFontLayout.Line(32, maxWidth: 600, maxHeight: 200, MinFontSize, Em(5));

        Assert.Equal(32, fit.FontSize);
        Assert.False(fit.Wrapped);
        Assert.Equal(160, fit.TextWidth);
    }

    [Fact]
    public void A_long_line_keeps_the_fixed_size_and_wraps_inside_the_block()
    {
        // 50 glyphs at 20 is 1000 wide against 600 of room: 自動 would shrink it to one line.
        var fit = RealtimeFixedFontLayout.Line(20, maxWidth: 600, maxHeight: 200, MinFontSize, Em(50));

        Assert.Equal(20, fit.FontSize);
        Assert.True(fit.Wrapped);
        Assert.True(fit.TextWidth <= 600, $"width {fit.TextWidth}");
        Assert.True(fit.TextHeight <= 200, $"height {fit.TextHeight}");
        Assert.Equal(2 * 20 * 1.22, fit.TextHeight, 3);
    }

    [Fact]
    public void Wrapping_past_the_block_is_the_only_thing_that_shrinks_it_and_then_just_enough()
    {
        // 200 glyphs at 20 wrap to seven lines, 170 tall, in a block 60 tall.
        var measure = Em(200);
        var fit = RealtimeFixedFontLayout.Line(20, maxWidth: 600, maxHeight: 60, MinFontSize, measure);

        Assert.True(fit.Wrapped);
        Assert.True(fit.FontSize < 20, $"font {fit.FontSize}");
        Assert.True(fit.TextHeight <= 60, $"height {fit.TextHeight} — the part past the block is not drawn");
        Assert.True(measure(fit.FontSize + 0.5, 600).Height > 60, "shrunk further than it had to be");
    }

    [Fact]
    public void A_group_wraps_at_its_own_width_and_widens_only_once_that_is_too_tall()
    {
        var narrow = RealtimeFixedFontLayout.Group(
            20, groupWidth: 200, maxWidth: 600, maxHeight: 200, MinFontSize, Em(20));
        Assert.Equal(20, narrow.FontSize);
        Assert.Equal(200, narrow.TextWidth);

        // 60 glyphs at the group's 10 a line is six lines, 146 tall, against 100 of room — across
        // the block they take two.
        var widened = RealtimeFixedFontLayout.Group(
            20, groupWidth: 200, maxWidth: 600, maxHeight: 100, MinFontSize, Em(60));
        Assert.Equal(20, widened.FontSize);
        Assert.True(widened.TextWidth > 200 && widened.TextWidth <= 600, $"width {widened.TextWidth}");
        Assert.True(widened.TextHeight <= 100, $"height {widened.TextHeight}");
    }

    [Fact]
    public void A_fixed_group_can_spend_half_an_em_to_clear_a_neighbour_but_not_cover_another() => OnSta(() =>
    {
        // Three rows in a narrow balloon. A translation taking six rows reaches into
        // the line above. The next font size down is never an acceptable way out.
        var rows = new[] { new Rect(167, 145, 68, 24), new Rect(167, 169, 68, 24), new Rect(167, 193, 68, 24) };
        var group = new TranslatedBlock("line", "チームにも勝ったことがあるのに。", new Rect(167, 145, 68, 72), rows);
        var above = new TranslatedBlock("title", "伝説の", new Rect(182, 74, 41, 24));
        var side = new TranslatedBlock("side", "A", new Rect(243, 174, 18, 20));

        static Rect Draw(params TranslatedBlock[] lines) => DrawFixedGroups("JA", lines)[0];

        var alone = Draw(group);
        var safe = Draw(group, above);
        Assert.Equal(alone.Width + 12, safe.Width, 3);
        Assert.True(safe.Height < alone.Height);
        Assert.True(safe.Contains(group.Bounds));
        Assert.False(safe.IntersectsWith(above.Bounds));
        Assert.Equal(alone, Draw(group, above, side));
        Assert.Equal(alone, Draw(group, above, side with { Hidden = true }));
        // Even a source outside the trial can have a wide translation covering it.
        Assert.Equal(alone, Draw(group, above, side with { Bounds = new Rect(269, 174, 18, 20), TranslatedText = "ABCDEFG" }));
    });

    [Fact]
    public void Adjacent_fixed_groups_can_make_room_for_each_other_in_either_order() => OnSta(() =>
    {
        var question = new TranslatedBlock("question", "What time will you be back?", new Rect(57, 149, 56, 55),
            [new Rect(57, 149, 56, 23), new Rect(62, 165, 46, 23), new Rect(67, 181, 36, 23)]);
        var reply = new TranslatedBlock("reply", "I haven't decided yet. Maybe around sunset?", new Rect(56, 313, 58, 92),
            [.. Enumerable.Range(0, 5).Select(i => new Rect(56, 313 + 17 * i, 58, 24))]);

        var alone = DrawFixedGroups("EN", question)[0];
        var answer = DrawFixedGroups("EN", reply)[0];
        Assert.True(alone.IntersectsWith(answer));
        var drawn = DrawFixedGroups("EN", question, reply);
        Assert.False(drawn[0].IntersectsWith(drawn[1]));
        Assert.True(drawn[0].Contains(question.Bounds));
        Assert.True(drawn[1].Contains(reply.Bounds));
        Assert.Equal(drawn, DrawFixedGroups("EN", reply, question).Reverse().ToArray());
    });

    [Fact]
    public void A_narrow_fixed_group_can_clear_a_title_with_a_wider_last_wrap() => OnSta(() =>
    {
        // Four characters per row still take five rows, which reach the title.
        // Six per row fit in three. A label beside the paragraph vetoes the extra width.
        var group = new TranslatedBlock("line", new string('田', 18), new Rect(160, 176, 40, 48),
            [new Rect(160, 176, 40, 24), new Rect(160, 200, 40, 24)]);
        var title = new TranslatedBlock("title", "上", new Rect(168, 100, 24, 24));
        var side = new TranslatedBlock("label", "左", new Rect(88, 188, 24, 24));

        var alone = DrawFixedGroups("JA", group)[0];
        var drawn = DrawFixedGroups("JA", group, title);
        Assert.True(alone.IntersectsWith(drawn[1]));
        Assert.False(drawn[0].IntersectsWith(drawn[1]));
        Assert.True(drawn[0].Contains(group.Bounds));
        Assert.Equal(alone.X + alone.Width / 2, drawn[0].X + drawn[0].Width / 2, 3);
        Assert.Equal(drawn, DrawFixedGroups("JA", title, group).Reverse().ToArray());
        Assert.Equal(alone, DrawFixedGroups("JA", group, title, side)[0]);
    });

    private static TranslatedBlock Paragraph(int x, int y, int width, int characters) =>
        new("text", new string('田', characters), new Rect(x, y, width, 48),
            [new Rect(x, y, width, 24), new Rect(x, y + 24, width, 24)]);

    [Fact]
    public void When_one_group_can_clear_both_the_other_keeps_its_width() => OnSta(() =>
    {
        var a = Paragraph(170, 126, 80, 15);
        var b = Paragraph(170, 283, 80, 16);
        var top = DrawFixedGroups("JA", a)[0];
        var bottom = DrawFixedGroups("JA", b)[0];
        Assert.True(top.IntersectsWith(bottom));

        var drawn = DrawFixedGroups("JA", a, b);
        Assert.False(drawn[0].IntersectsWith(drawn[1]));
        Assert.True(drawn[0] == top || drawn[1] == bottom);
        Assert.Equal(drawn, DrawFixedGroups("JA", b, a).Reverse().ToArray());
    });

    [Fact]
    public void Adjacent_pairs_cannot_be_widened_through_each_other_or_depend_on_read_order() => OnSta(() =>
    {
        TranslatedBlock[] groups = [Paragraph(178, 126, 64, 8), Paragraph(186, 314, 48, 21),
            Paragraph(276, 126, 48, 12), Paragraph(268, 272, 64, 19)];
        var drawn = DrawFixedGroups("JA", groups);
        Assert.Equal(drawn, DrawFixedGroups("JA", groups.Reverse().ToArray()).Reverse().ToArray());
        for (int i = 0; i < groups.Length; i++)
        {
            if (drawn[i] == DrawFixedGroups("JA", groups[i])[0]) continue;
            Assert.True(drawn[i].Contains(groups[i].Bounds));
            for (int j = 0; j < groups.Length; j++)
                if (i != j) Assert.False(drawn[i].IntersectsWith(drawn[j]));
        }
    });

    [Fact]
    public void A_hidden_row_can_extend_beyond_its_parent_box() => OnSta(() =>
    {
        var group = Paragraph(160, 176, 40, 18);
        var title = new TranslatedBlock("title", "上", new Rect(168, 100, 24, 24));
        var label = new TranslatedBlock("10", "10", new Rect(76, 188, 22, 24),
            [new Rect(92, 188, 24, 24)]) { Hidden = true };
        var wide = DrawFixedGroups("JA", group, title)[0];
        Assert.False(wide.IntersectsWith(label.Bounds));
        Assert.True(wide.IntersectsWith(label.SourceLineBounds![0]));
        var guarded = DrawFixedGroups("JA", group, title, label);
        Assert.Equal(2, guarded.Length);
        Assert.Equal(DrawFixedGroups("JA", group)[0], guarded[0]);
    });

    [Fact]
    public void A_repaired_background_must_not_pull_a_hidden_number_under_the_wider_patch() => OnSta(() =>
    {
        var group = Paragraph(160, 176, 40, 18);
        var title = new TranslatedBlock("title", "上", new Rect(168, 100, 24, 24));
        var number = new TranslatedBlock("10", "10", new Rect(80, 194, 18, 12)) { Hidden = true };
        var drawn = DrawGroups("JA", [group, title, number], natural: true);
        Assert.Equal(2, drawn.Length);
    });

    [Fact]
    public void The_block_edge_left_alignment_and_automatic_font_size_are_respected() => OnSta(() =>
    {
        var group = Paragraph(160, 176, 40, 18);
        var title = new TranslatedBlock("title", "上", new Rect(168, 100, 24, 24));
        var alone = DrawFixedGroups("JA", group)[0];
        Assert.Equal(alone, DrawGroups("JA", [group, title], width: 210)[0]);
        Assert.Equal(DrawGroups("JA", [group], align: RealtimeTextAlign.Left)[0],
            DrawGroups("JA", [group, title], align: RealtimeTextAlign.Left)[0]);
        Assert.Equal(DrawGroups("JA", [group], size: null)[0],
            DrawGroups("JA", [group, title], size: null)[0]);
    });

    [Fact]
    public void Automatic_dialogue_keeps_group_geometry_through_translation_and_layout() => OnSta(() =>
    {
        using var image = new System.Drawing.Bitmap(460, 420);
        using (var g = System.Drawing.Graphics.FromImage(image))
        using (var pen = new System.Drawing.Pen(System.Drawing.Color.Black, 2))
        {
            g.Clear(System.Drawing.Color.White);
            g.DrawEllipse(pen, 56, 119, 101, 198);
        }
        static OcrTextBlock Row(string t, Rect r) =>
            new(t, r, Confidence: .98, LayoutScript: LayoutScriptDetection.For(t),
                LayoutBounds: r, LayoutGlyphHeight: r.Height * .65);
        var read = Assert.Single(OcrService.GroupRealtime([
            Row("우리 오늘도", new Rect(71, 181, 70, 32)), Row("만날 수가", new Rect(78, 202, 57, 38)),
            Row("있어?", new Rect(83, 228, 45, 30))], image.Height, ResolvedProfile.Standard,
            edges: new PanelEdges(image)));
        var group = RealtimeTranslationSession.ForOverlay(read, new string('田', 18), filter: false);
        var title = new TranslatedBlock("title", "上", new Rect(94, 85, 24, 24));
        Assert.Equal(RealtimeBlockMode.Subtitle, group.ReadAs);
        Assert.Equal(3, group.SourceLineBounds!.Count);
        var separate = DrawGroups("JA", [group], mode: RealtimeBlockMode.Auto, align: RealtimeTextAlign.Auto);
        var drawn = DrawGroups("JA", [group, title], mode: RealtimeBlockMode.Auto, align: RealtimeTextAlign.Auto);
        Assert.True(separate[0].IntersectsWith(drawn[1]));
        Assert.True(drawn[0].Contains(group.Bounds));
        Assert.False(drawn[0].IntersectsWith(drawn[1]));
    });

    private static Rect[] DrawFixedGroups(string target, params TranslatedBlock[] lines) =>
        DrawGroups(target, lines);

    private static Rect[] DrawGroups(string target, TranslatedBlock[] lines, int width = 600, double? size = 24,
        RealtimeBlockMode mode = RealtimeBlockMode.Subtitle, RealtimeTextAlign align = RealtimeTextAlign.Center, bool natural = false)
    {
        System.Drawing.Bitmap? Background(System.Drawing.Rectangle bounds)
        {
            if (!natural) return null;
            var frame = new System.Drawing.Bitmap(bounds.Width, bounds.Height);
            using var g = System.Drawing.Graphics.FromImage(frame);
            g.Clear(System.Drawing.Color.White);
            return frame;
        }

        var window = new RealtimeBlockWindow(0, new System.Drawing.Rectangle(0, 0, width, 640),
            Background, "KO", target, "#FFFFFF", "#000000", 70, naturalBackground: natural,
            mode: mode, fixedFontSize: size, align: align);
        try
        {
            window.SetLines(lines);
            typeof(RealtimeBlockWindow).GetMethod("Rebuild", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, null);
            return ((Canvas)window.FindName("TextCanvas")).Children.Cast<Border>().Select(box =>
            {
                var text = box.Child as TextBlock ?? Assert.IsType<TextBlock>(Assert.IsType<Viewbox>(box.Child).Child);
                if (size is { } fixedSize) Assert.Equal(fixedSize, text.FontSize);
                return new Rect(Canvas.GetLeft(box), Canvas.GetTop(box), box.Width, box.Height);
            }).ToArray();
        }
        finally { window.Close(); }
    }

    [Fact]
    public void A_fixed_size_smaller_than_the_source_still_leaves_the_source_covered() => OnSta(() =>
    {
        // A 40px line set at 10: the text is a quarter of the line it replaces.
        var source = new Rect(20, 100, 300, 40);
        var (background, text) = Render(RealtimeBlockMode.Subtitle, fixedFontSize: 10, source, "說得也是");

        Assert.Equal(10, text.FontSize);
        double top = Canvas.GetTop(background);
        Assert.True(top <= source.Top, $"band starts at {top}, the source at {source.Top}");
        Assert.True(top + background.Height >= source.Bottom,
            $"band ends at {top + background.Height}, the source at {source.Bottom}");
    });

    [Fact]
    public void A_fixed_size_larger_than_the_source_grows_the_band_round_it() => OnSta(() =>
    {
        // 32 over a 17px line: drawn at 32, not capped at the line's height.
        var source = new Rect(20, 100, 300, 17);
        var (background, text) = Render(RealtimeBlockMode.Subtitle, fixedFontSize: 32, source, "說得也是");

        Assert.Equal(32, text.FontSize);
        Assert.True(background.Height >= 32 * 1.22, $"band {background.Height}");
        double middle = Canvas.GetTop(background) + background.Height / 2;
        Assert.Equal(source.Top + source.Height / 2, middle, 1);
    });

    [Fact]
    public void A_panel_row_too_narrow_for_the_fixed_size_falls_back_to_the_group() => OnSta(() =>
    {
        // Ten glyphs at 20 are 200 wide in a 60px row: the row's Viewbox would squeeze it, so it is
        // drawn as one block instead, at 20.
        var (_, wide) = Render(RealtimeBlockMode.Panel, fixedFontSize: 20, new Rect(20, 20, 60, 30), "這是一段比較長的譯文");
        Assert.Equal(20, wide.FontSize);
        Assert.IsNotType<Viewbox>(LogicalParent(wide));

        // 12 fits the row, so the row is drawn as a row.
        var (_, fits) = Render(RealtimeBlockMode.Panel, fixedFontSize: 12, new Rect(20, 20, 300, 30), "譯文");
        Assert.Equal(12, fits.FontSize);
        Assert.IsType<Viewbox>(LogicalParent(fits));
    });

    [Fact]
    public void A_panel_row_too_short_for_the_fixed_size_keeps_its_row_and_grows_round_it() => OnSta(() =>
    {
        // 32 in a 20px row: wide enough, so it stays a row — on the menu's left margin — and its box
        // grows to the size round the row's centre instead of the Viewbox shrinking the text.
        var source = new Rect(20, 100, 300, 20);
        var (_, text) = Render(RealtimeBlockMode.Panel, fixedFontSize: 32, source, "譯文");
        var viewbox = Assert.IsType<Viewbox>(LogicalParent(text));
        var box = Assert.IsType<Border>(viewbox.Parent);

        Assert.Equal(32, text.FontSize);
        Assert.Equal(source.Left, Canvas.GetLeft(box));
        Assert.True(box.Height >= 32 * 1.22, $"row box {box.Height}");
        Assert.Equal(source.Top + source.Height / 2, Canvas.GetTop(box) + box.Height / 2, 3);
    });

    [Fact]
    public void Panel_rows_whose_grown_boxes_would_overlap_fall_back_to_the_group() => OnSta(() =>
    {
        // A menu with rows 20px apart, one block per item. At 32 each row's box would grow to ~39,
        // past the 20 to the next row's centre, and the two would be drawn over each other.
        TranslatedBlock[] menu =
        [
            new("Start", "開始遊戲", new Rect(20, 100, 300, 16)),
            new("Options", "選項設定", new Rect(20, 120, 300, 16)),
        ];

        var crowded = RenderAll(fixedFontSize: 32, menu);
        Assert.All(crowded, text => Assert.Equal(32, text.FontSize));
        Assert.All(crowded, text => Assert.IsNotType<Viewbox>(LogicalParent(text)));

        // At 12 the grown box is ~15, inside the 20: the rows stay rows, as region-panel-en at 12 does.
        var roomy = RenderAll(fixedFontSize: 12, menu);
        Assert.All(roomy, text => Assert.Equal(12, text.FontSize));
        Assert.All(roomy, text => Assert.IsType<Viewbox>(LogicalParent(text)));
    });

    [Fact]
    public void A_vertical_column_larger_than_the_source_keeps_the_size_and_takes_more_columns() => OnSta(() =>
    {
        // One 24px source column three cells long at 32: 自動 would shrink to fit the one column,
        // 固定 keeps 32 and sets the ten glyphs in four columns centred over it.
        var source = new Rect(300, 40, 24, 120);
        var drawn = DrawVertical(32, source, "說得也是今天過得還好", glyphSize: 24);

        Assert.Equal(10, drawn.Cells.Count);
        Assert.All(drawn.FontSizes, size => Assert.Equal(32, size, 3));
        Assert.Equal(4, drawn.Cells.Select(cell => Math.Round(cell.Left, 2)).Distinct().Count());
        Assert.Equal(source.Left + source.Width / 2, drawn.Grid.Left + drawn.Grid.Width / 2, 1);
        Assert.True(drawn.Grid.Bottom <= source.Bottom + 0.5, $"grid ends at {drawn.Grid.Bottom}, past the source column");
        Assert.True(drawn.Grid.Left >= 0 && drawn.Grid.Right <= VerticalBlock.Width, $"grid {drawn.Grid}");
        Assert.True(drawn.Background.Left <= Math.Min(drawn.Grid.Left, source.Left)
            && drawn.Background.Right >= Math.Max(drawn.Grid.Right, source.Right)
            && drawn.Background.Top <= source.Top && drawn.Background.Bottom >= source.Bottom,
            $"background {drawn.Background} against grid {drawn.Grid} and source {source}");
    });

    [Fact]
    public void A_vertical_column_smaller_than_the_source_still_leaves_the_source_covered() => OnSta(() =>
    {
        var source = new Rect(300, 40, 40, 200);
        var drawn = DrawVertical(12, source, "說得也是", glyphSize: 40);

        Assert.All(drawn.FontSizes, size => Assert.Equal(12, size, 3));
        Assert.True(drawn.Background.Left <= source.Left && drawn.Background.Right >= source.Right
            && drawn.Background.Top <= source.Top && drawn.Background.Bottom >= source.Bottom,
            $"background {drawn.Background} against source {source}");
    });

    [Fact]
    public void A_vertical_translation_too_wide_for_the_block_at_the_size_shrinks_just_enough() => OnSta(() =>
    {
        // At 48 a 100px column holds one glyph, and the block's 590 holds eleven columns: thirty
        // glyphs do not fit, so the size gives — only as far as it has to.
        var source = new Rect(300, 40, 30, 100);
        const int glyphs = 30;
        var drawn = DrawVertical(48, source, new string('字', glyphs), glyphSize: 30);

        Assert.Equal(glyphs, drawn.Cells.Count);
        double size = drawn.FontSizes[0];
        Assert.True(size < 48, $"font {size}");
        Assert.All(drawn.Cells, cell => Assert.True(cell.Left >= -0.5 && cell.Right <= VerticalBlock.Width + 0.5, $"cell {cell}"));
        double larger = size / 0.92 + 0.5;
        double room = VerticalBlock.Width - 10;
        Assert.True(Math.Floor(room / larger) * Math.Floor(100 / larger) < glyphs, "shrunk further than it had to be");
    });

    [Fact]
    public void Vertical_punctuation_still_hangs_at_a_fixed_size() => OnSta(() =>
    {
        // 20 is a 21.7px cell: a 110px source column is five cells long, so the full stop is the
        // sixth glyph and hangs under the first column rather than opening one of its own.
        var source = new Rect(300, 40, 24, 110);
        var stop = DrawVertical(20, source, "一二三四五。", glyphSize: 24);
        double cell = 20 / 0.92;

        Assert.Single(stop.Cells.Select(c => Math.Round(c.Left, 2)).Distinct());
        Assert.Equal(stop.Cells[0].Top + 5 * cell, stop.Cells[5].Top, 1);

        // A comma that would head the second column hangs under the first; the next column starts
        // with the glyph after it.
        var comma = DrawVertical(20, source, "一二三四五、六七八九", glyphSize: 24);
        Assert.Equal(comma.Cells[0].Left, comma.Cells[5].Left, 1);
        Assert.True(comma.Cells[6].Left < comma.Cells[0].Left, "六 is expected to head the next column");
        Assert.Equal(comma.Cells[0].Top, comma.Cells[6].Top, 1);
    });

    [Fact]
    public void A_line_across_a_vertical_block_is_set_at_the_fixed_size() => OnSta(() =>
    {
        // A name plate on a vertical page: RunsAcross sends it down the horizontal branch, which
        // now sets it at the reader's size like any other line across.
        var window = new RealtimeBlockWindow(0, new System.Drawing.Rectangle(0, 0, 600, 300),
            _ => null, "JA", "ZH-HANT", "#FFFFFF", "#000000", 70,
            orientation: RealtimeTextOrientation.Vertical, fixedFontSize: 32);
        try
        {
            var type = typeof(RealtimeBlockWindow);
            type.GetField("_lines", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window,
                new List<TranslatedBlock> { new("名前", "名字", new Rect(20, 100, 300, 17)) { RunsAcross = true } });
            type.GetMethod("Rebuild", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            var box = Assert.IsType<Border>(Assert.Single(((Canvas)window.FindName("TextCanvas")).Children));
            var text = box.Child as TextBlock ?? Assert.IsType<TextBlock>(Assert.IsType<Viewbox>(box.Child).Child);
            Assert.Equal(32, text.FontSize);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Settings_default_to_auto_and_clamp_the_fixed_size()
    {
        var settings = new RealtimeSettings();
        Assert.Equal(RealtimeFontSizeMode.Auto, settings.FontSizeMode);
        Assert.Equal(24, settings.FixedFontSize);

        // A file from before these keys reads as the overlay it always drew.
        var old = SettingsService.Parse("""{"Realtime":{"ScrimColor":"#1E3A5F"}}""");
        Assert.Equal(RealtimeFontSizeMode.Auto, old.Realtime.FontSizeMode);
        Assert.Equal(24, old.Realtime.FixedFontSize);

        var stored = SettingsService.Parse("""{"Realtime":{"FontSizeMode":"Fixed","FixedFontSize":32}}""");
        Assert.Equal(RealtimeFontSizeMode.Fixed, stored.Realtime.FontSizeMode);
        Assert.Equal(32, stored.Realtime.FixedFontSize);

        Assert.Equal(48, SettingsService.Parse("""{"Realtime":{"FixedFontSize":99}}""").Realtime.FixedFontSize);
        Assert.Equal(10, SettingsService.Parse("""{"Realtime":{"FixedFontSize":3}}""").Realtime.FixedFontSize);
    }

    /// <summary>Every glyph one em wide and every line 1.22 em tall, for <paramref name="glyphs"/> glyphs.</summary>
    private static Func<double, double?, Size> Em(int glyphs) => (size, width) =>
    {
        if (width is not { } room) return new Size(glyphs * size, size * 1.22);
        int perLine = Math.Max(1, (int)Math.Floor(room / size));
        int lines = (glyphs + perLine - 1) / perLine;
        return new Size(Math.Min(glyphs, perLine) * size, lines * size * 1.22);
    };

    private static DependencyObject? LogicalParent(TextBlock text) => LogicalTreeHelper.GetParent(text);

    /// <summary>The one box a single line draws: its background and its text.</summary>
    private static (Border Background, TextBlock Text) Render(
        RealtimeBlockMode mode, double fixedFontSize, Rect source, string translation)
    {
        var window = new RealtimeBlockWindow(0, new System.Drawing.Rectangle(0, 0, 600, 300),
            _ => null, "JA", "ZH-TW", "#FFFFFF", "#000000", 70, mode: mode, fixedFontSize: fixedFontSize);
        try
        {
            var type = typeof(RealtimeBlockWindow);
            type.GetField("_lines", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window,
                new List<TranslatedBlock> { new("source line", translation, source) });
            type.GetMethod("Rebuild", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            var background = Assert.IsType<Border>(Assert.Single(((Canvas)window.FindName("ScrimCanvas")).Children));
            var box = Assert.IsType<Border>(Assert.Single(((Canvas)window.FindName("TextCanvas")).Children));
            var text = box.Child as TextBlock ?? Assert.IsType<TextBlock>(Assert.IsType<Viewbox>(box.Child).Child);
            return (background, text);
        }
        finally { window.Close(); }
    }

    /// <summary>Every line's text, in a Panel block, for lines that each draw one box.</summary>
    private static List<TextBlock> RenderAll(double fixedFontSize, IReadOnlyList<TranslatedBlock> lines)
    {
        var window = new RealtimeBlockWindow(0, new System.Drawing.Rectangle(0, 0, 600, 300),
            _ => null, "EN", "ZH-TW", "#FFFFFF", "#000000", 70, mode: RealtimeBlockMode.Panel,
            fixedFontSize: fixedFontSize);
        try
        {
            var type = typeof(RealtimeBlockWindow);
            type.GetField("_lines", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, lines.ToList());
            type.GetMethod("Rebuild", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            var boxes = ((Canvas)window.FindName("TextCanvas")).Children.Cast<Border>().ToList();
            Assert.Equal(lines.Count, boxes.Count);
            return [.. boxes.Select(box =>
                box.Child as TextBlock ?? Assert.IsType<TextBlock>(Assert.IsType<Viewbox>(box.Child).Child))];
        }
        finally { window.Close(); }
    }

    private static readonly System.Drawing.Rectangle VerticalBlock = new(0, 0, 600, 400);

    /// <summary>What one vertical column group drew: each glyph's size and cell, its grid and its background.</summary>
    private sealed record DrawnColumns(List<double> FontSizes, List<Rect> Cells, Rect Grid, Rect Background);

    private static DrawnColumns DrawVertical(double fixedFontSize, Rect source, string translation, double glyphSize)
    {
        var window = new RealtimeBlockWindow(0, VerticalBlock, _ => null, "JA", "ZH-HANT", "#FFFFFF", "#000000", 70,
            orientation: RealtimeTextOrientation.Vertical, fixedFontSize: fixedFontSize);
        try
        {
            var type = typeof(RealtimeBlockWindow);
            type.GetField("_lines", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window,
                new List<TranslatedBlock> { new("たてがき", translation, source, null, glyphSize) });
            type.GetMethod("Rebuild", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);

            var container = Assert.IsType<Border>(Assert.Single(((Canvas)window.FindName("TextCanvas")).Children));
            double left = Canvas.GetLeft(container), top = Canvas.GetTop(container);
            var glyphs = Assert.IsType<Canvas>(container.Child).Children.Cast<TextBlock>().ToList();
            var scrim = Assert.IsType<Border>(Assert.Single(((Canvas)window.FindName("ScrimCanvas")).Children));
            return new DrawnColumns(
                [.. glyphs.Select(glyph => glyph.FontSize)],
                [.. glyphs.Select(glyph => new Rect(left + Canvas.GetLeft(glyph), top + Canvas.GetTop(glyph), glyph.Width, glyph.Height))],
                new Rect(left, top, container.Width, container.Height),
                new Rect(Canvas.GetLeft(scrim), Canvas.GetTop(scrim), scrim.Width, scrim.Height));
        }
        finally { window.Close(); }
    }

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
