using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using OverTranslate.Views.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class RealtimeBlockWindowTests
{
    [Fact]
    public void TranslationLayerPreservesClickThroughAndFocusProtection() => OnSta(() =>
    {
        // Inspect the real HWND without displaying anything on the test desktop.
        const int transparent = 0x20;
        const int layered = 0x80000;
        const int noActivate = 0x08000000;
        const int appWindow = 0x40000;
        var window = Block(0);
        try
        {
            var handle = new WindowInteropHelper(window).EnsureHandle();
            var style = WindowZOrderDiagnostics.ExStyle(handle);
            Assert.False(window.ShowActivated);
            Assert.False(window.Focusable);
            Assert.False(window.IsHitTestVisible);
            Assert.False(window.ShowInTaskbar);
            Assert.Equal(layered | transparent, style & (layered | transparent));
            Assert.Equal(0, style & appWindow);
            var legacy = Environment.OSVersion.Version.Build is >= 18362 and <= 22631;
            Assert.Equal(!legacy, (style & noActivate) != 0);
            Assert.Equal(legacy, RealtimeBlockActivation.IsGuarded(handle));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void ActivationGuardFollowsEachBlockAndLeavesOtherWindowsAlone() => OnSta(() =>
    {
        var first = Block(0);
        var second = Block(1);
        var other = new System.Windows.Window();
        try
        {
            var a = new WindowInteropHelper(first).EnsureHandle();
            var b = new WindowInteropHelper(second).EnsureHandle();
            var c = new WindowInteropHelper(other).EnsureHandle();
            // Exercise the compatibility path even on newer test machines.
            Assert.True(RealtimeBlockActivation.TryInstall(first));
            Assert.True(RealtimeBlockActivation.TryInstall(second));
            Assert.True(RealtimeBlockActivation.IsGuarded(a));
            Assert.True(RealtimeBlockActivation.IsGuarded(b));
            Assert.False(RealtimeBlockActivation.IsGuarded(c));
            // SetActiveWindow is confined to this STA's input queue. A normal
            // hidden HWND can become active, but neither guarded block can.
            WindowStyles.SetNoActivate(first, enabled: false);
            WindowStyles.SetNoActivate(second, enabled: false);
            SetActiveWindow(c);
            Assert.Equal(c, GetActiveWindow());
            SetActiveWindow(a);
            Assert.Equal(c, GetActiveWindow());
            first.Close();
            Assert.False(RealtimeBlockActivation.IsGuarded(a));
            Assert.True(RealtimeBlockActivation.IsGuarded(b));
            SetActiveWindow(b);
            Assert.Equal(c, GetActiveWindow());
            second.Close();
            Assert.False(RealtimeBlockActivation.IsGuarded(b));
        }
        finally
        {
            first.Close();
            second.Close();
            other.Close();
        }
    });

    [Fact]
    public void ForegroundHandoffOnlyTemporarilyExcludesTheBlocksFromCapture() => OnSta(() =>
    {
        var first = Block(0);
        var second = Block(1);
        try
        {
            var a = new WindowInteropHelper(first).EnsureHandle();
            var b = new WindowInteropHelper(second).EnsureHandle();
            Assert.True(RealtimeBlockActivation.TryInstall(first));
            Assert.True(RealtimeBlockActivation.TryInstall(second));
            WindowStyles.SetNoActivate(first, false);
            WindowStyles.SetNoActivate(second, false);

            RealtimeBlockActivation.SkipDuringHandoff();
            Assert.True(WindowStyles.IsNoActivate(a));
            Assert.True(WindowStyles.IsNoActivate(b));
            first.Close();

            second.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => { }));
            Assert.False(RealtimeBlockActivation.IsGuarded(a));
            Assert.True(RealtimeBlockActivation.IsGuarded(b));
            Assert.False(WindowStyles.IsNoActivate(b));
        }
        finally
        {
            first.Close();
            second.Close();
        }
    });

    [DllImport("user32.dll")]
    private static extern nint SetActiveWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint GetActiveWindow();

    private static RealtimeBlockWindow Block(int id) =>
        new(id, new System.Drawing.Rectangle(0, 0, 400, 120),
            _ => null, "JA", "ZH-HANT", RealtimeSubtitleColors.DefaultText,
            RealtimeSubtitleColors.DefaultScrim, RealtimeSubtitleColors.DefaultScrimOpacity);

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
