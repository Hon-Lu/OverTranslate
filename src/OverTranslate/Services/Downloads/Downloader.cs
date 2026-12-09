using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using NLog;
using OverTranslate.Services.Ocr.Manga;

namespace OverTranslate.Services.Downloads;

/// <summary>One place a file can be fetched from.</summary>
/// <param name="Name">For the log: which source a file came from, or why it was left.</param>
/// <param name="Entry">
/// For a zip source, the path of the file inside the zip at <paramref name="Url"/>: only that entry's
/// compressed bytes are fetched (<see cref="ZipEntryLocator"/>). Null for a plain file.
/// </param>
internal sealed record DownloadSource(string Name, Uri Url, string? Entry = null)
{
    /// <summary>What speeds are kept by: a host is as fast for one file as for the next.</summary>
    internal string Key => Url.Host;

    internal static DownloadSource FromUrl(string url)
    {
        var uri = new Uri(url);
        return new DownloadSource(uri.Host, uri);
    }
}

/// <summary>
/// What one download, of however many files, has learnt about its sources: how fast each host
/// answered, and which were found too slow. Kept for the files after, so a host is measured once.
/// </summary>
internal sealed class DownloadSession
{
    private readonly object _sync = new();
    private readonly Dictionary<string, double> _speeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _slow = new(StringComparer.OrdinalIgnoreCase);

    internal bool Knows(DownloadSource source)
    {
        lock (_sync) return _speeds.ContainsKey(source.Key);
    }

    internal double? SpeedOf(DownloadSource source)
    {
        lock (_sync) return _speeds.TryGetValue(source.Key, out var speed) ? speed : null;
    }

    internal bool IsSlow(DownloadSource source)
    {
        lock (_sync) return _slow.Contains(source.Key);
    }

    internal void Measured(DownloadSource source, double bytesPerSecond)
    {
        lock (_sync) _speeds[source.Key] = bytesPerSecond;
    }

    internal void FoundSlow(DownloadSource source, double bytesPerSecond)
    {
        lock (_sync)
        {
            _slow.Add(source.Key);
            _speeds[source.Key] = bytesPerSecond;
        }
    }
}

/// <summary>
/// Fetches one file from whichever of its sources serves it best: resumed from where it stopped,
/// and only given its real name once its size and SHA-256 are right.
/// </summary>
/// <remarks>
/// <para><b>Picking a source.</b> With more than one source for a file of any size, each is asked at
/// once for the file's first <see cref="ProbeBytes"/>, for at most <see cref="ProbeWindow"/>: the first
/// to send them all wins and the others are dropped there and then; if none does in time, the one
/// that sent the most. When every other source has failed, the one still answering is taken without
/// waiting. A host measured once is not measured again for the rest of the download
/// (<see cref="DownloadSession"/>), so a download of many files probes once or twice, not per file;
/// a small file whose hosts are not yet known goes in the list's order. Nothing about the person or
/// the machine is asked: only the speeds decide, the same for everyone.</para>
///
/// <para><b>Moving on.</b> The same source is asked again, a few times, after a connection or server
/// error. The next one is tried when those run out, straight away on a client error such as 404
/// (asking again gets the same answer), when a whole file from this one does not hash right, or when
/// it is too slow: under <see cref="SlowBytesPerSecond"/> over the last <see cref="SlowWindow"/>. A
/// source found slow goes to the back of the queue for the rest of the download. If every source
/// turns out slow, the fastest of them is used anyway, without the check — a slow line should get the
/// file slowly, not never. It fails only when every source has.</para>
///
/// <para><b>One part for every source.</b> The sources of a file serve the same bytes, so they share
/// one <c>&lt;file&gt;.part</c>: a source left at 150 MB hands the next one 150 MB, which it carries on
/// from with a range request. The whole file is hashed at the end; one that was carried on from an
/// earlier part — by this source or another — and does not check out is fetched once more from the
/// first byte from a single source. A zip source's part holds the zip's compressed bytes, not the
/// file's, so it has one of its own (<see cref="ZipPartPath"/>). A part left by an older build, named
/// after its source's URL, is taken over as the shared one.</para>
///
/// <para>A part outlives a failure: whether to keep it is the caller's call.</para>
/// </remarks>
internal sealed class Downloader
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private const int Attempts = 3;
    private static readonly Regex LegacyPart = new(@"^\.[0-9a-f]{8}\.part$", RegexOptions.CultureInvariant);

    private readonly HttpClient _http;

    internal Downloader(HttpMessageHandler? handler = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        // Per transfer, not overall: a five-gigabyte file on a slow line is not a hung request.
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("OverTranslate");
    }

    /// <summary>How long to wait before the first retry of a file; multiplied by the attempt for the next.</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The speed under which a source is left for the next one, averaged over <see cref="SlowWindow"/>.
    /// </summary>
    /// <remarks>
    /// 256 KB/s: the 341 MB of manga models in about 23 minutes. GitHub's release downloads were
    /// measured at about 40 KB/s for weeks, six times under it; Hugging Face ran at 3.5 to 41 MB/s
    /// from the same machine, fourteen times over it even at its slowest, so a passing dip does not
    /// trip it.
    /// </remarks>
    internal long SlowBytesPerSecond { get; set; } = 256 * 1024;

    /// <summary>
    /// How long a source has to show its speed before it is judged, counted from the request, and the
    /// span the speed is averaged over after that. Long enough to ride out a stall of a few seconds;
    /// short enough that a slow source costs well under a minute.
    /// </summary>
    internal TimeSpan SlowWindow { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long a transfer may go without a single byte before it counts as dropped and is retried.
    /// Also covers a source that is never judged slow, which would otherwise wait forever.
    /// </summary>
    internal TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The longest the sources are compared before one is picked; zero to never compare them.</summary>
    internal TimeSpan ProbeWindow { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How much of the file each source is asked for when they are compared. A file under twice this
    /// is too small for the comparison to pay for itself, and goes to the first source.
    /// </summary>
    internal int ProbeBytes { get; set; } = 1 << 20;

    /// <summary>Where the sources of <paramref name="target"/> keep what they fetched so far.</summary>
    internal static string PartPath(string target) => target + ".part";

    /// <summary>A zip source's own part: <c>&lt;file&gt;.&lt;first 8 hex of the URL's SHA-256&gt;.part</c>.</summary>
    internal static string ZipPartPath(string target, Uri url) =>
        $"{target}.{Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url.AbsoluteUri)))[..8].ToLowerInvariant()}.part";

    /// <param name="sources">In the order to try them when nothing has been measured.</param>
    /// <param name="session">What this download has learnt of the sources so far; null for this file alone.</param>
    /// <param name="progress">Bytes of this file received so far, as they came over the wire.</param>
    /// <param name="transfer">
    /// How many bytes the source being tried sends for the file, when it changes: a zip source sends
    /// the entry's compressed bytes. Starts at <paramref name="size"/>.
    /// </param>
    /// <param name="verifying">Called once the bytes are here and the hash is about to be taken.</param>
    /// <exception cref="InvalidDataException">The file arrived whole and did not hash right, from every source.</exception>
    internal async Task FetchAsync(
        IReadOnlyList<DownloadSource> sources, string target, long size, string sha256,
        DownloadSession? session = null, Action<long>? progress = null, Action<long>? transfer = null,
        Action? verifying = null, CancellationToken token = default)
    {
        if (sources.Count == 0) throw new InvalidOperationException($"no source for {Path.GetFileName(target)}");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var expected = sha256.ToLowerInvariant();
        session ??= new DownloadSession();
        var name = Path.GetFileName(target);

        if (File.Exists(target) && new FileInfo(target).Length == size &&
            await HashAsync(target, token).ConfigureAwait(false) == expected)
        {
            progress?.Invoke(size);
            return;
        }

        TakeOverLegacyPart(target, size, sources);
        var order = await OrderAsync(sources, name, size, session, token).ConfigureAwait(false);
        // Every one of them already found slow: no use judging them again, file after file.
        var judge = sources.Count > 1 && !order.All(session.IsSlow);

        Exception? last = null;
        var slow = new List<(DownloadSource Source, double BytesPerSecond)>();
        if (judge)
        {
            foreach (var source in order)
            {
                try
                {
                    await FetchFromAsync(source, target, size, expected, judgeSpeed: true, progress, transfer, verifying, token)
                        .ConfigureAwait(false);
                    Finished(name, source, target);
                    return;
                }
                catch (SlowSourceException ex)
                {
                    // Kept, with what it had fetched, in case nothing else is faster.
                    slow.Add((source, ex.BytesPerSecond));
                    session.FoundSlow(source, ex.BytesPerSecond);
                    last = ex;
                    Log.Warn("Download {File}: {Source} is too slow ({Rate:F0} KB/s), trying the next source",
                        name, source.Name, ex.BytesPerSecond / 1024);
                }
                catch (Exception ex) when (!token.IsCancellationRequested && IsSourceFailure(ex))
                {
                    last = ex;
                    Log.Warn(ex, "Download {File}: {Source} failed, trying the next source", name, source.Name);
                }
            }
        }
        else
        {
            slow.AddRange(order.Select(source => (source, session.SpeedOf(source) ?? 0)));
        }

        foreach (var (source, _) in slow.OrderByDescending(entry => entry.BytesPerSecond))
        {
            if (judge) Log.Info("Download {File}: every source was slow or failed; going on with {Source}", name, source.Name);
            try
            {
                await FetchFromAsync(source, target, size, expected, judgeSpeed: false, progress, transfer, verifying, token)
                    .ConfigureAwait(false);
                Finished(name, source, target);
                return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested && IsSourceFailure(ex))
            {
                last = ex;
                Log.Warn(ex, "Download {File}: {Source} failed as well", name, source.Name);
            }
        }

        throw last ?? new InvalidOperationException($"no source for {name}");
    }

    private static bool IsSourceFailure(Exception ex) =>
        ex is HttpRequestException or IOException or InvalidDataException;

    private static void Finished(string name, DownloadSource source, string target)
    {
        Log.Info("Download {File} fetched from {Source}", name, source.Name);
        // The shared part's leftovers, a zip source's, and a part from before sources shared one.
        foreach (var part in Directory.EnumerateFiles(Path.GetDirectoryName(target)!, Path.GetFileName(target) + ".*part"))
            TryDelete(part);
    }

    /// <summary>
    /// An older build named a part after the URL it came from. The largest such part becomes the
    /// shared one, so a download cut off before an update carries on after it; a zip source's part
    /// is not the file's bytes and is left alone.
    /// </summary>
    private static void TakeOverLegacyPart(string target, long size, IReadOnlyList<DownloadSource> sources)
    {
        var shared = PartPath(target);
        if (File.Exists(shared)) return;
        try
        {
            var zipParts = sources.Where(source => source.Entry is not null)
                .Select(source => ZipPartPath(target, source.Url))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var name = Path.GetFileName(target);
            var legacy = Directory.EnumerateFiles(Path.GetDirectoryName(target)!, name + ".*.part")
                .Where(path => LegacyPart.IsMatch(Path.GetFileName(path)[name.Length..]) && !zipParts.Contains(path))
                .Select(path => new FileInfo(path))
                .Where(info => info.Length <= size)
                .OrderByDescending(info => info.Length)
                .FirstOrDefault();
            if (legacy is null) return;
            File.Move(legacy.FullName, shared);
            Log.Info("Download {File}: carrying on from the {Bytes} bytes an earlier version fetched", name, legacy.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Info("Download {File}: an earlier part could not be taken over: {Message}", Path.GetFileName(target), ex.Message);
        }
    }

    // ── Picking a source ─────────────────────────────────────────────────────

    /// <summary>The sources in the order to try them: not slow before slow, then fastest first.</summary>
    private async Task<IReadOnlyList<DownloadSource>> OrderAsync(
        IReadOnlyList<DownloadSource> sources, string name, long size, DownloadSession session, CancellationToken token)
    {
        if (sources.Count <= 1) return sources;
        if (ProbeWindow > TimeSpan.Zero && size >= 2L * ProbeBytes && !sources.All(session.Knows))
            await ProbeAsync(sources, name, session, token).ConfigureAwait(false);

        // Stable: what nothing tells apart stays in the list's order. A host not measured goes after
        // those that answered and before those that failed to.
        return [.. sources
            .OrderBy(session.IsSlow)
            .ThenByDescending(source => session.SpeedOf(source) ?? FailedProbe / 2)];
    }

    /// <summary>
    /// What a source that failed to answer the comparison is noted at: under any that answered, even
    /// one stopped before its first byte because every other source had failed — that one is the
    /// answer, and must not wait behind the failed ones in the list's order.
    /// </summary>
    private const double FailedProbe = -1;

    /// <summary>
    /// Asks every source for the file's first <see cref="ProbeBytes"/> at once, and writes down how
    /// fast each sent them. Never throws for a source; only for <paramref name="token"/>.
    /// </summary>
    private async Task ProbeAsync(IReadOnlyList<DownloadSource> sources, string name, DownloadSession session, CancellationToken token)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
        race.CancelAfter(ProbeWindow);
        var clock = Stopwatch.StartNew();
        var received = new long[sources.Count];
        var finished = new TimeSpan?[sources.Count];
        var failed = new bool[sources.Count];
        var failures = 0;

        void Stop()
        {
            try
            {
                race.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        async Task ProbeOne(int index)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, sources[index].Url);
                request.Headers.Range = new RangeHeaderValue(0, ProbeBytes - 1);
                using var response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, race.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(race.Token).ConfigureAwait(false);
                var buffer = new byte[1 << 16];
                while (Interlocked.Read(ref received[index]) < ProbeBytes)
                {
                    var read = await input.ReadAsync(buffer, race.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    Interlocked.Add(ref received[index], read);
                }

                finished[index] = clock.Elapsed;
                // The first to finish is the fastest: they all started together.
                Stop();
            }
            catch (Exception)
            {
                if (race.IsCancellationRequested) return;
                failed[index] = true;
                // Every other source has failed: the one left is the answer, with no more waiting.
                if (Interlocked.Increment(ref failures) >= sources.Count - 1) Stop();
            }
        }

        await Task.WhenAll(Enumerable.Range(0, sources.Count).Select(ProbeOne)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var elapsed = clock.Elapsed;

        var results = new List<string>();
        foreach (var group in Enumerable.Range(0, sources.Count).GroupBy(i => sources[i].Key, StringComparer.OrdinalIgnoreCase))
        {
            var speed = group.Max(i => failed[i]
                ? FailedProbe
                : Interlocked.Read(ref received[i]) / Math.Max((finished[i] ?? elapsed).TotalSeconds, 0.001));
            session.Measured(sources[group.First()], speed);
            results.Add(speed == FailedProbe ? $"{group.Key} failed" : $"{group.Key} {speed / 1024:F0} KB/s");
        }

        Log.Info("Download {File}: sources compared in {Ms:F0} ms: {Results}", name, elapsed.TotalMilliseconds, string.Join(", ", results));
    }

    // ── Fetching from one source ─────────────────────────────────────────────

    /// <summary>One file from one source, retried there on errors; throws when this source is done.</summary>
    /// <remarks>
    /// From a zip source, the entry is looked up first and the source's own part holds its compressed
    /// bytes; they are inflated into a second part, which is what is hashed and kept.
    /// </remarks>
    private async Task FetchFromAsync(
        DownloadSource source, string target, long size, string expected, bool judgeSpeed,
        Action<long>? progress, Action<long>? transfer, Action? verifying, CancellationToken token)
    {
        var name = Path.GetFileName(target);
        var url = source.Url;
        var part = source.Entry is null ? PartPath(target) : ZipPartPath(target, url);
        var inflated = target + ".inflated.part";
        ZipEntrySpan? span = null;
        for (var attempt = 1; ; attempt++)
        {
            var resumed = false;
            try
            {
                if (source.Entry is { } entry && span is null)
                {
                    span = await LocateAsync(url, entry, token).ConfigureAwait(false);
                    if (span.Value.Size != size)
                        throw new InvalidDataException($"{name}: {entry} in {url} is {span.Value.Size} bytes, not {size}");
                }

                var bytes = span?.CompressedSize ?? size;
                transfer?.Invoke(bytes);
                resumed = await StreamToAsync(url, part, bytes, judgeSpeed, progress, token, span?.DataOffset)
                    .ConfigureAwait(false);

                var verified = part;
                if (span is { } zip)
                {
                    try
                    {
                        await ZipEntryLocator.ExtractAsync(part, inflated, zip, token).ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        TryDelete(part);
                        TryDelete(inflated);
                        throw;
                    }

                    verified = inflated;
                }

                verifying?.Invoke();
                var hash = await HashAsync(verified, token).ConfigureAwait(false);
                if (hash != expected)
                {
                    File.Delete(part);
                    TryDelete(inflated);
                    throw new InvalidDataException($"{name}: SHA-256 {hash} does not match the list");
                }

                File.Move(verified, target, overwrite: true);
                if (span is not null) TryDelete(part);
                return;
            }
            catch (InvalidDataException ex) when (resumed && attempt < Attempts && !token.IsCancellationRequested)
            {
                // The part it carried on from — this source's or another's — may be what was wrong:
                // once more from the first byte, all from this one.
                Log.Warn(ex, "Download {File}: a resumed file did not check out; fetching it whole from {Source}", name, source.Name);
            }
            catch (Exception ex) when (attempt < Attempts && !token.IsCancellationRequested &&
                                       ex is HttpRequestException or IOException && !IsFinalAnswer(ex))
            {
                Log.Warn(ex, "Download {File} attempt {Attempt} from {Url} failed; retrying", name, attempt, url);
                await Task.Delay(RetryDelay * attempt, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Where <paramref name="entry"/> sits in the zip at <paramref name="url"/>, from a few range requests.</summary>
    private Task<ZipEntrySpan> LocateAsync(Uri url, string entry, CancellationToken token) =>
        ZipEntryLocator.LocateAsync(
            async (count, t) =>
            {
                var (bytes, range) = await RangeAsync(url, new RangeHeaderValue(null, count), count, t).ConfigureAwait(false);
                return (bytes, range.Length ?? throw new InvalidDataException($"{url}: the server did not say how long the file is"));
            },
            async (offset, count, t) =>
            {
                var (bytes, range) = await RangeAsync(url, new RangeHeaderValue(offset, offset + count - 1), count, t)
                    .ConfigureAwait(false);
                if (range.From != offset)
                    throw new InvalidDataException($"{url}: asked for bytes from {offset}, sent from {range.From}");
                return bytes;
            },
            entry, token);

    // A small ranged GET: refused, without reading the body, unless the server answers with that range.
    private async Task<(byte[] Bytes, ContentRangeHeaderValue Range)> RangeAsync(
        Uri url, RangeHeaderValue range, int most, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(StallTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = range;
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not { } served)
                throw new InvalidDataException($"{url}: the server does not serve byte ranges");

            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new MemoryStream();
            var buffer = new byte[1 << 16];
            while (true)
            {
                var read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (bytes.Length + read > most)
                    throw new InvalidDataException($"{url}: more bytes than the range asked for");
                bytes.Write(buffer, 0, read);
            }

            return (bytes.ToArray(), served);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new HttpIOException(HttpRequestError.ResponseEnded, $"{url}: no answer in {StallTimeout.TotalSeconds:F0}s");
        }
    }

    // 404, 403 and the like: this source does not have the file, and will not on the next request
    // either. A timeout or a rate limit is worth asking again.
    private static bool IsFinalAnswer(Exception ex) =>
        ex is HttpRequestException { StatusCode: { } status } &&
        (int)status is >= 400 and < 500 &&
        status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);

    /// <param name="offset">
    /// For a zip entry, where its bytes start in the zip: they are asked for as a range, and only a
    /// server that answers with that range is accepted. Null for a whole file.
    /// </param>
    /// <returns>Whether it carried on from a part already there.</returns>
    private async Task<bool> StreamToAsync(
        Uri url, string part, long size, bool judgeSpeed, Action<long>? progress, CancellationToken token, long? offset = null)
    {
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > size)
        {
            File.Delete(part);
            have = 0;
        }

        if (have == size)
        {
            progress?.Invoke(have);
            return true;
        }

        // Before the request: a retry at 90% should not read 0% for as long as the connection takes.
        if (have > 0) progress?.Invoke(have);

        using var watch = new TransferWatch(this, judgeSpeed, token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (offset is { } start)
                request.Headers.Range = new RangeHeaderValue(start + have, start + size - 1);
            else if (have > 0)
                request.Headers.Range = new RangeHeaderValue(have, null);
            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, watch.Token).ConfigureAwait(false);

            bool resumed;
            if (offset is { } from)
            {
                response.EnsureSuccessStatusCode();
                // Anything but the range asked for would be the wrong bytes, or the whole package.
                if (response.StatusCode != HttpStatusCode.PartialContent ||
                    response.Content.Headers.ContentRange?.From != from + have)
                    throw new InvalidDataException($"{url}: the server did not send the range asked for");
                resumed = have > 0;
            }
            else
            {
                // A server that ignores the range sends the whole file again, from the first byte.
                resumed = have > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                if (!resumed) have = 0;
                response.EnsureSuccessStatusCode();
            }

            await using var input = await response.Content.ReadAsStreamAsync(watch.Token).ConfigureAwait(false);
            await using var output = new FileStream(
                part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);

            var buffer = new byte[1 << 16];
            long reported = 0;
            progress?.Invoke(have);
            while (true)
            {
                var read = await input.ReadAsync(buffer, watch.Token).ConfigureAwait(false);
                if (read == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, read), watch.Token).ConfigureAwait(false);
                have += read;
                watch.Received(read);
                if (have > size)
                    throw new InvalidDataException($"{url}: more bytes than the list says");
                if (have - reported >= 1 << 20)
                {
                    reported = have;
                    progress?.Invoke(have);
                }
            }

            progress?.Invoke(have);
            if (have != size)
                throw new HttpIOException(HttpRequestError.ResponseEnded, $"{url}: {have} of {size} bytes arrived");
            return resumed;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && watch.Verdict is { } verdict)
        {
            throw verdict;
        }
    }

    /// <summary>
    /// Watches one transfer: cancels it when it has been under <see cref="SlowBytesPerSecond"/> for
    /// <see cref="SlowWindow"/> (if asked to judge speed), or has had nothing for <see cref="StallTimeout"/>.
    /// </summary>
    private sealed class TransferWatch : IDisposable
    {
        private readonly Downloader _owner;
        private readonly bool _judgeSpeed;
        private readonly CancellationTokenSource _cancel;
        private readonly System.Threading.Timer _timer;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Queue<(TimeSpan At, long Bytes)> _samples = new();
        private readonly object _sync = new();
        private long _bytes;
        private long _lastBytes;
        private TimeSpan _lastProgress;

        internal TransferWatch(Downloader owner, bool judgeSpeed, CancellationToken token)
        {
            _owner = owner;
            _judgeSpeed = judgeSpeed;
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            _samples.Enqueue((TimeSpan.Zero, 0));
            var shortest = Math.Min(owner.SlowWindow.Ticks, owner.StallTimeout.Ticks);
            var tick = TimeSpan.FromTicks(Math.Clamp(shortest / 20, TimeSpan.TicksPerMillisecond * 10, TimeSpan.TicksPerSecond));
            _timer = new System.Threading.Timer(_ => Check(), null, tick, tick);
        }

        internal CancellationToken Token => _cancel.Token;

        /// <summary>Why the transfer was stopped, when it was this that stopped it.</summary>
        internal Exception? Verdict { get; private set; }

        internal void Received(int bytes) => Interlocked.Add(ref _bytes, bytes);

        private void Check()
        {
            // A tick can outlast the next one's start on a busy machine.
            if (!Monitor.TryEnter(_sync)) return;
            try
            {
                if (Verdict is not null) return;
                var now = _clock.Elapsed;
                var bytes = Interlocked.Read(ref _bytes);

                if (bytes != _lastBytes)
                {
                    _lastBytes = bytes;
                    _lastProgress = now;
                }
                else if (now - _lastProgress >= _owner.StallTimeout)
                {
                    Stop(new HttpIOException(HttpRequestError.ResponseEnded,
                        $"nothing arrived for {_owner.StallTimeout.TotalSeconds:F0}s"));
                    return;
                }

                _samples.Enqueue((now, bytes));
                while (_samples.Count > 1 && now - _samples.ElementAt(1).At >= _owner.SlowWindow)
                    _samples.Dequeue();

                var (from, fromBytes) = _samples.Peek();
                if (_judgeSpeed && now >= _owner.SlowWindow && now - from >= _owner.SlowWindow)
                {
                    var rate = (bytes - fromBytes) / (now - from).TotalSeconds;
                    if (rate < _owner.SlowBytesPerSecond)
                        Stop(new SlowSourceException(rate));
                }
            }
            finally
            {
                Monitor.Exit(_sync);
            }
        }

        private void Stop(Exception verdict)
        {
            Verdict = verdict;
            try
            {
                _cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            _timer.Dispose();
            _cancel.Dispose();
        }
    }

    private sealed class SlowSourceException(double bytesPerSecond)
        : Exception($"{bytesPerSecond / 1024:F0} KB/s")
    {
        internal double BytesPerSecond { get; } = bytesPerSecond;
    }

    internal static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
