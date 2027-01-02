using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;
using RapidOcrNet;
using SkiaSharp;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class DialogueRowSplitTests
{
    private static OcrTextBlock Line(string text, int centre, int top, int width)
    {
        var rect = new Rect(centre - width * .5, top, width, 20);
        return new(text, rect, Confidence: .98, LayoutBounds: rect, LayoutScript: OcrLayoutScript.Latin);
    }

    private static List<OcrTextBlock> Frame(int y = 0) =>
    [
        Line("I", 80, 40 + y, 9), Line("WILL", 170, 41 + y, 42),
        Line("CAN SEEYOU FLY", 120, 60 + y, 180),
        Line("THE KITE!", 80, 80 + y, 84), Line("IT TOO?", 170, 81 + y, 70),
    ];

    // The two sets of strokes meet at x=130, ten pixels off the box midpoint.
    private static SKBitmap Page(int gap = 130, int count = 1)
    {
        var bitmap = new SKBitmap(250, 140 * count);
        bitmap.Erase(SKColors.White);
        for (int i = 0; i < count; i++)
        {
            bitmap.Erase(SKColors.Black, SKRectI.Create(34, 64 + i * 140, 172, 12));
            if (gap > 0) bitmap.Erase(SKColors.White, SKRectI.Create(gap - 6, 64 + i * 140, 12, 12));
        }
        return bitmap;
    }

    private static TextLine Read(string text, float confidence = .97f) => new()
    {
        Chars = text.Select(c => c.ToString()).ToArray(),
        CharScores = Enumerable.Repeat(confidence, text.Length).ToArray(),
    };

    [Theory]
    [InlineData("EN")]
    [InlineData("AUTO")]
    public void OneMixedDetectionBecomesTwoCompletePassages(string language)
    {
        using var image = Page();
        foreach (var mode in new[] { ResolvedProfile.Standard, ResolvedProfile.Subtitle,
            ResolvedProfile.Subtitle with { Merge = RealtimeMerge.Merged } })
        {
            var frame = Frame();
            var repaired = DialogueRowSplit.Repair(frame, image, language, mode, pieces =>
            {
                Assert.Equal([100, 80], pieces.Select(p => p.Width));
                return [Read("CAN SEE"), Read("YOU FLY")];
            });
            Assert.Equal(5, frame.Count);
            var groups = OcrService.GroupRealtime(repaired, image.Height, mode);
            Assert.Equal(["I CAN SEE THE KITE!", "WILL YOU FLY IT TOO?"], groups.Select(g => g.Text));
            Assert.Equal(new Rect(30, 60, 100, 20), groups[0].Lines[1]);
            Assert.Equal(new Rect(130, 60, 80, 20), groups[1].Lines[1]);
            Assert.All(groups, g => Assert.True(g.IsSpeechBalloon));
        }
    }

    [Theory]
    [InlineData("", .98)]
    [InlineData("YOU FLY", .76)]
    [InlineData("YOU", .98)]
    [InlineData("YOU FLY!", .98)]
    public void AWeakOrChangedHalfKeepsTheWholeRow(string right, double confidence)
    {
        using var image = Page();
        var frame = Frame();
        Assert.Same(frame, DialogueRowSplit.Repair(frame, image, "EN", ResolvedProfile.Standard,
            _ => [Read("CAN SEE"), Read(right, (float)confidence)]));
    }

    [Fact]
    public void AWordGapNeedsTwoContinuingColumnsAndADialogueProfile()
    {
        using var image = Page();
        using var solid = Page(0);
        using var misplaced = Page(92);
        using var ambiguous = Page(120);
        ambiguous.Erase(SKColors.White, SKRectI.Create(134, 64, 10, 12));
        var frame = Frame();
        void Skip(List<OcrTextBlock> rows, SKBitmap page, RealtimeMerge merge = RealtimeMerge.Auto) =>
            Assert.Same(rows, DialogueRowSplit.Repair(rows, page, "EN", ResolvedProfile.Standard with { Merge = merge },
                _ => throw new InvalidOperationException("Unexpected recognition")));
        Skip(frame, solid);
        Skip(frame, misplaced);
        Skip(frame, ambiguous);
        Skip(frame, image, RealtimeMerge.Items);
        Skip(frame, image, RealtimeMerge.Lines);
        Skip([frame[2]], image);
        frame[0] = Line("ANOTHER LINE", 120, 40, 180);
        Skip(frame, image);
    }

    [Fact]
    public void MatchingLabelColumnsAreNotSpeech()
    {
        using var image = Page();
        List<OcrTextBlock> labels =
        [
            Line("NEW", 80, 40, 40), Line("LOAD", 170, 41, 42),
            Line("GAME FILE", 120, 60, 180),
            Line("EXIT?", 80, 80, 56), Line("SAVE?", 170, 81, 55),
        ];
        Assert.Same(labels, DialogueRowSplit.Repair(labels, image, "EN", ResolvedProfile.Standard,
            _ => [Read("GAME"), Read("FILE")]));
    }

    [Fact]
    public void FailedRereadsAreBoundedAcrossTheFrame()
    {
        using var image = Page(count: 3);
        List<OcrTextBlock> rows = [.. Frame(), .. Frame(140), .. Frame(280)];
        int attempts = 0;
        Assert.Same(rows, DialogueRowSplit.Repair(rows, image, "EN", ResolvedProfile.Standard, _ =>
        {
            attempts++;
            return [];
        }));
        Assert.Equal(2, attempts);
    }
}
