using System.Drawing;
using OverTranslate.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public sealed class RealtimeRowEdgesTests
{
    private static readonly Rect Source = new(20, 20, 210, 48);
    private static readonly Rect Band = new(15, 27.75, 220, 32.5);
    private static readonly TranslatedBlock Caption = new("Young puppy", "幼犬", Source, RenderGlyphHeight: 22);

    private static Bitmap Frame(bool dark = false, bool caret = false, int end = 64)
    {
        var image = new Bitmap(260, 100);
        using var g = Graphics.FromImage(image);
        g.Clear(dark ? Color.White : Color.Black);
        var ink = dark ? Brushes.Black : Brushes.White;
        for (int x = 45; x < 200; x += 24)
            g.FillRectangle(ink, x, 25, 4, end - 25);
        if (caret) g.FillRectangle(ink, 228, 20, 1, 51);
        // Neither this next line nor the separated rule belongs to the caption.
        if (end < 66) g.FillRectangle(ink, 20, 66, 210, 2);
        g.FillRectangle(ink, 80, 75, 4, 10);
        return image;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_a_wide_split_glyph_can_finish_a_partially_covered_pixel(bool wide)
    {
        using var image = new Bitmap(260, 100);
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Black);
            for (int x = 42; x < 210; x += 60)
            {
                g.FillRectangle(Brushes.White, x, 28, 16, 13);
                if (wide) g.FillRectangle(Brushes.White, x, 57, 16, 3);
            }
            if (!wide) g.FillRectangle(Brushes.White, 102, 57, 5, 3);
        }
        var box = new Rect(20, 27.25, 210, 32.5);
        var line = Caption with { Bounds = box, DetectedRow = Source };
        var reach = RealtimeRowEdges.Band(image, box, line, [line], out _);
        if (wide) Assert.Equal(60, reach?.Bottom);
        else Assert.Null(reach);
        Assert.Null(RealtimeRowEdges.Band(image, new Rect(20, 27.25, 210, 32), line, [line], out _));
        using (var g = Graphics.FromImage(image))
            g.FillRectangle(Brushes.Orange, 101, 61, 4, 4);
        Assert.Null(RealtimeRowEdges.Band(image, box, line, [line], out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_band_follows_connected_light_or_dark_strokes_but_stops_at_a_gap(bool dark)
    {
        using var image = Frame(dark);
        var result = RealtimeRowEdges.Band(image, Band, Caption, [Caption], out bool clear);
        Assert.Equal(Rectangle.FromLTRB(20, 25, 230, 64), result);
        Assert.True(clear);
    }

    [Fact]
    public void Ink_inside_the_existing_band_does_not_indent_a_clear_margin()
    {
        using var image = Frame();
        using (var g = Graphics.FromImage(image))
            g.FillRectangle(Brushes.White, 23, 29, 4, 24);
        var reach = RealtimeRowEdges.Band(image, Band, Caption, [Caption], out bool clear);
        Assert.True(clear);
        Assert.Equal(64, reach?.Bottom);
    }

    [Theory]
    [InlineData(59.67, 60)]
    [InlineData(59.33, 59)]
    public void The_physical_pixel_centre_must_be_inside_the_detected_row(double end, int expected)
    {
        using var image = Frame();
        var rect = new Rect(20, 27, 210, end - 27);
        var line = Caption with { Bounds = rect };
        var reach = RealtimeRowEdges.Band(image, rect, line, [line], out _);
        Assert.Equal(expected, reach?.Bottom ?? (int)rect.Bottom);
    }

    [Fact]
    public void A_caret_is_kept_out_of_the_extra_strip()
    {
        using var image = Frame(caret: true);
        var reach = RealtimeRowEdges.Band(image, Band, Caption, [Caption], out bool clear);
        Assert.False(clear);
        Assert.NotNull(reach);
        Assert.InRange(reach.Value.Right, 200, 228);
        Assert.Equal(64, reach.Value.Bottom);
    }

    [Fact]
    public void A_hidden_number_still_limits_the_stroke()
    {
        using var image = Frame();
        var hidden = new TranslatedBlock("7", "7", new Rect(40, 63, 50, 16)) { Hidden = true };
        var reach = RealtimeRowEdges.Band(image, Band, Caption, [Caption, hidden], out _);
        Assert.NotNull(reach);
        Assert.InRange(reach.Value.Bottom, 60, 62);
    }

    [Fact]
    public void The_detector_can_restore_a_short_row_but_never_grows_the_layout()
    {
        var read = new Rect(20, 27, 210, 33);
        var raw = new OcrTextBlock("원문", read, LayoutBounds: Source);
        var line = RealtimeTranslationSession.ForOverlay(raw, "原文", filter: false);
        Assert.Equal(read, line.Bounds);
        using var image = Frame(end: 74);
        var reach = RealtimeRowEdges.Band(image, read, line, [line], out _);
        Assert.Equal(68, reach?.Bottom);

        var shorter = RealtimeTranslationSession.ForOverlay(raw with { LayoutBounds = default }, "原文", filter: false);
        Assert.Null(RealtimeRowEdges.Band(image, read, shorter, [shorter], out _));
        var other = RealtimeTranslationSession.ForOverlay(raw with { LayoutBounds = new Rect(24, 14, 210, 65) },
            "原文", filter: false);
        Assert.Null(other.DetectedRow);
    }

    [Fact]
    public void Without_crossing_strokes_leave_the_compact_band_alone()
    {
        using var image = new Bitmap(260, 100);
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Black);
            g.FillRectangle(Brushes.White, 20, 63, 210, 2);
            g.FillRectangle(Brushes.White, 80, 64, 9, 10);
        }
        Assert.Null(RealtimeRowEdges.Band(image, Band, Caption, [Caption], out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_counter_at_the_detector_margin_cannot_pull_the_band_away_from_the_row(bool touching)
    {
        using var image = new Bitmap(260, 100);
        var read = new Rect(20, 27, 210, 33);
        var line = Caption with { Bounds = read, DetectedRow = Source };
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(Color.Black);
            for (int x = 45; x < 200; x += 24)
                g.FillRectangle(Brushes.White, x, 31, 4, 25);
            // This marker is already inside the last two scanlines of the
            // compact band. It must not extend the band into its visible half.
            g.FillRectangle(Brushes.White, 93, touching ? 56 : 58, 4, 15);
            g.FillRectangle(Brushes.White, 100, 58, 4, 13);
            g.FillRectangle(Brushes.White, 65, 18, 4, 11);
        }
        Assert.Null(RealtimeRowEdges.Band(image, read, line, [line], out _));
    }

    [Theory]
    [InlineData(true, 0, 0)]
    [InlineData(false, 0, 0)]
    [InlineData(true, 0, 1)]
    [InlineData(false, 0, 1)]
    [InlineData(true, 1, 0)]
    [InlineData(false, -1, 1)]
    public void Only_a_confirmed_taller_detection_updates_an_unchanged_caption(bool panel, int dx, int dy)
    {
        var tracker = new DialogueReadingTracker();
        var bounds = new Rect(20, 28.5, 210, 31);
        OcrTextBlock Read(double height)
        {
            var x = height == 48 ? dx : 0;
            var y = height == 48 ? dy : 0;
            return new("鍊金術師的朋友們", Rect.Offset(bounds, x, y),
                LayoutBounds: new Rect(20 + x, 44 - height / 2 + y, 210, height));
        }
        ReadingMerge Poll(IReadOnlyList<RenderedLine> shown, double height) =>
            panel ? tracker.MergePanel(shown, [Read(height)]) : tracker.Merge(shown, [Read(height)]);

        var shown = Poll([], 40).Lines;
        Assert.False(Poll(shown, 42).Changed);
        Assert.False(tracker.HasPendingPlacement);
        Assert.False(Poll(shown, 48).Changed);
        Assert.True(tracker.HasPendingPlacement);
        Assert.False(Poll(shown, 40).Changed);
        Assert.False(tracker.HasPendingPlacement);
        Assert.False(Poll(shown, 48).Changed);
        var updated = Poll(shown, 48);
        Assert.True(updated.Repositioned);
        Assert.Equal(0, updated.Improved);
        var stable = Assert.Single(updated.Blocks);
        Assert.Equal(bounds, stable.Bounds);
        Assert.Equal(Rect.Offset(Source, 0, dy), RealtimeTranslationSession.ForOverlay(stable, "鍊金術師", false).DetectedRow);
        Assert.False(Poll(shown, 48).Changed);
        Assert.False(tracker.HasPendingPlacement);
    }

    [Fact]
    public void A_short_descender_is_not_a_terminal_dot_in_a_screenshot()
    {
        using var frame = new Bitmap(220, 80);
        using var paper = ImageBuffer.Solid(frame.Size, 25, 25, 25);
        using var raw = ImageBuffer.Solid(frame.Size, 25, 25, 25);
        using var mask = new ImageBuffer(frame.Size, PixelType.U8C1);
        var row = new Rect(10, 20, 160, 14);
        var owner = new TranslatedBlock("Young puppy", "幼犬", row);
        for (int y = 29; y < 37; y++)
        {
            raw.RowSpan(y).Slice(3 * 80, 9).Fill(225);
            mask.RowSpan(y).Slice(80, 3).Fill(255);
        }
        var capture = new RealtimeCpuBackground.RepairCoverage();
        capture.Measure(mask, raw, frame, [owner], paper);
        var background = CaptureBubbleBackdrop.FromRepaired(frame, capture);
        Assert.NotNull(background);
        Assert.Empty(background.TerminalDots(row));

        var live = new RealtimeCpuBackground.RepairCoverage { IncludeRowEdges = true };
        live.Measure(mask, raw, frame, [owner], paper);
        Assert.Equal(Enumerable.Range(34, 3).Select(y => new Rectangle(80, y, 3, 1)), live.Ends(row));

        var number = new TranslatedBlock("23", "23", new Rect(75, 35, 24, 16)) { Hidden = true };
        var guarded = new RealtimeCpuBackground.RepairCoverage { IncludeRowEdges = true, Obstacles = [owner, number] };
        guarded.Measure(mask, raw, frame, [owner], paper);
        Assert.Empty(guarded.Ends(row));
    }

    [Fact]
    public void A_vertical_rule_or_the_next_counter_does_not_end_with_the_repair()
    {
        var box = new Rectangle(12, 20, 180, 20);
        var owner = new TranslatedBlock("Status", "狀態", new Rect(box.Left, box.Top, box.Width, box.Height));
        using var clean = ImageBuffer.Solid(new Size(256, 96), 25, 25, 25);
        using var raw = ImageBuffer.Solid(clean.Size, 25, 25, 25);
        // The bar continues below the repair. A different, longer repaired
        // stroke beside it ends normally. The bar must still veto the patch.
        for (int y = 30; y < 58; y++)
        {
            raw.RowSpan(y).Slice(3 * 80, 9).Fill(225);
            if (y >= 42) clean.RowSpan(y).Slice(3 * 80, 9).Fill(225);
            if (y < 46) raw.RowSpan(y).Slice(3 * 107, 9).Fill(225);
        }
        Assert.Null(RealtimeRowEdges.Repaired(raw, clean, box, owner, [owner]));
        for (int y = 42; y < 58; y++)
        {
            raw.RowSpan(y).Slice(3 * 80, 9).Fill(25);
            clean.RowSpan(y).Slice(3 * 80, 9).Fill(25);
        }
        Assert.NotEmpty(RealtimeRowEdges.Repaired(raw, clean, box, owner, [owner])!);
    }

    [Fact]
    public void A_repaired_crop_shows_only_the_attached_stroke_not_the_next_repair()
    {
        var box = new Rectangle(12, 20, 180, 20);
        var owner = new TranslatedBlock("Original", "翻譯", new Rect(box.Left, box.Top, box.Width, box.Height));
        using var paper = ImageBuffer.Solid(new Size(256, 96), 25, 25, 25);
        using var raw = ImageBuffer.Solid(paper.Size, 25, 25, 25);
        for (int y = 30; y < 44; y++) raw.RowSpan(y).Slice(3 * 80, 3 * 3).Fill(225);
        // A gap below, and another character to the right, neither attached.
        for (int y = 41; y < 50; y++) raw.RowSpan(y).Slice(3 * 115, 3 * 5).Fill(225);
        raw.RowSpan(45).Slice(3 * 80, 3 * 5).Fill(225);
        var strips = RealtimeRowEdges.Repaired(raw, paper, box, owner, [owner]);
        Assert.NotNull(strips);
        Assert.Equal(Enumerable.Range(40, 4).Select(y => new Rectangle(80, y, 3, 1)), strips);

        var omitted = new TranslatedBlock("23", "23", new Rect(70, 41, 50, 20)) { Hidden = true };
        Assert.Null(RealtimeRowEdges.Repaired(raw, paper, box, owner, [owner, omitted]));
        Assert.Null(RealtimeRowEdges.Repaired(raw, raw, box, owner, [owner]));
    }
}
