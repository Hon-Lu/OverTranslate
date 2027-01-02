using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class RealtimeRequestSharingTests
{
    private static OcrTextBlock Line(string text) => new(text, new Rect(10, 20, 88, 22));
    private static Task Unexpected(List<OcrTextBlock> _, CancellationToken token) =>
        throw new InvalidOperationException("Unexpected provider call");

    [Fact]
    public async Task CachedAndSharedReadsBypassFourBusyRequests()
    {
        var pending = new RealtimeInFlightTranslations();
        var cache = new RealtimeTranslationCache();
        cache.Set("en/park", "公園", 0);
        bool Missing(OcrTextBlock block) => !cache.TryGet("en/" + block.Text, 0, out _);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = Enumerable.Range(0, 4).Select(i => pending.TrySendAsync(
            [Line($"road{i}")], "en/", 0, 4, Missing, (_, _) => gate.Task, default)).ToList();
        Assert.Equal(4, pending.Count);
        var cached = pending.TrySendAsync([Line("park")], "en/", 0, 4, Missing, Unexpected, default);
        Assert.True(cached.IsCompletedSuccessfully);
        Assert.True(await cached);
        var shared = pending.TrySendAsync([Line("road2"), Line("park")], "en/", 0, 4, Missing, Unexpected, default);
        Assert.False(shared.IsCompleted);
        Assert.False(await pending.TrySendAsync([Line("new")], "en/", 0, 4, Missing, Unexpected, default));
        Assert.Equal(4, pending.Count);
        gate.SetResult();
        await Task.WhenAll(busy);
        Assert.True(await shared);
        Assert.Equal(0, pending.Count);
    }

    [Fact]
    public async Task TurningTheFirstPageDoesNotCancelAnotherRegionsLine()
    {
        var pending = new RealtimeInFlightTranslations();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var page = new CancellationTokenSource();
        CancellationToken provider = default;
        var owner = pending.TrySendAsync([Line("park"), Line("lake"), Line("park")], "en/", 0, 1,
            _ => true, (batch, token) =>
            {
                Assert.Equal(["park", "lake"], batch.Select(b => b.Text));
                provider = token;
                return gate.Task;
            }, page.Token);
        var other = pending.TrySendAsync([Line("lake")], "en/", 0, 1, _ => true, Unexpected, default);
        page.Cancel();
        Assert.False(provider.IsCancellationRequested);
        gate.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner);
        Assert.True(await other);
        Assert.Equal(0, pending.Count);
    }

    [Fact]
    public async Task LastReaderLeavingCancelsTheProviderAndCannotStealAFreshRequest()
    {
        var pending = new RealtimeInFlightTranslations();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = new CancellationTokenSource();
        using var b = new CancellationTokenSource();
        CancellationToken provider = default;
        var old = pending.TrySendAsync([Line("park")], "en/", 1, 2, _ => true,
            (_, token) => { provider = token; return first.Task; }, a.Token);
        var other = pending.TrySendAsync([Line("park")], "en/", 1, 2, _ => true, Unexpected, b.Token);
        b.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other);
        Assert.False(provider.IsCancellationRequested);
        a.Cancel();
        Assert.True(provider.IsCancellationRequested);
        Assert.Equal(0, pending.Count);

        var fresh = pending.TrySendAsync([Line("park")], "en/", 1, 2, _ => true, (_, _) => second.Task, default);
        first.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
        Assert.Equal(1, pending.Count);
        second.SetResult();
        Assert.True(await fresh);
        Assert.Equal(0, pending.Count);
    }

    [Fact]
    public async Task AFailedBatchReleasesEveryKeyAndItsSlot()
    {
        var pending = new RealtimeInFlightTranslations();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            pending.TrySendAsync([Line("park"), Line("lake")], "en/", 0, 1, _ => true, Unexpected, default));
        Assert.Equal(0, pending.Count);
        Assert.True(await pending.TrySendAsync([Line("lake")], "en/", 0, 1, _ => true,
            (_, _) => Task.CompletedTask, default));
    }
}
