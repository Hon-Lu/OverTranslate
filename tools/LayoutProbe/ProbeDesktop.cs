using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace LayoutProbe;

// STA initialization can already own windows, so attach at process creation. The child
// shares the console, never the user's desktop. No screen captures or simulated input.
internal static class ProbeDesktop
{
    private const string Marker = "LAYOUTPROBE_DESKTOP";

    public static bool IsWorker()
    {
        if (Environment.GetEnvironmentVariable(Marker) is not { } name) return false;
        var actual = new StringBuilder(128);
        const int UoiName = 2;
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), UoiName, actual,
                actual.Capacity * sizeof(char), out _) ||
            !name.StartsWith("LayoutProbe-", StringComparison.Ordinal) || actual.ToString() != name)
            throw new InvalidOperationException("The probe did not start on its private desktop.");
        return true;
    }

    public static int Launch()
    {
        string name = $"LayoutProbe-{Guid.NewGuid():N}";
        var desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x1ff, IntPtr.Zero);
        if (desktop == IntPtr.Zero) throw new Win32Exception();
        try
        {
            Environment.SetEnvironmentVariable(Marker, name);
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = name };
            if (!CreateProcess(Environment.ProcessPath!, new StringBuilder(Environment.CommandLine),
                    IntPtr.Zero, IntPtr.Zero, true, 0, IntPtr.Zero, null, ref startup, out var child))
                throw new Win32Exception();
            try
            {
                if (WaitForSingleObject(child.Process, 180_000) != 0)
                {
                    TerminateProcess(child.Process, 1);
                    throw new TimeoutException("UI probe timed out.");
                }
                if (!GetExitCodeProcess(child.Process, out int code)) throw new Win32Exception();
                return code;
            }
            finally
            {
                CloseHandle(child.Thread);
                CloseHandle(child.Process);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(Marker, null);
            CloseDesktop(desktop);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public string Desktop;
        public IntPtr Title;
        public int X, Y, Width, Height, XChars, YChars, Attributes, Flags;
        public short Show, ReservedSize;
        public IntPtr ReservedData, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChildInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, int access, IntPtr security);
    [DllImport("user32")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32")] private static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int size, out int needed);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string path, StringBuilder command, IntPtr processAttrs, IntPtr threadAttrs,
        bool inherit, int flags, IntPtr environment, string? directory, ref StartupInfo startup, out ChildInfo child);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32")] private static extern int WaitForSingleObject(IntPtr handle, uint timeout);
    [DllImport("kernel32")] private static extern bool TerminateProcess(IntPtr handle, int code);
    [DllImport("kernel32", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr handle, out int code);
    [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr handle);
}
