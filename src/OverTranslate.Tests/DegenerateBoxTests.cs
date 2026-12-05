using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using OverTranslate.Layout;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Ocr.Manga;
using OverTranslate.Services.Realtime;
using OverTranslate.Views.Overlay;
using OverTranslate.Views.Realtime;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>
/// #454: a recogniser that answers with NaN boxes. On an AMD Vega 8 the manga detector did, for
/// whole pages; each overlay handed one to WPF and the capture session was torn down, and on the
/// realtime path the application closed. Boxes of no size, and many boxes in one place, are here
/// too: they are what a broken detector also produces, and none of them may throw.
/// </summary>
public class DegenerateBoxTests
{
    private static readonly Rect NaNBox = new(double.NaN, double.NaN, double.NaN, double.NaN);

    // ---- where NaN came from ----

    [Fact]
    public void The_manga_detector_keeps_no_answer_with_a_NaN_score_or_a_box_that_is_not_finite()
    {
        float nan = float.NaN, inf = float.PositiveInfinity;
        long[] labels = [1, 1, 0, 1, 2, 1];
        float[] scores = [nan, 0.9f, nan, 0.9f, 0.9f, 0.9f];
        float[] boxes =
        [
            10, 10, 50, 80,      // NaN score
            nan, nan, nan, nan,  // NaN box
            10, 10, 50, 80,      // NaN score, a bubble
            -inf, 10, 50, 80,    // infinite edge
            10, 10, 50, inf,     // infinite edge
            100, 200, 140, 300,  // an ordinary block
        ];

        var kept = MangaTextDetector.Kept(labels, boxes, scores, 600, 800);

        var block = Assert.Single(kept.Text);
        Assert.Equal(System.Drawing.RectangleF.FromLTRB(100, 200, 140, 300), block.Bounds);
        Assert.Empty(kept.Bubbles);
    }

    [Fact]
    public void The_manga_detector_still_keeps_and_clamps_ordinary_answers_as_it_did()
    {
        long[] labels = [0, 1, 2, 1, 1];
        float[] scores = [0.8f, 0.7f, 0.5f, 0.2f, 0.9f];
        float[] boxes =
        [
            0, 0, 300, 400,      // bubble
            -5, 10, 40, 90,      // runs off the left: clamped to 0
            500, 700, 650, 900,  // runs off the right and bottom: clamped
            10, 10, 50, 80,      // under the score floor
            10, 10, 12, 80,      // a sliver
        ];

        var kept = MangaTextDetector.Kept(labels, boxes, scores, 600, 800);

        Assert.Equal(System.Drawing.RectangleF.FromLTRB(0, 0, 300, 400), Assert.Single(kept.Bubbles).Bounds);
        Assert.Equal(
            new[] { System.Drawing.RectangleF.FromLTRB(0, 10, 40, 90), System.Drawing.RectangleF.FromLTRB(500, 700, 600, 800) },
            kept.Text.Select(box => box.Bounds).ToList());
    }

    // ---- (a): the debug box ----

    [Fact]
    public void A_NaN_box_inflated_for_the_debug_overlay_comes_out_with_an_infinite_left_edge()
    {
        // What the log showed: '∞' is not a valid value for property 'Left'. Rect.Inflate turns a box
        // whose size is NaN into Rect.Empty, whose X is infinity.
        var group = Assert.Single(OcrDebugBoxes.GroupBoxes([new OcrTextBlock("x", NaNBox)]));

        Assert.True(double.IsPositiveInfinity(group.X));
        Assert.False(DrawableBox.Holds(group));
    }

    // ---- what is a place on the page ----

    [Fact]
    public void Only_finite_non_empty_boxes_are_a_place_on_the_page()
    {
        Assert.True(DrawableBox.Holds(new Rect(10, 20, 30, 40)));
        // No size is still a place: every layout copes with it, and it is left as it was.
        Assert.True(DrawableBox.Holds(new Rect(10, 20, 0, 40)));
        Assert.True(DrawableBox.Holds(new Rect(10, 20, 30, 0)));

        Assert.False(DrawableBox.Holds(NaNBox));
        Assert.False(DrawableBox.Holds(new Rect(double.NaN, 20, 30, 40)));
        Assert.False(DrawableBox.Holds(new Rect(10, 20, double.PositiveInfinity, 40)));
        Assert.False(DrawableBox.Holds(Rect.Empty));
    }

    [Fact]
    public void A_block_with_a_NaN_line_or_glyph_height_is_dropped_and_an_ordinary_list_is_handed_back_as_it_is()
    {
        var good = new OcrTextBlock("good", new Rect(10, 10, 30, 200), [new Rect(10, 10, 30, 200)]);
        var badLine = good with { SourceLineBounds = [new Rect(10, 10, 30, 200), NaNBox] };
        var badGlyph = good with { RenderGlyphHeight = double.NaN };
        var badBox = good with { Bounds = NaNBox };
        var badLayout = good with { LayoutBounds = new Rect(double.PositiveInfinity, 0, 1, 1) };

        var ordinary = new List<OcrTextBlock> { good, good with { Text = "also" } };
        Assert.Same(ordinary, DrawableBox.Only(ordinary, out int none));
        Assert.Equal(0, none);

        var kept = DrawableBox.Only([badLine, good, badGlyph, badBox, badLayout], out int dropped);
        Assert.Equal(4, dropped);
        Assert.Same(good, Assert.Single(kept));
    }

    // ---- (b)(c): the layout itself ----

    [Theory]
    [InlineData(double.NaN, 300)]
    [InlineData(30, double.NaN)]
    [InlineData(double.PositiveInfinity, 300)]
    [InlineData(30, double.PositiveInfinity)]
    [InlineData(0, 0)]
    public void The_layout_never_measures_with_a_size_that_is_not_finite(double width, double height)
    {
        var asked = new List<(double Size, double? Width)>();
        Size Measure(string text, double size, double? wrap)
        {
            asked.Add((size, wrap));
            return new(text.Length * size * 0.55, size * 1.3);
        }

        var fit = AcrossInColumnsLayout.Fit(
            "Taxi driver, take me to the best restaurant!", width, height, double.NaN, 9.5, 7,
            new AcrossInColumnsRoom(double.NaN, double.PositiveInfinity, double.NaN), Measure);

        Assert.All(asked, call =>
        {
            Assert.True(double.IsFinite(call.Size));
            Assert.True(call.Width is null || double.IsFinite(call.Width.Value), $"measured at width {call.Width}");
        });
        Assert.True(double.IsFinite(fit.FontSize) && double.IsFinite(fit.Left) && double.IsFinite(fit.Top)
            && double.IsFinite(fit.Width) && double.IsFinite(fit.Height), $"{fit}");
    }

    // ---- (c): the live overlay ----

    private static readonly System.Drawing.Rectangle Block = new(300, 100, 600, 400);
    private static readonly Rect Column = new(400, 40, 34, 300);
    private const string Sentence = "Taxi driver, take me to the best restaurant!";

    public static TheoryData<string> Degenerate => new() { "NaN", "infinite", "zero width", "zero height", "200 identical" };

    [Theory]
    [MemberData(nameof(Degenerate))]
    public void The_live_overlay_draws_the_ordinary_column_beside_degenerate_ones(string kind)
    {
        var lines = DegenerateLines(kind);

        var texts = OnStaThread(() =>
        {
            var window = new RealtimeBlockWindow(
                0, Block, _ => null, "JA", "EN",
                RealtimeSubtitleColors.DefaultText,
                RealtimeSubtitleColors.DefaultScrim,
                RealtimeSubtitleColors.DefaultScrimOpacity,
                orientation: RealtimeTextOrientation.Vertical);
            typeof(RealtimeBlockWindow)
                .GetField("_isLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, true);

            window.SetLines([.. lines, new TranslatedBlock("これはたてがき", "The ordinary one", Column, null, 34)]);

            return ((Canvas)window.FindName("TextCanvas")).Children.OfType<Border>()
                .Select(border => border.Child).OfType<TextBlock>().Select(text => text.Text).ToList();
        });

        Assert.Contains("The ordinary one", texts);
    }

    [Fact]
    public void The_live_overlay_draws_an_ordinary_column_exactly_as_it_did_with_a_NaN_one_beside_it()
    {
        var alone = OnStaThread(() => DrawnLive([]));
        var beside = OnStaThread(() => DrawnLive(DegenerateLines("NaN")));

        Assert.Equal(alone, beside);
    }

    private static (string Text, double Left, double Top, double Width, double FontSize) DrawnLive(
        IReadOnlyList<TranslatedBlock> others)
    {
        var window = new RealtimeBlockWindow(
            0, Block, _ => null, "JA", "EN",
            RealtimeSubtitleColors.DefaultText,
            RealtimeSubtitleColors.DefaultScrim,
            RealtimeSubtitleColors.DefaultScrimOpacity,
            orientation: RealtimeTextOrientation.Vertical);
        typeof(RealtimeBlockWindow)
            .GetField("_isLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, true);
        window.SetLines([.. others, new TranslatedBlock("これはたてがき", Sentence, Column, null, 34)]);
        var border = Assert.Single(((Canvas)window.FindName("TextCanvas")).Children.OfType<Border>());
        var text = Assert.IsType<TextBlock>(border.Child);
        return (text.Text, Canvas.GetLeft(border), Canvas.GetTop(border), border.Width, text.FontSize);
    }

    // ---- (b): the screenshot overlay ----

    [Theory]
    [MemberData(nameof(Degenerate))]
    public void The_screenshot_overlay_draws_the_ordinary_column_beside_degenerate_ones(string kind)
    {
        var lines = DegenerateLines(kind);

        var texts = OnStaThread(() => DrawnCapture(lines).Select(drawn => drawn.Text).ToList());

        Assert.Contains("The ordinary one", texts);
    }

    [Fact]
    public void The_screenshot_overlay_draws_an_ordinary_column_exactly_as_it_did_with_a_NaN_one_beside_it()
    {
        var alone = OnStaThread(() => DrawnCapture([]));
        var beside = OnStaThread(() => DrawnCapture(DegenerateLines("NaN")));

        Assert.Equal(alone, beside);
    }

    private static List<(string Text, double Left, double Top, double Width, double FontSize)> DrawnCapture(
        IReadOnlyList<TranslatedBlock> others)
    {
        var source = new TranslatedBlock("これはたてがき", "The ordinary one", Column, null, 34);
        var placed = OverlayPlacement.Place([.. others, source], CaptureLayoutMode.General, verticalText: true, "EN");
        var window = new OverlayWindow([], [], 0, 0, 941, 900, "JA", "EN", true);
        try
        {
            typeof(OverlayWindow).GetField("_isLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            window.UpdateBlocks(placed, [], 0, 0, 941, 900, "JA", "EN", true);
            return ((Canvas)window.FindName("BubbleTextCanvas")).Children.OfType<TextBlock>()
                .Select(text => (text.Text, Canvas.GetLeft(text), Canvas.GetTop(text), text.Width, text.FontSize))
                .ToList();
        }
        finally
        {
            window.Close();
        }
    }

    private static List<TranslatedBlock> DegenerateLines(string kind)
    {
        // Each well away from the ordinary column, so none of them is its neighbour — except the
        // pile, which is what the broken detector gave: the same box over and over.
        Rect box = kind switch
        {
            "NaN" => NaNBox,
            "infinite" => new Rect(double.PositiveInfinity, 40, 34, 300),
            "zero width" => new Rect(100, 40, 0, 300),
            "zero height" => new Rect(100, 40, 34, 0),
            _ => new Rect(100, 40, 34, 300),
        };
        int count = kind == "200 identical" ? 200 : 1;
        return [.. Enumerable.Range(0, count).Select(_ =>
            new TranslatedBlock("タクシー運転手さん", Sentence, box, [box], 34))];
    }

    private static T OnStaThread<T>(Func<T> work)
    {
        T result = default!;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }
}
