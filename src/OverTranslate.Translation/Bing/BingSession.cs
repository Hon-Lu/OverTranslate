using System.Globalization;
using System.Text.RegularExpressions;

namespace OverTranslate.Translation.Bing;

/// <summary>The credentials bing.com's translator page hands its own requests.</summary>
internal sealed record BingCredentials(string Key, string Token, string Ig, string Iid, DateTimeOffset Expires);

/// <summary>
/// Fetches <see cref="BingCredentials"/> from the translator page and keeps them until they lapse or
/// are refused. Shared by <see cref="BingTranslator"/> and speech, which ask for the same ones.
/// </summary>
/// <remarks>
/// A key and a token the page embeds for its own requests, valid for an hour. Fetched once and
/// shared by every request until they expire or <see cref="Invalidate"/> is called.
/// </remarks>
internal sealed class BingSession(
    HttpClient http, string engineName, TimeProvider? clock = null, Action? beforeRefresh = null)
{
    public const string Host = "https://www.bing.com";

    private static readonly Regex AbusePrevention = new(
        @"params_AbusePreventionHelper\s*=\s*\[\s*(\d+)\s*,\s*""([^""]+)""\s*,\s*(\d+)\s*\]",
        RegexOptions.Compiled);
    private static readonly Regex ImpressionGuid = new(@"IG:""([0-9A-Fa-f]+)""", RegexOptions.Compiled);
    private static readonly Regex InstanceId = new(@"data-iid=""(translator\.\d+)""", RegexOptions.Compiled);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private BingCredentials? _credentials;

    /// <summary>Forgets the credentials, so the next request fetches the page again.</summary>
    public void Invalidate() => Volatile.Write(ref _credentials, null);

    public bool IsCurrent(BingCredentials used) => ReferenceEquals(Volatile.Read(ref _credentials), used);

    // A late failure must not discard a newer page, even one with the same fields.
    public bool TryInvalidate(BingCredentials used) =>
        ReferenceEquals(Interlocked.CompareExchange(ref _credentials, null, used), used);

    public async Task<BingCredentials> GetAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _credentials) is { } cached && cached.Expires > _clock.GetUtcNow()) return cached;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Every request that found them missing queued here; the first one through fetched them.
            if (Volatile.Read(ref _credentials) is { } fresh && fresh.Expires > _clock.GetUtcNow()) return fresh;

            // Check here so even callers queued before a refusal observe a deferred refresh.
            beforeRefresh?.Invoke();

            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Host}/translator");
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new TranslationEngineException(engineName, $"HTTP {(int)response.StatusCode}", response.StatusCode);
            var page = await response.Content.ReadAsStringAsync(cancellationToken);

            var abuse = AbusePrevention.Match(page);
            if (!abuse.Success)
                throw new TranslationEngineException(engineName, "translator page has no credentials");

            var lifetime = long.TryParse(abuse.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
                ? TimeSpan.FromMilliseconds(ms)
                : TimeSpan.FromMinutes(10);

            var ig = ImpressionGuid.Match(page);
            var iid = InstanceId.Match(page);

            var credentials = new BingCredentials(
                abuse.Groups[1].Value,
                abuse.Groups[2].Value,
                ig.Success ? ig.Groups[1].Value : Guid.NewGuid().ToString("N").ToUpperInvariant(),
                iid.Success ? iid.Groups[1].Value : "translator.5024",

                // Renewed a little early, so a request is never sent with a token about to lapse.
                _clock.GetUtcNow() + lifetime - TimeSpan.FromMinutes(Math.Min(5, lifetime.TotalMinutes / 2)));

            Volatile.Write(ref _credentials, credentials);
            return credentials;
        }
        finally
        {
            _gate.Release();
        }
    }
}
