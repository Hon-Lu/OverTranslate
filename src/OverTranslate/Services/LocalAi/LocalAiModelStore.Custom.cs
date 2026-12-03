using System.IO;

namespace OverTranslate.Services.LocalAi;

/// <summary>The custom folder: models someone put there themselves.</summary>
/// <remarks>
/// <para>Every <c>.gguf</c> there is a custom model, listed under its file name and run with the
/// chat template inside it — a copy of one of the list's models included. Nothing is hashed, moved
/// or installed from there: the list's models and the runtime only ever come from a download.</para>
///
/// <para>A look at the folder reads a few kilobytes of each file's header and no more, and runs off
/// the UI thread; looks asked for while one runs are folded into one more after it. A file still
/// being copied in cannot be opened without sharing write access, and is left out, unreported,
/// until the copy is done and the folder is looked at again. So is a file something else holds
/// locked.</para>
/// </remarks>
internal sealed partial class LocalAiModelStore
{
    private Task? _scan;
    private bool _scanAgain;
    private volatile IReadOnlyList<LocalAiCustomFile> _custom = [];
    private volatile bool _customReadable = true;
    private volatile bool _customScanned;

    /// <summary>The custom folder's models by file name, as of the last look at it.</summary>
    internal IReadOnlyList<LocalAiCustomFile> Custom => _custom;

    /// <summary>False when the last look could not read the folder: the location is not there, or refused.</summary>
    internal bool CustomReadable => _customReadable;

    /// <summary>Whether the folder has been looked at since the store started or moved.</summary>
    internal bool CustomScanned => _customScanned;

    /// <summary>
    /// The model of <paramref name="id"/>: one of the list's, or a file in the custom folder. A
    /// custom model is returned whether or not its file is there, so that a file gone missing can be
    /// told apart from nothing chosen (<see cref="IsAvailable"/> says which).
    /// </summary>
    internal LocalAiModel? Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (!id.StartsWith(LocalAiModel.CustomPrefix, StringComparison.Ordinal)) return Catalog?.Find(id);

        if (Custom.FirstOrDefault(file => file.Model.Id == id) is { } listed) return listed.Model;
        var name = id[LocalAiModel.CustomPrefix.Length..];
        if (!IsCustomFileName(name)) return null;
        try
        {
            var file = new FileInfo(Path.Combine(CustomFolder, name));
            return LocalAiModel.Custom(name, file.Exists ? file.Length : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return LocalAiModel.Custom(name, 0);
        }
    }

    /// <summary>A bare file name ending in .gguf: nothing that reaches outside the folder.</summary>
    private static bool IsCustomFileName(string name) =>
        name.Length > 0 &&
        name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) &&
        name.IndexOfAny([.. Path.GetInvalidFileNameChars(), '/', '\\']) < 0 &&
        name.Trim('.', ' ').Length > 0;

    /// <summary>Makes the custom folder, so that it can be opened and watched; false when the location is not there to make it in.</summary>
    internal bool EnsureCustomFolder()
    {
        try
        {
            Directory.CreateDirectory(CustomFolder);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.Info("The local AI custom folder could not be made: {Message}", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Looks at the custom folder again, in the background. Asked while a look is under way, it has
    /// one more follow, and returns that.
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
            ScanOnce();
            lock (_sync)
                if (!_scanAgain) return;
        }
    }

    private void ScanOnce()
    {
        var folder = CustomFolder;
        var found = new List<LocalAiCustomFile>();
        var readable = true;
        try
        {
            if (Directory.Exists(folder))
            {
                var ggufs = new DirectoryInfo(folder).EnumerateFiles()
                    .Where(file => file.Extension.Equals(".gguf", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var file in ggufs)
                {
                    if (LocalAiGguf.IsLaterPart(file.Name)) continue;
                    if (Listed(file, ggufs) is { } listed) found.Add(listed);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // The drive went away, the folder was deleted under the look, or it is refused: shown as
            // a location that cannot be reached until a later look reads it.
            Log.Info("The local AI custom folder could not be read: {Message}", ex.Message);
            readable = false;
            found.Clear();
        }

        found.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Model.File, b.Model.File));
        Publish(folder, found, readable);
    }

    /// <summary>How a file shows in the list; null for one to leave out for now.</summary>
    private static LocalAiCustomFile? Listed(FileInfo file, IReadOnlyList<FileInfo> folder)
    {
        try
        {
            var parts = folder.Where(other => LocalAiGguf.IsPartOf(other.Name, file.Name)).ToList();
            // A part still being written — or held by something else — keeps the whole model out.
            if (parts.Any(part => !CanOpen(part))) return null;

            string? architecture;
            using (var stream = Open(file, bufferSize: 4096))
                architecture = LocalAiGguf.ReadArchitecture(stream);

            parts.ForEach(part => part.Refresh());
            return new LocalAiCustomFile(
                LocalAiModel.Custom(file.Name, parts.Sum(part => part.Length)),
                LocalAiGguf.IsRunnable(architecture) ? LocalAiCustomStatus.Usable : LocalAiCustomStatus.Unusable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Gone between the listing and now, or locked: the next look sees how it ends up.
            return null;
        }
    }

    // Read-only, and refusing to share writing: a file still being copied in fails here until it is whole.
    private static FileStream Open(FileInfo file, int bufferSize) =>
        new(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize);

    private static bool CanOpen(FileInfo file)
    {
        try
        {
            using var stream = Open(file, bufferSize: 1);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void Publish(string folder, List<LocalAiCustomFile> files, bool readable)
    {
        bool changed;
        lock (_sync)
        {
            // The location moved during the look: what it found is of a folder no longer used.
            if (folder != CustomFolder) return;
            changed = !_customScanned || readable != _customReadable || !_custom.SequenceEqual(files);
            // The same list stays the same object: the window tells a new look by it.
            if (changed) _custom = files;
            _customReadable = readable;
            _customScanned = true;
        }

        if (changed) RaiseChanged();
    }

    /// <summary>The folder moved with the location: what was seen in the old one no longer holds.</summary>
    private void ForgetCustom()
    {
        lock (_sync)
        {
            _custom = [];
            _customReadable = true;
            _customScanned = false;
        }
    }
}
