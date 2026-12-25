using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OverTranslate.Services.Providers;

// This file is also compiled by tools/OpenAiPresets. The public format never
// deserializes into an appsettings object or accepts a credential.
internal sealed record OpenAiPreset(
    string Id, int Revision, string Name, string Provider, string Documentation,
    string Endpoint, bool RequiresKey, int? TimeoutSeconds, string? Model,
    JsonElement Parameters, bool Batch, string Template, string Digest)
{
    internal const int MaxBytes = 1024 * 1024;
    internal const int MaxProfiles = 100;
    internal static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 8 };

    internal static IReadOnlyList<OpenAiPreset> Parse(ReadOnlyMemory<byte> json)
    {
        Require(json.Length <= MaxBytes, "size");
        using var doc = JsonDocument.Parse(json, JsonOptions);
        var root = doc.RootElement;
        Fields(root, "schemaVersion", "profiles");
        Require(Integer(root, "schemaVersion", 1, 1) == 1, "schemaVersion");
        var entries = Get(root, "profiles");
        Require(entries.ValueKind == JsonValueKind.Array && entries.GetArrayLength() <= MaxProfiles, "profiles");
        var list = new List<OpenAiPreset>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in entries.EnumerateArray())
        {
            var preset = Read(item);
            Require(ids.Add(preset.Id), "duplicate id");
            list.Add(preset);
        }
        return list;
    }

    internal static OpenAiPreset Read(JsonElement item, string? fileId = null)
    {
        Fields(item, "id", "revision", "name", "provider", "documentation", "connection",
            "model", "parameters", "mode", "prompt");
        Require(fileId == null || !item.TryGetProperty("id", out _), "id comes from filename");
        string id = fileId ?? Text(item, "id", 80);
        Require(id.Length <= 80 && Regex.IsMatch(id, @"\A[a-z0-9]+(?:[.-][a-z0-9]+)*\z",
            RegexOptions.NonBacktracking), "id");
        int revision = Integer(item, "revision", 1, int.MaxValue);
        var name = Text(item, "name", 40);
        var provider = Text(item, "provider", 80);
        var docs = Text(item, "documentation", 1024);
        Require(IsPublicUrl(docs), "documentation");
        var model = OptionalText(item, "model", 256);

        var connection = Get(item, "connection");
        if (connection.ValueKind != JsonValueKind.Undefined)
            Fields(connection, "endpoint", "auth", "timeoutSeconds");
        var endpoint = OptionalText(connection, "endpoint", 1024);
        if (endpoint != null) Require(IsPublicUrl(endpoint), "endpoint");
        var auth = OptionalText(connection, "auth", 8) ?? "none";
        Require(auth == "none" || auth == "user" && endpoint != null, "auth");
        int? timeout = Get(connection, "timeoutSeconds").ValueKind == JsonValueKind.Undefined
            ? null : Integer(connection, "timeoutSeconds", 10, 300);

        var parameters = Get(item, "parameters");
        if (parameters.ValueKind != JsonValueKind.Undefined)
        {
            Fields(parameters, "temperature", "topP", "seed", "thinkingOff");
            Number(parameters, "temperature", 2);
            Number(parameters, "topP", 1);
            if (Get(parameters, "seed").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                Integer(parameters, "seed", 0, int.MaxValue);
            Require(Get(parameters, "thinkingOff").ValueKind is JsonValueKind.True or JsonValueKind.False
                or JsonValueKind.Undefined, "thinkingOff");
        }

        var mode = OptionalText(item, "mode", 10);
        Require(mode is null or "segment" or "batch", "mode");
        var prompt = Get(item, "prompt");
        var template = "";
        if (prompt.ValueKind != JsonValueKind.Undefined)
        {
            Fields(prompt, "kind", "text");
            var kind = OptionalText(prompt, "kind", 12) ?? "default";
            if (kind == "custom")
            {
                template = Text(prompt, "text", 16384, multiline: true).ReplaceLineEndings("\n");
                Require(Encoding.UTF8.GetByteCount(template) <= 16384 && template.Count(c => c == '\n') < 200, "text");
            }
            else Require(kind == "default" && !prompt.TryGetProperty("text", out _), "prompt");
        }

        return new(id, revision, name, provider, docs, endpoint ?? "", auth == "user", timeout, model,
            parameters.ValueKind == JsonValueKind.Undefined ? default : parameters.Clone(), mode == "batch", template, Fingerprint(item));
    }

    internal static bool IsPublicUrl(string url)
    {
        if (url.Any(c => c is < '!' or > '~' or '\\' or '?' or '#' or '@') ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0 ||
            !uri.IsWellFormedOriginalString()) return false;
        var host = uri.IdnHost;
        return host.Contains('.') && !host.EndsWith('.') &&
            !new[] { ".localhost", ".local", ".internal", ".lan", ".home.arpa" }
                .Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    internal static JsonElement Get(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? OptionalText(JsonElement obj, string key, int max) =>
        Get(obj, key).ValueKind == JsonValueKind.Undefined ? null : Text(obj, key, max);

    private static string Text(JsonElement obj, string key, int max, bool multiline = false)
    {
        var value = Get(obj, key);
        Require(value.ValueKind == JsonValueKind.String, key);
        var text = value.GetString()!;
        Require(!string.IsNullOrWhiteSpace(text) && text.Length <= max && (multiline || text.Trim() == text) &&
            !text.Any(c => c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069' ||
                char.IsControl(c) && !(multiline && c is '\n' or '\r' or '\t')), key);
        Require(!Regex.IsMatch(text, @"(?i)(\bsk-[a-z0-9_-]{16,}|\bBearer\s+[a-z0-9._-]{8,}|-----BEGIN .*PRIVATE KEY-----)",
            RegexOptions.NonBacktracking), "credential");
        return text;
    }

    private static void Number(JsonElement obj, string key, int max)
    {
        var value = Get(obj, key);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return;
        Require(value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && n >= 0 && n <= max, key);
    }

    private static int Integer(JsonElement obj, string key, int min, int max)
    {
        var value = Get(obj, key);
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= min && number <= max)
            return number;
        throw new InvalidDataException(key);
    }

    private static void Fields(JsonElement obj, params string[] allowed)
    {
        Require(obj.ValueKind == JsonValueKind.Object, "object");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in obj.EnumerateObject())
            Require(allowed.Contains(field.Name) && seen.Add(field.Name), "unknown or duplicate property");
    }

    private static void Require(bool condition, string field)
    {
        if (!condition) throw new InvalidDataException($"Invalid preset field: {field}");
    }

    // Whitespace and property order in a contribution do not constitute a new revision.
    private static string Fingerprint(JsonElement item)
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output)) WriteSorted(writer, item, skipId: true);
        return Convert.ToHexString(SHA256.HashData(output.ToArray()));
    }

    internal static void WriteSorted(Utf8JsonWriter writer, JsonElement value, bool skipId = false)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            value.WriteTo(writer);
            return;
        }
        writer.WriteStartObject();
        foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (skipId && property.Name == "id") continue;
            writer.WritePropertyName(property.Name);
            WriteSorted(writer, property.Value);
        }
        writer.WriteEndObject();
    }
}
