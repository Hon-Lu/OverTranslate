using System.Drawing;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Views.Capture;
using OverTranslate.Views.Pin;
using Xunit;

namespace OverTranslate.Tests;

public class DesktopPictureTests
{
    [Theory]
    [InlineData(0, 0, 1920, 1040, 1919, 1040, 1)]
    [InlineData(-1920, -200, 1920, 1080, 640, 480, 2)]
    [InlineData(0, -1080, 1920, 1040, 16000, 800, 1)]
    [InlineData(1920, 0, 1080, 1880, 1, 6000, 2)]
    [InlineData(0, 20, 1024, 710, 1, 1, 1)]
    public void EdgesAreReachableWithoutLettingAnImageEscape(
        int x, int y, int width, int height, int w, int h, int border)
    {
        var work = new Rectangle(x, y, width, height);
        var pixels = new Size(w, h);
        var fit = PinLayout.Fit(pixels, work, border);
        foreach (var requested in new[] { .01, .25, 1, 1.1, 4, 9 })
        {
            var scale = PinLayout.ClampScale(requested, fit);
            Assert.InRange(scale, Math.Min(.25, fit), Math.Min(fit, 4));
            var top = PinLayout.Place(pixels, work, border, scale, new Point(-30000, -30000));
            var bottom = PinLayout.Place(pixels, work, border, scale, new Point(30000, 30000));
            Assert.True(work.Contains(top));
            Assert.True(work.Contains(bottom));
            Assert.Equal(work.Location, top.Location);
            Assert.Equal(work.Right, bottom.Right);
            Assert.Equal(work.Bottom, bottom.Bottom);
            Assert.Equal(top.Size, bottom.Size);
        }
    }

    [Fact]
    public void AOneToOneImageKeepsPhysicalCoordinatesWhenOnlyTheBorderDpiChanges()
    {
        var work = new Rectangle(1920, -80, 2560, 1400);
        var origin = new Point(2300, 85);
        var placed = PinLayout.Place(new Size(800, 600), work, 2, 1, origin);
        Assert.Equal(new Rectangle(2300, 85, 804, 604), placed);
        var cursor = new Point(2501, 236);
        var zoom = PinLayout.KeepAnchor(placed, new Size(1608, 1208), cursor);
        Assert.Equal(new Point(2099, -66), zoom);
    }

    [Theory]
    [InlineData(450, 120, 1, true, true, true)]
    [InlineData(134, 48, 1, true, true, true)]
    [InlineData(150, 80, 1.5, true, false, true)]
    [InlineData(150, 80, 1.5, false, true, true)]
    [InlineData(130, 100, 2, true, false, false)]
    [InlineData(800, 23, 1.25, true, false, false)]
    [InlineData(16, 80, 2, false, false, false)]
    public void CompactControlsStayInsideThePicture(
        int w, int h, double dpi, bool translated, bool full, bool close)
    {
        var bar = PinLayout.Toolbar(new Size(w, h), dpi, translated);
        Assert.Equal(full, bar.Full);
        Assert.Equal(close, bar.Close);
        int width = full ? translated ? 122 : 94 : close ? 66 : 36;
        Assert.True(Math.Round((width * bar.Scale + bar.Edge) * dpi) <= w);
        Assert.True(Math.Round((36 * bar.Scale + bar.Edge) * dpi) <= h);
    }

    [Theory]
    [InlineData(1060, 1024)]
    [InlineData(1090, 768)]
    [InlineData(1040, 1920)]
    public void CaptureControlsFitWithShadowAndScreenMargins(double surface, double work)
    {
        var visible = Math.Min(surface, ToolbarWindow.MaxBarWidth(work));
        Assert.True(visible + 32 <= work);
        Assert.Equal(work >= surface + 32, visible == surface);
    }

    [Theory]
    [InlineData(-1, .2)]
    [InlineData(0, .2)]
    [InlineData(.19, .2)]
    [InlineData(.2, .2)]
    [InlineData(.75, .75)]
    [InlineData(2, 1)]
    public void ATransparentPictureAlwaysRemainsFindable(double requested, double expected) =>
        Assert.Equal(expected, PinLayout.ClampOpacity(requested));

    [Fact]
    public void WheelAccumulatesPartialNotchesIndependentlyAndHandlesMultipleNotches()
    {
        var wheel = new PinWheel();
        Assert.Equal(0, wheel.Notches(30, false));
        Assert.Equal(0, wheel.Notches(90, true));
        Assert.Equal(0, wheel.Notches(60, false));
        Assert.Equal(1, wheel.Notches(30, false));
        Assert.Equal(1, wheel.Notches(30, true));
        Assert.Equal(-2, wheel.Notches(-240, true));
        Assert.Equal(2, wheel.Notches(240, false));
    }

    [Fact]
    public void BothCloseControlsNeedTheSameButtonBeforeTheExactDeadline()
    {
        var guard = new PinCloseGuard();
        Assert.True(guard.Request(PinCloseSource.Toolbar, 10));
        guard.Enabled = true;
        Assert.False(guard.Request(PinCloseSource.Toolbar, 10));
        Assert.False(guard.Request(PinCloseSource.Menu, 20));
        Assert.Equal(PinCloseSource.Menu, guard.Pending(3019));
        Assert.Null(guard.Pending(3020));
        Assert.False(guard.Request(PinCloseSource.Menu, 3020));
        Assert.True(guard.Request(PinCloseSource.Menu, 6019));
        guard.Cancel();
        Assert.False(guard.Request(PinCloseSource.Toolbar, 7000));
        Assert.False(guard.Request(PinCloseSource.Escape, 7010));
        Assert.Null(guard.Pending(7010));
        Assert.False(guard.Request(PinCloseSource.Toolbar, 7020));
        Assert.True(guard.Request(PinCloseSource.Toolbar, 7030));
    }

    [Fact]
    public void TheSixthPictureIsRefusedWithoutReplacingAnExistingPicture()
    {
        const long uhd = 3840L * 2160;
        Assert.Null(PinBoard.Limit(4, 8 * uhd, uhd, true));
        Assert.Equal("S.Pin.Limit", PinBoard.Limit(5, 10 * uhd, 1, false));
        Assert.Null(PinBoard.Limit(1, PinBoard.PixelBudget - uhd, uhd, false));
        Assert.Equal("S.Pin.TooLarge", PinBoard.Limit(1, PinBoard.PixelBudget - uhd, uhd, true));
    }

    [Fact]
    public void CaptureCopyOnlyReservesCtrlCCForTheCaptureToolbar()
    {
        var s = new AppSettings
        {
            CapturePinHotkeyEnabled = true,
            CapturePinHotkeyInputKind = ShortcutInputKind.CtrlCC,
            QuickLookupHotkeyEnabled = false,
        };
        HotkeyBinding Pin() => HotkeyBindings.Resolve(s).Single(b => b.Action == HotkeyAction.CapturePin);
        Assert.True(Pin().IsActive);
        s.Capture.CopyOnCtrlC = true;
        Assert.True(Pin().Refused);
        Assert.False(Pin().IsActive);
        Assert.False(HotkeyBindings.UsesCaptureCopy(HotkeyAction.QuickLookup, Pin().Trigger));
        Assert.False(HotkeyBindings.UsesCaptureCopy(HotkeyAction.CapturePin, ShortcutTrigger.Keyboard(0, 0x77)));
        s.Capture.CopyOnCtrlC = false;
        Assert.True(Pin().IsActive);
    }
}
