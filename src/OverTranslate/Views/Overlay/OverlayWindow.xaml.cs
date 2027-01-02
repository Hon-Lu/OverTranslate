using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using OverTranslate.Controls;
using OverTranslate.Services;
using OverTranslate.Layout;

namespace OverTranslate.Views.Overlay;

public partial class OverlayWindow : Window
{
    // A plate may tune neutral type. Preserve a sampled colour and decide
    // whether it needs a rim only after the translation has been laid out.
    private static SolidColorBrush Ink(TranslatedBlock block, System.Windows.Media.Color onPlate) =>
        new(OverlayInk.IsColoured(block.TextColor) ? block.TextColor : onPlate);

    private const double OverlayPadding = 6;
    private const double BubbleExpand = 2;
    private const double BubbleMinWidth = 30;
    private const double BubbleHorizontalPadding = 6;
    private const double BubbleVerticalPadding = 6;
    private const double SingleLineAbsoluteMinFontSize = 9.5;
    private const double SingleLineReadableMinFontSize = 10.0;
    private const double SingleLineEmergencyMinFontSize = 7.0;
    private const double WrappedAbsoluteMinFontSize = 11.0;
    private const double GroupedEmergencyMinFontSize = 7.0;

    /// <summary>How much taller than its own lines a group off a tilted card may be set.</summary>
    private const double TiltedHeightAllowance = 1.15;

    private double _dpiX = 1.0;
    private double _dpiY = 1.0;
    private readonly WrappedTextMeasure _wrappedMeasure = new();

    // Pixel rect this window covers. Left/Top/Width/Height cannot stand in for it: they are DIP
    // scaled by one monitor's DPI, which on a mixed-DPI desktop is not the rect the OCR coordinates
    // (physical pixels) are measured in.
    private readonly System.Drawing.Rectangle _physBounds = ScreenGeometry.VirtualDesktopBounds();

    // Debug geometry, drawn only when the setting asks for it. The two layers nest, so they are
    // given different weights as well as different colours: the recogniser's lines are a thin solid
    // box, and the group that owns them a dashed one just outside. Alpha low enough that the
    // capture underneath still reads, which is the whole point of looking at it.
    private const byte DebugFillAlpha = 0x26;
    private static readonly System.Windows.Media.Color OcrLineBoxColor = System.Windows.Media.Color.FromRgb(0x4D, 0xA3, 0xFF);
    private static readonly System.Windows.Media.Color TextGroupBoxColor = System.Windows.Media.Color.FromRgb(0xFF, 0xB4, 0x54);
    // A group 過濾數字與縮寫 left out, in either kind of box: a mid grey, which reads over dark
    // captures and light ones, and over blue ones, where a paler blue did not.
    private static readonly System.Windows.Media.Color FilteredGroupBoxColor = System.Windows.Media.Color.FromRgb(0xB8, 0xBE, 0xC6);

    private bool _isLoaded;
    private bool _translationVisible;
    private List<TranslatedBlock> _currentBlocks;
    private IReadOnlyList<OcrTextBlock> _currentOcrBlocks;
    private double _currentSelectionScreenX;
    private double _currentSelectionScreenY;
    private double _currentSelectionScreenWidth;
    private double _currentSelectionScreenHeight;
    private string _currentSourceLanguage;
    private string _currentTargetLanguage;
    // The weight the translation is measured and drawn in; see TranslatedTextFont.WeightFor.
    private FontWeight TranslatedWeight => TranslatedTextFont.WeightFor(_currentTargetLanguage);
    private bool _currentVerticalText;

    /// <summary>
    /// The repaired capture each bubble is painted from, when there is one. Null leaves every
    /// bubble on the flat sampled colour, which is what this overlay drew before and what it still
    /// draws whenever the repair could not be built.
    /// </summary>
    private CaptureBubbleBackdrop? _backdrop;

    internal OverlayWindow(
        List<TranslatedBlock> blocks,
        IReadOnlyList<OcrTextBlock> ocrBlocks,
        double selectionScreenX,
        double selectionScreenY,
        double selectionScreenWidth,
        double selectionScreenHeight,
        string sourceLanguage,
        string targetLanguage,
        bool verticalText,
        CaptureBubbleBackdrop? backdrop = null)
    {
        InitializeComponent();
        _currentBlocks = blocks;
        _backdrop = backdrop;
        _translationVisible = blocks.Count > 0;
        _currentOcrBlocks = ocrBlocks;
        _currentSelectionScreenX = selectionScreenX;
        _currentSelectionScreenY = selectionScreenY;
        _currentSelectionScreenWidth = selectionScreenWidth;
        _currentSelectionScreenHeight = selectionScreenHeight;
        _currentSourceLanguage = sourceLanguage;
        _currentTargetLanguage = targetLanguage;
        _currentVerticalText = verticalText;
        SettingsService.Instance.OcrDebugChanged += OnOcrDebugChanged;
        Closed += (_, _) =>
        {
            SettingsService.Instance.OcrDebugChanged -= OnOcrDebugChanged;
            // Redrawing and restoring bubbles use the same repaired crop until this window ends.
            _backdrop = null;
            _currentBlocks = [];
            _currentOcrBlocks = [];
            _filteredSource = null;
        };

        // Provisional: OnSourceInitialized pins the window to _physBounds instead.
        Left   = SystemParameters.VirtualScreenLeft;
        Top    = SystemParameters.VirtualScreenTop;
        Width  = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        Loaded += (_, _) =>
        {
            var src = PresentationSource.FromVisual(this);
            if (src?.CompositionTarget != null)
            {
                _dpiX = src.CompositionTarget.TransformToDevice.M11;
                _dpiY = src.CompositionTarget.TransformToDevice.M22;
            }
            _isLoaded = true;
            ApplyAnnotationBounds();
            BuildOverlay(
                _currentBlocks,
                _currentSelectionScreenX,
                _currentSelectionScreenY,
                _currentSelectionScreenWidth,
                _currentSelectionScreenHeight);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Never takes activation, not even while 標記 has handed it the pointer. Topmost is a band,
        // and activating a window moves it to the front of that band — so a single click on the ink
        // surface used to lift this window over both toolbars. Wherever a toolbar overlaps the
        // selection (which is where it is put when there is no room outside it) that buried it: the
        // pointer found the ink surface instead of the buttons, and the only tool still reachable
        // was the one already in hand.
        //
        // Nothing here wants the focus anyway. Every key this feature answers to arrives through a
        // low-level hook precisely because none of these windows take it — see AnnotationShortcutHook.
        WindowStyles.ApplyClickThrough(this, noActivate: true);

        // WS_EX_NOACTIVATE stops this window being activated; it does not stop the click asking for
        // somebody to be activated. DefWindowProc forwards WM_MOUSEACTIVATE to the owner, so a press
        // on the ink surface activated ScreenCaptureWindow instead — and activating an owner raises
        // it together with everything it owns, in an order that is not the one it had. That is how a
        // window carrying NOACTIVATE still ended up in front of both toolbars after one stroke.
        //
        // MA_NOACTIVATE, not MA_NOACTIVATEANDEAT: the click still has to arrive as a stroke.
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(RefuseMouseActivate);

        // Before Loaded reads the DPI: pinning settles which monitor the window belongs to.
        ScreenGeometry.PinPhysicalBounds(this, _physBounds);
    }

    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;

    private static IntPtr RefuseMouseActivate(
        IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_MOUSEACTIVATE) return IntPtr.Zero;

        handled = true;
        return (IntPtr)MA_NOACTIVATE;
    }

    // Shows a centered status card and clears old bubbles so the indicator is unobstructed.
    public void ShowProcessing(double selPhysX, double selPhysY, double selPhysW, double selPhysH, string statusText)
    {
        _currentOcrBlocks = [];
        _translationVisible = false;
        UpdateDebugVisibility();
        BubbleBackgroundCanvas.Children.Clear();
        BubbleTextCanvas.Children.Clear();
        _pieceElements.Clear();
        _goingElements.Clear();
        DebugCanvas.Children.Clear();

        double winPhysLeft = _physBounds.Left;
        double winPhysTop  = _physBounds.Top;

        ProcessingText.Text = statusText;
        ProcessingBorder.Visibility = Visibility.Hidden;

        // This window spans every monitor and so renders at a single DPI; on a monitor at another
        // scale the card would come out the wrong physical size. Applied before Measure so the
        // desired size below is the transformed one the centring needs.
        double relScale = ScreenGeometry.ScaleAt(
            (int)(selPhysX + selPhysW / 2), (int)(selPhysY + selPhysH / 2)) / _dpiX;
        ProcessingBorder.LayoutTransform = relScale == 1.0
            ? Transform.Identity
            : new ScaleTransform(relScale, relScale);

        ProcessingBorder.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var desired = ProcessingBorder.DesiredSize;
        double cx = (selPhysX + selPhysW / 2 - winPhysLeft) / _dpiX - desired.Width  / 2;
        double cy = (selPhysY + selPhysH / 2 - winPhysTop)  / _dpiY - desired.Height / 2;
        Canvas.SetLeft(ProcessingBorder, cx);
        Canvas.SetTop(ProcessingBorder,  cy);
        ProcessingBorder.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Takes the reading of a capture, before any translation of it exists.
    /// </summary>
    /// <remarks>
    /// The debug boxes describe the source, not the answer, so they are shown from the moment the
    /// recogniser has finished — through the translating indicator, and on a capture whose
    /// translation failed or was never asked for.
    /// </remarks>
    public void ShowOcrDebug(
        IReadOnlyList<OcrTextBlock> ocrBlocks, double selScreenX, double selScreenY)
    {
        _currentOcrBlocks = ocrBlocks;
        _currentSelectionScreenX = selScreenX;
        _currentSelectionScreenY = selScreenY;
        if (_isLoaded)
            BuildDebugBoxes(selScreenX, selScreenY);
    }

    internal void UpdateBlocks(
        List<TranslatedBlock> blocks,
        IReadOnlyList<OcrTextBlock> ocrBlocks,
        double selScreenX,
        double selScreenY,
        double selScreenWidth,
        double selScreenHeight,
        string sourceLanguage,
        string targetLanguage,
        bool verticalText,
        CaptureBubbleBackdrop? backdrop = null)
    {
        _currentBlocks = blocks;
        _backdrop = backdrop;
        _currentOcrBlocks = ocrBlocks;
        _currentSelectionScreenX = selScreenX;
        _currentSelectionScreenY = selScreenY;
        _currentSelectionScreenWidth = selScreenWidth;
        _currentSelectionScreenHeight = selScreenHeight;
        _currentSourceLanguage = sourceLanguage;
        _currentTargetLanguage = targetLanguage;
        _currentVerticalText = verticalText;
        ProcessingBorder.Visibility = Visibility.Collapsed;
        SetTranslationLayersVisible(true);
        if (_isLoaded)
            BuildOverlay(
                _currentBlocks,
                _currentSelectionScreenX,
                _currentSelectionScreenY,
                _currentSelectionScreenWidth,
                _currentSelectionScreenHeight);
    }

    public void RestoreIdle(bool hasVisibleBlocks)
    {
        ProcessingBorder.Visibility = Visibility.Collapsed;
        if (hasVisibleBlocks && _isLoaded && BubbleBackgroundCanvas.Children.Count == 0 && _currentBlocks.Count > 0)
            BuildOverlay(
                _currentBlocks,
                _currentSelectionScreenX,
                _currentSelectionScreenY,
                _currentSelectionScreenWidth,
                _currentSelectionScreenHeight);
        SetTranslationLayersVisible(hasVisibleBlocks);
    }

    public void SetBubblesVisible(bool visible) => SetTranslationLayersVisible(visible);

    /// <summary>How long a bubble takes to go when 過濾數字與縮寫 is turned on over it.</summary>
    private static readonly TimeSpan PieceFadeOut = TimeSpan.FromMilliseconds(160);

    /// <summary>How long a bubble takes to come back when the switch is turned off.</summary>
    private static readonly TimeSpan PieceFadeIn = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// What each drawn piece put on the two bubble canvases, by its index in the blocks last drawn,
    /// so one piece can be faded on its own. A piece left out (<see cref="TranslatedBlock.Hidden"/>)
    /// has none, unless it was drawn anyway — see <see cref="BuildOverlay"/>.
    /// </summary>
    private readonly Dictionary<int, List<PieceElement>> _pieceElements = [];

    /// <summary>The elements of pieces fading out, still on their canvases until the fade ends.</summary>
    private readonly Dictionary<int, List<PieceElement>> _goingElements = [];

    /// <summary>One element a piece drew, and which of the two canvases it is on.</summary>
    private readonly record struct PieceElement(UIElement Element, bool Background);

    /// <summary>
    /// Takes the same bubbles again with other pieces <see cref="TranslatedBlock.Hidden"/> — 過濾數字
    /// 與縮寫 turned over a capture already on screen — and fades just the pieces that come or go.
    /// </summary>
    /// <remarks>
    /// <para>Opacity only, never a slide or a scale: a text element moved by a transform is drawn
    /// soft until it settles. Nothing else moves either: a hidden piece is still a neighbour to every
    /// bubble beside it (see <see cref="TranslatedBlock.Hidden"/>), so every other bubble is built
    /// again exactly where it was, in the same frame.</para>
    ///
    /// <para>A piece going keeps its old elements on the canvas, over the rest, until they have
    /// faded out. A piece coming starts from nothing, or from wherever it had faded to if the switch
    /// was turned straight back, and fades up. Without the system's animations, or while the
    /// original is on screen, they are simply there or not.</para>
    /// </remarks>
    internal void ApplyHidden(List<TranslatedBlock> blocks)
    {
        bool sameBubbles = blocks.Count == _currentBlocks.Count;
        _currentBlocks = blocks;
        if (!_isLoaded) return;

        bool animate = sameBubbles && SystemParameters.ClientAreaAnimation
            && BubbleBackgroundCanvas.Visibility == Visibility.Visible;
        var before = new Dictionary<int, List<PieceElement>>(_pieceElements);
        var going = new Dictionary<int, List<PieceElement>>(_goingElements);
        BuildOverlay(_currentBlocks, _currentSelectionScreenX, _currentSelectionScreenY,
            _currentSelectionScreenWidth, _currentSelectionScreenHeight);
        if (!animate) return;

        foreach (var (index, elements) in _pieceElements)
        {
            if (before.TryGetValue(index, out var shown) && shown.Count > 0 && shown[0].Element.Opacity >= 1) continue;
            double from = shown is { Count: > 0 } ? shown[0].Element.Opacity
                : going.TryGetValue(index, out var fading) && fading.Count > 0 ? fading[0].Element.Opacity
                : 0;
            foreach (var piece in elements)
            {
                piece.Element.Opacity = from;
                Fade(piece.Element, 1, PieceFadeIn);
            }
        }

        foreach (var (index, elements) in before.Concat(going))
        {
            if (_pieceElements.ContainsKey(index) || _goingElements.ContainsKey(index)) continue;
            _goingElements[index] = elements;
            foreach (var piece in elements)
            {
                (piece.Background ? BubbleBackgroundCanvas : BubbleTextCanvas).Children.Add(piece.Element);
                Fade(piece.Element, 0, PieceFadeOut, () =>
                {
                    if (!_goingElements.TryGetValue(index, out var still) || !ReferenceEquals(still, elements)) return;
                    _goingElements.Remove(index);
                    foreach (var gone in elements)
                        (gone.Background ? BubbleBackgroundCanvas : BubbleTextCanvas).Children.Remove(gone.Element);
                });
            }
        }
    }

    private static void Fade(UIElement element, double to, TimeSpan duration, Action? done = null)
    {
        // No From: it sets off from wherever the element is now, so a fade turned back halfway
        // reverses rather than jumping.
        var fade = new System.Windows.Media.Animation.DoubleAnimation(to, duration)
        {
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
            },
        };
        if (done is not null) fade.Completed += (_, _) => done();
        element.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// Notes which elements the piece at <paramref name="index"/> adds to the bubble canvases between
    /// now and the end of the returned scope. Appends, so a piece drawn by one pass and only counted
    /// by the other keeps what the first one drew.
    /// </summary>
    private PieceScope TrackPiece(int index) =>
        new(this, index, BubbleBackgroundCanvas.Children.Count, BubbleTextCanvas.Children.Count);

    private readonly struct PieceScope(OverlayWindow owner, int index, int backgrounds, int texts) : IDisposable
    {
        public void Dispose()
        {
            var added = new List<PieceElement>();
            for (var i = backgrounds; i < owner.BubbleBackgroundCanvas.Children.Count; i++)
                added.Add(new(owner.BubbleBackgroundCanvas.Children[i], Background: true));
            for (var i = texts; i < owner.BubbleTextCanvas.Children.Count; i++)
                added.Add(new(owner.BubbleTextCanvas.Children[i], Background: false));
            if (added.Count == 0) return;
            if (added.LastOrDefault(item => item.Background).Element is Border surface)
                OverlayInkPlan.Create(surface,
                    added.Where(item => !item.Background).Select(item => item.Element).OfType<FrameworkElement>());
            if (owner._pieceElements.TryGetValue(index, out var elements)) elements.AddRange(added);
            else owner._pieceElements[index] = added;
        }
    }

    internal bool HasTranslationLayer =>
        BubbleBackgroundCanvas.Children.Count > 0 || BubbleTextCanvas.Children.Count > 0;

    internal bool HasVisibleBubbles => BubbleBackgroundCanvas.Visibility == Visibility.Visible && HasTranslationLayer;

    internal void CommitScreenshotInk()
    {
        FinishText();
        _ink.Flush();
    }

    // Renders everything this window has laid over the capture — the translation bubbles and the
    // marks drawn on top of them — cropped to the given selection region (physical pixels), for the
    // "copy screenshot" feature. Returns null when there is nothing laid over it at all.
    //
    // The three layers are rendered one at a time rather than by rendering the window's content in
    // one go, so that what ends up in the picture is stated here rather than inferred from what
    // happens to be visible. The processing indicator is the reason it matters: it is a piece of
    // chrome saying work is in progress, it is emphatically not part of the capture, and it used to
    // be kept out only as a side effect of the bubble canvases being empty while it showed — which
    // stopped being true the moment a mark could exist before any translation had run.
    public System.Windows.Media.Imaging.BitmapSource? RenderOverlayForSelection(
        double selPhysLeft, double selPhysTop, int selPhysWidth, int selPhysHeight,
        bool? includeTranslation = null)
    {
        if (!_isLoaded) return null;
        bool drawBubbles = (includeTranslation ?? HasVisibleBubbles) && HasTranslationLayer;

        // Debug boxes are on-screen inspection aids, not exported content. Marks still count:
        // someone can draw before translation, or copy the original with their own annotations.
        bool hasMarks = AnnotationCanvas.Children.Count > 0 || HasInk;
        if (!drawBubbles && !hasMarks) return null;

        int fullW = Math.Max(1, _physBounds.Width);
        int fullH = Math.Max(1, _physBounds.Height);

        // Every canvas fills the window from its top-left corner, so each one renders into the same
        // bitmap at the same origin, and the calls compose in the order the layers are stacked.
        var full = new System.Windows.Media.Imaging.RenderTargetBitmap(
            fullW, fullH, 96 * _dpiX, 96 * _dpiY, System.Windows.Media.PixelFormats.Pbgra32);
        if (drawBubbles)
        {
            // The user may have switched to the original before pinning. Render the hidden
            // canvases synchronously without changing the toolbar state or exhibiting a frame.
            var visibility = BubbleBackgroundCanvas.Visibility;
            try
            {
                if (visibility != Visibility.Visible)
                {
                    BubbleBackgroundCanvas.Visibility = BubbleTextCanvas.Visibility = Visibility.Visible;
                    UpdateLayout();
                }
                full.Render(BubbleBackgroundCanvas);
                full.Render(BubbleTextCanvas);
            }
            finally
            {
                BubbleBackgroundCanvas.Visibility = BubbleTextCanvas.Visibility = visibility;
            }
        }

        // Drawn here rather than left to a canvas, because the finished marks are shown by the
        // capture window and are not in this window's tree at all — see InkLayer. Clipped to the box
        // for the same reason the layer is on screen: what the box does not let through was never
        // part of the picture.
        var marks = new System.Windows.Media.DrawingVisual();
        using (var dc = marks.RenderOpen())
        {
            dc.PushClip(new System.Windows.Media.RectangleGeometry(InkClip));
            if (InkSource is { } source) dc.DrawImage(source, InkBounds);
            dc.Pop();
        }
        full.Render(marks);

        full.Render(AnnotationCanvas);

        // The overlay window spans the whole virtual screen; the selection sits at this physical
        // offset within it.
        int cropX = Math.Clamp((int)Math.Round(selPhysLeft - _physBounds.Left), 0, fullW - 1);
        int cropY = Math.Clamp((int)Math.Round(selPhysTop  - _physBounds.Top),  0, fullH - 1);
        int cropW = Math.Clamp(selPhysWidth,  1, fullW - cropX);
        int cropH = Math.Clamp(selPhysHeight, 1, fullH - cropY);

        var cropped = new System.Windows.Media.Imaging.CroppedBitmap(
            full, new Int32Rect(cropX, cropY, cropW, cropH));
        cropped.Freeze();
        return cropped;
    }

    /// <summary>
    /// Draws the bubbles: every piece but the hidden ones — and a hidden one all the same where a
    /// bubble drawn beside it would cover it.
    /// </summary>
    /// <remarks>
    /// <para>A hidden piece is left as it is on screen, which is only worth anything while it can be
    /// seen. A bubble may still reach over it: grown to fit its translation, centred over a box the
    /// piece sits inside (a count on a button, a level inside a name plate), or held to its minimum
    /// width. Left out under such a bubble, the number would be under a translation with nothing of
    /// its own over it, and the reader would lose the very number hiding it was meant to leave on
    /// show — so it is drawn as it was before the switch existed, over what covers it when it comes
    /// after it, holding its own text. Covered means covered enough that it can no longer be read,
    /// by realtime translation's own measure: see RealtimeBlockWindow.HidesRow.</para>
    ///
    /// <para>MEASURED (2026-11-20) over 65 captures (screen-rpg-en, screen-web-en,
    /// screen-panel-en-ja; Microsoft, into Traditional Chinese): of 346 groups left out, a drawn
    /// bubble reached into 54 at all, over a quarter of their area 10 times, over half twice — a
    /// count badge inside a button, wholly under the button's translation. This draws 5 of them;
    /// of the rest none is covered over 40%, and each by less than half its row's height or width.</para>
    /// </remarks>
    private void BuildOverlay(
        List<TranslatedBlock> blocks,
        double selScreenX,
        double selScreenY,
        double selScreenWidth,
        double selScreenHeight)
    {
        DrawBubbles(blocks, selScreenX, selScreenY, selScreenWidth, selScreenHeight);
        if (!blocks.Any(block => block.Hidden)) return;

        var covered = Enumerable.Range(0, blocks.Count)
            .Where(index => blocks[index].Hidden && CoveredByDrawn(blocks[index], selScreenX, selScreenY))
            .ToHashSet();
        if (covered.Count == 0) return;

        DrawBubbles(
            [.. blocks.Select((block, index) => covered.Contains(index) ? block with { Hidden = false } : block)],
            selScreenX, selScreenY, selScreenWidth, selScreenHeight);
    }

    /// <summary>Whether a bubble already drawn leaves any row of <paramref name="block"/> unreadable.</summary>
    private bool CoveredByDrawn(TranslatedBlock block, double selScreenX, double selScreenY)
    {
        foreach (var source in block.SourceLineBounds is { Count: > 0 } rows ? rows : [block.Bounds])
        {
            var row = new Rect(
                (selScreenX + source.X - _physBounds.Left) / _dpiX,
                (selScreenY + source.Y - _physBounds.Top) / _dpiY,
                source.Width / _dpiX,
                source.Height / _dpiY);
            foreach (var piece in _pieceElements.Values.SelectMany(elements => elements))
                if (Covers(piece) is var at && !at.IsEmpty && Realtime.RealtimeBlockWindow.HidesRow(at, row))
                    return true;
        }
        return false;

        // A bubble's text box, or a flat card. Not a plate: it reaches past the bubble by its
        // feathered edge, which fades to nothing over whatever is beside it and hides none of it;
        // the bubble the plate is under is the text box, which is counted.
        static Rect Covers(PieceElement piece) =>
            piece.Element is FrameworkElement drawn
            && (!piece.Background || drawn is Border { Background: SolidColorBrush })
                ? OnCanvas(drawn)
                : Rect.Empty;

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

    private void DrawBubbles(
        List<TranslatedBlock> blocks,
        double selScreenX,
        double selScreenY,
        double selScreenWidth,
        double selScreenHeight)
    {
        BubbleBackgroundCanvas.Children.Clear();
        BubbleTextCanvas.Children.Clear();
        _pieceElements.Clear();
        _goingElements.Clear();
        BuildDebugBoxes(selScreenX, selScreenY);

        // Chosen per build, not once per window: re-translating into another target reuses this
        // window, and the bubbles are measured and drawn in whatever that target is set in.
        var translatedFont = TranslatedTextFont.For(_currentTargetLanguage);

        if (_currentVerticalText)
        {
            BuildVerticalOverlay(
                blocks,
                selScreenX,
                selScreenY,
                selScreenWidth,
                selScreenHeight);

            // A page of vertical writing is not made only of vertical writing. What the reading
            // stage marked as running across — a name plate, a caption box, a scene label — is set
            // across, by the ordinary path below, and falls through to it here. Both passes are
            // handed the whole list so each still sees the other's boxes when it asks what its
            // neighbours are; each draws only its own kind.
            //
            // So does a column whose target is not written downwards (#315): it is set across too,
            // in the column's place — see BuildAcrossInColumns.
            if (!blocks.Any(block => block.RunsAcross || block.LayoutIntent == OverlayLayoutIntent.AcrossInColumns))
                return;
        }

        // Window top-left in physical pixels
        double winPhysLeft = _physBounds.Left;
        double winPhysTop = _physBounds.Top;
        double canvasWidth = BubbleBackgroundCanvas.ActualWidth > 0 ? BubbleBackgroundCanvas.ActualWidth : Width;
        double canvasHeight = BubbleBackgroundCanvas.ActualHeight > 0 ? BubbleBackgroundCanvas.ActualHeight : Height;

        var balloons = new BalloonFlow();
        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            if (string.IsNullOrWhiteSpace(block.TranslatedText)) continue;
            // Left as it is on screen, but still counted as a neighbour — see TranslatedBlock.Hidden.
            if (block.Hidden) continue;
            // No place on the page to draw it — see DrawableBox. Skipped here, not taken out of the
            // list, so every other block keeps the index its piece is tracked by.
            if (!DrawableBox.Holds(block)) continue;
            using var piece = TrackPiece(index);
            // Before the tilt: a turned column group is still a column group, and what decides how
            // it is set across is its shape, not its angle.
            if (block.LayoutIntent == OverlayLayoutIntent.AcrossInColumns)
            {
                BuildAcrossInColumns(block, blocks, translatedFont, selScreenX, selScreenY, selScreenWidth, selScreenHeight, balloons);
                continue;
            }
            // Drawn as a column already; here only to be counted as a neighbour.
            if (_currentVerticalText && !block.RunsAcross) continue;

            if (block.Tilt is { } tilt)
            {
                BuildTiltedBubble(block, tilt, translatedFont, selScreenX, selScreenY);
                continue;
            }

            // Physical pixel position on screen
            double physX = selScreenX + block.Bounds.X;
            double physY = selScreenY + block.Bounds.Y;
            double physW = block.Bounds.Width;
            double physH = block.Bounds.Height;

            // Convert to WPF canvas coords (relative to overlay window)
            double canvasX = (physX - winPhysLeft) / _dpiX;
            double canvasY = (physY - winPhysTop) / _dpiY;
            double wpfW = physW / _dpiX;
            double wpfH = physH / _dpiY;
            double sourceFontReferenceHeight = GetSourceFontReferenceHeight(block, wpfH);
            double sourceFontSizingHeight = GetSourceFontSizingHeight(block, wpfH);

            // Expand coverage 2px beyond OCR bounds on every side to eliminate edge bleed
            double borderW = Math.Max(wpfW + BubbleExpand * 2, BubbleMinWidth);
            double borderH = wpfH + BubbleExpand * 2;

            var bg = block.BackgroundColor.A == 0
                ? Colors.White
                : block.BackgroundColor;

            System.Windows.Media.Color textColor;
            if (block.TextColor.A != 0)
                textColor = block.TextColor;
            else
            {
                double lum = (0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B) / 255.0;
                textColor = lum > 0.5 ? Colors.Black : Colors.White;
            }

            bool isSingleLineSource = IsSingleLineSource(block.OriginalText, sourceFontSizingHeight);
            bool isGroupedMultiLineSource = block.SourceLineBounds is { Count: > 1 };
            bool reflowGroup = block.LayoutIntent == OverlayLayoutIntent.GroupReflow;
            double minFontSize = SourceFontScale.MinFontSize(sourceFontSizingHeight);
            double fontSize = SourceFontScale.Calculate(sourceFontSizingHeight, IsLatinSourceToCjkTarget());
            var typeface = new Typeface(
                translatedFont,
                FontStyles.Normal, TranslatedWeight, FontStretches.Normal);
            double availableWidth = Math.Max(BubbleMinWidth, canvasWidth - OverlayPadding * 2);
            double targetBorderW = borderW;
            bool preferRightExpansion = false;
            bool wrap = false;
            double? maxWrapBorderHeight = null;

            var measured = MeasureText(block.TranslatedText, typeface, fontSize);
            double innerW = Math.Max(1, borderW - BubbleHorizontalPadding);
            if (isGroupedMultiLineSource)
            {
                wrap = true;
                var sourceLineCount = block.SourceLineBounds!.Count;
                var hasLowerBlock = HasLowerOverlappingBlock(block, blocks);
                var maxLineCount = hasLowerBlock ? sourceLineCount : sourceLineCount + 1;
                // A balloon does not grow. What is to the right of it is the drawing, not room the
                // text may have, so the group's own box is the whole budget and anything that does
                // not fit comes off the font size below.
                if (reflowGroup)
                {
                    targetBorderW = borderW;
                }
                else
                {
                    var rightAvailableW = GetRightExpansionWidth(
                        block,
                        blocks,
                        canvasX,
                        canvasY,
                        wpfH,
                        selScreenX,
                        selScreenWidth,
                        canvasWidth);
                    targetBorderW = Math.Min(
                        availableWidth,
                        Math.Max(borderW, Math.Min(measured.Width + BubbleHorizontalPadding, rightAvailableW)));
                }

                preferRightExpansion = targetBorderW > borderW;
                var maxBorderHeight = GetBottomAvailableHeight(
                    block,
                    blocks,
                    canvasX,
                    canvasY,
                    wpfW,
                    selScreenY,
                    selScreenHeight,
                    canvasHeight);
                maxWrapBorderHeight = maxBorderHeight;
                fontSize = FindLargestGroupedFontSize(
                    block.TranslatedText,
                    typeface,
                    fontSize,
                    SingleLineAbsoluteMinFontSize,
                    Math.Max(1, targetBorderW - BubbleHorizontalPadding),
                    maxLineCount,
                    maxBorderHeight);
            }
            else if (isSingleLineSource)
            {
                double rightAvailableW = GetRightExpansionWidth(
                    block,
                    blocks,
                    canvasX,
                    canvasY,
                    wpfH,
                    selScreenX,
                    selScreenWidth,
                    canvasWidth);
                var layout = SingleLineOverlayLayout.Calculate(new(
                    fontSize,
                    borderW,
                    measured.Width,
                    BubbleHorizontalPadding,
                    rightAvailableW,
                    availableWidth,
                    SingleLineReadableMinFontSize,
                    SingleLineAbsoluteMinFontSize));

                // Kept because the wrapped fallback below starts its search from here rather than
                // from what the single-line attempt narrowed the font to. Wrapping trades width for
                // height, so the size that was too wide for one line is often perfectly fine on two.
                var sourceMatchedFontSize = fontSize;

                fontSize = layout.FontSize;
                targetBorderW = layout.BorderWidth;
                preferRightExpansion = layout.PreferRightExpansion;

                var finalSingleLineMeasure = MeasureText(block.TranslatedText, typeface, fontSize);
                var singleLineInnerWidth = Math.Max(1, targetBorderW - BubbleHorizontalPadding);
                var stillOverflowsSingleLine = finalSingleLineMeasure.Width > singleLineInnerWidth;
                // Scaling the size by the width ratio treats text width as exactly proportional to
                // font size, and it is not — hinting and rounding leave the result a fraction over
                // often enough to matter. One pass therefore came back still overflowing by a pixel
                // or two, which was enough for CharacterEllipsis to take the line's last character
                // off a line that had every appearance of fitting. Converging instead keeps it, and
                // keeps it on one line, which the wrapped fallback below would not.
                var emergencyFloor = Math.Min(fontSize, SingleLineEmergencyMinFontSize);
                for (var attempt = 0; attempt < 3 && stillOverflowsSingleLine; attempt++)
                {
                    var fitted = Math.Max(
                        emergencyFloor, fontSize * singleLineInnerWidth / finalSingleLineMeasure.Width);
                    if (fitted >= fontSize) break;

                    fontSize = fitted;
                    finalSingleLineMeasure = MeasureText(block.TranslatedText, typeface, fontSize);
                    stillOverflowsSingleLine = finalSingleLineMeasure.Width > singleLineInnerWidth;
                }

                if (stillOverflowsSingleLine)
                {
                    // Not even the emergency size fits this on one line, so it wraps. That used to
                    // be conditional — nothing overlapping below, at most two lines, and the result
                    // had to fit the gap — and every case that failed a condition fell through to
                    // CharacterEllipsis, which threw the tail of the sentence away. A paragraph read
                    // as separate lines failed the first condition on all but its last line, so the
                    // commonest shape of text on a page was also the one that lost the most.
                    //
                    // Nothing here is worth losing text over. A bubble that grows too far is visible
                    // and the user can re-select; a trimmed one reads as a finished sentence that
                    // happens to say something else, and there is no sign anything went missing.
                    wrap = true;
                    var maxBorderHeight = GetBottomAvailableHeight(
                        block,
                        blocks,
                        canvasX,
                        canvasY,
                        wpfW,
                        selScreenY,
                        selScreenHeight,
                        canvasHeight);
                    maxWrapBorderHeight = maxBorderHeight;

                    // Largest size whose wrapped form still fits the gap. The line count is left
                    // unbounded because the gap is the real constraint: this bubble replaces one
                    // source line, so every extra line is height borrowed from what sits below.
                    fontSize = FindLargestGroupedFontSize(
                        block.TranslatedText,
                        typeface,
                        sourceMatchedFontSize,
                        SingleLineAbsoluteMinFontSize,
                        singleLineInnerWidth,
                        int.MaxValue,
                        maxBorderHeight);
                }
            }
            else
            {
                if (measured.Width > innerW)
                {
                    double scaledFont = fontSize * innerW / measured.Width;
                    if (scaledFont >= minFontSize)
                    {
                        fontSize = scaledFont;

                        // The same non-proportionality the single-line path above converges around,
                        // and this branch never re-measured at all: the size it settled on was taken
                        // on trust, and whatever it was over by came off the end of the line. Wrap
                        // only if converging cannot close the gap.
                        var fitted = MeasureText(block.TranslatedText, typeface, fontSize);
                        for (var attempt = 0; attempt < 3 && fitted.Width > innerW; attempt++)
                        {
                            var next = Math.Max(minFontSize, fontSize * innerW / fitted.Width);
                            if (next >= fontSize) break;

                            fontSize = next;
                            fitted = MeasureText(block.TranslatedText, typeface, fontSize);
                        }

                        if (fitted.Width > innerW) wrap = true;
                    }
                    else
                    {
                        fontSize = Math.Max(WrappedAbsoluteMinFontSize, minFontSize);
                        wrap = true;
                    }
                }
            }

            // A centred caption between two columns can spill into the neighbouring
            // translation. At high DPI even two lines may need a smaller size.
            if (_currentVerticalText && !wrap && !preferRightExpansion &&
                BalloonFlow.CrossesColumn(block, blocks, targetBorderW * _dpiX))
            {
                for (double size = fontSize; size >= SingleLineEmergencyMinFontSize; size -= 0.5)
                {
                    if (MeasureText(block.TranslatedText, typeface, size, innerW).Height + BubbleVerticalPadding > borderH)
                        continue;
                    fontSize = size;
                    targetBorderW = borderW;
                    wrap = true;
                    break;
                }
            }

            // A translation can arrive with a line break already in it: a local model that answered
            // over two lines, an engine echoing a break out of the source. NoWrap does not ignore
            // one — the TextBlock still breaks there — and the bubble was only ever built one line
            // tall, so everything after the break was outside it. That is what CharacterEllipsis
            // showed as a "…" at the end of the first line, and it is the shape of the report that
            // opened #73: not a word missing, the rest of the sentence missing.
            //
            // Wrapping is what makes the height below count every line the text really has.
            if (!wrap && HasLineBreak(block.TranslatedText)) wrap = true;

            double actualBorderH = Math.Max(borderH, fontSize + BubbleVerticalPadding);
            double writtenH = fontSize;
            if (wrap)
            {
                innerW = Math.Max(1, targetBorderW - BubbleHorizontalPadding);
                var wrapMeasured = MeasureText(block.TranslatedText, typeface, fontSize, innerW);
                writtenH = wrapMeasured.Height;
                actualBorderH = OverlayBubbleHeight.ForWrapped(
                    borderH,
                    actualBorderH,
                    wrapMeasured.Height + BubbleVerticalPadding,
                    maxWrapBorderHeight);
            }

            double expandedOffsetX = (targetBorderW - borderW) / 2;
            double left = preferRightExpansion
                ? Math.Clamp(canvasX - BubbleExpand, OverlayPadding, Math.Max(OverlayPadding, canvasWidth - targetBorderW - OverlayPadding))
                : Math.Clamp(canvasX - BubbleExpand - expandedOffsetX, OverlayPadding, Math.Max(OverlayPadding, canvasWidth - targetBorderW - OverlayPadding));
            double top = Math.Clamp(canvasY - BubbleExpand, OverlayPadding, Math.Max(OverlayPadding, canvasHeight - actualBorderH - OverlayPadding));

            Border backgroundBorder;
            System.Windows.Media.Color plateText;
            if (_backdrop?.RowPaper(block.Bounds) == true)
            {
                var band = new Rect(left * _dpiX + winPhysLeft - selScreenX, top * _dpiY + winPhysTop - selScreenY,
                    targetBorderW * _dpiX, actualBorderH * _dpiY);
                var area = _backdrop.RowArea(block.Bounds, band);
                var rows = BalloonSurface.Place(_backdrop, area, _dpiX, _dpiY,
                    selScreenX - winPhysLeft, selScreenY - winPhysTop, blocks);
                // A flat caption beside the balloon may also cover its rim.
                System.Windows.Controls.Panel.SetZIndex(rows, 1);
                rows.Reserve(band, block.Bounds, blocks);
                backgroundBorder = rows;
                plateText = CaptureBubbleBackdrop.PaperInk(textColor);
            }
            else
                (backgroundBorder, plateText) = BubbleBackground(
                    left, top, targetBorderW, actualBorderH, bg, textColor,
                    sourceFontReferenceHeight * _dpiY, writtenH * _dpiY, selScreenX, selScreenY);
            if (_backdrop is { } repaired)
            {
                var bubble = new Rect(left * _dpiX + winPhysLeft - selScreenX,
                    top * _dpiY + winPhysTop - selScreenY, targetBorderW * _dpiX, actualBorderH * _dpiY);
                if (repaired.RepairGuard(block.Bounds, bubble) is { } region && !blocks.Any(b => b.Hidden))
                    Underlay(repaired, region);
                else
                    foreach (var dot in repaired.TerminalDots(block.Bounds))
                        if (!bubble.Contains(new Rect(dot.X, dot.Y, dot.Width, dot.Height)))
                            Underlay(repaired, dot);
            }
            void Underlay(CaptureBubbleBackdrop source, System.Drawing.Rectangle rim)
            {
                var underlay = new Border
                {
                    Background = source.CropBrush(rim),
                    Width = rim.Width / _dpiX,
                    Height = rim.Height / _dpiY,
                };
                Canvas.SetLeft(underlay, (rim.X + selScreenX - winPhysLeft) / _dpiX);
                Canvas.SetTop(underlay, (rim.Y + selScreenY - winPhysTop) / _dpiY);
                System.Windows.Controls.Panel.SetZIndex(underlay, -1);
                BubbleBackgroundCanvas.Children.Add(underlay);
            }
            var textBrush = Ink(block, plateText);

            var textContainer = new Border
            {
                Padding = new Thickness(3, 2, 3, 2),
                Width = targetBorderW,
                Height = actualBorderH,
                ClipToBounds = true,
                Background = System.Windows.Media.Brushes.Transparent,
                Child = GlyphOutline.Automatic(new TextBlock
                {
                    Text = block.TranslatedText,
                    FontSize = fontSize,
                    FontWeight = TranslatedWeight,
                    Foreground = textBrush,
                    TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    // Never trimmed. Every path that cannot fit the text on one line now wraps, so
                    // reaching here without wrap means it already fits; leaving CharacterEllipsis on
                    // would only mean that a measurement being a pixel out costs the user a word.
                    TextTrimming = TextTrimming.None,
                    // Centred, for a re-set group as much as for anything else. It was top-aligned
                    // while this layout belonged to a mode the user had to go and choose: a comic
                    // was the special case, and a translation shorter than the speech it replaces
                    // reads better pinned to where the eye starts. That mode is now the default —
                    // most of what anyone frames is prose of some kind — so the balance changed with
                    // it: what sits in these boxes is ordinary text on an ordinary page far more
                    // often than it is a balloon, and ordinary text centred in its own box is what
                    // every other bubble on the overlay does.
                    //
                    // Deliberately unconditional. An alignment that depended on how much emptier the
                    // box is than the text would be a second layout heuristic, and the problem it
                    // would exist to solve — a stats page's body drifting down until it looks
                    // attached to the label beneath it — has not been seen since the modes were
                    // swapped. If it comes back, it gets designed then, on a case somebody has
                    // actually looked at.
                    VerticalAlignment = VerticalAlignment.Center,
                    FontFamily = translatedFont,
                    // Right to left for Persian: starts at the bubble's right edge — see TextDirection.
                    FlowDirection = TextDirection.Of(block.TranslatedText, _currentTargetLanguage),
                }, block.TextColor.A != 0)
            };

            Canvas.SetLeft(textContainer, left);
            Canvas.SetTop(textContainer, top);
            BubbleBackgroundCanvas.Children.Add(backgroundBorder);
            BubbleTextCanvas.Children.Add(textContainer);
        }
    }

    /// <summary>
    /// A group read off a tilted card: set level in the card's own frame and turned or sheared back
    /// onto it, on the same plate or card any other bubble gets, in the card's shape — see
    /// <see cref="Services.Ocr.TiltedText"/>.
    /// </summary>
    /// <remarks>
    /// <para>Nothing here grows the bubble. A level bubble may reach right into empty page and down
    /// over nothing, and both are measured from upright boxes; on a card, the room to the right is
    /// the end of the line and the room below is the next comment. So the translation is fitted to
    /// the box its own lines make, as a reflowed group is to its balloon.</para>
    ///
    /// <para>The plate is cut over the upright box round the bubble, and fades out beyond the
    /// bubble's outline rather than beyond that box; the flat card that stands in where a plate
    /// would only be a blurred card is the bubble itself, turned with the text.</para>
    /// </remarks>
    private void BuildTiltedBubble(
        TranslatedBlock block, Services.Ocr.TiltedText tilt, System.Windows.Media.FontFamily translatedFont,
        double selScreenX, double selScreenY)
    {
        System.Windows.Point ToCanvas(System.Windows.Point pixel) => new(
            (selScreenX + pixel.X - _physBounds.Left) / _dpiX,
            (selScreenY + pixel.Y - _physBounds.Top) / _dpiY);

        var level = _backdrop?.Tilted(tilt)?.Room ?? tilt.Box;
        double boxWidth = level.Width / _dpiX;
        double boxHeight = level.Height / _dpiY;
        if (boxWidth <= 0 || boxHeight <= 0) return;

        double sizingHeight = GetSourceFontSizingHeight(block, boxHeight);
        double referenceHeight = GetSourceFontReferenceHeight(block, boxHeight);
        var typeface = new Typeface(translatedFont, FontStyles.Normal, TranslatedWeight, FontStretches.Normal);
        double bubbleWidth = Math.Max(boxWidth + BubbleExpand * 2, BubbleMinWidth);
        double innerWidth = Math.Max(1, bubbleWidth - BubbleHorizontalPadding);
        double fontSize = FindLargestGroupedFontSize(
            block.TranslatedText,
            typeface,
            SourceFontScale.Calculate(sizingHeight, IsLatinSourceToCjkTarget()),
            SingleLineAbsoluteMinFontSize,
            innerWidth,
            int.MaxValue,
            // As tall as the comment's lines, with the leeway a realtime line gets over the line it
            // replaces: a translation that wraps one line more than its source would otherwise be
            // set at the size that keeps it to one.
            boxHeight * TiltedHeightAllowance + BubbleExpand * 2);
        double writtenHeight = MeasureText(block.TranslatedText, typeface, fontSize, innerWidth).Height;
        double bubbleHeight = Math.Max(boxHeight + BubbleExpand * 2, writtenHeight + BubbleVerticalPadding);

        // The bubble in the level frame, in captured pixels — centred on the box across the lines,
        // from just before the card's margin along them.
        var bubble = new Rect(
            level.X - BubbleExpand * _dpiX,
            level.Y + level.Height / 2 - bubbleHeight * _dpiY / 2,
            bubbleWidth * _dpiX,
            bubbleHeight * _dpiY);
        var corner = ToCanvas(bubble.TopLeft);
        var turn = TiltedPlacement.For(tilt, ToCanvas, corner.X, corner.Y);
        var outline = tilt.Corners(bubble);

        var background = block.BackgroundColor.A == 0 ? Colors.White : block.BackgroundColor;
        var textColor = block.TextColor.A != 0
            ? block.TextColor
            : (0.299 * background.R + 0.587 * background.G + 0.114 * background.B) / 255.0 > 0.5
                ? Colors.Black
                : Colors.White;

        Border? surface = null;
        if (_backdrop?.Tilted(tilt) is { } paper)
        {
            surface = paper.Surface(_backdrop, ToCanvas);
            textColor = CaptureBubbleBackdrop.PaperInk(textColor);
        }
        else if (_backdrop is { } backdrop)
        {
            double glyphPixels = referenceHeight * _dpiY;
            double feather = CaptureBubbleBackdrop.Feather(glyphPixels);
            var area = Services.Ocr.TiltedText.Enclosing(outline);
            area.Inflate(feather, feather);

            if (backdrop.Plate(area, background, textColor, glyphPixels, writtenHeight * _dpiY, [outline]) is { } plate)
            {
                var at = ToCanvas(area.TopLeft);
                surface = new Border
                {
                    Background = plate.Brush,
                    Width = area.Width / _dpiX,
                    Height = area.Height / _dpiY,
                    ClipToBounds = true,
                };
                Canvas.SetLeft(surface, at.X);
                Canvas.SetTop(surface, at.Y);
                textColor = plate.Text;
            }
            // Read from inside the card: the upright box round the bubble is partly the page.
            else if (backdrop.Card(tilt.SampleArea, textColor) is { } card)
            {
                background = card.Background;
                textColor = card.Text;
            }
        }

        if (surface is null)
        {
            surface = new Border
            {
                Background = new SolidColorBrush(background),
                Width = bubbleWidth,
                Height = bubbleHeight,
                RenderTransform = turn,
            };
            Canvas.SetLeft(surface, corner.X);
            Canvas.SetTop(surface, corner.Y);
        }

        var text = new Border
        {
            Padding = new Thickness(3, 2, 3, 2),
            Width = bubbleWidth,
            Height = bubbleHeight,
            ClipToBounds = true,
            Background = System.Windows.Media.Brushes.Transparent,
            RenderTransform = turn,
            Child = GlyphOutline.Automatic(new TextBlock
            {
                Text = block.TranslatedText,
                FontSize = fontSize,
                FontWeight = TranslatedWeight,
                Foreground = Ink(block, textColor),
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.None,
                // Against the card's margin, where its lines begin — the right one for a translation
                // read right to left, which mirrors Left (TextDirection).
                TextAlignment = TextAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                FontFamily = translatedFont,
                FlowDirection = TextDirection.Of(block.TranslatedText, _currentTargetLanguage),
            }, block.TextColor.A != 0),
        };
        Canvas.SetLeft(text, corner.X);
        Canvas.SetTop(text, corner.Y);
        BubbleBackgroundCanvas.Children.Add(surface);
        BubbleTextCanvas.Children.Add(text);
    }

    /// <summary>
    /// A column group whose target is not written downwards, set across in its place — see
    /// <see cref="AcrossInColumnsLayout"/> for how a translation is fitted to a narrow, tall box.
    /// </summary>
    /// <remarks>
    /// <para>The bubble covers both the source, which is what has to be hidden, and the text, which
    /// may be wider than a one-column balloon. The text is a box of its own over it rather than the
    /// bubble's child, positioned where the layout put it and never clipped: the layout's last
    /// resort is a text box taller than the room, and clipping it would cut the sentence short.</para>
    ///
    /// <para>A column group off a tilted card is set across in the card's own frame and turned onto
    /// it, as its columns would have been — see <see cref="BuildTiltedAcrossInColumns"/>.</para>
    /// </remarks>
    private void BuildAcrossInColumns(
        TranslatedBlock block, IReadOnlyList<TranslatedBlock> blocks, System.Windows.Media.FontFamily translatedFont,
        double selScreenX, double selScreenY, double selScreenWidth, double selScreenHeight, BalloonFlow balloons)
    {
        if (block.Tilt is { Column: true } tilt)
        {
            BuildTiltedAcrossInColumns(block, tilt, translatedFont, selScreenX, selScreenY);
            return;
        }

        double canvasX = (selScreenX + block.Bounds.X - _physBounds.Left) / _dpiX;
        double canvasY = (selScreenY + block.Bounds.Y - _physBounds.Top) / _dpiY;
        double wpfW = block.Bounds.Width / _dpiX;
        double wpfH = block.Bounds.Height / _dpiY;
        if (wpfW <= 0 || wpfH <= 0) return;

        // The cell the columns were written in. A column group's line bounds are its columns, so
        // without a pitch of its own the median of them is a column's length, not a glyph's.
        double glyph = Math.Min(GetSourceFontReferenceHeight(block, wpfW), wpfW);

        // In the selection's pixels, then in this window's units, less the bubble's own padding on
        // each side so the bubble round the text stays inside what the room allows.
        var limit = new Rect(0, 0, selScreenWidth, selScreenHeight);
        limit.Intersect(new Rect(
            _physBounds.Left - selScreenX + OverlayPadding * _dpiX,
            _physBounds.Top - selScreenY + OverlayPadding * _dpiY,
            Math.Max(0, _physBounds.Width - OverlayPadding * 2 * _dpiX),
            Math.Max(0, _physBounds.Height - OverlayPadding * 2 * _dpiY)));
        double padX = BubbleHorizontalPadding / 2;
        double padY = BubbleVerticalPadding / 2;
        var typeface = new Typeface(translatedFont, FontStyles.Normal, TranslatedWeight, FontStretches.Normal);
        string text = block.TranslatedText.Trim();
        AcrossInColumnsFit MeasureGroup(TranslatedBlock group)
        {
            double w = group.Bounds.Width / _dpiX;
            double pitch = Math.Min(GetSourceFontReferenceHeight(group, w), w);
            var neighbours = blocks
                .Where(other => !ReferenceEquals(other, group) && !string.IsNullOrWhiteSpace(other.TranslatedText))
                .Select(other => other.Bounds);
            var room = limit.IsEmpty
                ? AcrossInColumnsRoom.None
                : AcrossInColumnsRoom.Within(group.Bounds, neighbours, limit);
            room = new(
                Math.Max(0, room.Left / _dpiX - padX),
                Math.Max(0, room.Right / _dpiX - padX),
                Math.Max(0, room.Below / _dpiY - padY));
            return AcrossInColumnsLayout.Fit(
                group.TranslatedText.Trim(), w, group.Bounds.Height / _dpiY,
                preferredFontSize: pitch * 0.92,
                readableFontSize: SingleLineAbsoluteMinFontSize,
                emergencyFontSize: GroupedEmergencyMinFontSize,
                room,
                (part, size, width) => MeasureText(part, typeface, size, width));
        }
        var fit = balloons.Place(block, blocks, _backdrop, typeface, _dpiX, _dpiY,
            GroupedEmergencyMinFontSize, limit, _currentTargetLanguage, MeasureGroup);

        double textLeft = canvasX + fit.Left;
        double textTop = canvasY + fit.Top;
        double left = Math.Min(canvasX - BubbleExpand, textLeft - padX);
        double top = Math.Min(canvasY - BubbleExpand, textTop - padY);
        double right = Math.Max(canvasX + wpfW + BubbleExpand, textLeft + fit.Width + padX);
        double bottom = Math.Max(canvasY + wpfH + BubbleExpand, textTop + fit.Height + padY);

        var background = block.BackgroundColor.A == 0 ? Colors.White : block.BackgroundColor;
        var textColor = block.TextColor.A != 0
            ? block.TextColor
            : (0.299 * background.R + 0.587 * background.G + 0.114 * background.B) / 255.0 > 0.5
                ? Colors.Black
                : Colors.White;
        Border backgroundBorder;
        System.Windows.Media.Color plateText;
        if (_backdrop?.HasPaper(block.Bounds) == true)
        {
            var writtenArea = new Rect(block.Bounds.X + fit.Left * _dpiX, block.Bounds.Y + fit.Top * _dpiY,
                fit.Width * _dpiX, fit.Height * _dpiY);
            var area = _backdrop.PaperArea(block.Bounds, writtenArea);
            backgroundBorder = BalloonSurface.Place(_backdrop, area, _dpiX, _dpiY,
                selScreenX - _physBounds.Left, selScreenY - _physBounds.Top, blocks);
            plateText = CaptureBubbleBackdrop.PaperInk(textColor);
        }
        else
            (backgroundBorder, plateText) = BubbleBackground(
                left, top, right - left, bottom - top, background, textColor,
                glyph * _dpiY, fit.Height * _dpiY, selScreenX, selScreenY);
        BubbleBackgroundCanvas.Children.Add(backgroundBorder);

        var written = new TextBlock
        {
            Text = text,
            Width = fit.Width,
            FontSize = fit.FontSize,
            FontWeight = TranslatedWeight,
            FontFamily = translatedFont,
            Foreground = Ink(block, plateText),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None,
            // Every line centred: this is a balloon, lettered the way a balloon is, not a paragraph.
            TextAlignment = TextAlignment.Center,
            FlowDirection = TextDirection.Of(text, _currentTargetLanguage),
        };
        Canvas.SetLeft(written, textLeft);
        Canvas.SetTop(written, textTop);
        BubbleTextCanvas.Children.Add(GlyphOutline.Automatic(written, block.TextColor.A != 0));
    }

    /// <summary>
    /// A tilted column group whose target is not written downwards: set across in the group's level
    /// box and turned back onto the card with its bubble, as <see cref="BuildTiltedColumn"/> turns
    /// the columns.
    /// </summary>
    /// <remarks>
    /// No room past the group's own box: the size gives way instead. Past the group on a turned card
    /// is the card's margin, then the page or the next card, and an upright box round it is a poor
    /// guide to either. A character's width a side was tried first; in the live overlay it carried
    /// the plate onto the dark corridor beside a white narration card in vertical-image-ja4, where
    /// the backdrop then turned down the plate and painted a dark card instead.
    /// </remarks>
    private void BuildTiltedAcrossInColumns(
        TranslatedBlock block, Services.Ocr.TiltedText tilt, System.Windows.Media.FontFamily translatedFont,
        double selScreenX, double selScreenY)
    {
        var level = _backdrop?.Tilted(tilt)?.Room ?? tilt.Box;
        double wpfW = level.Width / _dpiX;
        double wpfH = level.Height / _dpiY;
        if (wpfW <= 0 || wpfH <= 0) return;

        double glyph = Math.Min(GetSourceFontReferenceHeight(block, wpfW), wpfW);
        var typeface = new Typeface(translatedFont, FontStyles.Normal, TranslatedWeight, FontStretches.Normal);
        string text = block.TranslatedText.Trim();
        var fit = AcrossInColumnsLayout.Fit(
            text, wpfW, wpfH,
            preferredFontSize: glyph * 0.92,
            readableFontSize: SingleLineAbsoluteMinFontSize,
            emergencyFontSize: GroupedEmergencyMinFontSize,
            AcrossInColumnsRoom.None,
            (part, size, width) => MeasureText(part, typeface, size, width));

        // The bubble in the level frame, in this window's units from the level box's corner: the
        // source grown by the bubble's margin, and the text grown by its padding.
        double padX = BubbleHorizontalPadding / 2;
        double padY = BubbleVerticalPadding / 2;
        double left = Math.Min(-BubbleExpand, fit.Left - padX);
        double top = Math.Min(-BubbleExpand, fit.Top - padY);
        double borderW = Math.Max(wpfW + BubbleExpand, fit.Left + fit.Width + padX) - left;
        double borderH = Math.Max(wpfH + BubbleExpand, fit.Top + fit.Height + padY) - top;
        var bubble = new Rect(level.X + left * _dpiX, level.Y + top * _dpiY, borderW * _dpiX, borderH * _dpiY);
        var (corner, turn, textColor) = TiltedColumnSurface(
            block, tilt, bubble, borderW, borderH, glyph, selScreenX, selScreenY);

        var written = new TextBlock
        {
            Text = text,
            Width = fit.Width,
            FontSize = fit.FontSize,
            FontWeight = TranslatedWeight,
            FontFamily = translatedFont,
            Foreground = Ink(block, textColor),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None,
            TextAlignment = TextAlignment.Center,
            FlowDirection = TextDirection.Of(text, _currentTargetLanguage),
        };
        Canvas.SetLeft(written, fit.Left - left);
        Canvas.SetTop(written, fit.Top - top);
        // Laid out level in the bubble and turned with it; not clipped, as the upright one is not.
        var layer = new Canvas { Width = borderW, Height = borderH, RenderTransform = turn };
        layer.Children.Add(GlyphOutline.Automatic(written, block.TextColor.A != 0));
        Canvas.SetLeft(layer, corner.X);
        Canvas.SetTop(layer, corner.Y);
        BubbleTextCanvas.Children.Add(layer);
    }

    private void BuildVerticalOverlay(
        IReadOnlyList<TranslatedBlock> blocks,
        double selScreenX,
        double selScreenY,
        double selScreenWidth,
        double selScreenHeight)
    {
        double winPhysLeft = _physBounds.Left;
        double winPhysTop = _physBounds.Top;
        double canvasWidth = BubbleBackgroundCanvas.ActualWidth > 0
            ? BubbleBackgroundCanvas.ActualWidth
            : Width;
        double canvasHeight = BubbleBackgroundCanvas.ActualHeight > 0
            ? BubbleBackgroundCanvas.ActualHeight
            : Height;
        double selectionLeft = (selScreenX - winPhysLeft) / _dpiX;
        double selectionTop = (selScreenY - winPhysTop) / _dpiY;
        double selectionRight = selectionLeft + selScreenWidth / _dpiX;
        double selectionBottom = selectionTop + selScreenHeight / _dpiY;
        // Set in the target's family like the horizontal bubbles. Those fonts draw 。、， where
        // horizontal text wants them, so those cells may draw another character or family — see
        // VerticalTextGrid.VerticalGlyphFor.
        var translatedFont = TranslatedTextFont.For(_currentTargetLanguage);

        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            if (string.IsNullOrWhiteSpace(block.TranslatedText))
                continue;
            if (block.Hidden) continue;
            if (!DrawableBox.Holds(block)) continue;
            using var piece = TrackPiece(index);
            // Horizontal writing on a vertical page, or a target not written downwards: the
            // ordinary path sets it across.
            if (block.RunsAcross || block.LayoutIntent == OverlayLayoutIntent.AcrossInColumns)
                continue;

            if (block.Tilt is { Column: true } tilt)
            {
                BuildTiltedColumn(block, tilt, translatedFont, selScreenX, selScreenY);
                continue;
            }

            double canvasX = (selScreenX + block.Bounds.X - winPhysLeft) / _dpiX;
            double canvasY = (selScreenY + block.Bounds.Y - winPhysTop) / _dpiY;
            double wpfW = block.Bounds.Width / _dpiX;
            double wpfH = block.Bounds.Height / _dpiY;
            double borderW = Math.Max(wpfW + BubbleExpand * 2, BubbleMinWidth);
            double borderH = wpfH + BubbleExpand * 2;

            // A column narrow enough for the minimum width to bite is widened on both sides, not
            // just to the right. The grid is centred across the bubble, so a bubble that is not
            // itself centred on the source column puts the whole translation beside the writing it
            // replaces — and a single comic column is exactly the case that trips the minimum.
            double widthPadding = (borderW - (wpfW + BubbleExpand * 2)) / 2;
            double sourceGlyphSize = GetSourceFontReferenceHeight(block, wpfH);
            string text = new(block.TranslatedText.Where(c => !char.IsWhiteSpace(c)).ToArray());

            // Fitted on the source's own footprint rather than on the bubble's. Those two extra
            // pixels a side are there to stop the edge of the source bleeding out from under the
            // bubble; letting them buy a row of type as well is what had this overlay and the live
            // one answering the same sentence with a different number of columns.
            //
            // A hanging comma or full stop takes a row under the columns, and is allowed it only as
            // far as the bubble can grow without the clamp below lifting it off the source.
            double bubbleTop = Math.Max(canvasY - BubbleExpand, Math.Max(OverlayPadding, selectionTop));
            double hangingReach =
                Math.Min(canvasHeight - OverlayPadding, selectionBottom) - bubbleTop - BubbleExpand * 2;
            var grid = FitVerticalGrid(wpfW, wpfH, sourceGlyphSize, text, hangingReach);
            double cellSize = grid.CellSize;
            double gridHeight = grid.Height;
            borderH = gridHeight + BubbleExpand * 2;

            double maxLeft = Math.Min(
                canvasWidth - borderW - OverlayPadding,
                selectionRight - borderW);
            double maxTop = Math.Min(
                canvasHeight - borderH - OverlayPadding,
                selectionBottom - borderH);
            double left = Math.Clamp(
                canvasX - BubbleExpand - widthPadding,
                Math.Max(OverlayPadding, selectionLeft),
                Math.Max(Math.Max(OverlayPadding, selectionLeft), maxLeft));
            double top = Math.Clamp(
                canvasY - BubbleExpand,
                Math.Max(OverlayPadding, selectionTop),
                Math.Max(Math.Max(OverlayPadding, selectionTop), maxTop));

            var background = block.BackgroundColor.A == 0 ? Colors.White : block.BackgroundColor;
            System.Windows.Media.Color textColor;
            if (block.TextColor.A != 0)
            {
                textColor = block.TextColor;
            }
            else
            {
                double luminance =
                    (0.299 * background.R + 0.587 * background.G + 0.114 * background.B) / 255.0;
                textColor = luminance > 0.5 ? Colors.Black : Colors.White;
            }
            // Vertical text fills its grid, so the written part is the whole bubble.
            // The grid sits on the source inside the bubble, so the coverage the bubble adds is
            // spent on covering and not on where the type goes. Centred across, top-aligned down:
            // see VerticalTextGrid.Cells for why those are two different answers.
            var gridBounds = new Rect(
                left + BubbleExpand + widthPadding, top + BubbleExpand, wpfW, gridHeight);
            System.Windows.Media.Brush foreground;
            if (_backdrop?.HasPaper(block.Bounds) == true)
            {
                var occupied = VerticalCells(text, gridBounds, cellSize, grid.Breaks)
                    .Select(cell => cell.Cell).Aggregate(Rect.Empty, Rect.Union);
                var written = occupied.IsEmpty ? Rect.Empty :
                    new Rect(occupied.X * _dpiX + winPhysLeft - selScreenX,
                        occupied.Y * _dpiY + winPhysTop - selScreenY, occupied.Width * _dpiX, occupied.Height * _dpiY);
                var (area, dx, dy) = _backdrop.PlaceColumn(block.Bounds, written, cellSize * _dpiY);
                var surface = BalloonSurface.Place(_backdrop, area, _dpiX, _dpiY,
                    selScreenX - winPhysLeft, selScreenY - winPhysTop, blocks);
                BubbleBackgroundCanvas.Children.Add(surface);
                gridBounds.Offset(dx / _dpiX, dy / _dpiY);
                foreground = Ink(block, CaptureBubbleBackdrop.PaperInk(textColor));
            }
            else
            {
                var (backgroundBorder, plateText) = BubbleBackground(
                    left, top, borderW, borderH, background, textColor,
                    sourceGlyphSize * _dpiY, borderH * _dpiY, selScreenX, selScreenY);
                BubbleBackgroundCanvas.Children.Add(backgroundBorder);
                foreground = Ink(block, plateText);
            }
            double fontSize = cellSize * 0.92;
            foreach (var (glyph, cellBounds) in VerticalCells(text, gridBounds, cellSize, grid.Breaks))
            {
                var drawn = VerticalTextGrid.VerticalGlyphFor(glyph, _currentTargetLanguage);
                var cell = new TextBlock
                {
                    Text = drawn.Glyph.ToString(),
                    FontSize = fontSize,
                    FontWeight = drawn.WeightOr(TranslatedWeight),
                    Foreground = foreground,
                    TextAlignment = TextAlignment.Center,
                    FontFamily = drawn.Font ?? translatedFont,
                };
                if (drawn.Rotates)
                {
                    cell.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
                    cell.RenderTransform = new RotateTransform(90);
                }

                PositionVerticalGlyph(cell, cellBounds);
                BubbleTextCanvas.Children.Add(GlyphOutline.Automatic(cell, block.TextColor.A != 0));
            }
        }
    }

    /// <summary>
    /// A column group off a tilted card or strip: set in the group's level box as an upright group
    /// is in its own, on the same plate or card, and turned back onto the page — see
    /// <see cref="Services.Ocr.TiltedText"/> and <see cref="Services.Ocr.TiltedColumns"/>.
    /// </summary>
    /// <remarks>
    /// <para>Sized on the level box rather than the upright one, which is wider by the group's
    /// length times the sine of its turn.</para>
    ///
    /// <para>The plate is cut over the upright box round the bubble and fades out beyond the
    /// bubble's outline, as a tilted line's does (<see cref="BuildTiltedBubble"/>). Not held inside
    /// the selection: the box is already on the source, and clamping a turned shape by its upright
    /// corners would pull it off the writing it covers.</para>
    /// </remarks>
    private void BuildTiltedColumn(
        TranslatedBlock block, Services.Ocr.TiltedText tilt, System.Windows.Media.FontFamily translatedFont,
        double selScreenX, double selScreenY)
    {
        var level = _backdrop?.Tilted(tilt)?.Room ?? tilt.Box;
        double wpfW = level.Width / _dpiX;
        double wpfH = level.Height / _dpiY;
        if (wpfW <= 0 || wpfH <= 0) return;

        string text = new(block.TranslatedText.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (text.Length == 0) return;

        // The upright group's arithmetic, on the level box — see BuildVerticalOverlay.
        double borderW = Math.Max(wpfW + BubbleExpand * 2, BubbleMinWidth);
        double widthPadding = (borderW - (wpfW + BubbleExpand * 2)) / 2;
        double sourceGlyphSize = GetSourceFontReferenceHeight(block, wpfH);
        // Without a reach nothing hangs, and the grid is set without the rest of the rules too:
        // VerticalCells is handed no breaks below. Without a hanging row the height is the one the
        // columns would have broken plainly at, so the two still agree.
        var grid = FitVerticalGrid(wpfW, wpfH, sourceGlyphSize, text);
        double borderH = grid.Height + BubbleExpand * 2;

        // The bubble in the level frame, in captured pixels.
        var bubble = new Rect(
            level.X - (BubbleExpand + widthPadding) * _dpiX,
            level.Y - BubbleExpand * _dpiY,
            borderW * _dpiX,
            borderH * _dpiY);
        var (corner, turn, textColor) = TiltedColumnSurface(
            block, tilt, bubble, borderW, borderH, sourceGlyphSize, selScreenX, selScreenY);

        // The grid as an upright group's sits in its bubble, laid out level and turned with it.
        var cells = new Canvas { Width = borderW, Height = borderH, RenderTransform = turn };
        Canvas.SetLeft(cells, corner.X);
        Canvas.SetTop(cells, corner.Y);
        var foreground = Ink(block, textColor);
        var gridBounds = new Rect(BubbleExpand + widthPadding, BubbleExpand, wpfW, grid.Height);
        double fontSize = grid.CellSize * 0.92;
        foreach (var (glyph, cellBounds) in VerticalCells(text, gridBounds, grid.CellSize))
        {
            var drawn = VerticalTextGrid.VerticalGlyphFor(glyph, _currentTargetLanguage);
            var cell = new TextBlock
            {
                Text = drawn.Glyph.ToString(),
                FontSize = fontSize,
                FontWeight = drawn.WeightOr(TranslatedWeight),
                Foreground = foreground,
                TextAlignment = TextAlignment.Center,
                FontFamily = drawn.Font ?? translatedFont,
            };
            if (drawn.Rotates)
            {
                cell.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
                cell.RenderTransform = new RotateTransform(90);
            }

            PositionVerticalGlyph(cell, cellBounds);
            cells.Children.Add(GlyphOutline.Automatic(cell, block.TextColor.A != 0));
        }
        BubbleTextCanvas.Children.Add(cells);
    }

    /// <summary>
    /// What goes under a tilted column group's translation, set down or across: the plate cut to the
    /// turned bubble where there is a backdrop, and the bubble itself, turned, where there is not.
    /// Added to the background canvas; hands back where the level bubble's corner lands, the turn
    /// that puts it on the card, and the colour to write in.
    /// </summary>
    /// <param name="bubble">The bubble in the level frame, in captured pixels.</param>
    private (System.Windows.Point Corner, Transform Turn, System.Windows.Media.Color Text) TiltedColumnSurface(
        TranslatedBlock block, Services.Ocr.TiltedText tilt, Rect bubble, double borderW, double borderH,
        double sourceGlyphSize, double selScreenX, double selScreenY)
    {
        System.Windows.Point ToCanvas(System.Windows.Point pixel) => new(
            (selScreenX + pixel.X - _physBounds.Left) / _dpiX,
            (selScreenY + pixel.Y - _physBounds.Top) / _dpiY);

        var corner = ToCanvas(bubble.TopLeft);
        var turn = TiltedPlacement.For(tilt, ToCanvas, corner.X, corner.Y);
        var outline = tilt.Corners(bubble);

        var background = block.BackgroundColor.A == 0 ? Colors.White : block.BackgroundColor;
        var textColor = block.TextColor.A != 0
            ? block.TextColor
            : (0.299 * background.R + 0.587 * background.G + 0.114 * background.B) / 255.0 > 0.5
                ? Colors.Black
                : Colors.White;

        Border? surface = null;
        if (_backdrop?.Tilted(tilt) is { } paper)
        {
            surface = paper.Surface(_backdrop, ToCanvas);
            textColor = CaptureBubbleBackdrop.PaperInk(textColor);
        }
        else if (_backdrop is { } backdrop)
        {
            double glyphPixels = sourceGlyphSize * _dpiY;
            double feather = CaptureBubbleBackdrop.Feather(glyphPixels);
            var area = Services.Ocr.TiltedText.Enclosing(outline);
            area.Inflate(feather, feather);

            // Vertical text fills its grid, so the written part is the whole bubble.
            if (backdrop.Plate(area, background, textColor, glyphPixels, bubble.Height, [outline]) is { } plate)
            {
                var at = ToCanvas(area.TopLeft);
                surface = new Border
                {
                    Background = plate.Brush,
                    Width = area.Width / _dpiX,
                    Height = area.Height / _dpiY,
                    ClipToBounds = true,
                };
                Canvas.SetLeft(surface, at.X);
                Canvas.SetTop(surface, at.Y);
                textColor = plate.Text;
            }
            // Read from inside the card: the upright box round the bubble is partly the page.
            else if (backdrop.Card(tilt.SampleArea, textColor) is { } card)
            {
                background = card.Background;
                textColor = card.Text;
            }
        }

        if (surface is null)
        {
            surface = new Border
            {
                Background = new SolidColorBrush(background),
                Width = borderW,
                Height = borderH,
                RenderTransform = turn,
            };
            Canvas.SetLeft(surface, corner.X);
            Canvas.SetTop(surface, corner.Y);
        }
        BubbleBackgroundCanvas.Children.Add(surface);

        return (corner, turn, textColor);
    }

    // The vertical setting rules live in Layout/VerticalTextGrid now, because the live overlay lays
    // its columns out with the same ones — see that type for why they are shared and what is not.
    // These four stay under their old names here: they are this window's way in, and they are what
    // the vertical tests are written against.
    internal static void PositionVerticalGlyph(TextBlock glyph, Rect bounds) =>
        VerticalTextGrid.PositionGlyph(glyph, bounds);

    internal static (double CellSize, double Height, VerticalTextGrid.Breaks Breaks) FitVerticalGrid(
        double width,
        double height,
        double preferredCellSize,
        string text,
        double? hangingReach = null) =>
        VerticalTextGrid.Fit(
            width,
            height,
            preferredCellSize,
            SingleLineAbsoluteMinFontSize,
            SingleLineEmergencyMinFontSize,
            text,
            hangingReach);

    internal static bool RotatesInVerticalText(char glyph) =>
        VerticalTextGrid.RotatesGlyph(glyph);

    /// <summary>Returns cells in vertical reading order: downwards, then one column left.</summary>
    internal static IEnumerable<(char Glyph, Rect Cell)> VerticalCells(
        string text,
        Rect bounds,
        double cellSize,
        VerticalTextGrid.Breaks breaks = VerticalTextGrid.Breaks.None) =>
        VerticalTextGrid.Cells(text, bounds, cellSize, breaks);

    private void SetTranslationLayersVisible(bool visible)
    {
        _translationVisible = visible && _currentBlocks.Count > 0;
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        BubbleBackgroundCanvas.Visibility = visibility;
        BubbleTextCanvas.Visibility = visibility;
        UpdateDebugVisibility();
    }

    private void UpdateDebugVisibility()
    {
        DebugCanvas.Visibility = !_translationVisible || SettingsService.Instance.Current.OcrDebug.ShowOnTranslation
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOcrDebugChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => OnOcrDebugChanged(sender, e));
            return;
        }
        if (_isLoaded) BuildDebugBoxes(_currentSelectionScreenX, _currentSelectionScreenY);
    }

    /// <summary>Draws the current source lines and groups, with lines on top of group outlines.</summary>
    private void BuildDebugBoxes(double selScreenX, double selScreenY)
    {
        DebugCanvas.Children.Clear();
        UpdateDebugVisibility();

        var debug = SettingsService.Instance.Current.OcrDebug;
        if (_currentOcrBlocks.Count == 0) return;

        // Only for the reading the set was taken from: one recognised since is another list.
        IReadOnlySet<int> filtered = ReferenceEquals(_filteredSource, _currentOcrBlocks) ? _filteredGroups : new HashSet<int>();
        var groups = OcrDebugBoxes.GroupBoxes(_currentOcrBlocks);

        // A box that is no place on the page is left undrawn — see DrawableBox. Here too, by index,
        // so the grey of a left-out group still lands on its own box.
        if (debug.ShowGroupBoxes)
            for (var i = 0; i < groups.Count; i++)
                if (DrawableBox.Holds(groups[i]))
                    DebugCanvas.Children.Add(CreateDebugBox(groups[i], selScreenX, selScreenY,
                        filtered.Contains(i) ? FilteredGroupBoxColor : TextGroupBoxColor, dashed: true));

        // A left-out group's lines are grey too, thin and solid as every line box is: one rule for
        // both kinds of box, grey is left out. A paler blue was tried and vanished over blue pictures.
        if (debug.ShowLineBoxes)
            for (var i = 0; i < _currentOcrBlocks.Count; i++)
                foreach (var box in OcrDebugBoxes.LineBoxes([_currentOcrBlocks[i]]).Where(DrawableBox.Holds))
                    DebugCanvas.Children.Add(CreateDebugBox(box, selScreenX, selScreenY,
                        filtered.Contains(i) ? FilteredGroupBoxColor : OcrLineBoxColor, dashed: false));

        // One key for the whole capture rather than a label on every group: on a packed panel a
        // label per group covered the line above it, the very text the boxes are there to show.
        if ((debug.ShowGroupBoxes || debug.ShowLineBoxes) && filtered.Count > 0)
            DebugCanvas.Children.Add(CreateFilteredLegend(filtered.Count, dashed: debug.ShowGroupBoxes));
    }

    /// <summary>
    /// The groups 過濾數字與縮寫 left out of the capture on screen, by index in the reading they were
    /// judged on — see <see cref="SetFilteredGroups"/>. Empty with the switch off.
    /// </summary>
    private IReadOnlySet<int> _filteredGroups = new HashSet<int>();
    private IReadOnlyList<OcrTextBlock>? _filteredSource;

    /// <summary>Where the capture toolbar sits, in physical pixels, for the legend to keep clear of.</summary>
    private Rect _legendAvoid = Rect.Empty;

    /// <summary>
    /// Says which groups of <paramref name="source"/> are left out, so the debug boxes can mark
    /// them grey and say, once, how many there are.
    /// </summary>
    /// <remarks>
    /// Without it a group left out is an orange box like any other with no translation beside it,
    /// and whoever turned the boxes on reads it as a group that failed to translate. Nothing is
    /// marked with the switch off: the set is empty, and the boxes are the ones there always were.
    /// </remarks>
    /// <param name="avoid">The toolbar, in physical pixels: the legend is never put under or over it.</param>
    internal void SetFilteredGroups(IReadOnlyList<OcrTextBlock>? source, IReadOnlySet<int> filtered, Rect avoid = default)
    {
        _filteredSource = source;
        _filteredGroups = filtered;
        _legendAvoid = avoid.IsEmpty || avoid.Width <= 0 ? Rect.Empty : avoid;
        if (_isLoaded) BuildDebugBoxes(_currentSelectionScreenX, _currentSelectionScreenY);
    }

    /// <summary>
    /// 「[sample] 已過濾 N 組」: a sample of the grey box — dashed while the group boxes are on, thin
    /// and solid with only the line boxes — and the count, light on dark with a thin grey edge.
    /// </summary>
    /// <remarks>
    /// Outside the selection's top-left corner, so it covers none of what was read; below its
    /// bottom-left corner where the monitor's top edge or the toolbar leaves no room above; inside
    /// the top-left corner only when neither has room.
    /// </remarks>
    private Border CreateFilteredLegend(int count, bool dashed)
    {
        var sample = new System.Windows.Shapes.Rectangle
        {
            Width = 18,
            Height = 11,
            RadiusX = 2,
            RadiusY = 2,
            Stroke = new SolidColorBrush(FilteredGroupBoxColor),
            StrokeThickness = dashed ? 1.5 : 1,
            StrokeDashArray = dashed ? new DoubleCollection([3, 2]) : null,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var text = new TextBlock
        {
            Text = LocalizationService.Format("S.Debug.FilteredLegend", count),
            FontSize = 12,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF0, 0xF0, 0xF0)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.SetResourceReference(TextBlock.FontFamilyProperty, "AppFont");
        var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        row.Children.Add(sample);
        row.Children.Add(text);
        var legend = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xF0, 0x28, 0x2A, 0x2E)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6B, 0x70, 0x78)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 3, 9, 4),
            Child = row,
        };
        legend.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));

        var at = FilteredLegendPlace(
            new Rect(_currentSelectionScreenX, _currentSelectionScreenY, _currentSelectionScreenWidth, _currentSelectionScreenHeight),
            new System.Windows.Size(legend.DesiredSize.Width * _dpiX, legend.DesiredSize.Height * _dpiY),
            MonitorAt(_currentSelectionScreenX + _currentSelectionScreenWidth / 2, _currentSelectionScreenY + _currentSelectionScreenHeight / 2),
            _legendAvoid,
            FilteredLegendGap * _dpiY);
        Canvas.SetLeft(legend, (at.X - _physBounds.Left) / _dpiX);
        Canvas.SetTop(legend, (at.Y - _physBounds.Top) / _dpiY);
        return legend;
    }

    /// <summary>
    /// Where the legend's top-left corner goes, in physical pixels: above the selection's top-left
    /// corner, else below its bottom-left one, else just inside its top-left one. Above or below
    /// only where the whole legend is on the monitor and clear of <paramref name="avoid"/>.
    /// </summary>
    internal static System.Windows.Point FilteredLegendPlace(
        Rect selection, System.Windows.Size legend, Rect monitor, Rect avoid, double gap)
    {
        bool Fits(System.Windows.Point corner)
        {
            var area = new Rect(corner, legend);
            return monitor.Contains(area) && (avoid.IsEmpty || !area.IntersectsWith(avoid));
        }

        var above = new System.Windows.Point(selection.Left, selection.Top - gap - legend.Height);
        if (Fits(above)) return above;
        var below = new System.Windows.Point(selection.Left, selection.Bottom + gap);
        if (Fits(below)) return below;
        return new System.Windows.Point(selection.Left + gap, selection.Top + gap);
    }

    private static Rect MonitorAt(double x, double y)
    {
        var bounds = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)x, (int)y)).Bounds;
        return new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    private const double FilteredLegendGap = 4;

    private System.Windows.Shapes.Rectangle CreateDebugBox(
        Rect box, double selScreenX, double selScreenY, System.Windows.Media.Color color, bool dashed)
    {
        var fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(DebugFillAlpha, color.R, color.G, color.B));
        var stroke = new SolidColorBrush(color);
        fill.Freeze();
        stroke.Freeze();

        var shape = new System.Windows.Shapes.Rectangle
        {
            Width = Math.Max(1, box.Width / _dpiX),
            Height = Math.Max(1, box.Height / _dpiY),
            Fill = fill,
            Stroke = stroke,
            StrokeThickness = dashed ? 1.5 : 1,
            StrokeDashArray = dashed ? new DoubleCollection([4, 3]) : null,
            RadiusX = 3,
            RadiusY = 3,
        };

        Canvas.SetLeft(shape, (selScreenX + box.X - _physBounds.Left) / _dpiX);
        Canvas.SetTop(shape, (selScreenY + box.Y - _physBounds.Top) / _dpiY);
        return shape;
    }

    private static bool HasLineBreak(string text) => text.Contains('\n') || text.Contains('\r');

    private static bool IsSingleLineSource(string originalText, double sourceHeight) =>
        !originalText.Contains('\n') &&
        !originalText.Contains('\r') &&
        sourceHeight <= 28;

    /// <summary>
    /// The element painted behind one bubble, positioned on the background canvas: the repaired
    /// capture where there is a backdrop, and the flat sampled colour where there is not.
    /// </summary>
    /// <remarks>
    /// A plate is deliberately larger than the bubble it backs. Its edges fade out, and the fade
    /// has to fall outside the text rather than across it — see
    /// <see cref="CaptureBubbleBackdrop.Feather"/>. Only this element grows; the text element keeps
    /// the bubble's own size and position, so nothing about the layout moves.
    /// </remarks>
    /// <param name="glyphHeightPixels">Source glyph height in captured pixels, not WPF units: the
    /// backdrop works in the frame's own coordinates because that is where its pixels are.</param>
    /// <param name="writtenHeightPixels">How tall the translation itself is, in the same pixels.</param>
    /// <returns>
    /// The element, and the colour to draw the translation in. The second is not always the colour
    /// that went in: a plate is the surface the bubble really covers, and the sampled colour was
    /// chosen against the ring around the source line, which over a wide bubble on a busy picture
    /// is somewhere else entirely.
    /// </returns>
    private (Border Element, System.Windows.Media.Color Text) BubbleBackground(
        double left,
        double top,
        double width,
        double height,
        System.Windows.Media.Color background,
        System.Windows.Media.Color text,
        double glyphHeightPixels,
        double writtenHeightPixels,
        double selScreenX,
        double selScreenY)
    {
        if (_backdrop is { } backdrop)
        {
            // Where the bubble lands on the capture, which is not where the source line was: the
            // bubble is grown to fit a translation that is routinely longer than what it replaces.
            var bubble = new Rect(
                left * _dpiX + _physBounds.Left - selScreenX,
                top * _dpiY + _physBounds.Top - selScreenY,
                width * _dpiX,
                height * _dpiY);

            double feather = CaptureBubbleBackdrop.Feather(glyphHeightPixels);
            var area = new Rect(
                bubble.X - feather, bubble.Y - feather,
                bubble.Width + feather * 2, bubble.Height + feather * 2);

            if (backdrop.Plate(area, background, text, glyphHeightPixels, writtenHeightPixels) is { } plate)
            {
                var plated = new Border
                {
                    Background = plate.Brush,
                    Width = width + feather * 2 / _dpiX,
                    Height = height + feather * 2 / _dpiY,
                    ClipToBounds = true,
                };
                Canvas.SetLeft(plated, left - feather / _dpiX);
                Canvas.SetTop(plated, top - feather / _dpiY);
                return (plated, plate.Text);
            }

            // No plate: a flat card is right here, but not necessarily in the colour sampled when
            // the capture was read — see CaptureBubbleBackdrop.Card.
            if (backdrop.Card(bubble, text) is { } card)
            {
                background = card.Background;
                text = card.Text;
            }
        }

        var flat = new Border
        {
            Background = new SolidColorBrush(background),
            Padding = new Thickness(3, 2, 3, 2),
            Width = width,
            Height = height,
            ClipToBounds = true,
        };
        Canvas.SetLeft(flat, left);
        Canvas.SetTop(flat, top);
        return (flat, text);
    }

    private double GetSourceFontReferenceHeight(TranslatedBlock block, double fallbackHeight)
    {
        // Latin blocks carry the reduced glyph height separately so the font is not sized from
        // the (much taller) full coverage box. This takes priority over the line-bounds median.
        if (block.RenderGlyphHeight is { } glyphHeight && glyphHeight > 0)
            return glyphHeight / _dpiY;

        if (block.SourceLineBounds is not { Count: > 0 })
            return fallbackHeight;

        var lineHeights = block.SourceLineBounds
            .Select(bounds => bounds.Height / _dpiY)
            .OrderBy(height => height)
            .ToList();
        return lineHeights[lineHeights.Count / 2];
    }

    /// <summary>
    /// The glyph height the translation's font is sized from. The same as
    /// <see cref="GetSourceFontReferenceHeight"/> except on a tilted Latin line, where that one
    /// still describes the area the slanted letters cover — which the backdrop is fitted to — and
    /// this one the letters themselves. See <see cref="OcrTextBlock.FontGlyphHeight"/>.
    /// </summary>
    private double GetSourceFontSizingHeight(TranslatedBlock block, double fallbackHeight) =>
        block.FontGlyphHeight is { } glyphHeight && glyphHeight > 0
            ? glyphHeight / _dpiY
            : GetSourceFontReferenceHeight(block, fallbackHeight);

    // No height test of its own — SourceFontScale fades the boost out with height, so gating it
    // here too would put back a step at whatever height the gate used.
    private bool IsLatinSourceToCjkTarget() =>
        Services.Ocr.OcrLanguageRouter.IsLatinScript(_currentSourceLanguage) &&
        IsCjkLanguage(_currentTargetLanguage);

    private static bool IsCjkLanguage(string language) =>
        language.Equals("ZH", StringComparison.OrdinalIgnoreCase) ||
        language.StartsWith("ZH-", StringComparison.OrdinalIgnoreCase) ||
        language.Equals("JA", StringComparison.OrdinalIgnoreCase) ||
        language.Equals("KO", StringComparison.OrdinalIgnoreCase);

    private double FindLargestGroupedFontSize(
        string text,
        Typeface typeface,
        double preferredFontSize,
        double minimumFontSize,
        double maxTextWidth,
        int maxLineCount,
        double maxBorderHeight)
    {
        for (double size = preferredFontSize; size >= minimumFontSize; size -= 0.5)
        {
            var wrapped = MeasureText(text, typeface, size, maxTextWidth);
            var borderHeight = wrapped.Height + BubbleVerticalPadding;
            if (EstimateWrappedLineCount(text, typeface, size, maxTextWidth) <= maxLineCount &&
                borderHeight <= maxBorderHeight)
                return size;
        }

        for (double size = minimumFontSize - 0.5; size >= GroupedEmergencyMinFontSize; size -= 0.5)
        {
            var wrapped = MeasureText(text, typeface, size, maxTextWidth);
            var borderHeight = wrapped.Height + BubbleVerticalPadding;
            if (EstimateWrappedLineCount(text, typeface, size, maxTextWidth) <= maxLineCount &&
                borderHeight <= maxBorderHeight)
                return size;
        }

        return GroupedEmergencyMinFontSize;
    }

    private int EstimateWrappedLineCount(string text, Typeface typeface, double fontSize, double maxTextWidth)
    {
        var singleLine = MeasureText(text, typeface, fontSize);
        if (singleLine.Width <= maxTextWidth)
            return 1;

        var wrapped = MeasureText(text, typeface, fontSize, maxTextWidth);
        var lineHeight = Math.Max(1, MeasureText("Ag", typeface, fontSize).Height);
        return Math.Max(1, (int)Math.Ceiling((wrapped.Height - 0.1) / lineHeight));
    }

    private double GetBottomAvailableHeight(
        TranslatedBlock current,
        IReadOnlyList<TranslatedBlock> blocks,
        double canvasX,
        double canvasY,
        double wpfW,
        double selScreenY,
        double selScreenHeight,
        double canvasHeight)
    {
        double currentLeft = canvasX - BubbleExpand;
        double currentRight = currentLeft + wpfW + BubbleExpand * 2;
        double selectionTop = (selScreenY - _physBounds.Top) / _dpiY;
        double selectionBottom = selectionTop + selScreenHeight / _dpiY;
        double bottomLimit = Math.Min(canvasHeight - OverlayPadding, selectionBottom);

        foreach (var other in blocks)
        {
            if (ReferenceEquals(current, other) || other.Bounds.Y <= current.Bounds.Y)
                continue;

            // Neighbours on the same row can touch through padding alone.
            // A slightly lower top then leaves the group no height at high DPI.
            if (other.Bounds.Top < current.Bounds.Bottom &&
                (other.Bounds.Right <= current.Bounds.Left || other.Bounds.Left >= current.Bounds.Right))
                continue;

            double otherLeft = canvasX + (other.Bounds.X - current.Bounds.X) / _dpiX - BubbleExpand;
            double otherRight = otherLeft + other.Bounds.Width / _dpiX + BubbleExpand * 2;
            bool overlapsHorizontally = otherLeft < currentRight && otherRight > currentLeft;
            if (!overlapsHorizontally)
                continue;

            double otherTop = canvasY + (other.Bounds.Y - current.Bounds.Y) / _dpiY - OverlayPadding;
            bottomLimit = Math.Min(bottomLimit, otherTop);
        }

        return Math.Max(0, bottomLimit - (canvasY - BubbleExpand));
    }

    private static bool HasLowerOverlappingBlock(
        TranslatedBlock current,
        IReadOnlyList<TranslatedBlock> blocks)
    {
        foreach (var other in blocks)
        {
            if (ReferenceEquals(current, other) || other.Bounds.Y <= current.Bounds.Y)
                continue;

            var overlapsHorizontally =
                other.Bounds.Left < current.Bounds.Right &&
                other.Bounds.Right > current.Bounds.Left;
            if (overlapsHorizontally)
                return true;
        }

        return false;
    }

    private double GetRightExpansionWidth(
        TranslatedBlock current,
        IReadOnlyList<TranslatedBlock> blocks,
        double canvasX,
        double canvasY,
        double wpfH,
        double selScreenX,
        double selScreenWidth,
        double canvasWidth)
    {
        double currentLeft = canvasX - BubbleExpand;
        double currentTop = canvasY - BubbleExpand;
        double currentBottom = currentTop + wpfH + BubbleExpand * 2;
        double selectionLeft = (selScreenX - _physBounds.Left) / _dpiX;
        double selectionRight = selectionLeft + selScreenWidth / _dpiX;
        double rightLimit = Math.Min(canvasWidth - OverlayPadding, selectionRight);

        foreach (var other in blocks)
        {
            if (ReferenceEquals(current, other) || other.Bounds.X <= current.Bounds.X)
                continue;

            double otherTop = canvasY + (other.Bounds.Y - current.Bounds.Y) / _dpiY - BubbleExpand;
            double otherBottom = otherTop + other.Bounds.Height / _dpiY + BubbleExpand * 2;
            bool overlapsVertically = otherTop < currentBottom && otherBottom > currentTop;
            if (!overlapsVertically)
                continue;

            double otherLeft = canvasX + (other.Bounds.X - current.Bounds.X) / _dpiX - BubbleExpand;
            rightLimit = Math.Min(rightLimit, otherLeft - OverlayPadding);
        }

        return Math.Max(0, rightLimit - currentLeft);
    }

    private System.Windows.Size MeasureText(string text, Typeface typeface, double fontSize, double? maxTextWidth = null)
    {
        // Wrapped text is measured by the TextBlock that draws it, since FormattedText breaks some
        // lines differently — see WrappedTextMeasure. One line has no breaks to disagree on. In the
        // direction it is drawn in, as everything else about it is.
        var direction = TextDirection.Of(text, _currentTargetLanguage);
        if (maxTextWidth is { } width)
            return _wrappedMeasure.Measure(text, typeface, fontSize, width, flowDirection: direction);

        var formattedText = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            direction,
            typeface,
            fontSize,
            System.Windows.Media.Brushes.Black,
            _dpiY);

        return new System.Windows.Size(formattedText.Width, formattedText.Height);
    }

    // Esc is handled by the session-wide GlobalEscapeHook, not here — the overlay only exists
    // once a selection has been drawn, so hosting the hook would leave Esc dead until then.
    public void CloseOverlay() => Close();
}
