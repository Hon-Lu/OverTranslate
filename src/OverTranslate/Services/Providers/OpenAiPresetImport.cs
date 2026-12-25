using System.Text.Json;
using OverTranslate.Models;

namespace OverTranslate.Services.Providers;

internal enum OpenAiImportKind { Add, UseExisting, SaveCopy, Conflict, Full }

internal sealed record OpenAiPresetImport(OpenAiImportKind Kind, OpenAiModelProfile Preview,
    OpenAiModelProfile? Previous, IReadOnlyList<string> Differences)
{
    internal static OpenAiPresetImport Prepare(OpenAiPreset item, OpenAiSettings library)
    {
        var preview = Materialize(item);
        var matches = library.Profiles.Where(p => p.Source?.Id == item.Id)
            .OrderByDescending(p => p.Source!.Revision).ToList();
        var previous = matches.FirstOrDefault();
        if (matches.Any(p => p.Source!.Revision > item.Revision ||
            p.Source.Revision == item.Revision && p.Source.Digest != item.Digest))
            return new(OpenAiImportKind.Conflict, preview, previous, []);

        foreach (var profile in matches)
        {
            if (profile.Source?.Revision == item.Revision && !profile.KeyUnavailable &&
                (!item.RequiresKey || profile.ApiKey.Length > 0) && !Changes(profile, preview).Any())
                return new(OpenAiImportKind.UseExisting, preview, profile, []);
        }

        preview.Name = library.UniqueName(preview.Name);
        var kind = library.Profiles.Count >= OpenAiSettings.MaxProfiles ? OpenAiImportKind.Full :
            previous == null ? OpenAiImportKind.Add : OpenAiImportKind.SaveCopy;
        return new(kind, preview, previous, previous == null ? [] : Changes(previous, preview).ToList());
    }

    internal OpenAiSettings? Apply(OpenAiSettings library, string key)
    {
        var next = library.Snapshot();
        if (Kind == OpenAiImportKind.UseExisting && Previous != null && next.Profiles.Contains(Previous))
        {
            next.SelectedProfileId = Previous.Id;
            return next;
        }
        if (Kind is not (OpenAiImportKind.Add or OpenAiImportKind.SaveCopy) ||
            next.Profiles.Count >= OpenAiSettings.MaxProfiles) return null;
        var copy = Preview.Copy();
        copy.Id = OpenAiSettings.NewId();
        if (copy.Source!.RequiresKey)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl)) return null;
            copy.ApiKey = key.Trim();
        }
        next.Profiles.Add(copy);
        next.SelectedProfileId = copy.Id;
        return next;
    }

    private static OpenAiModelProfile Materialize(OpenAiPreset item)
    {
        var profile = OpenAiCompatibleProvider.BuiltInProfile();
        profile.Name = item.Name;
        profile.Model = item.Model ?? profile.Model;
        profile.BaseUrl = item.Endpoint;
        profile.TimeoutSeconds = item.TimeoutSeconds;
        profile.Source = new(item.Id, item.Revision, item.Digest, item.RequiresKey,
            Provider: item.Provider, ProviderHost: item.Endpoint.Length == 0 ? null : new Uri(item.Endpoint).IdnHost);
        profile.Template = item.Template;
        profile.Batch = item.Batch;

        var temperature = OpenAiPreset.Get(item.Parameters, "temperature");
        var topP = OpenAiPreset.Get(item.Parameters, "topP");
        var seed = OpenAiPreset.Get(item.Parameters, "seed");
        if (temperature.ValueKind == JsonValueKind.Null) profile.TemperatureEnabled = false;
        else if (temperature.ValueKind == JsonValueKind.Number) profile.Temperature = temperature.GetDouble();
        if (topP.ValueKind == JsonValueKind.Null) profile.TopPEnabled = false;
        else if (topP.ValueKind == JsonValueKind.Number) profile.TopP = topP.GetDouble();
        if (seed.ValueKind == JsonValueKind.Null) profile.SeedEnabled = false;
        else if (seed.ValueKind == JsonValueKind.Number) profile.Seed = seed.GetInt32();
        profile.ThinkingOff = OpenAiPreset.Get(item.Parameters, "thinkingOff").ValueKind == JsonValueKind.True;
        return profile;
    }

    private static IEnumerable<string> Changes(OpenAiModelProfile a, OpenAiModelProfile b)
    {
        // Local display names and personal keys are never taken from another copy.
        if (a.Source?.CustomConnection == true || a.BaseUrl != b.BaseUrl) yield return "S.Settings.ApiBaseUrl";
        if (a.Source?.RequiresKey != b.Source?.RequiresKey || a.KeyUnavailable ||
            (a.ApiKey.Length > 0) != b.Source!.RequiresKey) yield return "S.Common.ApiKey";
        if (a.TimeoutSeconds != b.TimeoutSeconds) yield return "S.Settings.OpenAiTimeout";
        if (a.Model != b.Model) yield return "S.Settings.ModelName";
        if (a.Batch != b.Batch) yield return "S.Settings.OpenAiMode";
        if (a.ThinkingOff != b.ThinkingOff) yield return "S.Settings.ThinkingOff";
        if (a.TemperatureEnabled != b.TemperatureEnabled || a.TemperatureEnabled && a.Temperature != b.Temperature)
            yield return "S.Settings.Temperature";
        if (a.TopPEnabled != b.TopPEnabled || a.TopPEnabled && a.TopP != b.TopP) yield return "S.Settings.TopP";
        if (a.SeedEnabled != b.SeedEnabled || a.SeedEnabled && a.Seed != b.Seed) yield return "S.Settings.Seed";
        if (a.Template != b.Template) yield return "S.Settings.PromptTemplate";
    }
}
