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
    public void TheWholeRoundGoesFloatingDockedClosedOpenClosedOpenAndBackToFloating()
    {
        var state = RealtimeBarDockState.Floating;

        state = RealtimeBarDock.AfterDockButton(state);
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
    [InlineData(false, false, RealtimeBarDockState.Floating)]
    [InlineData(false, true, RealtimeBarDockState.Floating)]
    [InlineData(true, false, RealtimeBarDockState.Closed)]
    [InlineData(true, true, RealtimeBarDockState.Open)]
    public void TheSettingsPairReadsAsOneState(bool docked, bool open, RealtimeBarDockState expected) =>
        Assert.Equal(expected, RealtimeBarDock.FromSettings(docked, open));

    [Theory]
    [InlineData(RealtimeBarDockState.Floating)]
    [InlineData(RealtimeBarDockState.Closed)]
    [InlineData(RealtimeBarDockState.Open)]
    public void AStateSurvivesTheSettingsFile(RealtimeBarDockState state)
    {
        var (docked, open) = RealtimeBarDock.ToSettings(state);
        Assert.Equal(state, RealtimeBarDock.FromSettings(docked, open));
    }

    // ── Settings ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ASettingsFileWithoutTheDock_OpensFloating()
    {
        var settings = SettingsService.Parse("{}");

        Assert.False(settings.Realtime.ControlBarDocked);
        Assert.False(settings.Realtime.ControlBarDockOpen);
        Assert.Null(settings.Realtime.ControlBarDockTop);
    }

    [Fact]
    public void TheDockIsWrittenAndReadBack()
    {
        var settings = new AppSettings();
        settings.Realtime.ControlBarDocked = true;
        settings.Realtime.ControlBarDockOpen = true;
        settings.Realtime.ControlBarDockTop = 412.5;

        var read = SettingsService.Parse(SettingsService.Serialize(settings));

        Assert.True(read.Realtime.ControlBarDocked);
        Assert.True(read.Realtime.ControlBarDockOpen);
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
        Assert.False(settings.Realtime.ControlBarDockOpen);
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
    public void TheOpenBarEndsThreePixelsShortOfTheHandleAndIsCentredOnIt()
    {
        var handle = RealtimeBarDock.HandleRect(Work, 500, 1.0);
        // The window's margin for the shadow: the bar itself starts 14 in and 12 down.
        var chrome = new Rectangle(14, 12, 520, 44);

        var window = RealtimeBarDock.BarPosition(handle, chrome, 1.0);

        Assert.Equal(handle.Left - 3, window.X + chrome.Right);
        Assert.Equal(handle.Top + handle.Height / 2, window.Y + chrome.Top + chrome.Height / 2);
    }

    [Fact]
    public void TheGapScalesWithTheMonitor()
    {
        var handle = RealtimeBarDock.HandleRect(Work, 500, 1.5);
        var chrome = new Rectangle(21, 18, 780, 66);

        var window = RealtimeBarDock.BarPosition(handle, chrome, 1.5);

        Assert.Equal(handle.Left - 5, window.X + chrome.Right);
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

        Assert.True(clock.Frame(TimeSpan.FromMilliseconds(950)) < 1);
        Assert.Equal(1, clock.Frame(TimeSpan.FromMilliseconds(1100)));
        Assert.Equal(1, clock.Frame(TimeSpan.FromMilliseconds(5000)));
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

    /// <summary>A handle hidden and shown again shows its old arrow for a frame, so it is closed instead.</summary>
    [Fact]
    public void AHandleNoLongerDockedIsClosedNotHidden()
    {
        var body = Body("private void SyncHandleVisibility()");

        Assert.InRange(body.IndexOf("handle.Close()", StringComparison.Ordinal),
            0, body.IndexOf("handle.Hide()", StringComparison.Ordinal));
    }

    /// <summary>Laying the capsule out resizes the window, which draws it where it floated.</summary>
    [Fact]
    public void NothingIsShownWhileTheBarIsLaidOutForItsEdge()
    {
        var body = Body("private void ApplyModeToDock(bool wasShown)");

        Assert.InRange(body.IndexOf("SlideHost.Visibility = Visibility.Hidden", StringComparison.Ordinal),
            0, body.IndexOf("UpdateLayout();", StringComparison.Ordinal));
    }
}
