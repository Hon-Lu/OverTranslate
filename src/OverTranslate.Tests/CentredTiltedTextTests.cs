using System.Windows;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class CentredTiltedTextTests
{
    // A centred aside on dark artwork. Its first two letters sat left of the next
    // line's start, and the margin used on tilted comment cards cut both off.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothOverlaysCoverTheStartOfTheLongerLine(bool screenshot)
    {
        var lines = new List<OcrTextBlock>
        {
            TiltedLayoutTests.Rotated("fully recovered, and", 576, 634.5, 276.46, 45, -3.32),
            TiltedLayoutTests.Rotated("now assassins...", 579, 668.5, 222.44, 37, -3.61),
        };
        var group = Assert.Single(screenshot
            ? OcrService.GroupScreenshot(null, lines, GroupingProfile.General)
            : OcrService.GroupRealtime(lines, 813, RealtimeBlockMode.Auto));
        var tilt = Assert.IsType<TiltedText>(group.Tilt);
        Assert.True(TiltedText.Inside(tilt.Outline, 446, 644));
        Assert.True(TiltedText.Inside(tilt.EraseQuads[0], 446, 644));

        using var frame = new System.Drawing.Bitmap(790, 813);
        using (var g = System.Drawing.Graphics.FromImage(frame))
        {
            g.Clear(System.Drawing.Color.FromArgb(50, 45, 65));
            for (int x = 450; x < 704; x += 14)
            {
                float y = 642 - (x - 450) * 0.058f;
                g.FillRectangle(System.Drawing.Brushes.White, x - 4, y - 10, 8, 20);
                g.FillRectangle(System.Drawing.Brushes.Black, x - 2, y - 8, 4, 16);
            }
            g.FillRectangle(System.Drawing.Brushes.White, 421, 633, 5, 23);
        }
        var block = new TranslatedBlock(group.Text, "一行", group.Bounds, group.Lines, group.RenderGlyphHeight)
        {
            Tilt = tilt,
        };
        using var repaired = RealtimeCpuBackground.Repair(frame, [block]);
        Assert.True(repaired.GetPixel(446, 644).R < 120);
        Assert.Equal(frame.GetPixel(423, 644), repaired.GetPixel(423, 644));
    }

    [Theory]
    [InlineData(-22, 0)]
    [InlineData(-8, 1)]
    [InlineData(8, 0)]
    [InlineData(22, 1)]
    public void ALongerLineCanComeFirstOrLast(double degrees, int longest)
    {
        double radians = degrees * Math.PI / 180;
        var along = new Vector(Math.Cos(radians), Math.Sin(radians));
        var across = new Vector(-along.Y, along.X);
        var origin = new Point(180, 120);
        var lines = new List<OcrTextBlock>();
        for (int i = 0; i < 2; i++)
        {
            var middle = origin + across * (34 * i);
            lines.Add(TiltedLayoutTests.Rotated(i == longest ? "fully recovered, and" : "now assassins...",
                middle.X, middle.Y, i == longest ? 276 : 222, 39, degrees));
        }
        var group = Assert.Single(OcrService.GroupRealtime(lines, 360, RealtimeBlockMode.Subtitle));
        var tilt = Assert.IsType<TiltedText>(group.Tilt);
        var start = origin + across * (34 * longest) - along * 130;
        Assert.True(TiltedText.Inside(tilt.Outline, start.X, start.Y));
        Assert.Contains(tilt.EraseQuads, quad => TiltedText.Inside(quad, start.X, start.Y));
    }

    [Fact]
    public void AShortFirstLineCanShareTheCentreWithoutVotingOnTheAngle()
    {
        var lines = new List<OcrTextBlock>
        {
            TiltedLayoutTests.Rotated("I'm not even", 573.5, 603, 183.13, 48, -2.19),
            TiltedLayoutTests.Rotated("fully recovered, and", 575.5, 634, 283.7, 49, -4.04),
            TiltedLayoutTests.Rotated("now assassins...", 576, 669.5, 229.4, 43, -3.49),
        };
        var group = Assert.Single(OcrService.GroupRealtime(lines, 813, RealtimeBlockMode.Auto));
        var tilt = Assert.IsType<TiltedText>(group.Tilt);
        Assert.Equal(3, tilt.LineQuads.Count);
        Assert.True(TiltedText.Inside(tilt.EraseQuads[1], 446, 644));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(-30)]
    public void ADetectorOvershootingOneSideOfACardStillStopsAtTheMargin(double degrees)
    {
        var lines = new List<OcrTextBlock>
        {
            TiltedLayoutTests.Sloped("IF YOU'D SEEN HIM IN PERSON EVEN", 50, 240, 385, 32, degrees),
            TiltedLayoutTests.Sloped("ONCE, YOU'D NEVER SAY THAT LOL", 80, 261, 340, 32, degrees),
        };
        var level = TiltedLayout.Straighten(lines);
        var tilt = Assert.IsType<TiltedText>(TiltedText.From(level.SelectMany(line => line.TiltedLines!).ToList()));
        Assert.All(tilt.EraseQuads, quad => Assert.All(quad, p => Assert.True(tilt.ToLevel(p).X >= tilt.Box.Left)));
        var second = level[1].TiltedLines!.Single();
        var margin = tilt.ToLevel(second.Centre).X - second.Level.Width / 2;
        Assert.Equal(margin, tilt.Box.Left, precision: 4);
    }
}
