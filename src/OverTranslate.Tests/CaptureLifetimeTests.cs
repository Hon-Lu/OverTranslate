using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using OverTranslate.Layout;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Views;
using OverTranslate.Views.Capture;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>Drive the tray window's actual teardown without showing a window or taking a screenshot.</summary>
public class CaptureLifetimeTests
{
    private static readonly Rect Box = new(0, 0, 320, 160);
    private static readonly CaptureReframe.Inputs Inputs = new(Box, "EN", "JA", false, TranslationProvider.Google);

    // Exercise the actual teardown on a tray window with no HWND, hooks or service-backed
    // overlay. A settings singleton created by one test would outlive its STA thread.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndingTheCaptureReleasesTheResultAndRecognition(bool editing) => OnSta(() =>
    {
        var main = new MainWindow();
        Assert.Equal(IntPtr.Zero, new WindowInteropHelper(main).Handle);
        var result = Translated();
        Invoke(main, "PutCaptureResult", result);
        Assert.Same(result.Backdrop, Read(main).Backdrop);

        var reframe = Field<CaptureReframe>(main, "_reframe");
        if (editing)
        {
            reframe.Hold(Inputs, Read(main));
            Invoke(main, "PutCaptureResult", CaptureResult.Empty("JA"));
            Assert.True(reframe.IsHolding);
        }

        // Keep the original lists in use, as an outstanding request would.
        var capture = new object();
        var reuse = Field<CaptureOcrReuse>(main, "_ocrReuse");
        reuse.Remember(capture, Box, "EN", false, CaptureLayoutMode.General, result.OcrBlocks);
        Set(main, "_captureTranslating", true);
        using var session = new CancellationTokenSource();
        Set(main, "_sessionCts", session);
        Assert.True(reuse.TryGet(capture, Box, "EN", false, CaptureLayoutMode.General, out _));

        Close(main);

        var ended = Read(main);
        Assert.Null(ended.Backdrop);
        Assert.Empty(ended.OcrBlocks);
        Assert.Empty(ended.TranslatedBlocks);
        Assert.Empty(ended.ColoredBlocks);
        Assert.Null(ended.Filter);
        Assert.Null(ended.FilterShapes);
        Assert.Null(ended.FilterRequest);
        Assert.Null(ended.EngineUsage);
        Assert.False(Field<bool>(main, "_captureTranslating"));
        Assert.False(reuse.TryGet(capture, Box, "EN", false, CaptureLayoutMode.General, out _));
        Assert.False(reframe.IsHolding);
        Assert.True(session.IsCancellationRequested);
        Assert.False(main.IsCapturing);
        Assert.False(main.ForceCloseOverlays());
        Assert.Single(result.OcrBlocks);
        Assert.Single(result.TranslatedBlocks);
        Assert.Single(result.ColoredBlocks);
    });

    [Fact]
    public void LateCloseAndCancelledRequestCannotRetireTheNextCapture() => OnSta(() =>
    {
        var main = new MainWindow();
        var old = Translated();
        Invoke(main, "PutCaptureResult", old);
        int before = Field<int>(main, "_selectionSessionId");
        bool Current() => (bool)Invoke(main, "IsCurrentSelectionSession", before, null, null)!;
        Assert.True(Current());
        using var session = new CancellationTokenSource();
        Set(main, "_sessionCts", session);
        bool currentWhenCancelled = true;
        bool releasedWhenCancelled = false;
        using var registration = session.Token.Register(() =>
        {
            currentWhenCancelled = Current();
            releasedWhenCancelled = Read(main).Backdrop == null;
            throw new InvalidOperationException("A failing cancellation callback must not strand the session.");
        });

        // The actual guard used after awaiting recognition runs only when we drain the dispatcher.
        bool currentWhenDelivered = true;
        var queued = main.Dispatcher.InvokeAsync(() => { currentWhenDelivered = Current(); });
        Close(main);
        Assert.False(currentWhenCancelled);
        Assert.True(releasedWhenCancelled);
        Assert.False(main.IsCapturing);

        var next = Translated();
        Invoke(main, "PutCaptureResult", next);
        Assert.Equal(DispatcherOperationStatus.Pending, queued.Status);
        Assert.Equal(DispatcherOperationStatus.Completed, queued.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(currentWhenDelivered);
        Assert.Same(next.Backdrop, Read(main).Backdrop);
    });

    private static void Close(MainWindow main) =>
        typeof(MainWindow).InvokeMember("CloseAll", Private | BindingFlags.InvokeMethod | BindingFlags.OptionalParamBinding,
            null, main, ["test"]);

    private static CaptureResult Translated()
    {
        using var frame = new System.Drawing.Bitmap((int)Box.Width, (int)Box.Height);
        var backdrop = Assert.IsType<CaptureBubbleBackdrop>(CaptureBubbleBackdrop.FromRepaired(frame));
        var lines = new List<OcrTextBlock> { new("test", Box) };
        var answer = new TranslatedBlock("test", "テスト", Box);
        return new CaptureResult(lines, [answer], [answer], backdrop, false, "EN", "JA",
            new CaptureFilteredTranslation(lines, false),
            new CaptureBubbleShapes(lines, CaptureLayoutMode.General, false, "JA"),
            new TranslateRequest("EN", "JA", false, CaptureLayoutMode.General),
            new("primary", "", "primary", false));
    }

    private static CaptureResult Read(MainWindow main) => (CaptureResult)Invoke(main, "TakeCaptureResult", "EN")!;

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, Private)!.GetValue(owner)!;
    private static void Set(MainWindow main, string name, object value) =>
        typeof(MainWindow).GetField(name, Private)!.SetValue(main, value);
    private static object? Invoke(MainWindow main, string name, params object?[] args) =>
        typeof(MainWindow).GetMethod(name, Private)!.Invoke(main, args);

    private static void OnSta(Action check)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { check(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
