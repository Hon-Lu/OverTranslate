using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using OverTranslate.Services.Downloads;
using Xunit;

namespace OverTranslate.Tests;

public sealed class DownloaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ot-downloader-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static readonly byte[] Big = Enumerable.Range(0, 120_000).Select(i => (byte)(i * 31 + 7)).ToArray();
    private static readonly byte[] Other = Enumerable.Range(0, 90_000).Select(i => (byte)(i * 17 + 3)).ToArray();

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private const int Probe = 16_000;

    private static Downloader Engine(FakeServer server, TimeSpan? probeWindow = null) => new(server)
    {
        RetryDelay = TimeSpan.Zero,
        SlowWindow = TimeSpan.FromMilliseconds(300),
        SlowBytesPerSecond = 200_000,
        StallTimeout = TimeSpan.FromSeconds(2),
        ProbeWindow = probeWindow ?? TimeSpan.FromSeconds(3),
        ProbeBytes = Probe,
    };

    private static DownloadSource Source(string host, string file = "big.bin") =>
        new(host, new Uri($"https://{host}/{file}"));

    private string Target(string file = "big.bin") => Path.Combine(_root, file);

    // ── Picking a source ─────────────────────────────────────────────────────

    [Fact]
    public async Task TheFastestSource_IsPicked_WhateverTheListsOrder()
    {
        var server = new FakeServer { ["slow.example"] = new() { BytesPerTick = 1000 } };
        var engine = Engine(server);

        await engine.FetchAsync([Source("slow.example"), Source("fast.example")], Target(), Big.Length, Hash(Big));

        Assert.Equal(Big, File.ReadAllBytes(Target()));
        // Both were asked for the first bytes; the file itself came from the fast one alone.
        Assert.Contains(server.Requests, r => r.Host == "slow.example" && r.IsProbe);
        Assert.Contains(server.Requests, r => r.Host == "fast.example" && r.IsProbe);
        Assert.DoesNotContain(server.Requests, r => r.Host == "slow.example" && !r.IsProbe);
        Assert.Single(server.Requests, r => r.Host == "fast.example" && !r.IsProbe);
    }

    [Fact]
    public async Task WhenOnlyOneSourceAnswers_ItIsTakenWithoutWaitingOutTheWindow()
    {
        var server = new FakeServer
        {
            ["down.example"] = new() { Status = HttpStatusCode.ServiceUnavailable },
            // 20 KB/s: the probe's 16 KB alone take most of a second, the window ten.
            ["only.example"] = new() { BytesPerTick = 1000 },
        };
        var engine = Engine(server, probeWindow: TimeSpan.FromSeconds(10));
        engine.SlowBytesPerSecond = 1;
        using var stop = new CancellationTokenSource();

        var started = Stopwatch.StartNew();
        var fetch = engine.FetchAsync([Source("down.example"), Source("only.example")], Target(), Big.Length, Hash(Big),
            token: stop.Token);
        while (!server.Requests.Any(r => r.Host == "only.example" && !r.IsProbe) && started.Elapsed < TimeSpan.FromSeconds(8))
            await Task.Delay(20);

        Assert.InRange(started.Elapsed.TotalSeconds, 0, 2);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
    }

    [Fact]
    public async Task TheSourceThatAnswered_GoesFirst_EvenCutOffBeforeItsFirstByte()
    {
        // Both failures arrive before the one that answers has sent anything: the comparison ends
        // there, with that one at 0 KB/s. It is still the one to use, not the failed ones listed first.
        var server = new FakeServer
        {
            ["down1.example"] = new() { Status = HttpStatusCode.ServiceUnavailable },
            ["down2.example"] = new() { Status = HttpStatusCode.ServiceUnavailable },
            ["only.example"] = new() { BytesPerTick = 10_000 },
        };
        var mid = Big[..(2 * Probe + 1000)];
        server.Files["/mid.bin"] = mid;
        var engine = Engine(server);
        engine.SlowBytesPerSecond = 1;

        await engine.FetchAsync(
            [Source("down1.example", "mid.bin"), Source("down2.example", "mid.bin"), Source("only.example", "mid.bin")],
            Target("mid.bin"), mid.Length, Hash(mid));

        Assert.Equal(mid, File.ReadAllBytes(Target("mid.bin")));
        Assert.DoesNotContain(server.Requests, r => r.Host.StartsWith("down") && !r.IsProbe);
    }

    [Fact]
    public async Task ASession_ComparesTheSourcesOnce_ForEveryFileOfTheDownload()
    {
        var server = new FakeServer { ["slow.example"] = new() { BytesPerTick = 1000 } };
        var engine = Engine(server);
        var session = new DownloadSession();

        await engine.FetchAsync([Source("slow.example"), Source("fast.example")], Target(), Big.Length, Hash(Big), session);
        var probes = server.Requests.Count(r => r.IsProbe);
        await engine.FetchAsync([Source("slow.example", "other.bin"), Source("fast.example", "other.bin")],
            Target("other.bin"), Other.Length, Hash(Other), session);

        Assert.Equal(probes, server.Requests.Count(r => r.IsProbe));
        Assert.DoesNotContain(server.Requests, r => r.Host == "slow.example" && r.Path == "/other.bin");
        Assert.Equal(Other, File.ReadAllBytes(Target("other.bin")));
    }

    [Fact]
    public async Task ASmallFile_IsNotWorthComparingFor()
    {
        var server = new FakeServer();
        var small = Big[..(Probe + 1)];
        server.Files["/small.bin"] = small;

        await Engine(server).FetchAsync([Source("first.example", "small.bin"), Source("second.example", "small.bin")],
            Target("small.bin"), small.Length, Hash(small));

        Assert.DoesNotContain(server.Requests, r => r.IsProbe);
        Assert.Equal([("first.example", (long?)null)], server.Requests.Select(r => (r.Host, r.From)));
    }

    // ── Moving on, and carrying on ───────────────────────────────────────────

    [Fact]
    public async Task ASourceThatTurnsSlow_IsLeft_AndTheNextCarriesOnFromWhereItStopped()
    {
        var server = new FakeServer { ["first.example"] = new() { BytesPerTick = 1000 } };

        await Engine(server, probeWindow: TimeSpan.Zero)
            .FetchAsync([Source("first.example"), Source("second.example")], Target(), Big.Length, Hash(Big));

        Assert.Equal(Big, File.ReadAllBytes(Target()));
        var second = Assert.Single(server.Requests, r => r.Host == "second.example");
        Assert.True(second.From > 0);
        Assert.Empty(Directory.GetFiles(_root, "*.part"));
    }

    [Fact]
    public async Task AFileStitchedFromTwoSources_ThatDoesNotCheckOut_IsFetchedWholeFromOne()
    {
        // The first sends wrong bytes, slowly; the second carries on from them, and the whole is wrong.
        var server = new FakeServer { ["first.example"] = new() { BytesPerTick = 1000, Corrupt = true } };

        await Engine(server, probeWindow: TimeSpan.Zero)
            .FetchAsync([Source("first.example"), Source("second.example")], Target(), Big.Length, Hash(Big));

        Assert.Equal(Big, File.ReadAllBytes(Target()));
        var second = server.Requests.Where(r => r.Host == "second.example").Select(r => r.From).ToList();
        Assert.Equal(2, second.Count);
        Assert.True(second[0] > 0);
        Assert.Null(second[1]);
        Assert.Single(server.Requests, r => r.Host == "first.example");
    }

    [Fact]
    public async Task APartFromAnOlderBuild_IsCarriedOn()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Target() + ".0123abcd.part", Big[..50_000]);
        var server = new FakeServer();

        await Engine(server).FetchAsync([Source("only.example")], Target(), Big.Length, Hash(Big));

        Assert.Equal(Big, File.ReadAllBytes(Target()));
        Assert.Equal([(long?)50_000], server.Requests.Select(r => r.From));
        Assert.Empty(Directory.GetFiles(_root, "*.part"));
    }

    [Fact]
    public async Task EverySourceFailing_FailsTheFile()
    {
        var server = new FakeServer
        {
            ["first.example"] = new() { Status = HttpStatusCode.NotFound },
            ["second.example"] = new() { Status = HttpStatusCode.NotFound },
        };

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            Engine(server).FetchAsync([Source("first.example"), Source("second.example")], Target(), Big.Length, Hash(Big)));

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.False(File.Exists(Target()));
    }

    /// <summary>Range-aware file server, one behaviour per host.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        private readonly Dictionary<string, Host> _hosts = [];
        private readonly object _sync = new();
        private readonly List<Request> _requests = [];

        internal Dictionary<string, byte[]> Files { get; } = new() { ["/big.bin"] = Big, ["/other.bin"] = Other };

        public Host this[string host]
        {
            get
            {
                lock (_sync) return _hosts.TryGetValue(host, out var found) ? found : _hosts[host] = new Host();
            }
            init => _hosts[host] = value;
        }

        internal IReadOnlyList<Request> Requests
        {
            get
            {
                lock (_sync) return [.. _requests];
            }
        }

        internal sealed record Request(string Host, string Path, long? From, long? To)
        {
            internal bool IsProbe => From == 0 && To == Probe - 1;
        }

        internal sealed class Host
        {
            public HttpStatusCode? Status { get; init; }
            public bool Corrupt { get; init; }
            /// <summary>When set, the body trickles out this many bytes every 50ms.</summary>
            public int? BytesPerTick { get; init; }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            var range = request.Headers.Range?.Ranges.First();
            var host = this[url.Host];
            lock (_sync) _requests.Add(new Request(url.Host, url.AbsolutePath, range?.From, range?.To));

            if (host.Status is { } status)
                return Task.FromResult(new HttpResponseMessage(status));

            var data = Files[url.AbsolutePath];
            if (host.Corrupt)
            {
                data = [.. data];
                data[0] ^= 0xFF;
            }

            var from = (int)(range?.From ?? 0);
            var to = (int)Math.Min(range?.To ?? data.Length - 1, data.Length - 1);
            var body = data[from..(to + 1)];
            Stream stream = host.BytesPerTick is { } perTick ? new Trickle(body, perTick) : new MemoryStream(body);
            return Task.FromResult(new HttpResponseMessage(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(stream),
            });
        }
    }

    /// <summary>A body that arrives a little at a time.</summary>
    private sealed class Trickle(byte[] data, int perTick) : Stream
    {
        private int _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= data.Length) return 0;
            await Task.Delay(50, cancellationToken);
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
