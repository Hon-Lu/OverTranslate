using System.Drawing;
using OverTranslate.Services;
using Xunit;

namespace OverTranslate.Tests;

public class SourceTextColorSamplerTests
{
    // A faint scan has many grey edges around a few darker stroke centres. A uniform grey
    // caption, or one black mark next to it, must not be taken for the same thing.
    private static Bitmap SoftText(Color ink, Color? core = null, Color? paper = null)
    {
        var frame = new Bitmap(104, 128);
        using var g = Graphics.FromImage(frame);
        g.Clear(paper ?? Color.White);
        using var edge = new SolidBrush(ink);
        using var centre = new SolidBrush(core ?? Color.Transparent);
        for (int x = 22; x < 90; x += 18)
        for (int y = 20; y < 110; y += 12)
        {
            g.FillRectangle(edge, x, y, 10, 5);
            if (core != null) g.FillRectangle(centre, x + 2, y + 2, 6, 1);
        }
        return frame;
    }

    private static readonly System.Windows.Rect TextBoxBounds = new(16, 16, 72, 96);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UprightText_RecoversDarkInkFromSoftStrokesOnWhite(bool vertical)
    {
        using var frame = SoftText(Color.FromArgb(80, 80, 80), Color.FromArgb(28, 28, 28));
        var expected = System.Windows.Media.Color.FromRgb(28, 28, 28);
        for (int dy = 0; dy <= 1; dy++)
        for (int dx = 0; dx <= 1; dx++)
        {
            var box = System.Windows.Rect.Offset(TextBoxBounds, dx, dy);
            var capture = SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, box, vertical: vertical);
            Assert.Equal(expected, capture.Text);
            Assert.Equal(System.Windows.Media.Colors.White, capture.Background);
            Assert.Null(capture.Outline);
            Assert.Equal(expected, Services.Realtime.RealtimeNaturalBackground.SampleTextColor(
                frame, box, System.Windows.Media.Colors.Magenta));
        }
    }

    [Fact]
    public void TiltedText_KeepsTheOriginalSamplingOnBothPaths()
    {
        using var frame = SoftText(Color.FromArgb(80, 80, 80), Color.FromArgb(28, 28, 28));
        var capture = SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, TextBoxBounds, tilted: true);
        Assert.Equal(111, capture.Text.G);
        Assert.Equal(capture.Text, Services.Realtime.RealtimeNaturalBackground.SampleTextColor(
            frame, TextBoxBounds, System.Windows.Media.Colors.Magenta, tilted: true));
    }

    [Fact]
    public void TintedPaper_KeepsTheOriginalSamplingOnBothPaths()
    {
        using var frame = SoftText(Color.FromArgb(80, 80, 80), Color.FromArgb(28, 28, 28),
            Color.FromArgb(255, 232, 232));
        var capture = SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, TextBoxBounds);
        Assert.Equal(111, capture.Text.G);
        Assert.Equal(capture.Text, Services.Realtime.RealtimeNaturalBackground.SampleTextColor(
            frame, TextBoxBounds, System.Windows.Media.Colors.Magenta));
    }

    [Fact]
    public void DarkMarksBetweenGreyLines_AreNotTheStrokeCentres()
    {
        using var frame = SoftText(Color.FromArgb(80, 80, 80));
        using (var g = Graphics.FromImage(frame))
        {
            for (int y = 20; y < 110; y += 12)
            for (int x = 22; x < 90; x += 18)
                g.FillRectangle(Brushes.Black, x, y + 7, 5, 2);
        }
        var caption = SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, TextBoxBounds, vertical: true);
        Assert.Equal(111, caption.Text.G);
    }

    [Fact]
    public void DarkInkInOneRow_CannotMakeUnrelatedDotsInOtherRowsCountAsInk()
    {
        using var frame = SoftText(Color.FromArgb(80, 80, 80));
        using (var g = Graphics.FromImage(frame))
        using (var core = new SolidBrush(Color.FromArgb(28, 28, 28)))
        {
            for (int x = 22; x < 90; x += 18)
            for (int y = 20; y < 110; y += 12)
            {
                if (y < 56) g.FillRectangle(core, x + 2, y + 2, 6, 1);
                else g.FillRectangle(Brushes.Black, x + 2, y + 7, 3, 1);
            }
        }

        var caption = SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, TextBoxBounds);
        Assert.Equal(111, caption.Text.G);
        Assert.Equal(caption.Text, Services.Realtime.RealtimeNaturalBackground.SampleTextColor(
            frame, TextBoxBounds, System.Windows.Media.Colors.Magenta));
    }

    [Fact]
    public void Horizontal_UsesTheWhiteGapBetweenLinesEvenWithADarkSurround()
    {
        using var frame = SoftText(Color.FromArgb(80, 80, 80), Color.FromArgb(28, 28, 28));
        using (var g = Graphics.FromImage(frame))
        {
            g.ExcludeClip(new Rectangle(16, 16, 72, 96));
            g.FillRectangle(Brushes.Black, 0, 0, frame.Width, frame.Height);
        }
        var lines = Enumerable.Range(0, 8)
            .Select(i => new System.Windows.Rect(16, 20 + 12 * i, 72, 5))
            .ToArray();

        var result = SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, TextBoxBounds, lines);
        Assert.Equal(System.Windows.Media.Colors.White, result.Background);
        Assert.Equal(28, result.Text.G);
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(16, 16, 14, 14)]
    [InlineData(49, 58, 10, 12)]
    [InlineData(51, 16, 2, 96)]
    public void Vertical_KeepsGreyTypeEvenNextToADarkMark(int x, int y, int width, int height)
    {
        using var frame = SoftText(Color.FromArgb(80, 80, 80));
        if (width > 0)
        {
            using var g = Graphics.FromImage(frame);
            g.FillRectangle(Brushes.Black, x, y, width, height);
        }

        for (int dx = -1; dx <= 1; dx++)
        {
            var box = System.Windows.Rect.Offset(TextBoxBounds, dx, 0);
            var capture = SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, box, vertical: true);
            Assert.Equal(111, capture.Text.G);
        }
    }

    [Theory]
    [InlineData(100, 60, 32, 28, 28, 28)]
    [InlineData(80, 80, 80, 6, 12, 40)]
    [InlineData(80, 80, 80, 40, 0, 8)]
    public void Vertical_DoesNotTurnColouredStrokesIntoBlackInk(int r, int g, int b, int cr, int cg, int cb)
    {
        using var frame = SoftText(Color.FromArgb(r, g, b), Color.FromArgb(cr, cg, cb));
        var capture = SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, TextBoxBounds, vertical: true);
        Assert.Equal(SourceTextColorSampler.ForCaptureOverlayWithOutline(frame, TextBoxBounds, tilted: true), capture);
        Assert.Equal(capture.Text, Services.Realtime.RealtimeNaturalBackground.SampleTextColor(
            frame, TextBoxBounds, System.Windows.Media.Colors.Magenta));
    }

    [Fact]
    public void Sample_ReadsTheRingAroundTheBoxAsBackgroundAndTheMajorityGlyphColourInside()
    {
        using var frame = new Bitmap(80, 40);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.FromArgb(255, 24, 28, 34));
            g.FillRectangle(Brushes.White, 20, 12, 30, 12);
            using var highlight = new SolidBrush(Color.FromArgb(255, 255, 220, 0));
            g.FillRectangle(highlight, 50, 12, 10, 12);
        }

        var sample = SourceTextColorSampler.Sample(frame, new System.Windows.Rect(20, 12, 40, 12));

        Assert.NotNull(sample);
        Assert.Equal(System.Windows.Media.Color.FromRgb(24, 28, 34), sample!.Value.Background);
        Assert.Equal(System.Windows.Media.Color.FromRgb(255, 255, 255), sample.Value.Text);
    }

    [Fact]
    public void Sample_HasNoTextColourWhenNothingInsideStandsOutFromTheBackground()
    {
        using var frame = new Bitmap(80, 40);
        using (var g = Graphics.FromImage(frame))
            g.Clear(Color.FromArgb(255, 120, 120, 120));

        var sample = SourceTextColorSampler.Sample(frame, new System.Windows.Rect(20, 12, 40, 12));

        Assert.NotNull(sample);
        Assert.Null(sample!.Value.Text);
    }

    [Fact]
    public void Sample_IsNullForABoxOutsideTheFrame()
    {
        using var frame = new Bitmap(80, 40);

        Assert.Null(SourceTextColorSampler.Sample(frame, new System.Windows.Rect(100, 50, 20, 10)));
    }

    [Fact]
    public void ForCaptureOverlay_KeepsWhiteCaptionOnAPaleCardLegible()
    {
        using var frame = new Bitmap(120, 60);
        using (var g = Graphics.FromImage(frame))
        {
            g.Clear(Color.FromArgb(255, 0xC8, 0xC8, 0xC8));
            g.FillRectangle(Brushes.White, 30, 20, 60, 16);
        }

        var (background, text) = SourceTextColorSampler.ForCaptureOverlay(
            frame, new System.Windows.Rect(30, 20, 60, 16));

        Assert.Equal(System.Windows.Media.Color.FromRgb(0xC8, 0xC8, 0xC8), background);
        Assert.True(OverlayTextColor.ContrastRatio(text, background) >= OverlayTextColor.MinimumContrast);
    }

    [Fact]
    public void ForCaptureOverlay_FallsBackToBlackOnWhiteWhenTheBoxIsOutsideTheFrame()
    {
        using var frame = new Bitmap(80, 40);

        var (background, text) = SourceTextColorSampler.ForCaptureOverlay(
            frame, new System.Windows.Rect(100, 50, 20, 10));

        Assert.Equal(System.Windows.Media.Colors.White, background);
        Assert.Equal(System.Windows.Media.Color.FromRgb(0, 0, 0), text);
    }
}
