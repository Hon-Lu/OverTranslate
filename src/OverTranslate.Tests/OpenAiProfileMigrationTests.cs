using System.IO;
using System.Text.Json;
using System.Windows;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Providers;
using Xunit;

namespace OverTranslate.Tests;

public class OpenAiProfileMigrationTests
{
    [Theory]
    [InlineData("2.15.1")]
    [InlineData("2.15.2-beta.4")]
    [InlineData("2.15.2")]
    public async Task UpgradeBacksUpAndUsesTheOldConnectionBeforeOpeningSettings(string version)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "appsettings.json");
            string old = $$"""
                {
                  "LastRunVersion":"{{version}}", "OpenAiBaseUrl":"https://api.example.org/v1",
                  "OpenAiApiKey":"private-test-value", "OpenAiTimeoutSeconds":92,
                  "OpenAi":{"SelectedProfileId":"b","Profiles":[
                    {"Id":"a","Name":"one","Model":"first","Batch":true,"Temperature":0},
                    {"Id":"b","Name":"two","Model":"second","Seed":0,"Template":"translate {text}"}
                  ]}
                }
                """;
            File.WriteAllText(path, old);
            int saves = 0;
            AppSettings Start() => SettingsService.Load(path, path + ".legacy", "2.15.2", settings =>
            {
                saves++;
                Assert.Equal(old, File.ReadAllText(SettingsBackup.PathFor(path, "2.15.2")));
                File.WriteAllText(path, SettingsService.Serialize(settings));
            });
            var settings = Start();
            Assert.Equal(["a", "b"], settings.OpenAi.Profiles.Select(p => p.Id));
            Assert.True(settings.OpenAi.Profiles[0].Batch);
            Assert.Equal(0, settings.OpenAi.Profiles[0].Temperature);
            Assert.Equal("b", settings.OpenAi.SelectedProfileId);
            Assert.Equal("translate {text}", settings.OpenAi.SelectedProfile()!.Template);
            Assert.Equal(0, settings.OpenAi.SelectedProfile()!.Seed);

            var server = new OpenAiFakeServer { Answer = _ => "早安" };
            using var http = new System.Net.Http.HttpClient(server);
            var provider = new OpenAiCompatibleProvider(http, () => OpenAiCompatibleProvider.FromSettings(settings));
            await provider.TranslateAsync([new OcrTextBlock("hello", new Rect())], "EN", "ZH-HANT", "");
            var sent = Assert.Single(server.Requests);
            Assert.Equal("https://api.example.org/v1/chat/completions", sent.Url);
            Assert.Equal("Bearer private-test-value", sent.Authorization);
            Assert.Equal("second", sent.Payload.GetProperty("model").GetString());

            var json = File.ReadAllText(path);
            Assert.DoesNotContain("private-test-value", json);
            Assert.DoesNotContain("OpenAiApiKey", json);
            Assert.DoesNotContain("OpenAiBaseUrl", json);
            Assert.DoesNotContain("OpenAiTimeoutSeconds", json);
            settings = Start();
            Assert.Equal(1, saves);
            Assert.Equal(2, settings.OpenAi.Profiles.Count);
            Assert.All(settings.OpenAi.Profiles, p =>
            {
                Assert.Equal("https://api.example.org/v1", p.BaseUrl);
                Assert.Equal("private-test-value", p.ApiKey);
                Assert.Equal(92, p.TimeoutSeconds);
            });
            var fresh = OpenAiCompatibleProvider.BuiltInProfile();
            Assert.Empty(fresh.BaseUrl);
            Assert.Empty(fresh.ApiKey);
            Assert.Null(fresh.TimeoutSeconds);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public void CustomConnectionOnBuiltInBecomesOneSelectedEditableProfile(int count)
    {
        var profiles = Enumerable.Range(0, count).Select(i => new { Id = $"id{i}", Model = $"m{i}", Name = "OpenAI" });
        var json = JsonSerializer.Serialize(new
        {
            OpenAiApiKey = "existing", OpenAiBaseUrl = "", OpenAiTimeoutSeconds = 130,
            OpenAi = new { Profiles = profiles, SelectedProfileId = "" }
        });
        var settings = SettingsService.Parse(json);
        var selected = settings.OpenAi.SelectedProfile();
        Assert.Equal(count + 1, settings.OpenAi.Profiles.Count);
        Assert.Same(settings.OpenAi.Profiles.Last(), selected);
        Assert.Equal(OpenAiCompatibleProvider.RecommendedModel, selected!.Model);
        Assert.NotEmpty(selected.Id);
        var again = SettingsService.Parse(SettingsService.Serialize(settings));
        Assert.Equal(selected.Id, again.OpenAi.SelectedProfileId);
        Assert.Equal(count + 1, again.OpenAi.Profiles.Count);
        Assert.All(again.OpenAi.Profiles, p => Assert.Equal("existing", p.ApiKey));
        again.OpenAi.SelectedProfileId = "";
        var defaults = OpenAiCompatibleProvider.FromSettings(again);
        Assert.Empty(defaults.ApiKey);
        Assert.Equal(60, defaults.TimeoutSeconds);
        Assert.Empty(defaults.BaseUrl);
    }

    [Fact]
    public void UntouchedDefaultsDoNotUseASlotAndNewConnectionsAlwaysWin()
    {
        var empty = SettingsService.Parse("""{"OpenAiBaseUrl":"","OpenAiApiKey":"","OpenAiTimeoutSeconds":null}""");
        Assert.Empty(empty.OpenAi.Profiles);
        var mixed = SettingsService.Parse("""
            {"OpenAiBaseUrl":"https://old.example.org","OpenAiApiKey":"legacy","OpenAiTimeoutSeconds":42,
             "OpenAi":{"Profiles":[
                {"Id":"a","Model":"custom","BaseUrl":"https://different.example.org"},
                {"Id":"b","TimeoutSeconds":null},
                {"Id":"c","ApiKey":""},
                {"Id":"bad","Seed":"invalid"},
                {"Id":"d","Model":"old"}
             ]}}
            """);
        Assert.Equal(4, mixed.OpenAi.Profiles.Count);
        Assert.Null(mixed.OpenAi.SelectedProfile());
        Assert.Equal("https://different.example.org", mixed.OpenAi.Profiles[0].BaseUrl);
        Assert.All(mixed.OpenAi.Profiles.Take(3), p =>
        {
            Assert.Empty(p.ApiKey);
            Assert.Null(p.TimeoutSeconds);
        });
        Assert.Equal("legacy", mixed.OpenAi.Profiles.Last().ApiKey);
    }

    [Fact]
    public void ProtectedKeysStayBoundToProfileAndEndpointAndOutOfDiagnostics()
    {
        var settings = new AppSettings();
        var profile = new OpenAiModelProfile
        {
            Id = "test-id", BaseUrl = "https://test.example.org/secret-route", ApiKey = "my-test-secret",
            Name = "local", Model = "test", Template = "private prompt"
        };
        settings.OpenAi.Profiles.Add(profile);
        settings.OpenAi.SelectedProfileId = profile.Id;
        var json = SettingsService.Serialize(settings);
        var diagnostic = DiagnosticBundleService.RedactSettings(json);
        var edited = profile.Copy();
        edited.BaseUrl = "https://other.example.org/";
        Assert.Empty(edited.ApiKey);
        var copied = profile.Copy();
        copied.Id = "other";
        Assert.Empty(copied.ApiKey);
        Assert.DoesNotContain("my-test-secret", json);
        Assert.DoesNotContain("secret-route", diagnostic);
        Assert.DoesNotContain("private prompt", diagnostic);
        Assert.DoesNotContain(profile.ProtectedKey, diagnostic);
        Assert.DoesNotContain("leak", DiagnosticBundleService.RedactSettings(
            """{"OpenAi":{"Profiles":[[{"ApiKey":"leak"}]]}}"""));
        foreach (var changed in new[] { json.Replace("test-id", "other"), json.Replace("secret-route", "other") })
        {
            var moved = SettingsService.Parse(changed);
            var locked = Assert.Single(moved.OpenAi.Profiles);
            Assert.Empty(locked.ApiKey);
            Assert.True(locked.KeyUnavailable);
            moved.OpenAi.SelectedProfileId = locked.Id;
            Assert.Throws<InvalidOperationException>(() => OpenAiCompatibleProvider.FromSettings(moved));
            Assert.Equal(profile.ProtectedKey, locked.ProtectedKey);
        }
    }

    [Fact]
    public void DiskFailureNeverPublishesTheDraft()
    {
        var settings = new AppSettings();
        var current = settings.OpenAi;
        var draft = current.Snapshot();
        draft.Profiles.Add(new() { Id = "new", ApiKey = "sample" });
        draft.SelectedProfileId = "new";
        bool stopped = false;
        Assert.False(SettingsService.TrySaveOpenAi(settings, draft, snapshot =>
        {
            Assert.Same(draft, snapshot.OpenAi);
            Assert.Same(current, settings.OpenAi);
            throw new IOException("read-only");
        }, () => stopped = true));
        Assert.False(stopped);
        Assert.Same(current, settings.OpenAi);
        Assert.Empty(settings.OpenAi.Profiles);
    }

    [Fact]
    public void SwitchingStopsTheOldSessionAfterDurableWriteAndChangesTheRealtimeCacheKey()
    {
        var settings = new AppSettings();
        var next = settings.OpenAi.Snapshot();
        next.Profiles.Add(new() { Id = "new" });
        next.SelectedProfileId = "new";
        int revision = SettingsService.OpenAiRevision;
        var actions = new List<string>();
        Assert.True(SettingsService.TrySaveOpenAi(settings, next, _ => actions.Add("write"), () =>
        {
            Assert.Null(settings.OpenAi.SelectedProfile());
            actions.Add("stop");
        }));
        Assert.Equal(["write", "stop"], actions);
        Assert.NotEqual(revision, SettingsService.OpenAiRevision);
        Assert.Same(next, settings.OpenAi);
    }
}
