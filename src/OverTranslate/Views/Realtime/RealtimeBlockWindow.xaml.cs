using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using OverTranslate.Controls;
using OverTranslate.Layout;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
// UseWindowsForms puts System.Windows.Forms in the implicit usings, and System.Drawing arrives with
// it — both carry a type of these names.
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FlowDirection = System.Windows.FlowDirection;
using FontFamily = System.Windows.Media.FontFamily;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace OverTranslate.Views.Realtime;

/// <summary>
/// The live subtitle layer for one watched block: a click-through window pinned over the region.
/// In natural mode it captures the application underneath, removes the source glyph rectangle with
/// a lightweight local background repair, then draws the translation back into the same place.
/// </summary>
/// <remarks>
/// The background patch is refreshed while a line is visible. That matters over video/game content:
/// a one-time screenshot would turn the translated line into a frozen rectangular tile while the
/// picture behind it kept moving. The picture it refreshes from comes from the session's capture
/// backend, which composes without this overlay, so every refresh sees the original application
/// rather than recursively photographing its own translation.
///
/// That refresh runs off the dispatcher, and only the assignment of the finished brushes comes back
/// to it. Everything before that — the grab, the repair, the bitmap — is pixel work that does not
/// need the interface thread, and leaving it there coupled how smooth the shell felt to how much this
/// layer happened to be doing. It also declines to do the work at all while the picture underneath is
/// holding still, which over a dialogue box or a menu is nearly all of the time.
/// </remarks>
public partial class RealtimeBlockWindow : Window
{
    private static readonly NLog.Logger Log = NLog.LogManager.GetCurrentClassLogger();

    // The scrim exists to hide the source line underneath, so it is sized from the text and not the
    // block: everything outside these paddings stays untouched picture. The vertical padding is the
    // tighter of the two on purpose — a band reaching above and below a subtitle sits in the middle
    // of what the user is watching, while the same slack to its left and right lands on picture they
    // are not reading anyway.
    private const double ScrimPaddingX = 5;
    private const double ScrimPaddingY = 3;

    // Only the band is rounded — see where it is applied for why a repaired patch is not.
    private const double BandCornerRadius = 3;

    // The OCR box can omit detached punctuation/diacritics (especially Japanese dakuten). The
    // repaired background therefore extends beyond the visible translation band. Pixels in this
    // guard are copied from the original frame unchanged unless the adaptive eraser identifies them
    // as part of the source line, so the larger patch does not look like a larger subtitle panel.
    private const double MinNaturalGuardX = 10;
    private const double MinNaturalGuardY = 12;

    private const double MinFontSize = 8.5;
    private const double LineHeightRatio = 1.22;

    /// <summary>
    /// How much of its square cell one glyph of vertical text is set at.
    /// </summary>
    /// <remarks>
    /// The same figure the screenshot overlay uses, and for the same reason: a cell sized exactly to
    /// the type leaves adjacent characters touching, and vertical writing has no word spaces to
    /// break that up. The remaining sliver is the leading, spent on all four sides at once because
    /// the cell is square.
    /// </remarks>
    private const double VerticalGlyphFill = 0.92;

    /// <summary>
    /// How much taller than the line it replaces a single-line translation may be drawn. The scrim
    /// is sized to whichever is larger, so this is really a cap on the band's height.
    /// </summary>
    private const double MaxHeightOverSource = 1.15;

    // No fade on rebuild. A cross-fade was there to soften the swap, but every repaint took the
    // whole layer to transparent and back, so a line being re-read — which happens several times
    // while one subtitle is on screen — pulsed the text the reader was in the middle of. Swapping
    // outright is the quieter of the two, and the repaints it makes visible are better dealt with
    // by not making them: see RealtimeBlockWindow.SetLines and TextSimilarity.
    // Set by the target language rather than fixed: see TranslatedTextFont. A region's target does
    // not change for as long as its window lives, so it is decided once, and every measurement and
    // every TextBlock below reads this same family.
    private readonly FontFamily _textFont;
    // The weight that family is set in, decided once beside it for the same reasons.
    private readonly FontWeight _textWeight;
    // Kept for vertical writing, which draws some punctuation differently by target language.
    private readonly string _targetLanguage;
    // Whether a vertical block's translation is set downwards at all — see VerticalTargetLanguages.
    // Fixed with the target, for the same reason the font is.
    private readonly bool _setsDown;

    // The block the user drew, which is what the picture under this window is read from — every
    // grab, and every patch rectangle cut out of one, is in this rectangle's coordinates.
    private readonly System.Drawing.Rectangle _sourceBounds;

    // Where this window is pinned on screen. The same rectangle as the source unless 對照顯示 is on,
    // in which case it is the block's copy beside it — laid out at the block's size, so every line's
    // position inside the block is also its position inside this window, and nothing that lays a
    // line out needs to know which of the two it is drawing in. Kept apart from the source all the
    // same, because the two used to be one field and the capture path would otherwise read the
    // picture under the copy: see CaptureUnderlyingRegion.
    private readonly System.Drawing.Rectangle _displayBounds;
    private FrameworkElement? _sharedViewport;

    // How much smaller the copy is than its block — 1.0 over the block itself. The layout ignores it
    // and the whole drawing is scaled once at the root instead: see the constructor.
    private readonly double _displayScale;
    private readonly bool _latinSourceToCjkTarget;

    // The session's capture backend, reached through the controller so this window never holds one.
    // Everything this window needs to see of the screen comes through here — see
    // CaptureUnderlyingRegion for why nothing may photograph the screen on its own any more.
    private readonly Func<System.Drawing.Rectangle, System.Drawing.Bitmap?> _grabUnderlying;

    // The colours, set when the window is built and again whenever the running bar's 顯示外觀
    // panel changes them (#355) — see ApplyAppearance. Frozen for the same reason the fixed brushes
    // were: they are handed to every line of every rebuild and never mutated, only replaced.
    private SolidColorBrush _scrimBrush;
    private SolidColorBrush _textBrush;

    // 顯示外觀 → 進階選項, both off unless the user asked for them. Changed with the colours.
    //
    // With both off the picture under the block is still read on every rebuild, but only to measure
    // how far past their boxes the lines' edges reach so the band can cover them — see Rebuild and
    // CoverOverhang. No colour is taken from it and nothing of it is drawn, so the band stays the
    // predictable one of the two looks; and the read goes through the capture backend, which never
    // holds this window (see CaptureUnderlyingRegion), so it cannot measure its own translation.
    private bool _naturalBackground;
    private bool _sampleTextColor;

    // How far past their boxes the lines of the rebuild in progress run — see OverhangOf. Null
    // outside a rebuild.
    private Lazy<Dictionary<TranslatedBlock, System.Drawing.Rectangle>>? _overhangs;
    // How the block's mode draws (ResolvedProfile.Layout): Auto draws each group as it was read, the other two every group
    // their way. Changed under a running session by SetLayout.
    private RealtimeBlockMode _mode;

    // 譯文對齊, set with _mode and changed with it — see RealtimeSourceAlignment.For.
    private RealtimeTextAlign _align;

    // Which way this block's source runs, as the user said in edit mode. It decides how the
    // translation is set here and how the frame was read upstream — see RealtimeTextOrientation.
    private readonly RealtimeTextOrientation _orientation;
    private readonly bool _obsWindowCaptureCompatibility;

    // 顯示外觀 → 邊框, changed with the colours. No fixed brush with the switch on means each group
    // picks its own colour — see ApplyBorder.
    private bool _border;
    private SolidColorBrush? _fixedBorderBrush;

    // 顯示外觀 → 文字大小, changed with the colours: the size every line is set at, or null
    // for 自動 — see RealtimeFixedFontLayout for a line across and BuildVerticalLine for a column.
    // A vertical block takes it too, lines across it included. A balloon on a comic page is cut
    // close round its text, and a size picked larger than the page's lettering spreads the
    // translation over more columns than the balloon has, onto the picture beside it. That is the
    // reader's choice to make, and not one this window second-guesses by quietly going back to 自動.
    private double? _fixedFontSize;

    // Each translation box as drawn — a line's text and band or patch, or a panel group's rows and
    // their one patch — for hiding one box when another window touches it. See ApplyCovers.
    private List<FrameworkElement[]> _boxes = [];
    private readonly RealtimeBoxCoverage _coverage = new();
    private readonly WrappedTextMeasure _wrappedMeasure = new();

    private double _dpiX = 1.0;
    private double _dpiY = 1.0;
    private bool _isLoaded;
    // 隱藏譯文: the words and their backgrounds withheld — see SetTranslationHidden.
    private bool _translationHidden;

    // Published by Rebuild on the dispatcher and read by the refresh loop on its own thread, so it is
    // replaced wholesale rather than mutated. The generation beside it is what a finished batch of
    // brushes is checked against: a rebuild between the grab and the assignment means those brushes
    // belong to visuals that are no longer on the canvas.
    private NaturalPatchVisual[] _naturalPatches = [];
    private int _patchGeneration;

    private CancellationTokenSource? _naturalRefreshCts;
    private bool _awaitingSourceFrame;
    private static readonly TimeSpan SourceGrace = TimeSpan.FromSeconds(1);
    private readonly DispatcherTimer _sourceTimeout = new() { Interval = SourceGrace };

    // What the patches on screen were painted from. Only the refresh loop reads or writes it, except
    // for Rebuild clearing it to say the comparison has to start again.
    private FrameFingerprint? _lastRefreshPrint;

    private IReadOnlyList<TranslatedBlock> _lines = [];

    // 自動's sizes, for as long as this window lives — see RealtimeTextSizes. A window is one block,
    // and what it has shown is what the next line's size is steadied against.
    private readonly RealtimeTextSizes _textSizes = new();
    private readonly RealtimeBalloonText _balloonText = new();

    // The lines as they are laid out: _lines, with each height 自動 sizes from replaced by its
    // settled one. Set by Rebuild and read by everything that sets type. What is erased and
    // repaired still reads _lines — the boxes as recognition drew them — because a line's size
    // being steadied does not move the ink that has to be covered.
    private IReadOnlyList<TranslatedBlock> _layoutLines = [];

    // The lines of _lines the last Rebuild left off the overlay, by index: the hidden ones nothing
    // drawn covers. Written once per Rebuild and never changed after, because the refresh reads it.
    private HashSet<int> _leftOut = [];

    /// <param name="grabUnderlying">
    /// Asks the session's capture backend for a screen rectangle. Required rather than optional:
    /// 進階選項 cannot be drawn without it, and a window that quietly fell back to reading the
    /// screen itself would be reading its own subtitles.
    /// </param>
    /// <param name="displayLocation">
    /// Where to draw, when that is not over the block itself — 對照顯示's copy beside it, as the
    /// top-left corner of a rectangle the size of <paramref name="physBounds"/>, which is the whole of
    /// what 對照顯示 changes. Null draws over the block, as this window always has.
    /// </param>
    /// <param name="displayScale">
    /// How large the copy at <paramref name="displayLocation"/> is, as a fraction of the block — see
    /// <see cref="RealtimeBlockPlacement.CompareScale"/>. Ignored without a location: over the block
    /// itself the translation is always the block's size.
    /// </param>
    /// <param name="fixedFontSize">
    /// The size 顯示外觀 → 文字大小 → 固定 asked for, in device-independent units; null for 自動.
    /// </param>
    /// <param name="align">
    /// 譯文對齊 (<see cref="ResolvedProfile.Align"/>). Null is the value of the preset
    /// <paramref name="mode"/> stands for, which draws every group as that mode always has.
    /// </param>
    /// <param name="obsWindowCaptureCompatibility">Allow WGC to capture this window on older Windows.</param>
    public RealtimeBlockWindow(
        int regionId,
        System.Drawing.Rectangle physBounds,
        Func<System.Drawing.Rectangle, System.Drawing.Bitmap?> grabUnderlying,
        string sourceLanguage,
        string targetLanguage,
        string textColor,
        string scrimColor,
        int scrimOpacity,
        bool naturalBackground = false,
        bool sampleTextColor = false,
        RealtimeBlockMode mode = RealtimeBlockMode.Subtitle,
        bool border = false,
        string? borderColor = null,
        RealtimeTextOrientation orientation = RealtimeTextOrientation.Horizontal,
        System.Drawing.Point? displayLocation = null,
        double displayScale = 1.0,
        double? fixedFontSize = null,
        RealtimeTextAlign? align = null,
        bool obsWindowCaptureCompatibility = false)
    {
        InitializeComponent();
        // Shown again over a game after its source was covered (see the session controller's
        // UpdateBlockVisibility), and showing must never take the focus from the game.
        ShowActivated = false;
        _obsWindowCaptureCompatibility = obsWindowCaptureCompatibility;
        _mode = mode;
        _align = align ?? ResolvedProfile.ForLayout(mode).Align;
        _orientation = orientation;
        _fixedFontSize = fixedFontSize;
        _border = border;
        _fixedBorderBrush = border && borderColor is not null
            ? Freeze(new SolidColorBrush(RealtimeSubtitleColors.Border(borderColor)))
            : null;

        RegionId = regionId;
        UpdateTitle();
        _sourceBounds = physBounds;
        _displayScale = displayLocation is null ? 1.0 : displayScale;
        _displayBounds = displayLocation is { } location
            ? new System.Drawing.Rectangle(location, RealtimeComparePlacement.Scaled(physBounds.Size, _displayScale))
            : physBounds;

        // A shrunk copy is the full-size drawing scaled down whole, not a layout of its own: the
        // lines are set exactly as they would be over the block — sizes, wrapping, bands, borders —
        // and only then made smaller together. Every layout this window has, across both directions
        // and both kinds of block, then behaves at 0.7 the way it does at 1.0, which laying out
        // against a smaller box would not promise: the fonts are picked from the source's line
        // heights, and the minimum sizes and paddings are fixed numbers that would not shrink with
        // it. A render transform rather than a layout one, because nothing here is laid out by the
        // panels: the canvases place every element themselves and have no size to scale.
        if (_displayScale != 1.0)
            Root.RenderTransform = new ScaleTransform(_displayScale, _displayScale);
        _grabUnderlying = grabUnderlying;
        _naturalBackground = naturalBackground;
        _sampleTextColor = sampleTextColor;
        _latinSourceToCjkTarget = IsLatinToCjk(sourceLanguage, targetLanguage);
        _textFont = TranslatedTextFont.For(targetLanguage);
        _textWeight = TranslatedTextFont.WeightFor(targetLanguage);
        _targetLanguage = targetLanguage;
        _setsDown = VerticalTargetLanguages.SetsDown(targetLanguage);
        _textBrush = Freeze(new SolidColorBrush(RealtimeSubtitleColors.Text(textColor)));
        _scrimBrush = Freeze(new SolidColorBrush(
            RealtimeSubtitleColors.Scrim(scrimColor, scrimOpacity)));

        _sourceTimeout.Tick += (_, _) => ShowFallback();
        Closed += (_, _) =>
        {
            LocalizationService.LanguageChanged -= OnLanguageChanged;
            _inkBuffer = null;
            _isLoaded = false;
            StopNaturalRefresh();
        };

        // The block can be hidden with its source, including inside the shared OBS viewport.
        Root.IsVisibleChanged += (_, _) => UpdateNaturalRefreshTimer();
        Root.Unloaded += (_, _) =>
        {
            _isLoaded = false;
            StopNaturalRefresh();
        };
        Root.Loaded += (_, _) =>
        {
            if (PresentationSource.FromVisual(Root)?.CompositionTarget is { } target)
            {
                _dpiX = target.TransformToDevice.M11;
                _dpiY = target.TransformToDevice.M22;
            }
            _isLoaded = true;
            DrawLines(Volatile.Read(ref _naturalPatches));
        };
    }

    public int RegionId { get; }

    internal System.Drawing.Rectangle DisplayBounds => _displayBounds;
    internal bool HasMarker => Marker.Visibility == Visibility.Visible;

    // Called once, before this window has a handle. The translation keeps its original scale
    // and clipping. Only the mode marker stays in a separate window, outside the OBS source.
    internal FrameworkElement TakeTranslationLayer()
    {
        Root.Children.Remove(Marker);
        Content = new Grid { RenderTransform = Root.RenderTransform, Children = { Marker } };
        _sharedViewport = new Border { ClipToBounds = true, Child = Root };
        return _sharedViewport;
    }

    // Match the block markers in the editor. A capture source keeps its name across
    // pauses, redraws and changes to the translated text.
    private void UpdateTitle() => Title = LocalizationService.Format("S.Window.RealtimeBlock", RegionId + 1);

    private void OnLanguageChanged(object? sender, EventArgs e) => UpdateTitle();

    /// <summary>
    /// Draws the words this window is showing again in a new look — 顯示外觀 changed from the
    /// running bar (#355).
    /// </summary>
    /// <remarks>
    /// In place rather than by building the window again, which is what the first version did and
    /// what made a black band flash up under the translation on every change with 底色 at 自動. A new
    /// window is a new handle, the capture's exclusion list changes with it, and the frames composed
    /// under the old list are dropped — so the new window's first repair found no picture and fell
    /// back to the band until the next refresh (see CaptureUnderlyingRegion). This window keeps its
    /// handle, the list does not change, and the repair has a frame from the first draw.
    /// </remarks>
    public void ApplyAppearance(RealtimeBlockAppearance look)
    {
        _textBrush = Freeze(new SolidColorBrush(RealtimeSubtitleColors.Text(look.TextColor)));
        _scrimBrush = Freeze(new SolidColorBrush(RealtimeSubtitleColors.Scrim(look.ScrimColor, look.ScrimOpacity)));
        _naturalBackground = look.NaturalBackground;
        _sampleTextColor = look.SampleTextColor;
        _border = look.Border;
        _fixedBorderBrush = look.Border && look.BorderColor is not null
            ? Freeze(new SolidColorBrush(RealtimeSubtitleColors.Border(look.BorderColor)))
            : null;
        _fixedFontSize = look.FixedFontSize;

        if (!_isLoaded) return;
        Rebuild();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        LocalizationService.LanguageChanged += OnLanguageChanged;

        // Windows 10 and Windows 11 23H2 can reject WGC capture of a WS_EX_NOACTIVATE block.
        // Keep that protection unless explicitly opted out: when the last normal window closes,
        // Windows can otherwise give the block focus. Mouse input still passes through either way.
        // A marker-only window never serves as a capture source.
        WindowStyles.ApplyClickThrough(this, noActivate: _sharedViewport is not null || !_obsWindowCaptureCompatibility);
        if (_sharedViewport is not null) WindowStyles.ApplyToolWindow(this);

        // Before the DPI is read in Loaded: pinning settles which monitor the window belongs to.
        ScreenGeometry.PinPhysicalBounds(this, _displayBounds);

        // Nothing here asks to be hidden from screen capture. This window used to carry
        // WDA_EXCLUDEFROMCAPTURE so the loop would not read its own translation back; keeping the
        // overlays out of the frame is now the capture backend's job and only the backend's, which is
        // why a session cannot start on a source that has not proved it (#105).
    }

    /// <summary>
    /// Draws the groups the way the block's mode now says — after its mode was changed or deleted
    /// on the page while the session runs. The lines on screen are drawn again at once; the session
    /// reads the block again beside it, unless only 譯文對齊 changed.
    /// </summary>
    public void SetLayout(RealtimeBlockMode layout, RealtimeTextAlign align)
    {
        if (_mode == layout && _align == align) return;
        _mode = layout;
        _align = align;

        if (!_isLoaded) return;
        Rebuild();
    }

    /// <summary>
    /// Outlines the block and names it in its corner — while the running bar's 模式 panel is open, so
    /// the user can tell which block 區塊 2 is. The block being tuned is outlined in full, the others
    /// faintly. Null takes the marker away.
    /// </summary>
    public void SetMarker(string? name, bool selected)
    {
        if (name is null)
        {
            Marker.Visibility = Visibility.Collapsed;
            if (_sharedViewport is not null && IsVisible) Hide();
            return;
        }

        MarkerText.Text = name;
        Marker.Opacity = selected ? 1 : 0.5;
        Marker.BorderThickness = new Thickness(selected ? 2 : 1);
        Marker.Visibility = Visibility.Visible;
        if (_sharedViewport is not null && !IsVisible)
        {
            // Register the marker for capture exclusion even if its source is currently
            // covered. UpdateBlockVisibility shows it alongside the source when it returns.
            if (_sharedViewport.IsVisible) Show();
            else new WindowInteropHelper(this).EnsureHandle();
        }
    }

    /// <summary>
    /// Takes the translation and its background off the screen, or puts them back (隱藏譯文). The
    /// lines go on arriving and being laid out while hidden, so showing them again is immediate and
    /// shows the latest ones — see <see cref="Services.Realtime.RealtimeTranslationHiding"/>.
    /// </summary>
    /// <remarks>
    /// <para>The two canvases, not the window. Hiding the window would take it off the capture's
    /// exclusion list, and a change to that list costs the session the frame it was about to read,
    /// once on the way out and once on the way back (see RefreshOverlayHandles). The handle stays
    /// visible and empty to the eye; to the capture nothing has changed.</para>
    ///
    /// <para>Hidden rather than Collapsed: the elements keep their layout, so the coverage the
    /// window-capture path measures from them (ApplyCovers) is the same as when they show. The
    /// marker stays: it is only up while the 模式 panel is open, and that panel is the user asking to
    /// see where the blocks are.</para>
    ///
    /// <para>The background repair is the one thing that stops: it re-reads the picture under each
    /// patch to keep it current, and a patch nobody can see does not need to be current. It starts
    /// again on the way back and catches up on its first pass.</para>
    /// </remarks>
    public void SetTranslationHidden(bool hidden)
    {
        if (_translationHidden == hidden) return;
        _translationHidden = hidden;

        var visibility = hidden ? Visibility.Hidden : Visibility.Visible;
        ScrimCanvas.Visibility = visibility;
        TextCanvas.Visibility = visibility;
        UpdateNaturalRefreshTimer();
    }

    public void SetLines(IReadOnlyList<TranslatedBlock> lines)
    {
        // A rebuild cross-fades, so repainting an unchanged overlay is a visible flicker for no
        // gain. The session already suppresses re-translation of text that has not really changed;
        // this catches what is left — the same translation arriving with its boxes a pixel or two
        // off, which happens whenever recognition redraws its idea of where the line sits.
        if (_isLoaded && TryKeepLayout(lines)) return;

        _lines = lines;
        if (_isLoaded) DrawLines(Volatile.Read(ref _naturalPatches));
    }

    /// <summary>
    /// The windows of other applications over the source now, in physical pixels: hides each
    /// translation box one of them touches and shows each one none of them does. Returns how many
    /// boxes changed. Nothing is drawn again and nothing is read again — a box is only hidden or
    /// shown, and only when its state changes. See RealtimeBoxCoverage.
    /// </summary>
    public int ApplyCovers(IReadOnlyList<System.Drawing.Rectangle> covers)
    {
        var changes = _coverage.Covered(covers, MeasureBoxes);
        foreach (var (index, hidden) in changes) SetBoxVisible(index, !hidden);
        return changes.Count;
    }

    /// <summary>How many of this window's translation boxes are hidden under another window.</summary>
    public int CoveredBoxes => _coverage.HiddenCount;

    /// <summary>
    /// Each box's elements as the screen shows them, in physical pixels. Taken from the drawn
    /// elements themselves rather than worked out again from the lines, so a scaled 對照顯示 copy,
    /// a tilted line and a patch's feathered edge all count exactly where they are. Laid out first:
    /// a box can have been drawn a moment ago.
    /// </summary>
    private IReadOnlyList<IReadOnlyList<System.Drawing.Rectangle>> MeasureBoxes()
    {
        var viewport = _sharedViewport ?? this;
        viewport.UpdateLayout();
        return [.. _boxes.Select(box => (IReadOnlyList<System.Drawing.Rectangle>)[.. box
            .Where(element => element.ActualWidth > 0 && element.ActualHeight > 0)
            .Select(element => ToPhysical(
                element.TransformToAncestor(viewport).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight)),
                _dpiX, _dpiY, _displayBounds.Location))])];
    }

    private void SetBoxVisible(int index, bool visible)
    {
        if (index >= _boxes.Count) return;
        foreach (var element in _boxes[index])
            element.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
    }

    /// <summary>A rectangle in this window's device-independent units, on the screen in physical pixels.</summary>
    internal static System.Drawing.Rectangle ToPhysical(Rect inWindow, double dpiX, double dpiY, System.Drawing.Point origin)
    {
        var left = (int)Math.Floor(inWindow.Left * dpiX);
        var top = (int)Math.Floor(inWindow.Top * dpiY);
        var right = (int)Math.Ceiling(inWindow.Right * dpiX);
        var bottom = (int)Math.Ceiling(inWindow.Bottom * dpiY);
        return new System.Drawing.Rectangle(origin.X + left, origin.Y + top, right - left, bottom - top);
    }

    // Recognition can wobble by a couple of pixels on stationary text.
    private const double SamePositionTolerance = 2.0;

    // Vertical pages may also contain ordinary horizontal speech or UI.
    private bool HorizontalRow(TranslatedBlock line) =>
        _orientation == RealtimeTextOrientation.Horizontal || line.RunsAcross;

    private bool TryKeepLayout(IReadOnlyList<TranslatedBlock> next)
    {
        var current = _lines;
        if (current.Count != next.Count) return false;
        TranslatedBlock[]? updated = null;

        for (int i = 0; i < current.Count; i++)
        {
            // What a hidden line says is not on screen, so a timer ticking over in one is no reason
            // to draw the others again — unless it is drawn after all (see Rebuild). Where it is
            // still counts: it is the room beside them.
            if (current[i].Hidden != next[i].Hidden) return false;
            // The same translation on a different page must not accept an in-flight crop.
            if (_awaitingSourceFrame && current[i].OriginalText != next[i].OriginalText) return false;
            if (!next[i].Hidden || !_leftOut.Contains(i))
            {
                // A successful result may have the same wording as the fallback
                // but now qualifies for stroke coverage, even with a fixed colour.
                if (current[i].TranslatedText != next[i].TranslatedText ||
                    current[i].IsSpeechBalloon != next[i].IsSpeechBalloon ||
                    current[i].Untranslated != next[i].Untranslated) return false;
                // A different speaker can get the same translation in exactly the same place.
                if (_sampleTextColor && !SameSource(current[i], next[i])) return false;
                // Font sizing may keep the same box even after the detector
                // found a taller row. A solid band can use those pixels.
                if (HorizontalRow(current[i]) != HorizontalRow(next[i])) return false;
                // A confirmed scroll can expose a descender even when a
                // fresh reading at the same position would look like jitter.
                if (!_naturalBackground && !_border && next[i].FollowedMotion && HorizontalRow(next[i]) &&
                    (current[i].Bounds.Top != next[i].Bounds.Top || current[i].Bounds.Bottom != next[i].Bounds.Bottom))
                    return false;
                if (HorizontalRow(next[i]) && current[i].DetectedRow != next[i].DetectedRow)
                {
                    var oldRow = current[i].DetectedRow ?? current[i].Bounds;
                    var newRow = next[i].DetectedRow ?? next[i].Bounds;
                    if (Math.Abs(oldRow.Height - newRow.Height) > SamePositionTolerance ||
                        Math.Abs(oldRow.Top - newRow.Top) > SamePositionTolerance ||
                        Math.Abs(oldRow.Bottom - newRow.Bottom) > SamePositionTolerance)
                    {
                        if (!_naturalBackground && !_border) return false;
                        // Only a plain background uses this extent. Keep it for a
                        // later change of appearance without moving the jitter anchor.
                        updated ??= [.. current];
                        updated[i] = current[i] with { DetectedRow = next[i].DetectedRow };
                    }
                }
            }

            var a = current[i].Bounds;
            var b = next[i].Bounds;
            if (Math.Abs(a.X - b.X) > SamePositionTolerance ||
                Math.Abs(a.Y - b.Y) > SamePositionTolerance ||
                Math.Abs(a.Width - b.Width) > SamePositionTolerance ||
                Math.Abs(a.Height - b.Height) > SamePositionTolerance)
                return false;
        }

        if (updated is not null) _lines = updated;
        return true;
    }

    // An explicit change of appearance or layout starts with fresh ink.
    private void Rebuild()
    {
        _pendingInk = [];
        DrawLines([]);
    }

    private void DrawLines(NaturalPatchVisual[] previous)
    {
        // Moved on before anything is drawn, so a batch of brushes already in flight for the previous
        // arrangement can be told it has been overtaken.
        Interlocked.Increment(ref _patchGeneration);

        // Rebuilding the windows for 原文對照 invalidates the previous capture. A brush
        // refresh cannot redo the first layout or sample the ink. With manual ink keep
        // drawing the band immediately, measuring overhangs if a picture is available.
        using var frame = _lines.Count == 0 ? null : CaptureUnderlyingRegion();
        bool wait = frame is null && _sampleTextColor &&
            _lines.Any(line => !line.Hidden && !string.IsNullOrWhiteSpace(line.TranslatedText) && DrawableBox.Holds(line));
        if (wait != _awaitingSourceFrame) StopNaturalRefresh();
        if (!wait)
        {
            _awaitingSourceFrame = false;
            DrawFrame(previous, frame);
        }
        else
        {
            // Keep just the rows that are still on the page. A changing
            // counter must not reset the caption next to it.
            _pendingInk = CarryInk(_awaitingSourceFrame ? _pendingInk : Snapshot(previous));
            if (!_awaitingSourceFrame)
            {
                _awaitingSourceFrame = true;
                ScrimCanvas.Children.Clear();
                TextCanvas.Children.Clear();
                Volatile.Write(ref _naturalPatches, []);
                _boxes = [];
                _coverage.Redrawn(0, MeasureBoxes);
            }
            // A new sentence does not restart the grace period. After it expires, keep showing
            // the latest translation even when the source is unavailable for many updates.
            else if (_boxes.Count > 0) ShowFallback();
        }
        UpdateNaturalRefreshTimer();
    }

    private void DrawFrame(NaturalPatchVisual[] previous, System.Drawing.Bitmap? frame)
    {
        ScrimCanvas.Children.Clear();
        TextCanvas.Children.Clear();

        // The block's size, not the window's: a shrunk copy is scaled at the root afterwards.
        double canvasWidth = _sourceBounds.Width / _dpiX;
        double canvasHeight = _sourceBounds.Height / _dpiY;

        // 固定 has no use for it: the size is the reader's, and the boxes stay as they were read.
        _layoutLines = _fixedFontSize is null
            ? _textSizes.Settle(_lines, _orientation == RealtimeTextOrientation.Vertical)
            : _lines;
        LogSteadiedHeights();

        // Measured once for every block, and only if a band asks — see OverhangOf.
        _overhangs = new Lazy<Dictionary<TranslatedBlock, System.Drawing.Rectangle>>(() => MeasureOverhangs(frame));

        // The hidden lines are left out (TranslatedBlock.Hidden) — except one that something drawn
        // would cover. A band set as a subtitle is as wide as its translation, and reaches across
        // whatever sits beside its line; with the line beside it drawn too, the later of the two is
        // on top, and a number to the right of a sentence was read as its own box over the band.
        // Left out, it would be under the band with nothing over it, and the reader would lose the
        // very number the hiding was meant to leave on show. So it is drawn as it always was.
        // Covered means covered enough that it could no longer be read (see HidesRow): a box that
        // only reaches into the margin of the row below leaves that row's figures as they are.
        // A line with no place on the page (DrawableBox) is left out the same way, so the repair
        // under the bands is not asked to erase it either.
        HashSet<int> leftOut = [.. Enumerable.Range(0, _lines.Count)
            .Where(index => _lines[index].Hidden || !DrawableBox.Holds(_lines[index]))];
        var visuals = BuildVisuals(canvasWidth, canvasHeight, frame, leftOut);
        if (leftOut.Count > 0)
        {
            var covered = leftOut.Where(index => visuals.Any(visual => Covers(visual, _lines[index]))).ToList();
            if (covered.Count > 0)
            {
                leftOut.ExceptWith(covered);
                visuals = BuildVisuals(canvasWidth, canvasHeight, frame, leftOut);
            }
        }
        // Read by the refresh off this thread, so it is handed a set nothing changes afterwards.
        Volatile.Write(ref _leftOut, leftOut);

        // Only the labels can move. Mask ownership and the paint under each
        // source must remain exactly as decided by the two passes above.
        FitAutomaticText(visuals, leftOut);

        var boxes = new List<List<FrameworkElement>>();
        foreach (var visual in visuals)
        {
            if (visual.JoinsPrevious && boxes.Count > 0) boxes[^1].Add(visual.Text);
            else boxes.Add([visual.Text]);
            if (visual.Background is { } drawnBackground) boxes[^1].Add(drawnBackground);

            TextCanvas.Children.Add(visual.Text);
            if (visual.Background is { } background) ScrimCanvas.Children.Add(background);
        }

        // Both layers must be in the same visual tree before reading a turned or
        // fitted label's location on the patch. Split rows can share one surface.
        var history = frame is not null && _sampleTextColor
            ? CarryInk(_pendingInk.Length != 0 ? _pendingInk : Snapshot(previous)) : [];
        if (!_awaitingSourceFrame) _pendingInk = [];
        var patches = BuildPatches(visuals, frame, history);

        // Holds this rebuild's frame, which is disposed on the way out.
        _overhangs = null;
        Volatile.Write(ref _naturalPatches, patches);

        // Under the windows already known to be over the source, so a translation that arrives
        // while its place is covered is drawn hidden rather than flashing up until the next look.
        _boxes = [.. boxes.Select(box => box.ToArray())];
        foreach (var index in _coverage.Redrawn(_boxes.Count, MeasureBoxes)) SetBoxVisible(index, false);

        // A new set of patches has to be painted once before there is anything to compare against.
        Volatile.Write(ref _lastRefreshPrint, null);
    }

    /// <summary>
    /// Which heights 自動 was handed and which it sized from, for the lines where the two differ.
    /// </summary>
    /// <remarks>
    /// A report of text changing size cannot be read off a log that holds only the boxes: they say
    /// what was measured, and the question is what was drawn. Heights and nothing else — the text
    /// they belong to stays out of it — and Debug, which the shipped configuration drops.
    /// </remarks>
    private void LogSteadiedHeights()
    {
        if (!Log.IsDebugEnabled || ReferenceEquals(_layoutLines, _lines)) return;

        static double Height(TranslatedBlock line) =>
            line.FontGlyphHeight ?? line.RenderGlyphHeight
            ?? (line.SourceLineBounds is { Count: > 0 } rows ? rows[0].Height : line.Bounds.Height);

        var moved = _lines.Zip(_layoutLines)
            .Where(pair => !ReferenceEquals(pair.First, pair.Second))
            .Select(pair => FormattableString.Invariant($"{Height(pair.First):0.#}>{Height(pair.Second):0.#}"))
            .ToList();
        Log.Debug("Realtime block {Region} steadied {Moved} of {Lines} line heights: {Heights}",
            RegionId, moved.Count, _lines.Count, string.Join(' ', moved));
    }

    /// <summary>
    /// One line's background patch and translated text, kept in separate layers. A panel row after
    /// the first carries no background: its group's first row draws one patch for all of them.
    /// </summary>
    /// <param name="JoinsPrevious">
    /// A panel row after the first: one box with the rows before it, under their shared patch.
    /// </param>
    private readonly record struct LineVisual(
        Border? Background, Border Text, System.Drawing.Rectangle PatchBounds,
        Func<CaptureBubbleBackdrop, System.Windows.Media.Brush?>? Replate = null, bool JoinsPrevious = false,
        TranslatedBlock? FixedGroup = null, int SourceIndex = -1, string? ReflowText = null);

    /// <param name="Replate">
    /// How a vertical line's plate is painted again from a new repair; null for a patch that is a
    /// plain crop of it, which is every horizontal one.
    /// </param>
    private readonly record struct NaturalPatchVisual(
        Border Surface, System.Drawing.Rectangle PatchBounds,
        Func<CaptureBubbleBackdrop, System.Windows.Media.Brush?>? Replate, OverlayInkPlan? Ink,
        TranslatedBlock Source, TranslatedBlock? Partner);

    /// <summary>Outlines a background patch when 顯示外觀 → 邊框 is on.</summary>
    /// <remarks>
    /// A random colour is keyed on the source text, so a line does not change colour when it is
    /// rebuilt and a panel group's shared patch gets one colour however many rows it holds.
    /// </remarks>
    private void ApplyBorder(Border background, TranslatedBlock line)
    {
        if (!_border) return;
        background.BorderBrush = BorderBrushFor(line);
        background.BorderThickness = new Thickness(RealtimeSubtitleColors.BorderThickness);
    }

    private SolidColorBrush BorderBrushFor(TranslatedBlock line) =>
        _fixedBorderBrush ?? Freeze(new SolidColorBrush(RealtimeSubtitleColors.RandomBorder(line.OriginalText)));

    /// <param name="alignment">
    /// 譯文對齊 on this group — see <see cref="RealtimeSourceAlignment.For"/>. Null, or centred, is
    /// the band as it has always been set: round the source's centre. Left, the band keeps the
    /// source's left edge and grows to the right, and the text in it keeps to that side.
    /// Ignored on a tilted card, which is set along its own margin.
    /// </param>
    private LineVisual? BuildLine(
        TranslatedBlock line, double canvasWidth, double canvasHeight, System.Drawing.Bitmap? frame, System.Drawing.Bitmap? repairedFrame,
        SourceAlignment? alignment = null, System.Drawing.Size? paper = null)
    {
        if (line.Tilt is { } tilt)
            return BuildTiltedLine(line, tilt, canvasWidth, canvasHeight, frame, repairedFrame);

        double sourceWidth = line.Bounds.Width / _dpiX;
        double sourceHeight = line.Bounds.Height / _dpiY;
        if (sourceWidth <= 0 || sourceHeight <= 0) return null;

        // Grouped sources carry several source lines under one translation, so their text wraps and
        // the scrim has to cover the whole group. A single source line never wraps: it is one line
        // on screen and stays one line.
        bool isGrouped = line.SourceLineBounds is { Count: > 1 };

        double glyphHeight = GetGlyphHeight(line, sourceHeight);
        double fontGlyphHeight = GetFontGlyphHeight(line, sourceHeight);
        double fontSize = SourceFontScale.Calculate(fontGlyphHeight, _latinSourceToCjkTarget);

        // How tall the line being replaced actually is, which is not the same as how tall its
        // detection box is. A Latin source arrives with the full box — deliberately, because the
        // screenshot overlay wants it as coverage area — and that box runs about half again as tall
        // as the glyphs in it. A CJK source arrives with its box already shrunk onto the glyphs and
        // recentred, which is why picking Korean by mistake over English subtitles drew a visibly
        // tighter band than picking English did: 56px against 88px over the same 46px of text.
        //
        // The band exists to hide one line of text, and a band twice the height of that line is
        // exactly what this overlay's whole approach is meant to avoid — everything outside it is
        // supposed to stay picture the user is watching.
        double lineHeight = Math.Min(sourceHeight, glyphHeight * LineHeightRatio);

        // The same line measured by its letters, which is what caps the font below. On a level line
        // this is lineHeight again. On a tilted one lineHeight is the band that covers the slant,
        // and capping the font against it capped nothing: the band is mostly tilt.
        double fontLineHeight = Math.Min(sourceHeight, fontGlyphHeight * LineHeightRatio);

        // The whole block, not just the room to the right of the source's left edge: a band centred
        // on its source grows in both directions, so what bounds it is the block, and RealtimeBandPlacement
        // is what keeps it inside. Leaving the scrim's own padding out means the band fits exactly.
        double maxWidth = Math.Max(20, canvasWidth - ScrimPaddingX * 2);

        // This window is exactly the block the user drew, so a band taller than this is not merely
        // untidy — the part past the edge is not rendered at all. Only the wrapped fallback below
        // needs it; a single line is bounded by its source's own height long before it gets close.
        double maxTextHeight = Math.Max(lineHeight, canvasHeight - ScrimPaddingY * 2);
        var typeface = new Typeface(_textFont, FontStyles.Normal, _textWeight, FontStretches.Normal);

        double textWidth;
        double textHeight;
        // A grouped block wraps by definition; a single source line only wraps when it has run out
        // of every other way to stay whole, which the branch below decides.
        bool wrapped = isGrouped;
        if (_fixedFontSize is { } fixedSize)
        {
            // 固定: the size is the user's and width is bought back by wrapping, with shrinking only
            // once the wrapped text would run past the block — see RealtimeFixedFontLayout. The
            // cover below still takes the larger of the source and the text, so a size smaller
            // than the source leaves the band as tall as the line it hides, and a larger one grows
            // it round the source's centre, kept inside the block.
            var fit = isGrouped
                ? RealtimeFixedFontLayout.Group(
                    fixedSize, Math.Max(sourceWidth, 20), maxWidth, maxTextHeight, MinFontSize,
                    (size, width) => Measure(line.TranslatedText, typeface, size, width))
                : RealtimeFixedFontLayout.Line(
                    fixedSize, maxWidth, maxTextHeight, MinFontSize,
                    (size, width) => Measure(line.TranslatedText, typeface, size, width));
            fontSize = fit.FontSize;
            wrapped = fit.Wrapped;
            textWidth = fit.TextWidth;
            textHeight = fit.TextHeight;
        }
        else if (isGrouped)
        {
            // Keep the group's own width and let the translation wrap inside it, shrinking only if
            // wrapping alone cannot make it fit the source's height.
            textWidth = Math.Min(maxWidth, Math.Max(sourceWidth, 20));

            // Starting from the size one of its rows would be set at on its own — the same hold a
            // single line is under below, measured against a row rather than the whole group. A
            // group used to start from the font scale's own preference, which nothing held back, so
            // a sentence that ran to two or three rows came out a size up from the one-row
            // sentence before it: 26–27px against 22–24 over one 30px dialogue typeface, with the
            // application itself. One row or three, it is the same type on screen.
            var rowHeights = line.SourceLineBounds!.Select(row => row.Height / _dpiY).Order().ToList();
            double rowLineHeight = Math.Min(rowHeights[rowHeights.Count / 2], fontGlyphHeight * LineHeightRatio);
            fontSize = Math.Max(MinFontSize, Math.Min(fontSize, rowLineHeight * MaxHeightOverSource / LineHeightRatio));

            fontSize = FitWrapped(line.TranslatedText, typeface, fontSize, textWidth, sourceHeight);
            textHeight = Measure(line.TranslatedText, typeface, fontSize, textWidth).Height;
        }
        else
        {
            // Sized to the line it replaces rather than to whatever the font scale would prefer.
            // The scale exists for the screenshot overlay, where a still is studied and a larger
            // translation is welcome; here the scrim it forces is a band across live content the
            // user is trying to watch, so a translation half again as tall as the line underneath
            // buys legibility with the picture.
            fontSize = Math.Max(MinFontSize, Math.Min(fontSize, fontLineHeight * MaxHeightOverSource / LineHeightRatio));

            // Kept because the wrapped fallback searches from here, not from whatever the width
            // shrink below left behind: wrapping buys width back, so a size that was too wide for
            // one line is often comfortable across two.
            double sourceMatchedFontSize = fontSize;

            var measured = Measure(line.TranslatedText, typeface, fontSize, null);
            if (measured.Width > maxWidth)
            {
                // Shrink to fit the room to the right of the source, down to the readability floor.
                fontSize = Math.Max(MinFontSize, fontSize * maxWidth / measured.Width);
                measured = Measure(line.TranslatedText, typeface, fontSize, null);
            }

            if (measured.Width > maxWidth)
            {
                // At the readability floor and still wider than the block. This used to be where the
                // line was trimmed, on the reasoning that an unreadable full line helps nobody — but
                // the line that got trimmed was readable, just too long, and what it turned into was
                // a sentence that ends early with nothing to say so. Over live video there is no
                // still to go back to and no way to notice, which makes it the worse of the two.
                //
                // So it wraps instead. The band grows, bounded by the block the user drew.
                wrapped = true;
                fontSize = FitWrapped(
                    line.TranslatedText, typeface, sourceMatchedFontSize, maxWidth, maxTextHeight);

                // The band is only as wide as the widest line the wrap actually produced, not the
                // whole block — the same reason a single line is not stretched to fill it. One pixel
                // of slack so rounding cannot leave the TextBlock a hair narrower than the measure.
                var acrossTheBlock = Measure(line.TranslatedText, typeface, fontSize, maxWidth);
                textWidth = Math.Min(maxWidth, acrossTheBlock.Width + 1);

                // Measured again at the width the TextBlock is actually given. Narrowing the band to
                // the widest line can change where a line breaks, and a height taken from the wider
                // measurement would then be one line short — with the box clipping, that is the
                // trimmed tail back again by another route.
                textHeight = Measure(line.TranslatedText, typeface, fontSize, textWidth).Height;
            }
            else
            {
                textWidth = Math.Min(maxWidth, measured.Width);
                textHeight = measured.Height;
            }
        }

        bool inBalloon = line.IsSpeechBalloon;
        // Even a single source row can turn into a paragraph. Prefer a
        // measured wrap inside the balloon over a screen-wide subtitle.
        var wrapRoom = paper;
        if (!isGrouped && _orientation == RealtimeTextOrientation.Vertical &&
            BalloonFlow.CrossesColumn(line, _layoutLines, textWidth * _dpiX))
            wrapRoom = new System.Drawing.Size((int)line.Bounds.Width, (int)line.Bounds.Height);
        if (!isGrouped && wrapRoom is { Width: > 0, Height: > 0 } room &&
            textWidth > room.Width / _dpiX && alignment != SourceAlignment.Left)
        {
            double height = Math.Min(maxTextHeight, room.Height / _dpiY);
            for (int pass = 0; pass < (_fixedFontSize is null ? 4 : 2); pass++)
            {
                double width = Math.Min(maxWidth, room.Width / _dpiX * (pass % 2 == 0 ? .86 : 1));
                double size = pass < 2 ? fontSize : Math.Max(MinFontSize, fontSize * .94);
                var measured = Measure(line.TranslatedText, typeface, size, width);
                if (measured.Height > height) continue;
                var paragraph = new Rect(line.Bounds.X + (line.Bounds.Width - width * _dpiX) / 2,
                    line.Bounds.Y + (line.Bounds.Height - measured.Height * _dpiY) / 2,
                    width * _dpiX, measured.Height * _dpiY);
                paragraph.Inflate(2, 2);
                if (_layoutLines.Any(b => b.Bounds != line.Bounds && b.Bounds.IntersectsWith(paragraph))) break;
                fontSize = size;
                textWidth = width;
                textHeight = measured.Height;
                wrapped = inBalloon = true;
                break;
            }
        }

        // Keep the gaps between grouped rows, without the loose padding above and below Latin text.
        var coverage = isGrouped ? GroupedCoverage(line) : line.Bounds;
        var band = BandBounds(coverage, isGrouped ? coverage.Height / _dpiY : lineHeight,
            textWidth, textHeight, canvasWidth, canvasHeight, alignment);
        return DrawBand(line, canvasWidth, canvasHeight, frame, repairedFrame, alignment, paper,
            band, fontSize, wrapped, inBalloon);
    }

    private Rect BandBounds(Rect coverage, double coverHeight, double textWidth, double textHeight,
        double canvasWidth, double canvasHeight, SourceAlignment? alignment)
    {
        double sourceWidth = coverage.Width / _dpiX;
        double width = Math.Min(canvasWidth, Math.Max(textWidth, sourceWidth) + ScrimPaddingX * 2);
        double height = Math.Max(coverHeight, textHeight) + ScrimPaddingY * 2;
        double left = RealtimeBandPlacement.Left(
            coverage.X / _dpiX, sourceWidth, width, canvasWidth, alignment, ScrimPaddingX);
        double top = Math.Clamp(coverage.Y / _dpiY + coverage.Height / _dpiY / 2 - height / 2,
            0, Math.Max(0, canvasHeight - height));
        return new Rect(left, top, width, height);
    }

    private static (double X, double Y) BandGuard(double sourceHeight) => (
        Math.Clamp(sourceHeight * 0.20, MinNaturalGuardX, 20),
        Math.Clamp(sourceHeight * 0.40, MinNaturalGuardY, 26));

    private LineVisual DrawBand(TranslatedBlock line, double canvasWidth, double canvasHeight,
        System.Drawing.Bitmap? frame, System.Drawing.Bitmap? repairedFrame, SourceAlignment? alignment,
        System.Drawing.Size? paper, Rect band, double fontSize, bool wrapped, bool inBalloon)
    {
        double scrimLeft = band.Left, scrimTop = band.Top, scrimWidth = band.Width, scrimHeight = band.Height;
        double sourceHeight = line.Bounds.Height / _dpiY;
        // The band's own geometry, which is also what the repaired patch falls back to. The guard
        // below only exists to hold the repair, so with 進階選項 off these stay as they are and the
        // background is the band this window has always drawn.
        double patchLeft = scrimLeft;
        double patchTop = scrimTop;
        double patchWidth = scrimWidth;
        double patchHeight = scrimHeight;
        ImageBrush? naturalBrush = null;

        if (_naturalBackground)
        {
            var (naturalGuardX, naturalGuardY) = BandGuard(sourceHeight);
            double guardLeft = Math.Max(0, scrimLeft - naturalGuardX);
            double guardTop = Math.Max(0, scrimTop - naturalGuardY);
            double guardRight = Math.Min(canvasWidth, scrimLeft + scrimWidth + naturalGuardX);
            double guardBottom = Math.Min(canvasHeight, scrimTop + scrimHeight + naturalGuardY);
            double guardWidth = Math.Max(0, guardRight - guardLeft);
            double guardHeight = Math.Max(0, guardBottom - guardTop);

            naturalBrush = BuildNaturalBrush(
                repairedFrame, ToPhysicalPatchBounds(guardLeft, guardTop, guardWidth, guardHeight));

            // Capture can fail on protected/UAC surfaces. Keep the compact band in that case rather
            // than painting the much larger guard with a flat colour.
            if (naturalBrush is not null)
            {
                patchLeft = guardLeft;
                patchTop = guardTop;
                patchWidth = guardWidth;
                patchHeight = guardHeight;
            }
        }

        // Grown before the bounds are taken: a band that falls back from the repair is still
        // repainted from those bounds by the refresh, and has to be the same rectangle as they are.
        if (naturalBrush is null)
            (patchLeft, patchTop, patchWidth, patchHeight) = CoverOverhang(
                OverhangOf(line), patchLeft, patchTop, patchWidth, patchHeight, canvasWidth, canvasHeight);
        var bandShape = naturalBrush is null
            ? CoverRow(frame, line, patchLeft, patchWidth, ref patchTop, ref patchHeight, BandCornerRadius)
            : null;
        var patchBounds = ToPhysicalPatchBounds(patchLeft, patchTop, patchWidth, patchHeight);
        if (naturalBrush is not null && !_border)
        {
            // Match the physical bitmap exactly. Stretching an outward-rounded
            // crop back to fractional DIPs resamples even the unchanged pixels.
            patchLeft = patchBounds.X / _dpiX;
            patchTop = patchBounds.Y / _dpiY;
            patchWidth = patchBounds.Width / _dpiX;
            patchHeight = patchBounds.Height / _dpiY;
        }
        Border background = paper != null && naturalBrush is not null ? new BalloonSurface() :
            bandShape is not null ? new RowBand(bandShape) : new Border();
        background.Width = patchWidth;
        background.Height = patchHeight;
        background.Background = (System.Windows.Media.Brush?)naturalBrush ?? _scrimBrush;
        // A repair must meet the surrounding picture edge-for-edge.
        if (naturalBrush is null) background.CornerRadius = new CornerRadius(BandCornerRadius);
        if (background is BalloonSurface rows)
            rows.Reserve(new Rect(scrimLeft * _dpiX, scrimTop * _dpiY, scrimWidth * _dpiX, scrimHeight * _dpiY),
                line.Bounds, _layoutLines);
        ApplyBorder(background, line);

        var foreground = SampleForeground(frame, line);
        // Only the label gets the line breaks. The translation, source rows and
        // repair remain available unchanged for a different size or placement.
        string displayText = line.TranslatedText;
        if (line.IsSpeechBalloon && wrapped && !line.Untranslated &&
            _targetLanguage.StartsWith("ZH", StringComparison.OrdinalIgnoreCase))
        {
            var room = new Size(Math.Max(0, scrimWidth - 2 * ScrimPaddingX),
                Math.Max(0, scrimHeight - 2 * ScrimPaddingY));
            displayText = _balloonText.Wrap(displayText,
                new Typeface(_textFont, FontStyles.Normal, _textWeight, FontStretches.Normal),
                fontSize, room, new DpiScale(_dpiX, _dpiY));
        }

        // Same geometry, no background: the two are stacked in separate layers, so the text has to
        // carry its own box to land in exactly the place the repaired background covers.
        var text = new Border
        {
            Width = scrimWidth,
            Height = scrimHeight,
            Padding = new Thickness(ScrimPaddingX, ScrimPaddingY, ScrimPaddingX, ScrimPaddingY),
            ClipToBounds = true,
            Child = GlyphOutline.Automatic(new TextBlock
            {
                Text = displayText,
                FontFamily = _textFont,
                FontSize = fontSize,
                FontWeight = _textWeight,
                Foreground = foreground,
                TextWrapping = wrapped ? TextWrapping.Wrap : TextWrapping.NoWrap,
                // Never trimmed. A line that cannot fit on one line has already been switched to
                // wrapping above, so getting here without it means the text fits; leaving
                // CharacterEllipsis on would only mean a measurement a pixel out costs a word.
                TextTrimming = TextTrimming.None,
                VerticalAlignment = VerticalAlignment.Center,

                // Centred inside the box, which is what keeps a translation over the middle of the
                // line it replaces. The box is now as wide as the wider of the two — the background
                // has to cover the source, and a translation that came back shorter than its source
                // would otherwise sit against the left edge of a band sized by the source, drifting
                // away from the words it stands in for by exactly the amount RealtimeBandPlacement
                // exists to spend evenly.
                //
                // Centre ordinary paragraphs as a block. In a speech balloon each wrapped
                // line shares the stack's centre, including the short last line.
                //
                // Read right to left, the lines start at the same right edge instead: Left is the
                // start of a line, and a TextBlock set right to left mirrors it (TextDirection).
                //
                // Set against the source's left edge (譯文對齊), the text keeps to that side of the
                // box, one line or several, its lines starting at the same edge as ever.
                TextAlignment = (wrapped && !inBalloon) || alignment is SourceAlignment.Left
                    ? TextAlignment.Left
                    : TextAlignment.Center,
                FlowDirection = TextDirection.Of(line.TranslatedText, _targetLanguage),
                HorizontalAlignment = alignment switch
                {
                    SourceAlignment.Left => System.Windows.HorizontalAlignment.Left,
                    _ => wrapped && !inBalloon
                        ? System.Windows.HorizontalAlignment.Center
                        : System.Windows.HorizontalAlignment.Stretch,
                },
            }, _sampleTextColor)
        };

        Canvas.SetLeft(background, patchLeft);
        Canvas.SetTop(background, patchTop);
        Canvas.SetLeft(text, scrimLeft);
        Canvas.SetTop(text, scrimTop);

        return new LineVisual(background, text, patchBounds,
            ReflowText: displayText == line.TranslatedText ? null : line.TranslatedText);
    }

    /// <summary>
    /// A group read off a tilted card: set level in the card's own frame, and turned or sheared back
    /// onto the card with the band or the repaired patch under it — see <see cref="Services.Ocr.TiltedText"/>.
    /// </summary>
    /// <remarks>
    /// <para>The same two looks as a level line, in the card's shape. The band is the level box
    /// with this window's padding and corners, transformed with the text; the repaired patch is cut
    /// from the same repair as every other patch, its upright crop clipped to the band grown by a
    /// guard and to the quadrilaterals the repair erased, so nothing it erased is left uncovered
    /// and nothing beside the card is pasted over.</para>
    ///
    /// <para>Sized as a level group is, against the level box rather than the upright one: the
    /// width is the length of the card's lines, and the height its comment's lines, so a
    /// translation that wraps stays inside the comment it stands in for.</para>
    /// </remarks>
    private LineVisual? BuildTiltedLine(
        TranslatedBlock line, Services.Ocr.TiltedText tilt, double canvasWidth, double canvasHeight,
        System.Drawing.Bitmap? frame, System.Drawing.Bitmap? repairedFrame, TiltedPaper? paper = null)
    {
        Point ToCanvas(Point pixel) => new(pixel.X / _dpiX, pixel.Y / _dpiY);

        var level = paper?.Room ?? tilt.Box;
        double boxLeft = level.X / _dpiX, boxTop = level.Y / _dpiY;
        double boxWidth = level.Width / _dpiX, boxHeight = level.Height / _dpiY;
        if (boxWidth <= 0 || boxHeight <= 0) return null;

        bool isGrouped = line.SourceLineBounds is { Count: > 1 };
        double fontGlyphHeight = GetFontGlyphHeight(line, boxHeight);
        double fontSize = SourceFontScale.Calculate(fontGlyphHeight, _latinSourceToCjkTarget);
        // A single line is held to the height of the line it replaces, as a level one is.
        if (!isGrouped && _fixedFontSize is null)
            fontSize = Math.Max(MinFontSize, Math.Min(fontSize, fontGlyphHeight * MaxHeightOverSource));

        var typeface = new Typeface(_textFont, FontStyles.Normal, _textWeight, FontStretches.Normal);
        double textWidth = Math.Max(20, boxWidth);
        bool wrapped = isGrouped;
        if (_fixedFontSize is { } fixedSize)
        {
            // 固定, on the same ladder a level line climbs — see RealtimeFixedFontLayout — with the
            // card's line length as the width to wrap at. Only the size and whether it wraps are
            // taken from it: the box below stays the card's full width either way, because the band
            // is set against the card's margin and has to reach across the comment it covers, which
            // a box narrowed to the text would not. The room is the block, as for a level line,
            // since a tilted band is not held inside the window and anything past it is not drawn.
            double room = Math.Max(boxHeight, canvasHeight - ScrimPaddingY * 2);
            var fit = isGrouped
                ? RealtimeFixedFontLayout.Group(
                    fixedSize, textWidth, textWidth, room, MinFontSize,
                    (size, width) => Measure(line.TranslatedText, typeface, size, width))
                : RealtimeFixedFontLayout.Line(
                    fixedSize, textWidth, room, MinFontSize,
                    (size, width) => Measure(line.TranslatedText, typeface, size, width));
            fontSize = fit.FontSize;
            wrapped = fit.Wrapped;
        }
        else if (!isGrouped)
        {
            // One line stays one line while it can, shrinking to the readability floor first — a
            // wrap inside the height of one line is two lines cut in half.
            double measured = Measure(line.TranslatedText, typeface, fontSize, null).Width;
            if (measured > textWidth)
                fontSize = Math.Max(MinFontSize, fontSize * textWidth / measured);
            wrapped = Measure(line.TranslatedText, typeface, fontSize, null).Width > textWidth;
        }
        if (wrapped && _fixedFontSize is null)
            fontSize = FitWrapped(line.TranslatedText, typeface, fontSize, textWidth, boxHeight * MaxHeightOverSource);
        double textHeight = Measure(line.TranslatedText, typeface, fontSize, wrapped ? textWidth : null).Height;

        double bandWidth = textWidth + ScrimPaddingX * 2;
        double bandHeight = Math.Max(boxHeight, textHeight) + ScrimPaddingY * 2;
        double bandLeft = boxLeft - ScrimPaddingX;
        double bandTop = boxTop + boxHeight / 2 - bandHeight / 2;
        var turn = TiltedPlacement.For(tilt, ToCanvas, bandLeft, bandTop);

        Border? background = null;
        var patchBounds = default(System.Drawing.Rectangle);
        if (_naturalBackground)
        {
            // The band in capture pixels, grown by the same guard a level patch has, and every
            // quadrilateral the repair erased: a patch is a copy of the repair, and anything erased
            // outside it would show the source again.
            double guardX = Math.Clamp(fontGlyphHeight * 0.20, MinNaturalGuardX, 20) * _dpiX;
            double guardY = Math.Clamp(fontGlyphHeight * 0.40, MinNaturalGuardY, 26) * _dpiY;
            var band = new Rect(bandLeft * _dpiX, bandTop * _dpiY, bandWidth * _dpiX, bandHeight * _dpiY);
            Point[][] shape = paper is not null ? [paper.Outline] :
                [TiltedPlacement.Outline(tilt, band, guardX, guardY), .. tilt.EraseQuads];
            var reach = Services.Ocr.TiltedText.Enclosing(shape.SelectMany(polygon => polygon));
            var crop = ToPhysicalPatchBounds(reach.X / _dpiX, reach.Y / _dpiY, reach.Width / _dpiX, reach.Height / _dpiY);

            // Upright, unlike the band: the refresh repaints it with a fresh crop of this same
            // rectangle, so it is the clip and not the element that takes the card's shape. Where
            // the capture failed it is the scrim's colour in that shape until a refresh succeeds.
            double patchLeft = crop.X / _dpiX, patchTop = crop.Y / _dpiY;
            patchBounds = crop;
            background = new Border
            {
                Width = crop.Width / _dpiX,
                Height = crop.Height / _dpiY,
                Background = (System.Windows.Media.Brush?)BuildNaturalBrush(repairedFrame, crop) ?? _scrimBrush,
                Clip = TiltedPlacement.Shape(shape, ToCanvas, patchLeft, patchTop),
            };
            Canvas.SetLeft(background, patchLeft);
            Canvas.SetTop(background, patchTop);

            // Round the band, as with the band drawn in colour, rather than round the patch: the
            // patch's own edge is upright and the clip left only its corners, and the guarded band
            // it is cut to reaches into the comments either side, so on the 30° card every outline
            // crossed its neighbours'. Inset by half the stroke, as a Border's lies inside its box.
            if (_border)
            {
                double inset = RealtimeSubtitleColors.BorderThickness / 2;
                background.Child = new System.Windows.Shapes.Path
                {
                    Data = TiltedPlacement.Shape(
                        [TiltedPlacement.Outline(tilt, band, -inset * _dpiX, -inset * _dpiY)],
                        ToCanvas, patchLeft, patchTop),
                    Stroke = BorderBrushFor(line),
                    StrokeThickness = RealtimeSubtitleColors.BorderThickness,
                    StrokeLineJoin = PenLineJoin.Miter,
                };
            }
        }
        else
        {
            background = new Border
            {
                Width = bandWidth,
                Height = bandHeight,
                Background = _scrimBrush,
                CornerRadius = new CornerRadius(BandCornerRadius),
                RenderTransform = turn,
            };
            Canvas.SetLeft(background, bandLeft);
            Canvas.SetTop(background, bandTop);
            patchBounds = ToPhysicalPatchBounds(bandLeft, bandTop, bandWidth, bandHeight);
            // Turned with the band, so the band's own outline is already the card's shape.
            ApplyBorder(background, line);
        }

        var foreground = SampleForeground(frame, line);
        var text = new Border
        {
            Width = bandWidth,
            Height = bandHeight,
            Padding = new Thickness(ScrimPaddingX, ScrimPaddingY, ScrimPaddingX, ScrimPaddingY),
            ClipToBounds = true,
            RenderTransform = turn,
            Child = GlyphOutline.Automatic(new TextBlock
            {
                Text = line.TranslatedText,
                FontFamily = _textFont,
                FontSize = fontSize,
                FontWeight = _textWeight,
                Foreground = foreground,
                TextWrapping = wrapped ? TextWrapping.Wrap : TextWrapping.NoWrap,
                TextTrimming = TextTrimming.None,
                VerticalAlignment = VerticalAlignment.Center,
                // Against the card's margin, where its lines begin: a comment on a card is set
                // ragged right, and the box's left edge is that margin. A translation read right to
                // left starts at the other margin, the box's right edge, and is ragged left.
                TextAlignment = TextAlignment.Left,
                HorizontalAlignment = TextDirection.IsRightToLeft(line.TranslatedText, _targetLanguage)
                    ? System.Windows.HorizontalAlignment.Right
                    : System.Windows.HorizontalAlignment.Left,
                FlowDirection = TextDirection.Of(line.TranslatedText, _targetLanguage),
            }, _sampleTextColor)
        };
        Canvas.SetLeft(text, bandLeft);
        Canvas.SetTop(text, bandTop);

        return new LineVisual(background, text, patchBounds);
    }

    /// <param name="leftOut">The lines not drawn, by index — see Rebuild.</param>
    private List<LineVisual> BuildVisuals(
        double canvasWidth, double canvasHeight, System.Drawing.Bitmap? frame, IReadOnlySet<int> leftOut)
    {
        // Omitted blocks still reserve their space. A distant hidden
        // number must not move the letters of a separate paper column.
        var coverage = _naturalBackground && !_border &&
            (_orientation == RealtimeTextOrientation.Vertical || _mode != RealtimeBlockMode.Subtitle)
                ? new RealtimeCpuBackground.RepairCoverage
                {
                    Obstacles = leftOut.Count == 0 ? null : _lines,
                    IncludeRowEdges = true,
                } : null;
        using var repairedFrame = _naturalBackground ? RepairNaturalFrame(frame, Drawn(_lines, leftOut), coverage: coverage) : null;
        var visuals = BuildRows(canvasWidth, canvasHeight, frame, leftOut, repairedFrame, coverage).ToList();
        if (_fixedFontSize is { } size && visuals.Count > 1 && _orientation == RealtimeTextOrientation.Horizontal &&
            visuals.Any(v => v.FixedGroup is not null) && !_layoutLines.Any(b => b.Tilt is not null))
            RewrapCrowdedGroups(visuals, size, canvasWidth, canvasHeight, frame, repairedFrame, coverage);

        return visuals;
    }

    // A fixed-size paragraph that grew into a neighbour can sometimes lose a row by
    // wrapping a little wider. Both paragraphs may need to change together. Keep the
    // source covered, its centre fixed and a margin from every other source and band.
    private void RewrapCrowdedGroups(List<LineVisual> visuals, double size, double width, double height,
        System.Drawing.Bitmap? frame, System.Drawing.Bitmap? repairedFrame, RealtimeCpuBackground.RepairCoverage? coverage)
    {
        Rect Source(TranslatedBlock b) => new(b.Bounds.X / _dpiX, b.Bounds.Y / _dpiY,
            b.Bounds.Width / _dpiX, b.Bounds.Height / _dpiY);
        static double MidX(Rect r) => r.X + r.Width / 2;

        bool HitsSource(TranslatedBlock line, Rect band)
        {
            // Hidden lines have no visual. Like Covers, check the original rows too.
            band.Inflate(1, 1);
            // A natural repair reaches beyond the text. Covering a hidden number
            // with its guard would make DrawFrame bring the number back as a label.
            var patch = band;
            if (repairedFrame is not null)
            {
                var (x, y) = BandGuard(line.Bounds.Height / _dpiY);
                patch.Inflate(x, y);
            }
            patch.Scale(_dpiX, _dpiY);
            band.Scale(_dpiX, _dpiY);
            foreach (var b in _layoutLines)
            {
                if (ReferenceEquals(b, line)) continue;
                var area = b.Hidden ? patch : band;
                if (area.IntersectsWith(b.Bounds)) return true;
                if (b.SourceLineBounds is { } rows)
                    foreach (var row in rows)
                        if (area.IntersectsWith(row)) return true;
            }
            return false;
        }

        static bool Clear(int i, Rect band, Rect[] others)
        {
            band.Inflate(1, 1);
            for (int j = 0; j < others.Length; j++)
                if (i != j && band.IntersectsWith(others[j])) return false;
            return true;
        }

        var original = visuals.Select(v => new Rect(Canvas.GetLeft(v.Text), Canvas.GetTop(v.Text),
            v.Text.Width, v.Text.Height)).ToArray();
        List<(int Index, double Room)>? crowded = null;
        for (int i = 0; i < visuals.Count; i++)
        {
            if (visuals[i].FixedGroup is not { } line) continue;
            var source = Source(line);
            var old = original[i];
            double x = MidX(old);
            if (old.Height <= source.Height || old.Height >= height || Math.Abs(x - MidX(source)) > 0.01) continue;
            bool touches = false;
            double room = Math.Min(x, width - x);
            for (int j = 0; j < original.Length; j++)
            {
                if (i == j) continue;
                var other = original[j];
                touches |= old.IntersectsWith(other);
                if (other.Bottom <= source.Top || other.Top >= source.Bottom ||
                    (other.Left < old.Right && other.Right > old.Left)) continue;
                // Shortening the paragraph cannot clear a row alongside its source.
                room = Math.Min(room, Math.Max(other.Left - x, x - other.Right) - 2);
            }
            if (touches && 2 * room > old.Width && !HitsSource(line, source))
                (crowded ??= []).Add((i, 2 * room - old.Width));
        }
        if (crowded is null) return;

        // If two otherwise viable trials compete, give the taller paragraph priority.
        // Break ties by location so changing the reading order cannot move a band.
        crowded.Sort((a, b) =>
        {
            var x = original[a.Index];
            var y = original[b.Index];
            return (x.Height, x.Top, x.Left).CompareTo((y.Height, y.Top, y.Left));
        });
        var typeface = new Typeface(_textFont, FontStyles.Normal, _textWeight, FontStretches.Normal);
        var chosen = original.ToArray();
        var trials = original.ToArray();
        var atLimit = new Rect?[original.Length];

        int BlockedTrial()
        {
            int conflict = -1;
            foreach (var (i, _) in crowded)
            {
                if (trials[i] == chosen[i]) continue;
                var band = Rect.Inflate(trials[i], 1, 1);
                for (int j = 0; j < trials.Length; j++)
                {
                    if (i == j || !band.IntersectsWith(trials[j])) continue;
                    // Neither version of the other band leaves enough space. Reject this
                    // proposal before letting it disqualify a neighbour that could fit.
                    if (band.IntersectsWith(chosen[j])) return i;
                    if (conflict < 0) conflict = i;
                }
            }
            return conflict;
        }

        foreach (double em in new[] { .5, 1.5, 3, 4.5 })
        {
            foreach (var (i, room) in crowded)
            {
                var old = original[i];
                if (chosen[i] != old || Clear(i, old, chosen)) continue;
                // Once the edge has capped this width, only the neighbours can change.
                // Reuse this measurement on later attempts, including a failed fit.
                if (atLimit[i] is { } measured)
                {
                    trials[i] = measured;
                    continue;
                }
                if (size * em >= room) atLimit[i] = old;
                var line = visuals[i].FixedGroup!;
                var source = Source(line);
                // Only a shorter wrap at the requested size can win. Measure just that
                // width, without building a new background or sampling the picture.
                double textWidth = Math.Max(source.Width, 20) + Math.Min(size * em, room);
                if (textWidth + 2 * ScrimPaddingX <= old.Width) continue;
                double textHeight = Measure(line.TranslatedText, typeface, size, textWidth).Height;
                var cover = GroupedCoverage(line);
                var next = BandBounds(cover, cover.Height / _dpiY, textWidth, textHeight,
                    width, height, SourceAlignment.Center);
                if (next.Height >= old.Height || !next.Contains(source) ||
                    Math.Abs(MidX(next) - MidX(old)) > 0.01 || !new Rect(0, 0, width, height).Contains(next) ||
                    HitsSource(line, next)) continue;
                trials[i] = next;
                if (atLimit[i] is not null) atLimit[i] = next;
            }

            // Rejecting a trial puts the original obstacle back. Check again until
            // every surviving trial clears the rectangles that will actually be drawn.
            int blocked;
            while ((blocked = BlockedTrial()) >= 0)
                trials[blocked] = chosen[blocked];
            trials.CopyTo(chosen, 0);
        }

        // Where one shorter paragraph suffices, leave its neighbour at its source width.
        foreach (var (i, _) in crowded)
        {
            var line = visuals[i].FixedGroup!;
            if (chosen[i] == original[i]) continue;
            if (Clear(i, original[i], chosen) && !HitsSource(line, original[i]))
            {
                chosen[i] = original[i];
                continue;
            }
            visuals[i] = DrawBand(line, width, height, frame, repairedFrame, SourceAlignment.Center,
                _sampleTextColor ? coverage?.RowRoom(line.Bounds) : null, chosen[i], size, wrapped: true, inBalloon: line.IsSpeechBalloon)
                with { SourceIndex = visuals[i].SourceIndex };
        }
    }

    private IEnumerable<LineVisual> BuildRows(double canvasWidth, double canvasHeight, System.Drawing.Bitmap? frame,
        IReadOnlySet<int> leftOut, System.Drawing.Bitmap? repairedFrame, RealtimeCpuBackground.RepairCoverage? coverage)
    {
        // Read out of the repair once, and only when a column is about to ask for a plate.
        var backdrop = new Lazy<CaptureBubbleBackdrop?>(() =>
            repairedFrame is null ? null : CaptureBubbleBackdrop.FromRepaired(repairedFrame, coverage));
        var typeface = new Typeface(_textFont, FontStyles.Normal, _textWeight, FontStretches.Normal);
        var balloons = new BalloonFlow();
        for (int lineIndex = 0; lineIndex < _layoutLines.Count; lineIndex++)
        {
            var block = _layoutLines[lineIndex];
            // Left as it is on screen — see TranslatedBlock.Hidden and Rebuild. Only here: everything
            // above and every neighbour's room below still counts it.
            if (leftOut.Contains(lineIndex)) continue;
            if (string.IsNullOrWhiteSpace(block.TranslatedText)) continue;
            if (!DrawableBox.Holds(block)) continue;

            // RunsAcross is the reading stage saying this block is horizontal writing that happened
            // to be on a vertical page — a name plate, a caption box, a scene label. It falls
            // through to the branches below, which are the ones that set a line across.
            if (!HorizontalRow(block))
            {
                // Before the mode, and instead of it. Both of the horizontal branches below are
                // about lines that run across — one wraps a paragraph into rows, the other fits a
                // band to the row it replaces — and neither question exists for a column. What the
                // mode still decides for a vertical block is upstream, in how the frame was read.
                //
                // Which way the translation then runs is the target's: one not written downwards
                // is set across in the column's place (#315, VerticalTargetLanguages).
                var column = _setsDown
                    ? BuildVerticalLine(block, canvasWidth, canvasHeight, frame, repairedFrame, backdrop)
                    : BuildAcrossInColumnsLine(block, canvasWidth, canvasHeight, frame, repairedFrame, backdrop, balloons);
                if (column is { } drawn)
                    yield return drawn with { SourceIndex = lineIndex };
            }
            else if (block.Tilt is not null)
            {
                // Before the mode, for the same reason a column is: a group off a tilted card is
                // set along the card, and splitting it into level rows would lay each row across the
                // comments either side of it — see Ocr.TiltedText.
                if (BuildTiltedLine(block, block.Tilt, canvasWidth, canvasHeight, frame, repairedFrame,
                        _sampleTextColor ? coverage?.Tilted(block.Tilt) : null) is { } tilted)
                    yield return tilted with { SourceIndex = lineIndex };
            }
            // 自動 says group by group what it took each for; a block set to one mode reads every
            // group as that mode. A group 自動 left unmarked is drawn as a line, like 字幕.
            else if ((_mode == RealtimeBlockMode.Auto ? block.ReadAs : _mode) == RealtimeBlockMode.Panel)
            {
                var alignment = RealtimeSourceAlignment.For(_align, RealtimeBlockMode.Panel, block.SourceLineBounds);
                double fontGlyphHeight = GetFontGlyphHeight(block, block.Bounds.Height / _dpiY);
                IReadOnlyList<Rect> sourceRows = block.SourceLineBounds ?? [block.Bounds];
                double fontSize = _fixedFontSize ?? Math.Max(1, Math.Min(
                    SourceFontScale.Calculate(fontGlyphHeight, _latinSourceToCjkTarget),
                    sourceRows.Min(row => PanelRowRoom(row, block, sourceRows, fontGlyphHeight)) / LineHeightRatio));
                var rows = RealtimePanelLines.Split(block,
                    text => new FormattedText(text, CultureInfo.CurrentCulture, TextDirection.Of(text, _targetLanguage),
                        typeface, fontSize, Brushes.Black, _dpiY).WidthIncludingTrailingWhitespace * _dpiX,
                    RealtimePanelLines.AvailableWidths(block, _layoutLines, alignment), alignment);
                if (rows.Count == 1 && rows[0].SourceLineBounds is { Count: > 1 })
                {
                    if (BuildLine(block, canvasWidth, canvasHeight, frame, repairedFrame, alignment) is { } fallback)
                        yield return fallback with { SourceIndex = lineIndex };
                    continue;
                }
                // 固定 keeps the size and gives up the rows instead: one row too long for the source
                // row it sits on would otherwise shrink the whole paragraph — the very thing the
                // reader turned 自動 off to stop. The group drawn as one wrapped block is what a
                // panel that cannot be split falls back to anyway, and it is set at the fixed size.
                //
                // A row too short for the size is not by itself a reason to give the rows up:
                // interface text is often set in rows barely taller than its letters, and over a
                // menu each of those becoming a band centred on its source moved every short item
                // off the left margin the menu is read down. The row's box grows to the size
                // instead — see BuildPanelLine.
                //
                // Only while the grown box still fits between its neighbours, though. Past the
                // distance to the next row's centre it reaches into that row's own box, and two
                // grown rows drawn over each other are unreadable — a size picked for dialogue, 32,
                // over a menu with rows 20px apart. The group is the honest answer there too.
                if (_fixedFontSize is not null && rows.Any(row => row.SourceLineBounds is not { Count: > 1 }
                    && (Measure(row.TranslatedText, typeface, fontSize, null) is var measured)
                    && (measured.Width > row.Bounds.Width / _dpiX
                        || measured.Height > NearestRowPitch(row.Bounds, block, rows.Select(other => other.Bounds)) / _dpiY)))
                {
                    if (BuildLine(block, canvasWidth, canvasHeight, frame, repairedFrame, alignment) is { } fallback)
                        yield return fallback with { SourceIndex = lineIndex };
                    continue;
                }
                // Keep one font size across the paragraph, including uneven row widths. 固定 has
                // nothing to do here: every row was just found to fit at the size it has.
                if (_fixedFontSize is null)
                {
                    var rowBounds = rows.Select(row => row.Bounds).ToList();
                    foreach (var row in rows)
                    {
                        var measured = Measure(row.TranslatedText, typeface, fontSize, null);
                        double scale = Math.Min(1, Math.Min(
                            row.Bounds.Width / _dpiX / Math.Max(1, measured.Width),
                            // Its own box or as far as the next row, whichever is more: the size
                            // was held to the row's room above, and what is left to keep is that
                            // the line it makes — taller than LineHeightRatio in most typefaces —
                            // stays clear of its neighbours. BuildPanelLine grows the box to it.
                            Math.Max(row.Bounds.Height, NearestRowPitch(row.Bounds, block, rowBounds)) / _dpiY
                                / Math.Max(1, measured.Height)));
                        fontSize *= scale;
                    }
                }
                // One patch over the whole group, as the wrapped block drew before rows were split:
                // per-row patches left the gaps between OCR boxes and their ragged widths showing,
                // so a joined group no longer read as one unit.
                var scrim = rows.Select(row => row.Bounds).Aggregate(Rect.Union);
                // As tall as the paragraph was read, whatever its rows were steadied to: the patch
                // is there to cover the source, and a first or last row drawn a little shorter than
                // its box would leave a sliver of it showing.
                var read = _lines[lineIndex].Bounds;
                if (!ReferenceEquals(_lines[lineIndex], block) && !read.IsEmpty && read.Height > 0)
                {
                    double scrimTop = Math.Min(scrim.Top, read.Top);
                    scrim = new Rect(scrim.X, scrimTop, scrim.Width, Math.Max(scrim.Bottom, read.Bottom) - scrimTop);
                }
                for (int index = 0; index < rows.Count; index++)
                {
                    var row = rows[index];
                    // Invalid source geometry keeps the original whole-block fallback.
                    var visual = row.SourceLineBounds is { Count: > 1 }
                        ? BuildLine(row, canvasWidth, canvasHeight, frame, repairedFrame, alignment)
                        : BuildPanelLine(row, canvasWidth, canvasHeight, frame, fontSize, index == 0 ? scrim : null, repairedFrame,
                            // The group's patch is the first row's, so it is measured against the whole group.
                            () => OverhangOf(block), alignment, coverage?.Outer(_lines[lineIndex].Bounds),
                            coverage?.Ends(_lines[lineIndex].Bounds), block);
                    if (visual is { } drawn)
                        yield return drawn with { SourceIndex = lineIndex, JoinsPrevious = index != 0 };
                }
            }
            else
            {
                var alignment = block.IsSpeechBalloon && _align == RealtimeTextAlign.Auto
                    ? SourceAlignment.Center
                    : RealtimeSourceAlignment.For(_align, RealtimeBlockMode.Subtitle, block.SourceLineBounds);
                if (BuildLine(block, canvasWidth, canvasHeight, frame, repairedFrame, alignment,
                        _sampleTextColor ? coverage?.RowRoom(_lines[lineIndex].Bounds) : null) is not { } visual) continue;
                yield return visual with
                {
                    SourceIndex = lineIndex,
                    FixedGroup = _fixedFontSize is not null && alignment != SourceAlignment.Left &&
                        block.SourceLineBounds is { Count: > 1 } ? block : null
                };
            }
        }
    }

    /// <summary>
    /// What a column group is fitted with: the cell it starts from, how long a column may run, the
    /// width it is kept to if it can be, and the block's width it is never let past.
    /// </summary>
    /// <remarks>
    /// <para>自動 starts from the source's own character pitch and keeps to the source's width,
    /// shrinking before it takes a column the balloon did not have — see
    /// <see cref="VerticalTextGrid.FitWithin"/>.</para>
    ///
    /// <para>固定 is the horizontal rule turned on its side: the reader's size, more columns when the
    /// sentence is too long for one, and smaller only when even the block's width will not take it —
    /// <see cref="RealtimeFixedFontLayout"/> is the same three steps across. So it starts from the
    /// fixed size over the fill, which draws its glyph at exactly that size and makes 24 down look as
    /// large as 24 across, and it is kept to the block's width instead of the source's, which leaves
    /// FitWithin shrinking only where the block runs out. The columns stay the source's length: a
    /// longer translation is wider, never taller, for the reason the column length is the source's
    /// in the first place.</para>
    /// </remarks>
    private (double Cell, double ColumnLength, double ColumnRoom, double MaxWidth) VerticalFit(
        double cellPreferred, double sourceWidth, double sourceLength, double canvasWidth)
    {
        double sourceRoom = Math.Max(cellPreferred, sourceWidth);
        double maxWidth = Math.Max(sourceRoom, canvasWidth - ScrimPaddingX * 2);
        if (_fixedFontSize is { } fixedSize)
        {
            double fixedCell = fixedSize / VerticalGlyphFill;
            return (fixedCell, Math.Max(fixedCell, sourceLength), maxWidth, maxWidth);
        }

        return (cellPreferred, Math.Max(cellPreferred, sourceLength), sourceRoom, maxWidth);
    }

    /// <summary>
    /// One vertical column group: the translation set downwards in square cells over the source it
    /// replaces, against the top of it and centred across it.
    /// </summary>
    /// <remarks>
    /// The two halves of that anchor are not the same decision, and <see cref="VerticalTextGrid.Cells"/>
    /// is where both are written down — the screenshot overlay sets its bubbles by the same rule.
    /// Along the writing the top is where the source sentence began; across it there is no such
    /// corner, so slack is spent on both sides as the horizontal band spends it (see
    /// <see cref="RealtimeBandPlacement"/>).
    ///
    /// The grid never grows past the block. This window is exactly the rectangle the user drew, so
    /// anything outside it is not rendered — and a sentence ending early with nothing to say so is
    /// the failure the wrapped fallback in <see cref="BuildLine"/> exists to avoid. The cell shrinks
    /// instead; see <see cref="VerticalTextGrid.FitWithin"/>.
    /// </remarks>
    private LineVisual? BuildVerticalLine(
        TranslatedBlock line, double canvasWidth, double canvasHeight,
        System.Drawing.Bitmap? frame, System.Drawing.Bitmap? repairedFrame,
        Lazy<CaptureBubbleBackdrop?> backdrop)
    {
        if (line.Tilt is { Column: true } tilt)
            return BuildTiltedVerticalLine(line, tilt, canvasWidth, frame, repairedFrame, backdrop);

        double left = line.Bounds.X / _dpiX;
        double top = line.Bounds.Y / _dpiY;
        double sourceWidth = line.Bounds.Width / _dpiX;
        double sourceHeight = line.Bounds.Height / _dpiY;
        if (sourceWidth <= 0 || sourceHeight <= 0) return null;

        // Spaces are dropped rather than given a cell of their own. A blank square in the middle of
        // a column does not read as a word break in vertical writing, it reads as the end of the
        // line — and a translation into Chinese or Japanese has no word spaces to lose anyway.
        string glyphs = new([.. line.TranslatedText.Where(character => !char.IsWhiteSpace(character))]);
        if (glyphs.Length == 0) return null;

        // The cell is square and sized on the column's character pitch, kept separate from the
        // detector's padded coverage width — see VerticalOcrGeometry.PrepareBlocks.
        double cellPreferred = Math.Max(MinFontSize, GetGlyphHeight(line, sourceWidth));

        // THE COLUMN IS AS LONG AS THE ONE IT REPLACES, not as long as the block. This is the
        // vertical half of what the band does when it sizes a line to the row underneath it rather
        // than to the whole block — and getting it wrong is not untidy here, it is unreadable: over
        // a comic page the block IS the page, so a grid given the block's height fits every sentence
        // into a single column and runs it from the top of the picture to the bottom, straight
        // across the panels either side of the balloon it came from.
        //
        // The source's own width is handed over for the same reason: a translation too long for the
        // balloon is set smaller inside it before it is allowed to take a column beside it, because
        // the column beside it is picture. Only the block bounds how far that may finally reach.
        // That is 自動's order; 固定 takes the columns first — see VerticalFit.
        var (cell, columnLength, columnRoom, maxWidth) = VerticalFit(
            cellPreferred, sourceWidth, Math.Min(sourceHeight, canvasHeight - ScrimPaddingY * 2), canvasWidth);

        // A hanging comma or full stop takes a row under the columns, past the source's own length.
        // It is allowed that row only while the grid still ends inside the block with the
        // background's padding under it: any further and the clamp below would lift the whole grid
        // off the source to make room.
        double hangingReach = canvasHeight - ScrimPaddingY - Math.Max(0, top);

        var (cellSize, gridWidth, gridHeight, breaks) = VerticalTextGrid.FitWithin(
            columnRoom, columnLength, maxWidth, cell, MinFontSize, glyphs, hangingReach);

        // Top of the source, centred across it, kept inside the block — the rule
        // VerticalTextGrid.Cells sets a grid by, applied here because the grid handed to it is cut
        // to size and so has no slack of its own left to centre in.
        double gridLeft = Math.Clamp(
            left + (sourceWidth - gridWidth) / 2, 0, Math.Max(0, canvasWidth - gridWidth));
        double gridTop = Math.Clamp(top, 0, Math.Max(0, canvasHeight - gridHeight));

        // The background has to cover both: the source, which is the thing being hidden, and the
        // grid, which may reach further left when the translation needs more columns than the
        // original had.
        double scrimLeft = Math.Max(0, Math.Min(gridLeft, left) - ScrimPaddingX);
        double scrimTop = Math.Max(0, Math.Min(gridTop, top) - ScrimPaddingY);
        double scrimRight = Math.Min(
            canvasWidth, Math.Max(gridLeft + gridWidth, left + sourceWidth) + ScrimPaddingX);
        double scrimBottom = Math.Min(
            canvasHeight, Math.Max(gridTop + gridHeight, top + sourceHeight) + ScrimPaddingY);
        double scrimWidth = Math.Max(0, scrimRight - scrimLeft);
        double scrimHeight = Math.Max(0, scrimBottom - scrimTop);

        if (_naturalBackground && !_border && backdrop.Value is { } page && page.HasPaper(line.Bounds))
        {
            var occupied = VerticalTextGrid.Cells(glyphs, new Rect(gridLeft, gridTop, gridWidth, gridHeight),
                    cellSize, breaks).Select(cell => cell.Cell).Aggregate(Rect.Empty, Rect.Union);
            var written = occupied.IsEmpty ? Rect.Empty :
                new Rect(occupied.X * _dpiX, occupied.Y * _dpiY, occupied.Width * _dpiX, occupied.Height * _dpiY);
            var sampled = SampleForeground(frame, line);
            // Fixed colours have no automatic ink pass to provide local contrast.
            if (!_sampleTextColor && page.PaperColumn(line.Bounds, written, sampled.Color, cellSize * _dpiY) is { } fixedPaper)
            {
                var patch = fixedPaper.Area;
                var fixedSurface = new Border
                {
                    Background = fixedPaper.Brush, Width = patch.Width / _dpiX, Height = patch.Height / _dpiY,
                };
                Canvas.SetLeft(fixedSurface, patch.X / _dpiX);
                Canvas.SetTop(fixedSurface, patch.Y / _dpiY);
                return VerticalVisual(line, fixedSurface, patch, sampled, glyphs, cellSize,
                    gridLeft + fixedPaper.X / _dpiX, gridTop + fixedPaper.Y / _dpiY, gridWidth, gridHeight,
                    next => next.RepaintColumn(patch, fixedPaper.Cells, sampled.Color), breaks: breaks);
            }
            if (_sampleTextColor)
            {
                var (area, dx, dy) = page.PlaceColumn(line.Bounds, written, cellSize * _dpiY);
                var surface = BalloonSurface.Place(page, area, _dpiX, _dpiY);
                var ink = UsePlateInk(sampled.Color) ? CaptureBubbleBackdrop.PaperInk(sampled.Color) : sampled.Color;
                return VerticalVisual(line, surface, area, Freeze(new SolidColorBrush(ink)), glyphs, cellSize,
                    gridLeft + dx / _dpiX, gridTop + dy / _dpiY, gridWidth, gridHeight, null, breaks: breaks);
            }
        }
        var (background, patchBounds, foreground, replate) = ColumnBackground(
            line, frame, repairedFrame, backdrop, cellPreferred, sourceWidth,
            scrimLeft, scrimTop, scrimWidth, scrimHeight, canvasWidth, canvasHeight);
        return VerticalVisual(line, background, patchBounds, foreground,
            glyphs, cellSize, gridLeft, gridTop, gridWidth, gridHeight, replate, breaks: breaks);
    }

    /// <summary>
    /// A column group whose target is not written downwards: the translation set across in its
    /// place, on the background a column gets — see <see cref="AcrossInColumnsLayout"/> for the fit.
    /// </summary>
    /// <remarks>
    /// <para>Kept inside the block, as every line here is, and away from the other lines on screen,
    /// which are as likely as not further balloons being set across too. A tilted group is set in
    /// its level box and turned onto the card, as the screenshot overlay sets it — see
    /// <see cref="BuildTiltedAcrossInColumnsLine"/>.</para>
    ///
    /// <para>固定 takes all the room before any of the size, as it does down a column (see
    /// <see cref="VerticalFit"/>); 自動 shrinks within the balloon's own margin first.</para>
    /// </remarks>
    private LineVisual? BuildAcrossInColumnsLine(
        TranslatedBlock line, double canvasWidth, double canvasHeight,
        System.Drawing.Bitmap? frame, System.Drawing.Bitmap? repairedFrame,
        Lazy<CaptureBubbleBackdrop?> backdrop, BalloonFlow balloons)
    {
        if (line.Tilt is { Column: true } tilt)
            return BuildTiltedAcrossInColumnsLine(line, tilt, frame, repairedFrame, backdrop);

        double left = line.Bounds.X / _dpiX;
        double top = line.Bounds.Y / _dpiY;
        double sourceWidth = line.Bounds.Width / _dpiX;
        double sourceHeight = line.Bounds.Height / _dpiY;
        if (sourceWidth <= 0 || sourceHeight <= 0) return null;

        string text = line.TranslatedText.Trim();
        if (text.Length == 0) return null;

        // The column's character pitch, as BuildVerticalLine sizes its cell from — never wider than
        // the group, whose line bounds are columns and whose median is a column's length.
        double cellPreferred = Math.Max(MinFontSize, Math.Min(GetGlyphHeight(line, sourceWidth), sourceWidth));

        // In the block's pixels, then in this window's units, less the band's padding so the band
        // round the text stays inside the block.
        var limit = new Rect(
            ScrimPaddingX * _dpiX, ScrimPaddingY * _dpiY,
            Math.Max(0, _sourceBounds.Width - ScrimPaddingX * 2 * _dpiX),
            Math.Max(0, _sourceBounds.Height - ScrimPaddingY * 2 * _dpiY));
        var typeface = new Typeface(_textFont, FontStyles.Normal, _textWeight, FontStretches.Normal);
        AcrossInColumnsFit MeasureGroup(TranslatedBlock group)
        {
            double w = group.Bounds.Width / _dpiX;
            double pitch = Math.Max(MinFontSize, Math.Min(GetGlyphHeight(group, w), w));
            var room = AcrossInColumnsRoom.Within(group.Bounds,
                _lines.Where(other => other.Bounds != group.Bounds && !string.IsNullOrWhiteSpace(other.TranslatedText))
                    .Select(other => other.Bounds), limit);
            room = new(room.Left / _dpiX, room.Right / _dpiX, room.Below / _dpiY);
            return AcrossInColumnsLayout.Fit(
                group.TranslatedText.Trim(), w, group.Bounds.Height / _dpiY,
                preferredFontSize: _fixedFontSize ?? pitch * VerticalGlyphFill,
                readableFontSize: MinFontSize,
                emergencyFontSize: MinFontSize,
                room,
                (part, size, width) => Measure(part, typeface, size, width),
                keepSize: _fixedFontSize is not null);
        }

        var page = _naturalBackground && !_border && _sampleTextColor ? backdrop.Value : null;
        // A fixed-resolution page has the same room at every Windows scale.
        // Only a confirmed balloon can trade the usual 8.5 DIP floor for a
        // clean fit at high DPI. Retain at least 13 pixels at 150–200%.
        double floor = page?.HasPaper(line.Bounds) == true ? Math.Clamp(13 / _dpiY, 6.5, MinFontSize) : MinFontSize;
        var fit = balloons.Place(line, _layoutLines, page, typeface, _dpiX, _dpiY,
            _fixedFontSize is null ? floor : double.PositiveInfinity, limit, _targetLanguage, MeasureGroup);

        double textLeft = left + fit.Left;
        double textTop = top + fit.Top;
        double scrimLeft = Math.Max(0, Math.Min(textLeft, left) - ScrimPaddingX);
        double scrimTop = Math.Max(0, Math.Min(textTop, top) - ScrimPaddingY);
        double scrimRight = Math.Min(
            canvasWidth, Math.Max(textLeft + fit.Width, left + sourceWidth) + ScrimPaddingX);
        double scrimBottom = Math.Min(
            canvasHeight, Math.Max(textTop + fit.Height, top + sourceHeight) + ScrimPaddingY);
        double scrimWidth = Math.Max(0, scrimRight - scrimLeft);
        double scrimHeight = Math.Max(0, scrimBottom - scrimTop);

        Border background;
        System.Drawing.Rectangle patchBounds;
        SolidColorBrush foreground;
        Func<CaptureBubbleBackdrop, System.Windows.Media.Brush?>? replate = null;
        if (page?.HasPaper(line.Bounds) == true)
        {
            patchBounds = page.PaperArea(line.Bounds, new Rect(textLeft * _dpiX, textTop * _dpiY,
                fit.Width * _dpiX, fit.Height * _dpiY));
            background = BalloonSurface.Place(page, patchBounds, _dpiX, _dpiY);
            foreground = SampleForeground(frame, line);
            if (UsePlateInk(foreground.Color))
                foreground = Freeze(new SolidColorBrush(CaptureBubbleBackdrop.PaperInk(foreground.Color)));
        }
        else
            (background, patchBounds, foreground, replate) = ColumnBackground(
                line, frame, repairedFrame, backdrop, cellPreferred, sourceWidth,
                scrimLeft, scrimTop, scrimWidth, scrimHeight, canvasWidth, canvasHeight);

        // Not clipped: the fit's last resort is taller than the room, and the sentence is worth more
        // than the edge of the band — see AcrossInColumnsLayout.
        var written = new Border
        {
            Width = fit.Width,
            Child = GlyphOutline.Automatic(new TextBlock
            {
                Text = text,
                FontFamily = _textFont,
                FontSize = fit.FontSize,
                FontWeight = _textWeight,
                Foreground = foreground,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.None,
                // Every line centred: a balloon is lettered that way, not set as a paragraph.
                TextAlignment = TextAlignment.Center,
                FlowDirection = TextDirection.Of(text, _targetLanguage),
            }, _sampleTextColor),
        };
        Canvas.SetLeft(written, textLeft);
        Canvas.SetTop(written, textTop);

        return new LineVisual(background, written, patchBounds, replate);
    }

    /// <summary>
    /// A tilted column group whose target is not written downwards: set across in the group's level
    /// box, on the background a tilted column gets, and turned onto the card with it — see
    /// <see cref="BuildTiltedVerticalLine"/>.
    /// </summary>
    /// <remarks>
    /// No room past the group's own box, as the screenshot overlay gives a tilted group — see its
    /// BuildTiltedAcrossInColumns for why.
    /// </remarks>
    private LineVisual? BuildTiltedAcrossInColumnsLine(
        TranslatedBlock line, Services.Ocr.TiltedText tilt,
        System.Drawing.Bitmap? frame, System.Drawing.Bitmap? repairedFrame,
        Lazy<CaptureBubbleBackdrop?> backdrop)
    {
        Point ToCanvas(Point pixel) => new(pixel.X / _dpiX, pixel.Y / _dpiY);

        var level = _sampleTextColor ? backdrop.Value?.Tilted(tilt)?.Room ?? tilt.Box : tilt.Box;
        double left = level.X / _dpiX, top = level.Y / _dpiY;
        double sourceWidth = level.Width / _dpiX, sourceHeight = level.Height / _dpiY;
        if (sourceWidth <= 0 || sourceHeight <= 0) return null;

        string text = line.TranslatedText.Trim();
        if (text.Length == 0) return null;

        double cellPreferred = Math.Max(MinFontSize, Math.Min(GetGlyphHeight(line, sourceWidth), sourceWidth));
        var typeface = new Typeface(_textFont, FontStyles.Normal, _textWeight, FontStretches.Normal);
        var fit = AcrossInColumnsLayout.Fit(
            text, sourceWidth, sourceHeight,
            preferredFontSize: _fixedFontSize ?? cellPreferred * VerticalGlyphFill,
            readableFontSize: MinFontSize,
            emergencyFontSize: MinFontSize,
            AcrossInColumnsRoom.None,
            (part, size, width) => Measure(part, typeface, size, width),
            keepSize: _fixedFontSize is not null);

        // The band in the level frame, round both the source and the text, as an upright one is.
        double textLeft = left + fit.Left;
        double textTop = top + fit.Top;
        double scrimLeft = Math.Min(textLeft, left) - ScrimPaddingX;
        double scrimTop = Math.Min(textTop, top) - ScrimPaddingY;
        double scrimWidth = Math.Max(textLeft + fit.Width, left + sourceWidth) + ScrimPaddingX - scrimLeft;
        double scrimHeight = Math.Max(textTop + fit.Height, top + sourceHeight) + ScrimPaddingY - scrimTop;

        var (background, patchBounds, foreground, replate) = TiltedColumnBackground(
            line, tilt, frame, repairedFrame, backdrop, cellPreferred, sourceWidth,
            scrimLeft, scrimTop, scrimWidth, scrimHeight);

        var written = new Border
        {
            Width = fit.Width,
            Child = GlyphOutline.Automatic(new TextBlock
            {
                Text = text,
                FontFamily = _textFont,
                FontSize = fit.FontSize,
                FontWeight = _textWeight,
                Foreground = foreground,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.None,
                TextAlignment = TextAlignment.Center,
                FlowDirection = TextDirection.Of(text, _targetLanguage),
            }, _sampleTextColor),
            RenderTransform = TiltedPlacement.For(tilt, ToCanvas, textLeft, textTop),
        };
        Canvas.SetLeft(written, textLeft);
        Canvas.SetTop(written, textTop);

        return new LineVisual(background, written, patchBounds, replate);
    }

    /// <summary>
    /// What goes under a column group's translation, set down or across: the capture overlay's plate
    /// when 進階選項 can build one, the repaired patch when it cannot, and the band otherwise — with the
    /// colour to write in on it. Placed on the canvas already.
    /// </summary>
    /// <remarks>
    /// The guard round the patch is the column's whichever way the translation runs: it is there for
    /// the source's detached marks, and those sit where the source's writing puts them.
    /// </remarks>
    private (Border Background, System.Drawing.Rectangle PatchBounds, SolidColorBrush Foreground,
        Func<CaptureBubbleBackdrop, System.Windows.Media.Brush?>? Replate) ColumnBackground(
        TranslatedBlock line, System.Drawing.Bitmap? frame, System.Drawing.Bitmap? repairedFrame,
        Lazy<CaptureBubbleBackdrop?> backdrop, double cellPreferred, double sourceWidth,
        double scrimLeft, double scrimTop, double scrimWidth, double scrimHeight,
        double canvasWidth, double canvasHeight)
    {
        double patchLeft = scrimLeft;
        double patchTop = scrimTop;
        double patchWidth = scrimWidth;
        double patchHeight = scrimHeight;
        ImageBrush? naturalBrush = null;
        var foreground = SampleForeground(frame, line);

        if (_naturalBackground && frame is not null && backdrop.Value is { } plates
            && Plated(line, plates, frame, cellPreferred, foreground.Color,
                scrimLeft, scrimTop, scrimWidth, scrimHeight) is { } plated)
        {
            if (UsePlateInk(foreground.Color)) foreground = plated.Text;
            ApplyBorder(plated.Surface, line);
            return (plated.Surface, plated.Bounds, foreground, plated.Replate);
        }

        if (_naturalBackground)
        {
            // The guard is the horizontal one turned with the writing. What it is there for is the
            // detached marks the detection box leaves out, and in vertical Japanese the dakuten sits
            // to the right of its glyph rather than above it — so the generous side is X here, and
            // both are measured from the column's width instead of a line's height.
            double naturalGuardX = Math.Clamp(sourceWidth * 0.40, MinNaturalGuardY, 26);
            double naturalGuardY = Math.Clamp(sourceWidth * 0.20, MinNaturalGuardX, 20);
            double guardLeft = Math.Max(0, scrimLeft - naturalGuardX);
            double guardTop = Math.Max(0, scrimTop - naturalGuardY);
            double guardRight = Math.Min(canvasWidth, scrimLeft + scrimWidth + naturalGuardX);
            double guardBottom = Math.Min(canvasHeight, scrimTop + scrimHeight + naturalGuardY);
            double guardWidth = Math.Max(0, guardRight - guardLeft);
            double guardHeight = Math.Max(0, guardBottom - guardTop);

            naturalBrush = BuildNaturalBrush(
                repairedFrame, ToPhysicalPatchBounds(guardLeft, guardTop, guardWidth, guardHeight));

            if (naturalBrush is not null)
            {
                patchLeft = guardLeft;
                patchTop = guardTop;
                patchWidth = guardWidth;
                patchHeight = guardHeight;
            }
        }

        // Grown before the bounds are taken: a band that falls back from the repair is still
        // repainted from those bounds by the refresh, and has to be the same rectangle as they are.
        if (naturalBrush is null)
            (patchLeft, patchTop, patchWidth, patchHeight) = CoverOverhang(
                OverhangOf(line), patchLeft, patchTop, patchWidth, patchHeight, canvasWidth, canvasHeight);
        var patchBounds = ToPhysicalPatchBounds(patchLeft, patchTop, patchWidth, patchHeight);
        if (naturalBrush is not null && !_border)
        {
            // Match the physical bitmap exactly. Stretching an outward-rounded
            // crop back to fractional DIPs resamples even the unchanged pixels.
            patchLeft = patchBounds.X / _dpiX;
            patchTop = patchBounds.Y / _dpiY;
            patchWidth = patchBounds.Width / _dpiX;
            patchHeight = patchBounds.Height / _dpiY;
        }
        var background = new Border
        {
            Width = patchWidth,
            Height = patchHeight,
            Background = (System.Windows.Media.Brush?)naturalBrush ?? _scrimBrush,
            CornerRadius = new CornerRadius(naturalBrush is null ? BandCornerRadius : 0),
        };
        ApplyBorder(background, line);

        Canvas.SetLeft(background, patchLeft);
        Canvas.SetTop(background, patchTop);
        return (background, patchBounds, foreground, null);
    }

    /// <summary>
    /// A column group off a tilted card or strip: set in the group's level box the way
    /// <see cref="BuildVerticalLine"/> sets an upright one, and turned back onto the page with its
    /// background — see <see cref="Services.Ocr.TiltedText"/> and <see cref="Services.Ocr.TiltedColumns"/>.
    /// </summary>
    /// <remarks>
    /// <para>The same three looks as an upright column, each in the group's shape: the band turned
    /// with the text; the plate cut to the turned band; and the repaired patch clipped to the band
    /// grown by the guard and to the quadrilaterals the repair erased, as a tilted line's is (see
    /// <see cref="BuildTiltedLine"/>).</para>
    ///
    /// <para>Sized on the level box, which is the room the columns really take. The upright box
    /// round a turned group is wider by its length times the sine of the turn — 146px against about
    /// 110 for the two columns of a strip at 12° in vertical-image-ja4 — and a grid fitted to that
    /// has room for a column the source does not.</para>
    ///
    /// <para>Nothing is held inside the window: the box is already on the source, and clamping a
    /// turned shape by its upright corners would pull it off the writing it covers.</para>
    /// </remarks>
    private LineVisual? BuildTiltedVerticalLine(
        TranslatedBlock line, Services.Ocr.TiltedText tilt, double canvasWidth,
        System.Drawing.Bitmap? frame, System.Drawing.Bitmap? repairedFrame,
        Lazy<CaptureBubbleBackdrop?> backdrop)
    {
        Point ToCanvas(Point pixel) => new(pixel.X / _dpiX, pixel.Y / _dpiY);

        var level = _sampleTextColor ? backdrop.Value?.Tilted(tilt)?.Room ?? tilt.Box : tilt.Box;
        double left = level.X / _dpiX, top = level.Y / _dpiY;
        double sourceWidth = level.Width / _dpiX, sourceHeight = level.Height / _dpiY;
        if (sourceWidth <= 0 || sourceHeight <= 0) return null;

        string glyphs = new([.. line.TranslatedText.Where(character => !char.IsWhiteSpace(character))]);
        if (glyphs.Length == 0) return null;

        double cellPreferred = Math.Max(MinFontSize, GetGlyphHeight(line, sourceWidth));
        var (cell, columnLength, columnRoom, maxWidth) = VerticalFit(
            cellPreferred, sourceWidth, sourceHeight, canvasWidth);
        // No reach, so nothing hangs, and the breaks are not passed on: a tilted group is set as it
        // always was. Without a hanging row the size is the one the columns would have broken
        // plainly at, so the two still agree.
        var (cellSize, gridWidth, gridHeight, _) = VerticalTextGrid.FitWithin(
            columnRoom, columnLength, maxWidth, cell, MinFontSize, glyphs);

        // Top of the source, centred across it — VerticalTextGrid.Cells' rule, in the level frame.
        double gridLeft = left + (sourceWidth - gridWidth) / 2;
        double gridTop = top;
        double scrimLeft = Math.Min(gridLeft, left) - ScrimPaddingX;
        double scrimTop = Math.Min(gridTop, top) - ScrimPaddingY;
        double scrimWidth = Math.Max(gridLeft + gridWidth, left + sourceWidth) + ScrimPaddingX - scrimLeft;
        double scrimHeight = Math.Max(gridTop + gridHeight, top + sourceHeight) + ScrimPaddingY - scrimTop;
        var turnText = TiltedPlacement.For(tilt, ToCanvas, gridLeft, gridTop);
        var (background, patchBounds, foreground, replate) = TiltedColumnBackground(
            line, tilt, frame, repairedFrame, backdrop, cellPreferred, sourceWidth,
            scrimLeft, scrimTop, scrimWidth, scrimHeight);
        return VerticalVisual(line, background, patchBounds, foreground,
            glyphs, cellSize, gridLeft, gridTop, gridWidth, gridHeight, replate, turnText);
    }

    /// <summary>
    /// What goes under a tilted column group's translation, set down or across: the plate cut to the
    /// turned band, the repaired patch clipped to it and to what the repair erased, or the band
    /// turned onto the card — see <see cref="BuildTiltedVerticalLine"/>. Placed on the canvas already.
    /// </summary>
    /// <param name="scrimLeft">The band in the level frame, in this window's units, as the next three are.</param>
    private (Border Background, System.Drawing.Rectangle PatchBounds, SolidColorBrush Foreground,
        Func<CaptureBubbleBackdrop, System.Windows.Media.Brush?>? Replate) TiltedColumnBackground(
        TranslatedBlock line, Services.Ocr.TiltedText tilt, System.Drawing.Bitmap? frame, System.Drawing.Bitmap? repairedFrame,
        Lazy<CaptureBubbleBackdrop?> backdrop, double cellPreferred, double sourceWidth,
        double scrimLeft, double scrimTop, double scrimWidth, double scrimHeight)
    {
        Point ToCanvas(Point pixel) => new(pixel.X / _dpiX, pixel.Y / _dpiY);
        // The band in capture pixels, in the level frame.
        var band = new Rect(scrimLeft * _dpiX, scrimTop * _dpiY, scrimWidth * _dpiX, scrimHeight * _dpiY);
        var foreground = SampleForeground(frame, line);

        // Round the band, as a tilted line's patch is, rather than round the upright element it is
        // painted on. Inset by half the stroke, as a Border's lies inside its box.
        void Outline(Border surface, double surfaceLeft, double surfaceTop)
        {
            if (!_border) return;
            double inset = RealtimeSubtitleColors.BorderThickness / 2;
            surface.Child = new System.Windows.Shapes.Path
            {
                Data = TiltedPlacement.Shape(
                    [TiltedPlacement.Outline(tilt, band, -inset * _dpiX, -inset * _dpiY)],
                    ToCanvas, surfaceLeft, surfaceTop),
                Stroke = BorderBrushFor(line),
                StrokeThickness = RealtimeSubtitleColors.BorderThickness,
                StrokeLineJoin = PenLineJoin.Miter,
            };
        }

        if (_naturalBackground && frame is not null && backdrop.Value is { } plates)
        {
            // The plate an upright column gets (see Plated), cut to the turned band and fading out
            // beyond it, as the capture overlay's tilted bubble is.
            if (_sampleTextColor && plates.Tilted(tilt) is { } paper)
            {
                var ink = UsePlateInk(foreground.Color)
                    ? Freeze(new SolidColorBrush(CaptureBubbleBackdrop.PaperInk(foreground.Color))) : foreground;
                return (paper.Surface(plates, ToCanvas), paper.Pixels, ink, next => next.RepaintTilted(paper, ink.Color));
            }
            var outline = tilt.Corners(band);
            double glyphPixels = cellPreferred * _dpiX;
            double feather = CaptureBubbleBackdrop.Feather(glyphPixels);
            var area = Services.Ocr.TiltedText.Enclosing(outline);
            area.Inflate(feather, feather);
            var wash = SourceTextColorSampler.Sample(frame, tilt.SampleArea)?.Background ?? _scrimBrush.Color;
            var text = foreground.Color;
            if (plates.Plate(area, wash, text, glyphPixels, band.Height, [outline]) is { } plate)
            {
                double plateLeft = area.X / _dpiX, plateTop = area.Y / _dpiY;
                var surface = new Border
                {
                    Background = plate.Brush,
                    Width = area.Width / _dpiX,
                    Height = area.Height / _dpiY,
                    ClipToBounds = true,
                };
                Canvas.SetLeft(surface, plateLeft);
                Canvas.SetTop(surface, plateTop);
                Outline(surface, plateLeft, plateTop);
                var ink = UsePlateInk(foreground.Color) ? plate.Text : foreground.Color;
                return (surface,
                    ToPhysicalPatchBounds(plateLeft, plateTop, area.Width / _dpiX, area.Height / _dpiY),
                    Freeze(new SolidColorBrush(ink)),
                    next => next.Plate(area, wash, ink, glyphPixels, band.Height, [outline], fixedInk: true)?.Brush);
            }

            // Read from inside the card: the upright box round the band is partly the page.
            var sample = tilt.SampleArea;
            if (plates.Card(sample, text) is { } card)
            {
                var surface = new Border
                {
                    Background = Freeze(new SolidColorBrush(card.Background)),
                    Width = scrimWidth,
                    Height = scrimHeight,
                    RenderTransform = TiltedPlacement.For(tilt, ToCanvas, scrimLeft, scrimTop),
                };
                Canvas.SetLeft(surface, scrimLeft);
                Canvas.SetTop(surface, scrimTop);
                ApplyBorder(surface, line);
                return (surface,
                    ToPhysicalPatchBounds(scrimLeft, scrimTop, scrimWidth, scrimHeight),
                    UsePlateInk(foreground.Color) ? Freeze(new SolidColorBrush(card.Text)) : foreground,
                    next => next.Card(sample, card.Text, fixedInk: true) is { } again ? Freeze(new SolidColorBrush(again.Background)) : null);
            }
        }

        Border background;
        System.Drawing.Rectangle patchBounds;
        if (_naturalBackground)
        {
            // The guard an upright column has — generous across the column, where the dakuten sit —
            // round the band, and every quadrilateral the repair erased: a patch is a copy of the
            // repair, and anything erased outside it would show the source again.
            double guardX = Math.Clamp(sourceWidth * 0.40, MinNaturalGuardY, 26) * _dpiX;
            double guardY = Math.Clamp(sourceWidth * 0.20, MinNaturalGuardX, 20) * _dpiY;
            Point[][] shape = [TiltedPlacement.Outline(tilt, band, guardX, guardY), .. tilt.EraseQuads];
            var reach = Services.Ocr.TiltedText.Enclosing(shape.SelectMany(polygon => polygon));
            var crop = ToPhysicalPatchBounds(reach.X / _dpiX, reach.Y / _dpiY, reach.Width / _dpiX, reach.Height / _dpiY);
            double patchLeft = crop.X / _dpiX, patchTop = crop.Y / _dpiY;
            patchBounds = crop;
            background = new Border
            {
                Width = crop.Width / _dpiX,
                Height = crop.Height / _dpiY,
                Background = (System.Windows.Media.Brush?)BuildNaturalBrush(repairedFrame, crop) ?? _scrimBrush,
                Clip = TiltedPlacement.Shape(shape, ToCanvas, patchLeft, patchTop),
            };
            Canvas.SetLeft(background, patchLeft);
            Canvas.SetTop(background, patchTop);
            Outline(background, patchLeft, patchTop);
        }
        else
        {
            background = new Border
            {
                Width = scrimWidth,
                Height = scrimHeight,
                Background = _scrimBrush,
                CornerRadius = new CornerRadius(BandCornerRadius),
                RenderTransform = TiltedPlacement.For(tilt, ToCanvas, scrimLeft, scrimTop),
            };
            Canvas.SetLeft(background, scrimLeft);
            Canvas.SetTop(background, scrimTop);
            patchBounds = ToPhysicalPatchBounds(scrimLeft, scrimTop, scrimWidth, scrimHeight);
            // Turned with the band, so the band's own outline is already the group's shape.
            ApplyBorder(background, line);
        }

        return (background, patchBounds, foreground, null);
    }

    /// <summary>
    /// A column's background painted the way the capture overlay paints a bubble: the repair,
    /// blurred, washed toward the sampled colour and faded out at the edges — or a flat card where
    /// the surface is flat enough that a plate would only be a blurred card.
    /// </summary>
    /// <remarks>
    /// <para>Vertical only, and only with the background on 自動. A repaired patch on a manga page is
    /// the page's own screentone and linework with the words taken out, and on black-and-white
    /// picture what the repair leaves behind still competes with the translation drawn over it; the
    /// capture overlay's plate is the answer already made for exactly that. Horizontal lines are
    /// subtitles and game text over moving picture, where the repaired patch is what reads as the
    /// scene, and they are left as they were.</para>
    ///
    /// <para>The decision between plate and card is the backdrop's own
    /// (<see cref="CaptureBubbleBackdrop.Plate"/> and <see cref="CaptureBubbleBackdrop.Card"/>), made
    /// on the same repair this window cuts its patches from, so there is one of each rather than a
    /// realtime copy. The plate is larger than the bubble by its feather on every side and the text
    /// keeps the bubble's geometry, so the ramp falls outside the translation, as it does there.</para>
    /// </remarks>
    private (Border Surface, System.Drawing.Rectangle Bounds, SolidColorBrush Text,
        Func<CaptureBubbleBackdrop, System.Windows.Media.Brush?> Replate)? Plated(
        TranslatedBlock line, CaptureBubbleBackdrop backdrop, System.Drawing.Bitmap frame,
        double glyphSize, System.Windows.Media.Color text,
        double left, double top, double width, double height)
    {
        if (width <= 0 || height <= 0) return null;
        var bubble = new Rect(left * _dpiX, top * _dpiY, width * _dpiX, height * _dpiY);
        double glyphPixels = glyphSize * _dpiX;
        double feather = CaptureBubbleBackdrop.Feather(glyphPixels);
        var area = new Rect(bubble.X - feather, bubble.Y - feather,
            bubble.Width + feather * 2, bubble.Height + feather * 2);
        var wash = SourceTextColorSampler.Sample(frame, line.Bounds)?.Background ?? _scrimBrush.Color;

        // Vertical text fills its grid, so the written part is the whole bubble — as the capture
        // overlay passes it.
        if (backdrop.Plate(area, wash, text, glyphPixels, bubble.Height) is { } plate)
        {
            var surface = new Border
            {
                Background = plate.Brush,
                Width = width + feather * 2 / _dpiX,
                Height = height + feather * 2 / _dpiY,
                ClipToBounds = true,
            };
            Canvas.SetLeft(surface, left - feather / _dpiX);
            Canvas.SetTop(surface, top - feather / _dpiY);
            var ink = plate.Text;
            return (surface, ToPhysicalPatchBounds(left - feather / _dpiX, top - feather / _dpiY,
                    width + feather * 2 / _dpiX, height + feather * 2 / _dpiY),
                Freeze(new SolidColorBrush(plate.Text)),
                next => next.Plate(area, wash, ink, glyphPixels, bubble.Height, fixedInk: true)?.Brush);
        }

        if (backdrop.Card(bubble, text) is { } card)
        {
            var surface = new Border
            {
                Background = Freeze(new SolidColorBrush(card.Background)),
                Width = width,
                Height = height,
                ClipToBounds = true,
            };
            Canvas.SetLeft(surface, left);
            Canvas.SetTop(surface, top);
            return (surface, ToPhysicalPatchBounds(left, top, width, height),
                Freeze(new SolidColorBrush(card.Text)),
                next => next.Card(bubble, card.Text, fixedInk: true) is { } again ? Freeze(new SolidColorBrush(again.Background)) : null);
        }

        return null;
    }

    /// <summary>A column's glyph cells over the background already built and placed for it.</summary>
    private LineVisual VerticalVisual(
        TranslatedBlock line, Border background, System.Drawing.Rectangle patchBounds,
        SolidColorBrush foreground, string glyphs, double cellSize,
        double gridLeft, double gridTop, double gridWidth, double gridHeight,
        Func<CaptureBubbleBackdrop, System.Windows.Media.Brush?>? replate, Transform? turn = null,
        VerticalTextGrid.Breaks breaks = VerticalTextGrid.Breaks.None)
    {
        // One element per glyph, positioned by hand. A TextBlock cannot set type downwards, and the
        // alternatives — a rotated horizontal line, or a font feature — either turn every character
        // on its side or are unavailable on the fallback faces this has to survive on.
        var cells = new Canvas { Width = gridWidth, Height = gridHeight };
        foreach (var (glyph, cellBounds) in
                 VerticalTextGrid.Cells(glyphs, new Rect(0, 0, gridWidth, gridHeight), cellSize, breaks))
        {
            var drawn = VerticalTextGrid.VerticalGlyphFor(glyph, _targetLanguage);
            var cell = new TextBlock
            {
                Text = drawn.Glyph.ToString(),
                FontFamily = drawn.Font ?? _textFont,
                FontSize = cellSize * VerticalGlyphFill,
                FontWeight = drawn.WeightOr(_textWeight),
                Foreground = foreground,
                TextAlignment = TextAlignment.Center,
            };

            // Brackets and dashes are drawn lying down in horizontal text and standing up in
            // vertical: the glyph is the same, the orientation is not.
            if (drawn.Rotates)
            {
                cell.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
                cell.RenderTransform = new RotateTransform(90);
            }

            VerticalTextGrid.PositionGlyph(cell, cellBounds);
            cells.Children.Add(GlyphOutline.Automatic(cell, _sampleTextColor));
        }

        var textLayer = new Border
        {
            Width = gridWidth,
            Height = gridHeight,
            ClipToBounds = true,
            Child = cells,
        };
        // A tilted group's grid is laid out level and turned with its background.
        if (turn is not null) textLayer.RenderTransform = turn;

        Canvas.SetLeft(textLayer, gridLeft);
        Canvas.SetTop(textLayer, gridTop);

        return new LineVisual(background, textLayer, patchBounds, replate);
    }

    /// <summary>
    /// How far, in physical pixels, a panel row's centre is from the nearest row above or below it:
    /// the other rows of its own block and every row of the other blocks on screen, since a menu
    /// is as often read as one block per item as one block for the lot. Only rows that share some
    /// of its width count — a column beside it is not in its way. Infinite with no such row.
    /// </summary>
    private double NearestRowPitch(Rect row, TranslatedBlock block, IEnumerable<Rect> rows)
    {
        var others = rows
            .Concat(_layoutLines.Where(line => !ReferenceEquals(line, block))
                .SelectMany(line => line.SourceLineBounds ?? [line.Bounds]));

        double centre = row.Y + row.Height / 2;
        double nearest = double.PositiveInfinity;
        foreach (var other in others)
        {
            if (other == row || other.Right <= row.Left || other.Left >= row.Right) continue;
            double pitch = Math.Abs(other.Y + other.Height / 2 - centre);
            // Two boxes on one line are the same row read twice, not a neighbour.
            if (pitch > 0.5) nearest = Math.Min(nearest, pitch);
        }
        return nearest;
    }

    /// <summary>
    /// How tall a line of translation set on this panel row may be, in this window's units: the
    /// row's own box, or a little past it where the box is no taller than its letters.
    /// </summary>
    /// <remarks>
    /// A CJK source arrives with each row's box already shrunk onto its glyphs, so a line of text
    /// that had to fit inside that box — line height and all — came out at 0.82 of the glyphs it
    /// replaced: 19 to 23px of translation over 27px of Japanese, Chinese or Korean, where the same
    /// rows read as a subtitle were set at 0.94. A Latin source never met the limit, its box being
    /// half again as tall as its letters.
    ///
    /// So the row is allowed what a subtitle line is — <see cref="MaxHeightOverSource"/> of the
    /// line it replaces — and the two modes set the same source at the same size. Never further
    /// than the next row's centre: the room being taken is the leading between the rows, and a
    /// menu set solid has none to give.
    /// </remarks>
    private double PanelRowRoom(Rect row, TranslatedBlock block, IEnumerable<Rect> rows, double fontGlyphHeight)
    {
        double height = row.Height / _dpiY;
        double grown = Math.Min(height, fontGlyphHeight * LineHeightRatio) * MaxHeightOverSource;
        return Math.Max(height, Math.Min(grown, NearestRowPitch(row, block, rows) / _dpiY));
    }

    private LineVisual? BuildPanelLine(
        TranslatedBlock line, double canvasWidth, double canvasHeight, System.Drawing.Bitmap? frame,
        double fontSize, Rect? scrim, System.Drawing.Bitmap? repairedFrame, Func<System.Drawing.Rectangle?> overhang,
        SourceAlignment? alignment = null, System.Drawing.Rectangle? spill = null,
        IReadOnlyList<System.Drawing.Rectangle>? ends = null, TranslatedBlock? owner = null)
    {
        var canvas = new Rect(0, 0, canvasWidth * _dpiX, canvasHeight * _dpiY);
        var cell = Rect.Intersect(line.Bounds, canvas);
        if (cell.IsEmpty || cell.Width <= 0 || cell.Height <= 0) return null;
        double left = cell.X / _dpiX, top = cell.Y / _dpiY;
        double width = cell.Width / _dpiX, height = cell.Height / _dpiY;

        // A row shorter than the size's own line: the box grows round the row's centre rather than
        // leaving the Viewbox below to shrink the text back down to fit it. 固定 gets here with
        // whatever size the reader picked, 自動 with one held to the room the row has — see
        // PanelRowRoom. The width was settled before the rows were kept — see BuildVisuals — so
        // only the height can be short.
        var typeface = new Typeface(_textFont, FontStyles.Normal, _textWeight, FontStretches.Normal);
        double needed = Measure(line.TranslatedText, typeface, fontSize, null).Height;
        if (needed > height)
        {
            top -= (needed - height) / 2;
            height = needed;
        }

        var foreground = SampleForeground(frame, line);
        Border? background = null;
        var patchBounds = default(System.Drawing.Rectangle);
        if (scrim is { } scrimBounds && Rect.Intersect(scrimBounds, canvas) is { IsEmpty: false } patch)
        {
            double patchLeft = patch.X / _dpiX, patchTop = patch.Y / _dpiY;
            double patchWidth = patch.Width / _dpiX, patchHeight = patch.Height / _dpiY;
            patchBounds = ToPhysicalPatchBounds(patchLeft, patchTop, patchWidth, patchHeight);
            var initial = patchBounds;
            var guarded = spill is { } reach ? System.Drawing.Rectangle.Union(patchBounds, reach) : patchBounds;
            if (spill is null && ends is { Count: > 0 })
                foreach (var dot in ends) guarded = System.Drawing.Rectangle.Union(guarded, dot);
            var naturalBrush = _naturalBackground ? BuildNaturalBrush(repairedFrame, guarded) : null;
            GeometryGroup? bandShape = null;
            if (naturalBrush is not null && !_border)
            {
                patchBounds = guarded;
                patchLeft = guarded.X / _dpiX;
                patchTop = guarded.Y / _dpiY;
                patchWidth = guarded.Width / _dpiX;
                patchHeight = guarded.Height / _dpiY;
            }
            if (naturalBrush is null)
            {
                // Grown with its bounds, for the reason BuildLine gives.
                (patchLeft, patchTop, patchWidth, patchHeight) = CoverOverhang(
                    overhang(), patchLeft, patchTop, patchWidth, patchHeight, canvasWidth, canvasHeight);
                if (owner is not null)
                    bandShape = CoverRow(frame, owner, patchLeft, patchWidth, ref patchTop, ref patchHeight, 0);
                patchBounds = ToPhysicalPatchBounds(patchLeft, patchTop, patchWidth, patchHeight);
            }
            background = bandShape is not null ? new RowBand(bandShape) : new Border();
            background.Width = patchWidth;
            background.Height = patchHeight;
            background.Background = (System.Windows.Media.Brush?)naturalBrush ?? _scrimBrush;
            // Retain one patch and one refresh, but do not reveal any
            // neighbouring repair next to an end dot or descender.
            if (naturalBrush is not null && spill is null && ends is { Count: > 0 } && initial != guarded)
            {
                RectangleGeometry Local(System.Drawing.Rectangle r) => new(new Rect(
                    (r.X - guarded.X) / _dpiX, (r.Y - guarded.Y) / _dpiY, r.Width / _dpiX, r.Height / _dpiY));
                var clip = new GeometryGroup { FillRule = FillRule.Nonzero };
                clip.Children.Add(Local(initial));
                foreach (var dot in ends) clip.Children.Add(Local(dot));
                clip.Freeze();
                background.Clip = clip;
            }
            ApplyBorder(background, line);
            Canvas.SetLeft(background, patchLeft);
            Canvas.SetTop(background, patchTop);
        }
        // A segment already owns a source row. Do not wrap it a second time, expand
        // into neighbouring columns, or truncate a long word that could not be split.
        var text = new Border
        {
            Width = width, Height = height, ClipToBounds = true,
            Child = new Viewbox
            {
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = alignment switch
                {
                    SourceAlignment.Center => System.Windows.HorizontalAlignment.Center,
                    _ => System.Windows.HorizontalAlignment.Left,
                },
                VerticalAlignment = VerticalAlignment.Center,
                // On the source row's own start, the left one, whichever way the row reads: each row
                // has a box of its own, as ragged at the right as the source's lines were, and only
                // their left edges line up — a menu read down its margin stays read down it. A row
                // whose source is centred (譯文對齊) keeps to that instead, its box placed round the
                // row's centre — see RealtimePanelLines.Split.
                Child = GlyphOutline.Automatic(new TextBlock
                {
                    Text = line.TranslatedText, FontFamily = _textFont, FontSize = fontSize,
                    FontWeight = _textWeight, Foreground = foreground,
                    TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.None,
                    FlowDirection = TextDirection.Of(line.TranslatedText, _targetLanguage),
                }, _sampleTextColor),
            },
        };
        Canvas.SetLeft(text, left);
        Canvas.SetTop(text, top);
        return new LineVisual(background, text, patchBounds);
    }

    // The lines whose source is covered: a line left out keeps its text on screen as it is, and
    // erasing it under a neighbour's feathered edge would take part of it away.
    private static IReadOnlyList<TranslatedBlock> Drawn(IReadOnlyList<TranslatedBlock> lines, IReadOnlySet<int> leftOut) =>
        leftOut.Count == 0 ? lines : [.. lines.Where((_, index) => !leftOut.Contains(index))];

    // Whether a drawn line hides one of a line's source rows, which are in physical pixels.
    private bool Covers(LineVisual visual, TranslatedBlock line)
    {
        foreach (var source in line.SourceLineBounds is { Count: > 0 } rows ? rows : [line.Bounds])
        {
            var row = new Rect(source.X / _dpiX, source.Y / _dpiY, source.Width / _dpiX, source.Height / _dpiY);
            if (HidesRow(OnCanvas(visual.Text), row)
                || visual.Background is { } background && HidesRow(OnCanvas(background), row))
                return true;
        }
        return false;

        // Where an element was put on its canvas, by the size it was given; one given none covers nothing.
        static Rect OnCanvas(FrameworkElement element)
        {
            double left = Canvas.GetLeft(element), top = Canvas.GetTop(element);
            double width = element.Width, height = element.Height;
            return double.IsFinite(left) && double.IsFinite(top) && double.IsFinite(width) && double.IsFinite(height)
                ? new Rect(left, top, width, height)
                : Rect.Empty;
        }
    }

    /// <summary>
    /// Whether something drawn over a row of source text leaves it unreadable: it reaches at least
    /// half the row's height into it, and at least as far across.
    /// </summary>
    /// <remarks>
    /// <para>Down, half: a row's box is taller than its letters — a Latin one by half again — and
    /// a box drawn over the row above or below that reaches into that margin, or over the edge of
    /// the letters, leaves them readable. Every hidden line a drawn box reached into at all, over
    /// the realtime corpus and the supplementary set in all three presets (239 of 2,743), was drawn
    /// left out: up to 0.46 of the row's height every one could still be read; from 0.59 the
    /// covered part took the figures with it; the few in between were covered across no more than
    /// a fifth of their width, and could be read too. Any reach at all, as
    /// this was before, drew a number whenever the box over the row above came out a few pixels
    /// taller, so in one column of figures some had a box and some did not, changing with the size
    /// the rows settled at.</para>
    ///
    /// <para>Across, the same length — a letter or so: a band set as a subtitle that reaches over a
    /// number on its own row takes all of it, while a box that ends a few pixels into the row's
    /// side margin took nothing that could not still be read.</para>
    /// </remarks>
    internal static bool HidesRow(Rect drawn, Rect row)
    {
        var both = Rect.Intersect(drawn, row);
        double reach = row.Height * CoveredRowFraction;
        return !both.IsEmpty && both.Height >= reach && both.Width >= reach;
    }

    // See HidesRow.
    private const double CoveredRowFraction = 0.5;

    private void UpdateNaturalRefreshTimer()
    {
        // A fixed band with sampled text only needs the first frame.
        bool hidden = _translationHidden || Root.IsLoaded && !Root.IsVisible;
        bool needed = _awaitingSourceFrame || _naturalBackground && Volatile.Read(ref _naturalPatches).Length > 0;
        if (_isLoaded && !hidden && needed) StartNaturalRefresh();
        else StopNaturalRefresh();
    }

    private void StartNaturalRefresh()
    {
        if (_naturalRefreshCts is not null) return;

        _naturalRefreshCts = new CancellationTokenSource();
        var token = _naturalRefreshCts.Token;
        bool recover = _awaitingSourceFrame;
        if (recover && _boxes.Count == 0) _sourceTimeout.Start();
        _ = Task.Run(() => RefreshNaturalBackgroundsAsync(recover, token), token);
    }

    private void StopNaturalRefresh()
    {
        _sourceTimeout.Stop();
        _naturalRefreshCts?.Cancel();
        _naturalRefreshCts?.Dispose();
        _naturalRefreshCts = null;
    }

    // A missing frame already selects the user's fixed text, band and opacity.
    // Keep the pending capture alive so a static page can still regain automatic ink.
    private void ShowFallback()
    {
        _sourceTimeout.Stop();
        DrawFrame([], null);
    }

    // Start promptly after an exclusion change. A static page may never send another SetLines,
    // so keep looking at low cost after the band appears, without laying it out again.
    private async Task RecoverSourceFrameAsync(CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        for (int i = 0; ; i++)
        {
            var delay = Stopwatch.GetElapsedTime(started) >= SourceGrace ? TimeSpan.FromSeconds(1)
                : i < 3 ? TimeSpan.FromMilliseconds(20) : RealtimeBackgroundCadence.TargetInterval;
            await Task.Delay(delay, token);
            token.ThrowIfCancellationRequested();
            int generation = Volatile.Read(ref _patchGeneration);
            using var frame = CaptureUnderlyingRegion();
            if (frame is null) continue;

            bool accepted = await Dispatcher.InvokeAsync(() =>
            {
                // The same worker can span several pages. Only use a crop taken for these
                // lines, and use it directly: a second grab can already be empty again.
                if (token.IsCancellationRequested || generation != _patchGeneration) return false;
                _sourceTimeout.Stop();
                _awaitingSourceFrame = false;
                DrawFrame([], frame);
                UpdateNaturalRefreshTimer();
                return true;
            }, DispatcherPriority.Loaded, token);
            if (accepted) return;
        }
    }

    /// <summary>
    /// Keeps the repaired backgrounds following the picture underneath, off the dispatcher.
    /// </summary>
    /// <remarks>
    /// The only step here that needs the interface thread is the last one, so it is the only step that
    /// goes back to it: the grab is a BitBlt, the repair is pixel arithmetic, and the brush is frozen
    /// before it leaves this thread. What used to be a DispatcherTimer doing all of it is why a
    /// session with three blocks made the shell feel heavy.
    ///
    /// A tick that finds the picture holding still stops after the fingerprint. That is the ordinary
    /// case for the content this mode suits best — a dialogue panel, a menu, a paused scene — and the
    /// patch on screen is still correct for it, so there is nothing to pay for.
    /// </remarks>
    private async Task RefreshNaturalBackgroundsAsync(bool recover, CancellationToken token)
    {
        try
        {
            if (recover)
            {
                await RecoverSourceFrameAsync(token);
                if (token.IsCancellationRequested) return;
            }

            var rest = RealtimeBackgroundCadence.TargetInterval;
            while (true)
            {
                await Task.Delay(rest, token);
                var started = Stopwatch.GetTimestamp();
                try
                {
                    var generation = Volatile.Read(ref _patchGeneration);
                    var patches = Volatile.Read(ref _naturalPatches);
                    var blocks = Drawn(_lines, Volatile.Read(ref _leftOut));
                    if (patches.Length == 0) continue;

                    using var frame = CaptureUnderlyingRegion();
                    if (frame is null) continue;

                    // Summarised over the patch rectangles rather than the whole block: a change in a
                    // corner of the region the band does not cover is not a reason to repaint it.
                    var print = FrameFingerprint.Capture(
                        frame, [.. patches.Select(patch => patch.PatchBounds)]);
                    if (print.StillLooksLike(Volatile.Read(ref _lastRefreshPrint))) continue;

                    using var repairedFrame = RepairNaturalFrame(frame, blocks, token);
                    if (repairedFrame is null) continue;
                    // A plate is blurred and faded, so it is only made again here, behind the
                    // fingerprint above: when the picture under it has changed, not every tick.
                    CaptureBubbleBackdrop? backdrop = null;
                    var repainted = new List<(NaturalPatchVisual Patch, System.Windows.Media.Brush Brush)>(patches.Length);
                    foreach (var patch in patches)
                    {
                        token.ThrowIfCancellationRequested();
                        System.Windows.Media.Brush? brush = patch.Replate is { } replate
                            ? (backdrop ??= CaptureBubbleBackdrop.FromRepaired(repairedFrame)) is { } plates
                                ? replate(plates) : null
                            : BuildNaturalBrush(repairedFrame, patch.PatchBounds);
                        if (brush is not null)
                            repainted.Add((patch, brush));
                    }

                    if (repainted.Count == 0) continue;

                    await Dispatcher.InvokeAsync(() =>
                    {
                        // A rebuild while this batch was being painted means these surfaces are no longer
                        // the ones on the canvas.
                        if (token.IsCancellationRequested || Volatile.Read(ref _patchGeneration) != generation ||
                            !ReferenceEquals(Volatile.Read(ref _naturalPatches), patches)) return;

                        foreach (var (patch, brush) in repainted)
                        {
                            patch.Surface.Background = brush;
                            patch.Ink?.Refresh(brush);
                        }
                        Volatile.Write(ref _lastRefreshPrint, print);
                    });
                }
                finally
                {
                    // Rest after completion, including skipped/failed captures; never queue timer ticks.
                    rest = RealtimeBackgroundCadence.RestAfter(Stopwatch.GetElapsedTime(started));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The window is closing or the arrangement changed; nothing to report.
        }
        catch (Exception ex)
        {
            // Nothing above is expected to throw, and this loop is nobody's awaited task — so an
            // exception here would end the refresh silently and leave the patches frozen on the last
            // picture they saw, which looks like the repair itself having failed.
            Log.Warn(ex, "Realtime block {Region} stopped refreshing its repaired background", RegionId);
        }
    }

    /// <summary>
    /// The picture the repair is built from: the block's rectangle, as the session's capture backend
    /// sees it — which is to say, without this window in it.
    /// </summary>
    /// <remarks>
    /// The block's rectangle and not this window's, which are different places under 對照顯示. The
    /// controller turns both 進階選項 readers of this off in that mode, and what still reaches here
    /// then is the band measuring its lines' edges, which belong to the source and are drawn round
    /// it at the copy's same place; reading the source rectangle is also what keeps a future caller
    /// from repairing the picture under the copy and pasting it over the block's own lines.
    ///
    /// This used to be a <c>CopyFromScreen</c> of the same rectangle, and it read whatever was on
    /// screen, this overlay included. What kept the overlay out of it was
    /// <c>WDA_EXCLUDEFROMCAPTURE</c> on this window, which fails on every Windows before 11 24H2 —
    /// so there the repair photographed the translation it had drawn a moment earlier and baked it
    /// into the "restored" background, on every poll, on top of itself (#99). Asking the backend
    /// instead makes that impossible rather than unlikely: the frame comes from a source that either
    /// never contained this window (a captured application window) or was composed without it (a
    /// monitor capture with the session's exclusion list), and there is no arrangement of Windows
    /// versions in which it contains our own subtitles.
    ///
    /// It also settles #98. The backend reads one frame back off the GPU and every caller crops out
    /// of that, so the region under a block is no longer captured once for recognition and again for
    /// the repair — the second grab is a copy out of a bitmap that already exists.
    ///
    /// Null is ordinary and means only "not this tick": the backend is between frames, the exclusion
    /// list has just changed and the frame composed under the old one was dropped, or this block does
    /// not lie over the captured window at all. Manual ink can use the boxes alone. Automatic
    /// ink waits briefly for the first isolated picture before falling back to a band.
    /// </remarks>
    private System.Drawing.Bitmap? CaptureUnderlyingRegion()
    {
        if (_sourceBounds.Width <= 0 || _sourceBounds.Height <= 0) return null;

        try
        {
            return _grabUnderlying(_sourceBounds);
        }
        catch (Exception ex)
        {
            // The backend is being torn down under a refresh tick — going back to edit mode disposes
            // it before these windows close. Nothing to repair this tick, and nothing to report four
            // times a second.
            Log.Debug(ex, "Realtime block {Region} could not read the picture under it", RegionId);
            return null;
        }
    }

    /// <summary>
    /// How far past its boxes the erase would follow <paramref name="line"/>'s ink, in the frame's
    /// pixels; null when it would follow none, when there is no frame to measure, or when the line is
    /// not one of the blocks this rebuild drew from.
    /// </summary>
    /// <remarks>
    /// A lookup into the one measurement this rebuild made of all its blocks, made the first time a
    /// band asks — so a rebuild that draws no band, which is every rebuild with 自然背景 on and a
    /// repair that worked, measures nothing.
    /// </remarks>
    private System.Drawing.Rectangle? OverhangOf(TranslatedBlock line) =>
        _overhangs?.Value.TryGetValue(line, out var reach) == true ? reach : null;

    private Dictionary<TranslatedBlock, System.Drawing.Rectangle> MeasureOverhangs(System.Drawing.Bitmap? frame)
    {
        var measured = new Dictionary<TranslatedBlock, System.Drawing.Rectangle>(ReferenceEqualityComparer.Instance);
        if (frame is null) return measured;
        try
        {
            var reach = RealtimeCpuBackground.Overhang(frame, _layoutLines);
            for (int index = 0; index < reach.Length; index++)
                if (reach[index] is { } overhang) measured[_layoutLines[index]] = overhang;
        }
        catch (Exception ex)
        {
            // A band sized from its boxes is what this window drew before it measured anything.
            Log.Warn(ex, "Realtime block {Region} could not measure its lines' edges", RegionId);
        }
        return measured;
    }

    /// <summary>
    /// A band grown to cover <paramref name="overhang"/>, kept inside the block; the band unchanged
    /// when there is none.
    /// </summary>
    /// <remarks>
    /// The band is sized from the boxes the lines were read in, and a box is drawn round the letters
    /// — the white of a line of dialogue, not the black edge round it, which lies a fifth of a glyph
    /// outside it on every side. So the band showed the edge as a dark rim round itself. The rim is
    /// what the erase follows past the box (see CpuTextMask.Overhang), and the band grows to exactly
    /// that, only round the lines that have one: a plain line's band is the one it always was. Only
    /// the background grows. The translation keeps its own box, so neither where it sits nor its size
    /// depends on how thick the source's edge was.
    /// </remarks>
    private (double Left, double Top, double Width, double Height) CoverOverhang(
        System.Drawing.Rectangle? overhang, double left, double top, double width, double height,
        double canvasWidth, double canvasHeight)
    {
        if (overhang is not { } reach) return (left, top, width, height);
        double right = Math.Min(canvasWidth, Math.Max(left + width, reach.Right / _dpiX));
        double bottom = Math.Min(canvasHeight, Math.Max(top + height, reach.Bottom / _dpiY));
        left = Math.Max(0, Math.Min(left, reach.Left / _dpiX));
        top = Math.Max(0, Math.Min(top, reach.Top / _dpiY));
        return (left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    // A compact band may end above the last stroke, even when the detector
    // found the entire word. Keep a single alpha layer and never grow the text.
    // Fill the union in one pass. Clipping a painted Border a second time
    // multiplies the opacity at fractional edges, most visibly at 125% DPI.
    private sealed class RowBand(GeometryGroup shape) : Border
    {
        internal GeometryGroup Shape { get; } = shape;
        protected override void OnRender(DrawingContext dc) => dc.DrawGeometry(Background, null, Shape);
    }

    private GeometryGroup? CoverRow(System.Drawing.Bitmap? frame, TranslatedBlock owner,
        double left, double width, ref double top, ref double height, double radius)
    {
        if (frame is null || _border || !HorizontalRow(owner) ||
            frame.Size != _sourceBounds.Size) return null;
        var old = new Rect(left * _dpiX, top * _dpiY, width * _dpiX, height * _dpiY);
        System.Drawing.Rectangle? extension;
        bool fullWidth;
        // Settling a font can shrink its layout rectangle. Measure coverage
        // against what the detector actually saw, including its neighbours.
        if (!ReferenceEquals(_layoutLines, _lines))
        {
            for (int i = 0; i < _layoutLines.Count; i++)
            {
                if (!ReferenceEquals(_layoutLines[i], owner)) continue;
                owner = _lines[i];
                break;
            }
        }
        try { extension = RealtimeRowEdges.Band(frame, old, owner, _lines, out fullWidth); }
        catch (Exception ex)
        {
            Log.Warn(ex, "Realtime block {Region} could not measure its row", RegionId);
            return null;
        }
        if (extension is not { } reach) return null;

        double y = Math.Min(old.Top, reach.Top);
        top = y / _dpiY;
        height = (Math.Max(old.Bottom, reach.Bottom) - y) / _dpiY;
        // The translated sentence may be much longer than its source. Only
        // the part actually above the source needs the extra strip.
        if (fullWidth) return null;
        var clip = new GeometryGroup { FillRule = FillRule.Nonzero };
        clip.Children.Add(new RectangleGeometry(new Rect(0, (old.Top - y) / _dpiY, width, old.Height / _dpiY),
            radius, radius));
        clip.Children.Add(new RectangleGeometry(new Rect((reach.Left - old.Left) / _dpiX, 0, reach.Width / _dpiX, height)));
        clip.Freeze();
        return clip;
    }

    private System.Drawing.Rectangle ToPhysicalPatchBounds(
        double left, double top, double width, double height)
    {
        int x1 = Math.Clamp((int)Math.Floor(left * _dpiX), 0, _sourceBounds.Width);
        int y1 = Math.Clamp((int)Math.Floor(top * _dpiY), 0, _sourceBounds.Height);
        int x2 = Math.Clamp((int)Math.Ceiling((left + width) * _dpiX), 0, _sourceBounds.Width);
        int y2 = Math.Clamp((int)Math.Ceiling((top + height) * _dpiY), 0, _sourceBounds.Height);
        return System.Drawing.Rectangle.FromLTRB(x1, y1, x2, y2);
    }

    private static System.Drawing.Bitmap? RepairNaturalFrame(
        System.Drawing.Bitmap? frame, IReadOnlyList<TranslatedBlock> blocks, CancellationToken token = default,
        RealtimeCpuBackground.RepairCoverage? coverage = null)
    {
        if (frame is null) return null;
        try { return RealtimeCpuBackground.Repair(frame, blocks, token, coverage); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Warn(ex, "Could not repair realtime CPU background");
            return null;
        }
    }

    /// <summary>Crops a shared CPU-repaired frame into a frozen overlay brush.</summary>
    private static ImageBrush? BuildNaturalBrush(
        System.Drawing.Bitmap? frame,
        System.Drawing.Rectangle patchBounds)
    {
        if (frame is null || patchBounds.Width <= 0 || patchBounds.Height <= 0) return null;

        var clipped = System.Drawing.Rectangle.Intersect(new(0, 0, frame.Width, frame.Height), patchBounds);
        if (clipped.Width <= 0 || clipped.Height <= 0) return null;
        using var patch = frame.Clone(clipped, System.Drawing.Imaging.PixelFormat.Format24bppRgb);

        var image = BitmapInterop.ToBitmapSource(patch);
        var brush = new ImageBrush(image)
        {
            Stretch = Stretch.Fill,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top,
            TileMode = TileMode.None,
        };
        brush.Freeze();
        return brush;
    }

    // Largest size at which the wrapped translation still fits the height it is allowed. For a
    // grouped block that is the height its source occupied, so its scrim does not push over
    // whatever sits below; for a single line forced to wrap it is the whole block, which is this
    // window, so anything taller is cut off by the window edge.
    //
    // Returning MinFontSize when nothing fits is deliberate. The floor is where text stops being
    // readable, and going under it to win back a few pixels trades one unreadable result for
    // another; a band that overflows a block drawn too tight is at least visibly that.
    private double FitWrapped(
        string text, Typeface typeface, double preferredFontSize, double width, double maxHeight)
    {
        for (double size = preferredFontSize; size >= MinFontSize; size -= 0.5)
            if (Measure(text, typeface, size, width).Height <= maxHeight)
                return size;

        return MinFontSize;
    }

    private static Rect GroupedCoverage(TranslatedBlock line)
    {
        // CJK-normalized boxes already carry compact coverage. Do not shrink them a second time.
        if (line.RenderGlyphHeight is not { } glyphHeight || !double.IsFinite(glyphHeight) || glyphHeight <= 0 ||
            line.SourceLineBounds is not { Count: > 1 } rows)
            return line.Bounds;

        double top = double.PositiveInfinity;
        double bottom = double.NegativeInfinity;
        foreach (var row in rows)
        {
            if (row.IsEmpty || row.Height <= 0 || !double.IsFinite(row.Y) || !double.IsFinite(row.Height))
                return line.Bounds;
            double height = Math.Min(row.Height, glyphHeight * LineHeightRatio);
            double center = row.Y + row.Height / 2;
            top = Math.Min(top, center - height / 2);
            bottom = Math.Max(bottom, center + height / 2);
        }
        return new Rect(line.Bounds.X, top, line.Bounds.Width, bottom - top);
    }

    private double GetGlyphHeight(TranslatedBlock line, double fallbackHeight)
    {
        // Latin sources carry the real glyph height separately: their detection box is much taller
        // than the text in it, and sizing the font from the box would render the translation far
        // larger than what it replaces.
        if (line.RenderGlyphHeight is { } glyphHeight && glyphHeight > 0)
            return glyphHeight / _dpiY;

        if (line.SourceLineBounds is not { Count: > 0 } lineBounds)
            return fallbackHeight;

        var heights = lineBounds.Select(bounds => bounds.Height / _dpiY).OrderBy(height => height).ToList();
        return heights[heights.Count / 2];
    }

    /// <summary>
    /// The glyph height the translation's font is sized from. The same as
    /// <see cref="GetGlyphHeight"/> except on a tilted Latin line, where that one is the height the
    /// slanted letters cover and this one is the height of the letters themselves — see
    /// <see cref="OcrTextBlock.FontGlyphHeight"/>.
    /// </summary>
    private double GetFontGlyphHeight(TranslatedBlock line, double fallbackHeight) =>
        line.FontGlyphHeight is { } glyphHeight && glyphHeight > 0
            ? glyphHeight / _dpiY
            : GetGlyphHeight(line, fallbackHeight);

    private Size Measure(string text, Typeface typeface, double fontSize, double? maxWidth)
    {
        // Wrapped text is measured by the TextBlock that draws it, since FormattedText breaks some
        // lines differently — see WrappedTextMeasure. One line has no breaks to disagree on.
        // In the direction it is drawn in, as everything else about it is.
        Size measured;
        var direction = TextDirection.Of(text, _targetLanguage);
        if (maxWidth is { } width)
        {
            measured = _wrappedMeasure.Measure(text, typeface, fontSize, width, flowDirection: direction);
        }
        else
        {
            var formatted = new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                direction,
                typeface,
                fontSize,
                Brushes.Black,
                _dpiY);
            measured = new Size(formatted.Width, formatted.Height);
        }

        // FormattedText reports the ink height, which for a single line of CJK sits noticeably
        // below the line box the TextBlock will actually lay out. Sizing the scrim from the ink
        // would clip descenders on the very first line.
        return new Size(measured.Width, Math.Max(measured.Height, fontSize * LineHeightRatio));

    }

    private static bool IsLatinToCjk(string sourceLanguage, string targetLanguage) =>
        Services.Ocr.OcrLanguageRouter.IsLatinScript(sourceLanguage) &&
        (targetLanguage.StartsWith("ZH", StringComparison.OrdinalIgnoreCase) ||
         targetLanguage.Equals("JA", StringComparison.OrdinalIgnoreCase) ||
         targetLanguage.Equals("KO", StringComparison.OrdinalIgnoreCase));

    // Sample the body first. A source outline can help identify it, but the
    // translated text's own contrast is decided on its final surface in Rebuild.
    private SolidColorBrush SampleForeground(System.Drawing.Bitmap? frame, TranslatedBlock line)
    {
        if (!_sampleTextColor || frame is null) return _textBrush;
        var colour = RealtimeNaturalBackground.SampleTextColor(
            frame, line.Tilt?.SampleArea ?? line.Bounds, _textBrush.Color,
            tilted: line.Tilt is not null);
        return Freeze(new SolidColorBrush(colour));
    }

    // A plate may improve neutral lettering. Keep a configured or coloured face
    // intact for the final contrast check instead of washing it towards grey.
    private bool UsePlateInk(Color colour) => _sampleTextColor && !OverlayInk.IsColoured(colour);

    private static SolidColorBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }
}
