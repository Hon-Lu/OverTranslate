using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace OverTranslate.Services.Ocr.Manga;

/// <summary>
/// How the manga models run when they run on the CPU: few threads, below normal priority, and no
/// spinning between runs — so a page read in the background does not take the machine from the
/// game or video it is read over.
/// </summary>
/// <remarks>
/// <para>MEASURED on a Ryzen 7 3700X (#454, 12/4) against a synthetic 60fps load: four threads
/// read a whole page in 2.0s against 1.6s for ONNX Runtime's default of one per core, and slowed the
/// load's slowest frames half as much; two threads were 3.4s a page. Spinning between runs cost the
/// load more than it bought the page; below normal priority changed the page's time by under 10%.</para>
///
/// <para>The fp16 files the GPU uses are the ones run here too. fp32 copies read the same text
/// about 16% faster on the CPU (2.3s a page against 1.9), which is not worth a second download
/// twice the size.</para>
/// </remarks>
internal static class MangaCpu
{
    private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>Threads each session runs on: half the logical processors, at least one, at most four.</summary>
    internal static int Threads(int logicalProcessors) => Math.Min(4, Math.Max(1, logicalProcessors / 2));

    internal static SessionOptions Options()
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Threads(Environment.ProcessorCount),
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return options;
    }

    /// <summary>The ids of the process's threads now, to tell afterwards which ones a load started.</summary>
    internal static HashSet<int> ThreadIds()
    {
        using var process = Process.GetCurrentProcess();
        return [.. process.Threads.Cast<ProcessThread>().Select(thread => thread.Id)];
    }

    /// <summary>
    /// Puts the threads ONNX Runtime started since <paramref name="before"/> — the pools of the
    /// sessions made meanwhile — below normal priority, and says how many: all
    /// <paramref name="expected"/> of them, or none when that is not how many were found.
    /// </summary>
    /// <remarks>
    /// <para>ONNX Runtime has no setting for its threads' priority. They are told from the threads
    /// .NET started meanwhile by where they begin: a std::thread begins in the C runtime's
    /// thread_start, in ucrtbase.dll as onnxruntime.dll is built (MEASURED: three threads a
    /// session at four threads, all there), while .NET's own begin in coreclr.dll. onnxruntime.dll
    /// itself is counted too, for a build with the C runtime linked in.</para>
    ///
    /// <para>Only threads that appeared while the sessions were made, and only when there are as
    /// many as the pools hold: a realtime session starting at the same moment starts native threads
    /// of its own that begin in the same place (MEASURED: 24 found for 15), and lowering those would
    /// slow what they do. A count that does not match lowers nothing, and the load says so.</para>
    /// </remarks>
    internal static int LowerNewRuntimeThreads(HashSet<int> before, int expected)
    {
        var ranges = new List<(ulong Start, ulong End)>();
        foreach (var name in new[] { "ucrtbase.dll", "onnxruntime.dll" })
        {
            var module = GetModuleHandleW(name);
            if (module != IntPtr.Zero && GetModuleInformation(GetCurrentProcess(), module, out var info, Marshal.SizeOf<ModuleInfo>()))
                ranges.Add(((ulong)info.BaseOfDll, (ulong)info.BaseOfDll + info.SizeOfImage));
        }
        if (ranges.Count == 0) return 0;

        var found = new List<IntPtr>();
        try
        {
            using var process = Process.GetCurrentProcess();
            foreach (ProcessThread thread in process.Threads)
            {
                if (before.Contains(thread.Id)) continue;
                var handle = OpenThread(ThreadQueryInformation | ThreadSetInformation, false, (uint)thread.Id);
                if (handle == IntPtr.Zero) continue;
                if (NtQueryInformationThread(handle, ThreadQuerySetWin32StartAddress, out var address, IntPtr.Size, IntPtr.Zero) == 0 &&
                    ranges.Any(range => (ulong)address >= range.Start && (ulong)address < range.End))
                    found.Add(handle);
                else
                    CloseHandle(handle);
            }

            if (found.Count != expected)
            {
                Log.Info("ONNX Runtime threads left at normal priority: {Found} started, {Expected} expected", found.Count, expected);
                return 0;
            }

            return found.Count(handle => SetThreadPriority(handle, ThreadPriorityBelowNormal));
        }
        finally
        {
            foreach (var handle in found) CloseHandle(handle);
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> with the calling thread below normal priority, as ONNX Runtime's
    /// own threads are: it is one of the threads a run is spread over.
    /// </summary>
    internal static T Below<T>(Func<T> work)
    {
        var thread = Thread.CurrentThread;
        var was = thread.Priority;
        try
        {
            thread.Priority = ThreadPriority.BelowNormal;
        }
        catch (Exception ex) when (ex is ThreadStateException or System.Security.SecurityException)
        {
            Log.Debug(ex, "Could not lower the reading thread's priority");
        }

        try
        {
            return work();
        }
        finally
        {
            try
            {
                thread.Priority = was;
            }
            catch (Exception ex) when (ex is ThreadStateException or System.Security.SecurityException)
            {
                Log.Debug(ex, "Could not restore the reading thread's priority");
            }
        }
    }

    private const uint ThreadQueryInformation = 0x0040;
    private const uint ThreadSetInformation = 0x0020;
    private const int ThreadQuerySetWin32StartAddress = 9;
    private const int ThreadPriorityBelowNormal = -1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ModuleInfo
    {
        public IntPtr BaseOfDll;
        public uint SizeOfImage;
        public IntPtr EntryPoint;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string moduleName);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetModuleInformation(IntPtr process, IntPtr module, out ModuleInfo info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadPriority(IntPtr thread, int priority);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationThread(IntPtr thread, int informationClass, out IntPtr information, int length, IntPtr returnLength);
}
