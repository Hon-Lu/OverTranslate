using System.IO;
using NLog;

namespace OverTranslate.Services.LocalAi;

/// <summary>
/// When a look at a watched folder is due, from the changes reported in it: once they have stopped
/// for <paramref name="quiet"/>, and no later than <paramref name="longest"/> after the first of
/// them. Not thread-safe; its owner locks.
/// </summary>
/// <remarks>
/// A file of gigabytes being copied in reports a change again and again until it is done. Waiting
/// for quiet alone would put a look off for the whole copy — and another file put in meanwhile
/// with it — so a steady stream still gets one look per <paramref name="longest"/>, and no more.
/// </remarks>
internal sealed class LocalAiScanSchedule(TimeSpan quiet, TimeSpan longest)
{
    private DateTime? _first;
    private DateTime _last;

    /// <summary>A change at <paramref name="now"/>; returns how long until the look is due.</summary>
    internal TimeSpan Signal(DateTime now)
    {
        _first ??= now;
        _last = now;
        return DueIn(now)!.Value;
    }

    /// <summary>How long until the look is due, zero or less once it is; null when no change waits.</summary>
    internal TimeSpan? DueIn(DateTime now)
    {
        if (_first is not { } first) return null;
        var due = _last + quiet < first + longest ? _last + quiet : first + longest;
        return due - now;
    }

    /// <summary>True, once, when the look is due: the changes so far are then its to cover.</summary>
    internal bool TryTake(DateTime now)
    {
        if (DueIn(now) is not { } wait || wait > TimeSpan.Zero) return false;
        _first = null;
        return true;
    }
}

/// <summary>
/// Watches one folder for .gguf files coming, going and changing, and calls back once per burst of
/// changes (<see cref="LocalAiScanSchedule"/>), on a pool thread.
/// </summary>
/// <remarks>
/// A watch can stop seeing changes without saying so — on a network drive, or once the folder itself
/// is deleted — so it is never all there is: the owner also looks again whenever the list is about
/// to be seen, and starts a new watch when <see cref="IsBroken"/> or the folder is gone.
/// </remarks>
internal sealed class LocalAiFolderWatcher : IDisposable
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    internal static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(700);
    internal static readonly TimeSpan Longest = TimeSpan.FromSeconds(5);

    private readonly object _sync = new();
    private readonly FileSystemWatcher _watcher;
    private readonly System.Threading.Timer _timer;
    private readonly LocalAiScanSchedule _schedule = new(Quiet, Longest);
    private readonly Action _changed;
    private bool _disposed;
    private volatile bool _broken;

    private LocalAiFolderWatcher(string folder, Action changed)
    {
        Folder = folder;
        _changed = changed;
        _watcher = new FileSystemWatcher(folder, "*.gguf")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
            IncludeSubdirectories = false,
        };
        _timer = new System.Threading.Timer(OnTimer);
        _watcher.Created += (_, _) => OnChange();
        _watcher.Changed += (_, _) => OnChange();
        _watcher.Deleted += (_, _) => OnChange();
        _watcher.Renamed += (_, _) => OnChange();
        _watcher.Error += OnError;
        try
        {
            _watcher.EnableRaisingEvents = true;
        }
        catch
        {
            _watcher.Dispose();
            _timer.Dispose();
            throw;
        }
    }

    /// <summary>The folder watched.</summary>
    internal string Folder { get; }

    /// <summary>Whether the watch has failed and may be missing changes from now on.</summary>
    internal bool IsBroken => _broken;

    /// <summary>A watch on <paramref name="folder"/>; null when one cannot be set up there.</summary>
    internal static LocalAiFolderWatcher? TryStart(string folder, Action changed)
    {
        try
        {
            return new LocalAiFolderWatcher(folder, changed);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Log.Info("The local AI custom folder cannot be watched: {Message}", ex.Message);
            return null;
        }
    }

    private void OnChange()
    {
        lock (_sync)
        {
            if (_disposed) return;
            var wait = _schedule.Signal(DateTime.UtcNow);
            _timer.Change(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnTimer(object? state)
    {
        lock (_sync)
        {
            if (_disposed) return;
            var now = DateTime.UtcNow;
            if (!_schedule.TryTake(now))
            {
                // A change came in after the timer was set: wait out the rest of its quiet.
                if (_schedule.DueIn(now) is { } wait)
                    _timer.Change(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
                return;
            }
        }

        _changed();
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        // Too many changes at once only lost their details: a look covers them. Anything else may
        // have ended the watch.
        if (e.GetException() is not InternalBufferOverflowException)
        {
            _broken = true;
            Log.Info("The local AI custom folder watch failed: {Message}", e.GetException()?.Message);
        }

        OnChange();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        _timer.Dispose();
    }
}
