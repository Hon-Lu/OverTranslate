using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Interop;
using OverTranslate.Layout;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Views;
using OverTranslate.Views.Capture;
using OverTranslate.Views.Overlay;
using Xunit;

namespace OverTranslate.Tests;

/// <summary>Drive the tray window's actual teardown without showing a window or taking a screenshot.</summary>
public class CaptureLifetimeTests
{
    private static readonly Rect Box = new(0, 0, 320, 160);
    private static readonly CaptureReframe.Inputs Inputs = new(Box, "EN", "JA", false, TranslationProvider.Google);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndingTheCaptureReleasesTheResultAndRecognition(bool overlayClosesFirst) => OnSta(() =>
    {
        var main = new MainWindow();
        var result = Translated();
        var overlay = Overlay(result);
        Invoke(main, "PutCaptureResult", result);
        if (overlayClosesFirst)
            Invoke(main, "AttachOverlay", overlay);
        else
            Set(main, "_overlayWindow", overlay);

        // Keep the owner alive and the original lists in use, as an outstanding request would.
        var capture = new object();
        var reuse = Field<CaptureOcrReuse>(main, "_ocrReuse");
        reuse.Remember(capture, Box, "EN", false, CaptureLayoutMode.General, result.OcrBlocks);
        Set(main, "_captureTranslating", true);
        using var session = new CancellationTokenSource();
        Set(main, "_sessionCts", session);
        Assert.Same(result.Backdrop, Read(main).Backdrop);
        Assert.Same(result.Backdrop, Field<CaptureBubbleBackdrop>(overlay, "_backdrop"));
        Assert.True(reuse.TryGet(capture, Box, "EN", false, CaptureLayoutMode.General, out _));

        if (overlayClosesFirst) overlay.Close();
        else Assert.True(main.ForceCloseOverlays());

        var ended = Read(main);
        Assert.Null(ended.Backdrop);
        Assert.Empty(ended.OcrBlocks);
        Assert.Empty(ended.TranslatedBlocks);
        Assert.Empty(ended.ColoredBlocks);
        Assert.Null(ended.Filter);
        Assert.Null(ended.FilterShapes);
        Assert.Null(ended.FilterRequest);
        Assert.Null(ended.EngineUsage);
        Assert.Null(Field<CaptureBubbleBackdrop?>(overlay, "_backdrop"));
        Assert.False(Field<bool>(main, "_captureTranslating"));
        Assert.False(reuse.TryGet(capture, Box, "EN", false, CaptureLayoutMode.General, out _));
        Assert.True(session.IsCancellationRequested);
        Assert.False(main.IsCapturing);
        Assert.False(main.ForceCloseOverlays());
        Assert.Single(result.OcrBlocks);
        Assert.Single(result.TranslatedBlocks);
        Assert.Single(result.ColoredBlocks);
    });

    [Fact]
    public void TeardownReleasesTheResultEvenIfAWindowCloseThrows() => OnSta(() =>
    {
        var main = new MainWindow();
        var result = Translated();
        var overlay = Overlay(result);
        Invoke(main, "AttachOverlay", overlay);
        Invoke(main, "PutCaptureResult", result);
        Assert.Null(Invoke(main, "BuildSelectionScreenshot", false));
        bool notified = false;
        overlay.Closed += (_, _) =>
        {
            notified = true;
            throw new InvalidOperationException("Simulate a failing window close handler.");
        };

        Assert.True(main.ForceCloseOverlays());
        Assert.True(notified);
        Assert.False(main.IsCapturing);
        Assert.Null(Read(main).Backdrop);
        Assert.Null(Field<CaptureBubbleBackdrop?>(overlay, "_backdrop"));
    });

    [Fact]
    public void RepaintAndReframeCanUseTheBackdropUntilTheOverlayCloses() => OnSta(() =>
    {
        var main = new MainWindow();
        var result = Translated();
        var overlay = Overlay(result);
        Invoke(main, "AttachOverlay", overlay);
        Invoke(main, "PutCaptureResult", result);
        var reframe = Field<CaptureReframe>(main, "_reframe");

        // The same overlay receives the previous answer when a re-translation fails.
        typeof(OverlayWindow).GetField("_isLoaded", Private)!.SetValue(overlay, true);
        overlay.ShowProcessing(0, 0, Box.Width, Box.Height, "...");
        var previous = Read(main);
        overlay.UpdateBlocks(previous.ColoredBlocks, previous.OcrBlocks, 0, 0, Box.Width, Box.Height,
            "EN", "JA", false, previous.Backdrop);
        overlay.ApplyHidden(previous.ColoredBlocks);
        Assert.True(overlay.HasTranslationLayer);
        Assert.Same(result.Backdrop, Field<CaptureBubbleBackdrop>(overlay, "_backdrop"));

        reframe.Hold(Inputs, previous);
        Invoke(main, "PutCaptureResult", CaptureResult.Empty("JA"));
        Assert.Same(result.Backdrop, reframe.Take(Inputs)!.Backdrop);
        reframe.Hold(Inputs, previous);
        overlay.Close();
        Assert.False(reframe.IsHolding);
        Assert.Null(reframe.Take(Inputs));
    });

    [Fact]
    public void LateCloseAndCancelledRequestCannotRetireTheNextCapture() => OnSta(() =>
    {
        var main = new MainWindow();
        var old = Overlay(Translated());
        Invoke(main, "AttachOverlay", old);
        int before = Field<int>(main, "_selectionSessionId");
        using var session = new CancellationTokenSource();
        Set(main, "_sessionCts", session);
        bool currentWhenCancelled = true;
        using var registration = session.Token.Register(() =>
        {
            currentWhenCancelled = (bool)Invoke(main, "IsCurrentSelectionSession", before, null, null)!;
            throw new InvalidOperationException("A failing cancellation callback must not strand the window.");
        });

        Assert.True(main.ForceCloseOverlays());
        Assert.False(currentWhenCancelled);
        Assert.False(main.IsCapturing);

        var next = Translated();
        var current = Overlay(next);
        Invoke(main, "AttachOverlay", current);
        Invoke(main, "PutCaptureResult", next);
        int after = Field<int>(main, "_selectionSessionId");
        Invoke(main, "OnOverlayClosed", old, EventArgs.Empty);
        Assert.False((bool)Invoke(main, "IsCurrentSelectionSession", before, null, null)!);
        Assert.True((bool)Invoke(main, "IsCurrentSelectionSession", after, null, null)!);
        Assert.Same(next.Backdrop, Read(main).Backdrop);
        Assert.Same(current, Field<OverlayWindow>(main, "_overlayWindow"));
        current.Close();
        Assert.False(main.IsCapturing);
    });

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

    private static OverlayWindow Overlay(CaptureResult result)
    {
        var window = new OverlayWindow(result.ColoredBlocks, result.OcrBlocks, 0, 0,
            Box.Width, Box.Height, "EN", "JA", false, result.Backdrop);
        Assert.Equal(IntPtr.Zero, new WindowInteropHelper(window).Handle);
        return window;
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
