using OverTranslate.Models;
using OverTranslate.Services;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>
/// The capture toolbar's shortcuts (#475): 顯示譯文 / 原文, 複製譯文 / 原文, 編輯框選範圍 and 貼圖.
/// They follow the rules 原文對照 and 隱藏譯文 do — unset by default, the same refusals, the same
/// priority — and each presses its own button.
/// </summary>
public class CaptureToolbarShortcutsTests
{
    private const uint CtrlAlt = 3;

    public static TheoryData<HotkeyAction> ToolbarActions => new()
    {
        HotkeyAction.CaptureToggle,
        HotkeyAction.CaptureCopyText,
        HotkeyAction.CaptureEditSelection,
        HotkeyAction.CapturePin,
    };

    private static void Set(AppSettings s, HotkeyAction action, uint modifiers, uint key, string display)
    {
        switch (action)
        {
            case HotkeyAction.CaptureToggle:
                s.CaptureToggleHotkeyEnabled = true;
                s.CaptureToggleHotkeyModifiers = modifiers;
                s.CaptureToggleHotkeyVirtualKey = key;
                s.CaptureToggleHotkeyDisplay = display;
                break;
            case HotkeyAction.CaptureCopyText:
                s.CaptureCopyTextHotkeyEnabled = true;
                s.CaptureCopyTextHotkeyModifiers = modifiers;
                s.CaptureCopyTextHotkeyVirtualKey = key;
                s.CaptureCopyTextHotkeyDisplay = display;
                break;
            case HotkeyAction.CaptureEditSelection:
                s.CaptureEditSelectionHotkeyEnabled = true;
                s.CaptureEditSelectionHotkeyModifiers = modifiers;
                s.CaptureEditSelectionHotkeyVirtualKey = key;
                s.CaptureEditSelectionHotkeyDisplay = display;
                break;
            case HotkeyAction.CapturePin:
                s.CapturePinHotkeyEnabled = true;
                s.CapturePinHotkeyModifiers = modifiers;
                s.CapturePinHotkeyVirtualKey = key;
                s.CapturePinHotkeyDisplay = display;
                break;
        }
    }

    private static HotkeyBinding Binding(AppSettings settings, HotkeyAction action) =>
        HotkeyBindings.Resolve(settings).Single(b => b.Action == action);

    [Theory]
    [MemberData(nameof(ToolbarActions))]
    public void StartsUnsetSoTheCardSaysNoShortcutIsSet(HotkeyAction action)
    {
        var settings = new AppSettings();

        Assert.False(Binding(settings, action).Enabled);
        Assert.Equal("", HotkeyBindings.DisplayFor(settings, action));
        // An empty list is what the label card turns into 未設定快捷鍵.
        Assert.Empty(HotkeyBindings.KeysFor(settings, action));
    }

    [Fact]
    public void TheDefaultsLeaveEveryOtherShortcutAsItWas()
    {
        Assert.DoesNotContain(
            HotkeyBindings.Active(new AppSettings()),
            b => b.Action is HotkeyAction.CaptureToggle or HotkeyAction.CaptureCopyText or HotkeyAction.CaptureEditSelection or HotkeyAction.CapturePin);
    }

    [Theory]
    [MemberData(nameof(ToolbarActions))]
    public void ASetShortcutIsLiveAndDrawnKeyByKey(HotkeyAction action)
    {
        var settings = new AppSettings();
        Set(settings, action, CtrlAlt, 0x4A, "Ctrl+Alt+J");

        var binding = Binding(settings, action);

        Assert.True(binding.IsActive);
        Assert.Equal(ShortcutTrigger.Keyboard(CtrlAlt, 0x4A), binding.Trigger);
        Assert.Equal(["Ctrl", "Alt", "J"], HotkeyBindings.KeysFor(settings, action));
    }

    [Theory]
    [MemberData(nameof(ToolbarActions))]
    public void CtrlCIsRefusedHereAsEverywhere(HotkeyAction action)
    {
        var settings = new AppSettings();
        Set(settings, action, GlobalHotkey.MOD_CONTROL, KeyboardInput.VK_C, "Ctrl+C");

        var binding = Binding(settings, action);

        Assert.False(binding.Enabled);
        Assert.True(binding.Refused);
        Assert.Empty(HotkeyBindings.KeysFor(settings, action));
        Assert.Equal("S.Settings.HotkeyCopyRefused", HotkeyBindings.RefusalKey(binding.Trigger));
    }

    [Theory]
    [MemberData(nameof(ToolbarActions))]
    public void ABareTypingKeyIsRefusedAndAFunctionKeyIsNot(HotkeyAction action)
    {
        var letter = new AppSettings();
        Set(letter, action, 0, 0x41, "A");
        Assert.True(Binding(letter, action).Refused);

        var function = new AppSettings();
        Set(function, action, 0, 0x77, "F8");
        Assert.True(Binding(function, action).IsActive);
    }

    [Theory]
    [MemberData(nameof(ToolbarActions))]
    public void ACombinationAnotherShortcutHoldsStaysWithThatOne(HotkeyAction action)
    {
        // Ctrl+Alt+A is 截圖翻譯's default.
        var settings = new AppSettings();
        Set(settings, action, CtrlAlt, 0x41, "Ctrl+Alt+A");

        var binding = Binding(settings, action);

        Assert.Equal(HotkeyAction.Capture, binding.ShadowedBy);
        Assert.False(binding.IsActive);
        Assert.True(Binding(settings, HotkeyAction.Capture).IsActive);
    }

    [Fact]
    public void TheToolbarShortcutsGiveWayToTheRealtimeOnesAndInTheirOwnOrder()
    {
        var settings = new AppSettings
        {
            RealtimeHideHotkeyEnabled = true,
            RealtimeHideHotkeyModifiers = CtrlAlt,
            RealtimeHideHotkeyVirtualKey = 0x48,
            RealtimeHideHotkeyDisplay = "Ctrl+Alt+H",
        };
        Set(settings, HotkeyAction.CaptureToggle, CtrlAlt, 0x48, "Ctrl+Alt+H");
        Set(settings, HotkeyAction.CaptureCopyText, CtrlAlt, 0x4A, "Ctrl+Alt+J");
        Set(settings, HotkeyAction.CaptureEditSelection, CtrlAlt, 0x4A, "Ctrl+Alt+J");

        Assert.Equal(HotkeyAction.RealtimeHide, Binding(settings, HotkeyAction.CaptureToggle).ShadowedBy);
        Assert.True(Binding(settings, HotkeyAction.CaptureCopyText).IsActive);
        Assert.Equal(HotkeyAction.CaptureCopyText, Binding(settings, HotkeyAction.CaptureEditSelection).ShadowedBy);
    }

    [Fact]
    public void AMouseButtonIsAccepted()
    {
        var settings = new AppSettings
        {
            CaptureToggleHotkeyEnabled = true,
            CaptureToggleHotkeyInputKind = ShortcutInputKind.MouseX2,
            CaptureToggleHotkeyDisplay = "X2",
        };

        var binding = Binding(settings, HotkeyAction.CaptureToggle);

        Assert.True(binding.IsActive);
        Assert.Equal(ShortcutTrigger.Mouse(ShortcutInputKind.MouseX2), binding.Trigger);
    }

    [Fact]
    public void MissingFromAnOlderFileTheyArriveUnset()
    {
        var settings = SettingsService.Parse("""{"Theme":"Light"}""");

        Assert.False(settings.CaptureToggleHotkeyEnabled);
        Assert.False(settings.CaptureCopyTextHotkeyEnabled);
        Assert.False(settings.CaptureEditSelectionHotkeyEnabled);
        Assert.False(settings.CapturePinHotkeyEnabled);
        Assert.Equal("", settings.CaptureToggleHotkeyDisplay);
        Assert.Equal("", settings.CaptureCopyTextHotkeyDisplay);
        Assert.Equal("", settings.CaptureEditSelectionHotkeyDisplay);
        Assert.Equal("", settings.CapturePinHotkeyDisplay);
    }

    [Fact]
    public void ARecordedShortcutIsReadBack()
    {
        var settings = SettingsService.Parse("""
            {
              "CaptureCopyTextHotkeyEnabled": true,
              "CaptureCopyTextHotkeyModifiers": 3,
              "CaptureCopyTextHotkeyVirtualKey": 74,
              "CaptureCopyTextHotkeyDisplay": "Ctrl+Alt+J"
            }
            """);

        var binding = Binding(settings, HotkeyAction.CaptureCopyText);
        Assert.True(binding.IsActive);
        Assert.Equal(ShortcutTrigger.Keyboard(CtrlAlt, 0x4A), binding.Trigger);
    }

    private sealed class FakeToolbar : ICaptureToolbarButtons
    {
        public List<string> Pressed { get; } = [];
        public void RequestToggleBubbles() => Pressed.Add("toggle");
        public void RequestCopyText() => Pressed.Add("copy");
        public void RequestEditSelection() => Pressed.Add("edit");
        public void RequestPinScreenshot() => Pressed.Add("pin");
    }

    [Theory]
    [InlineData(HotkeyAction.CaptureToggle, "toggle")]
    [InlineData(HotkeyAction.CaptureCopyText, "copy")]
    [InlineData(HotkeyAction.CaptureEditSelection, "edit")]
    [InlineData(HotkeyAction.CapturePin, "pin")]
    public void EachShortcutPressesItsOwnButton(HotkeyAction action, string button)
    {
        var toolbar = new FakeToolbar();

        Assert.True(CaptureToolbarShortcuts.Press(action, toolbar));
        Assert.Equal([button], toolbar.Pressed);
    }

    [Theory]
    [MemberData(nameof(ToolbarActions))]
    public void WithNoToolbarUpAPressDoesNothing(HotkeyAction action)
    {
        Assert.False(CaptureToolbarShortcuts.Press(action, null));
    }

    [Theory]
    [InlineData(HotkeyAction.Capture)]
    [InlineData(HotkeyAction.RealtimeHide)]
    public void AnotherShortcutPressesNothingOnTheToolbar(HotkeyAction action)
    {
        var toolbar = new FakeToolbar();

        Assert.False(CaptureToolbarShortcuts.Press(action, toolbar));
        Assert.Empty(toolbar.Pressed);
    }
}
