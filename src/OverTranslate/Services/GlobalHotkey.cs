using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OverTranslate.Services;

public class GlobalHotkey : IDisposable
{
    private const int WM_HOTKEY = 0x0312;

    /// <summary>
    /// Identifies this registration to Windows, which keys them per window handle.
    /// </summary>
    /// <remarks>
    /// Every instance needs its own: the application registers more than one combination against
    /// the same hidden window, and a shared id would have the second registration refused and the
    /// first one's messages answered by both hooks. The number itself means nothing beyond being
    /// distinct — see the constants below for the ones in use.
    /// </remarks>
    private readonly int _id;

    /// <summary>The screenshot capture shortcut, the application's original and main one.</summary>
    public const int CaptureId = 9001;

    /// <summary>The shortcut that opens the translation window.</summary>
    public const int TranslationWindowId = 9002;

    /// <summary>The 即時翻譯 shortcut: starts framing, then translating, then pauses and resumes (#324).</summary>
    public const int RealtimePauseId = 9004;

    /// <summary>The shortcut that summons 取詞翻譯's popup.</summary>
    public const int QuickLookupId = 9005;

    /// <summary>The shortcut that replaces the selection with its translation.</summary>
    public const int QuickTranslateId = 9006;

    /// <summary>The 原文對照 shortcut, held only while a realtime session is up (#398).</summary>
    public const int RealtimeCompareId = 9007;

    /// <summary>The 隱藏譯文 shortcut, held only while a realtime session is up.</summary>
    public const int RealtimeHideId = 9008;

    /// <summary>The capture toolbar's shortcuts, held only while its toolbar is up (#475).</summary>
    public const int CaptureToggleId = 9009;
    public const int CaptureCopyTextId = 9010;
    public const int CaptureEditSelectionId = 9011;
    public const int CapturePinId = 9012;

    /// <summary>The shortcut that opens the shell on 文字翻譯.</summary>
    public const int TextTranslateId = 9013;

    public GlobalHotkey(int id) => _id = id;

    /// <summary>
    /// Whether Windows accepted the last <see cref="Register"/>. False when another program already
    /// holds the combination, which RegisterHotKey reports by refusing and nothing else.
    /// </summary>
    public bool IsRegistered => _registered;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public event EventHandler? HotkeyPressed;

    private IntPtr _hwnd;
    private HwndSource? _source;
    private bool _registered;

    public void Register(IntPtr hwnd, uint modifiers, uint virtualKey)
    {
        _hwnd = hwnd;
        Unregister();

        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);

        // MOD_NOREPEAT added here rather than stored: it is how the shortcut is registered, not part
        // of what the user chose, and settings.json should go on saying only what they picked.
        // Without it Windows repeats WM_HOTKEY at the keyboard's repeat rate while the key is held,
        // and every one of these shortcuts is a toggle or a session start — held for half a second,
        // a single key would switch the one-shot view back and forth a dozen times.
        _registered = RegisterHotKey(hwnd, _id, modifiers | MOD_NOREPEAT, virtualKey);
    }

    public void Unregister()
    {
        if (_registered)
        {
            UnregisterHotKey(_hwnd, _id);
            _registered = false;
        }
        _source?.RemoveHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == _id)
        {
            // WM_HOTKEY cannot say whether the press was the user's or one this application sent,
            // so presses during and just after a send are dropped — see SyntheticKeyGuard.
            if (SyntheticKeyGuard.Shared.AllowsShortcut($"hotkey {_id}"))
                HotkeyPressed?.Invoke(this, EventArgs.Empty);
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose() => Unregister();

    // Modifier constants for display/recording
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;

    // Registration only, never recorded or displayed: see Register.
    private const uint MOD_NOREPEAT = 0x4000;

    public static string ModifiersToString(uint modifiers)
    {
        var parts = new List<string>();
        if ((modifiers & MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((modifiers & MOD_ALT) != 0) parts.Add("Alt");
        if ((modifiers & MOD_SHIFT) != 0) parts.Add("Shift");
        return string.Join("+", parts);
    }
}
