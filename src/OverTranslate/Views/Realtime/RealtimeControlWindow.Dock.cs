using System.Windows;
using System.Windows.Media;
using OverTranslate.Layout;
using OverTranslate.Services;

namespace OverTranslate.Views.Realtime;

/// <summary>What the bar's dock is now, for the session to keep between sittings (#459).</summary>
/// <param name="Top">The handle's height along the edge: DIP below the top of the work area.</param>
public readonly record struct RealtimeBarDockChange(bool Docked, double? Top);

/// <summary>
/// 停駐於右側 (#459): the running capsule docked to the right edge of its screen behind a handle,
/// tucked away or opened out beside it.
/// </summary>
/// <remarks>
/// <para>The rules are <see cref="RealtimeBarDock"/>'s; this is the part that acts them out. Docking
/// applies to the running capsule only. Framing has no dock button, and the framing bar is the
/// whole of the work while framing, so the bar goes back to where it floated for the trip and is
/// docked again when translation starts.</para>
///
/// <para>Every movement is the window's own position or the content's layout offset, never a
/// transform: text under an animated transform is drawn blurred for about a second after it stops.
/// The travel to and from the edge moves the window. The slide in and out of the handle keeps the
/// window still and shifts the content right by its margin, cut off at the bar's own right edge, so
/// it disappears into the handle without the window ever reaching past the edge of its screen —
/// where the next monitor may be at another scale.</para>
///
/// <para>Tucked away, the bar is still shown — clipped to nothing and click-through — rather than
/// hidden. Hiding it would change the list of windows a screen capture leaves out, and that drops
/// a poll each time; nor does the session have to learn a new state of the bar.</para>
/// </remarks>
public partial class RealtimeControlWindow
{
    private RealtimeBarDockState _dock = RealtimeBarDockState.Floating;

    // The handle's height along the edge, as DIP below the top of the work area — the form the
    // settings file keeps it in, so a display change in between moves it as little as possible.
    // Null until the bar has been docked once, when the height the bar is at is used.
    private double? _dockTop;

    // Where the bar floated before it docked, to go back to when it is undocked, and for the trips
    // into framing in between.
    private System.Drawing.Point? _floatPosition;

    // The capsule's top right corner where it floated as translation started docked: the right edge
    // the framing bar had, and has to have again when the capsule comes back to it — whatever width
    // the capsule's text gives it by then. Null when the bar was docked from floating instead.
    private System.Drawing.Point? _floatRightEdge;

    private RealtimeDockHandleWindow? _handle;
    private int _handleDragStartCentre;

    // The status dot's brush, for a handle made after the dot last changed.
    private string _dotBrushKey = "AppAccent";

    private DockMotion? _motion;

    // A change to be kept once the motion it started is over — see QueueDockChanged.
    private bool _dockChangeQueued;

    // The opened bar tucking itself away once the pointer has left it — see WatchAutoTuck. The
    // handle's bounds are the last ones it was placed at, for telling whether the pointer is on it.
    private readonly RealtimeBarDockAutoTuck _autoTuck = new();
    private readonly System.Diagnostics.Stopwatch _autoTuckClock = System.Diagnostics.Stopwatch.StartNew();
    private System.Windows.Threading.DispatcherTimer? _autoTuckWatch;
    private System.Drawing.Rectangle _handleBounds;

    /// <summary>
    /// Raised whenever the user docks, undocks, opens, tucks away or moves the docked bar, for the
    /// session to keep. Not raised by <see cref="SetDock"/>.
    /// </summary>
    public event EventHandler<RealtimeBarDockChange>? DockChanged;

    // Docked and showing it: the capsule is up. The framing bar always floats.
    private bool DockShown => _dock != RealtimeBarDockState.Floating && _mode == RealtimeControlMode.Running;

    /// <summary>The handle, for the session to hide with the bar while a capture stands it down.</summary>
    internal Window? DockHandle => _handle;

    /// <summary>
    /// The dock as the last sitting left it — opened out, if docked (see RealtimeBarDock.FromSettings).
    /// Takes effect when translation starts.
    /// </summary>
    public void SetDock(bool docked, double? top)
    {
        _dock = RealtimeBarDock.FromSettings(docked);
        _dockTop = top;
        ApplyDockButton();
    }

    /// <summary>
    /// The tray's 顯示浮動視窗列: undocks the bar at once, without the trip, and puts it where it can
    /// be seen and reached.
    /// </summary>
    public void ShowFromTray()
    {
        FinishMotion();
        DisarmAutoTuck();

        if (_dock != RealtimeBarDockState.Floating)
        {
            var shown = DockShown;
            _dock = RealtimeBarDock.AfterShowFromTray(_dock);
            ApplyDockButton();
            if (shown) LeaveDockLayout();
            QueueDockChanged();
            FlushDockChanged();
        }

        if (_placed) ClampIntoScreen();
        BringToFront();
    }

    private void ApplyDockButton()
    {
        var docked = _dock != RealtimeBarDockState.Floating;

        // The pane glyph and its mirror, and held down while docked — 原文對照's way of showing a
        // switch that is on. Segoe Fluent Icons E89F / E8A0, both in MDL2 too.
        DockBtn.Content = docked ? "\uE8A0" : "\uE89F";
        if (docked)
        {
            DockBtn.SetResourceReference(ForegroundProperty, "AppAccent");
            DockBtn.SetResourceReference(BackgroundProperty, "ToolbarGroupBg");
        }
        else
        {
            DockBtn.ClearValue(ForegroundProperty);
            DockBtn.ClearValue(BackgroundProperty);
        }

        var hint = LocalizationService.Get(docked ? "S.Realtime.DockOnHint" : "S.Realtime.DockOffHint");
        DockBtn.ToolTip = hint;
        System.Windows.Automation.AutomationProperties.SetName(DockBtn, DockName());
        System.Windows.Automation.AutomationProperties.SetHelpText(DockBtn, hint);
    }

    private static string DockName() => LocalizationService.Get("S.Realtime.DockBar");

    private void DockBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_mode != RealtimeControlMode.Running) return;

        var next = RealtimeBarDock.AfterDockButton(_dock);
        if (next == _dock) return;

        if (next == RealtimeBarDockState.Floating) Undock();
        else Dock();
    }

    /// <summary>
    /// Floating → docked: the bar travels to the right edge at its height and arrives opened out beside
    /// the handle, then tucks itself away by the same rule as an arrival when translation starts.
    /// </summary>
    private void Dock()
    {
        FinishMotion();
        DisarmAutoTuck();
        PutAwayForDock("bar docking");

        // From the first step: the bar is about to pass under a pointer that is not pointing at it,
        // and the buttons it passes must not light up and name themselves.
        SetTakesMouse(false);

        _floatPosition = _position;
        _floatRightEdge = null;
        var (work, scale) = DockArea();
        var centre = RealtimeBarDock.ClampCentre(
            BarCentre(), work, RealtimeBarDock.HandlePixelHeight(scale));
        _dockTop = RealtimeBarDock.StoreCentre(centre, work, scale);
        _dock = RealtimeBarDockState.Open;
        ApplyDockButton();
        Log.Info("Realtime bar docked to the right edge at {Centre} ({Top} DIP)", centre, _dockTop);

        var handle = RealtimeBarDock.HandleRect(work, centre, scale);
        ShowHandle(handle, scale);

        var from = _position;
        var to = RealtimeBarDock.BarPosition(handle, ChromeInWindow(), scale);
        QueueDockChanged();

        Animate(RealtimeBarDock.MoveDuration, t => StepBar(RealtimeBarDock.Lerp(from, to, t)), () =>
        {
            // Worked out again: the bar's width may have changed with its text on the way.
            MoveBarToHandle();
            SetTakesMouse(true);

            // Shown where it went, then out of the way unless the user reaches for it — see TravelToDock.
            ArmAutoTuck(arriving: true);
        });
    }

    /// <summary>Open → floating: the handle goes and the bar travels back to where it floated.</summary>
    private void Undock()
    {
        FinishMotion();
        DisarmAutoTuck();
        PutAwayForDock("bar undocking");

        _dock = RealtimeBarDockState.Floating;
        ApplyDockButton();
        Log.Info("Realtime bar undocked");

        SyncHandleVisibility();
        ApplySlide(0);
        SetTakesMouse(false);

        var from = _position;
        var to = ClampedIntoScreen(_floatPosition ?? _position);
        QueueDockChanged();

        Animate(RealtimeBarDock.MoveDuration, t => StepBar(RealtimeBarDock.Lerp(from, to, t)), () =>
        {
            MoveBar(to);
            SetTakesMouse(true);
            ClampIntoScreen();
        });
    }

    /// <summary>A click on the handle: the bar slides out of it, or back in.</summary>
    private void ToggleOpen()
    {
        FinishMotion();

        var next = RealtimeBarDock.AfterHandleClick(_dock);
        if (next == _dock || !DockShown) return;

        _dock = next;
        _handle?.SetOpen(next == RealtimeBarDockState.Open);
        QueueDockChanged();

        if (next == RealtimeBarDockState.Open)
        {
            MoveBarToHandle();
            SetTakesMouse(true);
            Animate(RealtimeBarDock.SlideDuration, t => ApplySlide(1 - t), () => ApplySlide(0));

            // The pointer is on the handle it just clicked: the count starts once it leaves.
            ArmAutoTuck(arriving: false);
        }
        else
        {
            DisarmAutoTuck();
            PutAwayForDock("bar tucked away");
            SetTakesMouse(false);
            Animate(RealtimeBarDock.SlideDuration, ApplySlide, () => ApplySlide(1));
        }
    }

    // Whatever hangs off the bar would be left behind by it moving off, or over nothing once it has
    // slid away.
    private void PutAwayForDock(string reason)
    {
        Labels.Hide();
        ClosePanel(reason);
        CloseAppearance();
        CloseProfiles();
        CloseFramings();
    }

    /// <summary>
    /// The bar and its handle where the dock says, at once: on entering translation docked, after
    /// the screen changed shape or scale, and as the handle is dragged.
    /// </summary>
    private void PlaceDocked()
    {
        if (!_placed || !IsLoaded) return;

        FinishMotion();
        MoveBarToHandle();

        var closed = _dock == RealtimeBarDockState.Closed;
        ApplySlide(closed ? 1 : 0);
        SetTakesMouse(!closed);
    }

    /// <summary>Puts the handle at its height on the edge and the bar against it.</summary>
    private void MoveBarToHandle()
    {
        var (work, scale) = DockArea();
        var centre = RealtimeBarDock.RestoreCentre(_dockTop, work, scale, BarCentre());
        _dockTop ??= RealtimeBarDock.StoreCentre(centre, work, scale);

        var handle = RealtimeBarDock.HandleRect(work, centre, scale);
        ShowHandle(handle, scale);
        MoveBar(RealtimeBarDock.BarPosition(handle, ChromeInWindow(), scale));
    }

    /// <summary>Back to floating looks: no handle, nothing slid away, and the bar where it floated.</summary>
    private void LeaveDockLayout()
    {
        FinishMotion();
        SyncHandleVisibility();
        ApplySlide(0);
        SetTakesMouse(true);

        // Moved now, not left to the next clamp: the bar is about to take the other mode's width, and
        // the right edge held through that is the edge the window has at the time.
        if (_floatPosition is { } position) MoveBar(position);
    }

    /// <summary>
    /// A switch between framing and translating, for the dock: framing floats, so a docked bar
    /// travels from where it floated to the edge as translation starts, and back the same way for
    /// framing — never a jump, so the user sees where it went and where it will come back. Back to
    /// framing, the capsule stays up for the trip and the framing bar is put up where it ends.
    /// </summary>
    private void ApplyModeToDock(bool wasShown)
    {
        if (wasShown == DockShown) return;

        if (wasShown) TravelToFraming();
        else TravelToDock();
    }

    /// <summary>
    /// Into translation docked: the capsule takes the place of the framing bar where it is, then
    /// travels to the edge and arrives opened out beside the handle, which is up as it sets off.
    /// </summary>
    private void TravelToDock()
    {
        // Opened out on every arrival, whatever it was when it left for framing: the user has to see
        // where it went.
        _dock = RealtimeBarDockState.Open;

        // Laid out here rather than at SetMode's clamp, which runs after a frame has been drawn: the
        // capsule is narrower than the framing bar, and the right edge the resize holds is the one the
        // framing bar had. Where it is then is where it would have floated, and so where undocking and
        // the trip back to framing return to.
        ApplySlide(0);
        UpdateLayout();
        _floatPosition = _position;
        _floatRightEdge = RightEdge(_position);

        // Not on screen yet: the first clamp puts it at the edge.
        if (!_placed || !IsLoaded)
        {
            ArmAutoTuck(arriving: true);
            return;
        }

        // From the first step, as for Dock: the bar passes under a pointer that is not pointing at it.
        SetTakesMouse(false);

        var (work, scale) = DockArea();
        var centre = RealtimeBarDock.RestoreCentre(_dockTop, work, scale, BarCentre());
        _dockTop ??= RealtimeBarDock.StoreCentre(centre, work, scale);
        var handle = RealtimeBarDock.HandleRect(work, centre, scale);
        ShowHandle(handle, scale);

        var from = RightEdge(_position);
        var to = RightEdge(RealtimeBarDock.BarPosition(handle, ChromeInWindow(), scale));

        Animate(RealtimeBarDock.MoveDuration, t => StepBarRightEdge(RealtimeBarDock.Lerp(from, to, t)), () =>
        {
            // Worked out again, in case the bar's chrome changed on the way.
            MoveBarToHandle();
            ApplySlide(0);
            SetTakesMouse(true);

            // Shown where it went, then out of the way unless the user reaches for it.
            ArmAutoTuck(arriving: true);
        });
    }

    /// <summary>
    /// Out of translation docked into framing: the capsule slides out of the handle if it was tucked
    /// away, travels back to where it floated with the handle gone, and only there becomes the framing
    /// bar — the trip into translation backwards.
    /// </summary>
    private void TravelToFraming()
    {
        DisarmAutoTuck();
        var tucked = _dock == RealtimeBarDockState.Closed;

        // The next trip in arrives opened out — see TravelToDock.
        _dock = RealtimeBarDockState.Open;

        if (!_placed || !IsLoaded)
        {
            LeaveDockLayout();
            ShowModePanels();
            return;
        }

        SetTakesMouse(false);
        var back = _floatRightEdge ?? RightEdge(_floatPosition ?? _position);
        var to = RightEdge(ClampedIntoScreen(
            new System.Drawing.Point(back.X - ScreenGeometry.PhysicalBounds(this).Width, back.Y)));

        void Travel()
        {
            // Framing has no handle: it goes as the bar sets off.
            SyncHandleVisibility();
            ApplySlide(0);

            var from = RightEdge(_position);
            Animate(RealtimeBarDock.MoveDuration, t => StepBarRightEdge(RealtimeBarDock.Lerp(from, to, t)), () =>
            {
                MoveBar(new System.Drawing.Point(to.X - ScreenGeometry.PhysicalBounds(this).Width, to.Y));
                ShowModePanels();

                // The framing bar is wider: laid out now, the resize holds the right edge the capsule
                // came back to, which is the one the framing bar had when it left.
                UpdateLayout();
                SetTakesMouse(true);
                ClampIntoScreen();
            });
        }

        if (!tucked)
        {
            Travel();
            return;
        }

        _handle?.SetOpen(true);
        Animate(RealtimeBarDock.SlideDuration, t => ApplySlide(1 - t), Travel);
    }

    // ── The handle ────────────────────────────────────────────────────────────────────────────

    private void ShowHandle(System.Drawing.Rectangle bounds, double scale)
    {
        if (_handle is null)
        {
            var handle = new RealtimeDockHandleWindow();
            if (ObsOverlayEnabled)
                handle.SourceInitialized += (_, _) => WindowStyles.ApplyToolWindow(handle);

            // Owned by the bar, which has been shown by now: it goes up with the bar whenever the
            // session puts the bar back on top, and the session leaves it out of what it raises as
            // windows opened over it.
            handle.Owner = this;
            handle.Pressed += (_, _) => HandlePressed();
            handle.Dragged += (_, dy) => HandleDragged(dy);
            handle.DragEnded += (_, _) => RaiseDockChanged();
            handle.Clicked += (_, _) => ToggleOpen();
            _handle = handle;
        }

        _handleBounds = bounds;
        _handle.Place(bounds, scale);
        _handle.SetOpen(_dock == RealtimeBarDockState.Open);
        _handle.SetArrowBrush(_dotBrushKey);
        SyncHandleVisibility();
    }

    private void SyncHandleVisibility()
    {
        if (_handle is not { } handle) return;

        // Not docked any more: closed rather than hidden. A hidden layered window comes back showing
        // the last picture it had — for a frame, the arrow and the colour of the time before.
        if (!DockShown)
        {
            _handle = null;
            handle.Close();
            return;
        }

        var wanted = IsVisible;
        if (wanted == handle.IsVisible) return;

        if (wanted) handle.Show();
        else handle.Hide();
    }

    private void HandlePressed()
    {
        FinishMotion();
        _panelClosedByPress = false;
        ClosePanel("press on the dock handle");
        BeginDockDrag();
    }

    private void HandleDragged(int dy) =>
        DragDock(System.Drawing.Point.Empty, new System.Drawing.Point(0, dy));

    // Where the handle was as a drag along the edge started, on the handle or on the opened bar.
    private void BeginDockDrag()
    {
        var (work, scale) = DockArea();
        _handleDragStartCentre = RealtimeBarDock.RestoreCentre(_dockTop, work, scale, BarCentre());
    }

    // The handle and the bar beside it, moved together up or down the edge, never off it.
    private void DragDock(System.Drawing.Point pressStart, System.Drawing.Point now)
    {
        if (!DockShown) return;

        var (work, scale) = DockArea();
        var centre = RealtimeBarDock.DraggedCentre(_handleDragStartCentre, pressStart, now, work, scale);
        _dockTop = RealtimeBarDock.StoreCentre(centre, work, scale);
        PlaceDocked();
    }

    // ── Dragging the opened bar ───────────────────────────────────────────────────────────────

    private bool _barDockDragging;
    private System.Drawing.Point _barDockDragStartMouse;
    private double? _barDockDragStartTop;

    /// <summary>
    /// A press on the opened bar, off its buttons: the bar and its handle go up and down the edge with
    /// the pointer, as they do from the handle. Tucked away, the bar takes no presses at all.
    /// </summary>
    private bool StartBarDockDrag()
    {
        if (_dock != RealtimeBarDockState.Open) return false;

        FinishMotion();
        BeginDockDrag();
        _barDockDragging = true;
        _barDockDragStartMouse = System.Windows.Forms.Control.MousePosition;
        _barDockDragStartTop = _dockTop;
        return true;
    }

    private void DragBarAlongDock() =>
        DragDock(_barDockDragStartMouse, System.Windows.Forms.Control.MousePosition);

    /// <summary>Let go, or the press was lost: kept as a drag on the handle is, if it moved the dock.</summary>
    private void EndBarDockDrag()
    {
        if (!_barDockDragging) return;
        _barDockDragging = false;
        if (_dockTop != _barDockDragStartTop) RaiseDockChanged();
    }

    private void CloseDock()
    {
        DisarmAutoTuck();
        StopMotion();
        FlushDockChanged();
        _handle?.Close();
        _handle = null;
    }

    /// <summary>
    /// Keeps the change once the motion it starts is over. Keeping it writes the whole settings file
    /// on this thread, and that belongs after the bar has answered the press, not before.
    /// </summary>
    private void QueueDockChanged() => _dockChangeQueued = true;

    private void FlushDockChanged()
    {
        if (!_dockChangeQueued) return;
        _dockChangeQueued = false;
        RaiseDockChanged();
    }

    private void RaiseDockChanged()
    {
        DockChanged?.Invoke(this, new RealtimeBarDockChange(RealtimeBarDock.ToSettings(_dock), _dockTop));
    }

    // ── Tucking itself away ───────────────────────────────────────────────────────────────────

    // How often the pointer is looked at while a tuck is waited for: often enough that the delays are
    // kept to within a frame or two, and only while the bar is opened out at the edge.
    private static readonly TimeSpan AutoTuckLookInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Starts waiting for the opened bar to be left alone — <see cref="RealtimeBarDock.ArrivalTuckDelay"/>
    /// after arriving at the edge, <see cref="RealtimeBarDock.LeaveTuckDelay"/> after being opened from
    /// the handle — and then tucks it away.
    /// </summary>
    private void ArmAutoTuck(bool arriving)
    {
        if (arriving) _autoTuck.Arrived();
        else _autoTuck.Opened();

        if (_autoTuckWatch is null)
        {
            _autoTuckWatch = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input)
            {
                Interval = AutoTuckLookInterval
            };
            _autoTuckWatch.Tick += (_, _) => WatchAutoTuck();
        }

        _autoTuckWatch.Start();
    }

    private void DisarmAutoTuck()
    {
        _autoTuck.Disarm();
        _autoTuckWatch?.Stop();
    }

    /// <summary>
    /// One look at the pointer for <see cref="RealtimeBarDockAutoTuck"/>. Polled rather than told by
    /// the two windows' own enter and leave: the bar and its handle are separate windows with a gap
    /// between them, and the bar stops taking the mouse while it moves.
    /// </summary>
    private void WatchAutoTuck()
    {
        if (!_autoTuck.Armed || _dock != RealtimeBarDockState.Open || !DockShown)
        {
            DisarmAutoTuck();
            return;
        }

        // A slide or a trip under way is not the pointer leaving: the count waits for it to end.
        if (_motion is not null) return;

        // Anything hanging off the bar, a drag along the edge or a press not yet let go keeps it open —
        // the press may be on the handle, or one that is about to open something.
        var held = !_placed || !IsVisible
            || _panel is not null || _appearance is not null || _profiles is not null || _framings is not null
            || Labels.IsOpen
            || _barDockDragging
            || System.Windows.Forms.Control.MouseButtons != System.Windows.Forms.MouseButtons.None;

        var pointerOn = !held && RealtimeBarDock.InTuckZone(
            System.Windows.Forms.Control.MousePosition, PhysicalRect(RootChrome), _handleBounds);

        if (_autoTuck.Update(_autoTuckClock.Elapsed, pointerOn, held)) TuckItselfAway();
    }

    /// <summary>Open → closed with nobody on the bar: the same slide into the handle as a click on it.</summary>
    private void TuckItselfAway()
    {
        _autoTuckWatch?.Stop();
        Log.Info("Realtime bar tucked itself away");

        _dock = RealtimeBarDockState.Closed;
        _handle?.SetOpen(false);
        PutAwayForDock("bar tucked itself away");
        SetTakesMouse(false);
        Animate(RealtimeBarDock.SlideDuration, ApplySlide, () => ApplySlide(1));
    }

    // ── Geometry ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The work area the bar docks into and that monitor's scale. The session's screen is the bar's:
    /// the bar is never let off it.
    /// </summary>
    private (System.Drawing.Rectangle Work, double Scale) DockArea()
    {
        var monitors = System.Windows.Forms.Screen.AllScreens
            .Select(screen => (screen.Bounds, screen.WorkingArea))
            .ToList();
        var work = RealtimeBarDock.WorkAreaFor(_screenBounds, monitors);
        if (work.IsEmpty) work = _screenBounds;

        var scale = ScreenGeometry.ScaleAt(work.Left + work.Width / 2, work.Top + work.Height / 2);
        return (work, scale);
    }

    // The visible bar relative to the window, in pixels: the window carries a margin for the
    // shadow, and it is the bar itself that has to line up with the handle. RootChrome rather than
    // Chrome, which the slide moves.
    private System.Drawing.Rectangle ChromeInWindow()
    {
        var window = ScreenGeometry.PhysicalBounds(this);
        var chrome = PhysicalRect(RootChrome);
        return new System.Drawing.Rectangle(
            chrome.Left - window.Left, chrome.Top - window.Top, chrome.Width, chrome.Height);
    }

    // The height of the bar's middle on screen, from where the bar is meant to be rather than from
    // where an unfinished move has it.
    private int BarCentre()
    {
        var chrome = ChromeInWindow();
        return _position.Y + chrome.Top + chrome.Height / 2;
    }

    private System.Drawing.Point ClampedIntoScreen(System.Drawing.Point position) => new(
        Math.Clamp(position.X, _screenBounds.Left, Math.Max(_screenBounds.Left, _screenBounds.Right - PhysicalWidth)),
        Math.Clamp(position.Y, _screenBounds.Top, Math.Max(_screenBounds.Top, _screenBounds.Bottom - PhysicalHeight)));

    private void MoveBar(System.Drawing.Point position)
    {
        _position = position;
        ScreenGeometry.MoveToPhysical(this, position.X, position.Y);
    }

    private void StepBar(System.Drawing.Point position)
    {
        if (position == _position) return;
        _position = position;
        ScreenGeometry.StepToPhysical(this, position.X, position.Y);
    }

    // The trips between framing and the edge move the bar's top right corner rather than its window
    // position: the text on the capsule can change on the way — 載入模型中… comes and goes as
    // translation starts — and the width that changes with it is taken off the left end, with the
    // right edge held (see OnWindowPosChanging). A trip worked out for the width it set off with
    // would leave the bar short of the handle by the difference, and jump the rest at the end.
    private System.Drawing.Point RightEdge(System.Drawing.Point position) =>
        new(position.X + ScreenGeometry.PhysicalBounds(this).Width, position.Y);

    private void StepBarRightEdge(System.Drawing.Point rightEdge) =>
        StepBar(new System.Drawing.Point(rightEdge.X - ScreenGeometry.PhysicalBounds(this).Width, rightEdge.Y));

    /// <summary>
    /// Whether the mouse reaches the bar. Both halves: the window's style lets presses through to
    /// what is underneath, and hit testing has WPF let go of a button it already thinks is hovered.
    /// </summary>
    private void SetTakesMouse(bool takes)
    {
        RootChrome.IsHitTestVisible = takes;
        WindowStyles.SetClickThrough(this, !takes);
    }

    /// <summary>
    /// How far the bar has slid into its handle: 0 all there, 1 gone. The content moves right by
    /// its layout margin and is cut off at the bar's own right edge, which is the edge that sits
    /// against the handle.
    /// </summary>
    private void ApplySlide(double hidden)
    {
        var width = RootChrome.ActualWidth;
        var dx = Math.Round(Math.Clamp(hidden, 0, 1) * width);

        SlideHost.Margin = dx == 0 ? new Thickness(0) : new Thickness(dx, 0, -dx, 0);

        // All the way in, nothing is drawn at all — not only nothing inside the clip. The bar's width
        // goes on changing with its text while it is tucked away, and a wider bar would otherwise
        // show its left end past an offset measured for the narrower one.
        SlideHost.Visibility = hidden >= 1 ? Visibility.Hidden : Visibility.Visible;

        // Left, top and bottom well past the bar, so its shadow is not cut: only the right edge clips.
        RootChrome.Clip = dx == 0
            ? null
            : new RectangleGeometry(new Rect(-40, -40, width + 40, RootChrome.ActualHeight + 80));
    }

    // ── Motion ────────────────────────────────────────────────────────────────────────────────

    private sealed class DockMotion(TimeSpan duration, Action<double> step, Action? done)
    {
        public readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        public readonly RealtimeBarDockClock Progress = new(duration);
        public readonly Action<double> Step = step;
        public readonly Action? Done = done;
    }

    /// <summary>
    /// Runs <paramref name="step"/> once a frame with the eased progress, 0 to 1, for
    /// <paramref name="duration"/>, then <paramref name="done"/>. One motion at a time: a new one
    /// finishes the one before at its end state first.
    /// </summary>
    private void Animate(TimeSpan duration, Action<double> step, Action? done)
    {
        FinishMotion();

        _motion = new DockMotion(duration, step, done);
        CompositionTarget.Rendering += OnMotionFrame;
        step(0);
    }

    private void OnMotionFrame(object? sender, EventArgs e)
    {
        if (_motion is not { } motion) return;

        if (motion.Progress.Frame(motion.Clock.Elapsed) is not { } progress) return;

        if (progress >= 1) CompleteMotion();
        else motion.Step(progress);
    }

    // The current motion to its end, and whatever it chains on — the trip to the edge goes on into
    // the slide — so the bar is left at rest in the state the dock says.
    private void FinishMotion()
    {
        for (var guard = 0; _motion is not null && guard < 4; guard++) CompleteMotion();
        StopMotion();
    }

    private void CompleteMotion()
    {
        if (_motion is not { } motion) return;

        StopMotion();
        motion.Step(1);
        motion.Done?.Invoke();

        // Unless it went on into another motion, which keeps it at its own end.
        if (_motion is null) FlushDockChanged();
    }

    private void StopMotion()
    {
        if (_motion is null) return;
        _motion = null;
        CompositionTarget.Rendering -= OnMotionFrame;
    }
}
