using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using NLog;

namespace OverTranslate.Services.Ocr.Manga;

/// <summary>
/// Whether the manga models can run on a graphics adapter, found out in a process of its own before
/// the app loads them into itself, and remembered for that adapter, driver, DirectML and models.
/// </summary>
/// <remarks>
/// <para>A GPU driver can fail while DirectML builds the models' kernels — on the first session or
/// the first run — by crashing rather than returning an error: an access violation or a fail-fast
/// inside the driver or DirectML.dll, which .NET does not let any catch block see, so the whole app
/// went with it. That is what a Radeon Vega 8 did (#454): the Direct3D 12 check passed, DirectML.dll
/// loaded, and the process ended in the middle of the load with nothing in the log.</para>
///
/// <para>So the first load on an adapter is done by this executable started again with
/// <see cref="Argument"/>: it loads DirectML.dll, opens all three models on the adapter and runs each
/// once — every model here runs at one fixed shape, so that one run builds every kernel a page will
/// use — and exits. If that process crashes, hangs or reports an error, the verdict is kept and the
/// app reads vertical text with the column pipeline, as for any other load failure. It costs one
/// load, a few seconds, once for each driver version.</para>
///
/// <para>Belt and braces, the app's own load is marked in the same file while it happens and until the
/// first run succeeds: a marker left by a process that is gone means it died there, and the adapter is
/// refused from then on, so a crash that the check did not reproduce happens once, not on every
/// capture.</para>
///
/// <para>A new driver, DirectML version or model version is a different question and is asked
/// again. Deleting and downloading the models again (<see cref="Forget"/>) clears every answer.</para>
/// </remarks>
internal sealed class MangaGpuCheck
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>What this executable is started with to run the check.</summary>
    internal const string Argument = "--manga-gpu-check";

    /// <summary>How long the check may take. A first DirectML load on a slow integrated GPU builds
    /// every kernel, which takes a while; one that is still going after this is not going to be usable.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private const string FileName = "gpu-check.json";
    private const int ReportedFailure = 3;

    private readonly Func<string?> _folder;
    private readonly Func<GpuCheckRequest, GpuCheckOutcome> _run;
    private readonly object _sync = new();

    /// <param name="folder">Where the verdicts are kept: the DirectML runtime's own folder, so that
    /// another runtime version starts without any. Null when there is no runtime, and nothing is
    /// checked.</param>
    /// <param name="run">For tests: runs the check; this executable, started again, otherwise.</param>
    /// <param name="executable">For tests: the app to start in check mode, when it is not this process.</param>
    internal MangaGpuCheck(
        Func<string?> folder, Func<GpuCheckRequest, GpuCheckOutcome>? run = null, string? executable = null)
    {
        _folder = folder;
        _run = run ?? (request => RunChild(executable ?? Environment.ProcessPath, request));
    }

    /// <summary>For the app: the verdicts beside the store's DirectML runtime, checked by this executable.</summary>
    internal static MangaGpuCheck For(MangaModelStore store) => new(() => store.RuntimeFolder);

    /// <summary>The key a verdict is kept under: the adapter, its driver, the runtime and the models.</summary>
    internal static string Key(DirectMlDevice.Adapter adapter, string runtimeSha256, string modelsVersion) =>
        $"{adapter.VendorId:X4}:{adapter.DeviceId:X4}:{adapter.DriverVersion:X16}" +
        $"|directml {runtimeSha256[..Math.Min(16, runtimeSha256.Length)]}|models {modelsVersion}";

    /// <summary>
    /// Why the models must not be loaded on <paramref name="adapter"/> in this process, or null when
    /// they may. Runs the check when this key has none yet, which takes as long as a load.
    /// </summary>
    /// <param name="found">True when the answer was found just now rather than remembered.</param>
    internal string? Problem(DirectMlDevice.Adapter adapter, GpuCheckRequest request, out bool found)
    {
        found = false;
        if (_folder() is not { } folder) return null;
        var key = request.Key;

        lock (_sync)
        {
            var file = Read(folder);
            // A load in a process that is not running any more is where that process ended.
            if (file.Loading is { } loading && !IsRunning(loading))
            {
                file.Loading = null;
                if (!file.Verdicts.TryGetValue(loading.Key, out var before) || before.Ok)
                {
                    file.Verdicts[loading.Key] = new GpuVerdict(false,
                        $"the app closed while the models were loading on {loading.Adapter}", Now());
                    Log.Warn("The last load of the manga models on {Adapter} did not finish: the process ended during it", loading.Adapter);
                    if (loading.Key == key) found = true;
                }
                Write(folder, file);
            }

            if (file.Verdicts.TryGetValue(key, out var known))
                return known.Ok ? null : known.Reason;
        }

        Log.Info("Checking the manga models on {Adapter} in a separate process", adapter.Name);
        var timer = Stopwatch.StartNew();
        var outcome = _run(request);
        var problem = Describe(outcome);
        Log.Log(problem is null ? LogLevel.Info : LogLevel.Warn,
            "Manga models on {Adapter}: {Result} after {Ms}ms", adapter.Name, problem ?? "check passed", timer.ElapsedMilliseconds);

        lock (_sync)
        {
            var file = Read(folder);
            file.Verdicts[key] = new GpuVerdict(problem is null, problem, Now());
            Write(folder, file);
        }

        found = true;
        return problem;
    }

    /// <summary>Marks the app's own load of the models as begun, until <see cref="Loaded"/>.</summary>
    internal void Loading(string key, string adapterName)
    {
        if (_folder() is not { } folder) return;
        lock (_sync)
        {
            var file = Read(folder);
            using var self = Process.GetCurrentProcess();
            file.Loading = new GpuLoading(key, adapterName, self.Id, self.StartTime.ToUniversalTime().Ticks);
            Write(folder, file);
        }
    }

    /// <summary>The app's own load has run once, or failed with an error rather than a crash.</summary>
    internal void Loaded()
    {
        if (_folder() is not { } folder) return;
        lock (_sync)
        {
            var file = Read(folder);
            if (file.Loading is null) return;
            file.Loading = null;
            Write(folder, file);
        }
    }

    /// <summary>Clears every verdict, when the models are deleted or downloaded again.</summary>
    internal void Forget()
    {
        if (_folder() is not { } folder) return;
        lock (_sync)
        {
            try
            {
                File.Delete(Path.Combine(folder, FileName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn(ex, "The manga GPU check results could not be cleared");
            }
        }
    }

    /// <summary>What a finished check says: null when the models ran, otherwise why not.</summary>
    internal static string? Describe(GpuCheckOutcome outcome)
    {
        if (outcome.TimedOut)
            return $"the GPU check did not finish within {Timeout.TotalSeconds:F0} seconds";
        if (outcome.StartError is { } start)
            return $"the GPU check could not be started: {start}";
        return outcome.ExitCode switch
        {
            0 => null,
            ReportedFailure => string.IsNullOrWhiteSpace(outcome.Message)
                ? "the GPU check failed"
                : $"the GPU check failed: {outcome.Message.Trim()}",
            var code => $"the models crashed the GPU check process (exit code 0x{code:X8})",
        };
    }

    private static bool IsRunning(GpuLoading loading)
    {
        try
        {
            using var process = Process.GetProcessById(loading.ProcessId);
            return process.StartTime.ToUniversalTime().Ticks == loading.ProcessStart;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
                                       System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string Now() => DateTime.UtcNow.ToString("o");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static GpuCheckFile Read(string folder)
    {
        try
        {
            var path = Path.Combine(folder, FileName);
            if (File.Exists(path) &&
                JsonSerializer.Deserialize<GpuCheckFile>(File.ReadAllText(path), Json) is { } file)
            {
                file.Verdicts ??= [];
                return file;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn(ex, "The manga GPU check results could not be read");
        }

        return new GpuCheckFile();
    }

    private static void Write(string folder, GpuCheckFile file)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, FileName);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(file, Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(ex, "The manga GPU check results could not be saved");
        }
    }

    /// <summary>Starts this executable in check mode and waits for it.</summary>
    private static GpuCheckOutcome RunChild(string? exe, GpuCheckRequest request)
    {
        if (exe is null) return new GpuCheckOutcome(-1, null, false, "the executable's path is unknown");

        var work = Path.Combine(Path.GetTempPath(), "OverTranslate-gpu-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var requestPath = Path.Combine(work, "request.json");
            var resultPath = Path.Combine(work, "result.txt");
            File.WriteAllText(requestPath, JsonSerializer.Serialize(request with { ResultPath = resultPath }, Json));

            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            start.ArgumentList.Add(Argument);
            start.ArgumentList.Add(requestPath);

            using var process = Process.Start(start);
            if (process is null) return new GpuCheckOutcome(-1, null, false, "no process was started");
            if (!process.WaitForExit(Timeout))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
                return new GpuCheckOutcome(-1, null, true, null);
            }

            var message = File.Exists(resultPath) ? File.ReadAllText(resultPath) : null;
            return new GpuCheckOutcome(process.ExitCode, message, false, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new GpuCheckOutcome(-1, null, false, ex.Message);
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// The check itself, in the process started with <see cref="Argument"/>: loads the runtime and
    /// the models on the adapter the request names and runs each once. Returns the exit code.
    /// </summary>
    internal static int RunInThisProcess(string requestPath)
    {
        // A crash here is the answer, not something to tell anyone about.
        SetErrorMode(NoGpFaultErrorBox | FailCriticalErrors);

        GpuCheckRequest? request = null;
        try
        {
            request = JsonSerializer.Deserialize<GpuCheckRequest>(File.ReadAllText(requestPath), Json)
                      ?? throw new InvalidDataException("empty request");

            if (DirectMlDevice.Load(request.RuntimePath, new MangaModelFile(
                    "directml", Path.GetFileName(request.RuntimePath), request.RuntimeSize, request.RuntimeSha256)) is { } problem)
                return Report(request, $"DirectML could not be loaded: {problem}");

            var (detector, columns, recognizer) = MangaOcrEngine.OpenOnDirectMl(
                request.Detector, request.Columns, request.Encoder, request.Cross, request.Step, request.Vocabulary,
                request.AdapterIndex);
            using (detector)
            using (columns)
            using (recognizer)
                MangaOcrEngine.RunOnce(detector, columns, recognizer);
            return 0;
        }
        catch (Exception ex)
        {
            return Report(request, MangaOcrEngine.Readable(ex.Message));
        }
    }

    private static int Report(GpuCheckRequest? request, string message)
    {
        try
        {
            if (request?.ResultPath is { } path) File.WriteAllText(path, message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return ReportedFailure;
    }

    private const uint FailCriticalErrors = 0x0001;
    private const uint NoGpFaultErrorBox = 0x0002;

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);
}

/// <summary>What the check process is asked to load: every path in full, nothing read from settings.</summary>
internal sealed record GpuCheckRequest(
    string Key,
    int AdapterIndex,
    string RuntimePath,
    long RuntimeSize,
    string RuntimeSha256,
    string Detector,
    string Columns,
    string Encoder,
    string Cross,
    string Step,
    string Vocabulary,
    string? ResultPath = null);

/// <summary>How the check process ended.</summary>
/// <param name="Message">What it wrote about a failure it could report.</param>
/// <param name="StartError">Why it could not be started, when it could not.</param>
internal readonly record struct GpuCheckOutcome(int ExitCode, string? Message, bool TimedOut, string? StartError);

internal sealed record GpuVerdict(bool Ok, string? Reason, string At);

internal sealed record GpuLoading(string Key, string Adapter, int ProcessId, long ProcessStart);

internal sealed class GpuCheckFile
{
    [JsonPropertyName("verdicts")]
    public Dictionary<string, GpuVerdict> Verdicts { get; set; } = [];

    [JsonPropertyName("loading")]
    public GpuLoading? Loading { get; set; }
}
