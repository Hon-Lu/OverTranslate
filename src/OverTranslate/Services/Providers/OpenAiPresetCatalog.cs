using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace OverTranslate.Services.Providers;

internal sealed record OpenAiCatalogResult(IReadOnlyList<OpenAiPreset> Profiles, DateTimeOffset? OfflineSince);

internal sealed class OpenAiPresetCatalog(HttpClient http, string cachePath)
{
    internal const string Url = "https://hon-lu.github.io/OverTranslate/presets/openai/catalog.v1.json";
    internal static readonly OpenAiPresetCatalog Default = new(OpenAiPublicHttp.Create(),
        Path.Combine(AppDataPaths.Root, "openai-presets.v1.cache"));

    private sealed record Cache(DateTimeOffset Checked, string? ETag, byte[] Data);

    internal async Task<OpenAiCatalogResult> LoadAsync(CancellationToken cancellationToken)
    {
        var (cache, previous) = await ReadCache(cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Url);
            if (EntityTagHeaderValue.TryParse(cache?.ETag, out var tag)) request.Headers.IfNoneMatch.Add(tag);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            Cache next;
            IReadOnlyList<OpenAiPreset> profiles;
            if (response.StatusCode == HttpStatusCode.NotModified && cache != null && previous != null)
            {
                next = cache with { Checked = DateTimeOffset.UtcNow };
                profiles = previous;
            }
            else
            {
                if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException();
                if (response.Content.Headers.ContentLength > OpenAiPreset.MaxBytes) throw new InvalidDataException();
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var bytes = await ReadBounded(stream, OpenAiPreset.MaxBytes, timeout.Token).ConfigureAwait(false);
                profiles = OpenAiPreset.Parse(bytes);
                foreach (var profile in profiles)
                {
                    var prior = previous?.FirstOrDefault(p => p.Id == profile.Id);
                    if (prior != null && (profile.Revision < prior.Revision ||
                        profile.Revision == prior.Revision && profile.Digest != prior.Digest ||
                        Host(prior) != Host(profile))) throw new InvalidDataException("Conflicting preset revision");
                }
                next = new(DateTimeOffset.UtcNow, response.Headers.ETag?.ToString(), bytes);
            }
            cancellationToken.ThrowIfCancellationRequested();
            await SaveCache(next, cancellationToken).ConfigureAwait(false);
            return new(profiles, null);
        }
        catch (Exception ex) when (Recoverable(ex) || ex is HttpRequestException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cache == null || previous == null) throw new InvalidDataException("Catalog unavailable");
            return new(previous, cache.Checked);
        }
    }

    private static string Host(OpenAiPreset preset) =>
        preset.Endpoint.Length == 0 ? "" : new Uri(preset.Endpoint).IdnHost;

    private static bool Recoverable(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or FormatException or ArgumentException or InvalidOperationException;

    private async Task<(Cache?, IReadOnlyList<OpenAiPreset>?)> ReadCache(CancellationToken token)
    {
        if (!File.Exists(cachePath)) return (null, null);
        try
        {
            await using var stream = File.OpenRead(cachePath);
            var bytes = await ReadBounded(stream, 2 * OpenAiPreset.MaxBytes, token).ConfigureAwait(false);
            if (JsonSerializer.Deserialize<Cache>(bytes) is { Data: not null } cache)
                return (cache, OpenAiPreset.Parse(cache.Data));
        }
        catch (Exception ex) when (Recoverable(ex)) { }
        return (null, null);
    }

    private async Task SaveCache(Cache cache, CancellationToken token)
    {
        var temp = cachePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(cache), token).ConfigureAwait(false);
            File.Move(temp, cachePath, overwrite: true);
        }
        catch (Exception ex) when (Recoverable(ex)) { } // A valid online result is still usable.
    }

    private static async Task<byte[]> ReadBounded(Stream stream, int max, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > max) throw new InvalidDataException("Catalog is too large");
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }
}
