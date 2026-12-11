namespace OverTranslate.Layout;

/// <summary>
/// Where the realtime floating bar is: wherever the user dragged it, or docked to the right edge
/// of its screen behind a handle — tucked away, or opened out beside the handle (#459).
/// </summary>
public enum RealtimeBarDockState
{
    Floating,
    Closed,
    Open
}

/// <summary>
/// The rules and the geometry of docking the floating bar to the right edge (#459), apart from the
/// windows that act them out, so both can be checked without a screen.
/// </summary>
/// <remarks>
/// <para>Every rectangle here is in physical pixels. The bar and its handle are placed with
/// SetWindowPos, and a size or a gap given in DIP is turned into pixels with the scale of the
/// monitor they sit on, never the one WPF happened to measure the window against.</para>
///
/// <para>The height along the edge is kept between sittings as DIP from the top of the work area:
/// a monitor that changed resolution or scale in between still puts the handle at about the same
/// place, and one that got shorter has it pulled back inside — see <see cref="RestoreCentre"/>.</para>
/// </remarks>
internal static class RealtimeBarDock
{
    /// <summary>The handle on the right edge, in DIP: 14 wide, 44 tall.</summary>
    public const double HandleWidth = 14;
    public const double HandleHeight = 44;

    /// <summary>
    /// The gap between the opened bar and the handle, in DIP: wide enough that a press aimed at the
    /// bar's last button does not land on the handle, narrow enough that the two still read as one.
    /// </summary>
    public const double Gap = 8;

    /// <summary>The handle fading between idle and fully opaque.</summary>
    public static readonly TimeSpan HandleFadeDuration = TimeSpan.FromMilliseconds(120);

    /// <summary>
    /// How far the pointer has to travel on the handle before a press is a drag rather than a click,
    /// in DIP — the system's own drag distance.
    /// </summary>
    public const double DragThreshold = 4;

    /// <summary>The bar travelling to the edge, or back to where it was.</summary>
    public static readonly TimeSpan MoveDuration = TimeSpan.FromMilliseconds(240);

    /// <summary>The bar sliding out of the handle or back into it.</summary>
    public static readonly TimeSpan SlideDuration = TimeSpan.FromMilliseconds(220);

    /// <summary>
    /// How long the bar stays opened out after arriving at the edge as translation starts, with the
    /// pointer nowhere on it, before it tucks itself away — long enough to be seen arriving. Short, as
    /// the trip there and the slide into the handle already add their own time to it.
    /// </summary>
    public static readonly TimeSpan ArrivalTuckDelay = TimeSpan.FromMilliseconds(750);

    /// <summary>
    /// How long the opened bar waits after the pointer has left it and its handle before it tucks
    /// itself away. Longer than crossing the gap between the two takes.
    /// </summary>
    public static readonly TimeSpan LeaveTuckDelay = TimeSpan.FromMilliseconds(720);

    /// <summary>
    /// The dock a sitting starts in: docked bars come up opened out beside their handle, whatever the
    /// last sitting left — see <see cref="ToSettings"/> for why tucked away is not kept.
    /// </summary>
    public static RealtimeBarDockState FromSettings(bool docked) =>
        docked ? RealtimeBarDockState.Open : RealtimeBarDockState.Floating;

    /// <summary>
    /// What of the dock is kept between sittings: whether it is docked, and nothing about whether it
    /// is tucked away.
    /// </summary>
    /// <remarks>
    /// A sitting that starts tucked away shows nothing but a faint handle on the edge, and a user
    /// coming back to it often cannot find the bar. Keeping the tucked state let that happen whenever
    /// a sitting ended without the bar being opened first — closed from Task Manager, or a crash —
    /// so it is not kept at all, rather than written back open on the way out.
    /// </remarks>
    public static bool ToSettings(RealtimeBarDockState state) => state != RealtimeBarDockState.Floating;

    /// <summary>
    /// The dock button on the bar. Floating, it docks the bar, which arrives opened out beside the
    /// handle as it does when translation starts docked, and tucks itself away from there; docked, the
    /// bar is open — the button is on it — and it goes back to floating. A closed bar has no button to
    /// press, so nothing changes.
    /// </summary>
    public static RealtimeBarDockState AfterDockButton(RealtimeBarDockState state) => state switch
    {
        RealtimeBarDockState.Floating => RealtimeBarDockState.Open,
        RealtimeBarDockState.Open => RealtimeBarDockState.Floating,
        _ => state,
    };

    /// <summary>A click on the handle: tucked away ⇄ opened out. There is no handle while floating.</summary>
    public static RealtimeBarDockState AfterHandleClick(RealtimeBarDockState state) => state switch
    {
        RealtimeBarDockState.Closed => RealtimeBarDockState.Open,
        RealtimeBarDockState.Open => RealtimeBarDockState.Closed,
        _ => state,
    };

    /// <summary>The tray's 顯示浮動視窗列: back to floating from anywhere.</summary>
    public static RealtimeBarDockState AfterShowFromTray(RealtimeBarDockState state) =>
        RealtimeBarDockState.Floating;

    /// <summary>
    /// The work area of the monitor the bar is on: the one it overlaps most, or, touching none, the
    /// one whose centre is nearest. Its right edge is the one the bar docks to, whatever monitor
    /// carries on beyond it.
    /// </summary>
    public static Rectangle WorkAreaFor(Rectangle bar, IReadOnlyList<(Rectangle Bounds, Rectangle WorkArea)> monitors)
    {
        if (monitors.Count == 0) return Rectangle.Empty;

        var best = monitors[0];
        long bestArea = -1;
        foreach (var monitor in monitors)
        {
            var overlap = Rectangle.Intersect(bar, monitor.Bounds);
            long area = overlap.IsEmpty ? 0 : (long)overlap.Width * overlap.Height;
            if (area > bestArea)
            {
                best = monitor;
                bestArea = area;
            }
        }

        if (bestArea > 0) return best.WorkArea;

        var centre = new Point(bar.Left + bar.Width / 2, bar.Top + bar.Height / 2);
        return monitors
            .OrderBy(monitor => DistanceSquared(centre, monitor.Bounds))
            .First().WorkArea;
    }

    private static long DistanceSquared(Point point, Rectangle bounds)
    {
        long dx = point.X - (bounds.Left + bounds.Width / 2);
        long dy = point.Y - (bounds.Top + bounds.Height / 2);
        return dx * dx + dy * dy;
    }

    public static int HandlePixelWidth(double scale) => (int)Math.Round(HandleWidth * scale);
    public static int HandlePixelHeight(double scale) => (int)Math.Round(HandleHeight * scale);
    public static int GapPixels(double scale) => (int)Math.Round(Gap * scale, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Holds the handle's centre where the whole handle stays inside the work area: it stops at the
    /// top and the bottom rather than going past them.
    /// </summary>
    public static int ClampCentre(int centreY, Rectangle workArea, int handleHeight)
    {
        int top = workArea.Top + handleHeight / 2;
        int bottom = workArea.Bottom - (handleHeight - handleHeight / 2);
        return bottom < top ? workArea.Top + workArea.Height / 2 : Math.Clamp(centreY, top, bottom);
    }

    /// <summary>
    /// How opaque the handle is drawn. While the bar is tucked away and the pointer is not on it, at
    /// <paramref name="idlePercent"/> — the user's <see cref="Models.RealtimeSettings.DockHandleOpacity"/>,
    /// held to its range here too. Fully opaque under the pointer, while pressed, and while the bar
    /// is open beside it.
    /// </summary>
    public static double HandleOpacity(bool open, bool hot, int idlePercent) =>
        open || hot
            ? 1.0
            : Math.Clamp(idlePercent, Models.RealtimeSettings.MinDockHandleOpacity, Models.RealtimeSettings.MaxDockHandleOpacity) / 100.0;

    /// <summary>
    /// The handle's centre for a drag along the edge — on the handle, or on the opened bar — that
    /// started with the handle at <paramref name="startCentre"/> and the pointer at
    /// <paramref name="pressStart"/>. Only the height is taken: the dock never leaves the edge.
    /// </summary>
    public static int DraggedCentre(int startCentre, Point pressStart, Point now, Rectangle workArea, double scale) =>
        ClampCentre(startCentre + (now.Y - pressStart.Y), workArea, HandlePixelHeight(scale));

    /// <summary>The handle, flush with the right edge of the work area, centred on <paramref name="centreY"/>.</summary>
    public static Rectangle HandleRect(Rectangle workArea, int centreY, double scale)
    {
        int width = HandlePixelWidth(scale);
        int height = HandlePixelHeight(scale);
        int centre = ClampCentre(centreY, workArea, height);
        return new Rectangle(workArea.Right - width, centre - height / 2, width, height);
    }

    /// <summary>
    /// Where the bar's window goes for its visible part — <paramref name="chrome"/>, given relative
    /// to the window, shadow margin and all — to end <see cref="Gap"/> short of the handle and be
    /// centred on it.
    /// </summary>
    public static Point BarPosition(Rectangle handle, Rectangle chrome, double scale) => new(
        handle.Left - GapPixels(scale) - chrome.Right,
        handle.Top + handle.Height / 2 - (chrome.Top + chrome.Height / 2));

    /// <summary>
    /// Whether the pointer has left the press far enough, either way, for this to be a drag. Measured
    /// on both axes: a press that wandered sideways off the handle and came back up is not a click
    /// either, even though only its height is used.
    /// </summary>
    public static bool IsDrag(Point start, Point now, double scale)
    {
        int threshold = (int)Math.Ceiling(DragThreshold * scale);
        return Math.Abs(now.X - start.X) >= threshold || Math.Abs(now.Y - start.Y) >= threshold;
    }

    /// <summary>The handle's centre as it is kept in the settings file: DIP below the work area's top.</summary>
    public static double StoreCentre(int centreY, Rectangle workArea, double scale) =>
        Math.Round((centreY - workArea.Top) / (scale > 0 ? scale : 1), 1);

    /// <summary>
    /// The handle's centre in pixels from what the settings file kept, pulled back inside the work
    /// area when the screen has shrunk since. Nothing kept, or nothing usable, falls back to
    /// <paramref name="fallbackCentre"/> — the height the bar is at now.
    /// </summary>
    public static int RestoreCentre(double? stored, Rectangle workArea, double scale, int fallbackCentre)
    {
        int centre = stored is { } dip && double.IsFinite(dip) && dip >= 0
            ? workArea.Top + (int)Math.Round(dip * scale)
            : fallbackCentre;
        return ClampCentre(centre, workArea, HandlePixelHeight(scale));
    }

    /// <summary>Cubic ease-out: quick to leave, gentle to arrive.</summary>
    public static double EaseOut(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return 1 - Math.Pow(1 - t, 3);
    }

    public static Point Lerp(Point from, Point to, double t) => new(
        from.X + (int)Math.Round((to.X - from.X) * t),
        from.Y + (int)Math.Round((to.Y - from.Y) * t));

    /// <summary>
    /// Whether the pointer is on the opened bar or its handle, for tucking the bar away once it has
    /// left: anywhere in the one rectangle around both, so the gap between them counts as on them and
    /// a pointer crossing from the handle to the bar is never taken for one leaving.
    /// </summary>
    public static bool InTuckZone(Point pointer, Rectangle bar, Rectangle handle) =>
        Rectangle.Union(bar, handle).Contains(pointer);
}

/// <summary>
/// When the opened, docked bar tucks itself away: <see cref="RealtimeBarDock.ArrivalTuckDelay"/> after
/// arriving at the edge, or <see cref="RealtimeBarDock.LeaveTuckDelay"/> after the pointer has left it
/// — counted only while the pointer is off the bar and its handle and nothing holds it open.
/// </summary>
/// <remarks>
/// Told the time and what the pointer is doing on every look, rather than running a timer of its own,
/// so it can be checked without one. Any interruption — the pointer coming onto the bar, a panel
/// opening off it, a press held down — starts the count again from the leaving delay once it is over:
/// the arrival's longer one is for a bar the user has not reached for yet.
/// </remarks>
internal sealed class RealtimeBarDockAutoTuck
{
    private bool _armed;
    private TimeSpan _delay;
    private TimeSpan? _deadline;

    /// <summary>Whether a tuck is being waited for.</summary>
    public bool Armed => _armed;

    /// <summary>The bar has arrived opened out at the edge as translation started.</summary>
    public void Arrived() => Arm(RealtimeBarDock.ArrivalTuckDelay);

    /// <summary>The bar has been opened out of its handle — by a click, with the pointer on it.</summary>
    public void Opened() => Arm(RealtimeBarDock.LeaveTuckDelay);

    /// <summary>Nothing to wait for: tucked away, undocked, framing or closed.</summary>
    public void Disarm()
    {
        _armed = false;
        _deadline = null;
    }

    /// <summary>
    /// One look at the pointer. <paramref name="held"/> is anything that keeps the bar open whatever
    /// the pointer does: a panel or list open off it, a drag along the edge, a button held down.
    /// </summary>
    /// <returns>True once, when the bar is to tuck itself away now; it is disarmed from then on.</returns>
    public bool Update(TimeSpan now, bool pointerOn, bool held)
    {
        if (!_armed) return false;

        if (pointerOn || held)
        {
            _deadline = null;
            _delay = RealtimeBarDock.LeaveTuckDelay;
            return false;
        }

        _deadline ??= now + _delay;
        if (now < _deadline) return false;

        Disarm();
        return true;
    }

    private void Arm(TimeSpan delay)
    {
        _armed = true;
        _delay = delay;
        _deadline = null;
    }
}

/// <summary>
/// How far one of the dock's motions has got, frame by frame. It holds still for the first
/// <see cref="SettleFrames"/> frames: WPF does not redraw a layered window while that window is being
/// moved, so what the press changed — the dock button's glyph, the handle's arrow — has to be on the
/// screen before the first step, or it is not seen until the last one.
/// </summary>
/// <remarks>
/// No frame moves the motion on by more than <see cref="MaxStep"/>. Starting translation puts its
/// overlays up as the bar sets off for the edge, and a step of a layered window waits for the render
/// thread: measured, a quarter of a second went by between two frames, and a clock that counted it
/// put the bar at the end of its trip in one jump. Counted this way, a stall holds the bar where it
/// is and the trip goes on from there.
/// </remarks>
internal sealed class RealtimeBarDockClock(TimeSpan duration)
{
    /// <summary>One frame to draw the change in, one to be sure it has been handed over.</summary>
    public const int SettleFrames = 2;

    /// <summary>The most one frame counts for: a frame at 30 a second.</summary>
    public static readonly TimeSpan MaxStep = TimeSpan.FromSeconds(1.0 / 30);

    private int _frames;
    private TimeSpan _last;
    private TimeSpan _elapsed;

    /// <summary>
    /// Told of each frame with a running time; null while still holding, then the eased progress,
    /// 1 once the motion is over.
    /// </summary>
    public double? Frame(TimeSpan now)
    {
        if (_frames < SettleFrames)
        {
            // The last held frame is where the time starts: the next one is the first step.
            if (++_frames == SettleFrames) _last = now;
            return null;
        }

        var step = now - _last;
        _last = now;
        _elapsed += step < TimeSpan.Zero ? TimeSpan.Zero : step > MaxStep ? MaxStep : step;

        var t = _elapsed / duration;
        return t >= 1 ? 1 : RealtimeBarDock.EaseOut(t);
    }
}
