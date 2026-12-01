using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Ocr.Manga;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>
/// #454: a GPU whose driver crashes on the manga models must cost a separate process, not the app,
/// and leave vertical text to the column pipeline from then on.
/// </summary>
public sealed class MangaGpuCheckTests : IDisposable
{
    private static readonly string[] Roles = ["detector", "columns", "encoder", "decoder-cross", "decoder-step", "vocabulary"];
    private static readonly byte[] NotAModel = [1, 2, 3, 4, 5, 6, 7, 8];
    private const int AccessViolation = unchecked((int)0xC0000005);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ot-manga-gpucheck-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static readonly DirectMlDevice.Adapter Vega =
        new(0, "AMD Radeon(TM) Graphics", 0x1002, 0x1638, false, 512L << 20, DriverVersion: 0x0020_0000_0001_0002);

    private static GpuCheckRequest Request(DirectMlDevice.Adapter adapter, string models = "2") =>
        new(MangaGpuCheck.Key(adapter, "ab12", models), adapter.Index, "DirectML.dll", 1, "ab12",
            "d", "c", "e", "x", "s", "v");

    private string Folder => Path.Combine(_root, "runtime");

    private sealed class Runs(GpuCheckOutcome outcome)
    {
        public int Count;

        public GpuCheckOutcome Run(GpuCheckRequest request)
        {
            Interlocked.Increment(ref Count);
            return outcome;
        }
    }

    [Fact]
    public void HowTheCheckProcessEnded_IsPutIntoWords()
    {
        Assert.Null(MangaGpuCheck.Describe(new GpuCheckOutcome(0, null, false, null)));
        Assert.Equal("the GPU check failed: 887A0005 device removed",
            MangaGpuCheck.Describe(new GpuCheckOutcome(3, " 887A0005 device removed\n", false, null)));
        Assert.Equal("the models crashed the GPU check process (exit code 0xC0000005)",
            MangaGpuCheck.Describe(new GpuCheckOutcome(AccessViolation, null, false, null)));
        Assert.Contains("did not finish within 120 seconds",
            MangaGpuCheck.Describe(new GpuCheckOutcome(-1, null, true, null)));
        Assert.Contains("could not be started: denied",
            MangaGpuCheck.Describe(new GpuCheckOutcome(-1, null, false, "denied")));
    }

    [Fact]
    public void ACheckThatPassed_IsRunOnce_AndRemembered()
    {
        var runs = new Runs(new GpuCheckOutcome(0, null, false, null));
        var check = new MangaGpuCheck(() => Folder, runs.Run);

        Assert.Null(check.Problem(Vega, Request(Vega), out bool found));
        Assert.True(found);
        Assert.Null(check.Problem(Vega, Request(Vega), out found));
        Assert.False(found);
        // Another process, another run of the app: the file is what remembers.
        Assert.Null(new MangaGpuCheck(() => Folder, runs.Run).Problem(Vega, Request(Vega), out found));
        Assert.False(found);
        Assert.Equal(1, runs.Count);
    }

    [Fact]
    public void ACrash_IsRemembered_UntilTheDriverOrTheModelsChange()
    {
        var runs = new Runs(new GpuCheckOutcome(AccessViolation, null, false, null));
        var check = new MangaGpuCheck(() => Folder, runs.Run);

        Assert.Contains("crashed", check.Problem(Vega, Request(Vega), out bool found));
        Assert.True(found);
        Assert.Contains("crashed", check.Problem(Vega, Request(Vega), out found));
        Assert.False(found);
        Assert.Equal(1, runs.Count);

        var newDriver = Vega with { DriverVersion = Vega.DriverVersion + 1 };
        check.Problem(newDriver, Request(newDriver), out _);
        check.Problem(Vega, Request(Vega, models: "3"), out _);
        Assert.Equal(3, runs.Count);

        check.Forget();
        check.Problem(Vega, Request(Vega), out found);
        Assert.True(found);
        Assert.Equal(4, runs.Count);
    }

    [Fact]
    public void NoRuntimeFolder_ChecksNothing()
    {
        var runs = new Runs(new GpuCheckOutcome(AccessViolation, null, false, null));
        Assert.Null(new MangaGpuCheck(() => null, runs.Run).Problem(Vega, Request(Vega), out _));
        Assert.Equal(0, runs.Count);
    }

    [Fact]
    public void ALoadLeftUnfinishedByAProcessThatIsGone_RefusesTheAdapter_WithoutAnotherCheck()
    {
        var runs = new Runs(new GpuCheckOutcome(0, null, false, null));
        var check = new MangaGpuCheck(() => Folder, runs.Run);
        Assert.Null(check.Problem(Vega, Request(Vega), out _));

        // The app's own load began and never reached its first run: the process died in it.
        using (var gone = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0") { CreateNoWindow = true, UseShellExecute = false })!)
        {
            gone.WaitForExit();
            var path = Path.Combine(Folder, "gpu-check.json");
            var file = JsonSerializer.Deserialize<GpuCheckFile>(File.ReadAllText(path))!;
            file.Loading = new GpuLoading(Request(Vega).Key, Vega.Name, gone.Id, gone.StartTime.ToUniversalTime().Ticks);
            File.WriteAllText(path, JsonSerializer.Serialize(file));
        }

        Assert.Contains("closed while the models were loading", check.Problem(Vega, Request(Vega), out bool found));
        Assert.True(found);
        Assert.Equal(1, runs.Count);
    }

    [Fact]
    public void ALoadInThisVeryProcess_IsNotTakenForACrash()
    {
        var runs = new Runs(new GpuCheckOutcome(0, null, false, null));
        var check = new MangaGpuCheck(() => Folder, runs.Run);
        Assert.Null(check.Problem(Vega, Request(Vega), out _));

        check.Loading(Request(Vega).Key, Vega.Name);
        Assert.Null(check.Problem(Vega, Request(Vega), out _));
        check.Loaded();
        Assert.Null(check.Problem(Vega, Request(Vega), out _));
        Assert.Equal(1, runs.Count);
    }

    // ── Through the engine ───────────────────────────────────────────────

    private MangaModelStore StoreWithRuntime()
    {
        var hash = Convert.ToHexString(SHA256.HashData(NotAModel)).ToLowerInvariant();
        var manifest = new MangaModelManifest("1", [new MangaModelSource("test", "https://models.example/{name}", null)],
            [.. Roles.Select(role => new MangaModelFile(role, role + ".bin", NotAModel.Length, hash))])
        {
            DirectMl = new MangaModelManifest("9.9.9", [new MangaModelSource("test", "https://runtime.example/{name}", null)],
                [new MangaModelFile("directml", "DirectML.dll", NotAModel.Length, hash)]),
        };
        return new MangaModelStore(manifest, Path.Combine(_root, "models"), new Serve(), Path.Combine(_root, "runtimes"))
        {
            CheckRuntime = _ => null,
        };
    }

    private static async Task<List<OcrTextBlock>> Read(MangaOcrEngine? manga)
    {
        using var page = new Bitmap(100, 60);
        return await OcrService.RecognizeVerticalAsync(new FixedEngine(), page, "JA", default, manga);
    }

    private static string Signature(IEnumerable<OcrTextBlock> blocks) =>
        string.Join("|", blocks.Select(b => $"{b.Text}@{b.Bounds}/{b.RenderGlyphHeight}/{b.Confidence}/{b.RunsAcross}"));

    [Fact]
    public async Task AGpuTheCheckCrashedOn_ReadsTheColumns_SaysWhy_AndTellsThePersonOnce()
    {
        var store = StoreWithRuntime();
        await store.DownloadAsync();
        var runs = new Runs(new GpuCheckOutcome(AccessViolation, null, false, null));
        using var manga = new MangaOcrEngine(store, () => (Vega, null),
            gpuCheck: new MangaGpuCheck(() => store.RuntimeFolder, runs.Run));
        var told = new List<string>();
        manga.GpuRejected += (_, adapter) => told.Add(adapter);

        Assert.Equal(Signature(await Read(null)), Signature(await Read(manga)));
        Assert.Equal(MangaUnavailable.LoadFailed, manga.Unavailable);
        Assert.Contains("crashed the GPU check process", manga.UnavailableReason);
        Assert.Equal([Vega.Name], told);

        // A new engine — the app started again — does not check again, and says nothing new.
        using var again = new MangaOcrEngine(store, () => (Vega, null),
            gpuCheck: new MangaGpuCheck(() => store.RuntimeFolder, runs.Run));
        again.GpuRejected += (_, adapter) => told.Add(adapter);
        Assert.Equal(Signature(await Read(null)), Signature(await Read(again)));
        Assert.Equal(MangaUnavailable.LoadFailed, again.Unavailable);
        Assert.Equal(1, runs.Count);
        Assert.Single(told);
    }

    [Fact]
    public async Task AGpuTheCheckPassedOn_GoesOnToLoadInThisProcess()
    {
        var store = StoreWithRuntime();
        await store.DownloadAsync();
        var runs = new Runs(new GpuCheckOutcome(0, null, false, null));
        using var manga = new MangaOcrEngine(store, () => (Vega, null),
            gpuCheck: new MangaGpuCheck(() => store.RuntimeFolder, runs.Run));

        await Read(manga);

        Assert.Equal(1, runs.Count);
        // On to the real load, which this unsigned stand-in for DirectML.dll does not pass.
        Assert.StartsWith("DirectML could not be loaded", manga.UnavailableReason);
    }

    [Fact]
    public async Task DeletingTheModels_AsksTheCheckAgain()
    {
        var store = StoreWithRuntime();
        await store.DownloadAsync();
        var runs = new Runs(new GpuCheckOutcome(AccessViolation, null, false, null));
        using var manga = new MangaOcrEngine(store, () => (Vega, null),
            gpuCheck: new MangaGpuCheck(() => store.RuntimeFolder, runs.Run));
        await Read(manga);

        store.Delete();
        await store.DownloadAsync();
        await Read(manga);

        Assert.Equal(2, runs.Count);
    }

    private static readonly OcrTextBlock[] Columns =
    [
        new("縦書き", new System.Windows.Rect(72, 10, 8, 30), Confidence: 0.9),
        new("二列目", new System.Windows.Rect(40, 10, 8, 30), Confidence: 0.9),
    ];

    private sealed class FixedEngine : IOcrEngine
    {
        public Task<List<OcrTextBlock>> RecognizeAsync(
            Bitmap bitmap, string sourceLanguage, CancellationToken cancellationToken = default,
            bool verticalText = false) =>
            Task.FromResult(Columns.AsDetected());

        public Task<List<OcrTextBlock>?> TryRecognizeAsync(
            Bitmap bitmap, string sourceLanguage, int? maxDetectSize = null,
            CancellationToken cancellationToken = default, bool verticalText = false) =>
            Task.FromResult<List<OcrTextBlock>?>(Columns.AsDetected());

        public void Dispose()
        {
        }
    }

    private sealed class Serve : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(NotAModel) });
    }
}
