using System.Runtime.InteropServices;
using System.Windows.Interop;
using OverTranslate.Services;

namespace OverTranslate.Views.Realtime;

/// <summary>
/// Prevents activation of a display-only block on older versions of Windows where
/// WS_EX_NOACTIVATE also prevents Graphics Capture from opening it (#486).
/// </summary>
internal static class RealtimeBlockActivation
{
    private const int WH_CBT = 5;
    private const int HCBT_MINMAX = 1;
    private const int HCBT_DESTROYWND = 4;
    private const int HCBT_ACTIVATE = 5;
    private const int SW_SHOWMINIMIZED = 2;
    private const int SW_MINIMIZE = 6;
    private const int SW_SHOWMINNOACTIVE = 7;
    private const int SW_FORCEMINIMIZE = 11;

    // One hook per UI thread, only for the lifetime of its blocks. Keep the callback
    // rooted even while a block is being rebuilt or the dispatcher is shutting down.
    private static readonly HookProc Callback = OnCbtEvent;
    [ThreadStatic] private static Dictionary<nint, RealtimeBlockWindow>? _blocks;
    [ThreadStatic] private static nint _hook;

    internal static bool IsGuarded(nint hwnd) => _blocks?.ContainsKey(hwnd) == true;

    internal static bool TryInstall(RealtimeBlockWindow block)
    {
        var hwnd = new WindowInteropHelper(block).Handle;
        if (hwnd == 0) return false;
        if (IsGuarded(hwnd)) return true;
        if (_hook == 0)
        {
            _hook = SetWindowsHookEx(WH_CBT, Callback, 0, GetCurrentThreadId());
            if (_hook == 0) return false;
        }

        (_blocks ??= []).Add(hwnd, block);
        block.Closed += (_, _) =>
        {
            _blocks.Remove(hwnd);
            if (_blocks.Count != 0) return;
            UnhookWindowsHookEx(_hook);
            _hook = 0;
        };
        return true;
    }

    // Windows chooses the next foreground window during a close/minimize.
    // If that happens on this thread, a veto can leave no foreground window
    // even when a game is available. Let Windows skip the blocks up front.
    internal static void SkipDuringHandoff()
    {
        if (_blocks == null) return;
        foreach (var (handle, block) in _blocks.ToArray())
        {
            if (WindowStyles.IsNoActivate(handle)) continue;

            WindowStyles.SetNoActivate(block, true);
            // Undo the temporary style as soon as the current native call returns.
            block.Dispatcher.InvokeAsync(() =>
            {
                if (_blocks?.GetValueOrDefault(handle) == block)
                    WindowStyles.SetNoActivate(block, false);
            });
        }
    }

    private static nint OnCbtEvent(int code, nint hwnd, nint data)
    {
        var minimizing = code == HCBT_MINMAX && (data.ToInt64() & 0xffff) is
            SW_SHOWMINIMIZED or SW_MINIMIZE or SW_SHOWMINNOACTIVE or SW_FORCEMINIMIZE;
        if ((code == HCBT_DESTROYWND || minimizing) && !IsGuarded(hwnd) &&
            hwnd == GetActiveWindow() && hwnd == GetForegroundWindow())
            SkipDuringHandoff();

        if (code != HCBT_ACTIVATE || !IsGuarded(hwnd))
            return CallNextHookEx(0, code, hwnd, data);

        // When the last ordinary window is minimized or closed, Windows can pick
        // the block next. Vetoing that alone leaves the foreground empty, or on
        // our non-activating control bar after resuming from a screenshot.
        var foreground = GetForegroundWindow();
        if (foreground == 0 ||
            (foreground == GetActiveWindow() && WindowStyles.IsNoActivate(foreground) &&
             HwndSource.FromHwnd(foreground)?.RootVisual is RealtimeControlWindow))
        {
            var taskbar = FindWindow("Shell_TrayWnd", null);
            if (taskbar != 0 && GetForegroundWindow() == foreground)
                SetForegroundWindow(taskbar);
        }

        return 1;
    }

    private delegate nint HookProc(int code, nint hwnd, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SetWindowsHookEx(int idHook, HookProc callback, nint module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint GetActiveWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);
}
