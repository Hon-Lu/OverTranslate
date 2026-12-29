using System.Windows;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class SpeakerLineStartGroupingTests
{
    [Theory]
    [InlineData("[21:37] Alice: another message here")]
    [InlineData("[GLOBAL] Xa-mul: I mean hes above water")]
    [InlineData("IGLoBAL1 Xa-mul: And I think like 34-40")]
    [InlineData("@alice: another message here")]
    [InlineData("Aa119119: 酸黃瓜先生 不要上網查")]
    public void ChatEntrySetSolidUnderTheOneAbove_StaysApartOnTheLivePanelPath(string next)
    {
        var blocks = new[] { Row("[21:35] Bob: the first message in the log", 0), Row(next, 26) };

        Assert.Equal(2, OcrTextBlockGrouper.Group(blocks, GroupingProfile.Realtime).Count);
        Assert.Single(OcrTextBlockGrouper.Group(blocks, GroupingProfile.Interface));
    }

    [Theory]
    [InlineData("[GLOBAL] Xa-mul: I mean hes above water")]
    [InlineData("Aa119119: 酸黃瓜先生 不要上網查")]
    public void ChatEntrySetSolidUnderTheOneAbove_StaysApartInAScreenshotToo(string next)
    {
        var blocks = new[] { Row("[21:35] Bob: the first message in the log", 0), Row(next, 26) };

        Assert.Equal(2, OcrTextBlockGrouper.Group(blocks, GroupingProfile.General).Count);
    }

    [Fact]
    public void WrappedSentence_StillJoinsInAScreenshot()
    {
        var blocks = new[]
        {
            Row("You have items remaining in Temporary Quest", 0),
            Row("Storage and should move them to another one", 26),
        };

        Assert.Single(OcrTextBlockGrouper.Group(blocks, GroupingProfile.General));
    }

    [Fact]
    public void BareSpeakerLabel_KeepsItsMessageOnItsOwnRows()
    {
        var blocks = new[] { Row("[GLOBAL] Conor_Braxton:", 0), Row("feels good making over 1m off a 33k rental ship", 26) };

        Assert.Equal(2, OcrTextBlockGrouper.Group(blocks, GroupingProfile.Realtime).Count);
    }

    [Fact]
    public void WrappedSentence_StillJoinsOnTheLivePanelPath()
    {
        var blocks = new[]
        {
            Row("You have items remaining in Temporary Quest", 0),
            Row("Storage and should move them to another one", 26),
        };

        Assert.Single(OcrTextBlockGrouper.Group(blocks, GroupingProfile.Realtime));
    }

    [Theory]
    [InlineData("https://translate.google.com")]
    [InlineData("flex: 1 30px;")]
    [InlineData("and continues with some ordinary prose")]
    public void OrdinaryLines_DoNotOpenLikeASpeaker(string text) =>
        Assert.False(SpeakerLineStart.Opens(text));

    [Theory]
    [InlineData("Will you come back?", "你還會回來嗎？")]
    [InlineData("오늘은 정말 즐거웠어!", "It was so much fun!")]
    [InlineData(" - Are you all right?  ", " – I'm fine. ")]
    [InlineData("— どうする？", "— もう帰ろう。")]
    public void CompleteCaptionsAreNotOnePassage(string upper, string lower)
    {
        var rows = new[] { Row(upper, 0), Row(lower, 26) };
        Assert.True(SpeakerLineStart.SeparateCaptions(upper, lower));
        Assert.Equal(2, DialogueTextGrouper.Group(rows).Count);
        Assert.Equal(2, DialogueTextGrouper.Group(rows, merge: true).Count);
        Assert.Equal(2, OcrTextBlockGrouper.Group(rows, GroupingProfile.General).Count);
    }

    [Theory]
    [InlineData("We are going to", "東京旅行です。")]
    [InlineData("We will be there.", "待っている")]
    [InlineData("Did you see Alice?", "我見過 Alice。")]
    [InlineData("Alice.", "我明白了。")]
    [InlineData("NASA.", "我明白了。")]
    [InlineData("— Are you here?", "Yes, I'm here.")]
    [InlineData("- Are you", "- here?")]
    [InlineData("-100.", "-200.")]
    [InlineData("- 100.", "- 200.")]
    [InlineData("準備できた？", "我準備好了。")]
    public void WrappedSpeechAndMixedTextDoNotCreateACaptionBoundary(string first, string second)
    {
        Assert.False(SpeakerLineStart.SeparateCaptions(first, second));
        Assert.Single(DialogueTextGrouper.Group([Row(first, 0), Row(second, 26)]));
    }

    [Fact]
    public void TwoWrappedCaptionsKeepTheLinesOfEachLanguageTogether()
    {
        List<OcrTextBlock> rows =
        [
            Row("How long will it take", 0), Row("to get home?", 26),
            Row("家に着くまで", 52), Row("どのくらいかかる？", 78),
        ];
        var trace = new GroupingTrace();
        var groups = DialogueTextGrouper.Group(rows, trace);
        Assert.Equal(new[] { "How long will it take to get home?", "家に着くまでどのくらいかかる？" },
            groups.Select(g => g.Text));
        Assert.Equal(new[] { "L0", "L1" }, trace.Groups[0]);
        Assert.Equal(new[] { "L2", "L3" }, trace.Groups[1]);
        Assert.Equal(4, DialogueTextGrouper.Group(rows, maxStackGap: .01).Count);
        Assert.Equal(4, OcrService.GroupRealtime(rows, 320,
            ResolvedProfile.Interface with { Merge = RealtimeMerge.Lines }).Count);
    }

    [Fact]
    public void AColumnOrLineEndingAloneDoesNotProveTwoWrappedCaptions()
    {
        List<OcrTextBlock> rows =
        [
            Row("Let's go", 0), Row("outside.", 26), Row("大家一起", 52), Row("去散步吧。", 78),
        ];
        Assert.True(SpeakerLineStart.PairedCaptions(rows));
        Assert.False(SpeakerLineStart.PairedCaptions([.. rows, Row("Encore.", 104)]));
        Assert.False(SpeakerLineStart.PairedCaptions([rows[0], Row("outside", 26), rows[2], rows[3]]));
        Assert.False(SpeakerLineStart.PairedCaptions([Row("Let's go.", 0), rows[1], rows[2], rows[3]]));
        Assert.False(SpeakerLineStart.PairedCaptions([rows[0], rows[1], Row("Alice 大家一起", 52), rows[3]]));
        Assert.False(SpeakerLineStart.PairedCaptions([rows[0], rows[1], rows[2],
            rows[3] with { LayoutBounds = new Rect(230, 78, 350, 24) }]));
        Assert.False(SpeakerLineStart.PairedCaptions([rows[0], rows[1], rows[2],
            rows[3] with { LayoutBounds = new Rect(0, 78, 350, 12) }]));
    }

    private static List<OcrTextBlock> Chat(string first, string other, string reply, double indent = 5)
    {
        OcrTextBlock Label(string text, int y) => Row(text, y) with { LayoutBounds = new Rect(0, y, 130, 24) };
        OcrTextBlock Body(string text, int y) => Row(text, y) with { LayoutBounds = new Rect(indent, y, 220, 24) };
        return
        [
            Label(first, 0), Body(reply, 26), Label(other, 52), Body("Can we check tomorrow?", 78),
            Label(first, 104), Body("Yes, I think we can.", 130),
        ];
    }

    [Theory]
    [InlineData("Alice", "Bob", "Is anybody here?")]
    [InlineData("レイシー", "タイイチ", "ありがとうございます！")]
    public void RepeatedSpeakersStayApartFromTheRepliesAboveAndBelow(string name, string other, string reply)
    {
        var lines = Chat(name, other, reply);
        foreach (var profile in new[] { GroupingProfile.General, GroupingProfile.Realtime })
        {
            var groups = OcrTextBlockGrouper.Group(lines, profile);
            Assert.Equal(lines.Select(l => l.Text), groups.Select(g => g.Text));
        }
    }

    [Fact]
    public void OrdinaryParagraphsHeadingsPricesAndColumnsDoNotAcquireChatNames()
    {
        var examples = new[]
        {
            Chat("Features", "Requirements", "The supported options", indent: 0),
            Chat("Price", "Sale", "$42.00"),
            Chat("Notice", "Notice", "Something happened today"),
            Chat("When it", "we can", "comes to this issue", indent: 0),
            Chat("Alice", "Bob", "A second column"),
        };
        examples[^1].Add(Row("Other column", 26) with { LayoutBounds = new Rect(430, 26, 180, 24) });
        foreach (var lines in examples)
        {
            var decisions = new List<OcrTextBlockGrouper.NextLineDecision>();
            var groups = OcrTextBlockGrouper.Group(lines, GroupingProfile.General, decisions);
            Assert.DoesNotContain(decisions, d => d.Rule == "chat name");
            Assert.True(groups.Count < lines.Count);
        }
    }

    private static OcrTextBlock Row(string text, double y) =>
        new(text, new Rect(0, y, 350, 24), LayoutBounds: new Rect(0, y, 350, 24));
}
