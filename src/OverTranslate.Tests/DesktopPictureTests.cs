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

    [Theory]
    [InlineData(1)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2)]
    public void PictureListStaysWithinWorkAreaOnEitherSideOfTheScreen(double dpi)
    {
        var work = new Rectangle(-1600, -300, 1600, 880);
        int Px(int n) => (int)Math.Ceiling(n * dpi);
        foreach (bool rtl in new[] { true, false })
        foreach (int n in Enumerable.Range(1, PinBoard.Capacity))
        {
            var size = new Size(Px(274), Px(50 + 54 * n));
            foreach (var a in new[] { work.Location, new Point(work.Right - 10, work.Bottom + 4), new Point(-810, 40) })
            {
                var entry = new Rectangle(a, new Size(60, 30));
                var list = new Rectangle(PinListWindow.Place(entry, size, work, rtl, Px(4)), size);
                Assert.True(work.Contains(list));
                if (a.X == -810)
                    Assert.Equal(rtl ? entry.Left - Px(4) : entry.Right + Px(4), rtl ? list.Right : list.Left);
            }
        }
    }

    [Fact]
    public void ADoublePressUsesDownTimeAndPositionAcrossTheClockRollover()
    {
        var first = new Point(900, 400);
        var button = new Rectangle(884, 384, 32, 32);
        var neighbour = new Point(900, 470);
        int time = int.MaxValue - 10;
        int next = unchecked(time + 25);
        Assert.True(PinListWindow.IsRepeatPress(time, first, button, next, first));
        Assert.False(PinListWindow.IsRepeatPress(time, first, button, next, neighbour));
        Assert.False(PinListWindow.IsRepeatPress(time, first, button,
            unchecked(time + System.Windows.Forms.SystemInformation.DoubleClickTime + 1), first));
    }

    [Theory]
    [InlineData(1097, 892, true)]  // press
    [InlineData(1105, 892, true)]  // release after sliding eight pixels
    [InlineData(1078, 873, true)]  // another point on the same button
    [InlineData(1097, 825, false)] // deliberately click on a different row
    public void ARowMovingIntoThePreviousButtonDoesNotReceiveASecondClick(int x, int y, bool suppress)
    {
        var previous = new Rectangle(1077, 872, 40, 40);
        var down = new Point(1097, 892);
        Assert.Equal(suppress, PinListWindow.IsRepeatPress(20, down, previous, 45, new Point(x, y)));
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
    [InlineData(1, 42)]
    [InlineData(1.25, 53)]
    [InlineData(1.5, 63)]
    [InlineData(1.75, 74)]
    [InlineData(2, 84)]
    public void PinningNeedsBothSidesToFitTheCompactToolbar(double dpi, int minimum)
    {
        var work = new Rectangle(-1920, 0, 1920, 1040);
        int? Required(int w, int h) => PinLayout.RequiredSelectionSide(new Size(w, h), work, dpi);
        Assert.Equal(minimum, Required(minimum - 1, 240));
        Assert.Equal(minimum, Required(240, minimum - 1));
        Assert.Equal(minimum, Required(minimum - 1, minimum - 1));
        Assert.Null(Required(minimum, minimum));
        Assert.Null(Required(115, 90));
        Assert.Null(Required(640, 360));

        var bounds = PinLayout.Place(new Size(minimum, minimum), work, PinLayout.FrameWidth(dpi), 1, work.Location);
        var bar = PinLayout.Toolbar(bounds.Size, dpi, true);
        Assert.False(bar.Full);
        Assert.False(bar.Close);
        Assert.Equal(3, bar.Edge);
        Assert.Equal(1, bar.Scale);
    }

    [Theory]
    [InlineData(1, 83)]
    [InlineData(1.25, 106)]
    public void ALongSelectionUsesTheRoundedSizeAfterFittingTheWorkArea(double dpi, int minimum)
    {
        var work = new Rectangle(0, 0, 1002, 1002);
        Assert.Equal(minimum, PinLayout.RequiredSelectionSide(new Size(2000, minimum - 1), work, dpi));
        Assert.Equal(minimum, PinLayout.RequiredSelectionSide(new Size(minimum - 1, 2000), work, dpi));
        Assert.Null(PinLayout.RequiredSelectionSide(new Size(2000, minimum), work, dpi));
        Assert.Null(PinLayout.RequiredSelectionSide(new Size(minimum, 2000), work, dpi));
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
    [InlineData(0, 0, 1920, 1040, 800, 25, 1, 246, 169, 676, 66)]
    [InlineData(0, 0, 1920, 1040, 0, 1004, 1, 246, 200, 0, 799)]
    [InlineData(-1920, -160, 1920, 1040, -1920, -160, 1.5, 369, 300, -1920, -98)]
    [InlineData(1920, 0, 1920, 1080, 3500, 970, 2, 768, 448, 2976, 512)]
    [InlineData(0, 0, 800, 300, 600, 130, 1, 246, 200, 349, 100)]
    [InlineData(0, 0, 800, 300, 0, 130, 1, 246, 200, 127, 100)]
    public void MenuStaysOnTheOpeningMonitorAndAvoidsTheBar(
        int x, int y, int width, int height, int left, int top, double dpi,
        int menuWidth, int menuHeight, int expectedLeft, int expectedTop)
    {
        var work = new Rectangle(x, y, width, height);
        var bar = new Rectangle(left, top, (int)(122 * dpi), (int)(36 * dpi));
        var size = new Size(menuWidth, menuHeight);
        var menu = new Rectangle(PinLayout.Menu(bar, work, size, dpi), size);
        Assert.Equal(new Point(expectedLeft, expectedTop), menu.Location);
        Assert.True(work.Contains(menu));
        Assert.False(menu.IntersectsWith(bar));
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
