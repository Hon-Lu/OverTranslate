using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverTranslate.Imaging;
using OverTranslate.Services.Realtime;
using MediaColor = System.Windows.Media.Color;
using WpfRect = System.Windows.Rect;

namespace OverTranslate.Services;

/// <summary>What to paint one bubble with, and what colour its text has to be on that.</summary>
/// <remarks>
/// The two travel together because they are decided together. The colour sampled when the capture
/// was read was chosen against the ring around the source line, and the plate is the picture the
/// bubble actually covers — over a wide bubble on a busy scene those are not the same surface, and
/// text picked for one can be unreadable on the other.
/// </remarks>
internal readonly record struct CaptureBubblePlate(ImageBrush Brush, MediaColor Text);

/// <summary>
/// What a capture bubble is painted with: the picture that was under it, with the source text
/// repaired away, softened, and faded out at the edges so the bubble has no findable border.
/// </summary>
/// <remarks>
/// <para>A bubble used to be one flat colour. On a flat surface that is exactly right and this
/// produces the same thing — blurring a flat colour returns it — but over a photograph, a game
/// scene or a panel with a gradient it is a card sitting on the picture, and a long paragraph is a
/// long card. What is drawn instead is the picture itself: the source glyphs are repaired away
/// (the same repair the realtime overlay runs, so there is one of it rather than two), the result
/// is blurred enough that no detail competes with the translation, and only then is a little of
/// the sampled background colour washed over it.</para>
///
/// <para>The repair has to happen before the blur, not instead of it: blurring text that is still
/// there leaves a legible smear, which reads worse than the flat card did.</para>
///
/// <para>Measured over six real captures, the edge fade is what decides whether this works.
/// Identical blur and wash with a hard edge still shows a rectangle on a game scene; with the
/// fade the same bubble cannot be found. It is therefore not optional, and it is why a plate is
/// larger than the bubble it backs — see <see cref="Feather"/>.</para>
/// </remarks>
internal sealed partial class CaptureBubbleBackdrop
{
    /// <summary>Blur radius as a fraction of the source glyph height.</summary>
    /// <remarks>
    /// Tied to the text size rather than fixed because that is what "enough to stop competing with
    /// the glyphs" scales with. 0.15 and 0.30 were hard to tell apart on real captures and 0.50
    /// started to look soft; this is the middle of what worked.
    /// </remarks>
    private const double BlurFactor = 0.30;

    /// <summary>Width of the alpha ramp at the plate's edge, as a fraction of the glyph height.</summary>
    private const double FeatherFactor = 0.35;
    private const double FeatherMinimum = 3;
    private const double FeatherMaximum = 12;

    /// <summary>
    /// How much of the sampled background colour is washed over the blur. Small, and deliberately
    /// so: this settles the picture down, it does not buy legibility. It cannot — the wash colour
    /// is the background the text colour was already chosen against, so washing toward it moves
    /// the plate no further from the text. Legibility is <see cref="Lift"/>'s job.
    /// </summary>
    private const double WashOpacity = 0.25;

    /// <summary>
    /// How far the translation has to stand from its plate, as a WCAG contrast ratio.
    /// </summary>
    /// <remarks>
    /// Higher than <see cref="OverlayTextColor.MinimumContrast"/>, which is what the flat card has
    /// always been held to. A card is one colour and the text was chosen against that one colour,
    /// so scraping past the minimum still reads. A plate is a picture: the text crosses light and
    /// dark parts of it, and a ratio that only just clears at the worst point looks washed out
    /// everywhere else. 4.5 is the ratio normal-size body text is expected to meet.
    /// </remarks>
    private const double PlateContrast = 4.5;

    /// <summary>
    /// What the text is asked for before the plate is asked for anything, and settled for only
    /// when the text alone can reach it.
    /// </summary>
    /// <remarks>
    /// Two targets because the two moves do not cost the same. Moving the text costs the picture
    /// nothing, so it is asked for far more than it strictly needs; moving the plate costs exactly
    /// what this class exists to preserve, so it is only ever asked for the minimum. The case this
    /// exists for: a plate pushed dark to carry light text, where stopping at the lower ratio
    /// leaves grey letters on a dark ground that are technically legible and hard to read.
    /// </remarks>
    private const double ComfortableContrast = 7.0;

    /// <summary>
    /// How far past <see cref="PlateContrast"/> the plate is moved, to cover what the sampled
    /// palette missed. The palette is a shrunk copy — cheap enough to search against several times
    /// per bubble — and a pixel it skipped can sit a little closer to the text than any it kept.
    /// </summary>
    private const double LiftMargin = 1.15;

    /// <summary>
    /// Above this share of neighbouring pixels being near-equal, the neighbourhood a bubble lands
    /// in was drawn rather than photographed, and a soft patch there is conspicuous in a way it
    /// never is on a photograph. Over 78 labelled bubbles on seven real captures, application UI,
    /// rendered pages and flat comic art measured 0.82–1.00 and game scenes 0.45–0.98.
    /// </summary>
    /// <remarks>
    /// "Sharp" and "soft", deliberately not "interface" and "picture": this file's question is what
    /// the pixels under one bubble look like, and <see cref="Ocr.CaptureLayoutMode.Interface"/> is
    /// an unrelated, user-facing reading mode that happens to share the word.
    /// </remarks>
    private const double SharpNeighbourhood = 0.82;

    /// <summary>
    /// How far past the bubble that question is asked, in source glyph heights. Not the bubble
    /// alone: whether a blurred patch will look out of place is decided by what surrounds it, and
    /// a crisp button read on its own is as smooth as a photograph is.
    /// </summary>
    private const double NeighbourhoodGlyphs = 2;

    /// <summary>Per-channel difference two neighbours may have and still count as one run.</summary>
    private const int Smooth = 2;

    /// <summary>
    /// How nearly one colour the surface under a bubble has to be before the flat card is used
    /// instead of a plate — on a sharp neighbourhood, and on a soft one.
    /// </summary>
    /// <remarks>
    /// Two numbers rather than one because the mistakes are not symmetric. Among sharp pixels a
    /// blurred patch smears the button edges and pill outlines around the text and reads as damage,
    /// so the plate has to earn its place: only where the surface is genuinely pictorial — a photo
    /// set into an article — which measured below 0.45 on the pages tried. Among soft pixels the
    /// flat card is the conspicuous thing, so the plate is the default and the card is kept only
    /// where the surface is so nearly uniform that the two are hard to tell apart.
    /// </remarks>
    private const double SharpFlatShare = 0.45;
    private const double SoftFlatShare = 0.85;

    // Keep the already-repaired pixels under a plate's feather when the mask
    // reaches outside the opaque bubble. Do not grow the blurred area itself.
    public ImageBrush CropBrush(Rectangle area) => ColumnBrush(area, Rectangle.Empty);

    // Keep the repair intact outside the occupied cells. Where an isolated
    // illustration or contour crosses a cell, lift only the dark pixels
    // towards white, just far enough for ink chosen against LightPaper.
    private ImageBrush ColumnBrush(Rectangle area, Rectangle cells)
    {
        int stride = area.Width * 3;
        byte[] pixels = new byte[stride * area.Height];
        for (int y = 0; y < area.Height; y++)
            Buffer.BlockCopy(_bgr, ((area.Top + y) * _width + area.Left) * 3, pixels, y * stride, stride);
        if (!cells.IsEmpty)
        {
            var edge = Rectangle.Intersect(area, Rectangle.Inflate(cells, 2, 2));
            for (int y = edge.Top; y < edge.Bottom; y++)
            {
                int i = (y - area.Top) * stride + (edge.Left - area.Left) * 3;
                int gap = Math.Max(cells.Top - y, y - cells.Bottom + 1);
                for (int x = edge.Left; x < edge.Right; x++, i += 3)
                {
                    if (pixels[i] >= LightPaper.B && pixels[i + 1] >= LightPaper.G && pixels[i + 2] >= LightPaper.R) continue;
                    int low = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
                    int distance = Math.Max(gap, Math.Max(cells.Left - x, x - cells.Right + 1));
                    int denominator = (255 - low) * 3;
                    int amount = (190 - low) * (3 - Math.Max(0, distance));
                    for (int c = i; c < i + 3; c++)
                        pixels[c] += (byte)(((255 - pixels[c]) * amount + denominator / 2) / denominator);
                }
            }
        }
        var image = BitmapSource.Create(area.Width, area.Height, 96, 96, PixelFormats.Bgr24, null, pixels, stride);
        var brush = new ImageBrush(image) { Stretch = Stretch.Fill };
        brush.Freeze();
        return brush;
    }

    private RealtimeCpuBackground.RepairCoverage? _coverage;

    internal TiltedPaper? Tilted(Ocr.TiltedText tilt) => _coverage?.Tilted(tilt);

    // The clipped surface retains its original layout when the scene changes.
    // Check the turned interior only. A resized frame cannot provide the old crop.
    internal System.Windows.Media.Brush RepaintTilted(TiltedPaper paper, MediaColor text)
    {
        if (Clip(paper.Pixels) == paper.Pixels)
        {
            var quad = paper.Outline;
            var right = (quad[1] - quad[0]) / 8;
            var down = (quad[3] - quad[0]) / 8;
            int dim = 0;
            for (int y = 0; y < 8; y++)
            {
                var p = quad[0] + right * 0.5 + down * (y + 0.5);
                for (int x = 0; x < 8; x++, p += right)
                {
                    int i = ((int)p.Y * _width + (int)p.X) * 3;
                    if (Math.Min(_bgr[i], Math.Min(_bgr[i + 1], _bgr[i + 2])) < 145) dim++;
                }
            }
            if (dim < 4) return CropBrush(paper.Pixels);
        }
        return RepaintColumn(paper.Pixels, Rectangle.Empty, text);
    }

    internal bool RowPaper(WpfRect read) => _coverage?.RowPaper(read) == true;
    public bool HasPaper(WpfRect read) => _coverage?.Paper(read) == true;

    public IReadOnlyList<Rectangle> TerminalDots(WpfRect read) => _coverage?.Ends(read) ?? [];

    public Rectangle? RepairGuard(WpfRect read, WpfRect bubble)
    {
        if (_coverage?.Outer(read) is not { } guard ||
            bubble.Contains(new WpfRect(guard.X, guard.Y, guard.Width, guard.Height))) return null;
        return guard;
    }

    private static readonly MediaColor LightPaper = MediaColor.FromRgb(190, 190, 170);
    private bool Clear(Rectangle cells)
    {
        if (cells.Width <= 0 || cells.Height <= 0 || Clip(cells) != cells) return false;
        for (int y = cells.Y; y < cells.Bottom; y++)
        {
            int i = (y * _width + cells.X) * 3;
            for (int x = cells.X; x < cells.Right; x++, i += 3)
                if (_bgr[i] < LightPaper.B || _bgr[i + 1] < LightPaper.G || _bgr[i + 2] < LightPaper.R)
                    return false;
        }
        return true;
    }

    // Only upright groups that the paper repair recognised. Check
    // every pixel beneath the occupied glyphs, including the anti-aliased edge.
    public (Rectangle Area, ImageBrush Brush, MediaColor Text, Rectangle Cells, int X, int Y)? PaperColumn(
        WpfRect read, WpfRect written, MediaColor text, double glyphPixels)
    {
        if (!HasPaper(read) || written.IsEmpty || written.Width < 6 ||
            written.Height < 6 || !double.IsFinite(glyphPixels)) return null;
        var area = Clip(Rectangle.Inflate(Round(read), 4, 4));
        var cells = Round(written);
        if (cells.Width < 6 || cells.Height < 6 || glyphPixels <= 0) return null;
        int dx = 0, dy = 0;
        bool clear = area.Contains(cells) && Clear(cells);
        var ink = OverlayTextColor.EnsureContrast(text, LightPaper, ComfortableContrast);
        if (!clear && _coverage?.Paired(read) == true)
        {
            // A neighbouring column rules out moving this one. Use the
            // fixed-cell refresh check instead. Only a hanging mark may
            // extend its patch, into unoccupied paper below the column.
            if (!area.Contains(cells))
            {
                var extra = Rectangle.FromLTRB(area.Left, area.Bottom, area.Right, cells.Bottom);
                if (cells.Left < area.Left || cells.Right > area.Right || cells.Top < area.Top ||
                    cells.Bottom > read.Bottom + glyphPixels + 1 ||
                    !Clear(Rectangle.Intersect(extra, cells)) || _coverage.Reserved(extra))
                    return null;
                area = Rectangle.Union(area, cells);
            }
            if (RepaintColumn(area, cells, ink) is not ImageBrush brush) return null;
            return (area, brush, ink, cells, 0, 0);
        }
        if (!clear)
        {
            // The paper detector has already checked a 12px perimeter for
            // neighbours. Reserve the outer two pixels for the soft edge.
            var room = Clip(Rectangle.Inflate(Round(read), 10, 10));
            int limit = Math.Clamp((int)Math.Ceiling(glyphPixels * .5), 0, 20);
            if (limit == 0 || cells.Width > 180 || cells.Height > 480 ||
                !FindPaper(cells, area, room, limit, out dx, out dy, out bool originalFit)) return null;
            cells.Offset(dx, dy);
            // Upright source strokes and detached marks can project past
            // any edge of the OCR box. Include the repaired margin, staying
            // within the 12px neighbour check even after rounding.
            if (!originalFit) area = Clip(Rectangle.Inflate(Round(read), 11, 11));
            clear = Clear(cells);
            area = Clip(Rectangle.Union(area, clear ? cells : Rectangle.Inflate(cells, 2, 2)));
        }
        return (area, clear ? CropBrush(area) : ColumnBrush(area, cells), ink, cells, dx, dy);
    }

    // Count unusable pixels once. Testing every position one pixel at a time
    // would repeat that work on the same piece of picture hundreds of times.
    private bool FindPaper(Rectangle cells, Rectangle area, Rectangle room, int limit,
        out int dx, out int dy, out bool originalFit)
    {
        dx = dy = 0;
        originalFit = false;
        var scan = Rectangle.Intersect(room, Rectangle.Inflate(cells, limit, limit));
        if (scan.Width < cells.Width || scan.Height < cells.Height) return false;
        int stride = scan.Width + 1;
        var pool = System.Buffers.ArrayPool<int>.Shared;
        var sums = pool.Rent(stride * (scan.Height + 1));
        try
        {
            sums.AsSpan(0, stride).Clear();
            for (int y = 0; y < scan.Height; y++)
            {
                int sum = 0, row = (y + 1) * stride;
                sums[row] = 0;
                int i = ((y + scan.Y) * _width + scan.X) * 3;
                for (int x = 1; x <= scan.Width; x++, i += 3)
                {
                    if (_bgr[i] < LightPaper.B || _bgr[i + 1] < LightPaper.G || _bgr[i + 2] < LightPaper.R) sum++;
                    sums[row + x] = sums[row + x - stride] + sum;
                }
            }
            // Prefer the original downward-only fit on empty paper. If the
            // whole rectangle cannot fit, trade a small integer translation
            // for fewer pixels needing contrast correction.
            bool original = area.Contains(cells) && cells.Width <= 75 && cells.Height <= 360;
            int inset = Math.Min(4, Math.Min(cells.Width, cells.Height) / 5);
            int innerWidth = cells.Width - inset * 2;
            int innerHeight = cells.Height - inset * 2;
            int best = int.MaxValue;
            for (int y = scan.Top - cells.Top; y <= scan.Bottom - cells.Bottom; y++)
            for (int x = scan.Left - cells.Left; x <= scan.Right - cells.Right; x++)
            {
                int cost = x * x + y * y;
                if (cost > limit * limit || cost >= best) continue;
                int a = (cells.Y + y - scan.Y) * stride + cells.X + x - scan.X;
                int b = a + cells.Height * stride;
                int count = (sums[b + cells.Width] - sums[b]) - (sums[a + cells.Width] - sums[a]);
                if (count * 10 > cells.Width * cells.Height) continue;
                if (count > 0)
                {
                    // Do not draw through a contour or another picture just
                    // because the rectangle has a large clear area elsewhere.
                    a += inset * (stride + 1);
                    b = a + innerHeight * stride;
                    int inner = (sums[b + innerWidth] - sums[b]) - (sums[a + innerWidth] - sums[a]);
                    if (inner * 50 > innerWidth * innerHeight) continue;
                    cost += 10 * count + 25 * inner;
                }
                if (count > 0 || !original || y < 0 || !area.Contains(
                    new Rectangle(cells.X + x, cells.Y + y, cells.Width, cells.Height)))
                    cost += limit * limit + 1;
                if (cost >= best) continue;
                dx = x;
                dy = y;
                best = cost;
            }
            originalFit = best <= limit * limit;
            return best != int.MaxValue;
        }
        finally { pool.Return(sums); }
    }

    // The refresh callback cannot change the text brush or move its cells.
    // Recheck the new frame rather than leaving an old image on screen. If
    // the paper is gone use this frame's card colour with the same ink.
    public System.Windows.Media.Brush RepaintColumn(Rectangle area, Rectangle cells, MediaColor text)
    {
        // A resized frame cannot safely provide all the old pixels.
        // The surface still has the old dimensions until the next layout.
        var current = Clip(area);
        if (current == area && Clear(cells)) return CropBrush(area);
        if (current == area && area.Contains(cells) && cells.Width > 0 && cells.Height > 0)
        {
            int budget = cells.Width * cells.Height / 10;
            int inset = Math.Min(4, Math.Min(cells.Width, cells.Height) / 5);
            var heart = Rectangle.Inflate(cells, -inset, -inset);
            int inner = heart.Width * heart.Height / 50;
            for (int y = cells.Top; y < cells.Bottom && budget >= 0; y++)
            {
                int i = (y * _width + cells.Left) * 3;
                for (int x = cells.Left; x < cells.Right; x++, i += 3)
                    if (_bgr[i] < LightPaper.B || _bgr[i + 1] < LightPaper.G || _bgr[i + 2] < LightPaper.R)
                    {
                        budget--;
                        if (heart.Contains(x, y)) inner--;
                    }
            }
            if (budget >= 0 && inner >= 0) return ColumnBrush(area, cells);
        }
        var background = Dominant(current) ?? Colors.White;
        var brush = new SolidColorBrush(OverlayTextColor.EnsureContrast(background, text, ComfortableContrast));
        brush.Freeze();
        return brush;
    }

    private readonly byte[] _bgr;
    private readonly int _width;
    private readonly int _height;

    private CaptureBubbleBackdrop(byte[] bgr, int width, int height)
    {
        _bgr = bgr;
        _width = width;
        _height = height;
    }

    /// <summary>
    /// How far outside the bubble its plate reaches, in captured pixels. The ramp has to live
    /// outside the bubble and not inside it: inside, its transparent half would fall across the
    /// ends of the source line and let the original text show through the translation covering it.
    /// </summary>
    public static double Feather(double glyphHeight) =>
        Math.Clamp(glyphHeight * FeatherFactor, FeatherMinimum, FeatherMaximum);

    /// <summary>
    /// Repairs the capture once, for every bubble that will be drawn over it. Null when there is
    /// nothing to repair or the repair failed, and the caller then paints flat colour as before.
    /// </summary>
    public static CaptureBubbleBackdrop? Create(
        Bitmap frame, IReadOnlyList<TranslatedBlock> blocks, CancellationToken token = default)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || blocks.Count == 0) return null;

        try
        {
            var coverage = new RealtimeCpuBackground.RepairCoverage();
            using var repaired = RealtimeCpuBackground.Repair(frame, blocks, token, coverage);
            return FromRepaired(repaired, coverage);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            // Never the reason a translation fails to appear: the flat colour is still a bubble.
            return null;
        }
    }

    /// <summary>
    /// A backdrop over a frame the source text has already been repaired out of.
    /// </summary>
    /// <remarks>
    /// For the realtime overlay, which repairs its frame anyway for its own patches: the plates are
    /// cut from that same repair rather than a second one. Null when the pixels cannot be read.
    /// </remarks>
    public static CaptureBubbleBackdrop? FromRepaired(Bitmap repaired, RealtimeCpuBackground.RepairCoverage? coverage = null)
    {
        if (repaired.Width <= 0 || repaired.Height <= 0) return null;
        try
        {
            var bgr = new byte[repaired.Width * repaired.Height * 3];
            var data = repaired.LockBits(new Rectangle(0, 0, repaired.Width, repaired.Height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try
            {
                int stride = repaired.Width * 3;
                for (int y = 0; y < repaired.Height; y++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), bgr, y * stride, stride);
            }
            finally { repaired.UnlockBits(data); }

            return new CaptureBubbleBackdrop(bgr, repaired.Width, repaired.Height) { _coverage = coverage };
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The colour to paint a flat card in, and the colour to write on it, for a bubble this
    /// backdrop decided not to build a plate for.
    /// </summary>
    /// <remarks>
    /// Read from what the bubble actually covers, which is not where the capture's sampled colour
    /// came from. That one was read from a ring around the source line, and a translation is
    /// routinely longer than the source it replaces: a tag two words wide, translated, reaches well
    /// past the tag, and the card went on painting the tag's colour across ground the tag never
    /// occupied. Taking the majority under the bubble keeps the tag's colour while the tag is still
    /// most of what is covered, and hands the card back to the page once it is not.
    ///
    /// <para>From the repair rather than the capture, so the source glyphs do not get a vote in
    /// what colour the surface behind them was.</para>
    /// </remarks>
    public (MediaColor Background, MediaColor Text)? Card(WpfRect bubble, MediaColor text, bool fixedInk = false)
    {
        var rect = Clip(Round(bubble));
        if (rect.Width < 2 || rect.Height < 2) return null;
        if (Dominant(rect) is not { } background) return null;

        // One colour, so the text has nothing to straddle: the ratio the rest of the overlay has
        // always held a flat card to is the right one here.
        if (fixedInk) return (OverlayTextColor.EnsureContrast(background, text, OverlayTextColor.MinimumContrast), text);
        return (background, Legible([background], text, OverlayTextColor.MinimumContrast));
    }

    /// <summary>The most common colour in an area of the repair.</summary>
    private MediaColor? Dominant(Rectangle area)
    {
        var vote = new DominantColorVote();
        int step = Math.Max(1, (int)Math.Ceiling(Math.Sqrt((double)area.Width * area.Height / 4096)));
        for (int y = area.Y; y < area.Bottom; y += step)
        {
            for (int x = area.X; x < area.Right; x += step)
            {
                int i = (y * _width + x) * 3;
                vote.Add(_bgr[i + 2], _bgr[i + 1], _bgr[i]);
            }
        }
        return vote.Dominant();
    }

    /// <summary>
    /// The share of horizontally neighbouring pixels around a bubble that are exactly equal.
    /// Rendered interfaces are built from runs of identical pixels; cameras and 3D renderers do
    /// not produce two identical neighbours by accident.
    /// </summary>
    /// <remarks>
    /// <para>On the repair, and only where the bubble goes. On the repair because that is what the
    /// plate would be made of, and because the source glyphs are gone from it: antialiased text
    /// breaks up runs wherever it is drawn, which drags a flat button and a photograph toward the
    /// same number and was measured doing exactly that.</para>
    ///
    /// <para>Local because a page is not all one thing. A magazine-style web page is mostly crisp
    /// chrome with photographs set into it, and one number for the whole capture calls the page a
    /// photograph and then blurs its buttons — that is how a small pink tag came back as a pink
    /// glow.</para>
    /// </remarks>
    internal double Crispness(WpfRect area, double glyphHeight)
    {
        double reach = Math.Max(4, glyphHeight * NeighbourhoodGlyphs);
        var rect = Clip(Round(new WpfRect(
            area.X - reach, area.Y - reach, area.Width + reach * 2, area.Height + reach * 2)));
        if (rect.Width < 2 || rect.Height < 2) return 1;

        long same = 0, total = 0;
        for (int y = rect.Y; y < rect.Bottom; y++)
        {
            int row = y * _width * 3;
            for (int x = rect.X + 1; x < rect.Right; x++)
            {
                int a = row + x * 3, b = a - 3;
                if (Math.Abs(_bgr[a] - _bgr[b]) <= Smooth && Math.Abs(_bgr[a + 1] - _bgr[b + 1]) <= Smooth
                    && Math.Abs(_bgr[a + 2] - _bgr[b + 2]) <= Smooth) same++;
                total++;
            }
        }
        return total == 0 ? 1 : same / (double)total;
    }


    /// <summary>
    /// How much of the surface under a bubble is one or two flat colours, from 0 to 1. Measured
    /// on the repair before it is blurred, and inside the feather ring only.
    /// </summary>
    internal double Uniformity(WpfRect area, double glyphHeight)
    {
        var rect = Clip(Round(area));
        int margin = Math.Max(0, Math.Min((int)Math.Round(Feather(glyphHeight)),
            Math.Min(rect.Width, rect.Height) / 2 - 1));
        int left = rect.X + margin, top = rect.Y + margin;
        int right = rect.Right - margin, bottom = rect.Bottom - margin;
        if (right - left < 2 || bottom - top < 2) return 1;

        var counts = new Dictionary<int, int>();
        int total = 0;
        int step = Math.Max(1, (int)Math.Ceiling(Math.Sqrt((double)(right - left) * (bottom - top) / 4096)));
        for (int y = top; y < bottom; y += step)
        {
            for (int x = left; x < right; x += step)
            {
                int i = (y * _width + x) * 3;
                int key = ((_bgr[i + 2] >> 4) << 8) | ((_bgr[i + 1] >> 4) << 4) | (_bgr[i] >> 4);
                counts[key] = counts.GetValueOrDefault(key) + 1;
                total++;
            }
        }

        return total == 0 ? 1 : counts.Values.OrderByDescending(count => count).Take(2).Sum() / (double)total;
    }

    // Several rows of text can become a single short translation. A shallow paper
    // gradient then fits into just two colour bins, but a solid card would cover
    // a large area where its colour no longer matches either edge. Look for the
    // same gradual change across the width, never just a panel boundary.
    private bool PaperGradient(Rectangle rect, double writtenHeight, int ring)
    {
        rect.Inflate(-ring, -ring);
        if (rect.Height < 64 || rect.Width < 96 || rect.Height < 2 * writtenHeight) return false;

        const int rows = 13, columns = 21;
        Span<int> levels = stackalloc int[rows];
        Span<int> samples = stackalloc int[columns];
        for (int i = 0; i < rows; i++)
        {
            int y = rect.Y + (rect.Height - 1) * i / (rows - 1);
            for (int j = 0; j < columns; j++)
            {
                int x = rect.X + (rect.Width - 1) * j / (columns - 1);
                int p = (y * _width + x) * 3;
                int b = _bgr[p], g = _bgr[p + 1], r = _bgr[p + 2];
                samples[j] = (r + 2 * g + b) / 4;
            }
            samples.Sort();
            int middle = samples[columns / 2];
            if (samples[^3] - samples[2] > 10 || middle - samples[0] > 25 || samples[^1] - middle > 25)
                return false;
            if (middle < 170) return false;
            levels[i] = middle;
        }

        int span = Math.Abs(levels[^1] - levels[0]);
        if (span is < 10 or > 48) return false;
        int variation = 0, changes = 0;
        for (int i = 1; i < rows; i++)
        {
            int step = Math.Abs(levels[i] - levels[i - 1]);
            if (step * 2 > span) return false;
            if (step != 0) changes++;
            variation += step;
        }
        if (changes < 4 || variation > span + 4) return false;

        // Even a one-pixel divider can fall between all the samples. Check the
        // complete surface, except the outermost row and column when Fade
        // assigns them less than 1% opacity. A nearby outline can graze
        // those pixels when the rectangle is rounded out to whole pixels.
        int margin = Alpha(0, 0, rect.Width, rect.Height, ring) <= 2 ? ring - 1 : ring;
        rect.Inflate(margin, margin);
        for (int y = rect.Top; y < rect.Bottom; y++)
        {
            int p = (y * _width + rect.X) * 3;
            for (int x = rect.Left; x < rect.Right; x++, p += 3)
            {
                int b = _bgr[p], g = _bgr[p + 1], r = _bgr[p + 2];
                if (Math.Min(b, Math.Min(g, r)) < 155 || Math.Max(Math.Abs(b - g), Math.Abs(r - g)) > 44)
                    return false;
                if (x > rect.Left && Edge(p, p - 3) || y > rect.Top && Edge(p, p - _width * 3)) return false;
            }
        }
        return true;

        bool Edge(int a, int b) =>
            Math.Abs(_bgr[a] - _bgr[b]) > 36 || Math.Abs(_bgr[a + 1] - _bgr[b + 1]) > 36 ||
            Math.Abs(_bgr[a + 2] - _bgr[b + 2]) > 36;
    }

    /// <summary>
    /// The brush for one bubble. <paramref name="area"/> is the bubble already grown by
    /// <see cref="Feather"/> on every side, in the captured frame's own pixels.
    /// </summary>
    /// <param name="text">
    /// The colour the capture was read as having been written in. It is a starting point: what
    /// comes back may be lighter or darker, because it was chosen against the ring around the
    /// source line and this plate is a different surface.
    /// </param>
    /// <param name="writtenHeight">
    /// How tall the translation itself will be inside the bubble, in captured pixels. A bubble is
    /// taller than its text, and what sits in the empty part has no say in whether the text can be
    /// read: a subtitle line over a dark scrim used to be darkened further because the bright
    /// scenery above and below the line was being counted as background for it.
    /// </param>
    /// <param name="shape">
    /// The bubble's own outline, as polygons in the captured frame's pixels, for a bubble that is
    /// not the upright rectangle inside <paramref name="area"/> — a group off a tilted card (see
    /// <see cref="Ocr.TiltedText"/>). The plate then fades out over the feather beyond that outline
    /// rather than beyond the rectangle, and only what lies inside it chooses the text colour. Null
    /// for every other bubble, which is made exactly as before.
    /// </param>
    /// <param name="fixedInk">
    /// A refresh updates only the brush on the existing surface. Keep its shape and the text
    /// colour already on screen even when the new frame would have called for a flat card.
    /// </param>
    public CaptureBubblePlate? Plate(
        WpfRect area, MediaColor wash, MediaColor text, double glyphHeight, double writtenHeight,
        IReadOnlyList<System.Windows.Point[]>? shape = null, bool fixedInk = false)
    {
        var requested = Round(area);
        if (requested.Width < 2 || requested.Height < 2) return null;
        var rect = Clip(requested);
        if (rect.Width < 2 || rect.Height < 2) return null;

        // Nothing beats a flat card on a surface that really is flat, and on a sharp one a plate
        // is worse than nothing. Null hands the caller back to the card it drew before.
        bool gradient = false;
        if (!fixedInk)
        {
            double flat = Crispness(area, glyphHeight) >= SharpNeighbourhood ? SharpFlatShare : SoftFlatShare;
            if (Uniformity(area, glyphHeight) >= flat)
            {
                if (shape is not null || rect != requested ||
                    !PaperGradient(rect, writtenHeight, (int)Math.Round(Feather(glyphHeight)))) return null;
                gradient = true;
            }
        }

        double sigma = Math.Clamp(glyphHeight * BlurFactor, 1, gradient ? 4 : 16);
        int pad = (int)Math.Ceiling(sigma * 3);
        var work = Clip(new Rectangle(rect.X - pad, rect.Y - pad, rect.Width + pad * 2, rect.Height + pad * 2));

        try
        {
            using var source = Read(work);
            using var blurred = Filters.GaussianBlur(source, sigma);

            // Padded back out to the size that was asked for. A bubble at the edge of the
            // selection has part of its plate outside the capture, and the brush is stretched onto
            // the element it fills: an image returned short would stretch the opaque middle off
            // the text and squash the ramp that is the whole point of the extra margin.
            using var cropped = new ImageBuffer(blurred,
                new Rectangle(rect.X - work.X, rect.Y - work.Y, rect.Width, rect.Height));
            using var plate = Channels.PadReplicate(cropped,
                rect.Y - requested.Y, requested.Bottom - rect.Bottom,
                rect.X - requested.X, requested.Right - rect.Right);
            if (!gradient && WashOpacity > 0)
            {
                using var tint = ImageBuffer.Solid(plate.Size, wash.B, wash.G, wash.R);
                Arithmetic.AddWeighted(plate, 1 - WashOpacity, tint, WashOpacity, 0, plate);
            }

            // Move the text before moving the plate. Lightening or darkening one colour costs
            // the picture nothing; washing the whole plate toward black or white costs exactly
            // what this class exists to preserve, so it is the fallback and not the first answer.
            int ring = (int)Math.Round(Feather(glyphHeight));
            var palette = shape is null
                ? Palette(plate, ring, Math.Max(ring, (int)Math.Round((plate.Height - writtenHeight) / 2)))
                : ShapePalette(plate, requested.X, requested.Y, shape);

            var legible = fixedInk ? text : Legible(palette, text, ComfortableContrast);
            if (!Clears(palette, legible, Colors.Black, 0, PlateContrast))
            {
                // No one colour reads everywhere on this plate — a subtitle crossing a white shirt
                // and the dark scene behind it has no such colour. Narrow what the plate spans,
                // then choose the text again on what the plate has become. Choosing once, before
                // the move, is what left white subtitles rewritten in the grey that was the best
                // compromise on the old plate and is merely legible on the new one.
                //
                // Toward the plate's own dominant colour rather than toward black or white: any
                // single target narrows the span equally well — that is all the move is for — and
                // this one is a colour the picture already holds, so a scene keeps its cast instead
                // of growing a grey scrim.
                //
                // Its lightness, though, is moved clear of the text first. A dominant colour that
                // sits at the text's own lightness narrows the plate onto the one place the text
                // cannot be read, and the answer then is to flip the text — which is how a white
                // subtitle came back black. Hue and saturation are what carry the scene; lightness
                // is what carries the reading.
                var target = OverlayTextColor.EnsureContrast(Dominant(palette), text, ComfortableContrast);
                double lift = Lift(palette, text, target);

                using var solid = ImageBuffer.Solid(plate.Size, target.B, target.G, target.R);
                Arithmetic.AddWeighted(plate, 1 - lift, solid, lift, 0, plate);
                if (!fixedInk)
                    legible = Legible([.. palette.Select(colour => Mix(colour, target, lift))],
                        text, ComfortableContrast);
            }

            var faded = shape is null
                ? Fade(plate, Feather(glyphHeight))
                : Fade(plate, Feather(glyphHeight), requested.X, requested.Y, shape);
            var brush = new ImageBrush(faded) { Stretch = Stretch.Fill };
            brush.Freeze();
            return new CaptureBubblePlate(brush, legible);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The colours the plate is made of, shrunk down. The plate has already been blurred, so it
    /// carries no detail for the shrink to lose, and reading every pixel of every bubble — several
    /// times over, for the searches below — costs far more than the answer is worth.
    /// </summary>
    /// <param name="insetX">
    /// The feather ring, left out. Nothing is written on it — the text element keeps the bubble's
    /// own size while the plate is grown by exactly this much — so a dark corner out there has no
    /// business darkening the whole plate to stay legible under text that is not on it.
    /// </param>
    /// <param name="insetY">The same, plus the empty part of a bubble above and below its text.</param>
    private static unsafe MediaColor[] Palette(ImageBuffer plate, int insetX, int insetY)
    {
        int marginX = Math.Max(0, Math.Min(insetX, plate.Width / 2 - 1));
        int marginY = Math.Max(0, Math.Min(insetY, plate.Height / 2 - 1));
        using var written = marginX > 0 || marginY > 0
            ? new ImageBuffer(plate, new Rectangle(marginX, marginY,
                plate.Width - marginX * 2, plate.Height - marginY * 2))
            : plate.Clone();
        // Nearest, not area: this palette exists to find the part of the plate the text reads
        // worst on, and averaging neighbours together is precisely how an extreme goes missing.
        using var sample = Resize.To(written, new Size(
            Math.Clamp(written.Width / 6, 12, 48), Math.Clamp(written.Height / 4, 6, 16)),
            Interpolation.Nearest);

        var colours = new MediaColor[sample.Height * sample.Width];
        for (int y = 0; y < sample.Height; y++)
        {
            byte* row = sample.Row(y);
            for (int x = 0; x < sample.Width; x++)
                colours[y * sample.Width + x] = MediaColor.FromRgb(row[x * 3 + 2], row[x * 3 + 1], row[x * 3]);
        }
        return colours;
    }

    /// <summary>
    /// The colours of the part of the plate inside <paramref name="shape"/>, which is where the
    /// text is written. <paramref name="left"/> and <paramref name="top"/> are where the plate's
    /// first pixel lies in the frame.
    /// </summary>
    private static unsafe MediaColor[] ShapePalette(
        ImageBuffer plate, int left, int top, IReadOnlyList<System.Windows.Point[]> shape)
    {
        int stepX = Math.Max(1, plate.Width / 48);
        int stepY = Math.Max(1, plate.Height / 16);
        var colours = new List<MediaColor>();
        for (int y = stepY / 2; y < plate.Height; y += stepY)
        {
            byte* row = plate.Row(y);
            for (int x = stepX / 2; x < plate.Width; x += stepX)
            {
                if (!shape.Any(polygon => Ocr.TiltedText.Inside(polygon, left + x + .5, top + y + .5))) continue;
                colours.Add(MediaColor.FromRgb(row[x * 3 + 2], row[x * 3 + 1], row[x * 3]));
            }
        }
        // A shape too thin for the grid to land in: the whole plate, rather than nothing.
        return colours.Count > 0 ? [.. colours] : Palette(plate, 0, 0);
    }

    /// <summary>
    /// The nearest colour to <paramref name="text"/> that can be read everywhere on this plate.
    /// </summary>
    /// <remarks>
    /// Lightness only — <see cref="OverlayTextColor.EnsureContrast"/> keeps the hue, which is the
    /// part that came from the original and the part worth keeping. It answers for one background
    /// at a time, so it is pointed at whichever part of the plate the text reads worst on and run
    /// again if fixing that one broke another; a plate holding both very dark and very light areas
    /// has no answer at all, and then the plate itself has to give way.
    /// </remarks>
    private static MediaColor Legible(MediaColor[] palette, MediaColor text, double target)
    {
        var best = text;
        for (int round = 0; round < 4; round++)
        {
            if (Clears(palette, best, Colors.Black, 0, target)) return best;
            var worst = palette.MinBy(colour => OverlayTextColor.ContrastRatio(best, colour));
            var next = OverlayTextColor.EnsureContrast(best, worst, target);
            if (next == best) break;
            best = next;
        }
        return best;
    }

    /// <summary>
    /// How far the plate has to move toward <paramref name="target"/> before every part of it
    /// clears <see cref="PlateContrast"/> against the text. Only reached when no text colour could.
    /// </summary>
    /// <remarks>
    /// Stepped rather than bisected. Moving toward black or white only ever helps, so the smallest
    /// amount that works could be found by halving; moving toward a colour out of the middle of the
    /// plate does not, because a part of the plate can pass the text on the way. The full move
    /// always works — it leaves one colour, and one colour always has a legible text — so the scan
    /// ends there.
    /// </remarks>
    private static double Lift(MediaColor[] palette, MediaColor text, MediaColor target)
    {
        const int steps = 16;
        for (int i = 1; i < steps; i++)
        {
            double amount = i / (double)steps;
            if (Clears(palette, text, target, amount, PlateContrast * LiftMargin)) return amount;
        }
        return 1;
    }

    /// <summary>The most common colour among a plate's sampled colours.</summary>
    private static MediaColor Dominant(MediaColor[] palette)
    {
        var vote = new DominantColorVote();
        foreach (var colour in palette) vote.Add(colour.R, colour.G, colour.B);
        return vote.Dominant() ?? Colors.Black;
    }

    private static bool Clears(
        MediaColor[] palette, MediaColor text, MediaColor target, double amount, double ratio) =>
        palette.All(colour => OverlayTextColor.ContrastRatio(text, Mix(colour, target, amount)) >= ratio);

    private static MediaColor Mix(MediaColor from, MediaColor to, double amount) => MediaColor.FromRgb(
        (byte)Math.Round(from.R + (to.R - from.R) * amount),
        (byte)Math.Round(from.G + (to.G - from.G) * amount),
        (byte)Math.Round(from.B + (to.B - from.B) * amount));

    /// <summary>The plate as a bitmap whose outermost <paramref name="feather"/> pixels fade out.</summary>
    private static unsafe BitmapSource Fade(ImageBuffer plate, double feather)
    {
        int width = plate.Width;
        int height = plate.Height;
        int ramp = (int)Math.Round(feather);
        var pixels = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            byte* row = plate.Row(y);
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                pixels[i] = row[x * 3];
                pixels[i + 1] = row[x * 3 + 1];
                pixels[i + 2] = row[x * 3 + 2];
                pixels[i + 3] = Alpha(x, y, width, height, ramp);
            }
        }

        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    /// <summary>
    /// The plate as a bitmap that is opaque inside <paramref name="shape"/> and fades out over
    /// <paramref name="feather"/> pixels beyond it, by the same smoothstep as the rectangular one.
    /// </summary>
    private static unsafe BitmapSource Fade(
        ImageBuffer plate, double feather, int left, int top, IReadOnlyList<System.Windows.Point[]> shape)
    {
        int width = plate.Width;
        int height = plate.Height;
        var pixels = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            byte* row = plate.Row(y);
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                pixels[i] = row[x * 3];
                pixels[i + 1] = row[x * 3 + 1];
                pixels[i + 2] = row[x * 3 + 2];
                double depth = shape.Max(polygon => Ocr.TiltedText.Depth(polygon, left + x + .5, top + y + .5));
                pixels[i + 3] = depth >= 0 ? (byte)255
                    : feather <= 0 || -depth >= feather ? (byte)0
                    : Smoothstep((feather + depth) / feather);
            }
        }

        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    private static byte Smoothstep(double t) => (byte)Math.Round(255 * t * t * (3 - 2 * t));

    /// <summary>
    /// Smoothstep rather than a straight ramp: a linear fade leaves a visible crease where it
    /// meets the opaque middle, which is the very line this exists to remove.
    /// </summary>
    private static byte Alpha(int x, int y, int width, int height, int ramp)
    {
        if (ramp <= 0) return 255;
        int edge = Math.Min(Math.Min(x, width - 1 - x), Math.Min(y, height - 1 - y));
        if (edge >= ramp) return 255;
        double t = (edge + 0.5) / ramp;
        return (byte)Math.Round(255 * t * t * (3 - 2 * t));
    }

    /// <summary>The requested area on the pixel grid, whether or not the capture reaches it.</summary>
    private static Rectangle Round(WpfRect area)
    {
        if (!double.IsFinite(area.X + area.Y + area.Width + area.Height)
            || Math.Abs(area.X) > 1e6 || Math.Abs(area.Y) > 1e6
            || area.Width > 1e6 || area.Height > 1e6) return default;
        int left = (int)Math.Floor(area.X);
        int top = (int)Math.Floor(area.Y);
        return new Rectangle(left, top,
            (int)Math.Ceiling(area.Right) - left, (int)Math.Ceiling(area.Bottom) - top);
    }

    private Rectangle Clip(Rectangle area)
    {
        int left = Math.Clamp(area.X, 0, _width);
        int top = Math.Clamp(area.Y, 0, _height);
        return new Rectangle(left, top,
            Math.Clamp(area.Right, left, _width) - left,
            Math.Clamp(area.Bottom, top, _height) - top);
    }

    private ImageBuffer Read(Rectangle area)
    {
        var image = ImageBuffer.Uninitialized(area.Width, area.Height, PixelType.U8C3);
        int stride = _width * 3;
        for (int y = 0; y < area.Height; y++)
            _bgr.AsSpan((area.Y + y) * stride + area.X * 3, area.Width * 3).CopyTo(image.RowSpan(y));
        return image;
    }
}
