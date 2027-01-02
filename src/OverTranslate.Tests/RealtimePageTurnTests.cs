using System.Diagnostics;
using System.Drawing;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class RealtimePageTurnTests
{
    private static readonly OcrTextBlock[] First =
    [
        new("East gate", new Rect(24, 24, 90, 24)),
        new("Open daily", new Rect(152, 192, 90, 24)),
    ];

    private static readonly OcrTextBlock[] Next =
    [
        new("North trail", new Rect(164, 52, 96, 28)),
        new("Three miles", new Rect(20, 152, 108, 28)),
    ];

    // Repeated strokes give the anchors contrast without requiring a particular font.
    private static Bitmap Page(params OcrTextBlock[] blocks)
    {
        var page = new Bitmap(300, 240);
        using var g = Graphics.FromImage(page);
        g.Clear(Color.White);
        foreach (var block in blocks)
            for (var x = (int)block.Bounds.Left; x < block.Bounds.Right; x += 6)
                g.FillRectangle(Brushes.Black, x, (int)block.Bounds.Top, 3, (int)block.Bounds.Height);
        return page;
    }

    private static TranslatedBlock[] Lines(OcrTextBlock[] blocks) =>
        [.. blocks.Select(b => new TranslatedBlock(b.Text, "Translated " + b.Text, b.Bounds))];

    private static long At(int ms) => Stopwatch.Frequency * ms / 1000;

    [Fact]
    public void ReturningToAnIdenticalPageCanReuseBoxesButOneChangedPixelCannot()
    {
        using var first = Page(First);
        using var back = Page(First);
        var pages = new RealtimeDialoguePages();
        pages.Remember(first, null, [.. First]);
        Assert.True(pages.Empty);
        var balloons = First.Select(b => b with { IsSpeechBalloon = true }).ToList();
        pages.Remember(first, null, balloons);
        var key = RealtimeDialoguePages.Key(back);
        Assert.Equal(balloons, pages.Find(key));
        pages.Find(key)!.Clear();
        Assert.Equal(balloons, pages.Find(key));

        back.SetPixel(20, 15, Color.Black);
        Assert.Null(pages.Find(RealtimeDialoguePages.Key(back)));
        using var resized = new Bitmap(240, 300);
        Assert.Null(pages.Find(RealtimeDialoguePages.Key(resized)));
    }

    [Fact]
    public void PageMemoryIsBoundedAndLocalToOneRegion()
    {
        var pages = new RealtimeDialoguePages();
        var balloons = First.Select(b => b with { IsSpeechBalloon = true }).ToList();
        using var frame = Page(First);
        var original = RealtimeDialoguePages.Key(frame);
        pages.Remember(frame, original, balloons);
        Assert.Null(new RealtimeDialoguePages().Find(original));
        for (int n = 0; n < 4; n++)
        {
            frame.SetPixel(n, 0, Color.Black);
            pages.Remember(frame, null, balloons);
        }
        Assert.Null(pages.Find(original));
        Assert.Equal(balloons, pages.Find(RealtimeDialoguePages.Key(frame)));
    }

    [Fact]
    public void ImmediateReadAfterAPageTurnCannotReuseTheLastConfirmation()
    {
        var state = new RealtimeRegionState(RealtimeTextOrientation.Vertical);
        using var first = Page(First);
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) => FrameFingerprint.Capture(first, areas);
        var merged = state.Dialogue.Merge(state.RenderedLines, First);
        state.RememberRead(First);
        state.MarkRendered([new Rectangle(24, 24, 90, 24), new Rectangle(152, 192, 90, 24)], Capture, merged.Lines);
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture, dialogue: true));
        Assert.True(state.CanReuseLastRead);

        state.Invalidate();
        Assert.False(state.ReadingAgain);
        Assert.False(state.CanReuseLastRead);
    }

    [Fact]
    public void SettledPageClearsOnceAndRejectsOldOcrAndTranslation()
    {
        using var first = Page(First);
        using var next = Page(Next);
        var draws = new List<IReadOnlyList<TranslatedBlock>>();
        var follow = new RealtimeScrollFollow(1, (lines, _) => draws.Add(lines));
        follow.Observe(first, At(0));
        var start = follow.BeginRead();
        var shown = follow.NextPass();
        Assert.True(follow.Track(shown, First, first, start));
        Assert.True(follow.Publish(shown, Lines(First), 0));
        var slow = follow.NextPass();
        Assert.True(follow.Track(slow, First, first, start));

        follow.Observe(next, At(150));
        follow.Observe(next, At(190));
        Assert.Equal(TimeSpan.FromMilliseconds(60), follow.PageCheckIn(At(190)));
        Assert.Single(draws);
        Assert.False(follow.TakePageTurn());
        follow.Observe(next, At(300));
        Assert.Empty(draws[^1]);
        Assert.Null(follow.PageCheckIn(At(300)));
        Assert.True(follow.PageReadDue);
        Assert.True(follow.TakePageTurn());
        Assert.False(follow.PageReadDue);
        Assert.True(follow.OnPreviousPage(start));
        Assert.False(follow.Publish(slow, Lines(First), 0));
        Assert.False(follow.Track(follow.NextPass(), First, first, start));
        follow.Observe(next, At(450));
        Assert.False(follow.TakePageTurn());
        Assert.Equal(2, draws.Count);

        var fresh = follow.NextPass();
        Assert.True(follow.Track(fresh, Next, next, follow.BeginRead()));
        Assert.True(follow.Publish(fresh, Lines(Next), 0));
        Assert.Equal(Lines(Next), draws[^1]);
    }

    [Fact]
    public void PublishingANewerReadOrClearingStopsOnlyOvertakenReaders()
    {
        using var first = Page(First);
        var follow = new RealtimeScrollFollow(1, (_, _) => { });
        follow.Observe(first, At(0));
        var start = follow.BeginRead();
        Assert.True(follow.Track(1, First, first, start, out var slow));
        Assert.True(follow.Track(2, First, first, start, out var cached));
        Assert.True(follow.Track(3, First, first, start, out var later));
        Assert.True(follow.Publish(2, Lines(First), 0));
        Assert.True(slow.IsCancellationRequested);
        Assert.False(cached.IsCancellationRequested);
        Assert.False(later.IsCancellationRequested);
        Assert.False(follow.Publish(1, Lines(First), 0));

        Assert.True(follow.Publish(4, [], 0));
        Assert.True(later.IsCancellationRequested);
        Assert.False(follow.Publish(3, Lines(First), 0));
    }

    [Fact]
    public void NewPageAlreadyBeingTranslatedSurvivesTheClearWithoutAnotherRead()
    {
        using var first = Page(First);
        using var next = Page(Next);
        var follow = new RealtimeScrollFollow(1, (_, _) => { });
        follow.Observe(first, At(0));
        follow.Track(1, First, first, follow.BeginRead(), out var previous);
        follow.Observe(next, At(150));
        Assert.False(previous.IsCancellationRequested);
        follow.Track(2, Next, next, follow.BeginRead(), out var current);
        follow.Observe(next, At(300));

        Assert.True(previous.IsCancellationRequested);
        Assert.False(current.IsCancellationRequested);
        Assert.False(follow.TakePageTurn());
        Assert.False(follow.Publish(1, Lines(First), 0));
        Assert.True(follow.Publish(2, Lines(Next), 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFragmentWithoutEdgesNeitherConfirmsNorVetoesAPageTurn(bool twoLost)
    {
        var fragment = new OcrTextBlock("7", new Rect(128, 100, 12, 12));
        OcrTextBlock[] visible = twoLost ? First : [First[0]];
        OcrTextBlock[] read = [fragment, .. visible];
        using var first = Page(visible);
        using var next = Page(Next);
        var follow = new RealtimeScrollFollow(1, (_, _) => { });
        follow.Observe(first, At(0));
        var start = follow.BeginRead();
        follow.Observe(next, At(150));
        follow.Observe(next, At(300));
        // The first OCR finished after the new picture settled.
        follow.Track(1, read, first, start);
        follow.Observe(next, At(450));
        Assert.Equal(twoLost, follow.TakePageTurn());
        Assert.Equal(!twoLost, follow.Publish(1, Lines(read), 0));
    }

    [Fact]
    public void ACachedReplyForTheFirstReadDoesNotFlashOverTheAlreadySettledNextPage()
    {
        using var first = Page(First);
        using var next = Page(Next);
        var draws = new List<IReadOnlyList<TranslatedBlock>>();
        var follow = new RealtimeScrollFollow(1, (lines, _) => draws.Add(lines));
        follow.Observe(first, At(0));
        var start = follow.BeginRead();
        follow.Observe(next, At(150));
        follow.Observe(next, At(300));
        follow.Track(1, First, first, start);
        follow.Publish(1, Lines(First), 0);
        Assert.Empty(draws);
        follow.Observe(next, At(450));
        Assert.True(follow.TakePageTurn());
        Assert.Empty(draws);
    }

    [Fact]
    public void AReplyOnTheFirstChangedFrameStaysOffDuringRapidTurns()
    {
        using var first = Page(First);
        using var second = Page(Next);
        using var third = Page(new OcrTextBlock("West road", new Rect(30, 100, 114, 24)));
        var draws = 0;
        var follow = new RealtimeScrollFollow(1, (_, _) => draws++);
        follow.Observe(first, At(0));
        follow.Track(1, First, first, follow.BeginRead());
        follow.Observe(second, At(150));
        follow.Publish(1, Lines(First), 0);
        follow.HideWhileMoving = false;
        follow.Observe(third, At(225));
        follow.Observe(third, At(375));

        Assert.Equal(0, draws);
        Assert.True(follow.TakePageTurn());
    }

    [Fact]
    public void TurningBackDoesNotReplaceTheVisiblePageWithTheIntermediateReply()
    {
        using var first = Page(First);
        using var next = Page(Next);
        var draws = new List<IReadOnlyList<TranslatedBlock>>();
        var follow = new RealtimeScrollFollow(1, (lines, _) => draws.Add(lines));
        follow.Observe(first, At(0));
        follow.Track(1, First, first, follow.BeginRead());
        follow.Publish(1, Lines(First), 0);
        follow.Observe(next, At(150));
        follow.Track(2, Next, next, follow.BeginRead());
        follow.Observe(first, At(225));
        follow.Publish(2, Lines(Next), 0);
        follow.Observe(first, At(375));

        Assert.Equal(Lines(First), Assert.Single(draws));
        Assert.True(follow.TakePageTurn());
    }

    [Fact]
    public void ALocalChangeOnTheNewPagePreservesItsPendingTranslation()
    {
        using var first = Page(First);
        using var next = Page(Next);
        using var edit = Page(Next[0], Next[1], new OcrTextBlock("A", new Rect(160, 110, 12, 12)));
        var follow = new RealtimeScrollFollow(1, (_, _) => { });
        follow.Observe(first, At(0));
        follow.Track(1, First, first, follow.BeginRead());
        follow.Observe(next, At(150));
        var start = follow.BeginRead();
        follow.Track(2, Next, next, start);
        follow.Observe(edit, At(225));
        follow.Observe(edit, At(375));

        Assert.False(follow.TakePageTurn());
        Assert.False(follow.OnPreviousPage(start));
        Assert.False(follow.Publish(1, Lines(First), 0));
        Assert.True(follow.Publish(2, Lines(Next), 0));
    }

    [Fact]
    public void AnIntactLineAllowsPublicationDuringALocalChange()
    {
        using var first = Page(First);
        using var edit = Page(First[0], Next[1]);
        var draws = 0;
        var follow = new RealtimeScrollFollow(1, (_, _) => draws++);
        follow.Observe(first, At(0));
        follow.Track(1, First, first, follow.BeginRead());
        follow.Observe(edit, At(150));
        Assert.Null(follow.PageCheckIn(At(150)));
        follow.Publish(1, Lines(First), 0);
        Assert.Equal(1, draws);
    }

    [Fact]
    public void TwoAdjacentCaptionRowsDoNotCountAsAPage()
    {
        OcrTextBlock[] rows = [First[0], new("Come in", new Rect(24, 54, 90, 24))];
        using var first = Page(rows);
        using var next = Page(Next);
        var follow = new RealtimeScrollFollow(1, (_, _) => { });
        follow.Observe(first, At(0));
        follow.Track(1, rows, first, follow.BeginRead());
        follow.Observe(next, At(150));
        follow.Observe(next, At(300));
        Assert.False(follow.TakePageTurn());
        Assert.True(follow.Publish(1, Lines(rows), 0));
    }

    [Fact]
    public void FlashAndLocalEditLeaveTheOldReadingInPlace()
    {
        using var first = Page(First);
        using var flash = Page(Next);
        using var edit = Page(First[0], Next[1]);
        var draws = 0;
        var follow = new RealtimeScrollFollow(1, (_, _) => draws++);
        follow.Observe(first, At(0));
        follow.Track(1, First, first, follow.BeginRead());
        follow.Publish(1, Lines(First), 0);
        follow.Observe(flash, At(150));
        follow.Observe(first, At(225));
        follow.Observe(first, At(375));
        follow.Observe(edit, At(525));
        follow.Observe(edit, At(675));

        Assert.False(follow.TakePageTurn());
        Assert.Equal(1, draws);
    }
}
