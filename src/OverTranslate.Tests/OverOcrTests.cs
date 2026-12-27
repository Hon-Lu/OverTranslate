using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Ocr.Manga;
using SkiaSharp;
using Xunit;
using Point = System.Drawing.Point;

namespace OverTranslate.Tests;

public sealed class OverOcrTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ot-overocr-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // Drive the real store and its ready marker offline. Never ship or download weights in tests.
    private static readonly byte[] Config = "{}"u8.ToArray();

    private sealed class Server : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Config) });
    }

    private OverOcrModel Create()
    {
        var manifest = new MangaModelManifest("1", [new MangaModelSource("test", "https://example.test/{name}", null)],
            [new MangaModelFile("config", "config.json", Config.Length, Convert.ToHexString(SHA256.HashData(Config)))]);
        var store = new MangaModelStore(manifest, _root, new Server()) { RetryDelay = TimeSpan.Zero };
        return new OverOcrModel(new OcrLanguagePack(OverOcrModel.Key, "S.Settings.OverOcrName", [], store));
    }

    [Fact]
    public void OptionalPackNeverGatesJapaneseOrRequestsGpuFiles()
    {
        var pack = OcrLanguagePacks.OverOcr.Pack;
        Assert.Contains(pack, OcrLanguagePacks.All);
        Assert.Empty(pack.Codes);
        Assert.Null(OcrLanguagePacks.ForCode("JA"));
        Assert.True(OcrLanguagePacks.IsUsable("JA"));
        Assert.True(new AppSettings().UseOverOcr);
        var manifest = MangaModelManifest.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "ocrmodels", "overocr-ja.json")));
        Assert.Equal("1.0.1", manifest.Version);
        Assert.Null(manifest.DirectMl);
        Assert.Equal(21931411L, manifest.TotalBytes);
        Assert.Equal(["config.json", "rec.onnx", "dict.txt", "pixel-det.onnx", "LICENSE", "NOTICE"],
            manifest.Files.Select(f => f.Name));
        foreach (var file in manifest.Files)
        {
            Assert.Equal(32, Convert.FromHexString(file.Sha256).Length);
            Assert.Equal([
                $"https://huggingface.co/hon-lu/OverOCR-JA-PP-OCRv6/resolve/v1.0.1/{file.Name}",
                $"https://www.modelscope.cn/models/honlu0921/OverOCR-JA-PP-OCRv6/resolve/v1.0.1/{file.Name}",
            ], manifest.SourcesOf(file).Select(s => s.Url.AbsoluteUri));
        }
    }

    [Fact]
    public async Task OnlyExplicitHorizontalJapaneseUsesTheInstalledReader()
    {
        var model = Create();
        using var engine = new OnnxOcrEngine(model);
        Assert.Null(engine.OverOcrFor("JA", false));
        await model.Pack.DownloadAsync();
        Assert.True(model.Pack.IsReady);
        Assert.Equal(OverOcrModel.Key, engine.PlanFor(" ja ", false).Key);
        Assert.Equal("cjk", engine.PlanFor("JA", true).Key);
        Assert.False(engine.PlanFor("JA", false).Mixed);
        foreach (var language in new[] { "AUTO", "ZH", "ZH-HANT", "EN", "FR", "KO", "TH", "RU", "AR" })
        {
            Assert.Null(engine.OverOcrFor(language, false));
            Assert.Equal(OnnxOcrEngine.GetModelKeyForLanguage(language), engine.PlanFor(language, false).Key);
        }

        engine.SetKeepWarm(true, mixedOrientations: true);
        Assert.True(engine.PlanFor("JA", true).Mixed);
        Assert.Equal(engine.PlanFor("JA", false), engine.PlanFor("JA", true));
        Assert.Null(engine.OverOcrFor("JA", true));
        Assert.False(engine.PlanFor("AUTO", false).Mixed);
        engine.SetKeepWarm(false);
        Assert.False(engine.PlanFor("JA", false).Mixed);
        model.Enabled = false;
        Assert.Equal("cjk", engine.PlanFor("JA", false).Key);
        Assert.True(model.Pack.IsReady);
        model.Enabled = true;
        Assert.NotNull(engine.OverOcrFor("JA", false));
        model.Pack.Delete();
        Assert.Null(engine.OverOcrFor("JA", false));
    }

    [Fact]
    public async Task BadChecksumFallsBackOnceAndCannotDisableANewInstallation()
    {
        var model = Create();
        await model.Pack.DownloadAsync();
        var installation = Assert.IsType<OverOcrModel.Installation>(model.For("JA", false));
        File.WriteAllBytes(model.Pack.PathOf("config"), "[]"u8.ToArray());
        Assert.Equal(MangaModelState.Ready, model.Pack.Store.State);
        Assert.Throws<InvalidDataException>(() => OverOcrReader.VerifyFiles(model.Pack));

        int failures = 0;
        model.Failed += (_, _) => failures++;
        using var engine = new OnnxOcrEngine(model);
        using var bitmap = new Bitmap(180, 48);
        await engine.RecognizeAsync(bitmap, "JA");
        Assert.True(engine.IsLoaded("JA"));
        Assert.True(model.Unavailable);
        Assert.Equal("cjk", engine.PlanFor("JA", false).Key);
        await engine.PreloadAsync("JA");
        Assert.NotNull(await engine.TryRecognizeAsync(bitmap, "JA"));
        Assert.Equal(1, failures);

        model.Enabled = false;
        model.Enabled = true;
        Assert.False(model.Unavailable);
        model.Suspend(installation);
        Assert.NotNull(model.For("JA", false));
        Assert.Equal(1, failures);
        model.Pack.Delete();
        await model.Pack.DownloadAsync();
        Assert.NotSame(installation, model.For("JA", false));
    }

    [Fact]
    public async Task CaptureCacheAndAnchorFollowReaderAndCrop()
    {
        var model = Create();
        await model.Pack.DownloadAsync();
        var reader = Assert.IsType<OverOcrModel.Installation>(model.For("JA", false));
        var crop = new Rectangle(20, 30, 280, 60);
        var anchor = new OverOcrAlignment();
        Assert.Equal(Point.Empty, anchor.Offset(crop, reader));
        Assert.Equal(new Point(2, -1), anchor.Offset(new Rectangle(22, 29, 280, 60), reader));
        Assert.Equal(new Point(-1, 1), anchor.Offset(new Rectangle(19, 31, 280, 60), reader));
        Assert.Equal(Point.Empty, anchor.Offset(new Rectangle(19, 31, 281, 60), reader));
        Assert.Equal(Point.Empty, anchor.Offset(new Rectangle(20, 300, 281, 60), reader));
        Assert.Equal(Point.Empty, anchor.Offset(crop, null));
        Assert.Equal(Point.Empty, anchor.Offset(crop, reader));

        var reuse = new CaptureOcrReuse();
        var region = new Rect(20, 30, 280, 60);
        const CaptureLayoutMode mode = CaptureLayoutMode.General;
        reuse.Remember(this, region, "JA", false, mode, [new OcrTextBlock("字", region)], reader);
        Assert.True(reuse.TryGet(this, region, "JA", false, mode, out _, reader));
        Assert.False(reuse.TryGet(this, region, "JA", false, mode, out _));
        model.Enabled = false;
        model.Enabled = true;
        Assert.False(reuse.TryGet(this, region, "JA", false, mode, out _, model.For("JA", false)));
    }

    [Fact]
    public void NegativeOffsetsWrapAndPaddingNeverCutsIntoThePicture()
    {
        Assert.Equal(31, OverOcrAlignment.Mod(-1, 32));
        Assert.Equal(1, OverOcrAlignment.Mod(33, 32));
        Assert.Equal(-1, OverOcrAlignment.Fit(31, 0, 8, 32));
        Assert.Equal(9, OverOcrAlignment.Fit(9, 3, 8, 32));
        Assert.Null(OverOcrAlignment.Fit(10, 3, 8, 32));
    }

    [Fact]
    public void PixelAndFineStrokesUseDifferentScales()
    {
        using var bitmap = new SKBitmap(128, 32, SKColorType.Bgra8888, SKAlphaType.Opaque);
        bitmap.Erase(SKColors.Black);
        for (int y = 10; y < 18; y++)
        for (int x = 4; x < 124; x += 2)
            bitmap.SetPixel(x, y, SKColors.White);
        Assert.True(OverOcrPreprocessing.IsNativePixel(bitmap));
        using var pixel = PixelArtSmoothing.ForReading(bitmap, new PixelArtSmoothing.Grid(1, 0, 1, 0));
        Assert.Equal(4 * bitmap.Width, pixel.Bitmap.Width);

        bitmap.Erase(SKColors.Black);
        for (int y = 10; y < 18; y++)
        for (int x = 4; x < 124; x++)
            if (x % 5 < 2) bitmap.SetPixel(x, y, SKColors.Yellow);
        Assert.False(OverOcrPreprocessing.IsNativePixel(bitmap));
        using var fine = OverOcrPreprocessing.FinePrint(bitmap);
        Assert.NotNull(fine);
        Assert.Equal(2 * bitmap.Width, fine.Bitmap.Width);
        Assert.Equal(2 * bitmap.Height, fine.Bitmap.Height);
    }

    [Fact]
    public void InputLimitsOnlyApplyToTheOptionalReader()
    {
        Assert.Equal(1, RecognizerLines.InputWidth(1, 48, LineReader.General));
        Assert.Equal(8, RecognizerLines.InputWidth(1, 48, LineReader.OverOcr));
        Assert.Equal(641, RecognizerLines.InputWidth(641, 48, LineReader.OverOcr));
        Assert.Equal(4096, RecognizerLines.InputWidth(4097, 48, LineReader.OverOcr));
        Assert.Equal(120, RecognizerLines.InputWidth(120, 48, LineReader.OverOcrNativePixel));
        Assert.Equal(112, RecognizerLines.InputWidth(121, 48, LineReader.OverOcrNativePixel));
        Assert.Equal(240, RecognizerLines.InputWidth(300, 48, LineReader.OverOcrNativePixel));
        var grid = new PixelArtSmoothing.Grid(2, 0, 2, 0);
        Assert.True(OverOcrPixelRows.Fits(1920, 1080, grid));
        Assert.False(OverOcrPixelRows.Fits(3840, 2160, grid));
    }

    [Fact]
    public void BlankOrOversizedFramesDoNotTakeEitherSmallPrintPath()
    {
        using var blank = new SKBitmap(360, 64, SKColorType.Bgra8888, SKAlphaType.Opaque);
        blank.Erase(SKColors.White);
        Assert.False(OverOcrPreprocessing.IsNativePixel(blank));
        Assert.Null(OverOcrPreprocessing.FinePrint(blank));
        using var large = new SKBitmap(1280, 720);
        Assert.False(OverOcrPreprocessing.IsNativePixel(large));
        Assert.Null(OverOcrPreprocessing.FinePrint(large));
    }
}
