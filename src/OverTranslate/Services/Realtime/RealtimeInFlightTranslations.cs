namespace OverTranslate.Services.Realtime;

/// <summary>
/// One entry per line still being translated, shared across regions. Only a batch of
/// new lines costs a provider slot. A pass waiting on another page's request keeps
/// that request alive even when the page that started it has gone away.
/// </summary>
internal sealed class RealtimeInFlightTranslations
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Key, int Generation), Request> _lines = [];
    private int _active;

    /// <summary>Join the current request for this key, or include it in the caller's batch.</summary>
    public (Request Line, bool Send) Claim(string key, int generation, Request? batch = null)
    {
        lock (_gate)
        {
            if (_lines.TryGetValue((key, generation), out var pending)) return (pending, false);
            batch ??= new Request(this, generation);
            batch.Keys.Add(key);
            _lines[(key, generation)] = batch;
            return (batch, true);
        }
    }

    public int Count
    {
        get { lock (_gate) return _lines.Count; }
    }

    /// <summary>
    /// Returns false if new lines would exceed the provider limit. Claim the entire
    /// read together so two overlapping reads cannot end up waiting on each other.
    /// The cache lookup and claiming also share the gate with request completion.
    /// </summary>
    public async Task<bool> TrySendAsync(
        IReadOnlyList<OcrTextBlock> blocks, string prefix, int generation, int limit,
        Func<OcrTextBlock, bool> needsSending, Func<List<OcrTextBlock>, CancellationToken, Task> send,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Request? mine = null;
        var missing = new List<OcrTextBlock>();
        var requests = new HashSet<Request>();
        lock (_gate)
        {
            foreach (var block in blocks.DistinctBy(b => b.Text))
            {
                if (!needsSending(block)) continue;
                var (request, sendIt) = Claim(prefix + block.Text, generation, mine);
                requests.Add(request);
                if (!sendIt) continue;
                mine = request;
                missing.Add(block);
            }

            if (requests.Count == 0) return true;
            if (mine is not null)
            {
                if (_active >= limit)
                {
                    mine.Complete();
                    return false;
                }
                _active++;
            }
            foreach (var request in requests) request.Readers++;
        }

        // Detach immediately on a turn, even when this pass is inside the provider
        // call itself. A different reader may still need one of the batch's lines.
        bool detached = false;
        void Detach()
        {
            lock (_gate)
            {
                if (detached) return;
                detached = true;
                foreach (var request in requests)
                {
                    if (--request.Readers != 0 || request.Done.IsCompleted) continue;
                    Remove(request);
                    // Provider callbacks must not run under the tracking lock.
                    _ = request.Stop.CancelAsync();
                }
            }
        }

        using var registration = token.Register(Detach);
        try
        {
            if (mine is not null)
            {
                try
                {
                    mine.Stop.Token.ThrowIfCancellationRequested();
                    await send(missing, mine.Stop.Token);
                }
                finally
                {
                    lock (_gate)
                    {
                        _active--;
                        mine.Complete();
                    }
                }
            }

            token.ThrowIfCancellationRequested();
            if (requests.Count > (mine is null ? 0 : 1))
                await Task.WhenAll(requests.Select(request => request.Done)).WaitAsync(token);
            return true;
        }
        finally { Detach(); }
    }

    private void Remove(Request request)
    {
        foreach (var key in request.Keys)
        {
            var entry = (key, request.Generation);
            if (_lines.TryGetValue(entry, out var current) && ReferenceEquals(current, request))
                _lines.Remove(entry);
        }
    }

    internal sealed class Request(RealtimeInFlightTranslations owner, int generation)
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<string> Keys = [];
        internal readonly CancellationTokenSource Stop = new();
        internal int Readers;
        internal int Generation => generation;
        public Task Done => _done.Task;

        // The provider has populated the cache, or failed. Either way release
        // all readers and allow later passes to retry any missing lines.
        public void Complete()
        {
            lock (owner._gate)
            {
                owner.Remove(this);
                _done.TrySetResult();
            }
        }
    }
}
