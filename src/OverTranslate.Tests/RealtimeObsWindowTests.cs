using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Xml.Linq;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Views.Realtime;
using Xunit;
using Rectangle = System.Drawing.Rectangle;

namespace OverTranslate.Tests;

public class RealtimeObsWindowTests
{
    // OBS can match by exact title across launches, even if the UI language changed.
    [Fact]
    public void CaptureTitleStaysTheSameInEveryLanguage()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var file in StringsParityTests.AllFiles)
        {
            var path = Path.Combine(StringsParityTests.ProjectDirectory(), "Resources", file);
            var title = XDocument.Load(path).Root!.Elements()
                .Single(e => e.Attribute(x + "Key")?.Value == "S.Window.RealtimeObs");
            Assert.Equal("OverTranslate OBS", title.Value);
        }
    }

    [Fact]
    public void ExistingSettingsKeepSeparateWindows()
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<RealtimeSettings>("{}")!;
        Assert.False(settings.ObsOverlayEnabled);
        settings.ObsOverlayEnabled = true;
        var saved = System.Text.Json.JsonSerializer.Serialize(settings);
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<RealtimeSettings>(saved)!.ObsOverlayEnabled);
    }

    [Fact]
    public void SharedLayerUsesMonitorPixelsAndKeepsMarkersOutsideTheCapture() => OnSta(() =>
    {
        var screen = new Rectangle(-1920, -360, 1920, 1080);
        var host = new RealtimeObsWindow(screen);
        var first = Block(0, new Rectangle(-1870, -335, 480, 120));
        var second = Block(1, new Rectangle(-900, 360, 400, 160), new System.Drawing.Point(-600, 40), 0.75);
        try
        {
            Assert.True(host.AllowsTransparency);
            Assert.False(host.ShowActivated);
            Assert.False(host.IsHitTestVisible);
            Assert.False(host.ShowInTaskbar);
            var handle = new WindowInteropHelper(host).EnsureHandle();
            host.Add(first);
            host.Add(second);
            var dpi = VisualTreeHelper.GetDpi(host);
            var blocks = Assert.IsType<Canvas>(host.Content);
            Assert.Equal(2, blocks.Children.Count);
            CheckBlock(0, first, new Rectangle(50, 25, 480, 120));
            CheckBlock(1, second, new Rectangle(1320, 400, 300, 120));

            // Leaving the source or editing must not strand the last translation in OBS.
            host.SetSuppressed(true);
            Assert.Equal(Visibility.Hidden, blocks.Visibility);
            host.SetSuppressed(false);
            Assert.Equal(Visibility.Visible, blocks.Visibility);
            host.Clear();
            Assert.Empty(blocks.Children);
            Assert.Equal(handle, new WindowInteropHelper(host).Handle);

            void CheckBlock(int index, RealtimeBlockWindow block, Rectangle expected)
            {
                var viewport = Assert.IsType<Border>(blocks.Children[index]);
                Assert.True(viewport.ClipToBounds);
                Assert.Equal(expected.Left, Canvas.GetLeft(viewport) * dpi.DpiScaleX, 5);
                Assert.Equal(expected.Top, Canvas.GetTop(viewport) * dpi.DpiScaleY, 5);
                Assert.Equal(expected.Width, viewport.Width * dpi.DpiScaleX, 5);
                Assert.Equal(expected.Height, viewport.Height * dpi.DpiScaleY, 5);
                Assert.True(viewport.IsAncestorOf(block.ScrimCanvas));
                Assert.True(viewport.IsAncestorOf(block.TextCanvas));
                Assert.False(viewport.IsAncestorOf(block.Marker));
                Assert.Equal(IntPtr.Zero, new WindowInteropHelper(block).Handle);
            }
        }
        finally
        {
            first.Close();
            second.Close();
            host.Close();
        }
    });

    [Fact]
    public void ReframingReusesTheSameWindowWithoutKeepingTheOldText() => OnSta(() =>
    {
        var host = new RealtimeObsWindow(new Rectangle(0, 0, 640, 360));
        var first = Block(0, new Rectangle(20, 25, 300, 80));
        var next = Block(0, new Rectangle(225, 180, 300, 80));
        try
        {
            var handle = new WindowInteropHelper(host).EnsureHandle();
            host.Add(first);
            first.SetLines([new TranslatedBlock("one", "第一句", new Rect(2, 2, 260, 32))]);
            first.Root.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            Assert.NotEmpty(first.TextCanvas.Children);
            first.SetTranslationHidden(true);
            Assert.Equal(Visibility.Hidden, first.TextCanvas.Visibility);
            Assert.Equal(Visibility.Hidden, first.ScrimCanvas.Visibility);

            var canvas = Assert.IsType<Canvas>(host.Content);
            host.Clear();
            host.Add(next);
            Assert.Single(canvas.Children);
            Assert.False(canvas.IsAncestorOf(first.TextCanvas));
            Assert.True(canvas.IsAncestorOf(next.TextCanvas));
            Assert.Empty(next.TextCanvas.Children);
            Assert.Equal(handle, new WindowInteropHelper(host).Handle);
        }
        finally
        {
            first.Close();
            next.Close();
            host.Close();
        }
    });

    private static RealtimeBlockWindow Block(int id, Rectangle bounds,
        System.Drawing.Point? displayLocation = null, double scale = 1) =>
        new(id, bounds, _ => null, "JA", "ZH-HANT", "#FFFFFF", "#101820", 85,
            displayLocation: displayLocation, displayScale: scale);

    private static void OnSta(Action check)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { check(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
