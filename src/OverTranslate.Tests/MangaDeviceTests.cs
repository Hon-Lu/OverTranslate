using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Ocr.Manga;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>執行裝置 on the manga model card: 顯示卡｜CPU (#454).</summary>
public sealed class MangaDeviceTests : IDisposable
{
    private static readonly string[] Roles = ["detector", "encoder", "decoder-cross", "decoder-step", "vocabulary"];
    private static readonly byte[] NotAModel = [1, 2, 3, 4, 5, 6, 7, 8];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ot-manga-device-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private MangaModelStore Store() =>
        new(new MangaModelManifest("1", [new MangaModelSource("test", "https://models.example/{name}", null)],
            [.. Roles.Select(role => new MangaModelFile(role, role + ".bin", NotAModel.Length,
                Convert.ToHexString(SHA256.HashData(NotAModel)).ToLowerInvariant()))]),
            _root, new Serve());

    private static (DirectMlDevice.Adapter?, string?) AGpu() =>
        (new DirectMlDevice.Adapter(99, "Some GPU", 0x10DE, 1, false, 8L << 30), null);

    private static (DirectMlDevice.Adapter?, string?) NoGpu() => (null, "only a software adapter (WARP)");

    // ── Threads ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    [InlineData(6, 3)]
    [InlineData(8, 4)]
    [InlineData(16, 4)]
    [InlineData(64, 4)]
    public void Threads_AreHalfTheProcessors_BetweenOneAndFour(int logical, int expected) =>
        Assert.Equal(expected, MangaCpu.Threads(logical));

    // ── The setting ──────────────────────────────────────────────────────────

    [Fact]
    public void TheSetting_DefaultsToTheGpu_AndIsStoredByName()
    {
        Assert.Equal(MangaModelDevice.Gpu, new AppSettings().MangaDevice);
        Assert.Equal(MangaModelDevice.Gpu, SettingsService.Parse("""{"UseMangaModels":true}""").MangaDevice);
        Assert.Equal(MangaModelDevice.Cpu, SettingsService.Parse("""{"MangaDevice":"Cpu"}""").MangaDevice);
        // A name this build does not know is read as the default, and the rest of the file still reads.
        var unknown = SettingsService.Parse("""{"MangaDevice":"Npu","UseMangaModels":false}""");
        Assert.Equal(MangaModelDevice.Gpu, unknown.MangaDevice);
        Assert.False(unknown.UseMangaModels);

        var json = System.Text.Json.JsonSerializer.Serialize(new AppSettings { MangaDevice = MangaModelDevice.Cpu });
        Assert.Contains("\"MangaDevice\":\"Cpu\"", json);
        Assert.Equal(MangaModelDevice.Cpu, SettingsService.Parse(json).MangaDevice);
    }

    // ── What they run on ─────────────────────────────────────────────────────

    [Fact]
    public void WithAGpu_TheyRunOnIt_UntilTheCpuIsPicked()
    {
        using var manga = new MangaOcrEngine(Store(), AGpu, direct3D12Problem: _ => null);

        Assert.Equal(MangaModelDevice.Gpu, manga.Device);
        Assert.Null(manga.GpuProblem);
        Assert.Equal(MangaModelDevice.Gpu, manga.RunsOn);

        manga.Device = MangaModelDevice.Cpu;
        Assert.Equal(MangaModelDevice.Cpu, manga.RunsOn);
    }

    [Fact]
    public void WithoutAGpu_TheyRunOnTheCpu_WhateverIsPicked()
    {
        using var manga = new MangaOcrEngine(Store(), NoGpu);

        Assert.Equal(MangaModelDevice.Gpu, manga.Device);
        Assert.Equal("only a software adapter (WARP)", manga.GpuProblem);
        Assert.Equal(MangaModelDevice.Cpu, manga.RunsOn);
    }

    [Fact]
    public void AGpuWithoutDirect3D12_IsNoGpu()
    {
        using var manga = new MangaOcrEngine(Store(), AGpu, direct3D12Problem: adapter => $"{adapter.Name} cannot run Direct3D 12");

        Assert.Equal("Some GPU cannot run Direct3D 12", manga.GpuProblem);
        Assert.Equal(MangaModelDevice.Cpu, manga.RunsOn);
    }

    [Fact]
    public async Task ChangingTheDevice_ForgetsTheFailure_AndTheNextPageLoadsOnTheNewOne()
    {
        var store = Store();
        await store.DownloadAsync();
        using var manga = new MangaOcrEngine(store, AGpu, direct3D12Problem: _ => null);
        using var page = new Bitmap(100, 60);

        // Adapter 99 is no adapter: the GPU load fails and is remembered.
        Assert.Equal(MangaReadOutcome.Unavailable, (await manga.ReadAsync(page, wait: true, default)).Outcome);
        Assert.Equal(MangaUnavailable.LoadFailed, manga.Unavailable);
        Assert.DoesNotContain("the CPU", manga.UnavailableReason);

        // Moved to the CPU: nothing stands in the way until the next page tries.
        manga.Device = MangaModelDevice.Cpu;
        Assert.Null(manga.UnavailableReason);

        // These files are not models: the CPU load fails too, and says it was the CPU.
        Assert.Equal(MangaReadOutcome.Unavailable, (await manga.ReadAsync(page, wait: true, default)).Outcome);
        Assert.StartsWith("loading on the CPU failed", manga.UnavailableReason);

        // And back: the GPU is tried again.
        manga.Device = MangaModelDevice.Gpu;
        Assert.Null(manga.UnavailableReason);
    }

    [Fact]
    public async Task TheCpuPickedFirst_LoadsOnIt_WithoutAskingForAnAdapter()
    {
        var store = Store();
        await store.DownloadAsync();
        var asked = 0;
        using var manga = new MangaOcrEngine(store, () => { asked++; return AGpu(); }) { Device = MangaModelDevice.Cpu };
        using var page = new Bitmap(100, 60);

        Assert.Equal(MangaReadOutcome.Unavailable, (await manga.ReadAsync(page, wait: true, default)).Outcome);
        Assert.StartsWith("loading on the CPU failed", manga.UnavailableReason);
        Assert.Equal(0, asked);
    }

    // ── With the real models ─────────────────────────────────────────────────

    /// <summary>Needs the real models downloaded and a GPU DirectML can use; skipped otherwise.</summary>
    [RealMangaModelsFact]
    public async Task Switched_TheLoadedModelsAreReleased_AndLoadedAgainOnTheNewDevice()
    {
        using var manga = new MangaOcrEngine(MangaModelStore.CreateDefault());
        using var page = new Bitmap(640, 480);
        using (var g = Graphics.FromImage(page)) g.Clear(Color.White);
        manga.SetKeepWarm(true);

        Assert.Equal(MangaReadOutcome.Read, (await manga.ReadAsync(page, wait: true, default)).Outcome);
        Assert.True(manga.IsLoaded);

        manga.Device = MangaModelDevice.Cpu;
        Assert.False(manga.IsLoaded);
        Assert.Equal(MangaReadOutcome.Read, (await manga.ReadAsync(page, wait: true, default)).Outcome);
        Assert.True(manga.IsLoaded);
        Assert.Null(manga.UnavailableReason);

        manga.Device = MangaModelDevice.Gpu;
        Assert.False(manga.IsLoaded);
        Assert.Equal(MangaReadOutcome.Read, (await manga.ReadAsync(page, wait: true, default)).Outcome);
        Assert.True(manga.IsLoaded);
    }

    /// <summary>
    /// Switched while a page holds the models: that page finishes on the old device, and they are
    /// let go of as it ends; the next page loads them on the new one.
    /// </summary>
    [RealMangaModelsFact]
    public async Task SwitchedMidPage_ThePageFinishes_AndTheNextLoadsOnTheNewDevice()
    {
        using var manga = new MangaOcrEngine(MangaModelStore.CreateDefault());
        using var page = new Bitmap(640, 480);
        using (var g = Graphics.FromImage(page)) g.Clear(Color.White);
        manga.SetKeepWarm(true);

        var (outcome, detection) = await manga.DetectAsync(page, wait: true, default);
        Assert.Equal(MangaReadOutcome.Read, outcome);
        using (detection)
        {
            manga.Device = MangaModelDevice.Cpu;
            // Still held by this page, and still able to read it.
            Assert.True(manga.InMemory);
            Assert.NotNull(await detection!.ReadAsync([.. Enumerable.Range(0, detection.Text.Count)], default));
        }

        Assert.False(manga.InMemory);
        Assert.Equal(MangaReadOutcome.Read, (await manga.ReadAsync(page, wait: true, default)).Outcome);
        Assert.True(manga.InMemory);
        Assert.Null(manga.UnavailableReason);
    }

    private sealed class Serve : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(NotAModel) });
    }
}
