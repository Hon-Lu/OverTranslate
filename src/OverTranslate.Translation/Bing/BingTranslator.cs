using System.Net;
using System.Text.Json;

namespace OverTranslate.Translation.Bing;

/// <summary>
/// 「Bing 翻譯」: the translator on bing.com, one text per request.
/// </summary>
/// <remarks>
/// <para>The one engine here that cannot take a list, and not for want of trying
/// (<c>.ai/translation-service-analysis/bing.md</c>): repeated fields translate only the first,
/// and texts joined with line breaks, blank lines or numbered markers come back merged and
/// renumbered — Bing now translates with a language model, and a model that reads eight lines as
/// one passage answers with five. Most of the time the count happens to match, which is worse than
/// failing: the texts would be misplaced without anything noticing. So each text is its own request,
/// sent side by side, and this is the engine the application's fallback exists for.</para>
///
/// <para>The same model means the same text can come back worded differently on another request —
/// two of six test sentences did over five tries. Nothing here can change that.</para>
///
/// <para>Credentials come from the translator page itself (<see cref="BingSession"/>). Besides HTTP
/// failures, Bing can report a refusal inside a 200, e.g. <c>{"statusCode":400}</c>.</para>
/// </remarks>
public sealed class BingTranslator : BatchTranslator
{
    private const string Host = BingSession.Host;

    private static readonly TimeSpan RefreshCooldown = TimeSpan.FromSeconds(5);
    private readonly BingSession _session;
    private readonly TimeProvider _clock;
    private readonly object _refusalLock = new();
    private bool _awaitingRecovery;
    private long? _cooldownStarted;
    private int _sequence;

    public BingTranslator(HttpClient http) : this(http, TimeProvider.System) { }

    internal BingTranslator(HttpClient http, TimeProvider clock) : base(http)
    {
        _clock = clock;
        _session = new(http, "Bing", clock, CheckRefresh);
    }

    public override string Name => "Bing";

    protected override int MaxItemsPerRequest => 1;

    /// <remarks>Measured: 1,000 passes, 1,001 is refused, with or without <c>isVertical</c>.</remarks>
    protected override int MaxCharactersPerRequest => 1000;

    protected override async Task<IReadOnlyList<TextTranslation?>> SendAsync(
        IReadOnlyList<string> pieces, string targetLanguage, string? sourceLanguage,
        CancellationToken cancellationToken)
    {
        var credentials = await _session.GetAsync(cancellationToken);
        var sequence = Interlocked.Increment(ref _sequence);

        var endpoint = new Uri($"{Host}/ttranslatev3?isVertical=1&IG={credentials.Ig}&IID={credentials.Iid}.{sequence}");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["fromLang"] = sourceLanguage is null ? "auto-detect" : LanguageCodes.ToMicrosoft(sourceLanguage),
                ["to"]       = LanguageCodes.ToMicrosoft(targetLanguage),
                ["text"]     = pieces[0],
                ["token"]    = credentials.Token,
                ["key"]      = credentials.Key,
            }),
        };

        using var response = await Http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Only handle a 401 on the original POST. A redirect can change the method or destination.
            var sent = response.RequestMessage ?? request;
            var message = $"HTTP {(int)response.StatusCode}";
            if (response.StatusCode == HttpStatusCode.Unauthorized &&
                sent.Method == HttpMethod.Post && sent.RequestUri == endpoint &&
                RecordUnauthorized(credentials))
                message += $" (retry in {RefreshCooldown.TotalSeconds}s)";

            throw new TranslationEngineException(Name, message, response.StatusCode);
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = document.RootElement;

        if (root.ValueKind == JsonValueKind.Object)
        {
            var status = root.TryGetProperty("statusCode", out var code) && code.TryGetInt32(out var value)
                ? (HttpStatusCode)value
                : (HttpStatusCode?)null;

            // A 400 refuses the text itself. For other JSON refusals, fetch a page on the next call.
            if (status != HttpStatusCode.BadRequest) _session.TryInvalidate(credentials);

            throw new TranslationEngineException(Name, $"refused ({(int?)status})", status);
        }

        var answer = root[0];
        var detected = answer.TryGetProperty("detectedLanguage", out var language) &&
                       language.TryGetProperty("language", out var code2) && code2.ValueKind == JsonValueKind.String
            ? LanguageCodes.FromMicrosoft(code2.GetString()!)
            : "";

        var text = RequireString(answer.GetProperty("translations")[0].GetProperty("text"));
        lock (_refusalLock)
        {
            if (_session.IsCurrent(credentials)) _awaitingRecovery = false;
        }

        return [new TextTranslation(text, detected)];
    }

    // Leave the retry to the caller. If a fresh page is refused too, avoid a new page
    // fetch for every block on the screen or every pause in typing.
    private bool RecordUnauthorized(BingCredentials credentials)
    {
        lock (_refusalLock)
        {
            if (!_session.TryInvalidate(credentials)) return false;
            _cooldownStarted = _awaitingRecovery ? _clock.GetTimestamp() : null;
            _awaitingRecovery = true;
            return _cooldownStarted.HasValue;
        }
    }

    private void CheckRefresh()
    {
        lock (_refusalLock)
        {
            if (_cooldownStarted is not { } start) return;
            var remaining = RefreshCooldown - _clock.GetElapsedTime(start);
            if (remaining > TimeSpan.Zero)
                throw new TranslationEngineException(Name, $"recent HTTP 401 (retry in {Math.Ceiling(remaining.TotalSeconds)}s)",
                    HttpStatusCode.Unauthorized);
            _cooldownStarted = null;
        }
    }
}
