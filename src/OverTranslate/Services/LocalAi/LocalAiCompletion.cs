using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OverTranslate.Translation.OpenAi;

namespace OverTranslate.Services.LocalAi;

/// <summary>One prompt to a running <c>llama-server</c>, through <c>/completion</c>.</summary>
internal static class LocalAiCompletion
{
    /// <param name="prompt">The whole prompt, the model's markers around the message.</param>
    /// <param name="maxTokens">The longest answer to allow.</param>
    /// <param name="timeout">
    /// How long the model may take. On running out the connection is dropped, which is what stops a
    /// model generating: the server has no other way of being told.
    /// </param>
    /// <exception cref="OpenAiChatException">It refused, ran out of time, or answered something unreadable.</exception>
    internal static async Task<string> SendAsync(
        HttpClient http, ILocalAiServerProcess server, string prompt, int maxTokens, TimeSpan timeout, CancellationToken token,
        double? temperature = null, double? topP = null, int? seed = null)
    {
        var payload = new Dictionary<string, object>
        {
            ["prompt"] = prompt,
            ["n_predict"] = maxTokens,
            ["cache_prompt"] = true,
            ["stream"] = false,
        };
        return await PostAsync(http, server, "completion", payload, timeout, token, temperature, topP, seed, ReadContent)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// <paramref name="message"/> as the one user turn of a chat, put into the model's own chat
    /// template by the server: for a model whose markers are not written in
    /// <see cref="LocalAiPromptFormat"/>. Thinking is turned off when such a server is started
    /// (<see cref="LocalAiLaunch.Chat"/>).
    /// </summary>
    /// <exception cref="OpenAiChatException">It refused, ran out of time, or answered something unreadable.</exception>
    internal static async Task<string> SendChatAsync(
        HttpClient http, ILocalAiServerProcess server, string message, int maxTokens, TimeSpan timeout, CancellationToken token,
        double? temperature = null, double? topP = null, int? seed = null)
    {
        var payload = new Dictionary<string, object>
        {
            ["messages"] = new[] { new Dictionary<string, string> { ["role"] = "user", ["content"] = message } },
            ["max_tokens"] = maxTokens,
            ["cache_prompt"] = true,
            ["stream"] = false,
        };
        return await PostAsync(http, server, "v1/chat/completions", payload, timeout, token, temperature, topP, seed, ReadChatContent)
            .ConfigureAwait(false);
    }

    private static async Task<string> PostAsync(
        HttpClient http, ILocalAiServerProcess server, string path, Dictionary<string, object> payload, TimeSpan timeout,
        CancellationToken token, double? temperature, double? topP, int? seed, Func<string, string> read)
    {
        if (temperature is { } t) payload["temperature"] = t;
        if (topP is { } p) payload["top_p"] = p;
        if (seed is { } s) payload["seed"] = s;

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server.BaseAddress, path))
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.ApiKey);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try
        {
            using var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new OpenAiChatException(OpenAiChatFailure.Rejected, response.StatusCode, OpenAiChatTranslator.ReadError(body));

            return read(body);
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new OpenAiChatException(OpenAiChatFailure.TimedOut, inner: ex);
        }
    }

    private static string ReadChatContent(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new OpenAiChatException(OpenAiChatFailure.Unparsable, inner: ex);
        }
    }

    private static string ReadContent(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.GetProperty("content").GetString() ?? "";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new OpenAiChatException(OpenAiChatFailure.Unparsable, inner: ex);
        }
    }
}
