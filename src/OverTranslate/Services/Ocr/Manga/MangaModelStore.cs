using System.IO;
using System.Net.Http;
using System.Text.Json;
using NLog;
using OverTranslate.Services.Downloads;

namespace OverTranslate.Services.Ocr.Manga;

internal enum MangaModelState
{
    /// <summary>This build has no manifest, so there is nothing it could download.</summary>
    Unavailable,
    NotDownloaded,
    Downloading,
    Ready,
}

/// <summary>Why a download did not finish, in terms a person can be told.</summary>
internal enum MangaDownloadFailure
{
    /// <summary>The server could not be reached, or the connection dropped mid-file.</summary>
    Network,
    /// <summary>The server answered with an error status.</summary>
    Server,
    /// <summary>A file arrived whole but did not hash to what the manifest says.</summary>
    Checksum,
    /// <summary>The files could not be written: a full disk, or a folder that cannot be written to.</summary>
    Disk,
    Other,
}

/// <summary>
/// The downloaded manga models: whether they are here, getting them, and removing them.
/// </summary>
/// <remarks>
/// <para>Kept under <c>%LocalAppData%\OverTranslate-assets\models\manga-vertical\v{version}</c>
/// (<see cref="AppDataPaths.Models"/>; <see cref="AppDataPaths"/> says why there, and not beside the
/// settings or in the install folder).</para>
///
/// <para>A file is written to a <c>.part</c> and renamed only once its size and SHA-256 match the
/// manifest, and the folder counts as ready only once every file has been checked that way and a
/// marker naming the version is written — so a download cut off anywhere leaves "not downloaded",
/// never a half-read model.</para>
///
/// <para>Nothing short of a whole download is kept. Cancelled, or given up on after every source
/// failed, the version's folder goes, files already finished included; one left by a download the
/// app was closed in the middle of goes the next time a download starts, or when the app starts
/// (<see cref="DiscardIncomplete"/>). Three hundred megabytes of half a model is not worth the
/// questions it raises — is it still there, is it used, does it resume — and starting over is the
/// one rule that needs no answer to any of them.</para>
///
/// <para>Each file is fetched by the shared <see cref="Downloader"/>: the sources are compared at the
/// start and the fastest used, a source that turns slow or fails is left for the next one, which
/// carries on from the same <c>.part</c>, and every file is hashed at the end. What it learns of the
/// sources is kept for the whole download, so the hosts are compared once, not per file. The
/// download fails only when every source has.</para>
///
/// <para>The DirectML runtime (<see cref="MangaModelManifest.DirectMl"/>) is part of the same
/// download — fetched first, counted in the same progress, and "ready" means the models and it — but
/// kept in a folder of its own, <c>runtimes\directml\{version}</c>, because its version is the
/// library's, not the models'. A folder per version, because a loaded DLL is locked and could not
/// be overwritten by a newer one; the others are removed at the next start, before anything could
/// load them (<see cref="RemoveOtherRuntimeVersions"/>). Its first source is the NuGet package, of
/// which only the DLL's compressed bytes are fetched (<see cref="ZipEntryLocator"/>); a zip source's
/// <c>.part</c> holds those compressed bytes, and the file is inflated and hashed once they are all
/// here. Once hashed it must also carry Microsoft's Authenticode signature
/// (<see cref="CheckRuntime"/>), or the download fails.</para>
///
/// <para>Deleting the models leaves the runtime where it is: the next download uses it again if it
/// still hashes right, and a DLL the app has loaded this run could not be deleted anyway. Only
/// uninstalling removes it, with the rest of the assets folder.</para>
/// </remarks>
internal sealed class MangaModelStore
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private const string ReadyMarker = "verified.json";

    private readonly Downloader _downloader;
    private readonly object _sync = new();
    private CancellationTokenSource? _download;
    // While downloading: how many bytes each file still to fetch will take over the wire. The
    // runtime's is its inflated size until the package has been looked into.
    private Dictionary<MangaModelFile, long>? _transfers;

    /// <param name="runtimeRoot">Where the DirectML runtime's version folders go; needed when the manifest has one.</param>
    internal MangaModelStore(
        MangaModelManifest? manifest, string root, HttpMessageHandler? handler = null, string? runtimeRoot = null)
    {
        if (manifest?.DirectMl is not null && runtimeRoot is null)
            throw new ArgumentNullException(nameof(runtimeRoot), "the manifest has a DirectML runtime");
        Manifest = manifest;
        Root = root;
        RuntimeRoot = runtimeRoot;
        _downloader = new Downloader(handler);
    }

    internal static MangaModelStore CreateDefault()
    {
        MangaModelManifest? manifest = null;
        try
        {
            manifest = MangaModelManifest.Load(MangaModelManifest.ShippedPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            Log.Warn(ex, "Manga model manifest could not be read; vertical text stays on the column pipeline");
        }

        return new MangaModelStore(manifest, DefaultRoot, runtimeRoot: DefaultRuntimeRoot);
    }

    internal static string DefaultRoot => Path.Combine(AppDataPaths.Models, "manga-vertical");

    internal static string DefaultRuntimeRoot => Path.Combine(AppDataPaths.Runtimes, "directml");

    internal MangaModelManifest? Manifest { get; }

    internal string Root { get; private set; }

    internal string? RuntimeRoot { get; private set; }

    /// <summary>
    /// Points the store at another assets location, when the location is changed with nothing in
    /// it to move (<see cref="Assets.AssetsRelocation"/>). Refused while downloading.
    /// </summary>
    internal void Relocate(string root, string? runtimeRoot)
    {
        lock (_sync)
        {
            if (_download is not null) throw new InvalidOperationException("downloading");
            Root = root;
            if (RuntimeRoot is not null) RuntimeRoot = runtimeRoot ?? throw new ArgumentNullException(nameof(runtimeRoot));
        }

        RaiseChanged();
    }

    internal string? Folder => Manifest is null ? null : Path.Combine(Root, "v" + Manifest.Version);

    /// <summary>This build's DirectML version folder, or null when it downloads no runtime.</summary>
    internal string? RuntimeFolder => Manifest?.DirectMl is { } runtime ? Path.Combine(RuntimeRoot!, runtime.Version) : null;

    /// <summary>The downloaded DirectML.dll, or null when this build downloads no runtime.</summary>
    internal string? RuntimePath => Manifest?.DirectMl is { } runtime ? Path.Combine(RuntimeFolder!, runtime.Files[0].Name) : null;

    /// <summary>
    /// Why a downloaded runtime may not be used, or null when it may; asked once it has hashed right.
    /// Microsoft's Authenticode signature, unless a test says otherwise.
    /// </summary>
    internal Func<string, string?> CheckRuntime { get; init; } = path => Authenticode.Problem(path, "Microsoft Corporation");

    /// <summary>Raised on any change of <see cref="State"/>, and as a download makes progress.</summary>
    internal event EventHandler? Changed;

    /// <summary>Bytes received so far by the download in progress, as they came over the wire.</summary>
    internal long DownloadedBytes { get; private set; }

    /// <summary>
    /// What <see cref="DownloadedBytes"/> will come to: while downloading, the bytes the files still
    /// missing take over the wire — the DirectML package's share is its compressed bytes once it has
    /// been looked into; before that, and when idle, what is missing at full size.
    /// </summary>
    internal long TotalBytes
    {
        get
        {
            lock (_sync)
                if (_transfers is { } transfers) return transfers.Values.Sum();
            if (Manifest is not { } manifest) return 0;
            return (IsComplete(Folder!, manifest) ? 0 : manifest.TotalBytes) +
                   (manifest.DirectMl is { } runtime && !IsComplete(RuntimeFolder!, runtime) ? runtime.TotalBytes : 0);
        }
    }

    // What the download engine is tuned with; see Downloader for what each means. Tests shorten them.

    internal TimeSpan RetryDelay { get => _downloader.RetryDelay; init => _downloader.RetryDelay = value; }

    internal long SlowBytesPerSecond { get => _downloader.SlowBytesPerSecond; init => _downloader.SlowBytesPerSecond = value; }

    internal TimeSpan SlowWindow { get => _downloader.SlowWindow; init => _downloader.SlowWindow = value; }

    internal TimeSpan StallTimeout { get => _downloader.StallTimeout; init => _downloader.StallTimeout = value; }

    internal TimeSpan ProbeWindow { get => _downloader.ProbeWindow; init => _downloader.ProbeWindow = value; }

    internal int ProbeBytes { get => _downloader.ProbeBytes; init => _downloader.ProbeBytes = value; }

    internal MangaModelState State
    {
        get
        {
            if (Manifest is null) return MangaModelState.Unavailable;
            lock (_sync)
                if (_download is not null) return MangaModelState.Downloading;
            return IsComplete() ? MangaModelState.Ready : MangaModelState.NotDownloaded;
        }
    }

    /// <summary>
    /// Whether another version's models are here in full while this build's are not: someone who
    /// had them before this build changed them, and is told they have been updated rather than that
    /// they are not installed. Never while this build's are ready or downloading.
    /// </summary>
    /// <remarks>
    /// A folder counts only as <c>v{version}</c> with its marker naming that version and every file
    /// the marker lists at the size it gives — the same test as <see cref="IsComplete(string, MangaModelManifest)"/>,
    /// read from the marker, since this build's manifest does not know the other version's files.
    /// Nothing of it is used: the detector may well be the same file, but each version downloads
    /// its own (see the remarks on keeping nothing).
    /// </remarks>
    internal bool HasOtherVersion
    {
        get
        {
            if (Manifest is null || State != MangaModelState.NotDownloaded || !Directory.Exists(Root)) return false;
            try
            {
                return Directory.EnumerateDirectories(Root).Any(folder =>
                    !string.Equals(Path.GetFullPath(folder), Path.GetFullPath(Folder!), StringComparison.OrdinalIgnoreCase) &&
                    IsCompleteOtherVersion(folder));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private static bool IsCompleteOtherVersion(string folder)
    {
        try
        {
            var marker = Path.Combine(folder, ReadyMarker);
            if (!File.Exists(marker)) return false;
            using var json = JsonDocument.Parse(File.ReadAllText(marker));
            var version = json.RootElement.GetProperty("version").GetString();
            if (string.IsNullOrEmpty(version) || !string.Equals(Path.GetFileName(folder), "v" + version, StringComparison.OrdinalIgnoreCase))
                return false;
            var files = json.RootElement.GetProperty("files");
            return files.GetArrayLength() > 0 && files.EnumerateArray().All(file =>
                file.GetProperty("name").GetString() is { Length: > 0 } name &&
                Path.GetFileName(name) == name &&
                new FileInfo(Path.Combine(folder, name)) is { Exists: true } info &&
                info.Length == file.GetProperty("size").GetInt64());
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal string PathOf(string role) =>
        Path.Combine(Folder ?? throw new InvalidOperationException("no manga model manifest"),
            Manifest!.File(role).Name);

    private bool IsComplete() =>
        IsComplete(Folder!, Manifest!) &&
        (Manifest!.DirectMl is not { } runtime || IsComplete(RuntimeFolder!, runtime));

    // The marker is written after every hash was checked; the sizes are asked again because a file
    // can be deleted or truncated by hand afterwards, and hashing 355MB on every question is not free.
    private static bool IsComplete(string folder, MangaModelManifest manifest)
    {
        try
        {
            var marker = Path.Combine(folder, ReadyMarker);
            if (!File.Exists(marker)) return false;
            using var json = JsonDocument.Parse(File.ReadAllText(marker));
            if (json.RootElement.GetProperty("version").GetString() != manifest.Version) return false;
            return manifest.Files.All(file =>
                new FileInfo(Path.Combine(folder, file.Name)) is { Exists: true } info && info.Length == file.Size);
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static Task WriteReadyMarkerAsync(string folder, MangaModelManifest manifest) =>
        File.WriteAllTextAsync(
            Path.Combine(folder, ReadyMarker),
            JsonSerializer.Serialize(new { version = manifest.Version, files = manifest.Files }),
            CancellationToken.None);

    /// <summary>
    /// Fetches every file this build needs. Completes normally when they are all in place and
    /// checked; throws on cancellation or when a file could not be fetched after several attempts.
    /// </summary>
    internal async Task DownloadAsync(CancellationToken cancellationToken = default)
    {
        var manifest = Manifest ?? throw new InvalidOperationException("no manga model manifest");
        CancellationTokenSource download;
        lock (_sync)
        {
            if (_download is not null) throw new InvalidOperationException("already downloading");
            _download = download = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        DownloadedBytes = 0;
        RaiseChanged();
        var folder = Folder!;
        var runtime = manifest.DirectMl;
        bool modelsDone = false, fetchingRuntime = false;
        try
        {
            modelsDone = IsComplete(folder, manifest);
            // The runtime outlives a delete of the models; it is used again if it still hashes right.
            bool runtimeDone = runtime is null ||
                               (IsComplete(RuntimeFolder!, runtime) &&
                                await Downloader.HashAsync(RuntimePath!, download.Token).ConfigureAwait(false) ==
                                runtime.Files[0].Sha256.ToLowerInvariant());
            if (modelsDone && runtimeDone)
                return;

            lock (_sync)
            {
                _transfers = [];
                if (!runtimeDone) _transfers[runtime!.Files[0]] = runtime.Files[0].Size;
                if (!modelsDone)
                    foreach (var file in manifest.Files)
                        _transfers[file] = file.Size;
            }
            RaiseChanged();

            long before = 0;
            var session = new DownloadSession();
            if (!runtimeDone)
            {
                fetchingRuntime = true;
                var runtimeFolder = RuntimeFolder!;
                DeleteFolder(runtimeFolder);
                Directory.CreateDirectory(runtimeFolder);
                var dll = runtime!.Files[0];
                await FetchAsync(runtime, dll, runtimeFolder, before, session, download.Token).ConfigureAwait(false);
                if (CheckRuntime(Path.Combine(runtimeFolder, dll.Name)) is { } problem)
                    throw new InvalidDataException($"{dll.Name}: {problem}");
                await WriteReadyMarkerAsync(runtimeFolder, runtime).ConfigureAwait(false);
                fetchingRuntime = false;
                lock (_sync) before = _transfers![dll];
                Log.Info("DirectML {Version} downloaded to {Folder}", runtime.Version, runtimeFolder);
            }

            if (!modelsDone)
            {
                // Whatever an earlier download left: see the remarks on keeping nothing.
                DeleteFolder(folder);
                Directory.CreateDirectory(folder);
                foreach (var file in manifest.Files)
                {
                    await FetchAsync(manifest, file, folder, before, session, download.Token).ConfigureAwait(false);
                    before += file.Size;
                }

                await WriteReadyMarkerAsync(folder, manifest).ConfigureAwait(false);
                RemoveOtherVersions();
                Log.Info("Manga models v{Version:l} downloaded to {Folder}", manifest.Version, folder);
            }
        }
        catch (Exception ex)
        {
            Log.Info("Manga model download {Outcome}; removing what it fetched",
                ex is OperationCanceledException ? "cancelled" : "failed");
            if (!modelsDone) DeleteFolder(folder);
            if (fetchingRuntime) DeleteFolder(RuntimeFolder!);
            throw;
        }
        finally
        {
            lock (_sync)
            {
                _download = null;
                _transfers = null;
            }
            download.Dispose();
            RaiseChanged();
        }
    }

    /// <summary>Stops a download in progress, and removes everything it had fetched.</summary>
    internal void CancelDownload()
    {
        lock (_sync) _download?.Cancel();
    }

    /// <summary>
    /// Removes the downloaded models, every version of them. The DirectML runtime stays, for the next
    /// download to use again; only uninstalling removes it (see the remarks).
    /// </summary>
    internal void Delete()
    {
        lock (_sync)
            if (_download is not null) throw new InvalidOperationException("downloading");

        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
        RaiseChanged();
    }

    /// <summary>
    /// For app start, before anything could load the runtime: removes the version's folder if a
    /// download was cut off in it — the app closed mid-download — and likewise an unfinished runtime
    /// folder, and the DirectML versions other than this build's (<see cref="RemoveOtherRuntimeVersions"/>).
    /// Does nothing while a download is running or to what is complete.
    /// </summary>
    internal void DiscardIncomplete()
    {
        if (Manifest is null) return;
        lock (_sync)
            if (_download is not null) return;
        if (Directory.Exists(Folder) && !IsComplete(Folder!, Manifest))
        {
            Log.Info("Removing the unfinished manga model download in {Folder}", Folder);
            DeleteFolder(Folder!);
        }

        if (Manifest.DirectMl is not { } runtime || !Directory.Exists(RuntimeRoot)) return;
        if (Directory.Exists(RuntimeFolder) && !IsComplete(RuntimeFolder!, runtime))
        {
            Log.Info("Removing the unfinished DirectML download in {Folder}", RuntimeFolder);
            DeleteFolder(RuntimeFolder!);
        }

        RemoveOtherRuntimeVersions();
    }

    /// <summary>
    /// Removes the DirectML versions other than this build's — left by an older build. Only before
    /// any of them could have been loaded, at app start; one that cannot be removed is left for the
    /// next start.
    /// </summary>
    internal void RemoveOtherRuntimeVersions()
    {
        if (RuntimeFolder is not { } current || !Directory.Exists(RuntimeRoot)) return;
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(RuntimeRoot!))
            {
                if (string.Equals(Path.GetFullPath(folder), Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    Directory.Delete(folder, recursive: true);
                    Log.Info("Removed the older DirectML in {Folder}", folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Info("The older DirectML in {Folder} could not be removed yet: {Message}", folder, ex.Message);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(ex, "The DirectML runtime folder {Folder} could not be listed", RuntimeRoot);
        }
    }

    private static void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(ex, "The unfinished manga model folder {Folder} could not be removed", folder);
        }
    }

    private void RemoveOtherVersions()
    {
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(Root))
                if (!string.Equals(Path.GetFullPath(folder), Path.GetFullPath(Folder!), StringComparison.OrdinalIgnoreCase))
                    Directory.Delete(folder, recursive: true);
        }
        catch (IOException ex)
        {
            Log.Warn(ex, "An older manga model folder could not be removed");
        }
    }

    /// <param name="session">What this download has learnt of the sources so far.</param>
    private Task FetchAsync(
        MangaModelManifest manifest, MangaModelFile file, string folder, long before,
        DownloadSession session, CancellationToken token) =>
        _downloader.FetchAsync(
            [.. manifest.SourcesOf(file).Select(entry => new DownloadSource(entry.Source.Name, entry.Url, entry.Source.Entry))],
            Path.Combine(folder, file.Name), file.Size, file.Sha256, session,
            progress: bytes => Report(before + bytes),
            transfer: bytes => Expect(file, bytes),
            token: token);

    // What this file will take over the wire from the source being tried, for TotalBytes.
    private void Expect(MangaModelFile file, long transfer)
    {
        lock (_sync)
        {
            if (_transfers is null || _transfers.TryGetValue(file, out var known) && known == transfer) return;
            _transfers[file] = transfer;
        }

        RaiseChanged();
    }

    /// <summary>What <see cref="DownloadAsync"/>'s exception means to the person who pressed download.</summary>
    internal static MangaDownloadFailure Classify(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: not null } => MangaDownloadFailure.Server,
        HttpRequestException or HttpIOException => MangaDownloadFailure.Network,
        IOException { InnerException: System.Net.Sockets.SocketException } => MangaDownloadFailure.Network,
        InvalidDataException => MangaDownloadFailure.Checksum,
        IOException or UnauthorizedAccessException => MangaDownloadFailure.Disk,
        _ => MangaDownloadFailure.Other,
    };

    private void Report(long bytes)
    {
        DownloadedBytes = bytes;
        RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
