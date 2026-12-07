using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

/// <summary>
/// 文字穩定後才送出翻譯: a line still being typed out is held back until it stops, and nothing
/// else waits — see <see cref="RealtimeTypingHold"/>.
/// </summary>
public class RealtimeTypingHoldTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(150);

    // A session's cache, as the hold sees it: what has been sent is no longer needed.
    private sealed class Session
    {
        public readonly RealtimeTypingHold Hold = new();
        public readonly HashSet<string> Translated = new(StringComparer.Ordinal);
        public readonly List<string> Sent = [];
        public TimeSpan Now = TimeSpan.FromSeconds(10);

        public RealtimeTypingHold.Decision Read(params string[] lines) => Apply(Hold.Decide(lines, Needs, Now), lines);

        public RealtimeTypingHold.Decision Settle(params string[] lines) => Apply(Hold.Settle(lines, Needs, Now), lines);

        private bool Needs(string text) => !Translated.Contains(text);

        private RealtimeTypingHold.Decision Apply(RealtimeTypingHold.Decision decision, string[] lines)
        {
            foreach (var line in lines.Distinct())
                if (!decision.IsHeld(line) && Translated.Add(line))
                    Sent.Add(line);
            Now += Poll;
            return decision;
        }
    }

    [Fact]
    public void ALineSeenForTheFirstTimeIsSentAtOnce()
    {
        var session = new Session();

        Assert.False(session.Read("今日は晴れです。").Holds);
        Assert.Equal(["今日は晴れです。"], session.Sent);
        Assert.False(session.Hold.Holding);
    }

    [Fact]
    public void ALineTypedOnIsHeld_ThenSentOnceReadTheSameAgain()
    {
        var session = new Session();

        session.Read("今日");
        var typing = session.Read("今日は晴");
        Assert.True(typing.Holds);
        Assert.Equal("今日", typing.ShownAs["今日は晴"]);
        Assert.True(session.Hold.Holding);

        Assert.True(session.Read("今日は晴れです。").Holds);
        Assert.False(session.Read("今日は晴れです。").Holds);

        Assert.Equal(["今日", "今日は晴れです。"], session.Sent);
        Assert.False(session.Hold.Holding);
    }

    [Fact]
    public void AHeldLineIsSentWhenTheRegionSettles()
    {
        var session = new Session();

        session.Read("Hello");
        session.Read("Hello, wor");
        Assert.True(session.Read("Hello, world.").Holds);

        // The text has not changed since that read: the last reading is the finished line.
        Assert.False(session.Settle("Hello, world.").Holds);
        Assert.Equal(["Hello", "Hello, world."], session.Sent);
    }

    [Fact]
    public void ALineStillGrowingIsSentAtTheLongestHold()
    {
        var session = new Session();
        var text = "";
        var reads = 0;
        // Typed for ever, a character a poll: sent at most every LongestHold.
        for (var i = 0; i < 40; i++)
        {
            text += (char)('a' + i % 26);
            session.Read(text);
            reads++;
        }

        var span = Poll * reads;
        var most = (int)Math.Ceiling(span / RealtimeTypingHold.LongestHold) + 1;
        Assert.InRange(session.Sent.Count, 2, most);
        Assert.True(session.Sent.Count < reads / 4);
    }

    [Fact]
    public void TheLongestHoldCountsFromTheLastSend()
    {
        var session = new Session();
        session.Read("ab");
        var polls = (int)(RealtimeTypingHold.LongestHold / Poll);
        var text = "ab";
        for (var i = 1; i < polls; i++)
        {
            text += "c";
            Assert.True(session.Read(text).Holds);
        }

        text += "c";
        Assert.False(session.Read(text).Holds);
        text += "d";
        Assert.True(session.Read(text).Holds);
    }

    [Fact]
    public void TheNextSubtitleIsNotTypedOnFromThePreviousOne()
    {
        var session = new Session();

        session.Read("Where are you going?");
        Assert.False(session.Read("To the station.").Holds);
        Assert.False(session.Read("I'll come with you.").Holds);
        Assert.Equal(3, session.Sent.Count);
    }

    [Fact]
    public void NewChatLinesAreSentAtOnce_AndTheOldOnesCostNothing()
    {
        var session = new Session();

        session.Read("A: hi", "B: hello");
        Assert.False(session.Read("A: hi", "B: hello", "C: anyone up for a raid?").Holds);
        Assert.False(session.Read("B: hello", "C: anyone up for a raid?", "A: sure").Holds);
        Assert.Equal(["A: hi", "B: hello", "C: anyone up for a raid?", "A: sure"], session.Sent);
    }

    [Fact]
    public void OnlyTheLineBeingTypedWaits_TheFinishedOnesBesideItGo()
    {
        var session = new Session();

        session.Read("勇者よ、よく来た。", "この");
        var decision = session.Read("勇者よ、よく来た。", "この剣を", "王様");

        // The first line was translated already; the new third line is sent at once.
        Assert.True(decision.IsHeld("この剣を"));
        Assert.False(decision.IsHeld("王様"));
        Assert.Contains("王様", session.Sent);
        Assert.DoesNotContain("この剣を", session.Sent);
    }

    [Fact]
    public void ALineReadDifferentlyRatherThanTypedOnIsNotHeld()
    {
        var session = new Session();

        // A misreading inside the line, not more of it.
        session.Read("The quick brown fox jumps");
        Assert.False(session.Read("The quick brovvn fox jumps").Holds);
        // Shorter: a line typed over, or the last glyph lost.
        Assert.False(session.Read("The quick brown fox").Holds);
    }

    [Fact]
    public void ALineAlreadyTranslatedIsNeverHeld()
    {
        var session = new Session();
        session.Translated.Add("Hello there");

        session.Read("Hello");
        Assert.False(session.Read("Hello there").Holds);
    }

    [Fact]
    public void AfterAResetNothingIsTypedOnFrom()
    {
        var session = new Session();
        session.Read("Hello");
        session.Hold.Reset();

        Assert.False(session.Read("Hello, world").Holds);
        Assert.False(session.Hold.Holding);
    }

    [Fact]
    public void HeldForCountsFromTheFirstHeldRead()
    {
        var session = new Session();
        session.Read("He");
        var start = session.Now;
        session.Read("Hell");
        session.Read("Hello w");

        Assert.Equal(session.Now - start, session.Hold.HeldFor(session.Now));
        session.Settle("Hello w");
        Assert.Equal(TimeSpan.Zero, session.Hold.HeldFor(session.Now));
    }

    // ── The finished line is never lost (#395) ───────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void EveryTypedLineEndsUpSent_ByARepeatReadOrASettle(int charsPerPoll)
    {
        var lines = new[] { "おはようございます。", "今日はいい天気ですね、散歩に行きましょう！", "……そうだね。" };
        foreach (var settleBySecondRead in new[] { true, false })
        {
            var session = new Session();
            foreach (var line in lines)
            {
                for (var n = charsPerPoll; n < line.Length; n += charsPerPoll)
                    session.Read(line[..n]);
                session.Read(line);
                if (session.Hold.Holding)
                {
                    if (settleBySecondRead) session.Read(line);
                    else session.Settle(line);
                }

                Assert.Contains(line, session.Sent);
                Assert.False(session.Hold.Holding);
            }
        }
    }

    // ── What the overlay is handed ───────────────────────────────────────────

    private static OcrTextBlock Line(string text) => new(text, new Rect(10, 10, 80, 20), Confidence: 0.95);

    [Fact]
    public void AHeldLineShowsTheTranslationLastSent()
    {
        var drawn = RealtimeTranslationSession.WhileTyped(Line("こんにちは、元気"), "你好");

        Assert.Equal("你好", drawn.TranslatedText);
        Assert.False(drawn.Hidden);
        Assert.False(drawn.Untranslated);
    }

    [Fact]
    public void AHeldLineWithNothingBackYetIsLeftAsItIs_AndNotRetried()
    {
        var drawn = RealtimeTranslationSession.WhileTyped(Line("こんにちは、元気"), null);

        Assert.True(drawn.Hidden);
        Assert.False(drawn.Untranslated);
    }

    // ── 文字逐字顯示完畢後再翻譯 on and off ──────────────────────────────────

    // A typewriter line read over five polls, as the pump hands it on with the switch on or off.
    private static (List<string> Sent, bool EverHeld, RealtimeTypingHold Hold) TypeOut(bool waitForTyping)
    {
        var hold = new RealtimeTypingHold();
        var translated = new HashSet<string>(StringComparer.Ordinal);
        var sent = new List<string>();
        var now = TimeSpan.FromSeconds(10);
        bool everHeld = false;
        foreach (var line in new[] { "今日", "今日は晴", "今日は晴れで", "今日は晴れです。", "今日は晴れです。" })
        {
            var decision = RealtimeTranslationSession.HoldFor(
                hold, waitForTyping, settled: false, [line], text => !translated.Contains(text), now);
            everHeld |= decision.Holds;
            if (!decision.IsHeld(line) && translated.Add(line)) sent.Add(line);
            now += Poll;
        }
        return (sent, everHeld, hold);
    }

    [Fact]
    public void SwitchOn_ALineBeingTypedIsHeldUntilItStops()
    {
        var (sent, everHeld, hold) = TypeOut(waitForTyping: true);

        Assert.True(everHeld);
        Assert.Equal(["今日", "今日は晴れです。"], sent);
        Assert.False(hold.Holding);
    }

    [Fact]
    public void SwitchOff_EveryReadingIsSentAsItComes_AndTheHoldIsNeverAsked()
    {
        var (sent, everHeld, hold) = TypeOut(waitForTyping: false);

        Assert.False(everHeld);
        Assert.Equal(["今日", "今日は晴", "今日は晴れで", "今日は晴れです。"], sent);
        Assert.False(hold.Holding);
        Assert.Equal(TimeSpan.Zero, hold.HeldFor(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void SwitchOff_ASettleHoldsNothingEither()
    {
        var hold = new RealtimeTypingHold();
        var decision = RealtimeTranslationSession.HoldFor(
            hold, waitForTyping: false, settled: true, ["今日は"], _ => true, TimeSpan.FromSeconds(1));

        Assert.False(decision.Holds);
        Assert.False(hold.Holding);
    }

    // ── Typed on ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("今日は", "今日", true)]
    [InlineData("Hello, w", "Hello,", true)]
    [InlineData("Hello", "Hello", false)]
    [InlineData("Hell", "Hello", false)]
    [InlineData("Jello, world", "Hello", false)]
    [InlineData("", "", false)]
    // Long lines take a misread glyph or an ellipsis read two ways at the front.
    [InlineData("彼は静かに扉を開けて……部屋に入った。そして", "彼は静かに扉を開けて...部屋に入った。", true)]
    [InlineData("The quick brovvn fox jumps over", "The quick brown fox jumps", true)]
    public void TypedOn(string grown, string earlier, bool expected) =>
        Assert.Equal(expected, TextSimilarity.IsTypedOnFrom(grown, earlier));
}
