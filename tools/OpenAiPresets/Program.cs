using System.Text.Json;
using OverTranslate.Services.Providers;
using OverTranslate.Tools;

if (args.Length is < 1 or > 3)
{
    Console.Error.WriteLine("Usage: OpenAiPresets <source-dir> [output-file] [base-dir]");
    return 1;
}

try
{
    var builder = new PresetCatalogBuilder();
    foreach (var path in Directory.EnumerateFiles(args[0]))
    {
        var fileName = Path.GetFileName(path);
        if (fileName == "README.md") continue;
        if (Path.GetExtension(path) != ".json") throw new InvalidDataException("Expected a .json preset");
        Console.WriteLine($"Checking {fileName}");
        using var doc = Read(path);
        var previousPath = args.Length == 3 ? Path.Combine(args[2], fileName) : null;
        using var previous = File.Exists(previousPath) ? Read(previousPath) : null;
        builder.Add(fileName, doc.RootElement, previousPath != null, previous?.RootElement);
    }

    var bytes = builder.Build();
    Console.WriteLine($"Validated {builder.Count} OpenAI presets ({bytes.Length} bytes).");
    if (args.Length >= 2)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1]))!);
        File.WriteAllBytes(args[1], bytes);
    }
    return 0;
}
catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or InvalidOperationException)
{
    Console.Error.WriteLine(ex is InvalidDataException ? ex.Message : "Cannot read preset. Check file encoding and JSON syntax.");
    return 1;
}

static JsonDocument Read(string path)
{
    var info = new FileInfo(path);
    if (info.LinkTarget != null || info.Length > OpenAiPreset.MaxBytes)
        throw new InvalidDataException("Expected a regular preset file under 1 MiB");
    return JsonDocument.Parse(File.ReadAllBytes(path), OpenAiPreset.JsonOptions);
}
