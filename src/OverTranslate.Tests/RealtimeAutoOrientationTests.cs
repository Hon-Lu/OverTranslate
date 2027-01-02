using System.Drawing;
using System.Drawing.Text;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;
using Xunit;
using static OverTranslate.Services.Realtime.RealtimeTextOrientation;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class RealtimeAutoOrientationTests
{
    private static readonly Rect Row = new(20, 10, 240, 25);
    private static readonly Rect Column = new(30, 60, 22, 116);
    private static readonly Rect Other = new(64, 60, 22, 110);

    [Fact]
    public void LinesDecideInsteadOfTheShapeOfTheSelection()
    {
        Rect[] rows = [.. Enumerable.Range(0, 9).Select(i => new Rect(20, 30 * i, 85, 20))];
        Rect[] columns = [.. Enumerable.Range(0, 9).Select(i => new Rect(30 * i, 20, 20, 85))];
        Assert.Equal(Horizontal, RealtimeOrientation.Choose(rows, Vertical));
        Assert.Equal(Vertical, RealtimeOrientation.Choose(columns, Horizontal));
        Assert.Equal(Vertical, RealtimeOrientation.Choose([Column], Horizontal));
        Assert.Equal(Horizontal, RealtimeOrientation.Choose([Row], Vertical));
    }

    [Theory]
    [InlineData(Horizontal)]
    [InlineData(Vertical)]
    public void AHeadingCanSitAboveColumnsButAnIconCannotTurnAList(RealtimeTextOrientation previous)
    {
        Assert.Equal(Vertical, RealtimeOrientation.Choose([Row, Column, Other], previous));
        Assert.Equal(Horizontal, RealtimeOrientation.Choose(
            [Row, new Rect(20, 50, 220, 22), new Rect(0, 0, 13, 35), new Rect(0, 0, 2, 490)], previous));
        Assert.Equal(previous, RealtimeOrientation.Choose([], previous));
        Assert.Equal(previous, RealtimeOrientation.Choose([new(0, 0, 22, 26), Rect.Empty], previous));
        Assert.Equal(previous, RealtimeOrientation.Choose([Row, new(0, 0, 27, 235)], previous));
    }

    [Fact]
    public void FragmentsAndThinEdgesDoNotCountAsIndependentColumns()
    {
        var fragment = new Rect(15, 36, 18, 34);
        Assert.Equal(Horizontal, RealtimeOrientation.Choose([fragment, fragment], Horizontal));
        Assert.Equal(Horizontal, RealtimeOrientation.Choose([fragment, new(16, 90, 18, 34)], Horizontal));
        Assert.Equal(Horizontal, RealtimeOrientation.Choose([new(0, 0, 5, 14)], Horizontal));
        Assert.Equal(Horizontal, RealtimeOrientation.Choose([new(0, 0, 7, 150)], Horizontal, .25));
    }

    [Fact]
    public void ALongHeadingNearTheColumnsNeedsItsOwnSpaceAndAConfidentRead()
    {
        var column = new OcrTextBlock("山に登ります", new Rect(150, 64, 20, 120));
        var row = new OcrTextBlock("山の上の公園", new Rect(60, 30, 120, 20), Confidence: .98)
            { RunsAcross = true };
        bool Keeps(OcrTextBlock heading) => VerticalColumnGrouping.WithoutRowsOverColumns(
            [column, heading], [column], realtime: true).Contains(heading);
        Assert.True(Keeps(row));
        Assert.False(Keeps(row with { Confidence = .65 }));
        Assert.False(Keeps(row with { Text = "入口" }));
        Assert.False(Keeps(row with { Bounds = new Rect(60, 43, 120, 20) }));
        Assert.DoesNotContain(row, VerticalColumnGrouping.WithoutRowsOverColumns([column, row], [column]));
    }

    [Fact]
    public async Task ManualDirectionsConfirmationsAndGateResultsDoNotAskForAnotherDetection()
    {
        Task<IReadOnlyList<Rect>?> Unexpected() => throw new InvalidOperationException("Unexpected detector call");
        Assert.Equal(Vertical, await RealtimeOrientation.ResolveAsync(Vertical, Horizontal, false, [Row], Unexpected));
        Assert.Equal(Horizontal, await RealtimeOrientation.ResolveAsync(Horizontal, Vertical, false, [Column], Unexpected));
        Assert.Equal(Vertical, await RealtimeOrientation.ResolveAsync(Auto, Vertical, true, null, Unexpected));
        Assert.Equal(Vertical, await RealtimeOrientation.ResolveAsync(Auto, Horizontal, false, [Column], Unexpected));
        Assert.Equal(Horizontal, await RealtimeOrientation.ResolveAsync(Auto, Vertical, false, [Row], Unexpected));
        Assert.Null(await RealtimeOrientation.ResolveAsync(Auto, Vertical, false, null,
            () => Task.FromResult<IReadOnlyList<Rect>?>(null)));
        Assert.Equal(Vertical, await RealtimeOrientation.ResolveAsync(Auto, Horizontal, false, null,
            () => Task.FromResult<IReadOnlyList<Rect>?>([Column])));
        Assert.Equal(240, RealtimeOrientation.ProbeSize(240, 125));
        Assert.Equal(960, RealtimeOrientation.ProbeSize(2150, 3840));
    }

    [Fact]
    public void ReclassifyingOneLineOnAVerticalPageUpdatesItsLayoutOnce()
    {
        var tracker = new DialogueReadingTracker();
        var line = new OcrTextBlock("入口", new Rect(18, 22, 40, 45)) { IsVerticalPage = true };
        var first = tracker.Merge([], [line]);
        var caption = line with { RunsAcross = true };
        var second = tracker.Merge(first.Lines, [caption]);
        Assert.True(second.Changed);
        Assert.True(Assert.Single(second.Blocks).RunsAcross);
        Assert.False(tracker.Merge(second.Lines, [caption]).Changed);
    }

    [Fact]
    public void AChangedDirectionForgetsPlacementsAndCarriesTheDirectionThroughTranslation()
    {
        var state = new RealtimeRegionState(Auto);
        var column = new OcrTextBlock("山道", Column) { IsVerticalPage = true };
        var caption = new OcrTextBlock("入口", Row) { IsVerticalPage = true, RunsAcross = true };
        var tracker = state.Dialogue;
        state.RememberRead([new OcrTextBlock("山道", Row)]);
        state.ChangeOrientation(Horizontal, RealtimeBlockMode.Auto);
        Assert.Same(tracker, state.Dialogue);
        Assert.Single(state.LastRead);
        state.ChangeOrientation(Vertical, RealtimeBlockMode.Auto);
        Assert.NotSame(tracker, state.Dialogue);
        Assert.Empty(state.LastRead);
        Assert.Equal(Vertical, state.Orientation);
        var area = new Size(400, 300);
        Assert.Equal(RealtimeRegionState.BuildEndZones([caption], area, Horizontal),
            RealtimeRegionState.BuildEndZones([caption], area, Vertical));
        Assert.True(RealtimeTranslationSession.ForOverlay(column, "Trail", false).IsVerticalPage);
        var translated = RealtimeTranslationSession.ForOverlay(caption, "Entrance", false);
        Assert.True(translated.IsVerticalPage);
        Assert.True(translated.RunsAcross);
        Assert.True(RealtimeTranslationSession.WhileTyped(column, null).IsVerticalPage);
        state.ChangeOrientation(Horizontal, RealtimeBlockMode.Auto);
        Assert.Equal(Horizontal, state.Orientation);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ModelSelectsTheReaderForSyntheticPages(bool columns, bool heading)
    {
        using var bitmap = new Bitmap(560, 440);
        using (var g = Graphics.FromImage(bitmap))
        using (var font = new Font(FontFamily.Families.Any(f => f.Name == "Noto Sans CJK JP")
            ? "Noto Sans CJK JP" : "Yu Gothic UI", 38, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            if (heading) g.DrawString("山の上の公園", font, Brushes.Black, 62, 16);
            if (columns)
            {
                void Write(string text, int x)
                {
                    for (int i = 0; i < text.Length; i++)
                        g.DrawString(text[i].ToString(), font, Brushes.Black, x, 100 + i * 43);
                }
                Write("今日は晴天です", 320);
                Write("山に登ります", 235);
            }
        }
        using var service = new OcrService();
        var groups = await service.TryRecognizeAsync(bitmap, "AUTO", orientation: Auto);
        Assert.NotNull(groups);
        Assert.NotEmpty(groups);
        Assert.All(groups, group => Assert.Equal(columns, group.IsVerticalPage));
        if (columns) Assert.Contains(groups, group => !group.RunsAcross);
        if (columns && heading) Assert.Contains(groups, group => group.RunsAcross);
    }
}
