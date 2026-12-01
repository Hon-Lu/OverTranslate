using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using OverTranslate.Services.LocalAi;
using OverTranslate.Views.Settings;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>Models put in the custom folder by hand: told apart from the list's by hash, and listed.</summary>
public sealed class LocalAiCustomModelsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ot-localai-custom-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // ── GGUF files ───────────────────────────────────────────────────────────

    private static void WriteString(BinaryWriter writer, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        writer.Write((ulong)bytes.Length);
        writer.Write(bytes);
    }

    /// <summary>A GGUF header: a name, a vocabulary-like array of strings, a number, then the architecture.</summary>
    internal static byte[] Gguf(string? architecture, int padding = 0)
    {
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(0x46554747u);
            writer.Write(3u);
            writer.Write(0UL);
            writer.Write(architecture is null ? 3UL : 4UL);
            WriteString(writer, "general.name");
            writer.Write(8u);
            WriteString(writer, "Some Model");
            WriteString(writer, "tokenizer.ggml.tokens");
            writer.Write(9u);
            writer.Write(8u);
            writer.Write(3UL);
            foreach (var token in new[] { "<s>", "a", "b" }) WriteString(writer, token);
            WriteString(writer, "general.alignment");
            writer.Write(4u);
            writer.Write(32u);
            if (architecture is not null)
            {
                WriteString(writer, "general.architecture");
                writer.Write(8u);
                WriteString(writer, architecture);
            }

            writer.Write(new byte[padding]);
        }

        return memory.ToArray();
    }

    private static string? ArchitectureOf(byte[] bytes) => LocalAiGguf.ReadArchitecture(new MemoryStream(bytes));

    [Fact]
    public void TheArchitectureIsRead_PastStringsAndArraysBeforeIt() =>
        Assert.Equal("qwen2", ArchitectureOf(Gguf("qwen2")));

    [Fact]
    public void AGgufWithoutAnArchitecture_ReadsAsEmpty() => Assert.Equal("", ArchitectureOf(Gguf(null)));

    [Fact]
    public void AnythingElse_IsNotGguf()
    {
        Assert.Null(ArchitectureOf(Encoding.UTF8.GetBytes("<html>not a model</html>")));
        Assert.Null(ArchitectureOf([0x47, 0x47]));
        Assert.Null(ArchitectureOf(Gguf("qwen2")[..40])); // cut off in the middle of a key
    }

    [Theory]
    [InlineData("llama", true)]
    [InlineData("clip", false)] // a vision projector
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyAModelIsRunnable(string? architecture, bool runnable) =>
        Assert.Equal(runnable, LocalAiGguf.IsRunnable(architecture));

    [Theory]
    [InlineData("model-00001-of-00003.gguf", false)]
    [InlineData("model-00002-of-00003.gguf", true)]
    [InlineData("model-00010-of-00010.GGUF", true)]
    [InlineData("model-q4_k_m.gguf", false)]
    public void OnlyTheFirstPartOfASplitModelIsListed(string name, bool later) =>
        Assert.Equal(later, LocalAiGguf.IsLaterPart(name));

    // ── The folder ───────────────────────────────────────────────────────────

    private static readonly byte[] ListWeights = Gguf("hunyuan-dense", padding: 50_000);

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static LocalAiModel ListModel(byte[] weights) => new(
        "listed", "Listed", "Listed", true, "r", "Listed-Q4.gguf", "https://models.example/listed.gguf",
        weights.Length, Hash(weights), 1000, "hy-mt2-7b", null);

    private static byte[] RuntimeZip()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("llama-server.exe").Open();
            entry.Write("MZ"u8);
        }

        return memory.ToArray();
    }

    private LocalAiModelStore Store(LocalAiModel model, byte[]? runtimeZip = null, bool runtimeReady = true)
    {
        var zip = runtimeZip ?? RuntimeZip();
        var runtime = new LocalAiRuntime("b1", zip.Length, Hash(zip), ["https://runtime.example/z.zip"]);
        var downloader = new LocalAiDownloader();
        var runtimeStore = new LocalAiRuntimeStore(runtime, Path.Combine(_root, "rt"), downloader);
        if (runtimeReady)
        {
            Directory.CreateDirectory(runtimeStore.Folder);
            File.WriteAllText(runtimeStore.ServerPath, "x");
            File.WriteAllText(Path.Combine(runtimeStore.Folder, "verified.json"), "{\"version\":\"b1\"}");
        }

        var store = new LocalAiModelStore(new LocalAiCatalog(runtime, [model]), Path.Combine(_root, "models"), runtimeStore, downloader);
        Directory.CreateDirectory(store.CustomFolder);
        return store;
    }

    private static void Put(LocalAiModelStore store, string name, byte[] bytes) =>
        File.WriteAllBytes(Path.Combine(store.CustomFolder, name), bytes);

    [Fact]
    public async Task ACopyOfAListModel_BecomesThatModel_Downloaded()
    {
        var model = ListModel(ListWeights);
        var store = Store(model);
        Put(store, "whatever-name.gguf", ListWeights);

        await store.ScanCustomAsync();

        Assert.True(store.IsDownloaded(model));
        Assert.Equal(ListWeights, File.ReadAllBytes(store.PathOf(model)));
        Assert.False(File.Exists(Path.Combine(store.CustomFolder, "whatever-name.gguf")));
        Assert.Empty(store.Custom);
    }

    [Fact]
    public async Task ACopyTakenIn_ReplacesWhatAFailedDownloadLeft()
    {
        var model = ListModel(ListWeights);
        var store = Store(model);
        Directory.CreateDirectory(store.FolderOf(model));
        File.WriteAllBytes(store.PathOf(model) + ".abc.part", [1, 2, 3]);
        Put(store, "copy.gguf", ListWeights);

        await store.ScanCustomAsync();

        Assert.True(store.IsDownloaded(model));
        Assert.Equal(["Listed-Q4.gguf", "verified.json"],
            Directory.GetFiles(store.FolderOf(model)).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheSameSizeWithOtherBytes_IsACustomModel()
    {
        var model = ListModel(ListWeights);
        var store = Store(model);
        var other = (byte[])ListWeights.Clone();
        other[^1] ^= 0xFF;
        Put(store, "lookalike.gguf", other);

        await store.ScanCustomAsync();

        Assert.False(store.IsDownloaded(model));
        var file = Assert.Single(store.Custom);
        Assert.Equal(LocalAiCustomStatus.Usable, file.Status);
        Assert.Equal("custom:lookalike.gguf", file.Model.Id);
    }

    [Fact]
    public async Task AModelOfTheUsersOwn_IsListed_AndRunsFromWhereItIs()
    {
        var model = ListModel(ListWeights);
        var store = Store(model);
        var own = Gguf("qwen2", padding: 1234);
        Put(store, "qwen2.5-7b-instruct.gguf", own);

        await store.ScanCustomAsync();

        var file = Assert.Single(store.Custom);
        Assert.Equal(LocalAiCustomStatus.Usable, file.Status);
        var found = store.Find("custom:qwen2.5-7b-instruct.gguf")!;
        Assert.True(found.IsCustom);
        Assert.Equal("qwen2.5-7b-instruct", found.Name);
        Assert.Equal("qwen2.5-7b-instruct", found.ShortName);
        Assert.Equal(own.Length, found.Size);
        Assert.Equal(LocalAiPromptFormat.ModelTemplate, found.Format);
        Assert.Equal(Path.Combine(store.CustomFolder, "qwen2.5-7b-instruct.gguf"), store.PathOf(found));
        Assert.True(store.IsAvailable(found));
        Assert.True(store.CanRun(found));
        Assert.Equal(0, store.DownloadSize(found));
    }

    [Fact]
    public void ACustomModelIsFound_BeforeTheFolderHasBeenLookedAt()
    {
        var store = Store(ListModel(ListWeights));
        Put(store, "mine.gguf", Gguf("llama"));

        Assert.Equal("mine", store.Find("custom:mine.gguf")?.Name);
        Assert.Null(store.Find("custom:gone.gguf"));
        Assert.Null(store.Find("custom:..\\models.json"));
    }

    [Fact]
    public async Task ACopyOfAModelAlreadyDownloaded_IsNotListedTwice()
    {
        var model = ListModel(ListWeights);
        var store = Store(model);
        Put(store, "first.gguf", ListWeights);
        await store.ScanCustomAsync();

        Put(store, "second.gguf", ListWeights);
        await store.ScanCustomAsync();

        Assert.True(store.IsDownloaded(model));
        Assert.Empty(store.Custom);
        Assert.True(File.Exists(Path.Combine(store.CustomFolder, "second.gguf"))); // the user's to remove
    }

    [Fact]
    public async Task WhatIsNotAModel_IsListedAsUnusable_AndLaterPartsNotAtAll()
    {
        var store = Store(ListModel(ListWeights));
        Put(store, "mmproj-f16.gguf", Gguf("clip"));
        Put(store, "notes.gguf", Encoding.UTF8.GetBytes("not a model"));
        Put(store, "big-00001-of-00002.gguf", Gguf("llama"));
        Put(store, "big-00002-of-00002.gguf", [1, 2, 3]);
        Put(store, "readme.txt", [1]);

        await store.ScanCustomAsync();

        var listed = store.Custom.ToDictionary(file => file.Model.File, file => file.Status);
        Assert.Equal(3, listed.Count);
        Assert.Equal(LocalAiCustomStatus.Unusable, listed["mmproj-f16.gguf"]);
        Assert.Equal(LocalAiCustomStatus.Unusable, listed["notes.gguf"]);
        Assert.Equal(LocalAiCustomStatus.Usable, listed["big-00001-of-00002.gguf"]);
    }

    [Fact]
    public async Task AFileStillBeingWritten_IsLeftOutUntilItIsWhole()
    {
        var store = Store(ListModel(ListWeights));
        var path = Path.Combine(store.CustomFolder, "copying.gguf");
        using (var writing = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            writing.Write(Gguf("llama"));
            writing.Flush();
            await store.ScanCustomAsync();
            Assert.Empty(store.Custom);
        }

        await store.ScanCustomAsync();
        Assert.Single(store.Custom);
    }

    [Fact]
    public async Task TheRuntimeZip_PutInByHand_IsInstalled()
    {
        var zip = RuntimeZip();
        var model = ListModel(ListWeights);
        var store = Store(model, zip, runtimeReady: false);
        Put(store, "llama-b1-bin-win-vulkan-x64.zip", zip);
        Put(store, "copy.gguf", ListWeights);
        Assert.False(store.CanRun(model));

        await store.ScanCustomAsync();

        Assert.True(store.Runtime!.IsReady);
        Assert.True(store.CanRun(model));
        Assert.False(File.Exists(Path.Combine(store.CustomFolder, "llama-b1-bin-win-vulkan-x64.zip")));
    }

    [Fact]
    public async Task AModelHereWithoutTheRuntime_DownloadsOnlyTheRuntime()
    {
        var zip = RuntimeZip();
        var store = Store(ListModel(ListWeights), zip, runtimeReady: false);
        Put(store, "mine.gguf", Gguf("llama"));
        await store.ScanCustomAsync();
        var mine = store.Find("custom:mine.gguf")!;

        Assert.True(store.IsAvailable(mine));
        Assert.False(store.CanRun(mine));
        Assert.Equal(zip.Length, store.DownloadSize(mine));
    }

    [Fact]
    public void ACustomModelIsNeverDeletedFromTheApp()
    {
        var store = Store(ListModel(ListWeights));
        Put(store, "mine.gguf", Gguf("llama"));

        Assert.Throws<InvalidOperationException>(() => store.Delete(store.Find("custom:mine.gguf")!));
        Assert.True(File.Exists(Path.Combine(store.CustomFolder, "mine.gguf")));
    }

    [Fact]
    public void ACustomModel_IsHeldAgainstTheCardByItsFileSize()
    {
        var card = new LocalAiGpuDevice("GPU", 8192);
        var small = new LocalAiCustomFile(LocalAiModel.Custom("s.gguf", 4L << 30), LocalAiCustomStatus.Usable);
        var large = new LocalAiCustomFile(LocalAiModel.Custom("l.gguf", 9L << 30), LocalAiCustomStatus.Usable);
        var checking = small with { Status = LocalAiCustomStatus.Checking };
        var unusable = small with { Status = LocalAiCustomStatus.Unusable };

        Assert.True(LocalAiSettingsPanel.CanChoose(small, [card]));
        Assert.False(LocalAiSettingsPanel.CanChoose(large, [card]));
        Assert.False(LocalAiSettingsPanel.CanChoose(checking, [card]));
        Assert.False(LocalAiSettingsPanel.CanChoose(unusable, [card]));
    }
}
