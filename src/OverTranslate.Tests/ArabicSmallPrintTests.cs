using System.Drawing;
using System.Drawing.Text;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;
using RapidOcrNet;
using SkiaSharp;
using Xunit;

namespace OverTranslate.Tests;

public class ArabicSmallPrintTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MarksAreMeasuredOnTheSourceButRemovedOnlyOnTheReread(bool dark)
    {
        using var image = new SKBitmap(120, 30, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var paper = dark ? SKColors.Black : SKColors.White;
        var ink = dark ? SKColors.White : SKColors.Black;
        image.Erase(paper);
        image.Erase(ink, new SKRectI(5, 20, 110, 22));
        // Two short strokes, the lower one touching the letter.
        image.Erase(ink, new SKRectI(18, 8, 22, 9));
        image.Erase(ink, new SKRectI(18, 10, 22, 11));
        image.Erase(ink, new SKRectI(19, 11, 20, 20));
        // Shadda and an independent letter dot.
        image.Erase(ink, new SKRectI(34, 11, 40, 12));
        foreach (int x in new[] { 34, 37, 39 })
            image.Erase(ink, new SKRectI(x, 9, x + 1, 11));
        image.Erase(ink, new SKRectI(50, 13, 52, 15));

        var marks = ArabicInk.Find(image, out var copy);
        using var clean = copy;
        Assert.NotNull(clean);
        Assert.Contains(marks, m => m.Type == ArabicInk.Kind.Fathatan);
        Assert.Contains(marks, m => m.Type == ArabicInk.Kind.Shadda);
        Assert.Contains(marks, m => m.Type == ArabicInk.Kind.Dot);
        Assert.Equal(paper, clean.GetPixel(19, 10));
        Assert.Equal(paper, clean.GetPixel(37, 9));
        Assert.Equal(ink, clean.GetPixel(19, 11));
        Assert.Equal(ink, clean.GetPixel(50, 13));
        Assert.Equal(ink, image.GetPixel(19, 10));
        Assert.Equal(ink, image.GetPixel(37, 9));
    }

    [Fact]
    public void ShortAlignedStrokesAreRemovedButOffsetLetterDotsRemain()
    {
        using var image = new SKBitmap(120, 30, SKColorType.Bgra8888, SKAlphaType.Opaque);
        image.Erase(SKColors.White);
        image.Erase(SKColors.Black, new SKRectI(5, 20, 110, 22));
        image.Erase(SKColors.Black, new SKRectI(32, 9, 34, 10));
        image.Erase(SKColors.Black, new SKRectI(32, 11, 34, 12));
        image.Erase(SKColors.Black, new SKRectI(61, 9, 63, 10));
        image.Erase(SKColors.Black, new SKRectI(60, 12, 62, 13));

        var marks = ArabicInk.Find(image, out var copy);
        using var clean = copy;
        Assert.NotNull(clean);
        Assert.Equal(2, marks.Count(m => m.Type == ArabicInk.Kind.Fathatan));
        Assert.Equal(SKColors.White, clean.GetPixel(32, 9));
        Assert.Equal(SKColors.White, clean.GetPixel(32, 11));
        Assert.Equal(SKColors.Black, clean.GetPixel(61, 9));
        Assert.Equal(SKColors.Black, clean.GetPixel(60, 12));
    }

    [Fact]
    public void LetterDotsAloneDoNotTriggerASecondPass()
    {
        using var image = new SKBitmap(80, 24, SKColorType.Bgra8888, SKAlphaType.Opaque);
        image.Erase(SKColors.White);
        image.Erase(SKColors.Black, new SKRectI(8, 15, 72, 17));
        image.Erase(SKColors.Black, new SKRectI(42, 8, 44, 10));
        var marks = ArabicInk.Find(image, out var copy);
        Assert.Equal(ArabicInk.Kind.Dot, Assert.Single(marks).Type);
        Assert.Null(copy);
    }

    // The recognizer emits visual order. Each synthetic column is ten pixels wide.
    private static TextLine Reading(string visual, float score = 0.98f) => new()
    {
        Chars = visual.Select(c => c.ToString()).ToArray(),
        CharScores = Enumerable.Repeat(score, visual.Length).ToArray(),
        CharCols = Enumerable.Range(0, visual.Length).ToArray(),
        ColCount = 12
    };

    private static string VisualText(TextLine? line)
    {
        Assert.NotNull(line?.Chars);
        return string.Concat(line.Chars);
    }

    [Fact]
    public void UnrelatedInkSkipsTheRereadBeforeCallingTheModel()
    {
        var first = Reading("ازكش");
        var close = new ArabicInk.Mark(new SKRectI(13, 6, 17, 9), ArabicInk.Kind.Fathatan);
        var far = new ArabicInk.Mark(new SKRectI(48, 6, 52, 9), ArabicInk.Kind.Fathatan);
        var other = new ArabicInk.Mark(close.Box, ArabicInk.Kind.Shadda);
        Assert.True(ArabicSmallPrint.NeedsReread(first, [close], 120));
        Assert.False(ArabicSmallPrint.NeedsReread(first, [far], 120));
        Assert.False(ArabicSmallPrint.NeedsReread(first, [other], 120));
    }

    [Fact]
    public void OnlyTheSupportedLetterChangesAndOriginalVowelsAndAlignmentSurvive()
    {
        var first = Reading("ةلاّغف !");
        var alternate = Reading("ةلاعف");
        var result = ArabicSmallPrint.Merge(first, alternate,
            [new(new SKRectI(32, 5, 38, 8), ArabicInk.Kind.Shadda)], 120);
        Assert.NotNull(result);
        Assert.Equal("ةلاّعف !", VisualText(result));
        Assert.Equal("ةلاّغف !", VisualText(first));
        Assert.Equal(first.CharCols, result.CharCols);
        Assert.Equal(first.ColCount, result.ColCount);
        Assert.Equal(first.CharScores, result.CharScores);
    }

    [Fact]
    public void MissingSpaceInOtherWordsDoesNotDiscardALocalCorrection()
    {
        // A second read can join two words elsewhere on the line.
        var first = Reading("! يل لق ازكش");
        var mark = new ArabicInk.Mark(new SKRectI(83, 4, 88, 7), ArabicInk.Kind.Fathatan);
        var result = ArabicSmallPrint.Merge(first, Reading("! يللق اركش"), [mark], 120);
        Assert.Equal("! يل لق اركش", VisualText(result));
        Assert.Null(ArabicSmallPrint.Merge(first, Reading("! يلق اركش"), [mark], 120));
        Assert.Null(ArabicSmallPrint.Merge(first, Reading("! يلمق اركش"), [mark], 120));
    }

    [Fact]
    public void NewDotNeedsBothLocalInkAndStrongerConfidence()
    {
        var dot = new ArabicInk.Mark(new SKRectI(14, 6, 16, 8), ArabicInk.Kind.Dot);
        var first = Reading("ةعللا", 0.95f);
        Assert.Null(ArabicSmallPrint.Merge(first, Reading("ةغللا", 0.94f), [dot], 120));
        var result = ArabicSmallPrint.Merge(first, Reading("ةغللا"), [dot], 120);
        Assert.Equal("ةغللا", VisualText(result));
    }

    [Fact]
    public void GenuineQafIsProtectedEvenWhenTwoDotsLookLikeAShadda()
    {
        var wide = new ArabicInk.Mark(new SKRectI(32, 5, 38, 8), ArabicInk.Kind.Shadda);
        var narrow = new ArabicInk.Mark(new SKRectI(33, 5, 37, 8), ArabicInk.Kind.Shadda);
        var alternate = Reading("ةلاعم");
        Assert.Null(ArabicSmallPrint.Merge(Reading("ةلاقم"), alternate, [wide], 120));
        Assert.Null(ArabicSmallPrint.Merge(Reading("ةلاقم", 0.7f), alternate, [narrow], 120));
    }

    [Theory]
    [InlineData("اركش", 13, 0.99f, true)]
    [InlineData("اركش", 43, 0.99f, false)]
    [InlineData("اركش", 13, 0.6f, false)]
    [InlineData("ارتش", 13, 0.99f, false)]
    [InlineData("ارشكش", 13, 0.99f, false)]
    [InlineData("اركش اهل", 13, 0.99f, false)]
    public void FathatanRequiresOneLocalConfidentSubstitution(string next, int x, float score, bool accept)
    {
        var result = ArabicSmallPrint.Merge(Reading("ازكش"), Reading(next, score),
            [new(new SKRectI(x, 6, x + 4, 9), ArabicInk.Kind.Fathatan)], 120);
        if (accept) Assert.Equal(next, VisualText(result));
        else Assert.Null(result);
    }

    [Fact]
    public async Task Realtime_DownscaledCommentAndQuoteKeepTheSameLetters()
    {
        using var image = new Bitmap(1137, 1230, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(image))
        using (var font = new Font("Segoe UI", 17.5f, System.Drawing.FontStyle.Regular, GraphicsUnit.Pixel))
        using (var body = new SolidBrush(Color.FromArgb(240, 246, 252)))
        using (var quote = new SolidBrush(Color.FromArgb(145, 152, 161)))
        using (var format = new StringFormat(StringFormatFlags.DirectionRightToLeft)
               { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center })
        {
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.FromArgb(13, 17, 23));
            const string text = "شكرًا لك فالكون !";
            g.DrawString(text, font, body, new RectangleF(0, 403, 1122, 44), format);
            g.DrawString(text, font, quote, new RectangleF(0, 613, 1103, 44), format);
        }

        using var service = new OcrService();
        var (primary, _) = RealtimeDetectorSize.For(image.Width, image.Height, RealtimeBlockMode.Auto);
        var live = await service.TryRecognizeAsync(image, "AR", primary, mode: RealtimeBlockMode.Auto);
        Assert.NotNull(live);
        Assert.Equal(2, live.Count);
        Assert.All(live, line => Assert.Equal("شكرالكفالكون", string.Concat(line.Text.Where(char.IsLetter))));
    }
}
