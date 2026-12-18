using System.Drawing;
using System.Drawing.Drawing2D;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using WpfRect = System.Windows.Rect;
using MediaColors = System.Windows.Media.Colors;

namespace OverTranslate.Tests;

public class MixedBackgroundOutlineTests
{
    private static readonly WpfRect Bounds = new(20, 22, 210, 40);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutlineCrossingLightAndDark_KeepsTheInkAndItsEdge(bool lightInk)
    {
        using var frame = Caption(lightInk, outlined: true, split: true);

        foreach (int shift in new[] { -1, 0, 1 })
        {
            var area = Bounds;
            area.Offset(shift, shift);
            var sampled = RealtimeNaturalBackground.SampleText(frame, area, MediaColors.Lime);

            Assert.True(lightInk ? sampled.Text.R > 220 : sampled.Text.R < 35, $"text {sampled.Text}");
            Assert.True(lightInk ? sampled.Outline?.R < 35 : sampled.Outline?.R > 220, $"outline {sampled.Outline}");
        }
    }

    [Fact]
    public void SlantedCaptionOnAGradient_DoesNotReadTheDarkSurfaceAsTheInk()
    {
        using var frame = Caption(lightInk: false, outlined: true, gradient: true);
        var area = new WpfRect(28, 30, 186, 24);

        var sampled = RealtimeNaturalBackground.SampleText(frame, area, MediaColors.Lime);

        Assert.True(sampled.Text.R < 35 && sampled.Text.B < 35, $"text {sampled.Text}");
        Assert.True(sampled.Outline?.R > 220, $"outline {sampled.Outline}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrdinaryInkOnASolidSurface_DoesNotGainAnOutline(bool lightInk)
    {
        using var frame = Caption(lightInk, outlined: false);
        var sampled = RealtimeNaturalBackground.SampleText(frame, Bounds, MediaColors.Lime);

        Assert.True(lightInk ? sampled.Text.R > 220 : sampled.Text.R < 35, $"text {sampled.Text}");
        Assert.Null(sampled.Outline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Capture_WithAnOutline_UsesTheSameCardAndReadsAgainstTheRim(bool lightInk)
    {
        using var frame = Caption(lightInk, outlined: true, split: true);
        var (card, _) = SourceTextColorSampler.ForCaptureOverlay(frame, Bounds);
        var (surface, text, outline) = SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, Bounds);

        Assert.Equal(card, surface);
        Assert.True(lightInk ? text.R > 220 : text.R < 35, $"text {text}");
        Assert.True(lightInk ? outline?.R < 35 : outline?.R > 220, $"outline {outline}");
        Assert.True(OverlayTextColor.ContrastRatio(text, outline!.Value) >= OverlayTextColor.MinimumContrast);
    }

    [Fact]
    public void Capture_WithoutAnOutline_UsesTheOriginalCardAndText()
    {
        using var frame = Caption(lightInk: false, outlined: false);
        var (card, text) = SourceTextColorSampler.ForCaptureOverlay(frame, Bounds);
        var sampled = SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, Bounds);

        Assert.Equal(card, sampled.Background);
        Assert.Equal(text, sampled.Text);
        Assert.Null(sampled.Outline);
    }

    [Fact]
    public void FlatSelectionStripe_NearbyPanelEdgeIsNotAGlyphOutline()
    {
        // A dark strip just above the ink looks like a return to black in one direction.
        // A real rim follows the sides of the strokes too.
        using var frame = new Bitmap(260, 84);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.Black);
            g.FillRectangle(Brushes.White, 0, 26, frame.Width, 48);
            for (int x = 32; x < 220; x += 15)
                g.FillRectangle(Brushes.Black, x, 29, 3, 23);
        }

        var sample = SourceTextColorSampler.Sample(frame, Bounds);

        Assert.True(sample?.Text?.R < 35, $"text {sample?.Text}");
        Assert.Null(sample?.Outline);
    }

    internal static Bitmap Caption(bool lightInk, bool outlined, bool split = false, bool gradient = false)
    {
        var frame = new Bitmap(260, 84);
        var edge = lightInk ? Color.Black : Color.White;
        using var g = Graphics.FromImage(frame);
        g.Clear(edge);
        if (split)
            g.FillRectangle(lightInk ? Brushes.White : Brushes.Black, 0, 0, 108, frame.Height);
        if (gradient)
        {
            using var fill = new LinearGradientBrush(new Rectangle(0, 0, frame.Width, frame.Height),
                Color.FromArgb(99, 71, 101), Color.FromArgb(30, 29, 48), 0f);
            g.FillRectangle(fill, 0, 0, frame.Width, frame.Height);
            g.TranslateTransform(0, 6);
            g.RotateTransform(-3);
        }
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = new GraphicsPath();
        using var family = new FontFamily("Arial");
        path.AddString("Beyond the hill", family, (int)FontStyle.Italic, 30, new PointF(23, 23), StringFormat.GenericTypographic);
        if (outlined)
        {
            using var pen = new Pen(edge, 6) { LineJoin = LineJoin.Round };
            g.DrawPath(pen, path);
        }
        g.FillPath(lightInk ? Brushes.White : Brushes.Black, path);
        return frame;
    }
}
