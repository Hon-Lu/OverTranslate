using System.Windows;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>
/// The updates waiting for the screen while the last one is drawn (#452): only each block's newest
/// is kept, and one already out of date never takes the place of one that is not.
/// </summary>
public class RealtimePendingUpdatesTests
{
    private static RealtimeRegionUpdate Update(int region, string text, int generation, CancellationToken loop = default) =>
        new(region, [new TranslatedBlock(text, text, new Rect(0, 0, 10, 10))], generation) { Loop = loop };

    private static string Text(RealtimeRegionUpdate update) => update.Lines.Single().TranslatedText;

    [Fact]
    public void OnlyEachBlocksNewestIsKept()
    {
        var pending = new RealtimePendingUpdates();

        Assert.True(pending.Offer(Update(0, "a1", 1), 1));
        Assert.True(pending.Offer(Update(1, "b1", 1), 1));
        Assert.True(pending.Offer(Update(0, "a2", 1), 1));

        var taken = pending.Take();
        Assert.Equal(["a2", "b1"], taken.OrderBy(update => update.RegionId).Select(Text));
        Assert.True(pending.IsEmpty);
    }

    [Fact]
    public void AStoppedLoopsLateUpdateDoesNotReplaceTheNewLoops()
    {
        var pending = new RealtimePendingUpdates();
        using var oldLoop = new CancellationTokenSource();
        using var newLoop = new CancellationTokenSource();

        // The mode changed: the old loop stopped, the new one drew first, the old one's last came after.
        oldLoop.Cancel();
        Assert.True(pending.Offer(Update(0, "new", 1, newLoop.Token), 1));
        Assert.False(pending.Offer(Update(0, "old", 1, oldLoop.Token), 1));

        Assert.Equal("new", Text(pending.Take().Single()));
    }

    [Fact]
    public void AnUpdateFromBeforeThePauseIsTurnedAway()
    {
        var pending = new RealtimePendingUpdates();

        Assert.False(pending.Offer(Update(0, "before", 1), 2));
        Assert.True(pending.IsEmpty);
    }

    [Fact]
    public void ALaterGenerationThanTheScreensIsKept()
    {
        var pending = new RealtimePendingUpdates();

        // The session moved on to generation 3; the dispatcher has not caught up yet.
        Assert.True(pending.Offer(Update(0, "next", 3), 2));
        Assert.Equal("next", Text(pending.Take().Single()));
    }

    [Fact]
    public void AnEarlierGenerationDoesNotReplaceALaterOne()
    {
        var pending = new RealtimePendingUpdates();

        Assert.True(pending.Offer(Update(0, "later", 3), 2));
        Assert.False(pending.Offer(Update(0, "earlier", 2), 2));

        Assert.Equal("later", Text(pending.Take().Single()));
    }

    [Fact]
    public void AHeldUpdateWhoseLoopStoppedIsReplaced()
    {
        var pending = new RealtimePendingUpdates();
        using var oldLoop = new CancellationTokenSource();

        Assert.True(pending.Offer(Update(0, "old", 1, oldLoop.Token), 1));
        oldLoop.Cancel();
        Assert.True(pending.Offer(Update(0, "new", 1), 1));

        Assert.Equal("new", Text(pending.Take().Single()));
    }
}
