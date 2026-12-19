using OverTranslate.Services.Ocr;
using RapidOcrNet;
using SkiaSharp;
using Xunit;

namespace OverTranslate.Tests;

public class OutlinedInitialTests
{
    private static SKPointI[] Box(int left = 80) =>
        [new(left, 10), new(360, 10), new(360, 80), new(left, 80)];

    private static TextLine Read(string text) => new()
    {
        Chars = text.Select(c => c.ToString()).ToArray(),
        CharScores = Enumerable.Repeat(.97f, text.Length).ToArray(),
    };

    private static SKBitmap Row(int top = 24, int bottom = 65, int width = 8, bool outline = true)
    {
        var image = new SKBitmap(400, 90);
        image.Erase(new SKColor(40, 100, 190));
        Letter(54, top, width, bottom - top, true);
        Letter(88, 30, 13, 35, outline);
        Letter(112, 30, 12, 35, outline);
        return image;

        void Letter(int x, int y, int w, int h, bool rim)
        {
            if (rim) image.Erase(SKColors.Black, SKRectI.Create(x - 5, y - 5, w + 10, h + 10));
            image.Erase(SKColors.White, SKRectI.Create(x, y, w, h));
        }
    }

    [Theory]
    [InlineData(80)] // Entirely outside.
    [InlineData(56)] // Detector bisects the first letter.
    public void OnlyAClosedStemNextToMatchingInkCanRequestASecondReading(int left)
    {
        using var image = Row();
        Assert.Equal(48, OutlinedInitial.FindLeft(image, Box(left), Read("need more time").Chars));
    }

    [Theory]
    [InlineData(5, 85, 8, true)]   // Column rule.
    [InlineData(32, 58, 8, true)]  // Short badge.
    [InlineData(24, 65, 20, true)] // Icon.
    [InlineData(24, 65, 8, false)] // Isolated icon beside plain text.
    public void RejectsNearbyDecoration(int top, int bottom, int width, bool rim)
    {
        using var image = Row(top, bottom, width, rim);
        Assert.Null(OutlinedInitial.FindLeft(image, Box(), Read("need more time").Chars));
    }

    [Theory]
    [InlineData(145, 1, 67, true)]   // Outer sample partly on the background.
    [InlineData(112, 0, 69, true)]
    [InlineData(81, 12, 166, true)]   // Partially covered outer sample.
    [InlineData(145, 1, 180, false)] // A single dark hairline.
    [InlineData(114, 20, 120, false)] // Neither pair is sufficiently dark.
    [InlineData(145, 90, 20, false)] // No dark centre.
    public void NarrowRimNeedsTwoSamplesOfMatchingInk(byte outer, byte centre, byte inner, bool expected)
    {
        using var image = Row(top: 29, bottom: 61, width: 5);
        image.Erase(new SKColor(outer, outer, outer), SKRectI.Create(83, 30, 3, 35));
        image.Erase(new SKColor(centre, centre, centre), SKRectI.Create(86, 30, 1, 35));
        image.Erase(new SKColor(inner, inner, inner), SKRectI.Create(87, 30, 1, 35));
        Assert.Equal(expected ? 50 : (int?)null,
            OutlinedInitial.FindLeft(image, Box(80), Read("need more time").Chars));
    }

    [Fact]
    public void RejectsAStemWhoseBlackBackingContinuesThroughTheLine()
    {
        using var image = Row();
        image.Erase(SKColors.Black, SKRectI.Create(48, 0, 19, 24));
        Assert.Null(OutlinedInitial.FindLeft(image, Box(), Read("need more time").Chars));
    }

    [Theory]
    [InlineData("I need more time")]
    [InlineData("File")]
    [InlineData("上面的段落")]
    public void SkipsUnrelatedReadings(string text)
    {
        using var image = Row();
        Assert.Null(OutlinedInitial.FindLeft(image, Box(), Read(text).Chars));
    }

    [Fact]
    public void PreservesTheOriginalSuffixEvenIfSpacingChangedInTheSecondRead()
    {
        var before = Read("need more time!");
        var after = Read("I need moretime!");
        var result = OutlinedInitial.Merge(before, after);
        Assert.NotNull(result);
        Assert.Equal("I need more time!", string.Concat(result.Chars!));
        Assert.Equal(before.CharScores, result.CharScores![2..]);
    }

    [Theory]
    [InlineData("l need more time!")]
    [InlineData("| need more time!")]
    [InlineData("Ineed more time!")]
    [InlineData("I need some time!")]
    [InlineData("I need more time")]
    public void RejectsGuessesAndAnyChangeToLettersOrPunctuation(string text)
    {
        Assert.Null(OutlinedInitial.Merge(Read("need more time!"), Read(text)));
    }

    [Fact]
    public void LowConfidenceOnJustTheInitialIsEnoughToKeepTheDetectorBox()
    {
        var candidate = Read("I need more time!");
        candidate.CharScores![0] = .6f;
        Assert.Null(OutlinedInitial.Merge(Read("need more time!"), candidate));
    }
}
