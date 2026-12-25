using System.Text.Encodings.Web;
using System.Text.Json;
using OverTranslate.Services.Providers;

namespace OverTranslate.Tools;

internal sealed class PresetCatalogBuilder
{
    private readonly List<(string FileName, int? Order, byte[] Json)> _entries = [];
    private int _bytes;

    internal int Count => _entries.Count;

    // A null previous file means a new contribution only when comparing against a base directory.
    internal void Add(string fileName, JsonElement source, bool checkRevision = false, JsonElement? previous = null)
    {
        var entry = Read(fileName, source);
        var preset = entry.Preset;
        if (previous is { } old)
        {
            var before = Read(fileName, old).Preset;
            if (preset.Digest != before.Digest && preset.Revision <= before.Revision)
                throw new InvalidDataException($"{preset.Id}: increase revision");
            if (Host(preset) != Host(before)) throw new InvalidDataException($"{preset.Id}: new host requires a new id");
        }
        else if (checkRevision && preset.Revision != 1)
            throw new InvalidDataException($"{preset.Id}: start at revision 1");

        if (Count >= OpenAiPreset.MaxProfiles || _bytes + entry.Json.Length > OpenAiPreset.MaxBytes)
            throw new InvalidDataException("Catalog is too large");
        _bytes += entry.Json.Length;
        _entries.Add((fileName, entry.Order, entry.Json));
    }

    private static string Host(OpenAiPreset p) => p.Endpoint.Length == 0 ? "" : new Uri(p.Endpoint).IdnHost;

    // Only the repository knows the display order. Validate and fingerprint the same
    // object that OT will receive, so rearranging rows cannot invalidate a saved copy.
    private static (OpenAiPreset Preset, int? Order, byte[] Json) Read(string fileName, JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{fileName}: expected an object");
        int? order = null;
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteString("id", Path.GetFileNameWithoutExtension(fileName));
            foreach (var property in source.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (property.NameEquals("id")) throw new InvalidDataException($"{fileName}: id comes from filename");
                if (property.NameEquals("order"))
                {
                    if (order.HasValue || property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out var number) || number < 0)
                        throw new InvalidDataException($"{fileName}: expected a single non-negative integer for order");
                    order = number;
                    continue;
                }
                writer.WritePropertyName(property.Name);
                OpenAiPreset.WriteSorted(writer, property.Value);
            }
            writer.WriteEndObject();
        }
        var bytes = output.ToArray();
        using var doc = JsonDocument.Parse(bytes, OpenAiPreset.JsonOptions);
        return (OpenAiPreset.Read(doc.RootElement), order, bytes);
    }

    internal byte[] Build()
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteStartArray("profiles");
            foreach (var entry in _entries.OrderBy(e => e.Order is null).ThenBy(e => e.Order)
                         .ThenBy(e => e.FileName, StringComparer.Ordinal))
                writer.WriteRawValue(entry.Json);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        var bytes = output.ToArray();
        OpenAiPreset.Parse(bytes);
        return bytes;
    }
}
