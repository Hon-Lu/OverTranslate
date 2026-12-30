using System.Drawing;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class SpeechBalloonGroupingTests
{
    // The left stack uses the detector's padded geometry. Both overlaps exceed the
    // subtitle limit. A second speaker starts on the same row but in a different balloon.
    private static OcrTextBlock Line(string text, int x, int y, int width, int height)
    {
        var bounds = new Rect(x, y, width, height);
        return new(text, bounds, Confidence: .98, LayoutBounds: bounds,
            LayoutScript: LayoutScriptDetection.For(text), LayoutGlyphHeight: height * .65);
    }

    private static List<OcrTextBlock> Page(string a, string b, string c) =>
    [
        Line(a, 71, 181, 70, 32), Line("Mom,", 313, 184, 54, 30),
        Line(b, 78, 202, 57, 38), Line("I'm going", 301, 208, 78, 32),
        Line(c, 83, 228, 45, 30), Line("out.", 315, 232, 50, 29)
    ];

    private static Bitmap Picture(bool rounded = true, bool inverted = false)
    {
        var image = new Bitmap(460, 420);
        using var g = Graphics.FromImage(image);
        g.Clear(inverted ? Color.Black : Color.White);
        using var pen = new Pen(inverted ? Color.White : Color.Black, 2);
        foreach (var r in new[] { new Rectangle(56, 119, 101, 198), new Rectangle(278, 131, 124, 184) })
            if (rounded) g.DrawEllipse(pen, r);
            else g.DrawRectangle(pen, r);
        return image;
    }

    private static List<OcrTextBlock> Group(Bitmap image, List<OcrTextBlock> lines, ResolvedProfile profile) =>
        OcrService.GroupRealtime(lines, image.Height, profile, edges: new PanelEdges(image));

    [Theory]
    [InlineData("몇 시쯤에", "돌아올", "거야?", "몇 시쯤에 돌아올 거야?")]
    [InlineData("你大概", "幾點會", "回來？", "你大概幾點會回來？")]
    [InlineData("你大概", "几点会", "回来？", "你大概几点会回来？")]
    [InlineData("何時に", "帰って", "くる？", "何時に帰ってくる？")]
    [InlineData("When", "will you", "return?", "When will you return?")]
    public void NeighbouringSpeakersKeepSeparateSentences(string a, string b, string c, string sentence)
    {
        using var image = Picture();
        var lines = Page(a, b, c);
        foreach (var mode in new[] { ResolvedProfile.Standard, ResolvedProfile.Subtitle,
            ResolvedProfile.Subtitle with { Merge = RealtimeMerge.Merged } })
        {
            var groups = Group(image, lines, mode);
            Assert.Equal(new[] { sentence, "Mom, I'm going out." }, groups.Select(g => g.Text));
            Assert.Equal(new Rect(71, 181, 70, 77), groups[0].Bounds);
            Assert.Equal(lines.Where((_, i) => i % 2 == 0).Select(l => l.Bounds), groups[0].Lines);
        }
    }

    [Theory]
    [InlineData(RealtimeSentenceMerge.None)]
    [InlineData(RealtimeSentenceMerge.Items)]
    public void ItemModesStayIndependentEvenWhenBasedOnSubtitles(RealtimeSentenceMerge option)
    {
        using var image = Picture();
        var lines = Page("你大概", "幾點會", "回來？");
        var mode = ResolvedProfile.Resolve(new RealtimeProfile
        {
            Id = "comic", BasedOn = RealtimePresets.SubtitleId, SentenceMerge = option,
        });
        var expected = OcrService.GroupRealtime(lines, image.Height, mode);
        var actual = Group(image, lines, mode);
        Assert.Equal(expected.Select(b => b.Text), actual.Select(b => b.Text));
        if (option == RealtimeSentenceMerge.None) Assert.Equal(lines.Count, actual.Count);
    }

    [Theory]
    [InlineData((int)RealtimeMerge.Auto)]
    [InlineData((int)RealtimeMerge.Passage)]
    [InlineData((int)RealtimeMerge.Merged)]
    public void AConfirmedBalloonRespectsTheSelectedStackGap(int merge)
    {
        using var image = Picture();
        List<OcrTextBlock> lines =
        [
            Line("몇 시쯤에", 71, 169, 70, 30),
            Line("돌아올", 78, 203, 57, 30),
            Line("거야?", 83, 237, 45, 30),
        ];
        var mode = ResolvedProfile.Standard with { Merge = (RealtimeMerge)merge };
        var tight = mode with { Auto = mode.Auto with { MaxStackGap = .1 } };

        // The four-pixel gaps exceed three pixels at this setting.
        Assert.Equal(lines.Select(l => l.Text), Group(image, lines, tight).Select(b => b.Text));
        Assert.Equal("몇 시쯤에 돌아올 거야?", Assert.Single(Group(image, lines, mode)).Text);
    }

    [Fact]
    public void EachGapIsLimitedByTheTallerOfTheTwoRows()
    {
        using var image = Picture();
        List<OcrTextBlock> lines =
        [
            Line("몇 시쯤에", 71, 168, 70, 32),
            Line("돌아올", 78, 203, 57, 30),
            Line("거야?", 83, 237, 45, 32),
        ];

        // The second gap is exactly 4 pixels, the first only 3.
        Assert.Null(SpeechBalloons.Find(lines, image, maxStackGap: .12));
        var stacks = SpeechBalloons.Find(lines, image, maxStackGap: .125);
        Assert.NotNull(stacks);
        Assert.Equal(lines, Assert.Single(stacks));
        var capture = OcrService.GroupCapture(image, lines, GroupingProfile.General);
        Assert.Equal("몇 시쯤에 돌아올 거야?", Assert.Single(capture).Text);
    }

    [Fact]
    public void AReadingRemainsWithItsWritingInCaptureAndStandard()
    {
        using var image = Picture();
        var lines = Page("何時に", "帰って", "くる？");
        lines.Insert(0, Line("なん", 72, 169, 16, 12));
        foreach (var output in new[] { Group(image, lines, ResolvedProfile.Standard),
            OcrService.GroupCapture(image, lines, GroupingProfile.General) })
        {
            Assert.Equal(new[] { "何時に帰ってくる？", "Mom, I'm going out." }, output.Select(b => b.Text));
            Assert.Equal(169, output[0].Bounds.Top);
            Assert.Equal(181, output[0].LayoutBounds.Top);
        }
    }

    [Theory]
    [InlineData("Lv.1", "Lv.2", "Lv.3")]
    [InlineData("SKILL", "GUARD", "ITEM")]
    [InlineData("存檔", "讀取", "離開")]
    [InlineData("讀取存檔", "重新開始", "回到首頁")]
    [InlineData("地図", "仲間", "続けますか？")]
    [InlineData("지도", "친구", "도움말")]
    [InlineData("게임시작", "환경설정", "종료")]
    [InlineData("게임시작", "설정", "종료")]
    public void MenuInsideAnOvalIsNotPartOfAnotherConversation(string first, string second, string last)
    {
        using var image = Picture();
        var lines = Page(first, second, last);
        lines[4] = lines[4] with { LayoutBounds = new Rect(66, 228, 80, 30) };
        var stacks = SpeechBalloons.Find(lines, image);
        Assert.NotNull(stacks);
        Assert.All(Assert.Single(stacks), line => Assert.True(line.LayoutBounds.Left > 200));
        Assert.Null(SpeechBalloons.Find(lines.Where((_, i) => i % 2 == 0).ToList(), image));
    }

    [Fact]
    public void NoPartialClaimOfALongerOrTiltedParagraph()
    {
        using var image = Picture();
        var lines = Page("A longer", "paragraph", "ends here.").Where((_, i) => i % 2 == 0).ToList();
        lines.Insert(0, Line("Here is the first line", 0, 151, 224, 30));
        Assert.Null(SpeechBalloons.Find(lines, image));
        lines.RemoveAt(0);
        lines[0] = lines[0] with { LineGeometry = new OcrLineGeometry(70, 12, 17) };
        var straightened = TiltedLayout.Straighten(lines);
        Assert.NotNull(straightened[0].TiltedLines);
        Assert.Null(SpeechBalloons.Find(straightened, image));
    }

    [Fact]
    public void RepeatedControlsStayIndependentEvenIfOneLabelDiffers()
    {
        using var image = Picture();
        var words = Page("Options", "Exit", "Ready?");
        words[1] = words[1] with { Text = "Options" };
        words[3] = words[3] with { Text = "Exit" };
        words[5] = words[5] with { Text = "Ready？" };
        Assert.Null(SpeechBalloons.Find(words, image));
    }

    [Fact]
    public void AFrameWithoutPixelsOrWithAnInvalidPositionCannotConfirmAStack()
    {
        using var image = Picture();
        var words = Page("何時に", "帰って", "くる？").Where((_, i) => i % 2 == 0).ToList();
        Assert.Null(SpeechBalloons.Find(words, null));
        using var crop = new Bitmap(110, 240);
        Assert.Null(SpeechBalloons.Find(words, crop));
        image.Dispose();
        Assert.Null(SpeechBalloons.Find(words, image));
    }

    [Fact]
    public void ReadingOrderAndTraceIncludeOtherRows()
    {
        using var image = Picture(inverted: true);
        var lines = Page("몇 시쯤에", "돌아올", "거야?");
        lines.Add(Line("Score", 360, 340, 88, 32));
        lines.Reverse();
        var trace = new GroupingTrace();
        var output = OcrService.GroupRealtime(lines, image.Height, ResolvedProfile.Subtitle,
            trace, edges: new PanelEdges(image));
        Assert.Equal(new[] { "몇 시쯤에 돌아올 거야?", "Mom, I'm going out.", "Score" }, output.Select(b => b.Text));
        Assert.Equal(lines.Count, trace.Lines.Count);
        Assert.Equal("Score", trace.Lines[^1].Block.Text);
        Assert.Equal(new[] { 3, 3, 1 }, trace.Groups.Select(g => g.Count));
        Assert.Equal(trace.Lines.Select(l => l.Id).Order(), trace.Groups.SelectMany(g => g).Order());
    }

    [Fact]
    public void ABoxOrWhitespaceIsNotEvidenceOfDialogue()
    {
        using var frame = Picture(rounded: false);
        var lines = Page("Continue", "Quit", "Ready?");
        foreach (var mode in new[] { ResolvedProfile.Standard, ResolvedProfile.Subtitle })
        {
            var plain = OcrService.GroupRealtime(lines, frame.Height, mode);
            Assert.DoesNotContain(plain, b => b.Text.Contains("Continue Quit"));
            Assert.Equal(plain.Select(b => b.Text), Group(frame, lines, mode).Select(b => b.Text));
        }
    }

    private static IEnumerable<ResolvedProfile> DialogueModes() =>
        [ResolvedProfile.Standard, ResolvedProfile.Subtitle, ResolvedProfile.Subtitle with { Merge = RealtimeMerge.Merged }];

    private static string[] Requested(Bitmap image, List<OcrTextBlock> lines, ResolvedProfile? mode,
        bool withImage = true)
    {
        if (mode is null)
        {
            var capture = new CaptureFilteredTranslation(OcrService.GroupCapture(image, lines, GroupingProfile.General), true);
            return capture.Request(capture.Ask()).Select(b => b.Text).ToArray();
        }

        var groups = withImage ? Group(image, lines, mode) : OcrService.GroupRealtime(lines, image.Height, mode);
        var kept = RealtimeTranslationSession.RejectShortReadings(groups, 1, mode.ConfidenceFloor);
        return RealtimeReadingMerge.Merge([], kept).Blocks
            .Where(b => !RealtimeTranslationSession.LeftOut(b, mode.FilterNumbersAndAbbreviations))
            .Select(b => b.Text).ToArray();
    }

    [Theory]
    [InlineData("요")]
    [InlineData("요!")]
    public void AWordSplitAcrossTheLastRowKeepsItsSuffixAtTranslation(string ending)
    {
        using var image = Picture();
        List<OcrTextBlock> lines =
        [
            Line("엄마,", 76, 181, 60, 32), Line("나중에", 78, 202, 57, 38),
            Line("갈게", 83, 228, 45, 30), Line(ending, 130, 228, 20, 30),
        ];

        foreach (var mode in DialogueModes().Cast<ResolvedProfile?>().Append(null))
        {
            var request = Requested(image, lines, mode);
            Assert.Equal("엄마,나중에갈게" + ending, string.Concat(request).Replace(" ", ""));
            Assert.DoesNotContain(ending, request);
        }
    }

    [Theory]
    [InlineData("요", 18, 0, 0, false)]
    [InlineData("요", 20, 2, 4, false)]
    [InlineData("요", 30, 14, 0, false)]
    [InlineData("요!", 30, 30, 8, false)]
    [InlineData("안", 18, 0, 0, true)]
    [InlineData("못", 20, 6, 3, true)]
    [InlineData("不", 24, 1, 5, true)]
    [InlineData("I", 28, 16, 8, true)]
    public void ADialogueRowCannotLoseItsShorterEnd(string part, int h, int gap, int dy, bool prefix)
    {
        using var image = Picture();
        var tail = Line(part, prefix ? 63 - gap : 128 + gap, 243 - h / 2 + dy, 20, h);
        List<OcrTextBlock> lines =
        [
            Line("엄마,", 76, 181, 60, 32), Line("나중에", 78, 202, 57, 38),
            Line("갈게", 83, 228, 45, 30), tail,
        ];
        string expected = prefix ? part + "갈게" : "갈게" + part;
        foreach (var mode in DialogueModes().Skip(1))
        {
            var request = Requested(image, lines, mode);
            Assert.Contains(request, text => text.Replace(" ", "").Contains(expected));
            Assert.DoesNotContain(part, request);
        }
    }

    [Fact]
    public void TwoConfirmedBalloonsMayShareARowButNotAStrandedFragment()
    {
        var upper = Line("바깥은", 247, 822, 57, 33);
        var middle = Line("바깥대로", 242, 844, 66, 33);
        var end = Line("심심하네~", 236, 869, 73, 30);
        var side = Line("친구들도", 171, 866, 64, 27);
        var below = Line("모조리", 176, 888, 50, 27);
        List<List<OcrTextBlock>> stacks = [[upper, middle, end], [side, below]];
        List<IReadOnlyList<OcrTextBlock>> rows = [[upper], [middle], [side, end], [below]];
        Assert.Equal(5, SpeechBalloons.ReserveWholeRows(stacks, rows, static b => b).Count);
        Assert.Equal(2, stacks.Count);

        // Losing the second stack to a suffix also invalidates the first.
        rows[^1] = [below, Line("요", 227, 891, 16, 20)];
        Assert.Empty(SpeechBalloons.ReserveWholeRows(stacks, rows, static b => b));
        Assert.Empty(stacks);
    }

    [Fact]
    public void NeighbouringConfirmedBalloonsSurviveDialogueRowSegmentation()
    {
        using var image = Picture();
        using (var g = Graphics.FromImage(image))
        using (var pen = new Pen(Color.Black, 2))
            g.DrawEllipse(pen, 160, 119, 101, 198);
        List<OcrTextBlock> lines =
        [
            Line("몇 시쯤에", 71, 181, 70, 32), Line("바깥은", 175, 181, 70, 32),
            Line("돌아올", 78, 202, 57, 38), Line("바깥대로", 182, 202, 57, 38),
            Line("거야?", 83, 228, 45, 30), Line("심심하네!", 187, 228, 45, 30),
        ];
        foreach (var mode in DialogueModes())
            Assert.Equal(new[] { "몇 시쯤에 돌아올 거야?", "바깥은 바깥대로 심심하네!" }, Requested(image, lines, mode));
    }

    [Fact]
    public void FourShortRowsNeedMarkedBalloonsOnBothSidesToOverrideTheMenuGuard()
    {
        using var image = Picture();
        using (var g = Graphics.FromImage(image))
        using (var pen = new Pen(Color.Black, 2))
            g.DrawEllipse(pen, 160, 119, 101, 198);
        var sides = Page("이거그냥", "집에가서", "정답이야.");
        List<OcrTextBlock> middle =
        [
            Line("친구들도", 180, 168, 61, 30), Line("모조리", 186, 191, 49, 30),
            Line("할일이", 183, 214, 55, 30), Line("있다", 190, 237, 41, 30),
        ];
        // With room on both sides, the same shape could be a menu.
        List<OcrTextBlock> menu = [.. sides, middle[0] with { Text = "게임시작" },
            middle[1] with { Text = "불러오기" }, middle[2] with { Text = "설정" }, middle[3] with { Text = "종료" }];
        Assert.Equal(2, SpeechBalloons.Find(menu, image)!.Count);
        var request = Requested(image, menu, ResolvedProfile.Standard);
        Assert.All(menu.Skip(sides.Count), item => Assert.Contains(item.Text, request));

        sides[0] = Line("이거그냥", 60, 181, 92, 32);
        List<OcrTextBlock> page = [.. sides, .. middle];
        foreach (var mode in DialogueModes().Cast<ResolvedProfile?>().Append(null))
            Assert.Contains("친구들도 모조리 할일이 있다", Requested(image, page, mode));

        void Reject(List<OcrTextBlock> lines, bool lettering = true) =>
            Assert.DoesNotContain(SpeechBalloons.Find(lines, image, lettering) ?? [], b => b.Contains(middle[0]));
        Reject(page, lettering: false);
        Reject([.. sides, .. middle.Take(3)]);
        Reject([.. sides.Skip(1), .. middle]); // Only two lines in the left balloon.
        var unmarked = sides.ToList();
        unmarked[1] = unmarked[1] with { Text = "Mom" };
        unmarked[5] = unmarked[5] with { Text = "out" };
        Reject([.. unmarked, .. middle]);
        Reject([.. sides.Where((_, i) => i % 2 == 1), .. middle]);

        // The other speaker is nearby, but below these rows.
        using (var g = Graphics.FromImage(image))
        using (var pen = new Pen(Color.Black, 2))
        {
            g.FillRectangle(Brushes.White, 270, 0, 180, 420);
            g.DrawEllipse(pen, 278, 230, 124, 184);
        }
        var lower = sides.Select((b, i) => i % 2 == 0 ? b :
            Line(b.Text, (int)b.Bounds.X, (int)b.Bounds.Y + 99, (int)b.Bounds.Width, (int)b.Bounds.Height)).ToList();
        Assert.Equal(2, SpeechBalloons.Find(lower, image)!.Count);
        Reject([.. lower, .. middle]);
    }

    [Theory]
    [InlineData("쇼우타.", "줄게.", 26, true)]
    [InlineData("翔太。", "あげる！", 24, true)]
    [InlineData("쇼우타.", "줄게.", 23, false)]
    [InlineData("쇼우타", "줄게.", 26, false)]
    [InlineData("쇼우타.", "줄게", 26, false)]
    [InlineData("안!", "줄게.", 26, false)]
    [InlineData("못", "줄게.", 26, false)]
    [InlineData("No.", "Jones!", 26, false)]
    [InlineData("Prof.", "Jones!", 26, false)]
    [InlineData("Come!", "Dr.", 26, false)]
    public void AShortNeighbourNeedsTwoCompleteSentencesAndAGap(string left, string last, int gap, bool separate)
    {
        using var image = Picture();
        List<OcrTextBlock> lines =
        [
            Line("좋아", 87, 181, 39, 30), Line("받아들여", 73, 203, 67, 33),
            Line(left, 86 - gap - 54, 224, 54, 32), Line(last, 86, 227, 41, 29),
        ];
        foreach (var mode in DialogueModes().Skip(1))
        {
            var request = Requested(image, lines, mode);
            if (separate)
            {
                Assert.Contains(left, request);
                Assert.Contains(request, t => t.Replace(" ", "") == "좋아받아들여" + last);
            }
            else Assert.Contains(request, t => t.Replace(" ", "").Contains(left + last));
        }
    }

    [Theory]
    [InlineData(196)]
    [InlineData(197)]
    [InlineData(198)]
    public void EnlargingARubyBaseCannotClaimTheNextLineTwice(int top)
    {
        using var image = Picture();
        List<OcrTextBlock> lines =
        [
            Line("なん", 72, 168, 16, 13), Line("何時に", 71, 181, 70, 32), Line("帰る？", 78, top, 57, 32),
        ];
        foreach (var mode in DialogueModes().Cast<ResolvedProfile?>().Append(null))
            Assert.Equal("何時に帰る？", string.Concat(Requested(image, lines, mode)));
    }

    [Fact]
    public void AnUncertainOrRepeatedSourceCannotBeExchangedForABalloon()
    {
        var first = Line("何時に", 71, 181, 70, 32);
        var second = Line("帰る？", 78, 197, 57, 32);
        List<OcrTextBlock> rows = [first, second];
        var unknown = GroupingTrace.WithMembers(rows, new GroupingTrace());
        Assert.Empty(SpeechBalloons.Replace(unknown, [rows], rows, null));
        Assert.Equal(rows, unknown.Select(g => g.Output));

        List<TextGroup> duplicate = [new(first, rows), new(second, [second])];
        Assert.Empty(SpeechBalloons.Replace(duplicate, [rows], rows, null));
        Assert.Equal(rows, duplicate.Select(g => g.Output));
    }

    [Fact]
    public void FullSizeKanaAboveAPaddedLineReachTranslation()
    {
        using var image = new Bitmap(800, 740);
        List<OcrTextBlock> lines =
        [
            Line("きみか", 280, 486, 82, 34) with { LayoutGlyphHeight = 27.9 },
            Line("この子たちのトレーナー？", 271, 510, 304, 69) with { LayoutGlyphHeight = 29.9 },
        ];
        foreach (var mode in DialogueModes().Append(ResolvedProfile.Interface).Cast<ResolvedProfile?>().Append(null))
            Assert.Equal("きみかこの子たちのトレーナー？", string.Concat(Requested(image, lines, mode)));
    }

    [Fact]
    public void AReadingElsewhereCannotDuplicateAnOverlappingBalloon()
    {
        using var image = Picture();
        List<OcrTextBlock> lines =
        [
            Line("몇 시쯤에", 71, 181, 70, 32), Line("돌아올", 78, 197, 57, 32),
            Line("거야?", 83, 213, 45, 32), Line("ほん", 300, 320, 24, 14), Line("本当なの", 290, 333, 120, 32),
        ];
        foreach (var mode in DialogueModes().Cast<ResolvedProfile?>().Append(null))
            Assert.Equal(new[] { "몇 시쯤에 돌아올 거야?", "本当なの" }, Requested(image, lines, mode));
    }

    [Theory]
    [InlineData("はい", "、次へ", 10, 0, -4)]
    [InlineData("はい", "、次へ", 16, 18, 2)]
    [InlineData("はい", "そう", 16, 1, 0)]
    [InlineData("こん", "にちは", 16, 8, 0)]
    [InlineData("みえ", "ません", 16, 6, 0)]
    public void RawKanaFragmentsCanMakeUpTheirOwnLine(string first, string second, int height, int gap, int dy)
    {
        using var image = new Bitmap(460, 420);
        List<OcrTextBlock> lines =
        [
            Line(first, 220, 254, 33, 16), Line(second, 253 + gap, 262 - height / 2 + dy, 50, height),
            Line("国語なの？", 200, 268, 190, 36), Line("知らなかった！", 200, 309, 190, 36),
        ];
        foreach (var mode in DialogueModes())
        {
            var request = Requested(image, lines, mode);
            // A short first line grouped with the passage keeps JoinLines' separator.
            string separator = request.Length == 1 ? " " : "";
            Assert.Equal(first + second + separator + "国語なの？知らなかった！", string.Concat(request));
        }
    }

    [Theory]
    [InlineData("みえ", "ません", 16, -1)]
    [InlineData("みえ", "ません", 16, 0)]
    [InlineData("みえ", "ません", 16, 9)]
    [InlineData("こん", "にちは", 16, 19)]
    [InlineData("はい", "、次へ", 9, 0)]
    [InlineData("はい", "、次へ", 10, -2)]
    public void AShortReplyAboveAPassageIsNotClaimedAsRuby(string first, string second, int height, int gap)
    {
        using var image = new Bitmap(460, 420);
        List<OcrTextBlock> lines =
        [
            Line(first, 220, 254, 33, 16), Line(second, 253 + gap, 262 - height / 2, 50, height),
            Line("国語なの？", 200, 268, 190, 36), Line("知らなかった！", 200, 309, 190, 36),
        ];
        foreach (bool withImage in new[] { true, false })
            foreach (var mode in DialogueModes())
            {
                var sent = Requested(image, lines, mode, withImage);
                Assert.Equal(first + second + "国語なの？知らなかった！", string.Concat(sent).Replace(" ", ""));
            }
    }

    [Theory]
    [InlineData("に", "ほん", "日本語なの？", 200, 190, -1)]
    [InlineData("とう", "きょう", "東京大学", 200, 190, 1)]
    [InlineData("こう", "てい", "校庭で出会った人々の話を聞きました。", 54, 405, -1)]
    [InlineData("ほん", "とう", "本当なの？", 200, 190, 16)]
    public void NearbyReadingsStillBelongToTheirWriting(string a, string b, string text, int x, int w, int gap)
    {
        using var image = new Bitmap(460, 420);
        List<OcrTextBlock> lines =
        [
            Line(a, 220, 254, 33, 16), Line(b, 253 + gap, 254, 50, 16),
            Line(text, x, 268, w, 36), Line("知らなかった！", 200, 309, 190, 36),
        ];
        foreach (bool withImage in new[] { true, false })
            foreach (var mode in DialogueModes())
                Assert.Equal(text + "知らなかった！", string.Concat(Requested(image, lines, mode, withImage)).Replace(" ", ""));
    }

    [Fact]
    public void AFullKanaRowRemainsIndependentOfThePassageUnderIt()
    {
        using var image = new Bitmap(460, 420);
        List<OcrTextBlock> lines =
        [
            Line("はい", 220, 254, 33, 16), Line("、次へ", 254, 254, 50, 16),
            Line("国語なの？", 200, 268, 190, 36), Line("知らなかった！", 200, 309, 190, 36),
        ];
        Assert.Contains("はい、次へ", Requested(image, lines, ResolvedProfile.Standard));
        foreach (var mode in DialogueModes().Append(ResolvedProfile.Interface).Cast<ResolvedProfile?>().Append(null))
            Assert.Equal("はい、次へ国語なの？知らなかった！", string.Concat(Requested(image, lines, mode)));
    }

    [Theory]
    [InlineData(171, 181, 99, 32)]
    [InlineData(2, 173, 70, 28)]
    public void ASeparateRowBesideABalloonIsNotASuffix(int x, int y, int width, int height)
    {
        using var image = Picture();
        var lines = Page("몇 시쯤에", "돌아올", "거야?").Where((_, i) => i % 2 == 0).ToList();
        // Too close for dialogue's general 1.5-height row gap, but outside this balloon.
        lines.Add(Line("옆집에서", x, y, width, height));
        var request = Requested(image, lines, ResolvedProfile.Subtitle);
        Assert.Contains("몇 시쯤에 돌아올 거야?", request);
        Assert.Contains("옆집에서", request);
    }

    [Theory]
    [InlineData("遊戲開始", "環境設定", "離開")]
    [InlineData("開始新遊戲", "環境設定", "退出")]
    [InlineData("게임 시작", "환경 설정", "종료")]
    [InlineData("새게임시작", "환경설정", "종료")]
    [InlineData("게임시작", "환경설정", "종료...")]
    [InlineData("メニュー画面", "オプション", "全終了")]
    [InlineData("New game", "Settings", "Quit")]
    [InlineData("게임시작", "설정", "종료")]
    [InlineData("게임시작", "환경설정", "종료")]
    public void AShortMenuCannotBorrowAPunctuationMarkFromAnotherSpeaker(string first, string middle, string last)
    {
        using var image = Picture();
        var lines = Page(first, middle, last);
        foreach (var mode in DialogueModes().Cast<ResolvedProfile?>().Append(null))
        {
            var request = Requested(image, lines, mode);
            Assert.Equal(new[] { first, middle, last, "Mom, I'm going out." }.Order(), request.Order());
        }
    }

    [Fact]
    public void AnOutlineCannotRecombineTwoFinishedCaptions()
    {
        using var image = Picture();
        List<OcrTextBlock> rows = [Line("Stay here!", 71, 181, 70, 32), Line("ここにいて！", 78, 205, 57, 32)];
        Assert.Null(SpeechBalloons.Find(rows, image));
        foreach (var mode in DialogueModes().Cast<ResolvedProfile?>().Append(null))
            Assert.Equal(rows.Select(r => r.Text), Requested(image, rows, mode));

        rows = [Line("Stay", 71, 164, 70, 32), Line("here!", 78, 188, 57, 32),
            Line("ここに", 78, 212, 57, 32), Line("いてね！", 78, 236, 57, 32)];
        Assert.Null(SpeechBalloons.Find(rows, image));
        foreach (var mode in DialogueModes())
            Assert.Equal(new[] { "Stay here!", "ここにいてね！" }, Requested(image, rows, mode));
    }

    private static List<OcrTextBlock> Captions(string a, string b, string c, string d) =>
    [
        Line(a, 56, 300, 196, 28), Line(c, 524, 302, 168, 28),
        Line(b, 70, 332, 168, 28), Line(d, 524, 334, 168, 28),
    ];

    [Theory]
    [InlineData("I will wait for", "you here.", "ここでずっと", "待っているよ。")]
    [InlineData("等到太陽升起", "再出發吧。", "내일 아침이 오면", "출발하자!")]
    [InlineData("내일 아침이 오면", "출발하자!", "I will wait for", "you here.")]
    public void TwoLowerCaptionsContinueWithinTheirOwnColumns(string a, string b, string c, string d)
    {
        using var image = new Bitmap(800, 450);
        var rows = Captions(a, b, c, d);
        foreach (var mode in DialogueModes())
        {
            var request = Requested(image, rows, mode);
            Assert.Equal(new[] { a + b, c + d }.Select(t => t.Replace(" ", "")),
                request.Select(t => t.Replace(" ", "")));
            var tight = mode with { Auto = mode.Auto with { MaxStackGap = .1 } };
            Assert.Equal(4, Group(image, rows, tight).Count);
        }
        Assert.Null(SpeechBalloons.Find(rows, image));
        Assert.Equal(4, Group(image, rows, ResolvedProfile.Interface).Count);
        Assert.Equal(4, Group(image, rows, ResolvedProfile.Interface with { Merge = RealtimeMerge.Lines }).Count);
    }

    [Theory]
    [InlineData("Guide", "read the instructions.", "ここでずっと", "待っているよ。")]
    [InlineData("Alice Johnson", "will help you.", "ここでずっと", "待っているよ。")]
    [InlineData("Choose language", "Change the display.", "アカウント情報", "確認してください。")]
    [InlineData("I will wait for", "you here.", "Alice とふたりで", "待っているよ。")]
    [InlineData("I will wait for", "you here", "ここでずっと", "待っているよ。")]
    [InlineData("等到太陽升起", "再出發吧。", "ここでずっと", "待っているよ。")]
    public void LabelsNamesAndIncompleteSpeechAreNotPairedSubtitles(string a, string b, string c, string d)
    {
        using var image = new Bitmap(800, 450);
        var rows = Captions(a, b, c, d);
        Assert.Null(SpeechBalloons.Find(rows, image, allowSideBySideCaptions: true));
    }

    [Fact]
    public void BothColumnsMustFillAnOtherwiseEmptySubtitleArea()
    {
        using var image = new Bitmap(800, 450);
        var rows = Captions("I will wait for", "you here.", "ここでずっと", "待っているよ。");
        void Reject(List<OcrTextBlock> lines) =>
            Assert.Null(SpeechBalloons.Find(lines, image, allowSideBySideCaptions: true));

        Reject([.. rows, Line("Score", 12, 5, 120, 28)]);
        Reject([.. rows.Select(r => r with { LayoutBounds = new Rect(r.LayoutBounds.X, r.LayoutBounds.Y - 100,
            r.LayoutBounds.Width, r.LayoutBounds.Height) })]);
        Reject([rows[0], rows[1], rows[2], Line(rows[3].Text, 524, 359, 168, 28)]);
        Reject([Line(rows[0].Text, 112, 300, 84, 28), rows[1], rows[2], rows[3]]);
        Reject([rows[0], Line(rows[1].Text, 270, 302, 168, 28), rows[2], Line(rows[3].Text, 270, 334, 168, 28)]);
    }

    [Theory]
    [InlineData("雨が", "しばらく", "続いた")]
    [InlineData("雨が", "いつまでも", "続いた")]
    [InlineData("몇 시쯤에", "돌아올", "거야")]
    public void UnpunctuatedLetteringNeedsANearbyConfirmedSpeaker(string first, string middle, string last)
    {
        using var image = Picture();
        var page = Page(first, middle, last);
        var alone = page.Where((_, i) => i % 2 == 0).ToList();
        Assert.Null(SpeechBalloons.Find(alone, image));
        alone.Add(Line("Score?", 360, 340, 88, 32));
        Assert.Null(SpeechBalloons.Find(alone, image));

        var stacks = SpeechBalloons.Find(page, image);
        Assert.NotNull(stacks);
        Assert.Equal(2, stacks.Count);
        var markedOnly = SpeechBalloons.Find(page, image, lettering: false);
        Assert.NotNull(markedOnly);
        Assert.Equal("Mom,", Assert.Single(markedOnly)[0].Text);
    }
}
