using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using OverTranslate.Services.Downloads;
using OverTranslate.Services.LocalAi;
using OverTranslate.Views.Settings;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>When 從檔案匯入 is offered for the runtime: only once getting it failed or was cancelled.</summary>
public sealed class LocalAiRuntimeImportOfferTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ot-localai-offer-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static readonly byte[] Zip = MakeZip();

    private static byte[] MakeZip()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("llama-server.exe").Open())
            entry.Write("MZ"u8);
        return memory.ToArray();
    }

    private static readonly LocalAiModel Model = new(
        "m", "M", "M", true, "r", "m.gguf", ["https://models.example/m.gguf"], 1, new string('0', 64), 1000, "gemma-4", "S.X");

    private LocalAiService Service(HttpMessageHandler handler)
    {
        var runtime = new LocalAiRuntime("b1", Zip.Length, Convert.ToHexString(SHA256.HashData(Zip)).ToLowerInvariant(),
            ["https://runtime.example/llama-b1.zip"]);
        var downloader = new Downloader(handler) { RetryDelay = TimeSpan.Zero };
        var store = new LocalAiModelStore(new LocalAiCatalog(runtime, [Model]), Path.Combine(_root, "models"),
            new LocalAiRuntimeStore(runtime, Path.Combine(_root, "rt"), downloader), downloader);
        return new LocalAiService(store);
    }

    [Fact]
    public void NothingTried_OffersNoImport() =>
        Assert.False(Service(new Answer(HttpStatusCode.NotFound)).OffersRuntimeImport);

    [Fact]
    public async Task AFailedDownload_OffersTheImport()
    {
        var service = Service(new Answer(HttpStatusCode.NotFound));

        await service.DownloadAsync(Model);

        Assert.NotNull(service.LastDownloadFailure);
        Assert.True(service.OffersRuntimeImport);
    }

    [Fact]
    public async Task ACancelledDownload_OffersTheImport_AndSaysSoAfterTheDownloadHasEnded()
    {
        var service = Service(new Hang());
        var changes = new List<bool>();
        service.Changed += (_, _) => changes.Add(service.OffersRuntimeImport);

        var download = service.DownloadAsync(Model);
        while (service.Store.Downloading is null) await Task.Delay(10);
        await Task.Delay(100);
        service.Store.CancelDownload();
        await download;

        Assert.Null(service.LastDownloadFailure);
        Assert.True(service.OffersRuntimeImport);
        // The store's own "download over" comes first, before the offer: whoever shows it has to
        // hear of the offer separately (see SkipsRender).
        Assert.True(changes[^1]);
    }

    [Fact]
    public async Task AnImport_EndsTheOffer()
    {
        var service = Service(new Answer(HttpStatusCode.NotFound));
        await service.DownloadAsync(Model);
        var picked = Path.Combine(_root, "picked", "llama-b1.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(picked)!);
        File.WriteAllBytes(picked, Zip);

        Assert.Equal(LocalAiImportResult.Imported, await service.ImportRuntimeAsync(picked));

        Assert.False(service.OffersRuntimeImport);
        Assert.Null(service.LastDownloadFailure);
    }

    [Fact]
    public void TheOfferTurningOn_IsRendered_EvenRightAfterARender()
    {
        var justNow = TimeSpan.FromMilliseconds(10);

        Assert.True(LocalAiSettingsPanel.SkipsRender(false, sameState: true, sameImportOffer: true, justNow));
        Assert.False(LocalAiSettingsPanel.SkipsRender(false, sameState: true, sameImportOffer: false, justNow));
        Assert.False(LocalAiSettingsPanel.SkipsRender(false, sameState: false, sameImportOffer: true, justNow));
        Assert.False(LocalAiSettingsPanel.SkipsRender(true, sameState: true, sameImportOffer: true, justNow));
        Assert.False(LocalAiSettingsPanel.SkipsRender(false, sameState: true, sameImportOffer: true, TimeSpan.FromSeconds(1)));
    }

    private sealed class Answer(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status));
    }

    /// <summary>Answers, then sends nothing: a download that runs until it is cancelled.</summary>
    private sealed class Hang : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Endless()) });

        private sealed class Endless : MemoryStream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
        }
    }
}
