using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Providers;
using OverTranslate.Tools;
using Xunit;

namespace OverTranslate.Tests;

public class OpenAiPresetTests
{
    private const string Minimal = """
        {"id":"example.test","revision":1,"name":"Test","provider":"Example",
         "documentation":"https://example.org/about"}
        """;

    private static string Item(string extra = "") =>
        extra.Length == 0 ? Minimal : Minimal[..^1] + "," + extra + "}";

    private static byte[] Catalog(params string[] items) =>
        Encoding.UTF8.GetBytes("""{"schemaVersion":1,"profiles":[""" + string.Join(",", items) + "]}");

    private static OpenAiPreset Read(string extra = "") =>
        Assert.Single(OpenAiPreset.Parse(Catalog(Item(extra))));

    private static JsonElement Submission(string extra = "") =>
        JsonSerializer.Deserialize<JsonElement>(Item(extra).Replace("\"id\":\"example.test\",", ""));

    [Fact]
    public void PublishingWithoutSubmissionsStillProducesAValidEmptyCatalog()
    {
        var bytes = new PresetCatalogBuilder().Build();
        Assert.Empty(OpenAiPreset.Parse(bytes));
    }

    [Fact]
    public void BuildOrdersNumericallyThenByFileNameWithUnrankedLast()
    {
        var files = new (string Name, string Extra)[]
        {
            ("b.json", ""), ("m.json", "\"order\":10"), ("a.json", ""),
            ("z.json", "\"order\":2"), ("d.json", "\"order\":0"),
            ("g.json", "\"order\":2"), ("c.json", "\"order\":2147483647"),
        };
        static byte[] Build(IEnumerable<(string Name, string Extra)> input)
        {
            var builder = new PresetCatalogBuilder();
            foreach (var (file, extra) in input) builder.Add(file, Submission(extra));
            return builder.Build();
        }

        var bytes = Build(files);
        Assert.Equal(bytes, Build(files.Reverse()));
        Assert.Equal(["d", "g", "z", "m", "c", "a", "b"], OpenAiPreset.Parse(bytes).Select(p => p.Id));
        Assert.DoesNotContain("\"order\"", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void ReorderingDoesNotChangeThePresetRevisionOrTriggerAnotherImport()
    {
        var initial = new PresetCatalogBuilder();
        initial.Add("a.json", Submission());
        initial.Add("b.json", Submission("\"order\":2"));
        var before = OpenAiPreset.Parse(initial.Build());
        var library = new OpenAiSettings();
        library = OpenAiPresetImport.Prepare(before[0], library).Apply(library, "")!;

        var moved = new PresetCatalogBuilder();
        moved.Add("a.json", Submission("\"order\":1"), previous: Submission());
        moved.Add("b.json", Submission("\"order\":5"), previous: Submission("\"order\":2"));
        var after = OpenAiPreset.Parse(moved.Build());
        Assert.Equal(["a", "b"], after.Select(p => p.Id));
        Assert.Equal(before[0].Digest, after[1].Digest);
        Assert.Equal(before[1].Digest, after[0].Digest);
        Assert.Equal(OpenAiImportKind.UseExisting, OpenAiPresetImport.Prepare(after[1], library).Kind);

        var removed = new PresetCatalogBuilder();
        removed.Add("b.json", Submission(), previous: Submission("\"order\":5"));
        Assert.Equal(before[0].Digest, Assert.Single(OpenAiPreset.Parse(removed.Build())).Digest);
        Assert.Throws<InvalidDataException>(() => moved.Add("c.json",
            Submission("\"model\":\"new\",\"order\":1"), previous: Submission("\"order\":2")));
    }

    [Theory]
    [InlineData("\"order\":-1")]
    [InlineData("\"order\":2147483648")]
    [InlineData("\"order\":1.5")]
    [InlineData("\"order\":\"10\"")]
    [InlineData("\"order\":true")]
    [InlineData("\"order\":null")]
    [InlineData("\"order\":1,\"order\":2")]
    [InlineData("\"order\":1,\"id\":\"override\"")]
    [InlineData("\"parameters\":{\"order\":1}")]
    public void RejectsInvalidOrderingMetadata(string extra) =>
        Assert.Throws<InvalidDataException>(() => new PresetCatalogBuilder().Add("file.json", Submission(extra)));

    [Fact]
    public void OmittedOptionsUseFactoryValuesAndNeverInheritFromAnotherProfile()
    {
        var library = new OpenAiSettings
        {
            Profiles = [new() { Id = "private", Name = "Test", BaseUrl = "http://machine", ApiKey = "local-key",
                TimeoutSeconds = 300, Model = "other", Batch = true, Template = "private", ThinkingOff = true }],
            SelectedProfileId = "private",
        };
        var import = OpenAiPresetImport.Prepare(Read(), library);
        Assert.Equal("Test (2)", import.Preview.Name);
        Assert.Single(library.Profiles);
        var next = import.Apply(library, "ignored")!;
        var profile = next.SelectedProfile()!;
        Assert.Empty(profile.BaseUrl);
        Assert.Empty(profile.ApiKey);
        Assert.Empty(profile.Template);
        Assert.Null(profile.TimeoutSeconds);
        Assert.Equal(OpenAiCompatibleProvider.RecommendedModel, profile.Model);
        Assert.False(profile.Batch);
        Assert.False(profile.ThinkingOff);
        Assert.True(profile.TemperatureEnabled && profile.SeedEnabled && profile.TopPEnabled);
        Assert.Equal(0.7, profile.Temperature);
        Assert.Equal(0.6, profile.TopP);
        Assert.Equal(42, profile.Seed);
        Assert.Equal("private", library.SelectedProfileId);
        var options = OpenAiCompatibleProvider.FromSettings(new AppSettings { OpenAi = next });
        Assert.Equal(60, options.TimeoutSeconds);
        Assert.Equal("http://localhost:11434/v1/chat/completions",
            OpenAiCompatibleProvider.BuildEndpoint(options.BaseUrl).AbsoluteUri);
    }

    [Fact]
    public void PartialNestedValuesDistinguishZeroNullAndMissing()
    {
        var entry = Read("""
            "connection":{"timeoutSeconds":19},"parameters":{"temperature":null,"seed":0},
            "prompt":{"kind":"custom","text":"Context {context}\r\n\r\n{text}"}
            """);
        var preview = OpenAiPresetImport.Prepare(entry, new()).Preview;
        Assert.False(preview.TemperatureEnabled);
        Assert.True(preview.SeedEnabled && preview.TopPEnabled);
        Assert.Equal(0, preview.Seed);
        Assert.Equal(0.6, preview.TopP);
        Assert.Equal("Context {context}\n\n{text}", preview.Template);
        Assert.Equal(19, preview.TimeoutSeconds);
    }

    [Fact]
    public async Task SwitchAcrossServersAndBack_WarmupAndBothTranslationModesUseExactlyOneProfile()
    {
        var server = new OpenAiFakeServer
        {
            Answer = text => text.Contains("<1>hello there") ? string.Join("\n", Regex.Matches(text, @"(?m)^<(\d+)>(.*?)</\1>")
                .Select(row => $"<{row.Groups[1].Value}>譯:{row.Groups[2].Value}</{row.Groups[1].Value}>")) : "早安",
        };
        using var http = new HttpClient(server);
        var settings = SettingsService.Parse("""
            {"OpenAiBaseUrl":"http://localhost:1234/v1","OpenAiApiKey":"private-a","OpenAiTimeoutSeconds":140,
             "OpenAi":{"Profiles":[{"Id":"a","Model":"local","Name":"A"}],"SelectedProfileId":"a"}}
            """);
        var provider = new OpenAiCompatibleProvider(http, () => OpenAiCompatibleProvider.FromSettings(settings));
        Task Send() => provider.TranslateAsync([new OcrTextBlock("Good morning", new Rect())], "EN", "ZH-HANT", "");
        await Send();
        var entry = Read("""
            "connection":{"endpoint":"https://example.org/v1/chat/completions","auth":"none"},
            "model":"hosted","parameters":{"temperature":0,"topP":null,"seed":null,"thinkingOff":true},"mode":"batch"
            """);
        settings.OpenAi = OpenAiPresetImport.Prepare(entry, settings.OpenAi).Apply(settings.OpenAi, "ignored")!;
        Assert.Equal(60, OpenAiCompatibleProvider.FromSettings(settings).TimeoutSeconds);
        await provider.WarmUpAsync("EN", "ZH-HANT");
        var (blocks, _) = await provider.TranslateAsync(
            [new OcrTextBlock("hello there", new Rect()), new OcrTextBlock("good night", new Rect())], "EN", "ZH-HANT", "");
        Assert.Equal(["譯:hello there", "譯:good night"], blocks.Select(b => b.TranslatedText));
        settings.OpenAi.SelectedProfileId = "a";
        Assert.Equal(140, OpenAiCompatibleProvider.FromSettings(settings).TimeoutSeconds);
        await Send();
        var requests = server.Requests.ToArray();
        Assert.Equal(4, requests.Length);
        foreach (var local in new[] { requests.First(), requests.Last() })
        {
            Assert.Equal("Bearer private-a", local.Authorization);
            Assert.Equal("http://localhost:1234/v1/chat/completions", local.Url);
        }
        foreach (var cloud in requests[1..3])
        {
            Assert.Equal("https://example.org/v1/chat/completions", cloud.Url);
            Assert.Null(cloud.Authorization);
            Assert.DoesNotContain("private-a", cloud.Body);
            Assert.Equal("hosted", cloud.Payload.GetProperty("model").GetString());
        }
        var body = requests[2].Payload;
        Assert.Equal(0, body.GetProperty("temperature").GetDouble());
        Assert.False(body.TryGetProperty("seed", out _));
        Assert.False(body.TryGetProperty("top_p", out _));
        Assert.Equal("none", body.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public void AllowReuseButNeverOverwriteOrDowngradeLocalCopies()
    {
        var preset = Read("\"connection\":{\"auth\":\"user\",\"endpoint\":\"https://api.example.org/v1\"}");
        var settings = new OpenAiSettings();
        var import = OpenAiPresetImport.Prepare(preset, settings);
        Assert.Null(import.Apply(settings, "  "));
        settings = import.Apply(settings, "example-key")!;
        var first = settings.SelectedProfile()!;
        Assert.Equal("example-key", first.ApiKey);
        var restored = SettingsService.Parse(SettingsService.Serialize(new AppSettings { OpenAi = settings }));
        Assert.Equal("example-key", OpenAiCompatibleProvider.FromSettings(restored).ApiKey);
        Assert.True(OpenAiCompatibleProvider.FromSettings(restored).PublicEndpoint);
        var again = OpenAiPresetImport.Prepare(preset, settings);
        Assert.Equal(OpenAiImportKind.UseExisting, again.Kind);
        Assert.Same(first, again.Apply(settings, "")!.SelectedProfile());
        first.Model = "locally-modified";
        var copy = OpenAiPresetImport.Prepare(preset, settings);
        Assert.Equal(OpenAiImportKind.SaveCopy, copy.Kind);
        Assert.Contains("S.Settings.ModelName", copy.Differences);
        Assert.Null(copy.Apply(settings, ""));
        var changed = Read("\"model\":\"changed-on-server\"");
        Assert.Equal(OpenAiImportKind.Conflict, OpenAiPresetImport.Prepare(changed, settings).Kind);
        var newer = changed with { Revision = 2 };
        var updated = OpenAiPresetImport.Prepare(newer, settings).Apply(settings, "ignored")!;
        Assert.Equal(2, updated.Profiles.Count);
        Assert.Equal("example-key", updated.Profiles.First().ApiKey);
        Assert.Empty(updated.SelectedProfile()!.ApiKey);
        Assert.Equal(OpenAiImportKind.Conflict, OpenAiPresetImport.Prepare(preset, updated).Kind);
        while (updated.Profiles.Count < OpenAiSettings.MaxProfiles)
            updated.Profiles.Add(new() { Id = OpenAiSettings.NewId() });
        Assert.Equal(OpenAiImportKind.UseExisting, OpenAiPresetImport.Prepare(newer, updated).Kind);
        Assert.Equal(OpenAiImportKind.Full, OpenAiPresetImport.Prepare(preset with { Id = "other" }, updated).Kind);
        Assert.Null(import.Apply(updated, "new-key"));
    }

    [Theory]
    [InlineData("\"apiKey\":\"private\"")]
    [InlineData("\"name\":\"duplicate\"")]
    [InlineData("\"connection\":{\"headers\":{}}")]
    [InlineData("\"connection\":{\"auth\":\"user\"}")]
    [InlineData("\"connection\":{\"endpoint\":\"https://u:p@host.example/\"}")]
    [InlineData("\"connection\":{\"endpoint\":\"https://host.example/?token=abc\"}")]
    [InlineData("\"connection\":{\"endpoint\":\"https://host.example/#token\"}")]
    [InlineData("\"connection\":{\"endpoint\":\"http://remote.example/v1\"}")]
    [InlineData("\"connection\":{\"endpoint\":\"https://localhost/v1\"}")]
    [InlineData("\"connection\":{\"endpoint\":\"https://127.0.0.1/\"}")]
    [InlineData("\"connection\":{\"endpoint\":\"https://[::1]/\"}")]
    [InlineData("\"connection\":{\"endpoint\":\"https://service.local/v1\"}")]
    [InlineData("\"connection\":{\"timeoutSeconds\":9}")]
    [InlineData("\"connection\":{\"timeoutSeconds\":301}")]
    [InlineData("\"parameters\":{\"temperature\":2.1}")]
    [InlineData("\"parameters\":{\"topP\":false}")]
    [InlineData("\"parameters\":{\"seed\":-1}")]
    [InlineData("\"parameters\":{\"seed\":0,\"seed\":1}")]
    [InlineData("\"parameters\":{\"thinkingOff\":null}")]
    [InlineData("\"mode\":\"unknown\"")]
    [InlineData("\"prompt\":{\"kind\":\"custom\"}")]
    [InlineData("\"prompt\":{\"kind\":\"default\",\"text\":\"test\"}")]
    [InlineData("\"prompt\":{\"kind\":\"custom\",\"text\":\"sk-1234567890abcdefghijkl\"}")]
    [InlineData("\"model\":\"model\\u202espoof\"")]
    public void RejectsUnexpectedValues(string extra) => Assert.Throws<InvalidDataException>(() => Read(extra));

    [Fact]
    public void RejectsDuplicateIdsVersionsAndExcessiveSizes()
    {
        Assert.Throws<InvalidDataException>(() => OpenAiPreset.Parse(Catalog(Minimal, Minimal)));
        Assert.Throws<InvalidDataException>(() => OpenAiPreset.Parse("""{"schemaVersion":2,"profiles":[]}"""u8.ToArray()));
        Assert.Throws<InvalidDataException>(() => OpenAiPreset.Parse(new byte[OpenAiPreset.MaxBytes + 1]));
        Assert.Throws<InvalidDataException>(() => OpenAiPreset.Parse(Catalog(Enumerable.Repeat(Minimal, 101).ToArray())));
        foreach (var text in new[] { new string('語', 5500), string.Concat(Enumerable.Repeat("line\n", 200)) })
            Assert.Throws<InvalidDataException>(() => Read("\"prompt\":" + JsonSerializer.Serialize(new { kind = "custom", text })));
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("127.0.0.2")]
    [InlineData("169.254.169.254")]
    [InlineData("192.168.1.1")]
    [InlineData("100.64.0.2")]
    [InlineData("172.31.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("fe80::1234")]
    [InlineData("fc00::")]
    public void ConnectionRejectsNonPublicResolvedAddresses(string address) =>
        Assert.False(OpenAiPublicHttp.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public async Task CatalogChecksETagKeepsOnlyValidatedDataAndHandlesOfflineAndCancellation()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "catalog");
            var handler = new CatalogHandler();
            using var client = new HttpClient(handler);
            var source = new OpenAiPresetCatalog(client, file);
            await Assert.ThrowsAsync<InvalidDataException>(() => source.LoadAsync(default));
            Assert.False(File.Exists(file));
            handler.Return = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Catalog(Minimal)),
                Headers = { ETag = new("\"a\"") } };
            Assert.Null((await source.LoadAsync(default)).OfflineSince);
            handler.Return = request =>
            {
                Assert.Equal("\"a\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
                return new(HttpStatusCode.NotModified);
            };
            Assert.Null((await source.LoadAsync(default)).OfflineSince);
            var good = File.ReadAllBytes(file);
            foreach (var invalid in new[] { "not json"u8.ToArray(), Catalog(Minimal, Minimal),
                Catalog(Minimal.Replace("Test", "Changed")), new byte[OpenAiPreset.MaxBytes + 1] })
            {
                handler.Return = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(invalid) };
                var result = await source.LoadAsync(default);
                Assert.NotNull(result.OfflineSince);
                Assert.Equal("Test", Assert.Single(result.Profiles).Name);
                Assert.Equal(good, File.ReadAllBytes(file));
            }
            handler.Return = _ => throw new HttpRequestException();
            Assert.NotNull((await source.LoadAsync(default)).OfflineSince);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.LoadAsync(new CancellationToken(true)));
            handler.Return = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Catalog()) };
            Assert.Empty((await source.LoadAsync(default)).Profiles);
            File.WriteAllText(file, "{}");
            handler.Return = _ => throw new HttpRequestException();
            await Assert.ThrowsAsync<InvalidDataException>(() => source.LoadAsync(default));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(401, "S.Profiles.KeyRequired")]
    [InlineData(404, "S.Profiles.NotFound")]
    [InlineData(429, "S.Profiles.Busy")]
    [InlineData(504, "S.Profiles.Temporary")]
    public async Task RejectionsNeverEchoTheRemoteBodyOrTryAnotherHost(int code, string message)
    {
        int sent = 0;
        using var http = new HttpClient(new RejectingHandler(request =>
        {
            sent++;
            Assert.Equal("example.org", request.RequestUri!.Host);
            return new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent("private server echo") };
        }));
        var provider = new OpenAiCompatibleProvider(http, () => new("https://example.org/v1", "cloud", PublicEndpoint: true));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.TranslateAsync([new OcrTextBlock("hello", new Rect())], "EN", "ZH-HANT", ""));
        Assert.Equal(1, sent);
        Assert.DoesNotContain("private server echo", error.ToString());
        Assert.Equal(LocalizationService.Format("S.Error.OpenAiHttp", code, LocalizationService.Get(message)), error.Message);
    }

    [Fact]
    public async Task GatewayFailureNamesTheImportedProviderEvenAfterRenameRestartAndSwitch()
    {
        var library = new OpenAiSettings();
        var preset = Read("\"connection\":{\"endpoint\":\"https://api.example.org/v1\"}");
        library = OpenAiPresetImport.Prepare(preset, library).Apply(library, "")!;
        library.SelectedProfile()!.Name = "My comics";
        var json = SettingsService.Serialize(new AppSettings { OpenAi = library });
        Assert.DoesNotContain("api.example.org", DiagnosticBundleService.RedactSettings(json));
        var restored = SettingsService.Parse(json);
        using var http = new HttpClient(new RejectingHandler(request =>
        {
            Assert.Equal("api.example.org", request.RequestUri!.Host);
            restored.OpenAi.SelectedProfileId = "";
            return new HttpResponseMessage(HttpStatusCode.GatewayTimeout)
                { Content = new StringContent("<html>private server echo</html>") };
        }));
        var provider = new OpenAiCompatibleProvider(http, () => OpenAiCompatibleProvider.FromSettings(restored));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.TranslateAsync([new OcrTextBlock("hello", new Rect())], "EN", "ZH-HANT", ""));
        Assert.Equal(HttpStatusCode.GatewayTimeout, error.StatusCode);
        Assert.Equal(LocalizationService.Format("S.Profiles.ProviderUnavailable", "Example", 504), error.Message);
        Assert.Contains("Example", error.Message);
        Assert.Contains("504", error.Message);
        Assert.DoesNotContain("private server echo", error.ToString());
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("custom")]
    [InlineData("changed-host")]
    [InlineData("local")]
    public async Task GatewayHtmlNeverBlamesAFormerOrUnrelatedProvider(string scenario)
    {
        var library = new OpenAiSettings();
        var preset = scenario == "local" ? Read() : Read("\"connection\":{\"endpoint\":\"https://api.example.org/v1\"}");
        library = OpenAiPresetImport.Prepare(preset, library).Apply(library, "")!;
        var profile = library.SelectedProfile()!;
        if (scenario == "manual") profile.Source = null;
        if (scenario == "custom") profile.Source = profile.Source! with { CustomConnection = true };
        if (scenario == "changed-host") profile.BaseUrl = "https://other.example.org/v1";
        using var http = new HttpClient(new RejectingHandler(_ => new HttpResponseMessage(HttpStatusCode.GatewayTimeout)
            { Content = new StringContent("  <html><h1>504 Gateway Time-out</h1></html>") }));
        var provider = new OpenAiCompatibleProvider(http, () =>
            OpenAiCompatibleProvider.FromSettings(new AppSettings { OpenAi = library }));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.TranslateAsync([new OcrTextBlock("hello", new Rect())], "EN", "ZH-HANT", ""));
        Assert.Equal(HttpStatusCode.GatewayTimeout, error.StatusCode);
        Assert.Equal(LocalizationService.Format("S.Error.OpenAiHttp", 504,
            LocalizationService.Get("S.Profiles.Temporary")), error.Message);
        Assert.DoesNotContain("<html>", error.ToString());
    }

    private sealed class RejectingHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(send(request));
    }

    private sealed class CatalogHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Return = _ => throw new HttpRequestException();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(OpenAiPresetCatalog.Url, request.RequestUri!.AbsoluteUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.Null(request.Content);
            return Task.FromResult(Return(request));
        }
    }
}
