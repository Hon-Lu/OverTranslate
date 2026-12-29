using System.Drawing;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class RealtimeShortRowPollingTests
{
    private const string Before = "우리 오늘도 만날 수가 있어?";
    private const string After = "우리 오늘도 만날 수가 없어?";

    [Theory]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    public void A_change_in_one_tightly_stacked_row_is_read_then_confirmed(int pitch)
    {
        foreach (var profile in new[] { ResolvedProfile.Standard, ResolvedProfile.Subtitle })
        {
            using var frame = new Bitmap(460, 420);
            var state = new RealtimeRegionState(layout: profile.Layout);
            FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) => FrameFingerprint.Capture(frame, areas);
            FrameFingerprint Ends(IReadOnlyList<Rectangle> zones) => FrameFingerprint.CaptureEnds(frame, zones);
            RealtimeReadReason Poll() => state.Examine(Capture, dialogue: true, Ends);

            void Paint(int stroke)
            {
                using var canvas = Graphics.FromImage(frame);
                using var pen = new Pen(Color.Black, 2);
                canvas.Clear(Color.White);
                canvas.DrawEllipse(pen, 56, 119, 101, 198);
                canvas.FillRectangle(Brushes.Black, stroke, 189 + pitch * 2, 4, 16);
            }

            OcrTextBlock Word(string text, int x, int width, int row)
            {
                var box = new Rect(x, 181 + pitch * row, width, 32);
                return new(text, box, Confidence: .98, LayoutBounds: box,
                    LayoutScript: LayoutScriptDetection.For(text), LayoutGlyphHeight: 20.8);
            }

            bool Read(string last)
            {
                var blocks = OcrService.GroupRealtime(
                    [Word("우리 오늘도", 71, 70, 0), Word("만날 수가", 78, 57, 1), Word(last, 83, 45, 2)],
                    frame.Height, profile, edges: new PanelEdges(frame));
                Assert.Equal(3, Assert.Single(blocks).Lines.Count);
                state.RememberRead(blocks);
                var result = state.Dialogue.Merge(state.RenderedLines, blocks);
                var zones = RealtimeRegionState.BuildEndZones(blocks, frame.Size, RealtimeTextOrientation.Horizontal);
                state.MarkRendered([new(71, 181, 70, 32 + 2 * pitch)], Capture, result.Lines, zones, Ends);
                return result.Changed;
            }

            Paint(89);
            Assert.True(Read("있어?"));
            Assert.Equal(RealtimeReadReason.TextChanged, Poll());
            Assert.True(state.CanReuseLastRead);
            Assert.False(Read("있어?"));
            Assert.Equal(RealtimeReadReason.Nothing, Poll());

            Paint(109);
            Assert.Equal(RealtimeReadReason.Nothing, Poll());
            Assert.False(state.TextStillSinceRead);
            Assert.Equal(RealtimeReadReason.TextChanged, Poll());
            Assert.False(state.CanReuseLastRead);
            Assert.False(Read("없어?"));
            Assert.Equal(Before, state.RenderedText);
            Assert.True(state.Dialogue.HasPendingShortRowChange);
            Assert.Equal(RealtimeReadReason.TextChanged, Poll());
            Assert.False(state.CanReuseLastRead);
            Assert.True(Read("없어?"));
            Assert.Equal(After, state.RenderedText);
        }
    }

    [Theory]
    [InlineData(0, 0, 32)]   // Same row.
    [InlineData(0, 12, 32)]  // Just below 40% of the greater height.
    [InlineData(0, 16, 24)]  // Tops are 16 apart, centres only 12.
    [InlineData(14, 13, 32)] // A sloping line.
    [InlineData(64, 24, 32)] // Almost side by side.
    public void Fragments_do_not_earn_a_source_row_watch_or_confirmation(int dx, int dy, int height)
    {
        var tracker = new DialogueReadingTracker();
        var block = new OcrTextBlock(After, new Rect(0, 0, 140, 60),
            [new(0, 0, 70, 32), new(dx, dy, 70, height)], Confidence: .99);
        Assert.False(tracker.WatchesShortRows(block));
        Assert.False(tracker.Merge([new(Before, .99)], [block]).Changed);
        Assert.False(tracker.HasPendingShortRowChange);
    }

    private static FrameFingerprint Changes(int light, int dark, int contrast = 80, int offset = 0, bool flicker = false)
    {
        var values = Enumerable.Repeat((byte)128, 3 * 256).ToArray();
        Array.Fill(values, (byte)(128 + contrast), offset, light);
        Array.Fill(values, (byte)(128 - contrast), offset + light, dark);
        if (flicker) values[300] = 64;
        return new FrameFingerprint(values);
    }

    [Fact]
    public void A_row_edit_needs_local_contrast_in_both_directions()
    {
        var original = Changes(0, 0);
        Assert.True(Changes(9, 4, 41).RowEdit(original, original).Moved);
        Assert.False(Changes(9, 4, 40).RowEdit(original, original).Moved);
        Assert.False(Changes(8, 4).RowEdit(original, original).Moved);
        Assert.False(Changes(10, 3).RowEdit(original, original).Moved);
        Assert.False(Changes(8, 8, offset: 248).RowEdit(original, original).Moved); // Two different rows.
        Assert.False(Changes(0, 256).RowEdit(original, original).Moved); // Fading or added strokes.

        var edit = Changes(9, 7);
        Assert.Equal((true, false), edit.RowEdit(original, original));
        Assert.Equal((true, true), Changes(9, 7, flicker: true).RowEdit(original, edit));
    }

    private static OcrTextBlock Stack() => new(Before, new Rect(0, 0, 80, 96),
        [new(0, 0, 80, 32), new(0, 32, 80, 32), new(0, 64, 80, 32)], Confidence: .99);

    [Fact]
    public void Motion_must_stop_and_a_false_alarm_cannot_disable_a_later_edit()
    {
        var state = new RealtimeRegionState();
        var still = Changes(0, 0);
        var moving = Changes(9, 7);
        var updated = Changes(12, 8, offset: 40);
        var current = still;
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) => areas?.Count == 3 ? current : still;
        void Read()
        {
            state.RememberRead([Stack()]);
            state.MarkRendered([new(0, 0, 80, 96)], Capture, Before);
        }
        Read();
        for (int i = 0; i < 30; i++)
        {
            current = i % 2 == 0 ? moving : still;
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        }

        current = moving;
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        state.MarkScanned(Capture);
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture));
        Read(); // The same words, so a short blink must now be given longer.
        current = still;
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        current = updated;
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture));
    }

    [Fact]
    public void An_edit_before_the_first_confirmation_cannot_reuse_the_unedited_words()
    {
        var state = new RealtimeRegionState();
        var still = Changes(0, 0);
        var current = still;
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) => areas?.Count == 3 ? current : still;
        var stack = Stack();
        var result = state.Dialogue.Merge([], [stack]);
        state.RememberRead([stack]);
        state.MarkRendered([new(0, 0, 80, 96)], Capture, result.Lines);
        Assert.True(state.Dialogue.NeedsConfirmation);
        current = Changes(9, 7);
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture, dialogue: true));
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture, dialogue: true));
        Assert.False(state.CanReuseLastRead);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public void A_short_row_interrupted_by_motion_needs_two_fresh_readings(
        bool returns, bool persists, bool otherRowFlickers)
    {
        var state = new RealtimeRegionState();
        var still = Changes(0, 0);
        var candidate = Changes(9, 7);
        var other = Changes(9, 7, offset: 64);
        var current = still;
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) => areas?.Count == 3 ? current : still;
        RealtimeReadReason Poll() => state.Examine(Capture, dialogue: true);
        bool Read(string text)
        {
            var block = Stack() with { Text = text };
            state.RememberRead([block]);
            var result = state.Dialogue.Merge(state.RenderedLines, [block]);
            state.MarkRendered([new(0, 0, 80, 96)], Capture, result.Lines);
            return result.Changed;
        }

        Assert.True(Read(Before));
        Assert.Equal(RealtimeReadReason.TextChanged, Poll());
        Assert.False(Read(Before));
        current = candidate;
        Assert.Equal(RealtimeReadReason.Nothing, Poll());
        Assert.Equal(RealtimeReadReason.TextChanged, Poll());
        Assert.False(Read(After));
        Assert.True(state.Dialogue.HasPendingShortRowChange);

        for (int i = 0; i < 64; i++)
        {
            current = i % 2 == 0 ? other : still;
            Assert.Equal(RealtimeReadReason.Nothing, Poll());
            Assert.False(state.Dialogue.HasPendingShortRowChange);
            Assert.False(state.Dialogue.NeedsConfirmation);
        }

        current = Changes(9, 7, offset: returns ? 0 : 64, flicker: otherRowFlickers);
        Assert.Equal(RealtimeReadReason.Nothing, Poll());
        current = returns ? candidate : other;
        Assert.Equal(RealtimeReadReason.TextChanged, Poll());
        Assert.False(state.CanReuseLastRead);
        Assert.False(Read(After));
        Assert.Equal(Before, state.RenderedText);
        Assert.Equal(RealtimeReadReason.TextChanged, Poll());
        Assert.False(state.CanReuseLastRead);
        Assert.Equal(persists, Read(persists ? After : Before));
        Assert.Equal(persists ? After : Before, state.RenderedText);
    }

    [Fact]
    public void Interrupting_a_short_row_preserves_a_typed_ending()
    {
        var tracker = new DialogueReadingTracker();
        var first = Stack() with { Text = After };
        var second = new OcrTextBlock("Wait for the train.", new Rect(0, 120, 320, 30), Confidence: .99);
        var result = tracker.Merge([new(Before, .99), new("Wait for the train", .99)], [first, second]);
        Assert.True(tracker.HasPendingShortRowChange);
        Assert.True(tracker.HasPendingEnding);
        Assert.True(tracker.ForgetShortRowChanges());
        Assert.False(tracker.HasPendingShortRowChange);
        Assert.True(tracker.HasPendingEnding);
        var again = tracker.Merge(result.Lines, [first, second]);
        Assert.Equal(Before, again.Lines[0].Text);
        Assert.Equal(second.Text, again.Lines[1].Text);
    }

    [Fact]
    public void No_extra_sampling_for_columns_panels_or_dense_readings()
    {
        var still = Changes(0, 0);
        foreach (var (state, blocks) in new (RealtimeRegionState, OcrTextBlock[])[]
        {
            (new(RealtimeTextOrientation.Vertical), [Stack()]),
            (new(layout: RealtimeBlockMode.Panel), [Stack()]),
            (new(), [Stack() with { ReadAs = RealtimeBlockMode.Panel }]),
            (new(), [Stack() with { Text = new string('a', 36) }]),
            (new(), [Stack() with { SourceLineBounds = null }]),
            (new(), Enumerable.Repeat(Stack(), 12).ToArray())
        })
        {
            FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas)
            {
                if (areas is not null) Assert.Equal(blocks.Length, areas.Count);
                return still;
            }
            state.RememberRead(blocks);
            state.MarkRendered(Enumerable.Repeat(new Rectangle(0, 0, 80, 96), blocks.Length).ToArray(), Capture, Before);
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        }
    }
}
