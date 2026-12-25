using System.Drawing;
using OverTranslate.Models;
using OverTranslate.Services.Realtime;
using OverTranslate.Services.Realtime.Capture;
using Xunit;

namespace OverTranslate.Tests;

public class RealtimeRegionStateTests
{
    [Fact]
    public void TheTimedScansLandWhereTheyWereArguedFor()
    {
        // The thresholds are counted in polls and derived from times, so the poll interval decides
        // only how quickly a change is NOTICED. Whoever moves the interval next moves these counts
        // with it; this checks what they are worth in milliseconds, which is the number the
        // argument was actually about. Both are 300ms since RealtimeGate made asking cheap.
        var search = (RealtimeRegionState.MaxUnsettledPolls + 1) * RealtimeRegionState.PollInterval;
        var rescan = RealtimeRegionState.FullRescanPolls * RealtimeRegionState.PollInterval;

        Assert.InRange(search, TimeSpan.FromMilliseconds(225), TimeSpan.FromMilliseconds(375));
        Assert.InRange(rescan, TimeSpan.FromMilliseconds(225), TimeSpan.FromMilliseconds(375));
    }

    [Fact]
    public void TheSearchPathStillWaitsOnePollBeforeScanning()
    {
        // MaxUnsettledPolls falling to zero would not look like a broken threshold — it would look
        // like the search simply running on every poll, which is the most expensive path there is
        // doing three times the work nobody asked for. It reaches zero as soon as SearchInterval
        // rounds down to a single poll, so the two numbers cannot be chosen independently.
        Assert.True(
            RealtimeRegionState.MaxUnsettledPolls >= 1,
            $"SearchInterval {RealtimeRegionState.SearchInterval.TotalMilliseconds}ms rounds to one " +
            $"poll at {RealtimeRegionState.PollInterval.TotalMilliseconds}ms, so nothing throttles the search");
    }

    [Fact]
    public void PollingIsNeverFasterThanFramesAreReadBack()
    {
        // Both capture backends throttle the one expensive step — the GPU-to-CPU readback — so a
        // poll taken sooner than that sees pixels it has already seen. Two identical samples read as
        // "the picture has settled", which silently skips the wait in MaxTextUnsettledPolls: the
        // loop would still look settled and would simply have stopped waiting for anything. Nothing
        // about that failure is visible from the outside, so it is asserted here instead.
        Assert.True(
            RealtimeRegionState.PollInterval >= WgcMonitorCaptureBackend.MaxFrameAge,
            $"poll {RealtimeRegionState.PollInterval.TotalMilliseconds}ms is faster than the monitor " +
            $"backend's {WgcMonitorCaptureBackend.MaxFrameAge.TotalMilliseconds}ms readback");
        Assert.True(
            RealtimeRegionState.PollInterval >= WgcWindowCaptureBackend.MaxFrameAge,
            $"poll {RealtimeRegionState.PollInterval.TotalMilliseconds}ms is faster than the window " +
            $"backend's {WgcWindowCaptureBackend.MaxFrameAge.TotalMilliseconds}ms readback");
    }

    [Fact]
    public void TheGateAlternatesBetweenItsTwoSizes()
    {
        // Alternating is what makes the gate lossless: the two frames the smaller size lets through
        // the score floor are both found by the larger one. A gate that settled on one size would
        // miss them for as long as they were on screen, because the frame does not change and so
        // neither does the answer.
        var first = RealtimeGate.SizeFor(1825, 223, alternate: false);
        var second = RealtimeGate.SizeFor(1825, 223, alternate: true);

        Assert.True(second > first, $"both sizes came out at {first}");
        Assert.True(first >= 320, "the detector's input has a floor of 320");
        Assert.Equal(0, second % 32);
    }

    [Fact]
    public void SmallRegionsAreNotWorthGating()
    {
        // Under the downscale floor the recognition being avoided is already cheap and the gate's
        // own detection cannot shrink below 320, so the two costs converge and the gate is pure
        // overhead — an extra inference in front of every timed read, buying nothing.
        Assert.False(RealtimeGate.WorthGating(400, 200));
        Assert.True(RealtimeGate.WorthGating(1825, 223));
    }

    [Fact]
    public void ABoxOverTheLineAlreadyOnScreenIsNotNewText()
    {
        // What the rescan asks is whether something appeared where the strips cannot see. The gate
        // detects at a third of the size, so its boxes land a few pixels off a full pass's — hence
        // majority overlap rather than containment.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered([new Rectangle(10, 40, 300, 20)], frame.Capture, "hello");

        Assert.True(state.IsInsideWatchedText(new System.Windows.Rect(14, 42, 290, 18)));
        Assert.True(state.IsInsideWatchedText(new System.Windows.Rect(6, 36, 300, 22)));
        Assert.False(state.IsInsideWatchedText(new System.Windows.Rect(10, 200, 300, 20)));
        Assert.False(state.IsInsideWatchedText(new System.Windows.Rect(400, 40, 300, 20)));
    }

    [Fact]
    public void AlternatingFalseTailsCannotForceOcrForever()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        OverTranslate.Services.OcrTextBlock Read(string text) => new(text, new System.Windows.Rect(0, 0, 100, 20), Confidence: 0.98);
        var first = state.Dialogue.Merge([], [Read("Here we go.")]);
        state.MarkRendered(OneLine, frame.Capture, first.Lines);
        int forced = 0;
        for (int poll = 0; poll < 20; poll++)
        {
            if (!state.Observe(frame.Capture, dialogue: true)) continue;
            forced++;
            var merged = state.Dialogue.Merge(state.RenderedLines, [Read(poll % 2 == 0 ? "Here we go.x" : "Here we go.y")]);
            state.MarkRendered(OneLine, frame.Capture, merged.Lines);
        }
        Assert.InRange(forced, 1, 3);
        Assert.False(state.Dialogue.NeedsConfirmation);
        Assert.Equal("Here we go.", state.RenderedText);
        frame.ChangeText();
        Assert.True(state.Observe(frame.Capture, dialogue: true));
        var pending = state.Dialogue.Merge(state.RenderedLines, [Read("Here we go.z")]);
        state.MarkRendered(OneLine, frame.Capture, pending.Lines);
        Assert.True(state.Dialogue.NeedsConfirmation);
        Assert.True(state.Observe(frame.Capture, dialogue: true));
        var confirmed = state.Dialogue.Merge(state.RenderedLines, [Read("Here we go.z")]);
        Assert.Equal("Here we go.z", confirmed.Lines[0].Text);
    }

    [Fact]
    public void BusyRecognizerDoesNotSpendConfirmationBudget()
    {
        var tracker = new DialogueReadingTracker();
        tracker.Merge([], [new OverTranslate.Services.OcrTextBlock("Here we go.", new System.Windows.Rect(0, 0, 100, 20))]);
        for (int attempt = 0; attempt < 10; attempt++)
        {
            Assert.True(tracker.TryTakeConfirmation());
            tracker.RecognitionUnavailable();
        }
        for (int attempt = 0; attempt < DialogueReadingTracker.MaxConfirmationReads; attempt++)
            Assert.True(tracker.TryTakeConfirmation());
        Assert.False(tracker.TryTakeConfirmation());
    }

    [Fact]
    public void DialogueReadsKnownTextChangeOnTheFirstPoll()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");
        frame.ChangeText();
        Assert.True(state.Observe(frame.Capture, dialogue: true));
    }

    [Fact]
    public void DialogueConfirmationCanReadAnUnchangedFingerprintOnce()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        var read = new[] { new OverTranslate.Services.OcrTextBlock("Complete subtitle.", new System.Windows.Rect(0, 0, 100, 20)) };
        var first = state.Dialogue.Merge([], read);
        state.MarkRendered(OneLine, frame.Capture, first.Lines);
        Assert.True(state.Observe(frame.Capture, dialogue: true));
        var stable = state.Dialogue.Merge(state.RenderedLines, read);
        state.MarkRendered(OneLine, frame.Capture, stable.Lines);
        Assert.False(state.Observe(frame.Capture, dialogue: true));
    }

    [Fact]
    public void AConfirmationOverTheIdenticalPictureMayReuseTheLastRead()
    {
        var (state, frame) = ReadOnce();
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(frame.Capture, dialogue: true));
        Assert.True(state.SamePictureAsRead);
    }

    [Fact]
    public void OneCellChangedIsEnoughToReadAgainForReal()
    {
        // Under every change bar, so the confirmation still runs — but not the picture that was read.
        var (state, frame) = ReadOnce();
        frame.Flicker();
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(frame.Capture, dialogue: true));
        Assert.True(state.ReadingAgain);
        Assert.False(state.SamePictureAsRead);
    }

    [Fact]
    public void AnOrdinaryPassNeverReusesTheLastRead()
    {
        var (state, frame) = ReadOnce();
        state.Examine(frame.Capture, dialogue: true);
        state.MarkRendered(OneLine, frame.Capture, state.RenderedLines);
        frame.ChangeText();
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(frame.Capture, dialogue: true));
        Assert.False(state.SamePictureAsRead);
    }

    [Theory]
    // A page of columns read by the general models: the other detector size is new information.
    [InlineData(true, false, true, true, "OtherSize")]
    [InlineData(true, false, true, false, "OtherSize")]
    // The manga models have no other size to ask with: reuse over the identical picture only, as
    // everything else — see RealtimeMangaConfirmationTests.
    [InlineData(true, true, false, true, "ReuseLastRead")]
    [InlineData(true, true, false, false, "Recognise")]
    // Everything else: reuse only over the identical picture.
    [InlineData(false, false, false, true, "ReuseLastRead")]
    [InlineData(false, false, false, false, "Recognise")]
    [InlineData(true, false, false, true, "ReuseLastRead")]
    public void TheSecondLookAtColumnsIsNotReplacedByReuse(
        bool columnsAgain, bool mangaModels, bool hasOtherSize, bool samePicture, string expected) =>
        Assert.Equal(
            Enum.Parse<RealtimeTranslationSession.ConfirmationRead>(expected),
            RealtimeTranslationSession.ChooseConfirmationRead(
            columnsAgain, mangaModels, hasOtherSize, samePicture));

    private static (RealtimeRegionState State, FakeFrame Frame) ReadOnce()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        var read = new[] { new OverTranslate.Services.OcrTextBlock("A complete line.", new System.Windows.Rect(0, 0, 100, 20)) };
        var merged = state.Dialogue.Merge([], read);
        state.RememberRead(read);
        state.MarkRendered(OneLine, frame.Capture, merged.Lines);
        return (state, frame);
    }

    [Fact]
    public void PanelConfirmsASmallMoveOverAStillPictureOnly()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        OverTranslate.Services.OcrTextBlock Block(double y) => new(
            "A wrapped chat\nmessage.", new System.Windows.Rect(20, y, 300, 60), Confidence: 0.98,
            SourceLineBounds: [new System.Windows.Rect(20, y, 300, 30), new System.Windows.Rect(20, y + 30, 300, 30)]);
        var first = state.Dialogue.MergePanel([], [Block(200)]);
        state.MarkRendered(OneLine, frame.Capture, first.Lines);
        // Nothing pending: a still panel asks for nothing, as before.
        Assert.False(state.Observe(frame.Capture));

        var pending = state.Dialogue.MergePanel(state.RenderedLines, [Block(188)]);
        Assert.False(pending.Changed);
        state.MarkRendered(OneLine, frame.Capture, pending.Lines);
        Assert.True(state.Observe(frame.Capture));
        var confirmed = state.Dialogue.MergePanel(state.RenderedLines, [Block(188)]);
        Assert.True(confirmed.Repositioned);
        state.MarkRendered(OneLine, frame.Capture, confirmed.Lines);
        Assert.False(state.Observe(frame.Capture));
    }

    private static readonly List<Rectangle> OneLine = [new Rectangle(10, 40, 300, 20)];

    [Fact]
    public void StillContentIsRecognisedOnceItHasSettled()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();

        Assert.False(state.Observe(frame.Capture));   // first sighting — give it a poll to settle
        Assert.True(state.Observe(frame.Capture));    // held still, read it
    }

    [Fact]
    public void MovingContentIsRecognisedEvenThoughItNeverSettles()
    {
        // Before any text is known there is nothing to watch but the whole region, so a video still
        // reports a change on every poll. It has to be read anyway, or a session over moving content
        // would never get started.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();

        int polls = 0;
        while (!state.Observe(frame.Capture))
        {
            frame.MoveBackground();
            polls++;
            Assert.True(polls <= RealtimeRegionState.MaxUnsettledPolls,
                "a region over constantly changing content was never recognised");
        }

        Assert.Equal(RealtimeRegionState.MaxUnsettledPolls, polls);
    }

    [Fact]
    public void BackgroundMotionAroundUnchangedTextIsIgnored()
    {
        // The whole point of watching strips: a subtitle sitting still over a playing video must not
        // be re-recognised on every poll just because the picture behind it moved.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");

        for (int i = 0; i < RealtimeRegionState.FullRescanPolls - 1; i++)
        {
            frame.MoveBackground();
            Assert.False(state.Observe(frame.Capture));
        }
    }

    [Fact]
    public void ChangedTextIsRecognisedWithinTwoPolls()
    {
        // The latency the reader actually feels. Two polls, not the six a region without known text
        // is allowed.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");

        frame.ChangeText();
        int polls = 0;
        while (!state.Observe(frame.Capture))
        {
            polls++;
            Assert.True(polls <= RealtimeRegionState.MaxTextUnsettledPolls,
                "a changed line of text took too long to be recognised");
        }
    }

    [Fact]
    public void RedrawingAfterAScrollStillWaitsForTheNewLineToSettle()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "old line");

        frame.ChangeText();
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(frame.Capture, textSettlePolls: 4, redraw: true));

        // Once the next poll confirms the same pixels, there is no reason to wait the full 0.6 s.
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(frame.Capture, textSettlePolls: 4, redraw: true));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.15, 1)]
    [InlineData(0.30, 2)]
    [InlineData(0.45, 3)]
    [InlineData(1.50, 10)]
    public void RedrawRespectsTheProfileLimitWhileTextKeepsChanging(double seconds, int polls)
    {
        var custom = RealtimeProfile.CreateCustom(RealtimePresets.InterfaceId, "Chat");
        custom.SettleSeconds = seconds;
        var profile = ResolvedProfile.Resolve(custom);
        var state = new RealtimeRegionState();
        state.MarkRendered(OneLine, new FakeFrame().Capture, "old line");
        var a = new FakeFrame();
        var b = new FakeFrame();
        a.ChangeText();
        b.ChangeText();
        b.ChangeText();

        for (var i = 0; i <= polls; i++)
        {
            var frame = i % 2 == 0 ? a : b;
            var reason = state.Examine(frame.Capture, profile.Dialogue(profile.Layout),
                textSettlePolls: profile.SettlePolls, redraw: true);
            Assert.Equal(i < polls ? RealtimeReadReason.Nothing : RealtimeReadReason.TextChanged, reason);
        }
    }

    [Fact]
    public void ScrollingBackToTheOriginalLineDoesNotWaitOutAPendingChange()
    {
        var state = new RealtimeRegionState();
        var original = new FakeFrame();
        var other = new FakeFrame();
        other.ChangeText();
        state.MarkRendered(OneLine, original.Capture, "hello");

        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(other.Capture, redraw: true));
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(original.Capture, redraw: true));
        state.MarkRendered(OneLine, original.Capture, "hello");
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(original.Capture));
    }

    [Fact]
    public void ARedrawOfKnownTextCannotBeFilteredOutByAScheduledRescan()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");
        for (var i = 1; i < RealtimeRegionState.FullRescanPolls; i++)
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(frame.Capture));

        // The rescan looks only for new boxes outside the old line. We need the old line itself.
        frame.MoveBackground();
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(frame.Capture, redraw: true));
    }

    [Fact]
    public void PendingRedrawKeepsTheBackoffAfterAFailedRead()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");
        state.MarkFailed(frame.Capture);

        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(frame.Capture, redraw: true));
    }

    [Fact]
    public void TextAppearingOutsideTheWatchedStripsIsCaughtByTheFullRescan()
    {
        // Nothing short of recognition can tell new text from background motion, so this is the one
        // case that still costs a periodic pass.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");

        frame.MoveBackground();

        for (int i = 0; i < RealtimeRegionState.FullRescanPolls - 1; i++)
            Assert.False(state.Observe(frame.Capture));

        Assert.True(state.Observe(frame.Capture));
    }

    [Fact]
    public void ACompletelyStillRegionIsNeverRecognisedTwice()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");

        // The idle path: nothing moved anywhere, so neither the full rescan nor the idle scan may
        // trigger a pass. Run well past the idle interval, because that is the one that could turn
        // a region nobody is touching into a recognition every couple of seconds for hours — the
        // idle scan is allowed to doubt a picture that moved a little, not one that did not move.
        for (int i = 0; i < RealtimeRegionState.IdleScanPolls * 3; i++)
            Assert.False(state.Observe(frame.Capture));
    }

    [Fact]
    public void OneEmptyPassDoesNotClearTheOverlayOrForgetWhereTheTextWas()
    {
        // Recognition drops a line it had a moment ago often enough. Acting on the first empty pass
        // makes the translation blink out and come straight back.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");

        state.MarkRendered([], frame.Capture, "");

        Assert.False(state.ShouldClearOverlay);
        Assert.True(state.IsWatchingText);
    }

    [Fact]
    public void EmptyPassesInARowClearTheOverlayAndGoBackToWatchingTheWholeRegion()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");

        for (int i = 0; i < RealtimeRegionState.EmptyPassesBeforeClearing; i++)
            state.MarkRendered([], frame.Capture, "");

        Assert.True(state.ShouldClearOverlay);
        Assert.False(state.IsWatchingText);

        // Back on the whole-region path, so a background change is a change again.
        frame.MoveBackground();
        Assert.False(state.Observe(frame.Capture));
        Assert.True(state.Observe(frame.Capture));
    }

    [Fact]
    public void FindingTextAgainCancelsThePendingClear()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");
        state.MarkRendered([], frame.Capture, "");

        state.MarkRendered(OneLine, frame.Capture, "hello again");

        Assert.False(state.ShouldClearOverlay);
        Assert.True(state.IsWatchingText);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(4, false)]
    public void AStillPictureTakesTheHeldTranslationDownOnceTheHoldRunsOut(int keep, bool dialogue)
    {
        // The line went and the picture then held still. Nothing ever reads it again, so the empty
        // reading 譯文保留 is waiting for never comes: the translation used to stay up for as long
        // as the page did.
        var (state, frame) = TextGoneAndReadEmpty(keep, dialogue);

        for (var poll = 1; poll < RealtimeRegionState.LongestHoldPolls; poll++)
        {
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(frame.Capture, dialogue));
            Assert.False(state.TakeHeldOverlayExpiry(), $"taken down after {poll} polls");
        }

        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(frame.Capture, dialogue));
        Assert.True(state.TakeHeldOverlayExpiry());

        // Taken down without a reading, and without the region being told anything else: it goes
        // on watching the strips the text was in, as it would have with the translation still up.
        Assert.False(state.ShouldClearOverlay);
        Assert.True(state.IsWatchingText);
        // Once, and the still page stays free.
        for (var poll = 0; poll < RealtimeRegionState.IdleScanPolls * 3; poll++)
        {
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(frame.Capture, dialogue));
            Assert.False(state.TakeHeldOverlayExpiry());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheNextLineIsReadWhenItWasWhetherOrNotTheHoldRanOut(bool dialogue)
    {
        // The pause between two lines of a dialogue box is a still picture after an empty reading
        // too. However long it lasts, the next line is read at the same poll and for the same
        // reason as when the translation was left up: as a change in the strips, never as a search.
        int? polls = null;
        foreach (var pause in new[] { 1, RealtimeRegionState.LongestHoldPolls - 1, RealtimeRegionState.LongestHoldPolls, RealtimeRegionState.LongestHoldPolls * 4 })
        {
            var (state, frame) = TextGoneAndReadEmpty(RealtimeRegionState.EmptyPassesBeforeClearing, dialogue);
            var expired = 0;
            for (var poll = 1; poll <= pause; poll++)
            {
                Assert.Equal(RealtimeReadReason.Nothing, state.Examine(frame.Capture, dialogue));
                if (state.TakeHeldOverlayExpiry()) expired++;
            }
            Assert.Equal(pause >= RealtimeRegionState.LongestHoldPolls ? 1 : 0, expired);

            frame.ChangeText();
            var waited = 0;
            RealtimeReadReason reason;
            while ((reason = state.Examine(frame.Capture, dialogue)) == RealtimeReadReason.Nothing)
            {
                // A line arriving is not a still picture, even with the hold just running out.
                Assert.False(state.TakeHeldOverlayExpiry(), "taken down while the next line settled");
                Assert.True(++waited <= RealtimeRegionState.MaxTextUnsettledPolls, "the next line was not read");
            }

            Assert.Equal(RealtimeReadReason.TextChanged, reason);
            polls ??= waited;
            Assert.Equal(polls, waited);
        }

        Assert.Equal(dialogue ? 0 : RealtimeRegionState.MaxTextUnsettledPolls, polls);
    }

    [Fact]
    public void ALineArrivingAsTheHoldRunsOutIsNotPrecededByAClear()
    {
        // Waiting out the change is the poll the hold would have run out on: that is the next line
        // on its way, and taking the last one down first would only make it blink.
        var (state, frame) = TextGoneAndReadEmpty(RealtimeRegionState.EmptyPassesBeforeClearing, dialogue: false);
        for (var poll = 1; poll < RealtimeRegionState.LongestHoldPolls; poll++)
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(frame.Capture));

        frame.ChangeText();
        Assert.Equal(RealtimeReadReason.Nothing, state.Examine(frame.Capture));
        Assert.False(state.TakeHeldOverlayExpiry());
        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(frame.Capture));
        state.MarkRendered(OneLine, frame.Capture, "the next line");
        for (var poll = 0; poll < RealtimeRegionState.LongestHoldPolls * 2; poll++)
        {
            state.Examine(frame.Capture);
            Assert.False(state.TakeHeldOverlayExpiry());
        }
    }

    [Fact]
    public void ClearingOnTheFirstEmptyReadingHoldsNothing()
    {
        // 原文消失後立即清除譯文: the first empty reading clears, as it always did, and there is no
        // hold to run out.
        var (state, frame) = TextGoneAndReadEmpty(1, dialogue: false);
        Assert.True(state.ShouldClearOverlay);
        for (var poll = 0; poll < RealtimeRegionState.IdleScanPolls * 3; poll++)
        {
            Assert.False(state.Observe(frame.Capture));
            Assert.False(state.TakeHeldOverlayExpiry());
        }
    }

    [Fact]
    public void AMovingPictureClearsOnItsSecondEmptyReadingAsBefore()
    {
        // A video behind a subtitle that has gone: the strip changes at every poll, so the second
        // empty reading comes from the change path, long before any hold could run out.
        var (state, frame) = TextGoneAndReadEmpty(RealtimeRegionState.EmptyPassesBeforeClearing, dialogue: false);

        var polls = 0;
        RealtimeReadReason reason;
        do
        {
            frame.ChangeText();
            reason = state.Examine(frame.Capture);
            Assert.False(state.TakeHeldOverlayExpiry());
            polls++;
        }
        while (reason == RealtimeReadReason.Nothing);

        Assert.Equal(RealtimeRegionState.MaxTextUnsettledPolls + 1, polls);
        Assert.Equal(RealtimeReadReason.TextChanged, reason);
        ReadEmpty(state, frame);
        Assert.True(state.ShouldClearOverlay);
        Assert.False(state.TakeHeldOverlayExpiry());
    }

    [Fact]
    public void EachLineThatGoesHasAHoldOfItsOwn()
    {
        var (state, frame) = TextGoneAndReadEmpty(RealtimeRegionState.EmptyPassesBeforeClearing, dialogue: false);
        for (var poll = 0; poll < RealtimeRegionState.LongestHoldPolls; poll++) state.Examine(frame.Capture);
        Assert.True(state.TakeHeldOverlayExpiry());

        // The next line, read and then gone in its turn: its translation is held, and taken down,
        // just the same.
        frame.ChangeText();
        while (!state.Observe(frame.Capture)) { }
        state.MarkRendered(OneLine, frame.Capture, "the next line");
        frame.ChangeText();
        while (!state.Observe(frame.Capture)) { }
        ReadEmpty(state, frame);
        Assert.False(state.ShouldClearOverlay);

        for (var poll = 1; poll < RealtimeRegionState.LongestHoldPolls; poll++)
        {
            state.Examine(frame.Capture);
            Assert.False(state.TakeHeldOverlayExpiry());
        }
        state.Examine(frame.Capture);
        Assert.True(state.TakeHeldOverlayExpiry());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSameLineBackAfterTheHoldIsReadAndDrawnAgain(bool dialogue)
    {
        // Text blinking slowly: gone for longer than the hold, then back with the same words. Taking
        // the translation down touched nothing the region decides by, so the line is read at the
        // poll it always was — and the empty reading had already recorded the region as showing
        // nothing, so the same words are new to it and drawn again rather than let go as unchanged.
        var (state, frame) = TextGoneAndReadEmpty(RealtimeRegionState.EmptyPassesBeforeClearing, dialogue);
        for (var poll = 0; poll < RealtimeRegionState.LongestHoldPolls; poll++) state.Examine(frame.Capture, dialogue);
        Assert.True(state.TakeHeldOverlayExpiry());

        frame.ChangeText();
        var waited = 0;
        RealtimeReadReason reason;
        while ((reason = state.Examine(frame.Capture, dialogue)) == RealtimeReadReason.Nothing)
            Assert.True(++waited <= RealtimeRegionState.MaxTextUnsettledPolls, "the line coming back was not read");
        Assert.Equal(RealtimeReadReason.TextChanged, reason);
        Assert.Equal(dialogue ? 0 : RealtimeRegionState.MaxTextUnsettledPolls, waited);

        Assert.Equal("", state.RenderedText);
        var read = new[] { new OverTranslate.Services.OcrTextBlock("A complete line.", new System.Windows.Rect(10, 40, 300, 20)) };
        var merged = dialogue
            ? state.Dialogue.Merge(state.RenderedLines, read)
            : state.Dialogue.MergePanel(state.RenderedLines, read);
        Assert.True(merged.Changed);
    }

    [Fact]
    public void TheHoldIsLongerThanAPauseBetweenLines()
    {
        // A name plate shown before its line is typed out held 300ms; staged sessions brought the
        // next line within 600ms of an empty reading every time. The hold has to clear both well.
        Assert.True(RealtimeRegionState.LongestHoldOverStillPicture >= TimeSpan.FromSeconds(1));
        Assert.True(RealtimeRegionState.LongestHoldPolls * RealtimeRegionState.PollInterval
            >= TimeSpan.FromSeconds(1));
        // And shorter than the idle scan, which is what took down a translation over a picture
        // that only looks still.
        Assert.True(RealtimeRegionState.LongestHoldPolls < RealtimeRegionState.IdleScanPolls);
    }

    // A line read and shown, then gone from a picture that holds still, and the first reading of
    // it empty — the moment the overlay used to be left up for good.
    private static (RealtimeRegionState State, FakeFrame Frame) TextGoneAndReadEmpty(int keep, bool dialogue)
    {
        var state = new RealtimeRegionState(RealtimeTextOrientation.Horizontal, keep);
        var frame = new FakeFrame();
        var read = new[] { new OverTranslate.Services.OcrTextBlock("A complete line.", new System.Windows.Rect(10, 40, 300, 20)) };
        state.RememberRead(read);
        state.MarkRendered(OneLine, frame.Capture, state.Dialogue.Merge([], read).Lines);

        frame.ChangeText();
        var polls = 0;
        while (!state.Observe(frame.Capture, dialogue))
            Assert.True(++polls <= RealtimeRegionState.MaxTextUnsettledPolls, "the line going was not read");
        ReadEmpty(state, frame);
        return (state, frame);
    }

    // What ReadRegionAsync does with a pass that found nothing.
    private static void ReadEmpty(RealtimeRegionState state, FakeFrame frame)
    {
        state.RememberRead([]);
        state.Dialogue.Reset();
        state.MarkRendered([], frame.Capture, "");
    }

    [Fact]
    public void ARegionHuntingForTextScansOftenEnoughToCatchAShortLine()
    {
        // A line that shows for a second and a half has to be caught inside its own lifetime. With a
        // 250ms poll this is the search rate over live content, so it has to stay well under that.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();

        int polls = 0;
        while (!state.Observe(frame.Capture))
        {
            frame.MoveBackground();
            polls++;
        }

        Assert.True(polls <= 2, $"a region with no known text only scanned every {polls + 1} polls");
    }

    [Fact]
    public void TheSearchRateNeverSlowsDownHoweverLongTheRegionStaysEmpty()
    {
        // Easing off after a quiet spell would save real work, but the moment it eased off is the
        // moment a short line could slip through between scans — and the user cannot tell that from
        // the feature not working.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();

        for (int i = 0; i < 40; i++)
            state.MarkRendered([], frame.Capture, "");

        // Moved before the first poll: MarkRendered has just recorded the current picture, so a poll
        // taken against it would only report that nothing has happened yet.
        frame.MoveBackground();

        int polls = 0;
        while (!state.Observe(frame.Capture))
        {
            frame.MoveBackground();
            polls++;
        }

        Assert.Equal(RealtimeRegionState.MaxUnsettledPolls, polls);
    }

    [Fact]
    public void AShortLineAppearingInABigBlockIsNoticed()
    {
        // The reported bug. A line of text is a small share of the block someone draws around a
        // dialogue box — measured at 0.8–2.3% of the cells against a 5% bar — so the share over the
        // whole area called it nothing, and over a still picture nothing is what it stayed: the
        // frame never changes again, so the answer never changes either. Pausing and resuming was
        // the only way out, which is exactly how it was reported.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered([], frame.Capture, "");

        frame.ShowShortLine();

        Assert.False(state.Observe(frame.Capture));   // one poll to settle, as ever
        Assert.True(state.Observe(frame.Capture));
    }

    [Fact]
    public void AChangeUnderEveryBarIsStillReadEventually()
    {
        // Nothing can be made sensitive enough to promise this away: "はい。" becoming "いいえ。"
        // moves 3.1% of even the rows it lands in. So the floor is time rather than sensitivity — a
        // region whose picture is not the one it was read from is read again, however little of it
        // moved, and the user is never left with a line that will not arrive.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");

        frame.Flicker();

        var polls = 1;
        while (!state.Observe(frame.Capture))
        {
            polls++;
            Assert.True(polls <= RealtimeRegionState.IdleScanPolls,
                $"a sub-threshold change was still unread after {polls} polls");
        }

        Assert.Equal(RealtimeRegionState.IdleScanPolls, polls);
    }

    [Fact]
    public void TheIdleScanIsNotWorthItsOwnLatency()
    {
        // The number the argument is about: what a reader waits, worst case, for a change nothing
        // else could see. Two seconds is a pause; it is not a feature that does not work.
        var idle = RealtimeRegionState.IdleScanPolls * RealtimeRegionState.PollInterval;

        Assert.InRange(idle, TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(2500));
    }

    [Fact]
    public void AnIdleScanThatFoundNothingDoesNotRunAgainOnTheNextPoll()
    {
        // Otherwise the scan stops being an interval and becomes every poll for as long as the
        // region keeps flickering — which is most of what a game window does.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");

        frame.Flicker();
        for (var poll = 1; poll < RealtimeRegionState.IdleScanPolls; poll++)
            Assert.False(state.Observe(frame.Capture));
        Assert.True(state.Observe(frame.Capture));

        // Read, and the reading found nothing new — the gate's own answer, recorded as looked at.
        state.MarkScanned(frame.Capture);

        for (var poll = 1; poll < RealtimeRegionState.IdleScanPolls; poll++)
            Assert.False(state.Observe(frame.Capture));
    }

    [Fact]
    public void AFrameTheGateTurnedAwayIsStillReadProperly()
    {
        // The gate is a detection at a third of the region's size, and it is wrong in the direction
        // that matters: measured over a panel corpus scaled the way a user's block scales it, its
        // smaller size misses 11 of 23 frames that hold text and one frame is missed by both sizes.
        // A shipped session showed what that costs when its answer is taken as final — nine lines
        // of 19px Korean on a still screen, turned away at the gate and then never looked at again
        // until the user pressed 暫停 and 繼續. So a frame the gate turned away is recorded as
        // looked at, to stop the region asking at every poll, and deliberately not as read.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered([], frame.Capture, "");

        frame.MoveBackground();
        Assert.False(state.Observe(frame.Capture));
        Assert.True(state.Observe(frame.Capture));
        state.MarkScanned(frame.Capture);

        var polls = 0;
        while (!state.Observe(frame.Capture))
        {
            polls++;
            Assert.True(polls <= RealtimeRegionState.IdleScanPolls,
                $"a frame the gate turned away was still unread after {polls} polls");
        }
    }

    [Fact]
    public void AFrameTheGateTurnedAwayIsNotExaminedAgainForever()
    {
        // The picture changed once and holds still. Nothing records that frame — the words on screen
        // have not changed, so nothing was rendered — and without MarkScanned every later poll
        // compares the region against a print of the older frame, calls it a change, and asks the
        // gate again at every single poll.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered([], frame.Capture, "");

        frame.MoveBackground();
        Assert.False(state.Observe(frame.Capture));
        Assert.True(state.Observe(frame.Capture));

        state.MarkScanned(frame.Capture);

        for (var poll = 1; poll < RealtimeRegionState.IdleScanPolls; poll++)
            Assert.False(state.Observe(frame.Capture));
    }

    [Fact]
    public void RenderedTextIsWhatWasLastMarked()
    {
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        Assert.Equal("", state.RenderedText);

        state.MarkRendered(OneLine, frame.Capture, "hello");
        Assert.Equal("hello", state.RenderedText);
    }

    [Fact]
    public void HowWellTheShownLineWasReadIsRemembered()
    {
        // What a later reading of the same sentence is compared against before it may replace it.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        Assert.Equal(0, state.RenderedConfidence);

        state.MarkRendered(OneLine, frame.Capture, "hello", 0.93);
        Assert.Equal(0.93, state.RenderedConfidence);

        // Nothing on screen means nothing to beat, so the next reading wins whatever it scored.
        state.Invalidate();
        Assert.Equal(0, state.RenderedConfidence);
    }

    [Fact]
    public void InvalidatingMakesAnUnchangedRegionWorthReadingAgain()
    {
        // A translation that failed after the pass had been recorded. Nothing on screen has changed,
        // so without this the region would compare itself against a record of the very frame it is
        // looking at and never read it again — the line would simply never appear.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");

        Assert.False(state.Observe(frame.Capture));

        state.Invalidate();

        int polls = 0;
        while (!state.Observe(frame.Capture))
        {
            polls++;
            Assert.True(polls <= RealtimeRegionState.MaxTextUnsettledPolls,
                "an invalidated region was not read again");
        }
    }

    [Fact]
    public void InvalidatingForgetsTheRenderedTextButNotWhereItWas()
    {
        // The text never reached the screen, so claiming it is rendered would suppress the retry as
        // "the same words we already show". Where the words are has not stopped being true, though,
        // and giving up the strips would put the region back to searching its whole area.
        var state = new RealtimeRegionState();
        var frame = new FakeFrame();
        state.MarkRendered(OneLine, frame.Capture, "hello");

        state.Invalidate();

        Assert.Equal("", state.RenderedText);
        Assert.True(state.IsWatchingText);
    }

    /// <summary>
    /// Stands in for a captured frame: one brightness for the whole region, another for the text
    /// strips, so a test can move the background and the text independently. Each step is well over
    /// the fingerprint's tolerance, so a move here is unambiguously a change.
    /// </summary>
    private sealed class FakeFrame
    {
        private byte _background = 20;
        private byte _text = 200;
        private int _lit;
        private bool _speck;

        public void MoveBackground() => _background += 40;
        public void ChangeText() => _text -= 40;

        /// <summary>
        /// A line of text appearing in a region far bigger than the line: five cells of a hundred,
        /// which is under the share of the whole area that counts as a change and over the share of
        /// the rows it lands in. What a short line in a dialogue box measures at.
        /// </summary>
        public void ShowShortLine() => _lit = 5;

        /// <summary>
        /// A caret blinking, or an animated prompt: one cell, under every bar there is — and still
        /// not the frame that was read.
        /// </summary>
        public void Flicker() => _speck = !_speck;

        public FrameFingerprint Capture(IReadOnlyList<Rectangle>? bands)
        {
            var cells = new byte[100];
            Array.Fill(cells, bands is null ? _background : _text);
            if (bands is null)
            {
                for (var i = 0; i < _lit; i++) cells[i] = 255;
                if (_speck) cells[60] = 255;
            }
            return new FrameFingerprint(cells);
        }
    }
}
