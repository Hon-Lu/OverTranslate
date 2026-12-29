using System.Drawing;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class RealtimeShortLabelPollingTests
{
    private static OcrTextBlock Label(string text, int row = 0) =>
        new(text, new Rect(20, 20 + 42 * row, 120, 32), Confidence: .99);

    private static FrameFingerprint LabelPixels(int grids, params int[] changed)
    {
        var cells = Enumerable.Repeat((byte)128, 256 * grids).ToArray();
        foreach (int grid in changed)
        {
            int start = grid * 256 + 3 * 32;
            Array.Fill(cells, (byte)208, start, 9);
            Array.Fill(cells, (byte)48, start + 9, 7);
        }
        return new FrameFingerprint(cells);
    }

    [Theory]
    [InlineData("開啟提示", "關閉提示", 2)]
    [InlineData("Turn on", "Turn off", 12)]
    [InlineData("はい", "いいえ", 3)]
    [InlineData("가능", "불가", 4)]
    public void Only_a_stable_label_reaches_the_reader(string original, string update, int count)
    {
        var state = new RealtimeRegionState(layout: RealtimeBlockMode.Panel);
        var blocks = Enumerable.Range(0, count).Select(i => Label(i == 0 ? original : $"Menu {i}", i)).ToArray();
        var bounds = blocks.Select(b => new Rectangle(20, (int)b.Bounds.Top, 120, 32)).ToArray();
        var still = LabelPixels(count);
        var edit = LabelPixels(count, 0);
        var current = still;
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) =>
            areas is { Count: > 0 } && areas[0].Height == 32 ? current : still;
        RealtimeReadReason Poll() => state.Examine(Capture, textSettlePolls: 0);
        void Accept()
        {
            var merged = state.Dialogue.MergePanel(state.RenderedLines, blocks);
            state.RememberRead(blocks);
            state.MarkRendered(bounds, Capture, merged.Lines);
        }

        Accept();
        for (int i = 0; i < 40; i++)
        {
            current = i % 8 < 4 ? edit : still;
            Assert.Equal(RealtimeReadReason.Nothing, Poll());
        }
        current = edit;
        for (int i = 0; i < 4; i++)
            Assert.Equal(RealtimeReadReason.Nothing, Poll());
        Assert.Equal(RealtimeReadReason.TextChanged, Poll());
        state.Dialogue.RecognitionUnavailable();
        Assert.Equal(RealtimeReadReason.TextChanged, Poll());
        Assert.False(state.CanReuseLastRead);
        blocks[0] = Label(update);
        Accept();
        Assert.Equal(update, state.RenderedLines[0].Text);
        for (int i = 0; i < 2 * RealtimeRegionState.IdleScanPolls; i++)
            Assert.Equal(RealtimeReadReason.Nothing, Poll());
    }

    [Theory]
    [InlineData(30)] // Left half.
    [InlineData(94)] // Right half.
    public void A_small_stroke_change_in_either_half_of_a_wide_label_must_settle(int x)
    {
        using var frame = new Bitmap(960, 480);
        var state = new RealtimeRegionState(layout: RealtimeBlockMode.Panel);
        var box = new Rectangle(20, 20, 129, 32);
        var label = Label("受信許可") with { Bounds = new Rect(box.X, box.Y, box.Width, box.Height) };
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) => FrameFingerprint.Capture(frame, areas);
        void Paint(int offset)
        {
            using var canvas = Graphics.FromImage(frame);
            canvas.Clear(Color.White);
            canvas.FillRectangle(Brushes.Black, x + offset, 24, 4, 16);
        }

        Paint(0);
        state.RememberRead([label, Label("操作方法", 1)]);
        state.MarkRendered([box, new(20, 62, 120, 32)], Capture, "受信許可\n操作方法");
        var whole = Capture([box]);
        Paint(16);
        Assert.False(Capture([box]).RowEdit(whole, whole).Moved);

        // Alternate between two edits. Neither may count towards the other's still polls.
        for (int i = 0; i < 16; i++)
        {
            Paint(i % 2 == 0 ? 16 : 32);
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        }
        Paint(16);
        for (int i = 0; i < 4; i++)
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture));
        Assert.False(state.CanReuseLastRead);
    }

    [Fact]
    public void Twelve_wide_labels_fit_in_twenty_four_grids_without_gaps_or_overlap()
    {
        var state = new RealtimeRegionState();
        var blocks = Enumerable.Range(0, 12).Select(i => Label("Menu", i) with
        {
            Bounds = new Rect(20, 20 + 42 * i, 128 + i % 2, 32)
        }).ToArray();
        var bounds = blocks.Select(b => new Rectangle(20, (int)b.Bounds.Top, (int)b.Bounds.Width, 32)).ToArray();
        IReadOnlyList<Rectangle> grids = [];
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas)
        {
            if (areas is { Count: > 0 } && areas[0].Height == 32) grids = areas;
            return new FrameFingerprint([]);
        }

        state.RememberRead(blocks);
        state.MarkRendered(bounds, Capture, "Menu");
        Assert.Equal(24, grids.Count);
        for (int i = 0; i < bounds.Length; i++)
        {
            var box = bounds[i];
            Assert.Equal(new Rectangle(box.Left, box.Top, 64, 32), grids[2 * i]);
            Assert.Equal(new Rectangle(box.Left + 64, box.Top, box.Width - 64, 32), grids[2 * i + 1]);
        }
    }

    [Fact]
    public void Only_short_horizontal_labels_in_small_regions_are_sampled_and_stacked_rows_take_priority()
    {
        var ordinary = Label("遊戲開始");
        var rows = ordinary with { SourceLineBounds = [new(10, 40, 60, 20), new(10, 64, 60, 20)] };
        var tilted = ordinary with { Tilt = new(8, false, new System.Windows.Point(), ordinary.Bounds, []) };
        var frame = new FrameFingerprint(new byte[256]);
        void Check(OcrTextBlock[] blocks, int sampled, RealtimeTextOrientation direction = RealtimeTextOrientation.Horizontal)
        {
            int rowsSeen = 0;
            FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas)
            {
                if (areas is { Count: > 0 } && areas[0].Height is 20 or 32)
                    rowsSeen += areas.Count;
                return frame;
            }
            var state = new RealtimeRegionState(direction);
            state.RememberRead(blocks);
            state.MarkRendered([new(20, 20, 120, 32)], Capture, "words");
            Assert.Equal(sampled, rowsSeen);
        }

        Check([ordinary], 0);
        Check([ordinary, ordinary], 0, RealtimeTextOrientation.Vertical);
        Check(Enumerable.Repeat(ordinary, 13).ToArray(), 0);
        Check([Label("123"), Label("X 99"), Label("Hello world!x"), tilted], 0);
        Check([Label("Hello world!"), Label("123")], 1);
        Check([rows, ordinary], 2);

        var wide = ordinary with { Bounds = new(20, 20, 128, 32) };
        var narrow = ordinary with { Bounds = new(20, 20, 127, 32) };
        var wideRows = wide with { SourceLineBounds = [new(20, 20, 128, 32), new(20, 62, 128, 32)] };
        Check([narrow, wide], 3);
        Check([wideRows, wide, narrow], 2);
        Check([wide, wide], 0, RealtimeTextOrientation.Vertical);
        Check(Enumerable.Repeat(wide, 13).ToArray(), 0);
    }

    // Use the real polling decision, with a strong stroke replacement only in selected
    // grids. The padded bands and the whole frame never ask for a read in this setup.
    private static RealtimeRegionState LabelRead(OcrTextBlock[] labels, int grids, params int[] changed)
    {
        var state = new RealtimeRegionState(layout: RealtimeBlockMode.Panel);
        var still = LabelPixels(grids);
        var current = still;
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) =>
            areas is { Count: > 0 } && areas[0].Height == 32 ? current : still;
        state.RememberRead(labels);
        var bounds = labels.Select(b => new Rectangle((int)b.Bounds.X, (int)b.Bounds.Y, (int)b.Bounds.Width, 32));
        state.MarkRendered(bounds.ToArray(), Capture, string.Join('\n', labels.Select(b => b.Text)));
        current = LabelPixels(grids, changed);
        for (int i = 0; i < 4; i++)
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture));
        return state;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void A_label_read_keeps_order_and_only_updates_the_owner_of_the_changed_half(int half)
    {
        var key = Label("F2") with { Bounds = new(420, 20, 32, 32) };
        var caption = Label("顯示上線") with { Bounds = new(20, 20, 129, 32) };
        var other = Label("クエスト", 1);
        var state = LabelRead([key, caption, other], 3, half);
        var updated = caption with { Text = "顯示離線" };
        var result = state.LimitLabelRead([updated, key with { Text = "F7" }, other with { Text = "クエス" }]);
        Assert.Equal(new[] { key, updated, other }, result);
    }

    [Fact]
    public void A_label_read_cannot_merge_neighbours_or_partially_accept_an_ambiguous_layout()
    {
        var a = Label("ユイ：明日は雪だね");
        var b = Label("カメラ設定", 1);
        var c = Label("操作方法", 2);
        OcrTextBlock[] original = [a, b, c];
        var state = LabelRead(original, 3, 0, 1);
        var edit = a with { Text = "ユイ：明日は雨だね" };
        var joined = b with { Text = b.Text + c.Text, Bounds = new(20, 62, 120, 74), SourceLineBounds = [b.Bounds, c.Bounds] };
        Assert.Equal(original, state.LimitLabelRead([edit, joined]));
        Assert.Equal(original, state.LimitLabelRead([edit, joined, c]));
        Assert.Equal(original, state.LimitLabelRead([edit, b, b]));
        Assert.Equal(original, state.LimitLabelRead([edit, b, Label("New", 4)]));
        var second = b with { Text = "カメラ操作" };
        Assert.Equal(new[] { edit, second, c }, state.LimitLabelRead([edit, second, c]));
    }

    [Theory]
    [InlineData("Private", "Privat", 126, .99, false)]
    [InlineData("Stop stream", "Stoptream", 120, .99, false)]
    [InlineData("Public", "Pub", 117, .96, false)]
    [InlineData("Public", "Ryblic", 120, .85, false)]
    [InlineData("参加不可", "参加可", 94, .98, true)]
    [InlineData("참가 불가능", "참가 가능", 96, .95, true)]
    [InlineData("Online", "Offline", 120, .95, true)]
    [InlineData("Stop stream", "Start stream", 120, .99, false)]
    [InlineData("Start stream", "Stop stream", 120, .99, false)]
    public void A_supplemental_read_can_shorten_a_label_when_the_box_also_shrinks(
        string before, string after, int width, double confidence, bool accepted)
    {
        var original = Label(before);
        var other = Label("Menu", 1);
        var state = LabelRead([original, other], 2, 0);
        var update = Label(after) with { Bounds = new(20, 20, width, 32), Confidence = confidence };
        var result = state.LimitLabelRead([update, other]);
        Assert.Same(accepted ? update : original, result[0]);
    }

    [Fact]
    public void A_right_aligned_label_can_shrink_but_a_clipped_grid_cannot_vote_for_another_label()
    {
        var before = Label("参加不可");
        var after = Label("参加可") with { Bounds = new(49, 20, 91, 32) };
        var other = Label("Info", 1);
        var state = LabelRead([before, other], 2, 0);
        Assert.Same(after, state.LimitLabelRead([after, other])[0]);
        var clipped = LabelRead([before, other], 1, 0);
        Assert.Same(before, clipped.LimitLabelRead([after, other])[0]);
    }

    [Fact]
    public void Only_a_matched_supplemental_read_keeps_the_grid_for_the_reverse_edit()
    {
        var wide = Label("雨です") with { Bounds = new(20, 20, 129, 32) };
        var narrow = Label("雪です") with { Bounds = new(21, 20, 127, 32) };
        var other = Label("Menu", 1);
        var state = LabelRead([wide, other], 3, 1);
        var accepted = state.LimitLabelRead([narrow, other]);
        Assert.Same(narrow, accepted[0]);

        IReadOnlyList<Rectangle> grids = [];
        var still = new FrameFingerprint(new byte[256 * 3]);
        var current = LabelPixels(3);
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas)
        {
            if (areas is not { Count: > 0 } || areas[0].Height != 32) return still;
            grids = areas;
            return current;
        }
        void Record(List<OcrTextBlock> blocks)
        {
            state.RememberRead(blocks);
            var first = blocks[0].Bounds;
            state.MarkRendered([new((int)first.X, 20, (int)first.Width, 32), new(20, 62, 120, 32)],
                Capture, string.Join('\n', blocks.Select(b => b.Text)));
        }

        Record(accepted);
        Assert.Equal(3, grids.Count);
        Assert.Equal(new Rectangle(84, 20, 65, 32), grids[1]);
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        current = LabelPixels(3, 1);
        for (int i = 0; i < 4; i++)
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture));
        var restored = state.LimitLabelRead([wide, other]);
        Assert.Same(wide, restored[0]);

        Record(restored);
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        List<OcrTextBlock> normal = [narrow, other];
        Assert.Same(normal, state.LimitLabelRead(normal));
        Record(normal);
        Assert.Equal(2, grids.Count);
        Assert.Equal(new Rectangle(21, 20, 127, 32), grids[0]);
    }

    [Fact]
    public void An_empty_read_discards_the_old_label_grid_even_while_the_overlay_is_held()
    {
        var state = LabelRead([Label("Text"), Label("Menu", 1)], 2, 0);
        var still = new FrameFingerprint(new byte[512]);
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas)
        {
            if (areas is { Count: > 0 }) Assert.NotEqual(32, areas[0].Height);
            return still;
        }
        state.RememberRead([]);
        state.MarkRendered([], Capture, "");
        Assert.False(state.ShouldClearOverlay);
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
    }

    [Theory]
    [InlineData("popup", 5, 6)]
    [InlineData("ending", 4, 5)]
    [InlineData("ending", 5, 6)]
    [InlineData("idle", 1, 13)]
    [InlineData("idle", 4, 7)]
    [InlineData("idle", 5, 13)]
    [InlineData("redraw", 5, 5)]
    public void A_label_edit_must_not_record_another_change_before_its_ordinary_read(
        string signal, int arrival, int due)
    {
        var state = new RealtimeRegionState(layout: RealtimeBlockMode.Panel);
        var still = new FrameFingerprint(Enumerable.Repeat((byte)128, 512).ToArray());
        var edit = LabelPixels(2, 0);
        var cells = Enumerable.Repeat((byte)128, 512).ToArray();
        // Four of the busiest 64 cells qualify for a rescan. One waits for the idle scan.
        Array.Fill(cells, (byte)208, 0, signal == "popup" ? 4 : 1);
        var change = new FrameFingerprint(cells);
        int poll = 0, fullScans = 0;
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas)
        {
            if (areas is null)
            {
                if (poll > 0) fullScans++;
                return poll >= arrival && signal is "popup" or "idle" ? change : still;
            }
            return poll > 0 && areas is { Count: > 0 } && areas[0].Height == 32 ? edit : still;
        }
        FrameFingerprint Ends(IReadOnlyList<Rectangle> _) => signal == "ending" && poll >= arrival ? change : still;
        var other = Label("Chat", 1);
        state.RememberRead([Label("Online"), other]);
        state.MarkRendered([new(20, 20, 120, 32), new(20, 62, 120, 32)], Capture,
            [new("Online", .99), new("Chat", .99)], [new(140, 62, 96, 32)], Ends);

        // A partly elapsed idle interval must not restart at the first label vote.
        if (signal == "idle")
            for (int i = due; i < RealtimeRegionState.IdleScanPolls; i++)
                Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture, captureEnds: Ends));

        for (poll = 1; poll <= due; poll++)
        {
            var reason = state.Examine(Capture, captureEnds: Ends, redraw: signal == "redraw" && poll == arrival);
            if (poll < due) Assert.Equal(RealtimeReadReason.Nothing, reason);
            else Assert.Equal(signal == "popup" ? RealtimeReadReason.Rescan : RealtimeReadReason.TextChanged, reason);
        }
        Assert.Equal(signal == "ending", state.ReadForEnding);
        // One extra check when ready, even when the full frame differs until the idle scan.
        Assert.True(fullScans <= 1 + (due + RealtimeRegionState.FullRescanPolls - 1) / RealtimeRegionState.FullRescanPolls);
        List<OcrTextBlock> read = [Label("Offline"), signal == "ending" ? other with { Text = "Chat!" } : other];
        if (signal is "popup" or "idle") read.Add(Label("Message arrived", 5));
        Assert.Same(read, state.LimitLabelRead(read));
    }

    [Theory]
    [InlineData("Remember the rain", "Remember the rain!", 120, true)]
    [InlineData("Remember the rain", "Remember the rain!", 120, false)]
    [InlineData("Menu", "Menu", 156, false)]
    public void A_label_edit_cannot_confirm_an_unrelated_unverified_read(
        string displayed, string mistaken, int width, bool fullFrameMoved)
    {
        var state = new RealtimeRegionState(layout: RealtimeBlockMode.Panel);
        var still = new FrameFingerprint(Enumerable.Repeat((byte)128, 512).ToArray());
        bool changed = false;
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas)
        {
            if (areas is null) return changed && fullFrameMoved ? LabelPixels(2, 0) : still;
            if (areas[0].Height != 32) return still;
            return changed ? LabelPixels(areas.Count, 0) : LabelPixels(areas.Count);
        }
        var stable = Label(displayed, 1);
        List<OcrTextBlock> truth = [Label("Online"), stable];
        ReadingMerge Accept(List<OcrTextBlock> read)
        {
            state.RememberRead(read);
            var merged = state.Dialogue.MergePanel(state.RenderedLines, read);
            var second = read[1].Bounds;
            state.MarkRendered([new(20, 20, 120, 32), new((int)second.X, 62, (int)second.Width, 32)], Capture, merged.Lines);
            return merged;
        }

        Assert.True(Accept(truth).Changed);
        var error = stable with { Text = mistaken, Bounds = new(80 - width / 2, 62, width, 32) };
        Assert.False(Accept([truth[0], error]).Changed);
        Assert.True(state.Dialogue.NeedsConfirmation);
        changed = true;
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture));
        Assert.False(state.CanReuseLastRead);
        var read = state.LimitLabelRead(truth);
        Assert.Same(truth, read);
        Assert.False(Accept(read).Changed);
        Assert.Equal(displayed, state.RenderedLines[1].Text);
        Assert.False(state.Dialogue.NeedsConfirmation);
    }

    [Fact]
    public void A_rejected_word_in_the_last_read_is_not_evidence_for_a_label_edit()
    {
        var state = new RealtimeRegionState(layout: RealtimeBlockMode.Panel);
        var still = new FrameFingerprint(Enumerable.Repeat((byte)128, 256).ToArray());
        var current = still;
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) =>
            areas is { Count: > 0 } && areas[0].Height == 32 ? current : still;
        void Accept(string description)
        {
            List<OcrTextBlock> read = [Label("Online"), Label(description, 1)];
            state.RememberRead(read);
            var merged = state.Dialogue.MergePanel(state.RenderedLines, read);
            state.MarkRendered([new(20, 20, 120, 32), new(20, 62, 120, 32)], Capture, merged.Lines);
        }

        Accept("Remember the rain");
        Accept("Remember the pain");
        Assert.False(state.Dialogue.NeedsConfirmation);
        Assert.NotEqual(state.LastRead[1].Text, state.RenderedLines[1].Text);
        current = LabelPixels(1, 0);
        for (int poll = 0; poll < RealtimeRegionState.IdleScanPolls; poll++)
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
    }

    [Theory]
    [InlineData(64, 0, "参加可", "参加不可", "参加可", true, true, false)]
    [InlineData(64, 6, "参加可", "参加不可", "参加可", true, true, false)]
    [InlineData(129, 0, "受信可", "受信不可", "受信可", true, true, false)]
    [InlineData(64, 0, "参加可", "参加不可", "参加可", false, false, false)]
    [InlineData(64, 0, "Online", "Private", "Privat", true, false, false)]
    [InlineData(64, 0, "参加可", "参加不可", "参加可", true, false, true)]
    public void A_fixed_width_label_can_return_only_to_an_accepted_word_on_its_original_pixels(
        int width, int growth, string first, string changed, string returned,
        bool originalPixels, bool allowed, bool ordinaryRead)
    {
        var state = new RealtimeRegionState(layout: RealtimeBlockMode.Panel);
        var other = Label("Chat", 1);
        int grids = width >= 128 ? 3 : 2;
        var pixels = Enumerable.Repeat((byte)128, 256 * grids).ToArray();
        var original = new FrameFingerprint(pixels);
        var current = original;
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) =>
            areas is { Count: > 0 } && areas[0].Height == 32 ? current : original;
        void Accept(string text, int size)
        {
            var candidate = Label(text) with { Bounds = new(20, 20, size, 32) };
            var read = state.LimitLabelRead([candidate, other]);
            state.RememberRead(read);
            var merged = state.Dialogue.MergePanel(state.RenderedLines, read);
            state.MarkRendered([new(20, 20, (int)read[0].Bounds.Width, 32), new(20, 62, 120, 32)], Capture, merged.Lines);
        }
        void WaitForEdit()
        {
            for (int i = 0; i < 4; i++)
                Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
            Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture));
            Assert.False(state.CanReuseLastRead);
        }

        Accept(first, width);
        current = LabelPixels(grids, 0);
        WaitForEdit();
        Accept(changed, width + growth);
        Assert.Equal(changed, state.RenderedLines[0].Text);
        for (int poll = 6; poll < 14; poll++)
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
        if (ordinaryRead)
        {
            Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture, redraw: true));
            Accept(changed, width + growth);
        }
        var returnedPixels = pixels.ToArray();
        if (!originalPixels) returnedPixels[64] = 200;
        current = new FrameFingerprint(returnedPixels);
        WaitForEdit();
        Accept(returned, width);
        Assert.Equal(allowed ? returned : changed, state.RenderedLines[0].Text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(224)]
    public void The_edges_of_a_label_can_delay_a_read_but_cannot_trigger_one(int edge)
    {
        var still = LabelPixels(1);
        FrameFingerprint Strokes(int offset, int lighter, int darker, bool flicker = false)
        {
            var cells = Enumerable.Repeat((byte)128, 256).ToArray();
            Array.Fill(cells, (byte)208, offset, lighter);
            Array.Fill(cells, (byte)48, offset + lighter, darker);
            if (flicker) cells[edge] = 208;
            return new FrameFingerprint(cells);
        }

        bool[] votes = [false];
        var border = Strokes(edge, 9, 7);
        Assert.True(border.RowEdit(still, still).Moved); // A stacked row still uses all eight bands.
        Assert.False(border.RowEdit(still, still, editedGrids: votes).Moved);
        Assert.False(votes[0]);

        // Over 5% of 192 interior cells, with at least four in each direction.
        Assert.False(Strokes(32, 5, 4).RowEdit(still, still, editedGrids: votes).Moved);
        Assert.False(Strokes(32, 7, 3).RowEdit(still, still, editedGrids: votes).Moved);
        var edit = Strokes(32, 6, 4);
        Assert.False(edit.RowEdit(still, still).Moved);
        Assert.Equal((true, false), edit.RowEdit(still, Strokes(32, 6, 4, flicker: true), editedGrids: votes));
        Assert.Equal((true, true), edit.RowEdit(still, edit, editedGrids: votes));
        Assert.True(votes[0]);
    }

    [Fact]
    public void A_moving_label_prevents_reusing_an_unconfirmed_number_even_when_the_full_frame_looks_identical()
    {
        using var frame = new Bitmap(1280, 720);
        var state = new RealtimeRegionState(layout: RealtimeBlockMode.Panel);
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) => FrameFingerprint.Capture(frame, areas);
        FrameFingerprint Ends(IReadOnlyList<Rectangle> zones) => FrameFingerprint.CaptureEnds(frame, zones);
        Rectangle[] bounds = [new(20, 20, 129, 32), new(20, 154, 120, 32), new(20, 288, 120, 32)];
        void Paint(int x, bool repaint)
        {
            using var g = Graphics.FromImage(frame);
            g.Clear(Color.White);
            g.FillRectangle(Brushes.Black, x, 24, 4, 16);
            g.FillRectangle(Brushes.Black, 48, 158, 38, 20);
            g.FillRectangle(Brushes.Black, 48, 292, 38, 20);
            if (repaint) g.FillRectangle(Brushes.Black, 21, 289, 118, 30);
        }
        void Accept(string first, string count)
        {
            var words = new[] { first, count, "Menu" };
            var blocks = words.Select((word, i) => Label(word) with
            {
                Bounds = new Rect(bounds[i].X, bounds[i].Y, bounds[i].Width, bounds[i].Height)
            }).ToList();
            var read = state.LimitLabelRead(blocks);
            Assert.Same(blocks, read);
            state.RememberRead(read);
            var merged = state.Dialogue.MergePanel(state.RenderedLines, read);
            var zones = RealtimeRegionState.BuildEndZones(read, frame.Size, RealtimeTextOrientation.Horizontal);
            state.MarkRendered(bounds, Capture, merged.Lines, zones, Ends);
        }

        Paint(30, false);
        Accept("Online", "Keys remaining 1");
        Paint(30, true);
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture, captureEnds: Ends));
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture, captureEnds: Ends));
        Accept("Online", "Keys remaining 10");
        Assert.True(state.Dialogue.HasPendingEnding);
        var before = Capture(null);

        Paint(46, true);
        Assert.True(Capture(null).IsIdenticalTo(before));
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture, captureEnds: Ends));
        Assert.False(state.CanReuseLastRead);
        Accept("Offline", "Keys remaining 1");
        Assert.Equal("Offline\nKeys remaining 1\nMenu", state.RenderedText);
        Assert.False(state.Dialogue.NeedsConfirmation);
    }

    [Theory]
    [InlineData(64, 1, "dot", true)]
    [InlineData(129, 2, "dot", true)]
    [InlineData(64, 1, "simultaneous", true)]
    [InlineData(129, 1, "simultaneous", true)]
    [InlineData(64, 1, "earlier", true)]
    [InlineData(129, 2, "earlier", true)]
    [InlineData(129, 1, "other half", false)]
    [InlineData(129, 2, "other half", false)]
    public void A_reverse_edit_matches_both_halves_of_its_own_label_and_ignores_neighbours(
        int width, int editedGrid, string change, bool restored)
    {
        var state = new RealtimeRegionState(layout: RealtimeBlockMode.Panel);
        // The function key has no grid. Chat has grid 0, the target owns grid 1 and possibly 2.
        int count = width == 64 ? 2 : 3;
        var still = LabelPixels(count);
        var current = still;
        FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) =>
            areas is { Count: > 0 } && areas[0].Height == 32 ? current : still;
        void Read(string chat, string target)
        {
            var label = Label(target, 2) with { Bounds = new(20, 104, width, 32) };
            var read = state.LimitLabelRead([Label("F2"), Label(chat, 1), label]);
            state.RememberRead(read);
            var merged = state.Dialogue.MergePanel(state.RenderedLines, read);
            state.MarkRendered([new(20, 20, 120, 32), new(20, 62, 120, 32), new(20, 104, width, 32)],
                Capture, merged.Lines);
        }
        void Update(FrameFingerprint pixels, string chat, string target)
        {
            current = pixels;
            for (int poll = 1; poll < 5; poll++)
                Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Capture));
            Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Capture));
            Assert.False(state.CanReuseLastRead);
            Read(chat, target);
            Assert.Equal(chat, state.RenderedLines[1].Text);
        }

        Read("Chat", "参加可");
        Update(LabelPixels(count, editedGrid), "Chat", "参加不可");
        Assert.Equal("参加不可", state.RenderedLines[2].Text);
        if (change == "earlier")
            Update(LabelPixels(count, 0, editedGrid), "Mail", "参加不可");

        if (change is "earlier" or "simultaneous")
            Update(LabelPixels(count, 0), "Mail", "参加可");
        else
        {
            var cells = Enumerable.Repeat((byte)128, 256 * count).ToArray();
            int noisyGrid = change == "dot" ? 0 : 3 - editedGrid;
            cells[256 * noisyGrid] = 208;
            Update(new FrameFingerprint(cells), "Chat", "参加可");
        }
        Assert.Equal(restored ? "参加可" : "参加不可", state.RenderedLines[2].Text);
    }

    [Fact]
    public void A_clipped_grid_invalidates_label_ownership_even_for_an_in_range_index()
    {
        List<int> owners = [1, 2, 2];
        var complete = LabelPixels(3);
        Assert.Null(complete.ForLabel(owners, 0));
        Assert.True(complete.ForLabel(owners, 1)!.IsIdenticalTo(LabelPixels(1)));
        Assert.True(complete.ForLabel(owners, 2)!.IsIdenticalTo(LabelPixels(2)));

        var clipped = LabelPixels(2);
        Assert.Null(clipped.ForLabel(owners, 1));
        Assert.Null(clipped.ForLabel(owners, 2));
    }
}
