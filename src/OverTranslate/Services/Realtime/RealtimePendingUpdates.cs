namespace OverTranslate.Services.Realtime;

/// <summary>
/// The newest update of each block not yet put on the screen — see
/// RealtimeSessionController.OnRegionUpdated, which hands one more to the screen only after the last
/// has been drawn, so the ones that came meanwhile are only the newest of them worth drawing.
/// </summary>
/// <remarks>
/// An update already out of date is turned away instead of taking a block's place: a stopped loop's
/// last update held up on its way would otherwise replace the first update of the loop started in its
/// place, and be refused when drawn, and the new loop, reading the same words, would never draw them
/// again. Updates from one session tuned on the dispatcher; offered from the polling threads.
/// </remarks>
internal sealed class RealtimePendingUpdates
{
    private readonly object _gate = new();
    private readonly Dictionary<int, RealtimeRegionUpdate> _newest = [];

    /// <summary>
    /// Keeps <paramref name="update"/> as its block's newest unless it is out of date: its loop has
    /// been stopped, or it is from before <paramref name="visibleGeneration"/>, or the block already
    /// holds one from a later generation. Says whether it was kept.
    /// </summary>
    /// <remarks>
    /// A generation later than the one the screen shows is kept: the dispatcher moves the screen on to
    /// it only after the session has, and the session's first updates for it can come in between.
    /// Checked under the lock, so an update that passes has been kept before the loop that replaces
    /// its own — started only once its own has been stopped — can offer anything.
    /// </remarks>
    public bool Offer(RealtimeRegionUpdate update, int visibleGeneration)
    {
        lock (_gate)
        {
            if (update.Loop.IsCancellationRequested || update.Generation < visibleGeneration) return false;
            if (_newest.TryGetValue(update.RegionId, out var held) &&
                !held.Loop.IsCancellationRequested && held.Generation > update.Generation)
                return false;
            _newest[update.RegionId] = update;
            return true;
        }
    }

    /// <summary>Every block's newest update, taken out to be drawn.</summary>
    public IReadOnlyList<RealtimeRegionUpdate> Take()
    {
        lock (_gate)
        {
            var taken = _newest.Values.ToList();
            _newest.Clear();
            return taken;
        }
    }

    public bool IsEmpty
    {
        get
        {
            lock (_gate) return _newest.Count == 0;
        }
    }

    public void Clear()
    {
        lock (_gate) _newest.Clear();
    }
}
