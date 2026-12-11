using System.Drawing;
using OverTranslate.Layout;
using OverTranslate.Models;
using OverTranslate.Services;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>
/// 停駐於右側 (#459): the floating bar docked to the right edge behind a handle. The rules and the
/// geometry, apart from the windows that act them out.
/// </summary>
public class RealtimeBarDockTests
{
    // ── States ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TheWholeRoundGoesFloatingDockedOpenClosedOpenClosedOpenAndBackToFloating()
    {
        var state = RealtimeBarDockState.Floating;

        // Docked from floating, the bar arrives opened out, as it does when translation starts docked.
        state = RealtimeBarDock.AfterDockButton(state);
        Assert.Equal(RealtimeBarDockState.Open, state);

        state = RealtimeBarDock.AfterHandleClick(state);
        Assert.Equal(RealtimeBarDockState.Closed, state);

        state = RealtimeBarDock.AfterHandleClick(state);
        Assert.Equal(RealtimeBarDockState.Open, state);

        state = RealtimeBarDock.AfterHandleClick(state);
        Assert.Equal(RealtimeBarDockState.Closed, state);

        state = RealtimeBarDock.AfterHandleClick(state);
        Assert.Equal(RealtimeBarDockState.Open, state);

        state = RealtimeBarDock.AfterDockButton(state);
        Assert.Equal(RealtimeBarDockState.Floating, state);
    }

    [Fact]
    public void ATuckedAwayBarHasNoDockButtonToPressAndAFloatingOneNoHandle()
    {
        Assert.Equal(RealtimeBarDockState.Closed, RealtimeBarDock.AfterDockButton(RealtimeBarDockState.Closed));
        Assert.Equal(RealtimeBarDockState.Floating, RealtimeBarDock.AfterHandleClick(RealtimeBarDockState.Floating));
    }

    [Theory]
    [InlineData(RealtimeBarDockState.Floating)]
    [InlineData(RealtimeBarDockState.Closed)]
    [InlineData(RealtimeBarDockState.Open)]
    public void TheTrayItemAlwaysEndsFloating(RealtimeBarDockState state) =>
        Assert.Equal(RealtimeBarDockState.Floating, RealtimeBarDock.AfterShowFromTray(state));

    [Theory]
    [InlineData(false, RealtimeBarDockState.Floating)]
    [InlineData(true, RealtimeBarDockState.Open)]
    public void ADockedBarStartsOpenedOut(bool docked, RealtimeBarDockState expected) =>
        Assert.Equal(expected, RealtimeBarDock.FromSettings(docked));

    [Theory]
    [InlineData(RealtimeBarDockState.Floating, RealtimeBarDockState.Floating)]
    [InlineData(RealtimeBarDockState.Closed, RealtimeBarDockState.Open)]
    [InlineData(RealtimeBarDockState.Open, RealtimeBarDockState.Open)]
    public void ASittingLeftTuckedAwayStartsTheNextOneOpenedOut(RealtimeBarDockState left, RealtimeBarDockState next) =>
        Assert.Equal(next, RealtimeBarDock.FromSettings(RealtimeBarDock.ToSettings(left)));

    /// <summary>
    /// A file written before the tucked state stopped being kept — a sitting closed from Task Manager
    /// while tucked away left ControlBarDockOpen false — still starts the bar opened out.
    /// </summary>
    [Fact]
    public void AnOldFileLeftTuckedAwayStartsOpenedOut()
    {
        var settings = SettingsService.Parse("""{"Realtime":{"ControlBarDocked":true,"ControlBarDockOpen":false}}""");

        Assert.Equal(RealtimeBarDockState.Open, RealtimeBarDock.FromSettings(settings.Realtime.ControlBarDocked));
        Assert.DoesNotContain("ControlBarDockOpen", SettingsService.Serialize(settings));
    }

    // ── Settings ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ASettingsFileWithoutTheDock_OpensFloating()
    {
        var settings = SettingsService.Parse("{}");

        Assert.False(settings.Realtime.ControlBarDocked);
        Assert.Null(settings.Realtime.ControlBarDockTop);
    }

    [Fact]
    public void TheDockIsWrittenAndReadBack()
    {
        var settings = new AppSettings();
        settings.Realtime.ControlBarDocked = true;
        settings.Realtime.ControlBarDockTop = 412.5;

        var read = SettingsService.Parse(SettingsService.Serialize(settings));

        Assert.True(read.Realtime.ControlBarDocked);
        Assert.Equal(412.5, read.Realtime.ControlBarDockTop);
    }

    /// <summary>
    /// The collapsed capsule of #319 is gone, and its key is not read: a bar someone collapsed is not
    /// a bar they docked, and it is not written back either.
    /// </summary>
    [Fact]
    public void TheOldCollapsedKeyIsNotReadNorWritten()
    {
        var settings = SettingsService.Parse("""{"Realtime":{"ControlBarCollapsed":true}}""");

        Assert.False(settings.Realtime.ControlBarDocked);
        Assert.DoesNotContain("ControlBarCollapsed", SettingsService.Serialize(settings));
    }

    // ── Along the edge ──────────────────────────────────────────────────────────────────────────

    private static readonly Rectangle Work = new(0, 0, 1920, 1040);

    [Fact]
    public void TheHandleStopsAtTheTopAndBottomOfTheWorkArea()
    {
        Assert.Equal(22, RealtimeBarDock.ClampCentre(-500, Work, 44));
        Assert.Equal(22, RealtimeBarDock.ClampCentre(10, Work, 44));
        Assert.Equal(600, RealtimeBarDock.ClampCentre(600, Work, 44));
        Assert.Equal(1040 - 22, RealtimeBarDock.ClampCentre(1030, Work, 44));
        Assert.Equal(1040 - 22, RealtimeBarDock.ClampCentre(5000, Work, 44));
    }

    [Fact]
    public void AnOddHandleHeightStillFitsInside()
    {
        var centre = RealtimeBarDock.ClampCentre(5000, Work, 55);
        var handle = RealtimeBarDock.HandleRect(Work, centre, 1.25);

        Assert.True(handle.Bottom <= Work.Bottom);
        Assert.True(handle.Top >= Work.Top);
    }

    [Theory]
    [InlineData(1.0, 14, 44)]
    [InlineData(1.25, 18, 55)]
    [InlineData(1.5, 21, 66)]
    [InlineData(2.0, 28, 88)]
    public void TheHandleIsFlushWithTheRightEdgeAtTheMonitorsScale(double scale, int width, int height)
    {
        var handle = RealtimeBarDock.HandleRect(Work, 500, scale);

        Assert.Equal(Work.Right, handle.Right);
        Assert.Equal(width, handle.Width);
        Assert.Equal(height, handle.Height);
        Assert.InRange(handle.Top + handle.Height / 2 - 500, -1, 1);
    }

    [Fact]
    public void TheOpenBarEndsEightPixelsShortOfTheHandleAndIsCentredOnIt()
    {
        var handle = RealtimeBarDock.HandleRect(Work, 500, 1.0);
        // The window's margin for the shadow: the bar itself starts 14 in and 12 down.
        var chrome = new Rectangle(14, 12, 520, 44);

        var window = RealtimeBarDock.BarPosition(handle, chrome, 1.0);

        Assert.Equal(handle.Left - 8, window.X + chrome.Right);
        Assert.Equal(handle.Top + handle.Height / 2, window.Y + chrome.Top + chrome.Height / 2);
    }

    [Fact]
    public void TheGapScalesWithTheMonitor()
    {
        var handle = RealtimeBarDock.HandleRect(Work, 500, 1.5);
        var chrome = new Rectangle(21, 18, 780, 66);

        var window = RealtimeBarDock.BarPosition(handle, chrome, 1.5);

        Assert.Equal(handle.Left - 12, window.X + chrome.Right);
    }

    /// <summary>A screen at 125% and one at 175%: the gap rounds to whole pixels, never to nothing.</summary>
    [Theory]
    [InlineData(1.25, 10)]
    [InlineData(1.75, 14)]
    [InlineData(2.0, 16)]
    public void TheGapRoundsToWholePixelsAtEveryScale(double scale, int gap) =>
        Assert.Equal(gap, RealtimeBarDock.GapPixels(scale));

    /// <summary>
    /// Opened against a handle at the top or the bottom of the work area, the bar is still centred on
    /// the handle and the handle still whole inside: the bar is far shorter than the handle is tall
    /// plus the margin its shadow leaves, so neither passes the work area's edge.
    /// </summary>
    [Theory]
    [InlineData(-500, 1.0)]
    [InlineData(5000, 1.0)]
    [InlineData(-500, 1.5)]
    [InlineData(5000, 1.5)]
    public void AtTheEndsOfTheEdgeTheOpenBarStaysOnItsScreen(int centre, double scale)
    {
        var handle = RealtimeBarDock.HandleRect(Work, centre, scale);
        var chrome = new Rectangle((int)(14 * scale), (int)(12 * scale), (int)(520 * scale), (int)(44 * scale));

        var window = RealtimeBarDock.BarPosition(handle, chrome, scale);
        var bar = new Rectangle(window.X + chrome.Left, window.Y + chrome.Top, chrome.Width, chrome.Height);

        Assert.True(Work.Contains(handle));
        Assert.True(Work.Contains(bar), $"{bar} outside {Work}");
        Assert.True(bar.Right < handle.Left);
    }

    // ── Dragging along the edge ─────────────────────────────────────────────────────────────────

    /// <summary>On the handle or on the opened bar, a drag sideways does nothing: the dock stays on the edge.</summary>
    [Fact]
    public void ADragOnlyMovesTheDockUpAndDown()
    {
        var start = new Point(1500, 400);

        Assert.Equal(500, RealtimeBarDock.DraggedCentre(500, start, new Point(200, 400), Work, 1.0));
        Assert.Equal(620, RealtimeBarDock.DraggedCentre(500, start, new Point(1900, 520), Work, 1.0));
        Assert.Equal(380, RealtimeBarDock.DraggedCentre(500, start, new Point(-3000, 280), Work, 1.0));

        // And the bar beside it stays against the handle, at the same distance from the edge.
        var chrome = new Rectangle(14, 12, 520, 44);
        var at500 = RealtimeBarDock.BarPosition(RealtimeBarDock.HandleRect(Work, 500, 1.0), chrome, 1.0);
        var at620 = RealtimeBarDock.BarPosition(RealtimeBarDock.HandleRect(Work, 620, 1.0), chrome, 1.0);
        Assert.Equal(at500.X, at620.X);
        Assert.Equal(120, at620.Y - at500.Y);
    }

    [Theory]
    [InlineData(1.0, 22)]
    [InlineData(1.5, 33)]
    public void ADragStopsAtTheTopAndBottomOfTheWorkArea(double scale, int half)
    {
        var start = new Point(1900, 500);

        Assert.Equal(half, RealtimeBarDock.DraggedCentre(500, start, new Point(1900, -4000), Work, scale));
        Assert.Equal(Work.Bottom - half, RealtimeBarDock.DraggedCentre(500, start, new Point(1900, 9000), Work, scale));
    }

    /// <summary>Where a drag left the dock is kept as the handle's own drags are, and comes back there.</summary>
    [Fact]
    public void WhereADragLeftTheDockIsKept()
    {
        var work = new Rectangle(-2560, 0, 2560, 1392);
        var centre = RealtimeBarDock.DraggedCentre(700, new Point(-100, 700), new Point(-90, 910), work, 1.25);

        var stored = RealtimeBarDock.StoreCentre(centre, work, 1.25);

        Assert.Equal(910, centre);
        Assert.Equal(910, RealtimeBarDock.RestoreCentre(stored, work, 1.25, fallbackCentre: 100));
    }

    // ── The handle's opacity ────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(50)]
    [InlineData(75)]
    [InlineData(100)]
    public void TheHandleTakesTheUsersOpacityOnlyWhileTuckedAwayAndLeftAlone(int idle)
    {
        Assert.Equal(idle / 100.0, RealtimeBarDock.HandleOpacity(open: false, hot: false, idle));
        Assert.Equal(1.0, RealtimeBarDock.HandleOpacity(open: false, hot: true, idle));
        Assert.Equal(1.0, RealtimeBarDock.HandleOpacity(open: true, hot: false, idle));
        Assert.Equal(1.0, RealtimeBarDock.HandleOpacity(open: true, hot: true, idle));
    }

    [Theory]
    [InlineData(0, 0.5)]
    [InlineData(20, 0.5)]
    [InlineData(-5, 0.5)]
    [InlineData(150, 1.0)]
    public void AnOpacityOutOfRangeIsHeldToItOnTheHandleToo(int idle, double expected)
    {
        Assert.Equal(expected, RealtimeBarDock.HandleOpacity(open: false, hot: false, idle));
    }

    // ── Which right edge ────────────────────────────────────────────────────────────────────────

    private static readonly (Rectangle Bounds, Rectangle WorkArea) Left =
        (new Rectangle(-2560, 0, 2560, 1440), new Rectangle(-2560, 0, 2560, 1392));
    private static readonly (Rectangle Bounds, Rectangle WorkArea) Primary =
        (new Rectangle(0, 0, 1920, 1080), new Rectangle(0, 0, 1920, 1040));
    private static readonly (Rectangle Bounds, Rectangle WorkArea) Right =
        (new Rectangle(1920, -200, 1920, 1080), new Rectangle(1920, -200, 1920, 1080));

    /// <summary>
    /// A monitor carrying on to the right does not move the dock onto it: the bar docks to the right
    /// edge of the monitor it is on, the seam between the two.
    /// </summary>
    [Fact]
    public void WithAnotherMonitorToTheRight_TheBarDocksToItsOwnMonitorsRightEdge()
    {
        var bar = new Rectangle(800, 900, 560, 68);

        var work = RealtimeBarDock.WorkAreaFor(bar, [Left, Primary, Right]);

        Assert.Equal(Primary.WorkArea, work);
        Assert.Equal(1920, RealtimeBarDock.HandleRect(work, 934, 1.0).Right);
    }

    [Fact]
    public void OnAMonitorToTheLeft_TheBarDocksToThatMonitorsRightEdgeAtItsOwnScale()
    {
        var bar = new Rectangle(-1500, 1200, 700, 85);

        var work = RealtimeBarDock.WorkAreaFor(bar, [Left, Primary, Right]);
        var handle = RealtimeBarDock.HandleRect(work, 1242, 1.25);

        Assert.Equal(Left.WorkArea, work);
        Assert.Equal(0, handle.Right);
        Assert.True(handle.Bottom <= 1392);
    }

    [Fact]
    public void ABarAcrossTwoMonitors_DocksOnTheOneItIsMostlyOn()
    {
        Assert.Equal(Right.WorkArea, RealtimeBarDock.WorkAreaFor(new Rectangle(1800, 500, 560, 68), [Primary, Right]));
        Assert.Equal(Primary.WorkArea, RealtimeBarDock.WorkAreaFor(new Rectangle(1500, 500, 560, 68), [Primary, Right]));
    }

    [Fact]
    public void ABarOnNoMonitor_DocksOnTheNearestOne()
    {
        var bar = new Rectangle(5000, 300, 560, 68);

        Assert.Equal(Right.WorkArea, RealtimeBarDock.WorkAreaFor(bar, [Left, Primary, Right]));
    }

    // ── Remembered height ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void TheHeightIsKeptInDipFromTheWorkAreasTopAndComesBackTheSame()
    {
        var work = new Rectangle(-2560, 0, 2560, 1392);

        var stored = RealtimeBarDock.StoreCentre(700, work, 1.25);
        Assert.Equal(560, stored);
        Assert.Equal(700, RealtimeBarDock.RestoreCentre(stored, work, 1.25, fallbackCentre: 100));
    }

    [Fact]
    public void AScreenThatGotShorter_PullsTheHandleBackInside()
    {
        var small = new Rectangle(0, 0, 1280, 680);

        var centre = RealtimeBarDock.RestoreCentre(1300, small, 1.0, fallbackCentre: 100);

        Assert.Equal(680 - 22, centre);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(double.NaN)]
    [InlineData(-5.0)]
    public void NothingUsableKept_DocksAtTheHeightTheBarIsAt(double? stored) =>
        Assert.Equal(345, RealtimeBarDock.RestoreCentre(stored, Work, 1.0, fallbackCentre: 345));

    // ── Click or drag ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(0, 3, false)]
    [InlineData(3, -3, false)]
    [InlineData(0, 4, true)]
    [InlineData(0, -4, true)]
    [InlineData(4, 0, true)]
    public void APressIsADragOnceItHasMovedFourPixels(int dx, int dy, bool drag) =>
        Assert.Equal(drag, RealtimeBarDock.IsDrag(new Point(100, 100), new Point(100 + dx, 100 + dy), 1.0));

    [Fact]
    public void TheDragThresholdScalesWithTheMonitor()
    {
        Assert.False(RealtimeBarDock.IsDrag(new Point(0, 0), new Point(0, 5), 1.5));
        Assert.True(RealtimeBarDock.IsDrag(new Point(0, 0), new Point(0, 6), 1.5));
    }

    // ── Motion ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TheEasingStartsQuickAndArrivesExactly()
    {
        Assert.Equal(0, RealtimeBarDock.EaseOut(0));
        Assert.Equal(1, RealtimeBarDock.EaseOut(1));
        Assert.Equal(1, RealtimeBarDock.EaseOut(1.4));
        Assert.True(RealtimeBarDock.EaseOut(0.5) > 0.5);
        Assert.Equal(new Point(30, -10), RealtimeBarDock.Lerp(new Point(10, 10), new Point(30, -10), 1));
    }

    [Fact]
    public void TheMotionsAreShortAndTheSlideNoLongerThanTheTrip()
    {
        Assert.InRange(RealtimeBarDock.MoveDuration.TotalMilliseconds, 200, 250);
        Assert.InRange(RealtimeBarDock.SlideDuration.TotalMilliseconds, 200, 250);
    }

    /// <summary>
    /// WPF does not redraw a layered window while it is being moved, so the press's own change has
    /// to be drawn before the first step.
    /// </summary>
    [Fact]
    public void AMotionHoldsStillUntilThePressHasBeenDrawn()
    {
        var clock = new RealtimeBarDockClock(TimeSpan.FromMilliseconds(200));

        Assert.Null(clock.Frame(TimeSpan.FromMilliseconds(5)));
        Assert.Null(clock.Frame(TimeSpan.FromMilliseconds(21)));
        Assert.InRange(clock.Frame(TimeSpan.FromMilliseconds(38))!.Value, 0.01, 0.5);
    }

    /// <summary>However late the first frames come, the whole motion is still to be seen.</summary>
    [Fact]
    public void TimeSpentHoldingIsNotTakenOffTheMotion()
    {
        var clock = new RealtimeBarDockClock(TimeSpan.FromMilliseconds(200));
        clock.Frame(TimeSpan.FromMilliseconds(400));
        clock.Frame(TimeSpan.FromMilliseconds(900));

        // Frames at 60 a second from there: over after 200ms of them, not before.
        double? progress = null;
        var now = 900.0;
        for (var i = 0; i < 11; i++) progress = clock.Frame(TimeSpan.FromMilliseconds(now += 1000.0 / 60));
        Assert.True(progress < 1);
        for (var i = 0; i < 2; i++) progress = clock.Frame(TimeSpan.FromMilliseconds(now += 1000.0 / 60));
        Assert.Equal(1, progress);
    }

    /// <summary>
    /// A stall mid-way — the render thread busy with the overlays that come up as translation starts —
    /// holds the bar where it is rather than taking it to the end in one jump: no frame counts for
    /// more than one at 30 a second.
    /// </summary>
    [Fact]
    public void AStallMidWayIsNotSkipped()
    {
        var clock = new RealtimeBarDockClock(TimeSpan.FromMilliseconds(240));
        clock.Frame(TimeSpan.FromMilliseconds(0));
        clock.Frame(TimeSpan.FromMilliseconds(16));

        var before = clock.Frame(TimeSpan.FromMilliseconds(32))!.Value;
        var after = clock.Frame(TimeSpan.FromMilliseconds(300))!.Value;

        Assert.True(after < 1);
        Assert.Equal(RealtimeBarDock.EaseOut((16 + RealtimeBarDockClock.MaxStep.TotalMilliseconds) / 240), after, 6);
        Assert.True(after > before);

        // And the rest of the trip at the usual pace: about 190ms more at 60 frames a second.
        var frames = 0;
        var now = 300.0;
        double progress;
        do progress = clock.Frame(TimeSpan.FromMilliseconds(now += 1000.0 / 60))!.Value;
        while (progress < 1 && ++frames < 100);
        Assert.InRange(frames, 10, 12);
    }

    /// <summary>A clock told of a frame earlier than the last does not go backwards.</summary>
    [Fact]
    public void AMotionNeverGoesBack()
    {
        var clock = new RealtimeBarDockClock(TimeSpan.FromMilliseconds(240));
        clock.Frame(TimeSpan.FromMilliseconds(0));
        clock.Frame(TimeSpan.FromMilliseconds(16));
        var first = clock.Frame(TimeSpan.FromMilliseconds(32))!.Value;

        Assert.Equal(first, clock.Frame(TimeSpan.FromMilliseconds(20))!.Value, 6);
    }

    // ── Tucking itself away ─────────────────────────────────────────────────────────────────────

    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    /// <summary>Arriving at the edge with the pointer elsewhere, the bar tucks itself away after the arrival delay.</summary>
    [Fact]
    public void ABarArrivingUntouchedTucksItselfAwayAfterTheArrivalDelay()
    {
        var tuck = new RealtimeBarDockAutoTuck();
        tuck.Arrived();

        Assert.False(tuck.Update(Ms(0), pointerOn: false, held: false));
        Assert.False(tuck.Update(RealtimeBarDock.ArrivalTuckDelay - Ms(1), pointerOn: false, held: false));
        Assert.True(tuck.Update(RealtimeBarDock.ArrivalTuckDelay, pointerOn: false, held: false));

        // Once: it is tucked away now, and nothing more is waited for.
        Assert.False(tuck.Armed);
        Assert.False(tuck.Update(Ms(5000), pointerOn: false, held: false));
    }

    /// <summary>
    /// The pointer reaching the bar before the arrival delay is up keeps it open; leaving it then tucks it away
    /// after the leaving delay, counted from the leaving.
    /// </summary>
    [Fact]
    public void ReachingTheArrivingBarKeepsItOpenUntilThePointerLeaves()
    {
        var tuck = new RealtimeBarDockAutoTuck();
        tuck.Arrived();

        Assert.False(tuck.Update(Ms(0), pointerOn: false, held: false));
        Assert.False(tuck.Update(Ms(600), pointerOn: true, held: false));
        Assert.False(tuck.Update(Ms(5000), pointerOn: true, held: false));

        Assert.False(tuck.Update(Ms(6000), pointerOn: false, held: false));
        Assert.False(tuck.Update(Ms(6000) + RealtimeBarDock.LeaveTuckDelay - Ms(1), pointerOn: false, held: false));
        Assert.True(tuck.Update(Ms(6000) + RealtimeBarDock.LeaveTuckDelay, pointerOn: false, held: false));
    }

    /// <summary>Opened from the handle, the bar tucks itself away once the pointer has been off it a while.</summary>
    [Fact]
    public void ABarOpenedFromTheHandleTucksAwayAfterThePointerLeaves()
    {
        var tuck = new RealtimeBarDockAutoTuck();
        tuck.Opened();

        Assert.False(tuck.Update(Ms(0), pointerOn: true, held: false));
        Assert.False(tuck.Update(Ms(3000), pointerOn: true, held: false));
        Assert.False(tuck.Update(Ms(3100), pointerOn: false, held: false));
        Assert.True(tuck.Update(Ms(3100) + RealtimeBarDock.LeaveTuckDelay, pointerOn: false, held: false));
    }

    /// <summary>Coming back before the delay is up cancels it; the next leaving starts it again from nothing.</summary>
    [Fact]
    public void ThePointerComingBackInTimeCancelsTheTuck()
    {
        var tuck = new RealtimeBarDockAutoTuck();
        tuck.Opened();

        Assert.False(tuck.Update(Ms(0), pointerOn: false, held: false));
        Assert.False(tuck.Update(RealtimeBarDock.LeaveTuckDelay - Ms(50), pointerOn: true, held: false));

        var left = RealtimeBarDock.LeaveTuckDelay;
        Assert.False(tuck.Update(left, pointerOn: false, held: false));
        Assert.False(tuck.Update(left + RealtimeBarDock.LeaveTuckDelay - Ms(1), pointerOn: false, held: false));
        Assert.True(tuck.Update(left + RealtimeBarDock.LeaveTuckDelay, pointerOn: false, held: false));
    }

    /// <summary>
    /// A panel open off the bar, a drag along the edge or a press held down keeps it open however long
    /// the pointer is away; once that is over, the leaving delay is counted from then.
    /// </summary>
    [Fact]
    public void NothingTucksAwayWhileSomethingHoldsTheBarOpen()
    {
        var tuck = new RealtimeBarDockAutoTuck();
        tuck.Arrived();

        Assert.False(tuck.Update(Ms(0), pointerOn: false, held: true));
        Assert.False(tuck.Update(Ms(10_000), pointerOn: false, held: true));
        Assert.True(tuck.Armed);

        Assert.False(tuck.Update(Ms(12_000), pointerOn: false, held: false));
        Assert.False(tuck.Update(Ms(12_000) + RealtimeBarDock.LeaveTuckDelay - Ms(1), pointerOn: false, held: false));
        Assert.True(tuck.Update(Ms(12_000) + RealtimeBarDock.LeaveTuckDelay, pointerOn: false, held: false));
    }

    /// <summary>Disarmed — tucked by hand, undocked, back to framing — nothing tucks the bar away.</summary>
    [Fact]
    public void ADisarmedTuckNeverFires()
    {
        var tuck = new RealtimeBarDockAutoTuck();
        Assert.False(tuck.Update(Ms(10_000), pointerOn: false, held: false));

        tuck.Arrived();
        Assert.False(tuck.Update(Ms(0), pointerOn: false, held: false));
        tuck.Disarm();
        Assert.False(tuck.Update(Ms(10_000), pointerOn: false, held: false));
    }

    /// <summary>The delays the user may want changed after trying them, and how they compare.</summary>
    [Fact]
    public void TheArrivalDelayIsLongerThanTheLeavingOne()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(750), RealtimeBarDock.ArrivalTuckDelay);
        Assert.Equal(TimeSpan.FromMilliseconds(720), RealtimeBarDock.LeaveTuckDelay);
        Assert.True(RealtimeBarDock.ArrivalTuckDelay > RealtimeBarDock.LeaveTuckDelay);
    }

    /// <summary>
    /// The pointer between the opened bar and its handle is on them, not leaving: the gap is crossed
    /// on the way from the handle to the bar's last button.
    /// </summary>
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    public void TheGapBetweenTheBarAndItsHandleCountsAsOnThem(double scale)
    {
        var work = new Rectangle(0, 0, 2560, 1400);
        var handle = RealtimeBarDock.HandleRect(work, 700, scale);
        var chrome = new Rectangle(0, 0, (int)(420 * scale), (int)(40 * scale));
        var at = RealtimeBarDock.BarPosition(handle, chrome, scale);
        var bar = new Rectangle(at.X, at.Y, chrome.Width, chrome.Height);

        var gapMiddle = new Point((bar.Right + handle.Left) / 2, handle.Top + handle.Height / 2);
        Assert.True(bar.Right < handle.Left);
        Assert.True(RealtimeBarDock.InTuckZone(gapMiddle, bar, handle));
        Assert.True(RealtimeBarDock.InTuckZone(new Point(bar.Left + 5, bar.Top + 5), bar, handle));
        Assert.True(RealtimeBarDock.InTuckZone(new Point(handle.Right - 1, handle.Bottom - 1), bar, handle));

        Assert.False(RealtimeBarDock.InTuckZone(new Point(bar.Left - 1, bar.Top + 5), bar, handle));
        Assert.False(RealtimeBarDock.InTuckZone(new Point(gapMiddle.X, handle.Top - 30), bar, handle));
        Assert.False(RealtimeBarDock.InTuckZone(new Point(gapMiddle.X, handle.Bottom + 30), bar, handle));
    }

    /// <summary>
    /// What keeps the opened bar open is everything that tucking it away would put away, and a press
    /// or drag under way.
    /// </summary>
    [Fact]
    public void EverythingOpenOffTheBarHoldsItOpen()
    {
        var body = Body("private void WatchAutoTuck()");
        var putAway = Body("private void PutAwayForDock(string reason)");

        foreach (var (closes, field) in new[]
                 {
                     ("ClosePanel(", "_panel is not null"),
                     ("CloseAppearance()", "_appearance is not null"),
                     ("CloseProfiles()", "_profiles is not null"),
                     ("CloseFramings()", "_framings is not null"),
                     ("Labels.Hide()", "Labels.IsOpen"),
                 })
        {
            Assert.Contains(closes, putAway);
            Assert.Contains(field, body);
        }

        Assert.Contains("_barDockDragging", body);
        Assert.Contains("System.Windows.Forms.Control.MouseButtons != System.Windows.Forms.MouseButtons.None", body);
    }

    /// <summary>
    /// The tuck is waited for from an arrival at the edge — translation starting docked, or the dock
    /// button — and from a click that opened the bar, and never for a bar that is leaving the edge or
    /// tucked by hand.
    /// </summary>
    [Fact]
    public void TheTuckIsWaitedForOnlyWhileTheBarIsOpenedOutAtTheEdge()
    {
        Assert.Contains("ArmAutoTuck(arriving: true);", Body("private void TravelToDock()"));
        Assert.Contains("ArmAutoTuck(arriving: true);", Body("private void Dock()"));
        Assert.Contains("ArmAutoTuck(arriving: false);", Body("private void ToggleOpen()"));

        foreach (var method in new[]
                 {
                     "private void TravelToFraming()", "private void Dock()", "private void Undock()",
                     "public void ShowFromTray()", "private void CloseDock()",
                 })
            Assert.Contains("DisarmAutoTuck();", Body(method));
    }

    private static string DockSource => File.ReadAllText(Path.Combine(
        StringsParityTests.ProjectDirectory(), "Views", "Realtime", "RealtimeControlWindow.Dock.cs"))
        .Replace("\r\n", "\n");

    private static string Body(string signature)
    {
        var source = DockSource;
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, signature);
        return source[start..source.IndexOf("\n    }\n", start, StringComparison.Ordinal)];
    }

    /// <summary>The bar passes under the pointer on its trips; nothing on it may answer to that.</summary>
    [Theory]
    [InlineData("private void Dock()")]
    [InlineData("private void Undock()")]
    [InlineData("private void TravelToDock()")]
    [InlineData("private void TravelToFraming()")]
    public void TheBarLetsGoOfTheMouseBeforeItTravels(string method)
    {
        var body = Body(method);

        Assert.InRange(body.IndexOf("SetTakesMouse(false)", StringComparison.Ordinal),
            0, body.IndexOf("Animate(", StringComparison.Ordinal));
    }

    /// <summary>Keeping the dock writes the settings file; a press must not wait for that to move.</summary>
    [Theory]
    [InlineData("private void Dock()")]
    [InlineData("private void Undock()")]
    [InlineData("private void ToggleOpen()")]
    public void TheSettingsFileIsWrittenAfterTheMotion(string method)
    {
        var body = Body(method);

        Assert.Contains("QueueDockChanged();", body);
        Assert.DoesNotContain("RaiseDockChanged", body);
    }

    /// <summary>Only the opened bar is dragged along the edge; tucked away it takes no presses.</summary>
    [Fact]
    public void ABarDragAlongTheEdgeStartsOnlyWhenOpen()
    {
        var body = Body("private bool StartBarDockDrag()");

        Assert.InRange(body.IndexOf("_dock != RealtimeBarDockState.Open) return false", StringComparison.Ordinal),
            0, body.IndexOf("_barDockDragging = true", StringComparison.Ordinal));
    }

    /// <summary>A press on the bar that did not move it is not a change worth writing the settings file for.</summary>
    [Fact]
    public void ABarDragIsKeptOnlyIfItMovedTheDock()
    {
        var body = Body("private void EndBarDockDrag()");

        Assert.Contains("if (_dockTop != _barDockDragStartTop) RaiseDockChanged();", body);
    }

    /// <summary>A handle hidden and shown again shows its old arrow for a frame, so it is closed instead.</summary>
    [Fact]
    public void AHandleNoLongerDockedIsClosedNotHidden()
    {
        var body = Body("private void SyncHandleVisibility()");

        Assert.InRange(body.IndexOf("handle.Close()", StringComparison.Ordinal),
            0, body.IndexOf("handle.Hide()", StringComparison.Ordinal));
    }

    /// <summary>
    /// Into translation docked, the capsule is laid out where the framing bar was — that is where it
    /// floats, and where it comes back to — and travels to the edge from there rather than appearing
    /// on it.
    /// </summary>
    [Fact]
    public void StartingTranslationDockedTravelsFromWhereTheBarFloated()
    {
        var body = Body("private void TravelToDock()");

        var layout = body.IndexOf("UpdateLayout();", StringComparison.Ordinal);
        var kept = body.IndexOf("_floatPosition = _position;", StringComparison.Ordinal);
        var travel = body.IndexOf("Animate(RealtimeBarDock.MoveDuration", StringComparison.Ordinal);

        Assert.InRange(layout, 0, kept);
        Assert.InRange(kept, 0, travel);
        Assert.InRange(body.IndexOf("ShowHandle(handle, scale);", StringComparison.Ordinal), 0, travel);
        Assert.DoesNotContain("PlaceDocked()", body);
        Assert.Contains("_dock = RealtimeBarDockState.Open;", body);
    }

    /// <summary>
    /// Back to framing, the capsule travels back first and only becomes the framing bar where it ends;
    /// tucked away, it slides out of the handle before it sets off.
    /// </summary>
    [Fact]
    public void BackToFramingTheCapsuleTravelsBackBeforeItChanges()
    {
        var body = Body("private void TravelToFraming()");

        var travel = body.IndexOf("Animate(RealtimeBarDock.MoveDuration", StringComparison.Ordinal);
        Assert.InRange(travel, 0, body.LastIndexOf("ShowModePanels();", StringComparison.Ordinal));
        Assert.Contains("Animate(RealtimeBarDock.SlideDuration, t => ApplySlide(1 - t), Travel);", body);
    }

    /// <summary>
    /// The clamp queued by a mode switch would end a trip to the edge at once — a docked clamp places
    /// the bar against its handle — so it leaves a bar that is travelling alone.
    /// </summary>
    [Fact]
    public void TheModeSwitchClampLeavesATripAlone()
    {
        var source = File.ReadAllText(Path.Combine(
            StringsParityTests.ProjectDirectory(), "Views", "Realtime", "RealtimeControlWindow.xaml.cs"))
            .Replace("\r\n", "\n");
        var start = source.IndexOf("public void SetMode(RealtimeControlMode mode)", StringComparison.Ordinal);
        var body = source[start..source.IndexOf("\n    }\n", start, StringComparison.Ordinal)];

        Assert.InRange(body.IndexOf("FinishMotion();", StringComparison.Ordinal),
            0, body.IndexOf("_mode = mode;", StringComparison.Ordinal));
        Assert.Contains("if (_motion is null) ClampIntoScreen();", body);
    }
}
