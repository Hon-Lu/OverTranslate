using System.Windows;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class RealtimeComicGroupingTests
{
    private static OcrTextBlock Line(string text, int centre, int top, int width, int height = 20)
    {
        var box = new Rect(centre - width * .5, top, width, height);
        return new(text, box, RenderGlyphHeight: height * .65, Confidence: .98,
            LayoutBounds: box, LayoutScript: LayoutScriptDetection.For(text));
    }

    private static IEnumerable<ResolvedProfile> Modes() =>
        [ResolvedProfile.Standard, ResolvedProfile.Subtitle, ResolvedProfile.Subtitle with { Merge = RealtimeMerge.Merged }];

    // The middle rows are inside the normal same-line gap. Neither speaker has
    // an outline of their own. Each column has a different number of lines.
    [Theory]
    [InlineData(17)]
    [InlineData(22)]
    [InlineData(26)]
    public void NeighbouringColumnsAreReadDownEachSentence(int pitch)
    {
        OcrTextBlock[] left =
        [
            Line("I", 85, 40, 9),
            Line("CAN SEE", 80, 40 + pitch, 82),
            Line("THE LITTLE", 84, 40 + pitch * 2, 104),
            Line("BLUE KITE", 79, 40 + pitch * 3, 94),
            Line("NOW!", 81, 40 + pitch * 4, 49),
        ];
        OcrTextBlock[] right =
        [
            Line("DO", 178, 42, 27),
            Line("YOU SEE", 183, 42 + pitch, 83),
            Line("A", 178, 42 + pitch * 2, 10),
            Line("BRIGHT", 181, 42 + pitch * 3, 72),
            Line("YELLOW", 185, 42 + pitch * 4, 75),
            Line("ONE TOO?", 180, 42 + pitch * 5, 91),
        ];
        List<OcrTextBlock> frame = [.. right.Reverse(), .. left.Reverse()];
        foreach (var mode in Modes())
        {
            var output = OcrService.GroupRealtime(frame, 320, mode);
            var groups = RealtimeTranslationSession.RejectShortReadings(output, 1, mode.ConfidenceFloor);
            Assert.Equal(["I CAN SEE THE LITTLE BLUE KITE NOW!", "DO YOU SEE A BRIGHT YELLOW ONE TOO?"],
                groups.Select(g => g.Text));
            Assert.Equal(left.Select(b => b.Bounds), groups[0].Lines);
            Assert.Equal(right.Select(b => b.Bounds), groups[1].Lines);
            Assert.All(groups, g => Assert.True(g.IsSpeechBalloon));
            if (mode.Merge == RealtimeMerge.Auto)
                Assert.All(groups, g => Assert.Equal(RealtimeBlockMode.Subtitle, g.ReadAs));
        }
    }

    [Fact]
    public void ReclassifyingTheSameRowsUpdatesTheLayoutOnce()
    {
        var tracker = new DialogueReadingTracker();
        List<OcrTextBlock> rows = [Line("I", 80, 24, 9), Line("FOUND", 80, 40, 66), Line("IT!", 80, 56, 38)];
        var plain = SpeechBalloons.BuildGroup(rows, balloon: false);
        var result = tracker.Merge([], [plain]);
        foreach (var group in new[] { SpeechBalloons.BuildGroup(rows, balloon: true), plain })
        {
            result = tracker.Merge(result.Lines, [group]);
            Assert.True(result.Changed);
            Assert.Equal(group.IsSpeechBalloon, Assert.Single(result.Blocks).IsSpeechBalloon);
            Assert.False(tracker.Merge(result.Lines, [group]).Changed);
        }
    }

    [Fact]
    public void TwoColumnsMayShareAnOutlineAndWrapAtAComma()
    {
        List<OcrTextBlock> frame =
        [
            Line("LOOK,", 70, 30, 56), Line("THERE'S", 71, 50, 74), Line("ANOTHER", 68, 70, 85),
            Line("RAINBOW!", 72, 90, 92), Line("LET'S", 163, 32, 55), Line("TAKE A", 159, 52, 73),
            Line("PICTURE", 164, 72, 85), Line("OF IT…", 163, 92, 64),
        ];
        using var image = new System.Drawing.Bitmap(250, 170);
        using (var g = System.Drawing.Graphics.FromImage(image))
        {
            g.Clear(System.Drawing.Color.White);
            g.DrawEllipse(System.Drawing.Pens.Black, 4, 4, 235, 155);
        }
        foreach (var mode in Modes())
        {
            var groups = OcrService.GroupRealtime(frame, image.Height, mode, edges: new PanelEdges(image));
            Assert.Equal(["LOOK, THERE'S ANOTHER RAINBOW!", "LET'S TAKE A PICTURE OF IT…"], groups.Select(g => g.Text));
            Assert.All(groups, g => Assert.True(g.IsSpeechBalloon));
        }
    }

    [Fact]
    public void AShortIndentedLineAndAHyphenatedWordStayInTheirBubble()
    {
        List<OcrTextBlock> frame =
        [
            Line("A", 102, 40, 9, 18),
            Line("WELL-", 96, 55, 59, 25),
            Line("KNOWN TRAIL", 104, 73, 116, 28),
            Line("LEADS TO", 102, 97, 96),
            Line("THE LAKE!", 100, 118, 102),
        ];
        foreach (var mode in Modes())
        {
            var group = Assert.Single(OcrService.GroupRealtime(frame, 300, mode));
            Assert.Equal("A WELL-KNOWN TRAIL LEADS TO THE LAKE!", group.Text);
            Assert.Equal(frame.Select(b => b.Bounds), group.Lines);
            Assert.Equal(new Rect(46, 40, 116, 98), group.Bounds);
        }
    }

    [Theory]
    [InlineData("I", "FOUND", "IT!", "I FOUND IT!")]
    [InlineData("A", "BLUE", "BIRD?", "A BLUE BIRD?")]
    [InlineData("WELL-", "KNOWN", "TRAIL!", "WELL-KNOWN TRAIL!")]
    [InlineData(" WELL- ", "KNOWN", " TRAIL! ", "WELL-KNOWN TRAIL!")]
    [InlineData("I", "SAW 3", "KITES!", "I SAW 3 KITES!")]
    public void AOneWordRowCanContinueTheSentence(string first, string middle, string last, string expected)
    {
        List<OcrTextBlock> frame =
        [
            Line(first, 80, 24, first.Trim().Length * 8), Line(middle, 82, 38, 60), Line(last, 78, 52, 44),
        ];
        foreach (var mode in Modes())
        {
            var groups = OcrService.GroupRealtime(frame, 180, mode);
            var group = Assert.Single(RealtimeTranslationSession.RejectShortReadings(groups, 1));
            Assert.True(group.IsSpeechBalloon);
            Assert.Equal(expected, group.Text);
        }
    }

    [Fact]
    public void CompactLetteringRespectsSpacingAndItemModes()
    {
        List<OcrTextBlock> frame =
        [
            Line("I", 80, 20, 9), Line("FOUND", 80, 44, 60), Line("IT!", 80, 68, 38),
        ];
        foreach (var mode in Modes())
        {
            var tight = mode with { Auto = mode.Auto with { MaxStackGap = .1 } };
            Assert.DoesNotContain(OcrService.GroupRealtime(frame, 200, tight), g => g.IsSpeechBalloon);
        }
        foreach (var merge in new[] { RealtimeMerge.Lines, RealtimeMerge.Items })
        {
            var groups = OcrService.GroupRealtime(frame, 200, ResolvedProfile.Subtitle with { Merge = merge });
            Assert.Equal(frame.Select(l => l.Text), groups.Select(g => g.Text));
        }
    }

    [Fact]
    public void AnUnclaimedSuffixStaysWithItsRow()
    {
        List<OcrTextBlock> frame =
        [
            Line("I", 80, 20, 9), Line("FOUND", 80, 42, 60),
            Line("IT!", 80, 64, 38), Line("!", 106, 64, 8),
        ];
        foreach (var mode in Modes())
        {
            var groups = OcrService.GroupRealtime(frame, 200, mode);
            Assert.Contains(groups, g => g.Text.Contains("IT!!"));
            Assert.DoesNotContain(groups, g => g.IsSpeechBalloon);
        }
    }

    [Theory]
    [InlineData("NEW GAME", "LOAD GAME", "SETTINGS", "QUIT")]
    [InlineData("OPEN", "SAVE", "LOAD", "QUIT?")]
    [InlineData(" OPEN ", "SAVE", "LOAD", "QUIT?")]
    [InlineData("SAVE", "SLOT 1", "LOAD", "QUIT?")]
    [InlineData("SAVE GAME", "SLOT 1", "SLOT 2", "QUIT?")]
    [InlineData("Save file", "Open file", "Settings", "Exit?")]
    [InlineData("Go now!", "Stay here!", "Look up!", "Turn back!")]
    [InlineData("Lee: Hi", "Sam: Hi", "Lee: Ready", "Sam: Yes!")]
    public void AlignedControlsAndMessagesAreNotBalloons(string a, string b, string c, string d)
    {
        List<OcrTextBlock> frame =
        [
            Line(a, 80, 20, 92), Line(b, 80, 42, 96), Line(c, 80, 64, 90), Line(d, 80, 86, 52),
        ];
        foreach (var mode in Modes())
            Assert.DoesNotContain(OcrService.GroupRealtime(frame, 240, mode), g => g.IsSpeechBalloon);
    }
}
