using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using OverTranslate.Services;
using OverTranslate.Services.Downloads;
using OverTranslate.Services.Ocr.Manga;
using Xunit;

namespace OverTranslate.Tests;

public sealed class MangaModelStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ot-manga-store-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static readonly byte[] Detector = Enumerable.Range(0, 40_000).Select(i => (byte)(i * 7)).ToArray();
    private static readonly byte[] Vocabulary = Encoding.UTF8.GetBytes("[PAD]\n[UNK]\nあ\n");

    private const string First = "https://first.example/v/{name}";
    private const string Second = "https://second.example/v/{name}";

    private static MangaModelManifest Manifest(string version = "1", params string[] sources) => new(
        version,
        [.. (sources.Length == 0 ? [First] : sources).Select((url, i) => new MangaModelSource($"source{i}", url, null))],
        [
            new MangaModelFile("detector", "detector.onnx", Detector.Length, Hash(Detector)),
            new MangaModelFile("vocabulary", "vocab.txt", Vocabulary.Length, Hash(Vocabulary)),
        ]);

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private MangaModelStore Store(MangaModelManifest manifest, FakeServer server) =>
        new(manifest, _root, server)
        {
            RetryDelay = TimeSpan.Zero,
            // Judged over a fraction of a second, so a slow source shows itself inside a test.
            SlowWindow = TimeSpan.FromMilliseconds(300),
            SlowBytesPerSecond = 200_000,
            StallTimeout = TimeSpan.FromMilliseconds(400),
            // These are about moving on from a source; comparing them first is DownloaderTests'.
            ProbeWindow = TimeSpan.Zero,
        };

    private string PartFor(MangaModelManifest manifest, string name) =>
        Downloader.PartPath(Path.Combine(_root, "v" + manifest.Version, name));

    [Fact]
    public async Task ADownload_EndsReady_WithEveryFileInTheVersionFolder()
    {
        var server = new FakeServer();
        var store = Store(Manifest(), server);
        Assert.Equal(MangaModelState.NotDownloaded, store.State);

        await store.DownloadAsync();

        Assert.Equal(MangaModelState.Ready, store.State);
        Assert.Equal(Detector, File.ReadAllBytes(store.PathOf("detector")));
        Assert.Equal(Path.Combine(_root, "v1", "vocab.txt"), store.PathOf("vocabulary"));
        Assert.Equal(["https://first.example/v/detector.onnx", "https://first.example/v/vocab.txt"],
            server.Requests.Select(r => r.Url));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "v1"), "*.part"));
    }

    // ── Moving on to the next source ─────────────────────────────────────────

    [Fact]
    public async Task AFirstSourceThatKeepsFailing_IsRetried_ThenTheSecondIsUsed()
    {
        var server = new FakeServer { ["first.example"] = new() { Status = HttpStatusCode.ServiceUnavailable } };
        var store = Store(Manifest("1", First, Second), server);

        await store.DownloadAsync();

        Assert.Equal(MangaModelState.Ready, store.State);
        Assert.Equal(3, server.Requests.Count(r => r.Url == "https://first.example/v/detector.onnx"));
        Assert.Equal(1, server.Requests.Count(r => r.Url == "https://second.example/v/detector.onnx"));
        Assert.Equal(Detector, File.ReadAllBytes(store.PathOf("detector")));
    }

    [Fact]
    public async Task AFirstSourceWithTheWrongBytes_IsLeftAtOnce_ForTheSecond()
    {
        var server = new FakeServer { ["first.example"] = new() { Corrupt = true } };
        var store = Store(Manifest("1", First, Second), server);

        await store.DownloadAsync();

        Assert.Equal(MangaModelState.Ready, store.State);
        // A whole file that does not hash right is that source's content; asking again changes nothing.
        Assert.Equal(1, server.Requests.Count(r => r.Url == "https://first.example/v/detector.onnx"));
        Assert.Equal(Detector, File.ReadAllBytes(store.PathOf("detector")));
    }

    [Fact]
    public async Task ASlowFirstSource_IsLeftForTheSecond_WhichCarriesOnFromItsPart()
    {
        // 20 KB/s against a 200 KB/s floor: 40 KB would take two seconds.
        var server = new FakeServer { ["first.example"] = new() { BytesPerTick = 1000 } };
        var manifest = Manifest("1", First, Second);
        var store = Store(manifest, server);
        var timer = System.Diagnostics.Stopwatch.StartNew();

        await store.DownloadAsync();

        Assert.Equal(MangaModelState.Ready, store.State);
        Assert.Equal(Detector, File.ReadAllBytes(store.PathOf("detector")));
        // What the first sent is not asked for again.
        var second = Assert.Single(server.Requests, r => r.Url == "https://second.example/v/detector.onnx");
        Assert.True(second.RangeFrom > 0);
        Assert.InRange(timer.Elapsed.TotalSeconds, 0, 1.8);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "v1"), "*.part"));
    }

    [Fact]
    public async Task WhenEverySourceIsSlow_TheFastestIsKept_AndResumedWhereItLeftOff()
    {
        var server = new FakeServer
        {
            ["first.example"] = new() { BytesPerTick = 500 },     // 10 KB/s
            ["second.example"] = new() { BytesPerTick = 3000 },   // 60 KB/s
        };
        var store = Store(Manifest("1", First, Second), server);

        await store.DownloadAsync();

        Assert.Equal(MangaModelState.Ready, store.State);
        Assert.Equal(Detector, File.ReadAllBytes(store.PathOf("detector")));
        // Both carry on from the one part: the second from where the first stopped, and again from
        // where it was itself judged slow.
        var second = server.Requests.Where(r => r.Url == "https://second.example/v/detector.onnx").ToList();
        Assert.Equal(2, second.Count);
        Assert.True(second[0].RangeFrom > 0);
        Assert.True(second[1].RangeFrom > second[0].RangeFrom);
        // The slower one is not gone back to.
        Assert.Single(server.Requests, r => r.Url == "https://first.example/v/detector.onnx");
    }

    [Fact]
    public async Task ASourceWithoutTheFile_IsLeftWithoutAskingAgain()
    {
        var server = new FakeServer { ["first.example"] = new() { Status = HttpStatusCode.NotFound } };
        var store = Store(Manifest("1", First, Second), server);

        await store.DownloadAsync();

        Assert.Equal(1, server.Requests.Count(r => r.Url == "https://first.example/v/detector.onnx"));
        Assert.Equal(MangaModelState.Ready, store.State);
    }

    [Fact]
    public async Task ASourceFoundSlow_IsTriedLastForTheRestOfTheDownload()
    {
        var server = new FakeServer { ["first.example"] = new() { BytesPerTick = 1000 } };
        var store = Store(Manifest("1", First, Second), server);

        await store.DownloadAsync();

        // Judged slow on the detector; vocab.txt goes straight to the second source.
        Assert.DoesNotContain(server.Requests, r => r.Url == "https://first.example/v/vocab.txt");
        Assert.Contains(server.Requests, r => r.Url == "https://second.example/v/vocab.txt");
    }

    [Fact]
    public async Task EverySourceFailing_EndsAsAServerFailure()
    {
        var server = new FakeServer
        {
            ["first.example"] = new() { Status = HttpStatusCode.ServiceUnavailable },
            ["second.example"] = new() { Status = HttpStatusCode.NotFound },
        };
        var store = Store(Manifest("1", First, Second), server);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => store.DownloadAsync());

        Assert.Equal(MangaDownloadFailure.Server, MangaModelStore.Classify(ex));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Equal(MangaModelState.NotDownloaded, store.State);
    }

    [Fact]
    public async Task EverySourceWithTheWrongBytes_EndsAsAChecksumFailure()
    {
        var server = new FakeServer
        {
            ["first.example"] = new() { Corrupt = true },
            ["second.example"] = new() { Corrupt = true },
        };
        var store = Store(Manifest("1", First, Second), server);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => store.DownloadAsync());

        Assert.Equal(MangaDownloadFailure.Checksum, MangaModelStore.Classify(ex));
        Assert.Equal(MangaModelState.NotDownloaded, store.State);
        Assert.False(File.Exists(Path.Combine(_root, "v1", "detector.onnx")));
    }

    [Fact]
    public async Task ATransferThatStalls_IsDropped_AndRetried()
    {
        var server = new FakeServer { ["first.example"] = new() { StallFirst = true } };
        var store = Store(Manifest(), server);

        await store.DownloadAsync();

        Assert.Equal(MangaModelState.Ready, store.State);
        Assert.Equal(2, server.Requests.Count(r => r.Url.EndsWith("detector.onnx")));
    }

    // ── Keeping nothing short of a whole download ────────────────────────────

    [Fact]
    public async Task ACancelledDownload_LeavesNothingBehind()
    {
        var server = new FakeServer { ["first.example"] = new() { BytesPerTick = 1000 } };
        var store = new MangaModelStore(Manifest(), _root, server) { RetryDelay = TimeSpan.Zero };
        var download = store.DownloadAsync();
        while (!Directory.Exists(Path.Combine(_root, "v1")) ||
               Directory.GetFiles(Path.Combine(_root, "v1")).Length == 0)
            await Task.Delay(10);

        store.CancelDownload();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.False(Directory.Exists(Path.Combine(_root, "v1")));
        Assert.Equal(MangaModelState.NotDownloaded, store.State);
    }

    [Fact]
    public async Task ADownloadGivenUpOn_LeavesNothingBehind_NotEvenTheFilesItFinished()
    {
        // detector.onnx arrives whole; vocab.txt never does.
        var server = new FakeServer { ["first.example"] = new() { Status = HttpStatusCode.NotFound, OnlyFor = "vocab.txt" } };
        var store = Store(Manifest(), server);

        await Assert.ThrowsAsync<HttpRequestException>(() => store.DownloadAsync());

        Assert.Contains(server.Requests, r => r.Url.EndsWith("detector.onnx"));
        Assert.False(Directory.Exists(Path.Combine(_root, "v1")));
    }

    [Fact]
    public async Task WhatAnEarlierDownloadLeft_IsClearedBeforeStartingOver()
    {
        var manifest = Manifest();
        var folder = Path.Combine(_root, "v1");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "detector.onnx"), Detector);
        File.WriteAllBytes(PartFor(manifest, "vocab.txt"), Vocabulary[..3]);
        var server = new FakeServer();
        var store = Store(manifest, server);

        await store.DownloadAsync();

        // Both fetched again, from the first byte.
        Assert.Equal([("https://first.example/v/detector.onnx", (long?)null), ("https://first.example/v/vocab.txt", null)],
            server.Requests);
        Assert.Equal(MangaModelState.Ready, store.State);
        Assert.Empty(Directory.GetFiles(folder, "*.part"));
    }

    [Fact]
    public void AtStart_AnUnfinishedFolderIsRemoved_AndACompleteOneKept()
    {
        var folder = Path.Combine(_root, "v1");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "detector.onnx"), Detector);
        var store = Store(Manifest(), new FakeServer());

        store.DiscardIncomplete();
        Assert.False(Directory.Exists(folder));

        store.DownloadAsync().GetAwaiter().GetResult();
        store.DiscardIncomplete();
        Assert.Equal(MangaModelState.Ready, store.State);
    }

    [Fact]
    public async Task AlreadyComplete_DownloadingAgainFetchesNothing()
    {
        await Store(Manifest(), new FakeServer()).DownloadAsync();
        var server = new FakeServer();

        await Store(Manifest(), server).DownloadAsync();

        Assert.Empty(server.Requests);
    }

    // ── Resuming, within one download ────────────────────────────────────────

    [Fact]
    public async Task ATransferThatDrops_IsResumedFromTheSameSource()
    {
        var server = new FakeServer { ["first.example"] = new() { TruncateFirst = true } };
        var store = Store(Manifest("1", First, Second), server);

        await store.DownloadAsync();

        Assert.Equal([(long?)null, Detector.Length / 2],
            server.Requests.Where(r => r.Url.EndsWith("detector.onnx")).Select(r => r.RangeFrom));
        Assert.DoesNotContain(server.Requests, r => r.Url.StartsWith("https://second.example"));
        Assert.Equal(Detector, File.ReadAllBytes(store.PathOf("detector")));
    }

    [Fact]
    public async Task AResumedFileThatDoesNotCheckOut_IsFetchedWholeOnceFromTheSameSource()
    {
        // The half that arrived before the drop was wrong; the rest, sent on resuming, is right.
        var server = new FakeServer { ["first.example"] = new() { TruncateFirst = true, CorruptFirst = true } };
        var store = Store(Manifest("1", First, Second), server);

        await store.DownloadAsync();

        Assert.Equal([(long?)null, Detector.Length / 2, null],
            server.Requests.Where(r => r.Url.EndsWith("detector.onnx")).Select(r => r.RangeFrom));
        Assert.DoesNotContain(server.Requests, r => r.Url.StartsWith("https://second.example"));
        Assert.Equal(Detector, File.ReadAllBytes(store.PathOf("detector")));
    }

    [Fact]
    public async Task AServerThatIgnoresTheRange_StartsTheFileOver()
    {
        var server = new FakeServer { ["first.example"] = new() { TruncateFirst = true, IgnoreRange = true } };
        var store = Store(Manifest(), server);

        await store.DownloadAsync();

        Assert.Equal(Detector, File.ReadAllBytes(store.PathOf("detector")));
    }

    [Fact]
    public async Task AFailedRequest_IsRetried()
    {
        var server = new FakeServer { ["first.example"] = new() { FailFirst = true } };
        var store = Store(Manifest(), server);

        await store.DownloadAsync();

        Assert.Equal(MangaModelState.Ready, store.State);
        Assert.Equal(2, server.Requests.Count(r => r.Url.EndsWith("detector.onnx")));
    }

    // ── State ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ANewVersion_IsNotReadyUntilDownloaded_AndReplacesTheOldOne()
    {
        await Store(Manifest("1"), new FakeServer()).DownloadAsync();

        var newer = Store(Manifest("2"), new FakeServer());
        Assert.Equal(MangaModelState.NotDownloaded, newer.State);

        await newer.DownloadAsync();

        Assert.Equal(MangaModelState.Ready, newer.State);
        Assert.False(Directory.Exists(Path.Combine(_root, "v1")));
    }

    [Fact]
    public async Task AFileAddedToTheSameVersion_IsFetched_WithTheRestOfIt()
    {
        var earlier = new MangaModelManifest("1", Manifest().Sources, [Manifest().Files[0]]);
        await Store(earlier, new FakeServer()).DownloadAsync();

        var store = Store(Manifest(), new FakeServer());
        Assert.Equal(MangaModelState.NotDownloaded, store.State);
        Assert.False(store.HasOtherVersion);

        store.DiscardIncomplete();
        Assert.False(Directory.Exists(Path.Combine(_root, "v1")));

        var server = new FakeServer();
        await Store(Manifest(), server).DownloadAsync();

        Assert.Equal(["https://first.example/v/detector.onnx", "https://first.example/v/vocab.txt"],
            server.Requests.Select(r => r.Url));
    }

    [Fact]
    public async Task AnOlderVersionInFull_IsAnOtherVersion_UntilTheNewOneIsDownloaded()
    {
        await Store(Manifest("1"), new FakeServer()).DownloadAsync();

        var newer = Store(Manifest("2"), new FakeServer());
        Assert.True(newer.HasOtherVersion);

        await newer.DownloadAsync();

        Assert.False(newer.HasOtherVersion);
    }

    [Fact]
    public async Task ANewerVersionInFull_IsAnOtherVersion_Too()
    {
        await Store(Manifest("3"), new FakeServer()).DownloadAsync();

        Assert.True(Store(Manifest("2"), new FakeServer()).HasOtherVersion);
    }

    [Fact]
    public async Task ThisVersionReady_HasNoOtherVersion_EvenWithAnOlderOneLeft()
    {
        await Store(Manifest("1"), new FakeServer()).DownloadAsync();
        CopyFolder(Path.Combine(_root, "v1"), Path.Combine(_root, "v0"));
        File.WriteAllText(Path.Combine(_root, "v0", "verified.json"),
            File.ReadAllText(Path.Combine(_root, "v0", "verified.json")).Replace("\"version\":\"1\"", "\"version\":\"0\""));

        var store = Store(Manifest("1"), new FakeServer());

        Assert.Equal(MangaModelState.Ready, store.State);
        Assert.False(store.HasOtherVersion);
    }

    [Fact]
    public void NothingHere_HasNoOtherVersion()
    {
        Assert.False(Store(Manifest("2"), new FakeServer()).HasOtherVersion);
        Assert.False(new MangaModelStore(null, _root).HasOtherVersion);
    }

    [Theory]
    [InlineData("no marker")]
    [InlineData("marker for another version")]
    [InlineData("truncated file")]
    [InlineData("missing file")]
    [InlineData("broken marker")]
    [InlineData("marker lists no files")]
    public async Task AnOlderFolderNotInFull_IsNoOtherVersion(string damage)
    {
        await Store(Manifest("1"), new FakeServer()).DownloadAsync();
        var old = Path.Combine(_root, "v1");
        var marker = Path.Combine(old, "verified.json");
        switch (damage)
        {
            case "no marker": File.Delete(marker); break;
            case "marker for another version":
                File.WriteAllText(marker, File.ReadAllText(marker).Replace("\"version\":\"1\"", "\"version\":\"7\""));
                break;
            case "truncated file": File.WriteAllBytes(Path.Combine(old, "detector.onnx"), Detector[..10]); break;
            case "missing file": File.Delete(Path.Combine(old, "vocab.txt")); break;
            case "broken marker": File.WriteAllText(marker, "{\"version\":"); break;
            case "marker lists no files": File.WriteAllText(marker, "{\"version\":\"1\",\"files\":[]}"); break;
        }

        Assert.False(Store(Manifest("2"), new FakeServer()).HasOtherVersion);
    }

    [Fact]
    public async Task WhileDownloading_ThereIsNoOtherVersionToTellOf()
    {
        await Store(Manifest("1"), new FakeServer()).DownloadAsync();
        var newer = Store(Manifest("2"), new FakeServer { ["first.example"] = new() { BytesPerTick = 100 } });

        var download = newer.DownloadAsync();
        Assert.Equal(MangaModelState.Downloading, newer.State);
        Assert.False(newer.HasOtherVersion);

        newer.CancelDownload();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.True(newer.HasOtherVersion);
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
    }

    [Fact]
    public async Task ATruncatedFile_IsNoLongerReady()
    {
        var store = Store(Manifest(), new FakeServer());
        await store.DownloadAsync();

        File.WriteAllBytes(store.PathOf("detector"), Detector[..10]);

        Assert.Equal(MangaModelState.NotDownloaded, store.State);
    }

    [Fact]
    public async Task Delete_RemovesEverything_AndSaysSo()
    {
        var store = Store(Manifest(), new FakeServer());
        await store.DownloadAsync();
        var changed = 0;
        store.Changed += (_, _) => changed++;

        store.Delete();

        Assert.Equal(MangaModelState.NotDownloaded, store.State);
        Assert.False(Directory.Exists(_root));
        Assert.True(changed > 0);
    }

    [Fact]
    public void WithoutAManifest_ThereIsNothingToDownload()
    {
        Assert.Equal(MangaModelState.Unavailable, new MangaModelStore(null, _root).State);
    }

    // ── The manifest ─────────────────────────────────────────────────────────

    private const string AFile = """{"role":"a","name":"a","size":1,"sha256":"0000000000000000000000000000000000000000000000000000000000000000"}""";

    [Theory]
    [InlineData("""{"version":"1","sources":[{"name":"s","url":"https://x/{name}"}],"files":[]}""")]
    [InlineData("""{"version":"","sources":[{"name":"s","url":"https://x/{name}"}],"files":[""" + AFile + "]}")]
    [InlineData("""{"version":"1","sources":[{"name":"s","url":"https://x/{name}"}],"files":[{"role":"a","name":"../a","size":1,"sha256":"0000000000000000000000000000000000000000000000000000000000000000"}]}""")]
    [InlineData("""{"version":"1","sources":[{"name":"s","url":"https://x/{name}"}],"files":[{"role":"a","name":"a","size":1,"sha256":"00"}]}""")]
    [InlineData("""{"version":"1","files":[""" + AFile + "]}")]
    [InlineData("""{"version":"1","sources":[],"files":[""" + AFile + "]}")]
    [InlineData("""{"version":"1","sources":[{"name":"s","url":"https://x/a"}],"files":[""" + AFile + "]}")]
    [InlineData("""{"version":"1","sources":[{"name":"s","url":"ftp://x/{name}"}],"files":[""" + AFile + "]}")]
    [InlineData("""{"version":"1","sources":[{"name":"s","url":"https://x/{name}","files":["b"]}],"files":[""" + AFile + "]}")]
    [InlineData("""{"version":"1","sources":[{"name":"s","url":"https://x/{name}","files":[]}],"files":[""" + AFile + "]}")]
    public void AMalformedManifest_IsRefused(string json) =>
        Assert.Throws<InvalidDataException>(() => MangaModelManifest.Parse(json));

    [Fact]
    public void ASourceWithAFileList_OnlyServesThoseFiles()
    {
        var manifest = MangaModelManifest.Parse("""
            {"version":"1",
             "sources":[{"name":"one","url":"https://one/{name}","files":["a"]},
                        {"name":"two","url":"https://two/r/{name}"}],
             "files":[{"role":"a","name":"a","size":1,"sha256":"0000000000000000000000000000000000000000000000000000000000000000"},
                      {"role":"b","name":"b c","size":1,"sha256":"0000000000000000000000000000000000000000000000000000000000000000"}]}
            """);

        Assert.Equal(["https://one/a", "https://two/r/a"],
            manifest.SourcesOf(manifest.File("a")).Select(s => s.Url.AbsoluteUri));
        Assert.Equal(["https://two/r/b%20c"], manifest.SourcesOf(manifest.File("b")).Select(s => s.Url.AbsoluteUri));
    }

    [Fact]
    public void TheShippedManifest_NamesEveryFileThePipelineOpens()
    {
        var manifest = MangaModelManifest.Parse(File.ReadAllText(MangaModelManifest.ShippedPath));

        foreach (var role in new[] { "detector", "encoder", "decoder-cross", "decoder-step", "vocabulary", "columns" })
            Assert.NotNull(manifest.File(role));
        Assert.InRange(manifest.TotalBytes, 340_000_000, 370_000_000);
    }

    [Fact]
    public void TheShippedManifest_HasHuggingFace_TheGitHubRelease_AndModelScope_ForEveryFile()
    {
        var manifest = MangaModelManifest.Parse(File.ReadAllText(MangaModelManifest.ShippedPath));
        var detectorRepo = "https://huggingface.co/hon-lu/comic-text-and-bubble-detector-onnx-fp16/resolve/v1/";
        var ocrRepo = "https://huggingface.co/hon-lu/manga-ocr-base-CPT-flex-onnx-fp16/resolve/v1/";
        var columnsRepo = "https://huggingface.co/hon-lu/craft-mlt-25k-onnx-fp16/resolve/v1/";
        var release = $"https://github.com/Hon-Lu/OverTranslate-assets/releases/download/manga-vertical-v{manifest.Version}/";
        var modelScope = $"https://www.modelscope.cn/models/honlu0921/OverTranslate-assets/resolve/master/manga-vertical-v{manifest.Version}/";

        foreach (var file in manifest.Files)
        {
            var urls = manifest.SourcesOf(file).Select(s => s.Url.AbsoluteUri).ToList();
            var hub = file.Role switch { "detector" => detectorRepo, "columns" => columnsRepo, _ => ocrRepo };
            Assert.Equal([hub + file.Name, release + file.Name, modelScope + file.Name], urls);
        }
    }

    [Theory]
    [InlineData("http://127.0.0.1:8791/{name}", "http://127.0.0.1:8791/vocab.txt")]
    [InlineData("http://127.0.0.1:8791/models/", "http://127.0.0.1:8791/models/vocab.txt")]
    [InlineData("http://127.0.0.1:8791/models", "http://127.0.0.1:8791/models/vocab.txt")]
    public void TheOverride_IsTheOnlySource(string url, string expected)
    {
        var manifest = MangaModelManifest.Parse(File.ReadAllText(MangaModelManifest.ShippedPath)).WithOnlySource(url);

        Assert.Single(manifest.Sources);
        Assert.Equal([expected], manifest.SourcesOf(manifest.File("vocabulary")).Select(s => s.Url.AbsoluteUri));
        Assert.Single(manifest.SourcesOf(manifest.File("detector")));
    }

    // ── Failures, as the card words them ─────────────────────────────────────

    [Fact]
    public void DownloadFailures_AreSortedIntoWhatThePersonCanBeTold()
    {
        Assert.Equal(MangaDownloadFailure.Server,
            MangaModelStore.Classify(new HttpRequestException("404", null, HttpStatusCode.NotFound)));
        Assert.Equal(MangaDownloadFailure.Network, MangaModelStore.Classify(new HttpRequestException("no route")));
        Assert.Equal(MangaDownloadFailure.Network,
            MangaModelStore.Classify(new HttpIOException(HttpRequestError.ResponseEnded, "short")));
        Assert.Equal(MangaDownloadFailure.Network,
            MangaModelStore.Classify(new IOException("reset", new System.Net.Sockets.SocketException())));
        Assert.Equal(MangaDownloadFailure.Checksum, MangaModelStore.Classify(new InvalidDataException("hash")));
        Assert.Equal(MangaDownloadFailure.Disk, MangaModelStore.Classify(new IOException("disk full")));
        Assert.Equal(MangaDownloadFailure.Disk, MangaModelStore.Classify(new UnauthorizedAccessException()));
        Assert.Equal(MangaDownloadFailure.Other, MangaModelStore.Classify(new InvalidOperationException()));
    }

    [Fact]
    public void TheModelsLive_InTheLocalAssetsFolder_NotRoamingNorTheInstallFolder()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // Wherever the person moved them, if they did (see AssetsLocationTests); the default otherwise.
        var assets = AppDataPaths.ResolveAssetsRoot(
            SettingsService.Instance.Current.AssetsLocation, Path.Combine(local, "OverTranslate-assets"));

        Assert.Equal(assets, AppDataPaths.AssetsRoot);
        Assert.Equal(Path.Combine(assets, "models", "manga-vertical"), MangaModelStore.DefaultRoot);
        Assert.Equal(Path.Combine(assets, "runtimes"), AppDataPaths.Runtimes);
        Assert.False(MangaModelStore.DefaultRoot.StartsWith(roaming, StringComparison.OrdinalIgnoreCase));
        // Velopack's install root, emptied by a reinstall: see AppDataPaths.
        Assert.False(MangaModelStore.DefaultRoot.StartsWith(
            Path.Combine(local, "OverTranslate") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Range-aware file server, one behaviour per host, standing in at the HttpClient's handler.
    /// </summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        private readonly Dictionary<string, Host> _hosts = [];
        private readonly object _sync = new();

        public Host this[string host]
        {
            get => _hosts.TryGetValue(host, out var found) ? found : _hosts[host] = new Host();
            init => _hosts[host] = value;
        }

        public List<(string Url, long? RangeFrom)> Requests { get; } = [];

        internal sealed class Host
        {
            public HttpStatusCode? Status { get; init; }
            public bool Corrupt { get; init; }
            public bool FailFirst { get; init; }
            public bool StallFirst { get; init; }
            public bool IgnoreRange { get; init; }
            /// <summary>The first detector response stops halfway.</summary>
            public bool TruncateFirst { get; init; }
            /// <summary>The first detector response has a wrong first byte.</summary>
            public bool CorruptFirst { get; init; }
            /// <summary>When set, <see cref="Status"/> applies to this file only.</summary>
            public string? OnlyFor { get; init; }
            internal bool Truncated;
            internal bool CorruptedOnce;
            /// <summary>When set, the body trickles out this many bytes every 50ms.</summary>
            public int? BytesPerTick { get; init; }
            internal bool Failed;
            internal bool Stalled;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            var from = request.Headers.Range?.Ranges.First().From;
            Host host;
            lock (_sync)
            {
                Requests.Add((url.AbsoluteUri, from));
                host = this[url.Host];
            }

            if (host.Status is { } status && (host.OnlyFor is null || url.AbsolutePath.EndsWith(host.OnlyFor)))
                return Task.FromResult(new HttpResponseMessage(status));
            if (host.FailFirst && url.AbsolutePath.EndsWith("detector.onnx") && !host.Failed)
            {
                host.Failed = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            var data = url.AbsolutePath.EndsWith("detector.onnx") ? Detector : Vocabulary;
            var detector = url.AbsolutePath.EndsWith("detector.onnx");
            if (host.Corrupt || (host.CorruptFirst && detector && !host.CorruptedOnce))
            {
                host.CorruptedOnce = true;
                data = [.. data];
                data[0] ^= 0xFF;
            }

            var partial = from is not null && !host.IgnoreRange;
            var body = partial ? data[(int)from!.Value..] : data;
            if (host.TruncateFirst && detector && !host.Truncated)
            {
                host.Truncated = true;
                body = body[..(body.Length / 2)];
            }
            Stream stream = new MemoryStream(body);
            if (host.StallFirst && url.AbsolutePath.EndsWith("detector.onnx") && !host.Stalled)
            {
                host.Stalled = true;
                stream = new Trickle(body, 100, stallAfter: 1);
            }
            else if (host.BytesPerTick is { } perTick)
            {
                stream = new Trickle(body, perTick);
            }

            return Task.FromResult(new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            });
        }
    }

    /// <summary>A body that arrives a little at a time, or stops arriving.</summary>
    private sealed class Trickle(byte[] data, int perTick, int? stallAfter = null) : Stream
    {
        private int _position;
        private int _reads;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length) return 0;
            if (stallAfter is { } limit && _reads >= limit)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            await Task.Delay(50, cancellationToken);
            _reads++;
            var count = Math.Min(Math.Min(perTick, buffer.Length), data.Length - _position);
            data.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
