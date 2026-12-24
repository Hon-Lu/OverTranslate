namespace OverTranslate.Services;

/// <summary>The capture toolbar's buttons that have a shortcut of their own (#475).</summary>
/// <remarks>
/// Each presses its button only if the button can be pressed right now, and otherwise does nothing:
/// the key is the button, not a second way round it.
/// </remarks>
public interface ICaptureToolbarButtons
{
    /// <summary>顯示譯文 / 顯示原文.</summary>
    void RequestToggleBubbles();

    /// <summary>複製譯文 / 複製文字.</summary>
    void RequestCopyText();

    /// <summary>編輯框選範圍, the half beside 重新翻譯.</summary>
    void RequestEditSelection();

    /// <summary>貼圖: pin the selection on the desktop.</summary>
    void RequestPinScreenshot();
}

/// <summary>
/// Which toolbar button each capture toolbar shortcut presses (#475).
/// </summary>
public static class CaptureToolbarShortcuts
{
    /// <summary>
    /// Presses the button <paramref name="action"/> belongs to on <paramref name="toolbar"/>.
    /// </summary>
    /// <returns>
    /// False when there is no toolbar to press it on, or the action is not one of the toolbar's —
    /// a mouse or controller button is observed whether or not a capture is up.
    /// </returns>
    public static bool Press(HotkeyAction action, ICaptureToolbarButtons? toolbar)
    {
        if (toolbar is null) return false;
        switch (action)
        {
            case HotkeyAction.CaptureToggle:
                toolbar.RequestToggleBubbles();
                return true;
            case HotkeyAction.CaptureCopyText:
                toolbar.RequestCopyText();
                return true;
            case HotkeyAction.CaptureEditSelection:
                toolbar.RequestEditSelection();
                return true;
            case HotkeyAction.CapturePin:
                toolbar.RequestPinScreenshot();
                return true;
            default:
                return false;
        }
    }
}
