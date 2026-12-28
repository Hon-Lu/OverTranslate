using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security;
using System.Windows;
using OverTranslate.Models;
using OverTranslate.Services;
using Xunit;

namespace OverTranslate.Tests;

public class ThemeServiceTests
{
    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    [InlineData("System")]
    public void ThemeChoiceSurvivesSaveAndReload(string choice)
    {
        var saved = SettingsService.Serialize(new AppSettings { Theme = choice });
        var settings = SettingsService.Parse(saved);

        Assert.Equal(choice, settings.Theme);
        Assert.Equal(choice, SettingsService.Parse(SettingsService.Serialize(settings)).Theme);
    }

    [Fact]
    public void NewInstallAndBuildTemplateDefaultToSystem()
    {
        var path = Path.Combine(StringsParityTests.ProjectDirectory(), "appsettings.json");
        Assert.Equal("System", new AppSettings().Theme);
        Assert.Equal("System", SettingsService.Parse(File.ReadAllText(path)).Theme);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"Theme":"  "}""")]
    [InlineData("""{"Theme":null}""")]
    [InlineData("""{"Theme":42}""")]
    [InlineData("""{"Theme":""}""")]
    [InlineData("""{"Theme":"unknown"}""")]
    public void MissingOrInvalidChoiceKeepsTheDefault(string json)
    {
        var choice = SettingsService.Parse(json).Theme;
        Assert.Equal("System", choice);
        Assert.Equal("Light", ThemeService.Resolve(choice, () => 1));
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void FixedChoicesNeverConsultWindows(string choice) =>
        Assert.Equal(choice, ThemeService.Resolve(choice, () => throw new InvalidOperationException()));

    [Theory]
    [InlineData(null)]
    [InlineData("unknown")]
    public void UnrecognisedChoicesFollowWindows(string? choice)
    {
        Assert.Equal("Light", ThemeService.Resolve(choice, () => 1));
        Assert.Equal("Dark", ThemeService.Resolve(choice, () => 0));
    }

    [Fact]
    public void DefaultingTheThemeKeepsCustomSubtitleColours()
    {
        var settings = SettingsService.Parse("""
            {"Realtime":{"TextColor":"#FABB38","ScrimColor":"#132844"}}
            """);

        Assert.Equal("System", settings.Theme);
        Assert.Equal("#FABB38", settings.Realtime.TextColor);
        Assert.Equal("#132844", settings.Realtime.ScrimColor);
    }

    [Theory]
    [InlineData(1, "Light")]
    [InlineData(0, "Dark")]
    [InlineData(null, "Dark")]
    [InlineData(2, "Dark")]
    [InlineData("1", "Dark")]
    public void FollowsTheAppsDwordOrFallsBackToDark(object? value, string expected) =>
        Assert.Equal(expected, ThemeService.Resolve("System", () => value));

    [Fact]
    public void RepeatedPanelLoadsKeepOneHandlerAndUnloadingReleasesIt()
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var panel = new FrameworkElement();
                var changed = typeof(ThemeService).GetField(nameof(ThemeService.Changed),
                    BindingFlags.Static | BindingFlags.NonPublic)!;
                void Notify() => ((EventHandler?)changed.GetValue(null))?.Invoke(null, EventArgs.Empty);

                int refreshes = 0;
                ThemeService.RefreshWhileLoaded(panel, () => refreshes++);
                for (int i = 1; i <= 2; i++)
                {
                    panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    Notify();
                    panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                    Assert.Equal(i, refreshes);
                    Notify();
                    Assert.Equal(i, refreshes);
                }
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    [Fact]
    public void ReadFailuresDoNotPreventFollowingLaterChanges()
    {
        var settings = SettingsService.Parse("""{"Theme":"System","SourceLanguage":"JA"}""");
        foreach (var error in new Exception[] { new IOException(), new UnauthorizedAccessException(), new SecurityException() })
            Assert.Equal("Dark", ThemeService.Resolve(settings.Theme, () => throw error));

        foreach (int value in new[] { 1, 1, 0, 1 })
            Assert.Equal(value == 1 ? "Light" : "Dark", ThemeService.Resolve(settings.Theme, () => value));

        Assert.Equal("System", settings.Theme);
        Assert.Equal("JA", settings.SourceLanguage);
    }
}
