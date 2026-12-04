using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace OverTranslate.Services.LocalAi;

/// <summary>The custom folder: models someone put there themselves.</summary>
/// <remarks>
/// <para>A file there is one of two things. One of the list's models, fetched some other way —
/// from a mirror, another computer, a drive — is recognised by its SHA-256 and moved into that
/// model's own folder with the marker a download writes, after which nothing tells the two apart.
/// Anything else is a model of the user's, listed under its file name and run with the chat
/// template inside it. The llama.cpp zip the list names is recognised the same way and installed.</para>
///
/// <para>Hashing gigabytes takes seconds, so only a file whose size is exactly one of the list's is
/// hashed at all; every other file has its first bytes read and no more. A match is moved away and
/// never hashed again; a file that matched nothing has its hash kept, by path, size and time
/// written, for as long as the app runs.</para>
///
/// <para>A file still being copied in cannot be opened without sharing write access, and is left
/// out until the copy is done and the folder is looked at again.</para>
/// </remarks>
internal sealed partial class LocalAiModelStore
{
    private readonly Dictionary<(string Path, long Size, DateTime Written), string> _hashes = [];
    private Task? _scan;
    private bool _scanAgain;

    /// <summary>The custom folder's models, as of the last look at it.</summary>
    internal IReadOnlyList<LocalAiCustomFile> Custom { get; private set; } = [];

    /// <summary>
    /// The model of <paramref name="id"/>: one of the list's, or a file in the custom folder, whether
    /// or not the folder has been looked at yet.
    /// </summary>
    internal LocalAiModel? Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (!id.StartsWith(LocalAiModel.CustomPrefix, StringComparison.Ordinal)) return Catalog?.Find(id);

        if (Custom.FirstOrDefault(file => file.Model.Id == id) is { } listed) return listed.Model;
        var name = id[LocalAiModel.CustomPrefix.Length..];
        if (name.Length == 0 || name.IndexOfAny([.. Path.GetInvalidFileNameChars(), '/', '\\']) >= 0) return null;
        try
        {
            var file = new FileInfo(Path.Combine(CustomFolder, name));
            return file.Exists ? LocalAiModel.Custom(file.Name, file.Length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Makes the custom folder, so that it can be opened; false when the location is not there to make it in.</summary>
    internal bool EnsureCustomFolder()
    {
        try
        {
            Directory.CreateDirectory(CustomFolder);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Info("The local AI custom folder could not be made: {Message}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Looks at the custom folder again: lists what is there, and takes in whatever turns out to be
    /// one of the list's models or the runtime. Asked while a look is under way, it has another
    /// one follow, and returns that.
    /// </summary>
    internal Task ScanCustomAsync()
    {
        lock (_sync)
        {
            if (_scan is { IsCompleted: false } running)
            {
                _scanAgain = true;
                return running;
            }

            return _scan = Task.Run(ScanUntilSettled);
        }
    }

    private void ScanUntilSettled()
    {
        while (true)
        {
            lock (_sync) _scanAgain = false;
            try
            {
                ScanOnce();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn(ex, "The local AI custom folder could not be read");
            }

            lock (_sync)
                if (!_scanAgain) return;
        }
    }

    private void ScanOnce()
    {
        var found = new List<(FileInfo File, string? Architecture)>();
        var zips = new List<FileInfo>();
        if (Directory.Exists(CustomFolder))
        {
            foreach (var file in new DirectoryInfo(CustomFolder).EnumerateFiles())
            {
                if (file.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    if (Runtime is { IsReady: false } runtime && file.Length == runtime.Runtime.Size) zips.Add(file);
                    continue;
                }

                if (!file.Extension.Equals(".gguf", StringComparison.OrdinalIgnoreCase) || LocalAiGguf.IsLaterPart(file.Name))
                    continue;

                if (!TryReadHeader(file, out var architecture)) continue;
                found.Add((file, architecture));
            }
        }

        // First what can be told at once, with anything that needs hashing shown as being checked.
        var sameSize = found.Where(entry => Twin(entry.File) is not null).ToList();
        Publish(found
            .Select(entry => sameSize.Contains(entry) && Known(entry.File) is null
                ? new LocalAiCustomFile(LocalAiModel.Custom(entry.File.Name, entry.File.Length), LocalAiCustomStatus.Checking)
                : Listed(entry.File, entry.Architecture))
            .Where(file => file is not null)
            .ToList()!);

        foreach (var zip in zips) TryInstallRuntime(zip);

        foreach (var entry in sameSize)
        {
            var hash = HashOf(entry.File);
            if (hash is not null && Twin(entry.File) is { } model &&
                string.Equals(hash, model.Sha256, StringComparison.OrdinalIgnoreCase))
                TakeIn(entry.File, model);
        }

        Publish(found
            .Where(entry => File.Exists(entry.File.FullName))
            .Select(entry => Listed(entry.File, entry.Architecture))
            .Where(file => file is not null)
            .ToList()!);
    }

    /// <summary>How a file shows in the list; null for one that is one of the list's models.</summary>
    private LocalAiCustomFile? Listed(FileInfo file, string? architecture)
    {
        // A copy of a model already downloaded is that model: it is not listed a second time.
        if (Twin(file) is { } model && Known(file) is { } hash &&
            string.Equals(hash, model.Sha256, StringComparison.OrdinalIgnoreCase))
            return null;

        return new LocalAiCustomFile(
            LocalAiModel.Custom(file.Name, file.Length),
            LocalAiGguf.IsRunnable(architecture) ? LocalAiCustomStatus.Usable : LocalAiCustomStatus.Unusable);
    }

    private void Publish(IReadOnlyList<LocalAiCustomFile> files)
    {
        var before = Custom;
        Custom = files;
        if (!before.SequenceEqual(files)) RaiseChanged();
    }

    /// <summary>The list's model of the same size, which the file may be a copy of.</summary>
    private LocalAiModel? Twin(FileInfo file) => Catalog?.Models.FirstOrDefault(model => model.Size == file.Length);

    private string? Known(FileInfo file)
    {
        lock (_hashes) return _hashes.GetValueOrDefault((file.FullName, file.Length, file.LastWriteTimeUtc));
    }

    private string? HashOf(FileInfo file)
    {
        if (Known(file) is { } known) return known;
        try
        {
            using var stream = OpenShared(file);
            var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            lock (_hashes) _hashes[(file.FullName, file.Length, file.LastWriteTimeUtc)] = hash;
            return hash;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Read-only, and refusing to share writing: a file still being copied in stays out until it is whole.
    private static FileStream OpenShared(FileInfo file) =>
        new(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);

    private static bool TryReadHeader(FileInfo file, out string? architecture)
    {
        architecture = null;
        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096);
            architecture = LocalAiGguf.ReadArchitecture(stream);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Moves a file found to be one of the list's models into that model's folder, as downloaded.</summary>
    private void TakeIn(FileInfo file, LocalAiModel model)
    {
        lock (_sync)
        {
            // Its own download is under way: that writes the same folder, so the file waits for the next look.
            if (_download is not null && Downloading?.Id == model.Id) return;
        }

        if (IsDownloaded(model)) return;

        try
        {
            var folder = FolderOf(model);
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); // what a failed download left
            Directory.CreateDirectory(folder);
            File.Move(file.FullName, PathOf(model));
            File.WriteAllText(Path.Combine(folder, ReadyMarker), JsonSerializer.Serialize(new { sha256 = model.Sha256 }));
            Log.Info("Local AI model {Model:l} taken in from {File}", model.Id, file.Name);
            RaiseChanged();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(ex, "Local AI model {Model:l} could not be taken in from {File}", model.Id, file.Name);
        }
    }

    private void TryInstallRuntime(FileInfo zip)
    {
        if (Runtime is not { IsReady: false } runtime) return;
        if (!string.Equals(HashOf(zip), runtime.Runtime.Sha256, StringComparison.OrdinalIgnoreCase)) return;

        lock (_sync)
            if (_download is not null) return; // a download may be fetching the same zip

        try
        {
            runtime.InstallFrom(zip.FullName);
            RaiseChanged();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.Warn(ex, "The llama.cpp zip {File} could not be installed", zip.Name);
        }
    }
}
