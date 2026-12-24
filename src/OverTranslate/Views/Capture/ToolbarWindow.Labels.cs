using OverTranslate.Services;

namespace OverTranslate.Views.Capture;

/// <summary>
/// Which of the bar's buttons the label card names, and what it says about each — the card itself
/// is <see cref="Controls.ToolbarLabel"/>.
/// </summary>
/// <remarks>
/// The card grows away from the selection — under the bar when the bar is under the selection, over
/// it when the bar sits above — so it never lands on the text being read.
/// </remarks>
public partial class ToolbarWindow
{
    // Set where the bar is placed: whether it ended up above the selection.
    private bool _labelsPreferAbove;

    // A completed translation can have every group filtered out. Ask what the screenshot
    // will actually include when the card opens, including after the filter changes.
    internal Func<bool>? ScreenshotHasTranslation { get; init; }

    private void InitializeLabels()
    {
        Labels.Attach(this, BarSurface);
        Labels.PrefersAbove = () => _labelsPreferAbove;

        Labels.Add(TtsBtn, () => LocalizationService.Get(_isSpeaking ? "S.Toolbar.SpeakStopLabel" : "S.Toolbar.Speak"));
        Labels.Add(SwapBtn, () => LocalizationService.Get("S.Toolbar.Swap"));
        // The name is on the half that is not chosen and gone from the one that is, so the card is
        // where the chosen half says what it is — and the hints the picker's list used to carry.
        Labels.Add(HorizontalSeg,
            () => LocalizationService.Get("S.Toolbar.DirectionHorizontal"),
            () => LocalizationService.Get("S.Toolbar.DirectionHorizontalHint"));
        Labels.Add(VerticalSeg,
            () => LocalizationService.Get("S.Toolbar.DirectionVertical"),
            () => LocalizationService.Get("S.Toolbar.DirectionVerticalHint"));
        // The three with a shortcut of their own (#475) carry its keys, or 未設定快捷鍵 for the
        // reader to find, as the realtime bar's 原文對照 and 隱藏譯文 do. Read at each showing, so a
        // shortcut set mid-capture is what the next card says.
        Labels.Add(EditSelectionBtn,
            () => LocalizationService.Get("S.Toolbar.EditSelection"),
            () => LocalizationService.Get("S.Toolbar.EditSelectionHint"),
            () => KeysFor(HotkeyAction.CaptureEditSelection));
        Labels.Add(ToggleBtn,
            () => LocalizationService.Get(_bubblesVisible ? "S.Toolbar.ShowSource" : "S.Toolbar.ShowTranslation"),
            () => LocalizationService.Get(_bubblesVisible ? "S.Toolbar.ShowSourceHint" : "S.Toolbar.ShowTranslationHint"),
            () => KeysFor(HotkeyAction.CaptureToggle));
        Labels.Add(CopyTextBtn,
            () => LocalizationService.Get(CopiesTranslation() ? "S.Toolbar.CopyTranslation" : "S.Toolbar.CopyText"),
            () => LocalizationService.Get(CopiesTranslation() ? "S.Toolbar.CopyTranslationHint" : "S.Toolbar.CopyTextHint"),
            () => KeysFor(HotkeyAction.CaptureCopyText));
        Labels.Add(AnnotateBtn, () => LocalizationService.Get("S.Toolbar.Annotate"));
        // Ctrl+C on the card while Ctrl+C 複製截圖 is on (#445): the one place that says the key now
        // takes a screenshot, so whoever turned it on and forgot is told where they are looking.
        // Off, no line at all — not 未設定, which would offer a shortcut nobody asked for. Read at each
        // showing, so the switch flipped in the menu is what the next card says.
        Labels.Add(CopyShotBtn,
            () => LocalizationService.Get("S.Toolbar.Screenshot"),
            () => ResolveScreenshotHint(_hasTranslated && ToggleBtn.IsEnabled,
                ScreenshotHasTranslation?.Invoke() ?? _bubblesVisible),
            () => SettingsService.Instance.Current.Capture.CopyOnCtrlC ? CopyShortcutKeys : null);
        Labels.Add(PinShotBtn,
            () => LocalizationService.Get("S.Toolbar.PinScreenshot"),
            () => LocalizationService.Get("S.Toolbar.PinScreenshotHint"),
            () => KeysFor(HotkeyAction.CapturePin));
        Labels.Add(OpenWindowBtn, () => LocalizationService.Get("S.Toolbar.OpenWindow"));
        Labels.Add(MoreBtn,
            () => LocalizationService.Get("S.Shell.Settings"),
            () => LocalizationService.Get("S.Toolbar.SettingsHint"));
        Labels.Add(CloseBtn, () => LocalizationService.Get("S.Toolbar.Close"));
    }

    // Before the first translation the bubbles default to visible. Only suggest the switch
    // while there is a translation and the user can actually press it.
    internal static string ResolveScreenshotHint(bool canToggle, bool bubblesVisible)
    {
        if (!canToggle) return LocalizationService.Get("S.Toolbar.ScreenshotHint");
        return bubblesVisible
            ? LocalizationService.Format("S.Toolbar.ScreenshotTranslationHint", LocalizationService.Get("S.Toolbar.ShowSource"))
            : LocalizationService.Get("S.Toolbar.ScreenshotSourceHint");
    }

    private static readonly string[] CopyShortcutKeys = ["Ctrl", "C"];

    private static IReadOnlyList<string> KeysFor(HotkeyAction action) =>
        HotkeyBindings.KeysFor(SettingsService.Instance.Current, action);

    private bool CopiesTranslation() =>
        ResolveCopyTextKind(_hasTranslated, _bubblesVisible) == CopyTextKind.Translation;
}
