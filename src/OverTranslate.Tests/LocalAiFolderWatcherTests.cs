using System.IO;
using OverTranslate.Services.LocalAi;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>The custom folder's watch: a burst of changes is one look, and a steady stream is not none.</summary>
public sealed class LocalAiFolderWatcherTests : IDisposable
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(5);
    private static readonly DateTime T0 = new(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ot-localai-watch-" + Guid.NewGuid().ToString("N"));

    public LocalAiFolderWatcherTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static DateTime At(double ms) => T0.AddMilliseconds(ms);

    [Fact]
    public void NothingWaits_UntilAChange()
    {
        var schedule = new LocalAiScanSchedule(Quiet, Longest);
        Assert.Null(schedule.DueIn(At(0)));
        Assert.False(schedule.TryTake(At(10_000)));
    }

    [Fact]
    public void ABurst_IsOneLook_OnceItHasBeenQuiet()
    {
        var schedule = new LocalAiScanSchedule(Quiet, Longest);
        for (var ms = 0; ms <= 300; ms += 10) schedule.Signal(At(ms));

        Assert.False(schedule.TryTake(At(300 + 699)));
        Assert.True(schedule.TryTake(At(300 + 700)));
        Assert.False(schedule.TryTake(At(300 + 701))); // taken once
        Assert.Null(schedule.DueIn(At(2000)));
    }

    [Fact]
    public void AChangeDuringTheQuiet_PutsTheLookOff()
    {
        var schedule = new LocalAiScanSchedule(Quiet, Longest);
        Assert.Equal(Quiet, schedule.Signal(At(0)));
        Assert.Equal(Quiet, schedule.Signal(At(500)));
        Assert.False(schedule.TryTake(At(700)));
        Assert.Equal(TimeSpan.FromMilliseconds(500), schedule.DueIn(At(700)));
        Assert.True(schedule.TryTake(At(1200)));
    }

    [Fact]
    public void ASteadyStream_LikeACopyOfGigabytes_IsOneLookPerLongest_AndNoMore()
    {
        // A change every 200 ms for 20 s never goes quiet.
        var schedule = new LocalAiScanSchedule(Quiet, Longest);
        var looks = new List<double>();
        for (var ms = 0; ms <= 20_000; ms += 50)
        {
            if (ms % 200 == 0) schedule.Signal(At(ms));
            if (schedule.TryTake(At(ms))) looks.Add(ms);
        }

        Assert.Equal([5000d, 10_200d, 15_400d], looks);
    }

    [Fact]
    public async Task TheWatch_FoldsManyChangesIntoOneCall()
    {
        var calls = 0;
        using var watcher = LocalAiFolderWatcher.TryStart(_folder, () => Interlocked.Increment(ref calls));
        Assert.NotNull(watcher);

        var path = Path.Combine(_folder, "copying.gguf");
        await using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            for (var i = 0; i < 20; i++)
            {
                stream.Write(new byte[64 * 1024]);
                stream.Flush(flushToDisk: true);
            }
        }

        File.Move(path, Path.Combine(_folder, "done.gguf"));
        await WaitFor(() => Volatile.Read(ref calls) > 0, TimeSpan.FromSeconds(5));
        await Task.Delay(Quiet * 2);

        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task OtherFiles_AreNotWatched()
    {
        var calls = 0;
        using var watcher = LocalAiFolderWatcher.TryStart(_folder, () => Interlocked.Increment(ref calls));

        File.WriteAllText(Path.Combine(_folder, "notes.txt"), "x");
        await Task.Delay(Quiet * 2);

        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task ADisposedWatch_CallsNothing()
    {
        var calls = 0;
        var watcher = LocalAiFolderWatcher.TryStart(_folder, () => Interlocked.Increment(ref calls))!;
        File.WriteAllText(Path.Combine(_folder, "a.gguf"), "x");
        watcher.Dispose();
        watcher.Dispose(); // twice is harmless

        await Task.Delay(Quiet * 2);
        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public void AFolderThatIsNotThere_CannotBeWatched() =>
        Assert.Null(LocalAiFolderWatcher.TryStart(Path.Combine(_folder, "missing"), () => { }));

    private static async Task WaitFor(Func<bool> done, TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        while (!done() && DateTime.UtcNow < until) await Task.Delay(50);
    }
}
