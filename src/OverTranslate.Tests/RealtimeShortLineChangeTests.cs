using System.Drawing;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;
using Session = OverTranslate.Services.Realtime.RealtimeTranslationSession;

namespace OverTranslate.Tests;

public class RealtimeShortLineChangeTests
{
    private const string Old = "우리 오늘도 만날 수가 있어?";
    private const string New = "우리 오늘도 만날 수가 없어?";

    private static OcrTextBlock Group(string text, double? score = .98) =>
        new(text, new Rect(71, 181, 70, 77),
            [new(71, 181, 70, 32), new(78, 202, 57, 38), new(83, 228, 45, 30)], Confidence: score);

    [Theory]
    [InlineData(Old, New)]
    [InlineData("오늘 오후 세 시에 다시 만나자.", "오늘 오후 네 시에 다시 만나자.")]
    [InlineData("그 사람이 지수라고 했어요.", "그 사람이 민수라고 했어요.")]
    [InlineData("今天你下班以後可以來見我嗎？", "今天你下班以後不可以來見我嗎？")]
    [InlineData("今天我們需要準備三張車票。", "今天我們需要準備五張車票。")]
    [InlineData("今天來接我的人就是小明。", "今天來接我的人就是小林。")]
    [InlineData("明日はここで会えますか？", "明日はここで会えませんか？")]
    [InlineData("明日は駅前で三時に会いましょう。", "明日は駅前で四時に会いましょう。")]
    [InlineData("今日の担当は田中さんです。", "今日の担当は山田さんです。")]
    [InlineData("We can leave at noon.", "We cannot leave at noon.")]
    [InlineData("We need 3 more tickets.", "We need 8 more tickets.")]
    [InlineData("Meet Alice at the gate.", "Meet Alex at the gate.")]
    public void Short_rows_replacing_one_word_need_two_matching_reads(string before, string after)
    {
        var tracker = new DialogueReadingTracker();
        var shown = tracker.Merge([], [Group(before), Group("Still here")]).Lines;
        var once = tracker.Merge(shown, [Group(after), Group("Still here")]);
        Assert.False(once.Changed);
        Assert.Equal(before, once.Blocks[0].Text);
        Assert.True(tracker.HasPendingShortRowChange);
        Assert.True(tracker.TryTakeConfirmation());

        var twice = tracker.Merge(once.Lines, [Group(after), Group("Still here")]);
        Assert.True(twice.Changed);
        Assert.Equal((1, 1, 0, 0), (twice.Improved, twice.Kept, twice.Added, twice.Dropped));
        Assert.Equal(after, twice.Blocks[0].Text);
        Assert.Equal(after, twice.Lines[0].Text);
        Assert.Equal("Still here", twice.Blocks[1].Text);
        Assert.False(tracker.HasPendingShortRowChange);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_a_pending_edit_forces_fresh_OCR_on_a_still_picture(bool persists)
    {
        // The old and new pictures stand in for the same balloon with one changed glyph.
        using var picture = new Bitmap(460, 420);
        using (var canvas = Graphics.FromImage(picture))
        using (var pen = new Pen(Color.Black, 2))
        {
            canvas.Clear(Color.White);
            canvas.DrawEllipse(pen, 56, 119, 101, 198);
        }

        var mode = ResolvedProfile.Standard;
        var state = new RealtimeRegionState(layout: mode.Layout);
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) => FrameFingerprint.Capture(picture, areas);
        FrameFingerprint Ends(IReadOnlyList<Rectangle> zones) => FrameFingerprint.CaptureEnds(picture, zones);
        RealtimeReadReason Poll() => state.Examine(Capture, dialogue: true, Ends);
        Session.ConfirmationRead Choice() => Session.ChooseConfirmationRead(
            false, false, false, state.CanReuseLastRead);

        List<OcrTextBlock> Recognise(string last)
        {
            OcrTextBlock Row(string text, Rect r) => new(text, r, Confidence: .98, LayoutBounds: r,
                LayoutScript: LayoutScriptDetection.For(text), LayoutGlyphHeight: r.Height * .65);
            var rows = Group(Old).Lines;
            var groups = OcrService.GroupRealtime(
                [Row("우리 오늘도", rows[0]), Row("만날 수가", rows[1]), Row(last, rows[2])],
                picture.Height, mode, edges: new PanelEdges(picture));
            var block = Assert.Single(Session.RejectShortReadings(
                Session.RejectCollapsedBlocks(groups, picture.Height, 1), 1, mode.ConfidenceFloor));
            Assert.Equal(3, block.Lines.Count);
            Assert.Equal(RealtimeBlockMode.Subtitle, block.ReadAs);
            return [block];
        }

        // As in ReadRegionAsync, remember the raw read but mark the merged lines as rendered.
        bool Merge(IReadOnlyList<OcrTextBlock> read)
        {
            state.RememberRead(read);
            var merged = state.Dialogue.Merge(state.RenderedLines, read);
            var zones = RealtimeRegionState.BuildEndZones(read, picture.Size, RealtimeTextOrientation.Horizontal);
            state.MarkRendered([new(71, 181, 70, 77)], Capture, merged.Lines, zones, Ends);
            return merged.Changed;
        }

        Assert.True(Merge(Recognise("있어?")));
        Assert.Equal(Old, state.RenderedText);
        Assert.Equal(RealtimeReadReason.TextChanged, Poll());
        Assert.Equal(Session.ConfirmationRead.ReuseLastRead, Choice());
        Assert.False(Merge(state.LastRead));
        using (var canvas = Graphics.FromImage(picture))
            canvas.FillRectangle(Brushes.Black, 83, 228, 17, 20);

        Assert.Equal(RealtimeReadReason.TextChanged, Poll());
        Assert.Equal(Session.ConfirmationRead.Recognise, Choice());
        Assert.False(Merge(Recognise("없어?")));
        Assert.Equal(Old, state.RenderedText);
        Assert.Equal(New, Assert.Single(state.LastRead).Text);
        Assert.Equal(RealtimeReadReason.TextChanged, Poll());
        Assert.True(state.SamePictureAsRead);
        Assert.False(state.CanReuseLastRead);
        Assert.Equal(Session.ConfirmationRead.Recognise, Choice());

        Assert.Equal(persists, Merge(Recognise(persists ? "없어?" : "있어?")));
        Assert.Equal(persists ? New : Old, state.RenderedText);
        if (persists)
        {
            Assert.Equal(RealtimeReadReason.TextChanged, Poll());
            Assert.Equal(Session.ConfirmationRead.ReuseLastRead, Choice());
            Assert.False(Merge(state.LastRead));
        }
        for (int i = 0; i < 2 * RealtimeRegionState.IdleScanPolls; i++)
            Assert.Equal(RealtimeReadReason.Nothing, Poll());
    }

    [Theory]
    [InlineData(.80, .80, true)]
    [InlineData(.80, .799, false)]
    [InlineData(.98, .96, true)]
    [InlineData(.98, .959, false)]
    [InlineData(.98, null, false)]
    public void Low_or_missing_confidence_cannot_displace_a_good_reading(double old, double? score, bool accepted)
    {
        var tracker = new DialogueReadingTracker();
        var once = tracker.Merge([new(Old, old)], [Group(New, score)]);
        Assert.False(once.Changed);
        Assert.Equal(accepted, tracker.HasPendingShortRowChange);
        Assert.Equal(accepted, tracker.Merge(once.Lines, [Group(New, score)]).Changed);
    }

    [Fact]
    public void A_different_candidate_or_a_shifted_source_row_starts_over_even_at_the_same_outer_bounds()
    {
        var tracker = new DialogueReadingTracker();
        RenderedLine[] shown = [new(Old, .98)];
        var next = Group(New);
        var moved = next with { SourceLineBounds = [next.Lines[0], new(85, 202, 40, 38), next.Lines[2]] };
        Assert.False(tracker.Merge(shown, [next]).Changed);
        Assert.False(tracker.Merge(shown, [Group("우리 오늘도 만날 수가 있니?")]).Changed);
        Assert.False(tracker.Merge(shown, [next]).Changed);
        Assert.False(tracker.Merge(shown, [moved]).Changed);
        Assert.True(tracker.Merge(shown, [moved]).Changed);
    }

    [Fact]
    public void Alternating_edits_spend_the_existing_budget_and_a_busy_recogniser_returns_its_slot()
    {
        var tracker = new DialogueReadingTracker();
        RenderedLine[] shown = [new(Old, .98)];
        tracker.Merge(shown, [Group(New)]);
        Assert.True(tracker.TryTakeConfirmation());
        tracker.RecognitionUnavailable();
        for (int i = 0; i < DialogueReadingTracker.MaxConfirmationReads; i++)
        {
            Assert.True(tracker.TryTakeConfirmation());
            var changed = i % 2 == 0 ? "우리 오늘도 만날 수가 있니?" : New;
            Assert.False(tracker.Merge(shown, [Group(changed)]).Changed);
        }
        Assert.False(tracker.TryTakeConfirmation());
        Assert.False(tracker.HasPendingShortRowChange);
    }

    [Theory]
    [InlineData(11, 1, true, false)]  // Below the sentence tolerance: a new sentence at once.
    [InlineData(12, 1, false, true)]
    [InlineData(12, 3, false, true)]  // Just inside the 30% reread tolerance.
    [InlineData(12, 4, true, false)]
    [InlineData(35, 1, false, true)]  // Three short rows.
    [InlineData(36, 1, false, false)]
    public void Only_held_text_on_short_rows_earns_a_second_look(
        int length, int edits, bool immediate, bool confirm)
    {
        var shown = new string('a', length);
        var read = new string('b', edits) + shown[edits..];
        var tracker = new DialogueReadingTracker();
        var first = tracker.Merge([new(shown, .98)], [Group(read)]);
        Assert.Equal(immediate, first.Changed);
        Assert.Equal(confirm, tracker.HasPendingShortRowChange);
        Assert.Equal(confirm, tracker.Merge(first.Lines, [Group(read)]).Changed);
    }

    [Fact]
    public void A_settle_then_read_passage_confirms_text_but_keeps_its_normal_timing_afterward()
    {
        using var frame = new Bitmap(150, 260);
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) => FrameFingerprint.Capture(frame, areas);
        var state = new RealtimeRegionState(layout: RealtimeBlockMode.Subtitle);
        var read = Group(New);
        var first = state.Dialogue.MergePanel([new(Old, .98)], [read]);
        state.RememberRead([read]);
        state.MarkRendered([new(71, 181, 70, 77)], Capture, first.Lines);
        Assert.False(first.Changed);
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture, dialogue: false));
        Assert.True(state.Dialogue.MergePanel(first.Lines, [read]).Changed);
        Assert.False(state.Dialogue.NeedsConfirmation);
    }

    [Fact]
    public void Reset_forgets_pending_edits_and_a_genuine_score_gain_still_wins_immediately()
    {
        var tracker = new DialogueReadingTracker();
        RenderedLine[] shown = [new(Old, .95)];
        Assert.False(tracker.Merge(shown, [Group(New, .97)]).Changed);
        Assert.True(tracker.HasPendingShortRowChange);
        tracker.Reset();
        Assert.False(tracker.HasPendingShortRowChange);
        Assert.False(tracker.Merge(shown, [Group(New, .97)]).Changed);
        tracker.Reset();
        Assert.True(tracker.Merge(shown, [Group(New, .971)]).Changed);
        Assert.False(tracker.HasPendingShortRowChange);
    }

    [Theory]
    [InlineData("I hear, Mr, yes.", "I hear. Mr! yes.")]
    [InlineData("I am on bus 103.", "I am on bus 103")]
    [InlineData("abcde1234567", "fbcde1234568")]
    public void Punctuation_or_changes_spread_across_the_group_cannot_confirm(string old, string updated)
    {
        var tracker = new DialogueReadingTracker();
        Assert.False(tracker.Merge([new(old, .98)], [Group(updated)]).Changed);
        Assert.False(tracker.NeedsConfirmation);
    }

    [Fact]
    public void Existing_layout_and_typing_guards_are_preserved()
    {
        RenderedLine[] shown = [new(Old, .98)];
        var single = Group(New) with { SourceLineBounds = null };
        var fragments = Group(New) with { SourceLineBounds = [new(0, 0, 40, 20), new(42, 0, 40, 20)] };
        foreach (var block in new[] { single, fragments, Group(New) with { ReadAs = RealtimeBlockMode.Panel },
            Group(Old.Replace("?", "!")), Group(Old[..^2]), Group(Old.Replace(" ", "")) })
        {
            var tracker = new DialogueReadingTracker();
            Assert.False(tracker.Merge(shown, [block]).Changed);
            Assert.False(tracker.NeedsConfirmation);
        }
        foreach (var state in new[] { new RealtimeRegionState(RealtimeTextOrientation.Vertical),
            new RealtimeRegionState(layout: RealtimeBlockMode.Panel) })
        {
            Assert.False(state.Dialogue.Merge(shown, [Group(New)]).Changed);
            Assert.False(state.Dialogue.NeedsConfirmation);
        }

        var typing = new DialogueReadingTracker();
        Assert.False(typing.Merge(shown, [Group(Old + "a")]).Changed);
        Assert.True(typing.HasPendingEnding);
        Assert.False(typing.HasPendingShortRowChange);
        Assert.False(typing.Merge(shown, [Group(Old + "ab")]).Changed);
        Assert.True(typing.Merge(shown, [Group(Old + "abcd")]).Changed);
        Assert.False(typing.HasPendingShortRowChange);
    }
}
