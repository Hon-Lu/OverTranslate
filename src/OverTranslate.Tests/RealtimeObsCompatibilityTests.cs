using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Xml.Linq;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Views.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class RealtimeObsCompatibilityTests
{
    [Fact]
    public void GuideTextIsOutsideTheShadowLayer()
    {
        // An effect on a parent rasterizes all its text, visibly blurring the popup at 125% DPI.
        XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var guide = XDocument.Load(Path.Combine(StringsParityTests.ProjectDirectory(),
            "Views", "Realtime", "RealtimeObsHelp.xaml")).Descendants(p + "Popup").Single();
        var labels = guide.Descendants(p + "TextBlock").ToArray();
        Assert.NotEmpty(labels);
        Assert.DoesNotContain(labels.SelectMany(label => label.AncestorsAndSelf()).Distinct(),
            layer => layer.Attribute("Effect") != null ||
                     layer.Elements().Any(child => child.Name.LocalName.EndsWith(".Effect", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Realtime":{"CaptureMode":"Window"}}""")]
    [InlineData("""{"Realtime":{"ObsWindowCaptureCompatibility":"invalid"}}""")]
    public void MissingOrInvalidPreferenceKeepsFocusProtection(string json)
    {
        Assert.False(SettingsService.Parse(json).Realtime.ObsWindowCaptureCompatibility);
    }

    [Theory]
    [InlineData(RealtimeCaptureMode.Screen)]
    [InlineData(RealtimeCaptureMode.Window)]
    public void SavedPreferenceAppliesToBothSourcesAndOnlyChangesOnRestart(RealtimeCaptureMode mode)
    {
        var settings = new AppSettings();
        settings.Realtime.ObsWindowCaptureCompatibility = true;
        var saved = SettingsService.Parse(SettingsService.Serialize(settings));
        saved.Realtime.ResetAppearance();

        RealtimeStartRequest Start() => RealtimeQuickStart.Build(saved,
            new System.Drawing.Rectangle(0, 0, 640, 360), "EN", "ZH-HANT",
            saved.Realtime.Provider, mode, IntPtr.Zero);

        var running = Start();
        saved.Realtime.ObsWindowCaptureCompatibility = false;
        Assert.True(RealtimeQuickStart.WithAppearance(running, saved.Realtime).ObsWindowCaptureCompatibility);
        Assert.False(Start().ObsWindowCaptureCompatibility);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyNoActivateIsOptionalOnTheNativeBlock(bool compatibility)
    {
        const int noActivate = 0x08000000, transparent = 0x20, layered = 0x80000;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var window = new RealtimeBlockWindow(0, new System.Drawing.Rectangle(0, 0, 320, 90),
                    _ => null, "EN", "ZH-HANT", "#FFFFFF", "#000000", 80,
                    obsWindowCaptureCompatibility: compatibility);
                try
                {
                    // Create the actual HWND without ever displaying a window on the desktop.
                    var hwnd = new WindowInteropHelper(window).EnsureHandle();
                    int style = GetWindowLong(hwnd, -20);
                    Assert.Equal(!compatibility, (style & noActivate) != 0);
                    Assert.Equal(transparent | layered, style & (transparent | layered));
                    Assert.False(window.ShowActivated);
                    Assert.False(window.Focusable);
                    Assert.False(window.IsHitTestVisible);
                }
                finally { window.Close(); }
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);
}
