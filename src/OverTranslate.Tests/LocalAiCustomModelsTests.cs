using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using OverTranslate.Services.Downloads;
using OverTranslate.Services.LocalAi;
using OverTranslate.Views.Settings;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>Models put in the custom folder: every .gguf there is a custom model, read by its header and listed.</summary>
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

    [Theory]
    [InlineData("big-00002-of-00003.gguf", true)]
    [InlineData("BIG-00003-of-00003.GGUF", true)]
    [InlineData("big-00001-of-00003.gguf", true)] // itself
    [InlineData("big-00002-of-00004.gguf", false)] // another split of the same name
    [InlineData("bigger-00002-of-00003.gguf", false)]
    public void ThePartsOfASplitModel_AreTheSameNameAndCount(string name, bool part) =>
        Assert.Equal(part, LocalAiGguf.IsPartOf(name, "big-00001-of-00003.gguf"));

    // ── The folder ───────────────────────────────────────────────────────────

    private static readonly byte[] ListWeights = Gguf("hunyuan-dense", padding: 50_000);

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static LocalAiModel ListModel(byte[] weights) => new(
        "listed", "Listed", "Listed", true, "r", "Listed-Q4.gguf", ["https://models.example/listed.gguf"],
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

    private LocalAiModelStore Store(LocalAiModel model, byte[]? runtimeZip = null, bool runtimeReady = true, bool makeFolder = true)
    {
        var zip = runtimeZip ?? RuntimeZip();
        var runtime = new LocalAiRuntime("b1", zip.Length, Hash(zip), ["https://runtime.example/z.zip"]);
        var downloader = new Downloader();
        var runtimeStore = new LocalAiRuntimeStore(runtime, Path.Combine(_root, "rt"), downloader);
        if (runtimeReady)
        {
            Directory.CreateDirectory(runtimeStore.Folder);
            File.WriteAllText(runtimeStore.ServerPath, "x");
            File.WriteAllText(Path.Combine(runtimeStore.Folder, "verified.json"), "{\"version\":\"b1\"}");
        }

        var store = new LocalAiModelStore(new LocalAiCatalog(runtime, [model]), Path.Combine(_root, "models"), runtimeStore, downloader);
        if (makeFolder) Directory.CreateDirectory(store.CustomFolder);
        return store;
    }

    private static void Put(LocalAiModelStore store, string name, byte[] bytes) =>
        File.WriteAllBytes(Path.Combine(store.CustomFolder, name), bytes);

    [Fact]
    public async Task ACopyOfAListModel_IsACustomModel_AndLeftWhereItIs()
    {
        var model = ListModel(ListWeights);
        var store = Store(model);
        Put(store, "Hy-MT2-7B-UD-IQ3_XXS.gguf", ListWeights);

        await store.ScanCustomAsync();

        Assert.False(store.IsDownloaded(model));
        Assert.False(Directory.Exists(store.FolderOf(model)));
        var file = Assert.Single(store.Custom);
        Assert.Equal("custom:Hy-MT2-7B-UD-IQ3_XXS.gguf", file.Model.Id);
        Assert.Equal(LocalAiCustomStatus.Usable, file.Status);
        Assert.True(File.Exists(Path.Combine(store.CustomFolder, "Hy-MT2-7B-UD-IQ3_XXS.gguf")));
    }

    [Fact]
    public async Task TheRuntimeZip_InTheFolder_IsNotInstalled()
    {
        var zip = RuntimeZip();
        var store = Store(ListModel(ListWeights), zip, runtimeReady: false);
        Put(store, "llama-b1-bin-win-vulkan-x64.zip", zip);

        await store.ScanCustomAsync();

        Assert.False(store.Runtime!.IsReady);
        Assert.True(File.Exists(Path.Combine(store.CustomFolder, "llama-b1-bin-win-vulkan-x64.zip")));
        Assert.Empty(store.Custom);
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
        Assert.Equal(0, found.VramMiB); // nothing estimated
        Assert.Equal(LocalAiPromptFormat.ModelTemplate, found.Format);
        Assert.Equal(Path.Combine(store.CustomFolder, "qwen2.5-7b-instruct.gguf"), store.PathOf(found));
        Assert.True(store.IsAvailable(found));
        Assert.True(store.CanRun(found));
        Assert.False(store.LacksOnlyRuntime(found));
        Assert.Equal(0, store.DownloadSize(found));
    }

    [Fact]
    public async Task ACustomModelGone_IsStillFound_AsNotHere()
    {
        var store = Store(ListModel(ListWeights));
        Put(store, "mine.gguf", Gguf("llama"));
        Assert.Equal("mine", store.Find("custom:mine.gguf")?.Name); // before any look at the folder

        File.Move(Path.Combine(store.CustomFolder, "mine.gguf"), Path.Combine(store.CustomFolder, "renamed.gguf"));
        await store.ScanCustomAsync();

        var gone = store.Find("custom:mine.gguf");
        Assert.NotNull(gone);
        Assert.False(store.IsAvailable(gone));
        Assert.False(store.CanRun(gone));
        Assert.False(store.LacksOnlyRuntime(gone));
        Assert.Equal("custom:renamed.gguf", Assert.Single(store.Custom).Model.Id);
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.DownloadAsync(gone));
    }

    [Theory]
    [InlineData("custom:..\\models.json")]
    [InlineData("custom:sub/x.gguf")]
    [InlineData("custom:notes.txt")]
    [InlineData("custom:")]
    [InlineData("custom: .gguf ")]
    public void AnIdThatIsNoFileOfTheFolder_FindsNothing(string id) =>
        Assert.Null(Store(ListModel(ListWeights)).Find(id));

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
    public async Task ASplitModel_IsAsLargeAsAllItsParts()
    {
        var store = Store(ListModel(ListWeights));
        var first = Gguf("llama", padding: 100);
        Put(store, "big-00001-of-00003.gguf", first);
        Put(store, "big-00002-of-00003.gguf", new byte[200]);
        Put(store, "big-00003-of-00003.gguf", new byte[300]);
        Put(store, "big-00002-of-00009.gguf", new byte[5000]); // not one of its parts

        await store.ScanCustomAsync();

        var big = Assert.Single(store.Custom).Model;
        Assert.Equal("big-00001-of-00003", big.Name);
        Assert.Equal(first.Length + 500, big.Size);
    }

    [Fact]
    public async Task TheListIsInFileNameOrder()
    {
        var store = Store(ListModel(ListWeights));
        foreach (var name in new[] { "zeta.gguf", "Alpha.gguf", "beta.gguf" }) Put(store, name, Gguf("llama"));

        await store.ScanCustomAsync();

        Assert.Equal(["Alpha", "beta", "zeta"], store.Custom.Select(file => file.Model.Name));
    }

    [Fact]
    public async Task OddFileNames_AreListedAndFound()
    {
        var store = Store(ListModel(ListWeights));
        var names = new[] { "翻譯 模型 v2 (測試).gguf", "  spaced  name .gguf", new string('x', 180) + ".gguf" };
        foreach (var name in names) Put(store, name, Gguf("llama"));

        await store.ScanCustomAsync();

        Assert.Equal(3, store.Custom.Count);
        foreach (var name in names)
        {
            var model = store.Find(LocalAiModel.CustomPrefix + name)!;
            Assert.True(store.IsAvailable(model), name);
            Assert.Equal(Path.GetFileNameWithoutExtension(name), model.Name);
        }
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
            Assert.True(store.CustomReadable);
        }

        await store.ScanCustomAsync();
        Assert.Single(store.Custom);
    }

    [Fact]
    public async Task ASplitModel_WaitsForEveryPart()
    {
        var store = Store(ListModel(ListWeights));
        Put(store, "big-00001-of-00002.gguf", Gguf("llama"));
        var second = Path.Combine(store.CustomFolder, "big-00002-of-00002.gguf");
        using (var writing = new FileStream(second, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            writing.Write(new byte[100]);
            await store.ScanCustomAsync();
            Assert.Empty(store.Custom);
        }

        await store.ScanCustomAsync();
        Assert.Single(store.Custom);
    }

    [Fact]
    public async Task AModelInUse_StaysListed()
    {
        var store = Store(ListModel(ListWeights));
        Put(store, "running.gguf", Gguf("llama"));
        // What llama-server holds: the file open for reading, shared for reading only.
        using var held = new FileStream(Path.Combine(store.CustomFolder, "running.gguf"), FileMode.Open, FileAccess.Read, FileShare.Read);

        await store.ScanCustomAsync();

        Assert.Single(store.Custom);
    }

    [Fact]
    public async Task NoFolder_IsAnEmptyList_ThatCanBeRead()
    {
        var store = Store(ListModel(ListWeights), makeFolder: false);

        await store.ScanCustomAsync();

        Assert.Empty(store.Custom);
        Assert.True(store.CustomReadable);
        Assert.True(store.CustomScanned);
    }

    [Fact]
    public async Task AFolderDeleted_EmptiesTheList_AndALookAfterItIsBackFindsItsFiles()
    {
        var store = Store(ListModel(ListWeights));
        Put(store, "mine.gguf", Gguf("llama"));
        await store.ScanCustomAsync();
        Assert.Single(store.Custom);

        Directory.Delete(store.CustomFolder, recursive: true);
        await store.ScanCustomAsync();
        Assert.Empty(store.Custom);

        Assert.True(store.EnsureCustomFolder());
        Put(store, "mine.gguf", Gguf("llama"));
        await store.ScanCustomAsync();
        Assert.Single(store.Custom);
    }

    [Fact]
    public async Task ALookThatChangesNothing_RaisesNothing()
    {
        var store = Store(ListModel(ListWeights));
        Put(store, "mine.gguf", Gguf("llama"));
        await store.ScanCustomAsync();
        var raised = 0;
        store.Changed += (_, _) => Interlocked.Increment(ref raised);

        await store.ScanCustomAsync();
        await store.ScanCustomAsync();
        Assert.Equal(0, raised);

        Put(store, "another.gguf", Gguf("llama"));
        await store.ScanCustomAsync();
        Assert.Equal(1, raised);
    }

    [Fact]
    public async Task MovingTheLocation_ForgetsTheOldFolder()
    {
        var store = Store(ListModel(ListWeights));
        Put(store, "mine.gguf", Gguf("llama"));
        await store.ScanCustomAsync();

        store.Relocate(Path.Combine(_root, "elsewhere"), Path.Combine(_root, "rt2"));

        Assert.Empty(store.Custom);
        Assert.False(store.CustomScanned);
        Assert.StartsWith(Path.Combine(_root, "elsewhere"), store.CustomFolder);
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
        Assert.True(store.LacksOnlyRuntime(mine));
        Assert.Equal(zip.Length, store.DownloadSize(mine));
    }

    [Fact]
    public async Task ADownloadedModelWithoutTheRuntime_IsNotFetchedAgain_NorRemovedByACancel()
    {
        var zip = RuntimeZip();
        var model = ListModel(ListWeights);
        var store = Store(model, zip, runtimeReady: false);
        Directory.CreateDirectory(store.FolderOf(model));
        File.WriteAllBytes(store.PathOf(model), ListWeights);
        File.WriteAllText(Path.Combine(store.FolderOf(model), "verified.json"), $"{{\"sha256\":\"{model.Sha256}\"}}");

        Assert.Equal(zip.Length, store.DownloadSize(model));
        Assert.True(store.LacksOnlyRuntime(model));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.DownloadAsync(model, cancelled.Token));
        Assert.True(store.IsDownloaded(model));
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
    public void ACustomModel_CanBePickedWhateverItsSize_ButNotAFileThatIsNoModel()
    {
        var huge = new LocalAiCustomFile(LocalAiModel.Custom("llama-70b.gguf", 42L << 30), LocalAiCustomStatus.Usable);
        var unusable = huge with { Status = LocalAiCustomStatus.Unusable };

        Assert.True(LocalAiSettingsPanel.CanChoose(huge));
        Assert.False(LocalAiSettingsPanel.CanChoose(unusable));
    }

    // ── The settings window's state ──────────────────────────────────────────

    private static LocalAiFileState State(bool missing = false, bool hasGpu = true, bool downloaded = true) =>
        LocalAiSettingsPanel.StateOf(
            hasModel: true, missing, gpuChecked: true, hasGpu, downloaded, downloading: false, verifying: false,
            failed: false, enoughSpace: true);

    [Fact]
    public void AMissingFile_IsSaidBeforeAnythingElse()
    {
        Assert.Equal(LocalAiFileState.Missing, State(missing: true, hasGpu: false, downloaded: false));
        Assert.Equal(LocalAiFileState.Ready, State());
        Assert.Equal(LocalAiFileState.NotDownloaded, State(downloaded: false));
    }

    // ── Which list, and what it is about ─────────────────────────────────────

    private static readonly LocalAiModel Listed = ListModel(ListWeights);
    private static readonly LocalAiModel Mine = LocalAiModel.Custom("mine.gguf", 1000);

    [Fact]
    public void TheWindowOpensOnTheListOfTheModelInUse()
    {
        Assert.True(LocalAiSettingsPanel.SideOnOpen(Mine, lastCustom: false));
        Assert.False(LocalAiSettingsPanel.SideOnOpen(Listed, lastCustom: true));
    }

    [Fact]
    public void WithNothingInUse_TheWindowOpensOnTheListLastLookedAt()
    {
        Assert.True(LocalAiSettingsPanel.SideOnOpen(null, lastCustom: true));
        Assert.False(LocalAiSettingsPanel.SideOnOpen(null, lastCustom: false));
    }

    [Fact]
    public void LookingAtTheOtherList_ChoosesNothing_AndSaysWhatIsInUse()
    {
        // A custom model in use, the default list looked at: nothing picked there, the card names it.
        Assert.Null(LocalAiSettingsPanel.ShownOf(Mine, customSide: false));
        Assert.Same(Mine, LocalAiSettingsPanel.ElsewhereOf(Mine, customSide: false));
        Assert.Null(LocalAiSettingsPanel.ShownOf(Listed, customSide: true));
        Assert.Same(Listed, LocalAiSettingsPanel.ElsewhereOf(Listed, customSide: true));
    }

    [Fact]
    public void PickingFromTheListLookedAt_IsWhatSwitches()
    {
        // Before: the custom model is in use. After a row of the default list is picked, that is.
        Assert.Null(LocalAiSettingsPanel.ShownOf(Mine, customSide: false));
        Assert.Same(Listed, LocalAiSettingsPanel.ShownOf(Listed, customSide: false));
        Assert.Null(LocalAiSettingsPanel.ElsewhereOf(Listed, customSide: false));
    }

    [Fact]
    public void AModelStillRunningWithItsFileGone_CanBeReleased()
    {
        Assert.True(LocalAiSettingsPanel.ShowsRun(LocalAiFileState.Missing, LocalAiServerState.Running));
        Assert.False(LocalAiSettingsPanel.ShowsRun(LocalAiFileState.Missing, LocalAiServerState.Stopped));
        Assert.True(LocalAiSettingsPanel.ShowsRun(LocalAiFileState.Ready, LocalAiServerState.Stopped));
        Assert.False(LocalAiSettingsPanel.ShowsRun(LocalAiFileState.NotDownloaded, LocalAiServerState.Stopped));
    }

    [Fact]
    public void WithNothingInUse_ThereIsNoCard()
    {
        Assert.Null(LocalAiSettingsPanel.ElsewhereOf(null, customSide: true));
        Assert.Null(LocalAiSettingsPanel.ElsewhereOf(null, customSide: false));
    }
}
