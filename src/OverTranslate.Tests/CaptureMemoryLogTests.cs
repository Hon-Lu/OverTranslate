using NLog;
using NLog.Config;
using NLog.Targets;
using OverTranslate.Services;
using Xunit;
using Stage = OverTranslate.Services.MemoryUsageLog.Stage;

namespace OverTranslate.Tests;

public class CaptureMemoryLogTests : IDisposable
{
    // A private factory so changing a level or simulating a broken target cannot affect another test.
    private readonly LogFactory _factory = new();
    private readonly MemoryTarget _lines = new() { Layout = "${level}|${message}" };
    private readonly MemoryUsageLog.CaptureBudget _budget;

    public CaptureMemoryLogTests()
    {
        Enable(_lines);
        _budget = new MemoryUsageLog.CaptureBudget(_factory.GetLogger(nameof(MemoryUsageLog)));
    }

    private void Enable(Target target)
    {
        var config = new LoggingConfiguration(_factory);
        config.AddRule(LogLevel.Info, LogLevel.Fatal, target);
        _factory.Configuration = config;
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public void OnlyThreeCapturesAndOneLinePerStage()
    {
        for (int number = 1; number <= 3; number++)
        {
            var capture = Assert.IsType<MemoryUsageLog.Capture>(_budget.Begin());
            int before = _lines.Logs.Count;
            capture.Record(Stage.Copied);
            capture.Record(Stage.Hooks);
            Assert.Equal(before, _lines.Logs.Count);
            capture.Flush();
            Assert.Equal(before + 3, _lines.Logs.Count);

            Assert.True(capture.Record(Stage.OcrStart));
            Assert.False(capture.Record(Stage.OcrStart)); // A re-selection or re-translation.
            capture.Record(Stage.OcrEnd);
            capture.Record(Stage.SessionEnd);
            capture.Flush();
            foreach (Stage stage in Enum.GetValues<Stage>())
            {
                Assert.False(capture.Record(stage));
                Assert.Matches($@"^Info\|Capture {number} {stage} Memory: private \d+MB, working set \d+MB, GC heap \d+MB, LOH \d+MB, handles \d+, GDI \d+, USER \d+$",
                    _lines.Logs[before + (int)stage]);
            }
        }

        for (int i = 0; i < 1000; i++) Assert.Null(_budget.Begin());
        Assert.Equal(18, _lines.Logs.Count);
    }

    [Theory]
    [InlineData(false, false)] // No bitmap, no window.
    [InlineData(true, false)]  // Window setup failed.
    [InlineData(true, true)]   // Cancelled before selecting.
    public void EndingBeforeTheFirstFrameFlushesJustTheStagesReached(bool copied, bool hooks)
    {
        var capture = _budget.Begin()!;
        if (copied) capture.Record(Stage.Copied);
        if (hooks) capture.Record(Stage.Hooks);
        capture.Record(Stage.SessionEnd);
        capture.Flush();
        Assert.False(capture.Record(Stage.Hooks));
        Assert.False(capture.Record(Stage.OcrStart));
        Assert.Equal(2 + (copied ? 1 : 0) + (hooks ? 1 : 0), _lines.Logs.Count);
        Assert.StartsWith("Info|Capture 1 Before ", _lines.Logs[0]);
        Assert.StartsWith("Info|Capture 1 SessionEnd ", _lines.Logs[^1]);
    }

    [Fact]
    public void AnOcrReturnAfterCancellationCannotWriteIntoTheNextCapture()
    {
        var first = _budget.Begin()!;
        first.Record(Stage.OcrStart);
        first.Record(Stage.SessionEnd);
        var second = _budget.Begin()!;
        Assert.False(first.Record(Stage.OcrEnd));
        second.Flush();
        Assert.Equal(4, _lines.Logs.Count);
        Assert.StartsWith("Info|Capture 2 Before ", _lines.Logs[3]);
        Assert.DoesNotContain(_lines.Logs, line => line.Contains("OcrEnd"));
    }

    [Fact]
    public void DisabledLoggingStillConsumesTheBudgetAndDropsPendingLines()
    {
        var first = _budget.Begin()!;
        _factory.Configuration = new LoggingConfiguration(_factory);
        first.Flush();
        Assert.False(first.Record(Stage.OcrStart));
        Assert.Null(_budget.Begin());
        Enable(_lines);
        first.Flush();
        Assert.Empty(_lines.Logs);
        _budget.Begin()!.Flush();
        Assert.StartsWith("Info|Capture 3 Before ", Assert.Single(_lines.Logs));
        Assert.Null(_budget.Begin());
    }

    [Fact]
    public void AFailedWriteDoesNotPreventLaterStagesOrGetRetried()
    {
        var target = new BrokenTarget();
        _factory.ThrowExceptions = true;
        Enable(target);
        var capture = _budget.Begin()!;
        capture.Record(Stage.Copied);
        capture.Flush();
        capture.Record(Stage.SessionEnd);
        capture.Flush();
        Assert.Equal(3, target.Attempts);
    }

    private sealed class BrokenTarget : Target
    {
        public int Attempts { get; private set; }

        protected override void Write(LogEventInfo logEvent)
        {
            Attempts++;
            throw new IOException("Simulated logging failure");
        }
    }
}
