using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using NLog;
using OverTranslate.Layout;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Views.Capture;
using OverTranslate.Views.Overlay;
using OverTranslate.Views.Pin;
using OverTranslate.Views.Realtime;
using OverTranslate.Views.Settings;
using OverTranslate.Views.Shell;
using OverTranslate.Views.Translation;
using CaptureStage = OverTranslate.Services.MemoryUsageLog.Stage;

namespace OverTranslate.Views;

public partial class MainWindow : Window
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private NotifyIcon? _notifyIcon;
    private TrayMenuWindow? _trayMenu;
    private GlobalHotkey? _hotkey;
    private GlobalHotkey? _windowHotkey;
    private GlobalHotkey? _realtimePauseHotkey;
    private GlobalHotkey? _quickLookupHotkey;
    private GlobalHotkey? _quickTranslateHotkey;
    private GlobalHotkey? _realtimeCompareHotkey;
    // Whether the 原文對照 key has been asked for in the session that is up, so a session gets one
    // attempt and one message if another program holds the combination — see SyncSessionHotkey.
    private bool _realtimeCompareHotkeyTried;
    // 隱藏譯文's key, held on the same terms as 原文對照's.
    private GlobalHotkey? _realtimeHideHotkey;
    private bool _realtimeHideHotkeyTried;
    // The capture toolbar's buttons (#475), held while a toolbar is up — see SyncCaptureToolbarHotkeys.
    // One attempt and one message per capture, as above per session.
    private GlobalHotkey? _captureToggleHotkey;
    private bool _captureToggleHotkeyTried;
    private GlobalHotkey? _captureCopyTextHotkey;
    private bool _captureCopyTextHotkeyTried;
    private GlobalHotkey? _captureEditSelectionHotkey;
    private bool _captureEditSelectionHotkeyTried;
    private GlobalHotkey? _capturePinHotkey;
    private bool _capturePinHotkeyTried;
    private GlobalAuxiliaryHotkeys? _auxiliaryHotkeys;
    private OverlayWindow? _overlayWindow;
    private ScreenCaptureWindow? _captureWindow;
    private ToolbarWindow? _toolbarWindow;
    private AnnotationPanelWindow? _annotationPanel; // only while 標記 is on
    private AnnotationShortcutHook? _annotationKeys;  // likewise
    private readonly PinBoard _pins = new();
    internal PinBoard Pins => _pins;

    // Which tool 標記 has in hand. Reset by every new capture and kept nowhere else: what it is for
    // is closing the panel and reopening it inside one capture without putting the tool down. The
    // colour and the widths are preferences and live in CaptureSettings.Annotation instead.
    private Models.AnnotationTool _annotationTool = AnnotationPanelWindow.DefaultTool;
    private GlobalEscapeHook? _escapeHook; // lives for the whole capture session, see CloseAll
    private SystemRecoveryYield? _recoveryYield; // same lifetime; lets Task Manager out from under the layers
    private CaptureCopyKeyHook? _copyKey; // Ctrl+C 複製截圖, for the capture's whole life; see SyncCaptureCopyKey
    private readonly PendingCaptureCopy _pendingCopy = new(); // a Ctrl+C taken before the toolbar was up
    private CancellationTokenSource? _sessionCts; // cancelled on teardown so abandoned work stops
    // Recognition and translation are not owned here — see AppServices. This window is one of two
    // callers, not the holder, and the call sites below name AppServices directly so that reading
    // any one of them shows where the engine comes from.

    // The voice for the capture toolbar's speak button. Its own instance rather than the
    // translation page's: the two are separate places with separate stop buttons, and one shared
    // player would have the page's speaker silently stop a capture that is still reading.
    private readonly TtsService _tts = new();

    // Kept alive so toolbar translate can re-run OCR/translation on the current selection
    private List<OcrTextBlock> _lastOcrBlocks = [];

    // Shared by 翻譯 and 複製原文: both recognise the same crop with the same arguments.
    private readonly CaptureOcrReuse _ocrReuse = new();
    private OverOcrModel.Installation? _lastCaptureReader;

    // What the translator answered, one entry per group. Copying, the translation window and the
    // toolbar read this, and they must keep reading it: placement below may cut a group up so that
    // each source line gets its own share on screen, and a sentence handed back to the user in
    // pieces is a worse answer than the one it was translated as.
    private List<TranslatedBlock> _lastTranslatedBlocks = [];

    // The same translation after placement, with the colours sampled from underneath each of these
    // boxes. This is what the overlay draws, and the only list whose indices line up with it.
    private List<TranslatedBlock> _lastColoredBlocks = [];

    // Built alongside those colours and kept with them, so the overlay restored after a failed
    // re-translation is the overlay that was there — bubble backgrounds included.
    private CaptureBubbleBackdrop? _lastBackdrop;
    private double _lastSelPhysLeft;
    private double _lastSelPhysTop;
    private double _lastSelPhysWidth;
    private double _lastSelPhysHeight;
    private bool _lastVerticalText;
    // The target those bubbles are in. Restoring them after a failed re-translation into another
    // target used to draw them in the new target's font and punctuation forms — Japanese columns
    // in Segoe UI, once the new target was one set across (#315).
    private string _lastTargetLang = "";
    private int _selectionSessionId;

    // 過濾數字與縮寫 over the capture on screen: what was asked for and answered, group by group,
    // with the shapes and the request the bubbles were drawn from, so the switch can be turned
    // either way without translating again what already has an answer. Null until a translation
    // is on screen, and while one is on its way.
    private CaptureFilteredTranslation? _captureFilter;
    private CaptureBubbleShapes? _captureFilterShapes;
    private TranslateRequest? _captureFilterRequest;
    // A translation of this capture is on its way: the switch waits for it — see ApplyCaptureFilter.
    private bool _captureTranslating;

    // What the translation on screen was made with that the fields above do not say: the service,
    // and whether a backup engine answered. Both are part of what 編輯框選範圍 puts back.
    private Models.TranslationProvider _lastProvider;
    private Services.Providers.EngineUsage? _lastEngineUsage;

    // The translation 編輯框選範圍 took off the screen, for 翻譯 to put back when nothing changed.
    private readonly CaptureReframe _reframe = new();

    public MainWindow()
    {
        InitializeComponent();
    }

    public void InitializeApp()
    {
        var helper = new WindowInteropHelper(this);
        var hwnd = helper.EnsureHandle();
        ThemeService.WatchSystemTheme(HwndSource.FromHwnd(hwnd));

        // The service reports every end of playback — natural, failed, or stopped — and the toolbar
        // button has to come back from ⏹ to the speaker whichever it was. Start is reflected on the
        // press instead, so the icon does not wait on the fetch.
        _tts.StateChanged += (_, _) => _toolbarWindow?.SetSpeaking(_tts.IsActive);

        InitNotifyIcon();
        RegisterHotkey();
        ShowStartupBalloon();

        // The one thing about a realtime session that has to reach the user outside this
        // application: the window they were watching closed, so the session is over and they are
        // looking at whatever was behind it.
        RealtimeSessionController.Instance.SessionEnded += OnRealtimeSessionEnded;

        // A session composes the monitor without this application's overlays and cannot be told
        // about a window created after it started, so a popup left up would be read back into the
        // subtitles — see OnQuickLookupHotkeyPressed, which is the half that keeps a new one out.
        RealtimeSessionController.Instance.StateChanged += OnRealtimeStateChanged;

        // Ctrl+C 複製截圖 switched in the toolbar's menu mid-capture takes effect there and then.
        SettingsService.Instance.CaptureOptionsChanged += (_, _) => SyncCaptureCopyKey();
    }

    private void OnRealtimeStateChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(() =>
        {
            SyncSessionHotkeys();
            if (!RealtimeSessionController.Instance.IsActive) return;

            QuickLookup.QuickLookupWindow.Dismiss();
            QuickTranslate.QuickTranslateHintWindow.Dismiss();
        }));

    private void OnRealtimeSessionEnded(object? sender, string message) =>
        Dispatcher.Invoke(() => ShowTrayNotification(
            LocalizationService.Get("S.Realtime.SessionEndedTitle"), message));

    private void InitNotifyIcon()
    {
        _notifyIcon = new NotifyIcon
        {
            Icon = AppIconService.CreateTrayIcon(),
            Text = "OverTranslate",
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)  OnTrayLeftClick();
            if (e.Button == MouseButtons.Right) ShowTrayMenu();
        };
    }

    /// <summary>
    /// Binds the shortcuts the settings say should be live, highest priority first.
    /// </summary>
    /// <remarks>
    /// Through <see cref="HotkeyBindings"/> rather than one <c>Register</c> call per shortcut,
    /// because two of them can want the same combination and Windows resolves that badly: it keys a
    /// registration by window and combination, so the second claim is refused, <c>RegisterHotKey</c>
    /// returns false, and nothing else happens — one shortcut stops working and no code here would
    /// know which. Which one lost would also be whichever happened to be registered second, an
    /// ordering nobody chose.
    ///
    /// The settings page refuses to RECORD a combination another shortcut holds, so this is not
    /// reachable by editing. It is reachable two other ways, and both are the point: settings.json is
    /// a text file someone can edit, and shipping a new shortcut hands every existing installation a
    /// default it never agreed to — anyone already using that combination for something else would
    /// have had one of the two go quiet.
    ///
    /// A shortcut with no action would be absent from the table below rather than registered against
    /// nothing: claiming a combination globally takes it away from every other application, which is
    /// a real cost to pay for a key that would do nothing.
    /// </remarks>
    private void RegisterHotkey()
    {
        var settings = SettingsService.Instance.Current;
        var hwnd = new WindowInteropHelper(this).Handle;

        _hotkey = new GlobalHotkey(GlobalHotkey.CaptureId);
        _hotkey.HotkeyPressed += OnHotkeyPressed;

        // Deliberately quiet, unlike the one above: no startup notification and nothing in the
        // interface naming it. It saves a trip to the tray for a user who already knows it is
        // there, and a user who does not loses nothing by never finding it.
        _windowHotkey = new GlobalHotkey(GlobalHotkey.TranslationWindowId);
        _windowHotkey.HotkeyPressed += OnTranslationWindowHotkeyPressed;

        _realtimePauseHotkey = new GlobalHotkey(GlobalHotkey.RealtimePauseId);
        _realtimePauseHotkey.HotkeyPressed += OnRealtimePauseHotkeyPressed;

        _quickLookupHotkey = new GlobalHotkey(GlobalHotkey.QuickLookupId);
        _quickLookupHotkey.HotkeyPressed += OnQuickLookupHotkeyPressed;

        _quickTranslateHotkey = new GlobalHotkey(GlobalHotkey.QuickTranslateId);
        _quickTranslateHotkey.HotkeyPressed += OnQuickTranslateHotkeyPressed;

        // Created here like the rest but not registered with them: see SyncSessionHotkey.
        _realtimeCompareHotkey = new GlobalHotkey(GlobalHotkey.RealtimeCompareId);
        _realtimeCompareHotkey.HotkeyPressed += OnRealtimeCompareHotkeyPressed;
        _realtimeHideHotkey = new GlobalHotkey(GlobalHotkey.RealtimeHideId);
        _realtimeHideHotkey.HotkeyPressed += OnRealtimeHideHotkeyPressed;
        // Likewise: see SyncCaptureToolbarHotkeys.
        _captureToggleHotkey = new GlobalHotkey(GlobalHotkey.CaptureToggleId);
        _captureToggleHotkey.HotkeyPressed += (_, _) => OnCaptureToolbarShortcut(HotkeyAction.CaptureToggle);
        _captureCopyTextHotkey = new GlobalHotkey(GlobalHotkey.CaptureCopyTextId);
        _captureCopyTextHotkey.HotkeyPressed += (_, _) => OnCaptureToolbarShortcut(HotkeyAction.CaptureCopyText);
        _captureEditSelectionHotkey = new GlobalHotkey(GlobalHotkey.CaptureEditSelectionId);
        _captureEditSelectionHotkey.HotkeyPressed += (_, _) => OnCaptureToolbarShortcut(HotkeyAction.CaptureEditSelection);
        _capturePinHotkey = new GlobalHotkey(GlobalHotkey.CapturePinId);
        _capturePinHotkey.HotkeyPressed += (_, _) => OnCaptureToolbarShortcut(HotkeyAction.CapturePin);

        var hooks = new Dictionary<HotkeyAction, GlobalHotkey>
        {
            [HotkeyAction.Capture] = _hotkey,
            [HotkeyAction.TranslationWindow] = _windowHotkey,
            [HotkeyAction.RealtimePause] = _realtimePauseHotkey,
            [HotkeyAction.QuickLookup] = _quickLookupHotkey,
            [HotkeyAction.QuickTranslate] = _quickTranslateHotkey,
        };

        var resolved = HotkeyBindings.Resolve(settings);
        foreach (var binding in resolved)
        {
            if (binding.ShadowedBy is { } holder)
            {
                // Warn rather than Debug: the user pressed a key and nothing happened, and this line
                // is the only place that says why.
                Log.Warn(
                    "Hotkey {Action} not registered: {Holder} already claims that trigger",
                    binding.Action, holder);
                continue;
            }

            // Reachable through a hand-edited settings.json or one an older version wrote — the
            // settings page refuses to record it — and refused here for the reason it is refused
            // there: a bare typing key, or the Ctrl+C / Ctrl+V this application sends itself.
            if (binding.Refused)
            {
                Log.Warn(
                    "Hotkey {Action} treated as not set: the stored {Display} (modifiers {Modifiers}, key {VirtualKey}) cannot be bound",
                    binding.Action, HotkeyBindings.DisplayFor(settings, binding.Action),
                    binding.Trigger.Modifiers, binding.Trigger.VirtualKey);
                continue;
            }

            if (!binding.Enabled)
            {
                Log.Info("Hotkey {Action} is not set", binding.Action);
                continue;
            }

            if (binding.InputKind == OverTranslate.Models.ShortcutInputKind.Keyboard &&
                hooks.TryGetValue(binding.Action, out var hook))
            {
                hook.Register(hwnd, binding.Modifiers, binding.VirtualKey);
            }
        }

        _auxiliaryHotkeys = new GlobalAuxiliaryHotkeys();
        _auxiliaryHotkeys.ShortcutPressed += OnAuxiliaryHotkeyPressed;
        _auxiliaryHotkeys.Register(resolved);

        SyncSessionHotkeys();
        SyncCaptureToolbarHotkeys();
    }

    /// <summary>
    /// Holds the 原文對照 and 隱藏譯文 combinations while a realtime session is up, and only then (#398).
    /// </summary>
    /// <remarks>
    /// <para>The other shortcuts are registered from startup because each one starts something.
    /// These only act on a session, so outside one they would do nothing — while still taking the
    /// combination from every other application, which is what registering a hotkey does. Held for
    /// the session, the cost is paid only by someone who is using the feature it belongs to.</para>
    ///
    /// <para>Run when a session starts or ends and after the shortcuts are rebound. A refusal from
    /// Windows — another program got there first — is said once per session on the bar, the one
    /// place the user is looking when the key does nothing. The mouse and controller buttons need
    /// none of this: they are observed, never held, and the press is ignored with no session.</para>
    /// </remarks>
    private void SyncSessionHotkeys()
    {
        SyncSessionHotkey(
            _realtimeCompareHotkey, HotkeyAction.RealtimeCompare, ref _realtimeCompareHotkeyTried,
            "S.Realtime.CompareHotkeyTaken");
        SyncSessionHotkey(
            _realtimeHideHotkey, HotkeyAction.RealtimeHide, ref _realtimeHideHotkeyTried,
            "S.Realtime.HideHotkeyTaken");
    }

    private void SyncSessionHotkey(GlobalHotkey? hotkey, HotkeyAction action, ref bool tried, string takenKey)
    {
        var controller = RealtimeSessionController.Instance;
        if (SyncHeldHotkey(hotkey, action, controller.IsActive, ref tried) is { } taken)
            controller.ShowShortcutProblem(LocalizationService.Format(takenKey, taken));
    }

    /// <summary>
    /// Holds the capture toolbar's three shortcuts while a capture's toolbar is up, and only then (#475).
    /// </summary>
    /// <remarks>
    /// On the terms of <see cref="SyncSessionHotkeys"/>, the toolbar standing in for the session: each
    /// key presses a button on it, so with no toolbar there is nothing for it to do. Run when the
    /// toolbar comes up or goes, and after the shortcuts are rebound. A refusal from Windows is said
    /// once per capture, on the toolbar.
    /// </remarks>
    private void SyncCaptureToolbarHotkeys()
    {
        SyncCaptureToolbarHotkey(_captureToggleHotkey, HotkeyAction.CaptureToggle,
            ref _captureToggleHotkeyTried, "S.Settings.CaptureToggleHotkey");
        SyncCaptureToolbarHotkey(_captureCopyTextHotkey, HotkeyAction.CaptureCopyText,
            ref _captureCopyTextHotkeyTried, "S.Settings.CaptureCopyTextHotkey");
        SyncCaptureToolbarHotkey(_captureEditSelectionHotkey, HotkeyAction.CaptureEditSelection,
            ref _captureEditSelectionHotkeyTried, "S.Settings.CaptureEditSelectionHotkey");
        SyncCaptureToolbarHotkey(_capturePinHotkey, HotkeyAction.CapturePin,
            ref _capturePinHotkeyTried, "S.Settings.CapturePinHotkey");
    }

    private void SyncCaptureToolbarHotkey(GlobalHotkey? hotkey, HotkeyAction action, ref bool tried, string nameKey)
    {
        var toolbar = _toolbarWindow;
        if (SyncHeldHotkey(hotkey, action, toolbar is not null, ref tried) is { } taken)
        {
            toolbar!.ShowNotice(
                LocalizationService.Get(nameKey),
                LocalizationService.Format("S.Toolbar.HotkeyTaken", taken),
                NoticeKind.Error);
        }
    }

    /// <summary>
    /// Registers a shortcut that is held only while what it acts on is up, or lets it go.
    /// </summary>
    /// <returns>
    /// The shortcut's display text when another program holds it and this is the first refusal
    /// since <paramref name="live"/> last went false — the one time it is worth saying — else null.
    /// </returns>
    private string? SyncHeldHotkey(GlobalHotkey? hotkey, HotkeyAction action, bool live, ref bool tried)
    {
        if (hotkey is null) return null;

        var settings = SettingsService.Instance.Current;
        var binding = HotkeyBindings.Resolve(settings).Single(b => b.Action == action);
        var wanted = live &&
                     binding.IsActive &&
                     binding.InputKind == OverTranslate.Models.ShortcutInputKind.Keyboard &&
                     HotkeyBindings.IsBindable(binding.Trigger);

        if (!wanted)
        {
            hotkey.Unregister();
            if (!live) tried = false;
            return null;
        }

        if (hotkey.IsRegistered) return null;

        var display = HotkeyBindings.DisplayFor(settings, action);
        hotkey.Register(new WindowInteropHelper(this).Handle, binding.Modifiers, binding.VirtualKey);
        if (hotkey.IsRegistered)
        {
            Log.Info("Held hotkey {Action} registered", action);
            return null;
        }

        Log.Warn("Held hotkey {Action} {Display} is held by another program", action, display);
        if (tried) return null;
        tried = true;
        return display;
    }

    /// <summary>
    /// One of the capture toolbar's shortcuts, from the keyboard or the input listener: presses its
    /// button, or does nothing with no toolbar up — a mouse or controller button is observed even then.
    /// </summary>
    private void OnCaptureToolbarShortcut(HotkeyAction action) => Dispatcher.Invoke(() =>
    {
        if (CaptureToolbarShortcuts.Press(action, _toolbarWindow))
            Log.Info("Capture toolbar shortcut {Action} pressed", action);
    });

    private void OnRealtimeCompareHotkeyPressed(object? sender, EventArgs e) =>
        Dispatcher.Invoke(() => RealtimeSessionController.Instance.ToggleCompareFromShortcut());

    private void OnRealtimeHideHotkeyPressed(object? sender, EventArgs e) =>
        Dispatcher.Invoke(() => RealtimeSessionController.Instance.ToggleTranslationHiddenFromShortcut());

    /// <param name="copiedSince">
    /// Set when the shortcut was Ctrl+C+C, whose first Ctrl+C already copied the selection — see
    /// <see cref="SelectedTextReader.ReadAsync"/>. Only the two features that read a selection use it.
    /// </param>
    private void OnAuxiliaryHotkeyPressed(HotkeyAction action, uint? copiedSince)
    {
        switch (action)
        {
            case HotkeyAction.Capture:
                OnHotkeyPressed(this, EventArgs.Empty);
                break;
            case HotkeyAction.TranslationWindow:
                OnTranslationWindowHotkeyPressed(this, EventArgs.Empty);
                break;
            case HotkeyAction.RealtimePause:
                OnRealtimePauseHotkeyPressed(this, EventArgs.Empty);
                break;
            case HotkeyAction.QuickLookup:
                StartQuickLookup(pinned: false, copiedSince);
                break;
            case HotkeyAction.QuickTranslate:
                RunQuickTranslate(copiedSince);
                break;
            case HotkeyAction.RealtimeCompare:
                OnRealtimeCompareHotkeyPressed(this, EventArgs.Empty);
                break;
            case HotkeyAction.RealtimeHide:
                OnRealtimeHideHotkeyPressed(this, EventArgs.Empty);
                break;
            case HotkeyAction.CaptureToggle:
            case HotkeyAction.CaptureCopyText:
            case HotkeyAction.CaptureEditSelection:
            case HotkeyAction.CapturePin:
                OnCaptureToolbarShortcut(action);
                break;
        }
    }

    private void ShowStartupBalloon()
    {
        var hotkeyDisplay = SettingsService.Instance.Current.HotkeyDisplay;
        var shortcutText = string.IsNullOrWhiteSpace(hotkeyDisplay)
            ? LocalizationService.Get("S.Main.DefaultShortcutName")
            : hotkeyDisplay;

        ShowTrayNotification(
            LocalizationService.Get("S.Main.MinimizedTitle"),
            LocalizationService.Format("S.Main.MinimizedBody", shortcutText));
    }

    /// <summary>
    /// A notification through the tray icon, which Windows presents in its own notification centre.
    /// </summary>
    /// <remarks>
    /// The notice on the capture toolbar (<see cref="ToolbarWindow.ShowNotice"/>) is for things that
    /// belong to a capture — it appears on the bar the user just pressed and disappears with it.
    /// Something the user caused from outside any capture, such as a shortcut that declined to start
    /// one, has no such anchor, and telling them through the shell they already associate with this
    /// application is both less startling and something they can go back and read.
    /// </remarks>
    private void ShowTrayNotification(string title, string message)
    {
        if (_notifyIcon == null) return;

        _notifyIcon.BalloonTipTitle = title;
        _notifyIcon.BalloonTipText = message;
        _notifyIcon.BalloonTipIcon = ToolTipIcon.Info;
        _notifyIcon.ShowBalloonTip(3000);
    }

    /// <summary>
    /// Rebinds every shortcut, after any one of them has been changed.
    /// </summary>
    /// <remarks>
    /// All of them rather than the one that changed, because the cost is two Win32 calls and the
    /// alternative is a second entry point that has to be kept in step with which setting the
    /// settings page happened to write.
    /// </remarks>
    public void ReRegisterHotkey()
    {
        _hotkey?.Unregister();
        _windowHotkey?.Unregister();
        _realtimePauseHotkey?.Unregister();
        _quickLookupHotkey?.Unregister();
        _quickTranslateHotkey?.Unregister();
        _realtimeCompareHotkey?.Unregister();
        _realtimeHideHotkey?.Unregister();
        _captureToggleHotkey?.Unregister();
        _captureCopyTextHotkey?.Unregister();
        _captureEditSelectionHotkey?.Unregister();
        _capturePinHotkey?.Unregister();
        _auxiliaryHotkeys?.Dispose();
        _auxiliaryHotkeys = null;
        RegisterHotkey();
    }

    /// <summary>
    /// Starts a capture, standing a running realtime session down for its duration.
    /// </summary>
    /// <remarks>
    /// This shortcut used to pause and resume a running session, on the reasoning that a session
    /// rules a capture out anyway — so the key was free for the whole of a session that may run for
    /// hours, and pausing is what a user in front of one keeps needing. It was still one key with two
    /// meanings, and the reader could neither choose what to press for the frequent one nor put it
    /// where their hands are while a game has the screen. 暫停 / 繼續 has its own shortcut now — see
    /// <see cref="OnRealtimePauseHotkeyPressed"/> — and this key means the one thing it is named after.
    ///
    /// A session no longer turns the key away. It stands down instead — paused and off the screen for
    /// as long as the capture is up, then back the way it was; see
    /// <see cref="Services.Realtime.RealtimeCaptureInterlude"/> for why that is better than the
    /// refusal it replaces. Block framing is the one state still refused, and silently: the user is
    /// mid-gesture on a layer covering the whole screen, and a notification about a second feature is
    /// not what that press is asking about.
    /// </remarks>
    private void OnHotkeyPressed(object? sender, EventArgs e) =>
        Dispatcher.Invoke(() => RunCaptureYieldingRealtimeAsync("hotkey"));

    /// <summary>
    /// Starts a capture from the 截圖翻譯 button on a running session's own control bar.
    /// </summary>
    /// <remarks>
    /// The same door as the shortcut, opened by someone who is looking at the session rather than
    /// remembering a key. Nothing here is specific to that: the bar goes off the screen with the
    /// rest of the session's layers, exactly as it does for a capture started any other way.
    /// </remarks>
    public void StartCaptureFromRealtimeBar() =>
        Dispatcher.Invoke(() => RunCaptureYieldingRealtimeAsync("realtime-bar"));

    /// <summary>
    /// A capture with a realtime session, if there is one, stood down around it.
    /// </summary>
    /// <remarks>
    /// Shared by the shortcut and the control bar so the two cannot answer differently. The nav
    /// rail's button has the same pair around it but hides the shell as well, which is why it keeps
    /// its own path.
    /// </remarks>
    private async Task RunCaptureYieldingRealtimeAsync(string origin)
    {
        if (!RealtimeSessionController.Instance.TryYieldToCapture()) return;

        try
        {
            await RunCaptureSessionAsync(origin);
        }
        finally
        {
            // A session left on screen keeps the realtime layers away until it is torn down, and
            // CloseAll is where they come back. Nothing here means the user cancelled during
            // selection — the session they interrupted must not be left stood down for it.
            if (!HasActiveSession)
                RealtimeSessionController.Instance.ResumeAfterCapture();
        }
    }

    /// <summary>
    /// The 即時翻譯 shortcut: each press is the next step from wherever a session is (#324).
    /// </summary>
    /// <remarks>
    /// <para>No session: block framing, as 選取翻譯區塊 on the page would — with the blocks from
    /// the last sitting put back, which is most of what makes this worth a key. Framing: 開始翻譯.
    /// Translating: pause and resume, which is all this key used to do. Ending stays with the bar's
    /// close button, as before.</para>
    ///
    /// <para>The first press frames rather than translating outright, even with blocks remembered.
    /// They are physical pixels from an earlier sitting over whatever was on the screen then; a
    /// press that put them back and started reading would translate the wrong places the moment
    /// the scene had moved, with nothing to show it had. One more press is the price of seeing
    /// them first.</para>
    ///
    /// <para>When the settings cannot start a session — no window picked, the picked one not open —
    /// the translation window opens on the page that can fix it, saying why. Not a notification:
    /// the press already asked for the screen to change, and the next thing the user has to do is
    /// on that page anyway. Silent only while a capture is up, which is the one rule every other
    /// shortcut here keeps too.</para>
    /// </remarks>
    private void OnRealtimePauseHotkeyPressed(object? sender, EventArgs e) =>
        Dispatcher.Invoke(OnRealtimeShortcut);

    private void OnRealtimeShortcut()
    {
        var controller = Views.Realtime.RealtimeSessionController.Instance;
        if (controller.IsActive)
        {
            if (controller.IsTranslating) controller.TogglePause();
            else controller.StartTranslatingFromShortcut();
            return;
        }

        if (IsCapturing) return;

        var quickStart = Views.Realtime.RealtimeQuickStart.From(SettingsService.Instance.Current);
        if (quickStart.Request is not { } request)
        {
            Log.Info("Realtime shortcut did not start a session: {Reason}", quickStart.RefusalKey);
            ShellWindow.ShowOrActivate(ShellPage.Realtime).ShowRealtimeShortcutRefusal(quickStart.RefusalKey!);
            return;
        }

        // Null when the shell is closed to the tray, which is the common case for a shortcut and
        // means there is nothing to put away.
        controller.Start(request, ShellWindow.Current);
    }

    /// <summary>
    /// Brings 取詞翻譯's popup up over whatever the user is reading, unpinned.
    /// </summary>
    /// <remarks>
    /// Not a toggle, unlike the shortcut below it: pressed again it refills the popup with the new
    /// selection rather than dismissing it, because the popup already goes away on its own and the
    /// thing a second press means is "this word now".
    ///
    /// Unpinned, because dismissing itself is what makes this shortcut cheap to press: it is used
    /// on a word mid-sentence, and a popup left behind after every press would be litter the user
    /// has to clear. <see cref="StartQuickLookupFromShell"/> is the door that opens it pinned.
    /// </remarks>
    private void OnQuickLookupHotkeyPressed(object? sender, EventArgs e) =>
        StartQuickLookup(pinned: false);

    /// <summary>
    /// Replaces the selection with its translation, in whatever the user is writing in.
    /// </summary>
    /// <remarks>
    /// Turned away in the same two states as 取詞翻譯 and for the same reasons — a capture in
    /// progress is a gesture of the user's not to be interrupted, and so are blocks being framed.
    /// A realtime session that is translating is not one of them (#326): replying in a chat whose
    /// other side is being translated is what someone would want both for at once, and the session
    /// leaves the card out of what it reads. Silently in both cases: this shortcut is silent whenever
    /// it has nothing to do, and one refusal that talks would be the exception nobody expects.
    /// </remarks>
    private void OnQuickTranslateHotkeyPressed(object? sender, EventArgs e) => RunQuickTranslate(null);

    private void RunQuickTranslate(uint? copiedSince) =>
        Dispatcher.Invoke(async () =>
        {
            if (HasActiveSession) return;
            if (RealtimeSessionController.Instance is { IsActive: true, IsTranslating: false }) return;

            await Views.QuickTranslate.QuickTranslateFlow.RunAsync(copiedSince);
        });

    /// <summary>
    /// Opens 取詞翻譯 from the shell window's nav rail, pinned.
    /// </summary>
    /// <remarks>
    /// Through <see cref="StartQuickLookup"/> rather than calling <c>SummonAsync</c> itself: the two
    /// states a popup must not appear in are about the screen, not about which control asked, and a
    /// second entry point with its own guards is one that can fall out of step with them. The rail's
    /// own button being disabled during a realtime session is a presentation detail on top of this,
    /// not a replacement for it.
    ///
    /// Pinned, which is the one thing this door does differently. Someone arriving by the shortcut
    /// has already been told what it does; someone who found the feature in the nav rail is meeting
    /// it, and a popup that dismissed itself the moment they looked back at their text would be a
    /// rule they were never told — they would press the button again, and again. The pin is on the
    /// popup's own header for them to turn off once they know.
    ///
    /// The shell stays where it is. Unlike a capture, this puts a popup over the screen rather than
    /// photographing it, so there is nothing to get out of the way of.
    /// </remarks>
    public void StartQuickLookupFromShell() => StartQuickLookup(pinned: true);

    /// <summary>
    /// The one way in to 取詞翻譯, holding the guards both doors have to pass.
    /// </summary>
    /// <remarks>
    /// Turned away in the two states where a window of ours must not appear, both of them gestures
    /// in progress. During a capture the user is framing or reading a screen of their own and a popup
    /// dropped into it takes the foreground away mid-gesture — the same reason the translation
    /// window stays out, and silent for the same reason. Framing realtime blocks is the same kind of
    /// moment, on a layer over the whole screen; that one is announced, because the shortcut is
    /// otherwise available everywhere and silence would read as breakage.
    ///
    /// A session that is translating no longer turns it away (#326). It used to, because the session
    /// would have read the popup back as part of the screen; it leaves every window of ours out of
    /// what it reads now, and keeps the popup above its subtitles.
    /// </remarks>
    private void StartQuickLookup(bool pinned, uint? copiedSince = null) =>
        Dispatcher.Invoke(async () =>
        {
            if (HasActiveSession) return;
            if (RefuseWhileFramingBlocks()) return;

            await Views.QuickLookup.QuickLookupWindow.SummonAsync(pinned, copiedSince);
        });

    /// <summary>
    /// Opens the translation window, and during a realtime session brings its layers to the front
    /// instead — the same two answers the tray icon gives, for the same reasons.
    /// </summary>
    /// <remarks>
    /// It never closes the window: every other way in opens or activates, and a shortcut that also
    /// dismissed would be the one thing in the application whose meaning depends on what is already
    /// on screen.
    ///
    /// Two states it does nothing in, for opposite reasons.
    ///
    /// A realtime session is not one of them. The window is no use during a session, but the
    /// shortcut is the fastest way to a control bar that something else has covered, so it does
    /// what the tray icon does and lifts the layers instead.
    ///
    /// A capture in progress is. The selection layer, the overlay and the toolbar are a single
    /// piece of work with its own controls, and dropping a window into the middle of it takes the
    /// foreground away from a screen the user is in the act of framing or reading. The toolbar has
    /// a button for everything reachable from there, so nothing is lost by staying out. Silently,
    /// unlike the capture shortcut's own refusal: that one announces itself because it is the
    /// feature's main entry point and its silence would read as breakage, while this is a
    /// convenience nothing advertises and a notification would be more intrusive than the miss.
    /// </remarks>
    /// <summary>
    /// Brings the shell up, or puts it away when it is already the window in front.
    /// </summary>
    /// <remarks>
    /// A toggle rather than a summons: this is a global shortcut, so it is pressed without looking
    /// for anything to click, and the way back out should be the same key rather than a trip to the
    /// window's own close button.
    ///
    /// Closed, not hidden — the shell is destroyed on close and rebuilt on the next open, which is
    /// what the tray menu's own close already does. IsActive rather than a foreground-window
    /// check: a global hotkey does not move focus, so the window that was in front when the key
    /// went down is still the active one when this runs.
    /// </remarks>
    private void OnTranslationWindowHotkeyPressed(object? sender, EventArgs e) =>
        Dispatcher.Invoke(() =>
        {
            if (HasActiveSession) return;

            if (ShellWindow.Current is { IsActive: true } shell)
            {
                shell.Close();
                return;
            }

            OnTrayLeftClick();
        });

    /// <summary>
    /// Turns 取詞翻譯 away while realtime blocks are being framed, and says why.
    /// </summary>
    /// <remarks>
    /// Only framing: a session that is translating leaves the popup out of what it reads (#326).
    /// Framing is a layer over the whole screen that the user is drawing on, and a popup opened into
    /// it would be under that layer a second later.
    ///
    /// Told rather than ignored, because the shortcut is otherwise available everywhere and silence
    /// would read as breakage — see <see cref="StartQuickLookup"/>, which is the only way in here.
    /// </remarks>
    private bool RefuseWhileFramingBlocks()
    {
        if (Views.Realtime.RealtimeSessionController.Instance is not { IsActive: true, IsTranslating: false })
            return false;

        ShowTrayNotification(
            LocalizationService.Get("S.Main.RealtimeRunningTitle"),
            LocalizationService.Get("S.Main.RealtimeRunningBody"));
        return true;
    }

    /// <summary>
    /// Starts a capture from the shell window's nav rail. The shell has to leave the screen first:
    /// <see cref="RunCaptureSessionAsync"/> grabs the desktop with a synchronous CopyFromScreen, so
    /// a still-visible shell ends up baked into the very image the user is about to select from.
    /// <see cref="WindowScreenPresence.HideAndWaitForScreen"/> is what makes that ordering real —
    /// it does not return until the compositor has presented a frame without the window.
    /// </summary>
    public void StartCaptureFromShell(Window shell)
    {
        // Stands a running session down exactly as the shortcut does, and refuses in the one state
        // that shortcut refuses in. The rail's button is disabled while blocks are being framed, so
        // this is the guard rather than the notice — but it is the one that actually enforces the
        // rule, and a disabled button is a presentation detail a future layout change could drop.
        if (!RealtimeSessionController.Instance.TryYieldToCapture()) return;

        if (HasActiveSession)
        {
            CloseAll("shell-button toggle");
            return;
        }

        _shellHiddenForCapture = shell;
        WindowScreenPresence.HideAndWaitForScreen(shell);

        // Started inline, not queued. This used to go through the dispatcher at Background
        // priority, which sits *below* Input: hiding the shell hands activation to another window
        // and the user is already moving the mouse toward what they want to select, so the queued
        // capture kept being overtaken by that input and started whenever the stream happened to
        // pause. There is nothing left to wait for either — HideAndWaitForScreen has already
        // cleared the screen, and the button whose press feedback the deferral used to protect is
        // no longer visible.
        _ = RunShellCaptureAsync();
    }

    private async Task RunShellCaptureAsync()
    {
        try
        {
            await RunCaptureSessionAsync("shell-button");
        }
        catch (Exception ex)
        {
            // Nothing awaits this task, so an escaping exception would otherwise be silent.
            Log.Error(ex, "Capture started from the shell window failed");
        }
        finally
        {
            // A live session owns the screen, and the shell stays away until it ends — CloseAll and
            // the overlay's own teardown both restore it. No session here means the user cancelled
            // during selection, and a window that vanished because they pressed a button inside it
            // must come straight back. A realtime session stood down for this capture is in exactly
            // the same position, and comes back at the same two moments.
            if (!HasActiveSession)
            {
                RestoreShellAfterCapture();
                RealtimeSessionController.Instance.ResumeAfterCapture();
            }
        }
    }

    // Set for the lifetime of a shell-initiated capture. Null for hotkey captures, which never hid
    // anything and so have nothing to put back.
    private Window? _shellHiddenForCapture;

    private void RestoreShellAfterCapture()
    {
        var shell = _shellHiddenForCapture;
        _shellHiddenForCapture = null;
        // Already visible when the toolbar's 開啟翻譯視窗 carried the result into it, which shows
        // the shell itself before tearing the session down.
        if (shell is null || shell.IsVisible) return;

        try
        {
            shell.Show();
            shell.Activate();
        }
        catch (Exception ex)
        {
            // Racing an app shutdown that already destroyed the window. Nothing left to restore,
            // and it must not take the session teardown down with it.
            Log.Warn(ex, "Could not restore the shell window after a capture");
        }
    }

    private async Task RunCaptureSessionAsync(string origin = "hotkey")
    {
        if (HasActiveSession)
        {
            CloseAll($"{origin} toggle");
            return;
        }

        MemoryUsageLog.Capture? memory = null;
        Bitmap? screenshot = null;
        System.Drawing.Rectangle screenBounds;
        try
        {
            _pins.SetCapturing(true);
            screenBounds = ScreenGeometry.VirtualDesktopBounds();
            memory = MemoryUsageLog.Captures.Begin();
            screenshot = new Bitmap(screenBounds.Width, screenBounds.Height);
            using (var g = Graphics.FromImage(screenshot))
                g.CopyFromScreen(screenBounds.Left, screenBounds.Top, 0, 0,
                    screenBounds.Size, CopyPixelOperation.SourceCopy);
            memory?.Record(CaptureStage.Copied);
        }
        catch (Exception ex)
        {
            // The capture window takes ownership only after the screen copy succeeds.
            screenshot?.Dispose();
            _pins.SetCapturing(false);
            memory?.Record(CaptureStage.SessionEnd);
            Log.Error(ex, "Screen capture failed — aborting selection");
            return;
        }

        // After the capture, never before: with the level enabled this queries every monitor and
        // writes a multi-line record, which on the way in would delay the freeze the user just
        // asked for. The values it reports are the same either side of the capture.
        DisplayDiagnostics.LogSnapshot(origin);

        // Anything that escapes from here would leave the full-screen dim window on top of the
        // desktop with no owner left to close it, so the whole session setup is guarded.
        try
        {
            Log.Info("Capture session starting, origin={Origin}, bounds={Bounds}", origin, screenBounds);
            var captureWindow = new ScreenCaptureWindow(screenshot, screenBounds) { CaptureMemory = memory };
            _captureWindow = captureWindow;
            captureWindow.Closed += (sender, _) =>
            {
                if (_captureWindow is null || ReferenceEquals(sender, _captureWindow))
                    _pins.SetCapturing(false);
            };

            captureWindow.SelectionAdjusted += OnSelectionAdjusted;
            captureWindow.Show();

            // Diagnostic: where the dim window physically landed and at what scale, versus the
            // screenBounds the screenshot was taken with. A difference between the two is the
            // misalignment users report, and Stretch="Fill" makes it invisible otherwise.
            DisplayDiagnostics.LogSnapshot("capture-window-shown", captureWindow);

            // After Show, not before: everything on the path between creating the window and
            // presenting it delays the first frame, during which the window's black background
            // is what the user sees. The hook is still installed within the same dispatcher
            // pass, so Esc is live long before anyone can press it.
            // Release any previous one first — this hook swallows Esc process-wide, so an
            // orphaned instance would break Esc across the entire desktop, which is far worse
            // than the stuck overlay it exists to prevent.
            DisposeSessionHooks();
            _escapeHook = GlobalEscapeHook.Install(() =>
            {
                // The hook posts to the dispatcher. A toggle can replace this capture first.
                if (ReferenceEquals(captureWindow, _captureWindow)) CloseAll("esc hook");
            });

            // With Esc and for the same reason (r2): up before the box is, so a Ctrl+C the moment
            // the mouse comes up is already ours. Whether it takes a given press is the box's say.
            SyncCaptureCopyKey();

            // Paired with the Esc hook and for the same reason: these windows cover the screen, so
            // both ways out of a session that has gone wrong have to be set up before it can.
            _recoveryYield = SystemRecoveryYield.Install(ApplyCaptureTopmost);
            memory?.Record(CaptureStage.Hooks);

            CancelSession();
            _sessionCts = new CancellationTokenSource();

            bool selected = await captureWindow.WaitForSelectionAsync();
            if (!ReferenceEquals(captureWindow, _captureWindow)) return;
            if (!selected || !captureWindow.HasSelection)
            {
                // Also reached when the capture window cancelled itself (its own Esc fallback),
                // which never goes through CloseAll — so the session is torn down here too.
                DisposeSessionHooks();
                CancelSession();
                captureWindow.Close();
                _captureWindow = null;
                screenshot.Dispose();
                memory?.Record(CaptureStage.SessionEnd);
                return;
            }

            var settings      = SettingsService.Instance.Current;
            var selection     = captureWindow.Selection;
            EnterOverlayState(captureWindow, selection, [], [], settings.SourceLanguage, hasTranslated: false);

            // Fire in the same pass that built the overlay, before it paints: the toolbar's first
            // frame already reads "翻譯中..." and the overlay's first frame already shows "辨識中".
            // Deferring this to a later dispatcher pass only adds a visible gap where the toolbar
            // sits idle after the selection is done.
            if (settings.AutoTranslateAfterSelection)
                _toolbarWindow?.RequestTranslate();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Capture session setup failed — tearing down overlay windows");
            CloseAll("setup failed");
            _pins.SetCapturing(false);
            screenshot.Dispose();
            memory?.Record(CaptureStage.SessionEnd);
        }
    }

    // Follow the adjustable box until translation starts. The crop is read at translate time.
    private void OnSelectionAdjusted(object? sender, System.Windows.Rect selection)
    {
        if (sender is not ScreenCaptureWindow || !ReferenceEquals(sender, _captureWindow)) return;
        // The window can be the same across several crops. An old answer belongs to
        // the box it was asked for, even when the next drag returns to those pixels.
        _selectionSessionId++;
        _lastSelPhysLeft   = selection.Left;
        _lastSelPhysTop    = selection.Top;
        _lastSelPhysWidth  = selection.Width;
        _lastSelPhysHeight = selection.Height;
        _toolbarWindow?.FollowSelection(selection);
        // OCR geometry belongs to the old crop until the user recognises this one.
        _lastOcrBlocks = [];
        _ocrReuse.Clear();
        _overlayWindow?.ShowOcrDebug([], selection.Left, selection.Top);

        // The marks stay where they were drawn; what moves is the window onto them. See
        // OverlayWindow.SetAnnotationBounds for why that is the way round it is.
        _overlayWindow?.SetAnnotationBounds(
            selection.Left, selection.Top, selection.Width, selection.Height);

        // 標記 cannot be on while the box is being dragged — it takes the box away for
        // exactly that reason — but the toolbar this hangs from moves with the box, and a
        // panel that stayed put would be pointing at nothing.
        PlaceAnnotationPanel();
    }

    private void EnterOverlayState(
        ScreenCaptureWindow captureWindow,
        System.Windows.Rect selection,
        List<TranslatedBlock> blocks,
        List<OcrTextBlock> ocrBlocks,
        string srcLang,
        bool hasTranslated)
    {
        _selectionSessionId++;
        _lastOcrBlocks     = ocrBlocks;
        _lastTranslatedBlocks = blocks;
        _lastColoredBlocks = blocks;
        _captureFilter = null;
        _captureFilterShapes = null;
        _captureFilterRequest = null;
        _captureTranslating = false;
        _lastEngineUsage = null;
        _reframe.Clear();
        _lastSelPhysLeft   = selection.Left;
        _lastSelPhysTop    = selection.Top;
        _lastSelPhysWidth  = selection.Width;
        _lastSelPhysHeight = selection.Height;
        _lastVerticalText  = false;

        _annotationTool = AnnotationPanelWindow.DefaultTool;

        var settings = SettingsService.Instance.Current;
        _lastTargetLang = settings.TargetLanguage;
        ShowOverlay(
            blocks,
            ocrBlocks,
            selection.Left,
            selection.Top,
            selection.Width,
            selection.Height,
            srcLang,
            settings.TargetLanguage,
            verticalText: false);

        _overlayWindow?.SetAnnotationBounds(
            selection.Left, selection.Top, selection.Width, selection.Height);

        var toolbar  = new ToolbarWindow(
            selection.Left, selection.Top, selection.Width, selection.Height,
            srcLang, settings.TargetLanguage)
        {
            ScreenshotHasTranslation = () => _overlayWindow?.HasVisibleBubbles == true,
        };
        toolbar.Owner = captureWindow;
        toolbar.TranslateRequested      += OnTranslateRequested;
        toolbar.OpenWindowRequested     += OnOpenWindowRequested;
        toolbar.CopyTextRequested       += OnCopyTextRequested;
        toolbar.CopyScreenshotRequested += OnCopyScreenshotRequested;
        toolbar.PinScreenshotRequested  += OnPinScreenshotRequested;
        toolbar.CloseAllRequested += (sender, _) =>
        {
            if (ReferenceEquals(sender, _toolbarWindow)) CloseAll("toolbar close");
        };
        toolbar.BubblesVisibilityChanged += (_, visible) => _overlayWindow?.SetBubblesVisible(visible);
        toolbar.FilterNumbersChanged    += (_, _) => ApplyCaptureFilter();
        toolbar.SpeakToggleRequested    += OnSpeakToggleRequested;
        toolbar.SpeakStopRequested      += (_, _) => _tts.Stop();
        toolbar.AnnotateModeChanged     += OnAnnotateModeChanged;
        toolbar.EditSelectionRequested  += OnEditSelectionRequested;
        _toolbarWindow = toolbar;
        toolbar.SetTranslationState(hasTranslated);
        toolbar.SetToggleEnabled(blocks.Count > 0);
        toolbar.SetSpeakableText(SourceTextForSpeech().Length > 0);
        toolbar.Show();
        // After Show, so a combination another program holds is said on a bar that is there to say it.
        SyncCaptureToolbarHotkeys();

        ApplyCaptureTopmost();

        // A Ctrl+C that came between the box being settled and this toolbar: pressed now, as if
        // the toolbar had been there for it.
        if (_pendingCopy.ToolbarReady())
        {
            Log.Info("Ctrl+C 複製截圖 taken before the toolbar was up; copying now");
            toolbar.RequestCopyScreenshot();
        }
    }

    // On re-translate: update the existing overlay in-place to avoid z-order fights with
    // ScreenCaptureWindow (both Topmost — close+reopen loses the z-position race).
    // On first call: create a new overlay and wire its Closed handler.
    private void ShowOverlay(
        List<TranslatedBlock> blocks,
        IReadOnlyList<OcrTextBlock> ocrBlocks,
        double selPhysLeft,
        double selPhysTop,
        double selPhysWidth,
        double selPhysHeight,
        string sourceLang,
        string targetLang,
        bool verticalText,
        CaptureBubbleBackdrop? backdrop = null)
    {
        if (_overlayWindow != null)
        {
            _overlayWindow.UpdateBlocks(
                blocks,
                ocrBlocks,
                selPhysLeft,
                selPhysTop,
                selPhysWidth,
                selPhysHeight,
                sourceLang,
                targetLang,
                verticalText,
                backdrop);
            return;
        }

        var overlay = new OverlayWindow(
            blocks,
            ocrBlocks,
            selPhysLeft,
            selPhysTop,
            selPhysWidth,
            selPhysHeight,
            sourceLang,
            targetLang,
            verticalText,
            backdrop);
        AttachOverlay(overlay);
        overlay.Show();
    }

    private void AttachOverlay(OverlayWindow overlay)
    {
        _overlayWindow = overlay;
        if (_captureWindow != null)
            overlay.Owner = _captureWindow;
        overlay.Closed += OnOverlayClosed;
        overlay.AnnotationsChanged += (sender, _) =>
        {
            if (sender is OverlayWindow owner && ReferenceEquals(owner, _overlayWindow))
                _annotationPanel?.SetHistoryState(owner.CanUndoAnnotation, owner.CanRedoAnnotation);
        };

        // The marks are drawn by the overlay and shown by the capture window — see
        // OverlayWindow.InkLayer for why they are not shown where they are drawn.
        overlay.InkLayerChanged += (sender, _) =>
        {
            if (sender is OverlayWindow owner && ReferenceEquals(owner, _overlayWindow))
                _captureWindow?.ShowOverlayContent(owner.CaptureHostedLayers);
        };
    }

    private void OnOverlayClosed(object? sender, EventArgs e)
    {
        if (sender is not OverlayWindow || !ReferenceEquals(sender, _overlayWindow)) return;
        CloseAll("overlay closed", overlayAlreadyClosed: true);
    }

    private async void OnTranslateRequested(object? sender, TranslateRequest req)
    {
        if (sender is not ToolbarWindow requestToolbar || !ReferenceEquals(sender, _toolbarWindow)) return;
        var requestCaptureWindow = _captureWindow;
        var requestSessionId = _selectionSessionId;
        bool StillCurrent() => IsCurrentSelectionSession(requestSessionId, requestToolbar, requestCaptureWindow);
        // Captured now: _sessionCts is replaced by the next capture, and this request must keep
        // observing the token belonging to the session it was started for.
        var cancellationToken = _sessionCts?.Token ?? CancellationToken.None;
        var settings = SettingsService.Instance.Current;
        var selRect  = requestCaptureWindow?.Selection
            ?? new System.Windows.Rect(_lastSelPhysLeft, _lastSelPhysTop, _lastSelPhysWidth, _lastSelPhysHeight);
        var provider = settings.Provider;

        // 翻譯 after 編輯框選範圍 with nothing changed: the translation taken off the screen goes
        // straight back up — nothing read, nothing asked, no 翻譯中. Anything changed, and the held
        // one is dropped here and this goes on as an ordinary translation.
        if (requestCaptureWindow != null && _reframe.IsHolding &&
            _reframe.Take(new CaptureReframe.Inputs(
                requestCaptureWindow.Selection, req.SourceLang, req.TargetLang, req.IsVerticalText, provider,
                AppServices.Ocr.OverOcrFor(req.SourceLang, req.IsVerticalText))) is { } held &&
            requestCaptureWindow.PrepareForProcessing(out _))
        {
            RestoreCaptureResult(held, requestCaptureWindow, requestToolbar);
            return;
        }

        if (AppServices.Translation.RequiresApiKey && string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            ShowNotice(
                LocalizationService.Get("S.Main.MissingApiKeyTitle"),
                LocalizationService.Get("S.Main.MissingApiKeyBody"));
            return;
        }

        requestToolbar?.SetBusy(true);
        _captureTranslating = true;

        // Each stage's share of the wait, for the line written when the bubbles are up. Recognition,
        // the engine and the backdrop repair are each "the slow one" on some machine or screen, and
        // a report of a slow capture says nothing about which without this.
        var started = Stopwatch.GetTimestamp();
        long ocrMs = 0, translateMs = 0, backdropMs = 0;

        // Whether the frame is handed straight back if this run ends without a translation: this run
        // is what locked it, and recognition — the one stage a redrawn box would fix — has not got
        // past finding text yet. Cleared the moment there is text to translate. From there the box
        // stays locked under the bubbles laid out against it, and the screen stays clean of the
        // frame and handles: people compare the translated capture against the original with other
        // screenshot tools. The way back to the box is the user's to take, through 編輯框選範圍 on
        // the toolbar — see OnEditSelectionRequested.
        bool frameStillRestorable = false;

        try
        {
            if (requestCaptureWindow == null || !requestCaptureWindow.PrepareForProcessing(out frameStillRestorable))
            {
                ShowNotice(
                    LocalizationService.Get("S.Main.RecogniseFailedTitle"),
                    LocalizationService.Get("S.Main.NoImageBody"));
                return;
            }

            _lastSelPhysLeft   = requestCaptureWindow.Selection.Left;
            _lastSelPhysTop    = requestCaptureWindow.Selection.Top;
            _lastSelPhysWidth  = requestCaptureWindow.Selection.Width;
            _lastSelPhysHeight = requestCaptureWindow.Selection.Height;
            selRect = requestCaptureWindow.Selection;

            // The capture window owns CroppedBitmap and disposes it the instant it closes (Esc,
            // CloseAll, re-capture). OCR runs on a thread pool thread and the colour sampling below
            // happens after a second await, so both would read freed GDI+ memory if they used that
            // instance directly. Take our own copy up front — cloning here is safe because we are
            // still on the UI thread with no await since PrepareForTranslation — and let its
            // lifetime match this request instead of the window's.
            using var workBitmap = ClonePixels(requestCaptureWindow.CroppedBitmap!);

            var stage = Stopwatch.GetTimestamp();
            var recognition = await RecognizeCropAsync(
                requestCaptureWindow,
                workBitmap,
                req.SourceLang,
                req.IsVerticalText,
                req.LayoutMode,
                StillCurrent,
                cancellationToken);
            if (recognition is not (var recognizedBlocks, var ocrReused) || !StillCurrent())
                return;
            ocrMs = ElapsedMs(stage);

            _lastOcrBlocks = recognizedBlocks;
            if (_lastOcrBlocks.Count == 0)
            {
                requestToolbar?.SetTranslationState(false);
                if (frameStillRestorable) requestCaptureWindow.RestoreSelectionEditing();
                ShowNotice(
                    LocalizationService.Get("S.Main.NoTextTitle"),
                    LocalizationService.Get("S.Main.NoTextBody"), NoticeKind.Info);
                return;
            }

            // Locked from here until the user asks for the box back; see above.
            frameStillRestorable = false;

            _overlayWindow?.ShowProcessing(
                _lastSelPhysLeft,
                _lastSelPhysTop,
                _lastSelPhysWidth,
                _lastSelPhysHeight,
                LocalizationService.Get("S.Main.Translating"));

            // Recognition is available even while translation is still pending.
            _overlayWindow?.ShowOcrDebug(_lastOcrBlocks, _lastSelPhysLeft, _lastSelPhysTop);

            // Where every bubble goes and what colour it is, worked out now rather than after the
            // translation: none of it depends on the text — see CaptureBubbleShapes. Placement has
            // to come before the colours, because it decides the boxes the overlay will draw, and a
            // colour sampled from a box that is about to be cut into four is the average of four
            // backgrounds — the group box of a wrapped paragraph spans whatever the page put between
            // its lines.
            var layoutMode = CaptureLayoutPolicy.ForApplication(req.LayoutMode);
            var bubbles = new CaptureBubbleShapes(_lastOcrBlocks, layoutMode, req.IsVerticalText, req.TargetLang);

            TranslatedBlock SampleColours(TranslatedBlock b)
            {
                // A group off a tilted card is read from inside the card: its upright box and
                // the gaps between its upright lines are mostly the page beside it. A row on a
                // vertical page has its lines one above the other, as any paragraph across does.
                var (bg, fg, edge) = b.Tilt is { } tilt
                    ? SourceTextColorSampler.ForCaptureOverlayWithOutline(workBitmap, tilt.SampleArea, tilted: true)
                    : SourceTextColorSampler.ForCaptureOverlayWithOutline(
                        workBitmap, b.Bounds, b.SourceLineBounds, req.IsVerticalText && !b.RunsAcross);
                return b with { BackgroundColor = bg, TextColor = fg, TextOutline = edge };
            }

            // Re-use sampled colours from the previous overlay, but only where the block at that
            // index is recognisably the same block. Re-translating after switching capture mode,
            // re-drawing the selection, or simply letting the detector wobble all change how many
            // boxes there are and where they sit, and a colour re-used across that lands a bubble
            // in the colours of whatever used to be at its index — quietly, with nothing on screen
            // to say the picture underneath was never looked at. Re-sampling costs a pass over the
            // crop, next to nothing beside the OCR and the translation.
            var previousVerticalText = _lastVerticalText;
            var coloredShapes = bubbles.Shapes
                .Select((b, i) =>
                {
                    if (SampledColorReuse.CanReuse(
                            _lastColoredBlocks, i, b, req.IsVerticalText, previousVerticalText))
                    {
                        return b with
                        {
                            BackgroundColor = _lastColoredBlocks[i].BackgroundColor,
                            TextColor       = _lastColoredBlocks[i].TextColor,
                            TextOutline     = _lastColoredBlocks[i].TextOutline,
                        };
                    }

                    return SampleColours(b);
                })
                .ToList();
            bubbles.Colour(coloredShapes);

            // Off the UI thread, and alongside the translation rather than after it: this repairs the
            // whole capture once, under the same boxes, for every bubble that is about to be drawn
            // over it. Null on failure, and the overlay then paints flat colour. Awaited before this
            // request is left, whatever happens, because it reads this request's copy of the crop.
            var backdropTask = Task.Run(() =>
            {
                var repairStarted = Stopwatch.GetTimestamp();
                var repaired = CaptureBubbleBackdrop.Create(workBitmap, coloredShapes, cancellationToken);
                backdropMs = ElapsedMs(repairStarted);
                return repaired;
            }, cancellationToken);

            stage = Stopwatch.GetTimestamp();
            // 過濾數字與縮寫: the groups with nothing to translate are not asked for. Off, every
            // group is, in the list as it was read — see CaptureFilteredTranslation.
            var filtered = new CaptureFilteredTranslation(
                _lastOcrBlocks, settings.Capture.FilterNumbersAndAbbreviations);
            var translation = filtered.TranslateAsync(async request => (await AppServices.Translation.TranslateAsync(
                request, req.SourceLang, req.TargetLang, settings.ApiKey,
                cancellationToken: cancellationToken)).Blocks);
            CaptureBubbleBackdrop? backdrop;
            try
            {
                backdrop = await backdropTask;
            }
            catch
            {
                // The translation is left to the session's cancellation; what it throws is seen.
                _ = translation.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw;
            }

            var translated = await translation;
            if (!StillCurrent())
                return;
            translateMs = ElapsedMs(stage);

            // One block per group again, the groups left out holding their own text. An answer
            // that does not line up with what was asked is taken as it came, unfiltered.
            var answer = translated.Taken ? filtered.Blocks() : translated.Answer;
            _lastTranslatedBlocks = [.. answer];

            // The answer lines up with what was read block for block; should it ever not, it is
            // placed and coloured on its own. So is one that came back short of a filtered request:
            // its blocks would line up with nothing.
            var final = translated.Taken || translated.Asked.Count == _lastOcrBlocks.Count
                ? bubbles.Final(answer)
                : null;
            var coloredTranslated = final
                ?? [.. OverlayPlacement.Place(answer, layoutMode, req.IsVerticalText, req.TargetLang)
                    .Select(SampleColours)];

            _lastColoredBlocks = coloredTranslated;
            _lastVerticalText = req.IsVerticalText;
            _lastTargetLang = req.TargetLang;
            _lastBackdrop = backdrop;
            ShowOverlay(
                coloredTranslated,
                _lastOcrBlocks,
                _lastSelPhysLeft,
                _lastSelPhysTop,
                _lastSelPhysWidth,
                _lastSelPhysHeight,
                req.SourceLang,
                req.TargetLang,
                req.IsVerticalText,
                backdrop);
            // Kept only where the bubbles were cut from those shapes: the switch redraws them from
            // the same shapes, and a fallback placement has none to redraw from.
            _captureFilter = final is null ? null : filtered;
            _captureFilterShapes = bubbles;
            _captureFilterRequest = req;
            _lastProvider = provider;
            ShowFilteredGroups();
            requestToolbar?.SetTranslationState(true);
            requestToolbar?.SetToggleEnabled(coloredTranslated.Count > 0);
            // Nothing was asked of any engine when every group was left out.
            _lastEngineUsage = translated.Asked.Count > 0 ? AppServices.Translation.LastEngineUsage : null;
            requestToolbar?.SetEngineBadge(_lastEngineUsage);

            // Sizes and times only, never the text: this is Info, in every diagnostic bundle.
            // The backdrop runs alongside the translation, so the two times overlap.
            Log.Info("Capture translation done in {Total} ms: {Width}x{Height}, {Blocks} blocks, " +
                     "ocr {Ocr} ms{Reused:l}, translate {Translate} ms, backdrop {Backdrop} ms",
                ElapsedMs(started), workBitmap.Width, workBitmap.Height, _lastOcrBlocks.Count,
                ocrMs, ocrReused ? " (reused)" : "", translateMs, backdropMs);
        }
        // The session was torn down (Esc, re-capture, toolbar close) while this was in flight.
        // Expected and user-initiated — it must stay completely silent, with no error toast.
        catch (OperationCanceledException)
        {
            Log.Debug("Translate request abandoned — capture session ended");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("sequence contains no elements", StringComparison.OrdinalIgnoreCase))
        {
            Log.Debug(ex, "OCR produced no text blocks");
            if (!StillCurrent())
                return;

            requestToolbar?.SetTranslationState(false);
            if (frameStillRestorable) requestCaptureWindow?.RestoreSelectionEditing();
            ShowNotice(
                LocalizationService.Get("S.Main.NoTextTitle"),
                LocalizationService.Get("S.Main.NoTextBody"), NoticeKind.Info);
        }
        catch (Exception ex)
        {
            // How far it got, and how long that took: a timeout reads differently from a refusal.
            Log.Error(ex, "Translate request failed after {Elapsed} ms (src={Src}, tgt={Tgt}, selection={Sel}, " +
                          "ocr {Ocr} ms, translate {Translate} ms)",
                ElapsedMs(started), req.SourceLang, req.TargetLang, selRect, ocrMs, translateMs);
            if (!StillCurrent())
                return;

            // On failure, restore old bubbles so the overlay isn't left blank
            _overlayWindow?.UpdateBlocks(
                _lastColoredBlocks,
                _lastOcrBlocks,
                _lastSelPhysLeft,
                _lastSelPhysTop,
                _lastSelPhysWidth,
                _lastSelPhysHeight,
                req.SourceLang,
                _lastTargetLang,
                _lastVerticalText,
                _lastBackdrop);
            requestToolbar?.SetTranslationState(_lastColoredBlocks.Count > 0);
            requestToolbar?.SetToggleEnabled(_lastColoredBlocks.Count > 0);
            ShowNotice(
                LocalizationService.Get("S.Main.TranslateFailedTitle"),
                ex.Message);
        }
        finally
        {
            if (StillCurrent())
            {
                _overlayWindow?.RestoreIdle(_lastColoredBlocks.Count > 0);

                // Tied to a translation being on screen, not merely to recognition having run: the
                // 複製文字 button also recognises, and the box stays editable after it, so text on
                // its own is no promise that what would be read still matches the selection. A
                // re-translate that fails keeps the button, because its bubbles are still up.
                requestToolbar?.SetSpeakableText(
                    _lastColoredBlocks.Count > 0 && SourceTextForSpeech().Length > 0);
                requestToolbar?.SetBusy(false);

                // The switch may have been turned while this was on its way.
                _captureTranslating = false;
                ApplyCaptureFilter();
            }
        }
    }

    /// <summary>
    /// Brings the capture on screen into line with 過濾數字與縮寫 as it is set now: turned on, the
    /// bubbles of the groups with nothing to translate fade out; turned off, those that were never
    /// asked for are asked for — only those — and fade in with the rest of the left-out ones.
    /// </summary>
    /// <remarks>
    /// <para>Nothing to do before a translation is on screen, and nothing while one is on its way:
    /// that one runs this again when it lands, so the switch is never lost. Turned with nothing
    /// translated yet, it only decides how the next translation goes.</para>
    ///
    /// <para>Only the groups the switch concerns are touched. Every other bubble keeps its answer
    /// and its place, since a group left out is still laid out against — see
    /// <see cref="CaptureFilteredTranslation"/> and <see cref="OverlayWindow.ApplyHidden"/>.</para>
    /// </remarks>
    private async void ApplyCaptureFilter()
    {
        if (_captureTranslating || _overlayWindow is null || _captureFilter is not { } state
            || _captureFilterShapes is not { } shapes || _captureFilterRequest is not { } req)
            return;

        var settings = SettingsService.Instance.Current;
        var on = settings.Capture.FilterNumbersAndAbbreviations;
        if (state.Filter != on)
        {
            state.SetFilter(on);
            ShowCaptureFilter(state, shapes);
        }

        if (!state.NeedsAsking) return;

        var toolbar = _toolbarWindow;
        var captureWindow = _captureWindow;
        var sessionId = _selectionSessionId;
        var cancellationToken = _sessionCts?.Token ?? CancellationToken.None;
        var stillCurrent = () =>
            IsCurrentSelectionSession(sessionId, toolbar, captureWindow) && ReferenceEquals(state, _captureFilter);

        toolbar?.SetBusy(true);
        try
        {
            var translated = await state.TranslateAsync(async request => (await AppServices.Translation.TranslateAsync(
                request, req.SourceLang, req.TargetLang, settings.ApiKey,
                cancellationToken: cancellationToken)).Blocks);
            if (!stillCurrent()) return;

            if (!translated.Taken)
            {
                Log.Warn("Capture filter: {Answered} answers for {Asked} groups, left as they were",
                    translated.Answer.Count, translated.Asked.Count);
                return;
            }

            _lastEngineUsage = AppServices.Translation.LastEngineUsage;
            toolbar?.SetEngineBadge(_lastEngineUsage);
            ShowCaptureFilter(state, shapes);
            Log.Info("Capture filter off: {Asked} groups translated", translated.Asked.Count);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Translating the groups the capture filter had left out failed");
            if (stillCurrent())
                ShowNotice(LocalizationService.Get("S.Main.TranslateFailedTitle"), ex.Message);
        }
        finally
        {
            if (IsCurrentSelectionSession(sessionId, toolbar, captureWindow))
                toolbar?.SetBusy(false);
        }
    }

    /// <summary>
    /// 編輯框選範圍: the translated capture goes back to how it was before translating — frame,
    /// handles and move area up, the bubbles off so the original shows, the toolbar back to 翻譯 —
    /// with the translation held aside in case the box is not changed after all.
    /// </summary>
    /// <remarks>
    /// <para>Everything that reads the translation is cleared, not only the bubbles: copy, speak, the
    /// 過濾數字與縮寫 switch and the backup badge would otherwise go on answering for a box the user
    /// is in the middle of changing. 標記 is put away first, because it holds the handles back for as
    /// long as it is on, and the handles are what this is for.</para>
    ///
    /// <para>Translating again is left to the 翻譯 button whatever 框選後自動翻譯 says: that switch
    /// is about the first box of a capture, and adjusting one takes more than one drag.</para>
    /// </remarks>
    private void OnEditSelectionRequested(object? sender, EventArgs e)
    {
        if (_captureTranslating || _captureWindow is not { } captureWindow || _toolbarWindow is not { } toolbar)
            return;
        if (_lastColoredBlocks.Count == 0 || _captureFilterRequest is not { } req)
            return;

        CloseAnnotationPanel();
        _tts.Stop();

        _reframe.Hold(
            new CaptureReframe.Inputs(captureWindow.Selection, req.SourceLang, req.TargetLang, req.IsVerticalText, _lastProvider,
                _lastCaptureReader),
            TakeCaptureResult(req.SourceLang));
        PutCaptureResult(CaptureResult.Empty(_lastTargetLang));

        // The toggle first: it puts the bubbles back on as it resets, and the overlay clears them after.
        toolbar.SetToggleEnabled(false);
        toolbar.SetTranslationState(false);
        toolbar.SetSpeakableText(false);
        toolbar.SetEngineBadge(null);
        _overlayWindow?.UpdateBlocks(
            [], [], _lastSelPhysLeft, _lastSelPhysTop, _lastSelPhysWidth, _lastSelPhysHeight,
            req.SourceLang, _lastTargetLang, _lastVerticalText);
        ShowFilteredGroups();

        captureWindow.RestoreSelectionEditing();
        Log.Info("Capture selection handed back for editing after translation");
    }

    /// <summary>
    /// Puts back the translation <see cref="OnEditSelectionRequested"/> held aside, the box having
    /// come back unchanged: the same bubbles, backdrop, filter, badge, and copy and speak text.
    /// </summary>
    private void RestoreCaptureResult(CaptureResult held, ScreenCaptureWindow captureWindow, ToolbarWindow? toolbar)
    {
        PutCaptureResult(held);
        _lastSelPhysLeft   = captureWindow.Selection.Left;
        _lastSelPhysTop    = captureWindow.Selection.Top;
        _lastSelPhysWidth  = captureWindow.Selection.Width;
        _lastSelPhysHeight = captureWindow.Selection.Height;

        _overlayWindow?.UpdateBlocks(
            held.ColoredBlocks, held.OcrBlocks, _lastSelPhysLeft, _lastSelPhysTop, _lastSelPhysWidth, _lastSelPhysHeight,
            held.SourceLang, held.TargetLang, held.VerticalText, held.Backdrop);
        ShowFilteredGroups();

        toolbar?.SetTranslationState(true);
        toolbar?.SetToggleEnabled(held.HasTranslation);
        toolbar?.SetEngineBadge(held.EngineUsage);
        toolbar?.SetSpeakableText(held.HasTranslation && SourceTextForSpeech().Length > 0);

        Log.Info("Capture selection unchanged: previous translation restored without recognising or translating");

        // The switch may have been turned while the box was being edited.
        ApplyCaptureFilter();
    }

    /// <summary>The translation on screen, as one value; see <see cref="CaptureResult"/>.</summary>
    private CaptureResult TakeCaptureResult(string sourceLang) => new(
        _lastOcrBlocks, _lastTranslatedBlocks, _lastColoredBlocks, _lastBackdrop, _lastVerticalText,
        sourceLang, _lastTargetLang, _captureFilter, _captureFilterShapes, _captureFilterRequest, _lastEngineUsage);

    private void PutCaptureResult(CaptureResult result)
    {
        _lastOcrBlocks        = result.OcrBlocks;
        _lastTranslatedBlocks = result.TranslatedBlocks;
        _lastColoredBlocks    = result.ColoredBlocks;
        _lastBackdrop         = result.Backdrop;
        _lastVerticalText     = result.VerticalText;
        _lastTargetLang       = result.TargetLang;
        _captureFilter        = result.Filter;
        _captureFilterShapes  = result.FilterShapes;
        _captureFilterRequest = result.FilterRequest;
        _lastEngineUsage      = result.EngineUsage;
    }

    /// <summary>Hands the overlay the bubbles as <paramref name="state"/> has them now.</summary>
    private void ShowCaptureFilter(CaptureFilteredTranslation state, CaptureBubbleShapes shapes)
    {
        var blocks = state.Blocks();
        // The same groups as the shapes were cut from, so the same pieces: never null here.
        if (shapes.Final(blocks) is not { } colored) return;

        _lastTranslatedBlocks = blocks;
        _lastColoredBlocks = colored;
        ShowFilteredGroups();
        _overlayWindow?.ApplyHidden(colored);
    }

    /// <summary>
    /// Tells the debug boxes which groups the switch leaves out of the capture on screen, so they
    /// are marked as left out rather than looking untranslated — see OverlayWindow.SetFilteredGroups.
    /// None with the switch off.
    /// </summary>
    private void ShowFilteredGroups()
    {
        var state = _captureFilter;
        var filtered = state is null
            ? new HashSet<int>()
            : Enumerable.Range(0, state.Source.Count).Where(state.IsLeftOut).ToHashSet();
        // The bar as it is now, for the legend to keep clear of.
        var bar = _toolbarWindow is { IsLoaded: true } toolbar ? toolbar.VisiblePhysicalBounds().Visible : System.Windows.Rect.Empty;
        _overlayWindow?.SetFilteredGroups(state?.Source, filtered, bar);
    }

    // Deep copy of a capture crop, owned by the caller. Clone(Rectangle, PixelFormat) allocates a
    // fresh GDI+ bitmap and copies the pixels, so the copy stays valid after the source is disposed.
    private static Bitmap ClonePixels(Bitmap source) =>
        source.Clone(new Rectangle(0, 0, source.Width, source.Height), source.PixelFormat);

    /// <summary>
    /// Recognises the locked crop, or hands back its last recognition when nothing recognition
    /// sees has changed — see <see cref="CaptureOcrReuse"/>.
    /// </summary>
    /// <param name="captureWindow">
    /// The window the crop was cut from, locked for this request; with its selection, what
    /// identifies the picture.
    /// </param>
    /// <param name="workBitmap">This request's copy of the crop, which is what is actually read.</param>
    /// <returns>
    /// The blocks, and whether they are the last recognition handed back; null when the session this
    /// request belongs to has moved on in the meantime.
    /// </returns>
    private async Task<(List<OcrTextBlock> Blocks, bool Reused)?> RecognizeCropAsync(
        ScreenCaptureWindow captureWindow,
        Bitmap workBitmap,
        string sourceLang,
        bool verticalText,
        CaptureLayoutMode requestedLayout,
        Func<bool> stillCurrent,
        CancellationToken cancellationToken)
    {
        var layoutMode = CaptureLayoutPolicy.ForApplication(requestedLayout);
        var region     = captureWindow.Selection;
        var reader = AppServices.Ocr.OverOcrFor(sourceLang, verticalText);
        var offset = captureWindow.OcrAlignment.Offset(captureWindow.CropPixels, reader);
        if (_ocrReuse.TryGet(captureWindow, region, sourceLang, verticalText, layoutMode, out var reused, reader))
        {
            Log.Debug("Re-using the last recognition of this crop ({Count} blocks)", reused.Count);
            return (reused, true);
        }

        _overlayWindow?.ShowProcessing(
            _lastSelPhysLeft,
            _lastSelPhysTop,
            _lastSelPhysWidth,
            _lastSelPhysHeight,
            LocalizationService.Get("S.Main.Recognising"));

        var memory = captureWindow.CaptureMemory;
        bool firstRead = memory?.Record(CaptureStage.OcrStart) == true;
        List<OcrTextBlock> recognized;
        try
        {
            recognized = await AppServices.Ocr.RecognizeAsync(
                workBitmap, sourceLang, cancellationToken, verticalText, layoutMode, offset);
        }
        finally
        {
            if (firstRead && stillCurrent()) memory!.Record(CaptureStage.OcrEnd);
        }
        if (!stillCurrent()) return null;

        _lastCaptureReader = reader;
        if (reader == AppServices.Ocr.OverOcrFor(sourceLang, verticalText))
            _ocrReuse.Remember(captureWindow, region, sourceLang, verticalText, layoutMode, recognized, reader);
        else
            _ocrReuse.Clear();
        return (recognized, false);
    }

    private static long ElapsedMs(long since) => (long)Stopwatch.GetElapsedTime(since).TotalMilliseconds;

    private async void OnCopyTextRequested(object? sender, CopyTextRequest req)
    {
        if (sender is not ToolbarWindow requestToolbar || !ReferenceEquals(sender, _toolbarWindow)) return;
        var requestCaptureWindow = _captureWindow;
        var requestSessionId = _selectionSessionId;
        bool StillCurrent() => IsCurrentSelectionSession(requestSessionId, requestToolbar, requestCaptureWindow);
        var cancellationToken = _sessionCts?.Token ?? CancellationToken.None;
        var selRect = CurrentSelectionRect();

        if (req.Kind != CopyTextKind.RecognizeSource)
        {
            try
            {
                var cachedText = req.Kind == CopyTextKind.Translation
                    ? JoinWithoutLineBreaks(_lastTranslatedBlocks.Select(block => block.TranslatedText))
                    : JoinWithoutLineBreaks(_lastOcrBlocks.Select(block => block.Text));
                CopyCaptureText(cachedText, req.Kind);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Copy cached capture text failed (kind={Kind})", req.Kind);
                ShowNotice(
                    LocalizationService.Get("S.Main.CopyFailedTitle"),
                    LocalizationService.Get("S.Main.CopyTextFailedBody"));
            }
            return;
        }

        requestToolbar?.SetRecognitionBusy(true);

        // Copying text needs the region held still while it is read, nothing more, so the frame goes
        // back to the user afterwards — but only if this is what locked it. A frame already locked
        // by a translation belongs to that translation and stays put.
        bool frameLockedByThisCopy = false;

        try
        {
            if (requestCaptureWindow == null || !requestCaptureWindow.PrepareForProcessing(out frameLockedByThisCopy))
            {
                ShowNotice(
                    LocalizationService.Get("S.Main.RecogniseFailedTitle"),
                    LocalizationService.Get("S.Main.NoImageBody"));
                return;
            }

            _lastSelPhysLeft   = requestCaptureWindow.Selection.Left;
            _lastSelPhysTop    = requestCaptureWindow.Selection.Top;
            _lastSelPhysWidth  = requestCaptureWindow.Selection.Width;
            _lastSelPhysHeight = requestCaptureWindow.Selection.Height;
            selRect = requestCaptureWindow.Selection;

            using var workBitmap = ClonePixels(requestCaptureWindow.CroppedBitmap!);

            var recognition = await RecognizeCropAsync(
                requestCaptureWindow,
                workBitmap,
                req.SourceLang,
                req.IsVerticalText,
                req.LayoutMode,
                StillCurrent,
                cancellationToken);
            if (recognition is not (var recognizedBlocks, _) || !StillCurrent())
                return;

            _lastOcrBlocks = recognizedBlocks;
            _overlayWindow?.ShowOcrDebug(_lastOcrBlocks, _lastSelPhysLeft, _lastSelPhysTop);
            if (_lastOcrBlocks.Count == 0)
            {
                ShowNotice(
                    LocalizationService.Get("S.Main.NoTextTitle"),
                    LocalizationService.Get("S.Main.NoTextBody"), NoticeKind.Info);
                return;
            }

            CopyCaptureText(
                JoinWithoutLineBreaks(_lastOcrBlocks.Select(block => block.Text)),
                CopyTextKind.Source);
        }
        catch (OperationCanceledException)
        {
            Log.Debug("Copy text request abandoned — capture session ended");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Copy text request failed (src={Src}, selection={Sel})", req.SourceLang, selRect);
            if (!StillCurrent())
                return;

            ShowNotice(
                LocalizationService.Get("S.Main.CopyFailedTitle"),
                LocalizationService.Get("S.Main.CopyTextFailedBody"));
        }
        finally
        {
            if (StillCurrent())
            {
                _overlayWindow?.RestoreIdle(_lastColoredBlocks.Count > 0);
                if (frameLockedByThisCopy) requestCaptureWindow?.RestoreSelectionEditing();
                requestToolbar?.SetRecognitionBusy(false);
            }
        }
    }

    /// <summary>
    /// Puts one side of the capture on the clipboard and says which side it was.
    /// </summary>
    /// <param name="text">The recognised original or the translation, already joined into one line</param>
    /// <param name="kind">Which of the two was copied, so the confirmation names the right one</param>
    private void CopyCaptureText(string text, CopyTextKind kind)
    {
        var payload = text.Trim();

        // Blocks made only of whitespace get this far: they count as recognised text but leave
        // nothing to paste, and a "已複製" over an untouched clipboard is the one thing the user
        // cannot check without switching away.
        if (payload.Length == 0)
        {
            ShowNotice(
                LocalizationService.Get("S.Main.NoTextTitle"),
                LocalizationService.Get("S.Main.NoTextBody"), NoticeKind.Info);
            return;
        }

        ClipboardWriter.SetText(payload);
        ShowNotice(
            LocalizationService.Get("S.Main.CopiedTitle"),
            LocalizationService.Get(
                kind == CopyTextKind.Translation
                    ? "S.Main.TranslationCopiedBody"
                    : "S.Main.TextCopiedBody"),
            NoticeKind.Success);
    }

    private SelectionSnapshot? BuildSelectionScreenshot(bool keepBoth)
    {
        var background = _captureWindow?.CreateSelectionImage();
        if (background == null) return null;

        var selection = CurrentSelectionRect();
        return SelectionSnapshot.Create(background, _overlayWindow, selection.Left, selection.Top, keepBoth);
    }

    private void OnCopyScreenshotRequested(object? sender, EventArgs e)
    {
        try
        {
            var result = BuildSelectionScreenshot(keepBoth: false)?.Current;
            if (result is null)
            {
                ShowNotice(
                    LocalizationService.Get("S.Main.CopyFailedTitle"),
                    LocalizationService.Get("S.Main.NoImageBody"));
                return;
            }

            ClipboardWriter.SetImage(result);
            _toolbarWindow?.ShowScreenshotCopied();

            var settings = SettingsService.Instance.Current;
            if (!settings.SaveScreenshotToDisk)
            {
                // 截圖後自動關閉 (#323): the copy is the whole of what was asked for, and the notice
                // would only flash on a toolbar that is about to go.
                if (settings.Capture.CloseAfterCopy)
                {
                    CloseAll("copy and close");
                    return;
                }

                ShowNotice(
                    LocalizationService.Get("S.Main.CopiedTitle"),
                    LocalizationService.Get("S.Main.CopiedBody"), NoticeKind.Success);
                return;
            }

            // Saving is a bonus on top of the copy — a failed write must not read as a failed copy.
            try
            {
                var savedPath = ScreenshotSaveService.Save(result, settings.ScreenshotSavePath);

                // Closed only once the file is written. A failed save below keeps the capture up,
                // since its notice is the only place the user would learn the file is not there.
                if (settings.Capture.CloseAfterCopy)
                {
                    CloseAll("copy and close");
                    return;
                }

                ShowNotice(
                    LocalizationService.Get("S.Main.CopiedTitle"),
                    LocalizationService.Format("S.Main.CopiedAndSavedBody", savedPath), NoticeKind.Success);
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "Screenshot copied to clipboard but saving to disk failed");
                ShowNotice(
                    LocalizationService.Get("S.Main.CopiedSaveFailedTitle"),
                    LocalizationService.Format("S.Main.CopiedSaveFailedBody", ex.Message));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Copy screenshot failed");
            ShowNotice(
                LocalizationService.Get("S.Main.CopyFailedTitle"),
                LocalizationService.Format("S.Main.CopyFailedBody", ex.Message));
        }
    }

    /// <summary>
    /// 貼圖: leaves the selection's picture on the desktop as a window of its own that stays above
    /// the rest and can be dragged around, then ends the capture session — the picture is there to
    /// work against, and the dim layer over the desktop would be in the way of that work.
    /// </summary>
    private void OnPinScreenshotRequested(object? sender, EventArgs e)
    {
        try
        {
            // Check before rendering. A refusal must leave both the editor and selection intact.
            var area = CurrentSelectionRect();
            if (PinWindow.RequiredSelectionSide(area) is { } minimum)
            {
                ShowNotice(LocalizationService.Get("S.Pin.Failed"),
                    LocalizationService.Format("S.Pin.TooSmall", minimum, minimum));
                return;
            }

            var limit = _pins.CheckLimit(area, _overlayWindow?.HasTranslationLayer == true);
            if (limit != null)
            {
                ShowNotice(LocalizationService.Get("S.Pin.Failed"), LocalizationService.Get(limit));
                return;
            }

            var images = BuildSelectionScreenshot(keepBoth: true);
            if (images == null)
            {
                ShowNotice(LocalizationService.Get("S.Pin.Failed"), LocalizationService.Get("S.Main.NoImageBody"));
                return;
            }

            _pins.Show(images, area);
            CloseAll("pin screenshot");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Pin screenshot failed");
            ShowNotice(LocalizationService.Get("S.Pin.Failed"), LocalizationService.Get("S.Pin.Retry"));
        }
    }

    /// <summary>
    /// Reads the recognised source text aloud, or stops it if it is already being read.
    /// </summary>
    /// <remarks>
    /// The whole recognised text in one go, joined exactly the way the translation window is opened
    /// with it. The blocks are how the picture was cut up for recognition — one per line of a
    /// subtitle, one per label on a form — not how the sentence was written, so reading them one at
    /// a time would deliver a paragraph as a list of fragments with a pause after each.
    ///
    /// The source text rather than the translation: this is for hearing how the thing on screen is
    /// said, which is also why it needs a real source language and why the button is switched off
    /// until it has one. See <c>ToolbarWindow.RenderSpeakButton</c>.
    /// </remarks>
    private async void OnSpeakToggleRequested(object? sender, EventArgs e)
    {
        if (_tts.IsActive) { _tts.Stop(); return; }
        if (_toolbarWindow is not { } toolbar) return;

        var text = SourceTextForSpeech();
        if (text.Length == 0) return;

        var lang = toolbar.CurrentSourceLang;
        // Belt and braces: the button is already disabled on 自動, and a voice picked for a language
        // nobody chose reads English aloud in Chinese.
        if (Models.LanguageData.IsAutomaticSource(lang)) return;

        // Shown on the press rather than waited for: fetching the audio takes a moment, and the one
        // thing the user needs immediately is the way to stop it.
        toolbar.SetSpeaking(true);
        try
        {
            await _tts.SpeakAsync(text, lang);
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Toolbar text-to-speech failed");
            if (ReferenceEquals(toolbar, _toolbarWindow))
                ShowNotice(LocalizationService.Get("S.Main.SpeakFailedTitle"), TtsService.FailureText(ex, lang));
        }
    }

    private string SourceTextForSpeech() =>
        JoinWithoutLineBreaks(_lastOcrBlocks.Select(b => b.Text)).Trim();

    private System.Windows.Rect CurrentSelectionRect() => new(
        _lastSelPhysLeft, _lastSelPhysTop, _lastSelPhysWidth, _lastSelPhysHeight);

    private void OnOpenWindowRequested(object? sender, EventArgs e)
    {
        var srcText = JoinWithoutLineBreaks(_lastOcrBlocks.Select(b => b.Text));
        var tgtText = JoinWithoutLineBreaks(_lastTranslatedBlocks.Select(b => b.TranslatedText));
        var srcLang = _toolbarWindow?.CurrentSourceLang ?? SettingsService.Instance.Current.SourceLanguage;
        var tgtLang = _toolbarWindow?.CurrentTargetLang ?? SettingsService.Instance.Current.TargetLanguage;

        var shell = ShellWindow.ShowOrActivate(ShellPage.Translation);
        shell.TranslationPage.SetContent(srcText, tgtText, srcLang, tgtLang);

        CloseAll("open translation window"); // close overlay, dim background, and toolbar
    }

    private static string JoinWithoutLineBreaks(IEnumerable<string> parts) =>
        string.Join(" ", parts.Select(text => text.Replace('\r', ' ').Replace('\n', ' ')));

    /// <param name="reason">
    /// Which way out asked for this, for the log line below. A session that flashes and vanishes has
    /// several possible causes — Esc, a second press of the key or the button, an exception — and
    /// without this they all read the same.
    /// </param>
    /// <param name="overlayAlreadyClosed">The overlay's own Closed event must not close it again.</param>
    private void CloseAll(string reason, bool overlayAlreadyClosed = false)
    {
        // Paired with "Capture session starting": between them they show whether a session the user
        // reports as stuck ever actually ended.
        Log.Info("Tearing down capture session, reason={Reason} (overlay={Overlay}, toolbar={Toolbar}, capture={Capture})",
            reason, _overlayWindow != null, _toolbarWindow != null, _captureWindow != null);
        var memory = _captureWindow?.CaptureMemory;
        // Retire the selection before cancellation can run a continuation or a Close can fail.
        // The tray window lives on. It needs neither the repaired pixels nor the previous
        // translation once the session ends. Replace the lists, as a request may still read them.
        _selectionSessionId++;
        PutCaptureResult(CaptureResult.Empty(""));
        _captureTranslating = false;
        _ocrReuse.Clear();
        _lastCaptureReader = null;
        _reframe.Clear();

        if (_overlayWindow != null) _overlayWindow.Closed -= OnOverlayClosed;
        DisposeSessionHooks();
        CancelSession();

        // A voice reading a selection that is no longer on screen has nothing left to be about, and
        // nothing would be left to stop it: the button that does is going with the toolbar.
        if (System.Windows.Application.Current != null) _tts.Stop();

        // Each window is torn down independently: the capture window paints a full-screen dim layer
        // that is click-through once processing starts, so if an earlier Close() threw we must still
        // reach it. Clearing the field first also guarantees the state never claims a window that is
        // actually gone, which would make the next hotkey press a no-op teardown.
        // Before the overlay: closing the panel gives the pen back and takes the overlay out of
        // click-through mode, and doing that to a window that has already gone is a needless throw
        // on the one teardown path that must never leave a window behind.
        CloseAnnotationPanel();

        if (!overlayAlreadyClosed)
            CloseWindow(_overlayWindow, w => w.CloseOverlay(), nameof(OverlayWindow));
        _overlayWindow = null;

        CloseWindow(_toolbarWindow, w => w.Close(), nameof(ToolbarWindow));
        _toolbarWindow = null;
        SyncCaptureToolbarHotkeys();

        var capture = _captureWindow;
        _captureWindow = null;
        CloseWindow(capture, w => w.Close(), nameof(ScreenCaptureWindow));
        // The session is retired even if a Close failed. Sample before restoring other windows.
        memory?.Record(CaptureStage.SessionEnd);

        // Last, so a shell hidden for this capture comes back only once the screen is clear of the
        // dim layer and overlay it would otherwise be raised behind.
        RestoreShellAfterCapture();

        // And the realtime layers after that, for the same reason twice over: they are topmost, so
        // they would come back over a capture still being torn down. Unconditional — it does nothing
        // unless this capture is the one that stood a session down.
        RealtimeSessionController.Instance.ResumeAfterCapture();
    }

    /// <summary>
    /// 標記 was switched on or off on the capture toolbar.
    /// </summary>
    /// <remarks>
    /// Three things move together and none of them makes sense without the others: the panel of
    /// tools appears, the overlay takes the pointer so a drag inside the box becomes a stroke, and
    /// the box stops being draggable because that same drag used to move it. Switching off puts all
    /// three back. The marks are not part of it — they stay on screen either way, which is what
    /// makes this a mode for editing them rather than a mode for having them.
    /// </remarks>
    private void OnAnnotateModeChanged(object? sender, bool annotating)
    {
        if (!annotating || _overlayWindow is null || _toolbarWindow is null)
        {
            CloseAnnotationPanel();
            return;
        }

        // Never two panels. Nothing reaches here twice today — the button is a toggle and the mode
        // is switched off before anything reopens it — but a second one would be an orphan window
        // with no way back to it. Only the window is closed, deliberately: CloseAnnotationPanel also
        // unchecks the button, and the button is the thing that has just been pressed.
        CloseWindow(_annotationPanel, w => w.Close(), nameof(AnnotationPanelWindow));
        _annotationPanel = null;

        var panel = new AnnotationPanelWindow(
            _annotationTool, SettingsService.Instance.Current.Capture.Annotation);
        if (_captureWindow != null) panel.Owner = _captureWindow;
        panel.SettingsChanged += (_, _) => ApplyAnnotationSettings();
        panel.UndoRequested   += (_, _) => _overlayWindow?.UndoAnnotation();
        panel.RedoRequested   += (_, _) => _overlayWindow?.RedoAnnotation();
        _annotationPanel = panel;

        _captureWindow?.SetAnnotationHold(true);
        _overlayWindow.BeginAnnotating(panel.Tool, panel.InkColor, panel.Thickness, panel.InkOpacity);
        _overlayWindow.SetAnnotationTextStyle(
            panel.TextSize, panel.TextBold, panel.TextItalic, panel.TextUnderline, panel.TextStrikethrough);
        _overlayWindow.KeepTextEditingOnPress = panel.ContainsPhysical;
        _overlayWindow.AnnotationSizeWheel -= OnAnnotationSizeWheel;
        _overlayWindow.AnnotationSizeWheel += OnAnnotationSizeWheel;

        // Ctrl+Z and Ctrl+Y, for as long as the panel is up. Nothing in this session takes the
        // keyboard focus, so the two buttons on the panel are otherwise the only way to reach these.
        _annotationKeys?.Dispose();
        _annotationKeys = AnnotationShortcutHook.Install(
            () => _overlayWindow?.UndoAnnotation(),
            () => _overlayWindow?.RedoAnnotation());

        panel.Show();
        PlaceAnnotationPanel();
        RaiseToolbarsAboveInk();
        panel.SetHistoryState(_overlayWindow.CanUndoAnnotation, _overlayWindow.CanRedoAnnotation);
    }

    /// <summary>The wheel turned during a stroke or with a 文字 box open (#373): the panel owns the sizes.</summary>
    private void OnAnnotationSizeWheel(int notches) => _annotationPanel?.NudgeSize(notches);

    /// <summary>
    /// Pushes what the panel now says onto the pen, and holds it for the rest of this capture.
    /// </summary>
    private void ApplyAnnotationSettings()
    {
        if (_annotationPanel is null) return;

        _annotationTool = _annotationPanel.Tool;

        _overlayWindow?.SetAnnotationTool(_annotationPanel.Tool);
        _overlayWindow?.SetAnnotationColor(_annotationPanel.InkColor);
        _overlayWindow?.SetAnnotationThickness(_annotationPanel.Thickness);
        _overlayWindow?.SetAnnotationOpacity(_annotationPanel.InkOpacity);
        _overlayWindow?.SetAnnotationTextStyle(
            _annotationPanel.TextSize, _annotationPanel.TextBold, _annotationPanel.TextItalic,
            _annotationPanel.TextUnderline, _annotationPanel.TextStrikethrough);

        // Deliberately not placed again. 螢光筆 carries a control the other two do not, so the panel
        // is wider in that mode — and left alone it simply grows to the right, because the window
        // keeps its left edge and sizes to its content. Re-centring it would be the tidier result on
        // paper and much the worse one in use: the tool buttons are on the left, the user has just
        // pressed one, and re-centring pulls the whole row out from under the pointer. The row they
        // are working in stays put; the panel gets longer beside it.
        //
        // Off the right of the monitor is allowed rather than nudged back on, for the same reason:
        // a panel that shifted left only when it was near an edge would move for reasons the user
        // cannot see. Centred again on the next open — see OnAnnotateModeChanged.
    }

    /// <summary>
    /// Puts both toolbars in front of the ink layer.
    /// </summary>
    /// <remarks>
    /// Said rather than inherited from the order the windows happened to be created in. While 標記
    /// is on, the ink surface covers the whole selection and the toolbar is placed inside it
    /// whenever there is no room outside — so anything that lifted the ink over the buttons would
    /// leave the user holding a pen and no way to put it down. In front, the buttons keep their own
    /// pointer and their own cursor, and a stroke dragged across them carries on underneath because
    /// the ink surface holds the mouse capture for the length of the drag.
    /// </remarks>
    private void RaiseToolbarsAboveInk()
    {
        // Not while the session has stepped aside for Task Manager. Coming forward here would put
        // the two toolbars back over the window everything else just made room for, and 標記 can be
        // switched on while the layers are already behind it. Placing them is the recovery watch's
        // job in that state, and it does the whole session in one go.
        if (_recoveryYield?.HasYielded == true)
        {
            ApplyCaptureTopmost();
            return;
        }

        if (_toolbarWindow is { } toolbar) AlwaysOnTop.Reassert(toolbar);
        if (_annotationPanel is { } panel) AlwaysOnTop.Reassert(panel);
    }

    private void PlaceAnnotationPanel()
    {
        if (_annotationPanel is null || _toolbarWindow is null) return;
        var (visible, scale) = _toolbarWindow.VisiblePhysicalBounds();
        _annotationPanel.PlaceNear(visible, scale);
    }

    /// <summary>
    /// Puts the panel away and hands the box and the pointer back.
    /// </summary>
    /// <remarks>
    /// Safe to call when 標記 was never on, and called from every teardown path for that reason. The
    /// toolbar is told last and told silently — see ToolbarWindow.ExitAnnotateMode — so that a
    /// session ending does not come back round through this method a second time.
    /// </remarks>
    private void CloseAnnotationPanel()
    {
        // First: this one is process-wide and swallows Ctrl+Z, so it must never outlive the mode
        // that justifies taking it.
        _annotationKeys?.Dispose();
        _annotationKeys = null;

        _overlayWindow?.EndAnnotating();
        if (_overlayWindow is not null) _overlayWindow.KeepTextEditingOnPress = null;
        _captureWindow?.SetAnnotationHold(false);

        // The panel edits the preferences in memory as the user goes; they are written once here
        // rather than on every step of a slider drag.
        if (_annotationPanel is not null) SettingsService.Instance.Save();

        CloseWindow(_annotationPanel, w => w.Close(), nameof(AnnotationPanelWindow));
        _annotationPanel = null;

        _toolbarWindow?.ExitAnnotateMode();
    }

    // The Esc hook is process-wide and swallows Esc, so it must never outlive the session that owns
    // it; the recovery watch goes with it because there is nothing left to yield the top to.
    private void DisposeSessionHooks()
    {
        _escapeHook?.Dispose();
        _escapeHook = null;

        _recoveryYield?.Dispose();
        _recoveryYield = null;

        _copyKey?.Dispose();
        _copyKey = null;
        _pendingCopy.Clear();
    }

    /// <summary>
    /// Puts Ctrl+C 複製截圖 (#445) on or takes it off, as the switch and the session now stand.
    /// </summary>
    /// <remarks>
    /// Called as the capture comes up, with the Esc hook, and again whenever the switch changes, so
    /// turning it on or off mid-capture works from that moment. The teardown takes the hook off with
    /// the other session hooks. Which presses it takes is decided by the capture window's
    /// <see cref="ScreenCaptureWindow.SelectionState"/>, read from the hook's own thread.
    /// </remarks>
    private void SyncCaptureCopyKey()
    {
        var captureWindow = _captureWindow;
        bool want = CaptureCopyKey.ShouldListen(
            SettingsService.Instance.Current.Capture.CopyOnCtrlC, captureWindow != null);
        if (want == (_copyKey != null)) return;

        if (want)
        {
            _copyKey = CaptureCopyKeyHook.Install(
                () => CaptureCopyKey.TakesCopy(captureWindow!.SelectionState),
                () => OnCaptureCopyKey(captureWindow!));
            Log.Info("Ctrl+C 複製截圖 listening");
        }
        else
        {
            _copyKey!.Dispose();
            _copyKey = null;
            Log.Info("Ctrl+C 複製截圖 stopped");
        }
    }

    /// <summary>A Ctrl+C taken by <see cref="CaptureCopyKeyHook"/>, on the dispatcher.</summary>
    /// <remarks>
    /// A box still being drawn or adjusted is settled where it is first (SettleForCopy), which for a
    /// first drag finishes the selection exactly as letting go would — the toolbar is built on the
    /// way back from that, and the copy waits for it in <see cref="_pendingCopy"/>.
    /// </remarks>
    private void OnCaptureCopyKey(ScreenCaptureWindow captureWindow)
    {
        // This capture's: one that has since ended, or been replaced, has nothing to copy.
        if (!ReferenceEquals(captureWindow, _captureWindow)) return;
        if (!captureWindow.SettleForCopy()) return;

        if (_pendingCopy.Request(_toolbarWindow != null))
            _toolbarWindow!.RequestCopyScreenshot();
    }

    // Puts the session's windows where the recovery watch says they belong. Called both when it
    // changes its mind and after a window is created, since the overlay and the toolbar are built
    // after the selection is drawn and would otherwise come up on top of a Task Manager already out.
    private void ApplyCaptureTopmost()
    {
        bool onTop = _recoveryYield?.HasYielded != true;

        // Bottom of the stack first: each one steps in directly behind the recovery window, so the
        // last one placed ends up highest and the layers keep their own order among themselves.
        foreach (var window in new Window?[]
                 { _captureWindow, _overlayWindow, _toolbarWindow, _annotationPanel })
        {
            if (window is null) continue;

            window.Topmost = onTop;

            // Both halves or neither. A step-aside that could not be completed — Task Manager gone
            // between the event and here — would otherwise leave the layer out of the topmost band
            // and still in front of it, which is worse than never having moved.
            if (!onTop && !AlwaysOnTop.PlaceBehind(window, _recoveryYield!.RecoveryWindow))
                window.Topmost = true;
        }
    }

    // Signals recognition/translation started by this session to stop. The source is not disposed
    // here: work already in flight still holds the token, and disposing it underneath them would
    // throw. Letting it be collected is the safe trade for an object this small.
    private void CancelSession()
    {
        var session = _sessionCts;
        _sessionCts = null;
        try { session?.Cancel(); }
        catch (AggregateException ex)
        {
            Log.Error(ex, "Capture cancellation callback failed during teardown");
        }
    }

    private static void CloseWindow<T>(T? window, Action<T> close, string name) where T : Window
    {
        if (window == null) return;
        try
        {
            close(window);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to close {Window} — forcing teardown of the remaining windows", name);
        }
    }

    // Last-resort teardown for the unhandled-exception handler. Returns whether a capture session
    // was actually torn down, which is what tells the caller the app is back in a clean state.
    internal bool ForceCloseOverlays()
    {
        if (!HasActiveSession) return false;

        CloseAll("unhandled exception");
        return true;
    }

    // The Esc hook counts: it is process-wide, so a session that left only the hook behind still
    // needs tearing down even though every window is already gone.
    private bool HasActiveSession =>
        _overlayWindow != null || _toolbarWindow != null || _captureWindow != null || _escapeHook != null;

    /// <summary>
    /// Whether a screenshot capture — selection, overlay or toolbar — is on screen right now, so
    /// the other feature can decline to start on top of it.
    /// </summary>
    public bool IsCapturing => HasActiveSession;

    private bool IsCurrentSelectionSession(int sessionId, ToolbarWindow? toolbar, ScreenCaptureWindow? captureWindow) =>
        sessionId == _selectionSessionId &&
        ReferenceEquals(toolbar, _toolbarWindow) &&
        ReferenceEquals(captureWindow, _captureWindow);

    private static void OpenSettings() => ShellWindow.ShowOrActivate(ShellPage.Settings);

    private void ShowTrayMenu()
    {
        if (_trayMenu != null) return;
        _trayMenu = new TrayMenuWindow();
        _trayMenu.OpenTranslationRequested += (_, _) => OnTrayLeftClick();
        _trayMenu.SetRealtimeRunning(Views.Realtime.RealtimeSessionController.Instance.IsActive);
        _trayMenu.OpenSettingsRequested    += (_, _) => OpenSettings();
        _trayMenu.ShowControlBarRequested  += (_, _) => Views.Realtime.RealtimeSessionController.Instance.ShowControlBar();
        _trayMenu.ExitRequested            += (_, _) => ExitApp();
        _trayMenu.Closed                   += (_, _) => _trayMenu = null;
        _trayMenu.Show();
    }

    /// <summary>
    /// Opens the shell, or — while a realtime session owns the screen — puts its layers back on
    /// top instead.
    /// </summary>
    /// <remarks>
    /// The window is no use during a session: the layers cover the screen and the session's own
    /// controls are the only thing to interact with. So the click is spent on the one thing the
    /// user might actually need it for, which is reaching a control bar that something else has
    /// covered. Without it the only way out of that would be killing the application from the
    /// tray, which takes the block layout with it.
    /// </remarks>
    private static void OnTrayLeftClick()
    {
        if (Views.Realtime.RealtimeSessionController.Instance.IsActive)
        {
            Views.Realtime.RealtimeSessionController.Instance.BringToFront();
            return;
        }

        OpenShell();
    }

    /// <remarks>
    /// No page named: both ways in here — this shortcut and the tray's left click — mean "show me
    /// the window", so it opens on whichever page it was last left on.
    /// </remarks>
    private static void OpenShell() => ShellWindow.ShowOrActivate();

    internal void ExitApp()
    {
        // Its overlays are Topmost and click-through; left behind by a shutdown they would be
        // painted onto the desktop with no process left to close them.
        RealtimeSessionController.Instance.Stop();
        DisposeSessionHooks();
        _hotkey?.Dispose();
        _windowHotkey?.Dispose();
        _realtimePauseHotkey?.Dispose();
        _quickLookupHotkey?.Dispose();
        _quickTranslateHotkey?.Dispose();
        _realtimeCompareHotkey?.Dispose();
        _realtimeHideHotkey?.Dispose();
        _captureToggleHotkey?.Dispose();
        _captureCopyTextHotkey?.Dispose();
        _captureEditSelectionHotkey?.Dispose();
        _pins.CloseAll();
        _capturePinHotkey?.Dispose();
        _auxiliaryHotkeys?.Dispose();
        _auxiliaryHotkeys = null;
        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        System.Windows.Application.Current.Shutdown();
    }

    private void ShowNotice(string title, string message, NoticeKind kind = NoticeKind.Error)
    {
        if (_toolbarWindow is { } toolbar)
        {
            toolbar.ShowNotice(title, message, kind);
            return;
        }

        // Every caller is answering a button on the toolbar, so this is a session that closed while
        // the work behind the button was still running. Nothing on screen is left to say it on.
        Log.Info("Toolbar notice dropped with no toolbar open, kind={Kind}, title=\"{Title}\"", kind, title);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        ExitApp();
    }
}
