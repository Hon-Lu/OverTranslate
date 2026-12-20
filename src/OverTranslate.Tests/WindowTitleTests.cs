using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Interop;
using System.Xml.Linq;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using OverTranslate.Views;
using OverTranslate.Views.Overlay;
using OverTranslate.Views.Realtime;
using OverTranslate.Views.Shell;
using Xunit;

namespace OverTranslate.Tests;

public class WindowTitleTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void EveryWindowHasAnExplicitTitleInEveryLanguage()
    {
        // Start with the assembly so a window built entirely in C# cannot escape the check.
        var windows = typeof(App).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(Window)))
            .Select(t => t.FullName!).ToHashSet();
        var project = StringsParityTests.ProjectDirectory();
        var titleKeys = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(project, "Views"), "*.xaml", SearchOption.AllDirectories))
        {
            var root = XDocument.Load(file).Root!;
            var type = (string?)root.Attribute(X + "Class");
            if (type is null || !windows.Contains(type) || type == typeof(RealtimeBlockWindow).FullName) continue;
            var title = (string?)root.Attribute("Title");
            if (string.IsNullOrWhiteSpace(title)) continue;
            windows.Remove(type);
            // The hidden application host and the visible shell both carry the product name.
            if (type == typeof(MainWindow).FullName || type == typeof(ShellWindow).FullName)
            {
                Assert.Equal("OverTranslate", title);
                continue;
            }
            const string prefix = "{DynamicResource ";
            Assert.StartsWith(prefix, title);
            Assert.EndsWith("}", title);
            titleKeys.Add(title[prefix.Length..^1]);
        }

        windows.Remove(typeof(RealtimeBlockWindow).FullName!);
        windows.Remove(typeof(AnnotationTextEditor).FullName!);
        Assert.Empty(windows);

        foreach (var file in StringsParityTests.AllFiles)
        {
            var strings = XDocument.Load(Path.Combine(project, "Resources", file)).Root!.Elements()
                .Where(e => e.Attribute(X + "Key") != null)
                .ToDictionary(e => e.Attribute(X + "Key")!.Value, e => e.Value);
            var names = titleKeys.Select(key => strings[key]).ToList();
            names.Add("OverTranslate");
            names.Add(strings["S.Window.AnnotationTextEditor"]);
            names.Add(strings["S.Update.HistoryHeading"]);
            foreach (var number in new[] { 1, 2 })
            {
                var title = string.Format(strings["S.Window.RealtimeBlock"], number);
                Assert.Contains(string.Format(strings["S.Realtime.BlockNumber"], number), title);
                names.Add(title);
            }
            Assert.All(names, name => Assert.False(string.IsNullOrWhiteSpace(name) || name == "(null)", file));
            Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
    }

    [Fact]
    public void BlockTitleUsesTheVisibleNumberAndSurvivesRecreation() => OnSta(() =>
    {
        static RealtimeBlockWindow Block(int id) =>
            new(id, new System.Drawing.Rectangle(0, 0, 400, 120),
                _ => null, "JA", "ZH-HANT", RealtimeSubtitleColors.DefaultText,
                RealtimeSubtitleColors.DefaultScrim, RealtimeSubtitleColors.DefaultScrimOpacity);

        var first = Block(0);
        var second = Block(1);
        try
        {
            Assert.Equal("即時譯文 · 區塊 1", NativeTitle(first));
            Assert.Equal("即時譯文 · 區塊 2", NativeTitle(second));

            first.SetLines([new TranslatedBlock("source", "translation", new Rect(5, 5, 150, 20))]);
            first.SetTranslationHidden(true);
            Assert.Equal("即時譯文 · 區塊 1", NativeTitle(first));

            first.Close();
            first = Block(0);
            Assert.Equal("即時譯文 · 區塊 1", NativeTitle(first));
            Assert.Equal("即時譯文 · 區塊 2", NativeTitle(second));
        }
        finally
        {
            first.Close();
            second.Close();
        }
    });

    [Fact]
    public void CodeOnlyEditorTracksItsResource() => OnSta(() =>
    {
        var editor = new AnnotationTextEditor(_ => false);
        try
        {
            _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
            foreach (var file in StringsParityTests.AllFiles)
            {
                var strings = new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/OverTranslate;component/Resources/{file}")
                };
                editor.Resources.MergedDictionaries.Clear();
                editor.Resources.MergedDictionaries.Add(strings);
                Assert.Equal((string)strings["S.Window.AnnotationTextEditor"], NativeTitle(editor));
            }
        }
        finally { editor.Close(); }
    });

    [Fact]
    public void APlainWindowGetsATitleOnFirstLayoutWithoutALoadedHandler() => OnSta(() =>
    {
        var window = new Window { Visibility = Visibility.Hidden };
        try
        {
            window.SizeChanged += WindowTitleFallback.OnSizeChanged;
            Assert.Empty(NativeTitle(window));
            window.Measure(new Size(320, 160));
            window.Arrange(new Rect(0, 0, 320, 160));
            window.UpdateLayout();
            Assert.Equal("OverTranslate · Window", NativeTitle(window));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void FallbackOnlyFillsBlankTitlesAndKeepsResourceUpdates() => OnSta(() =>
    {
        var window = new Window { Title = "  " };
        try
        {
            WindowTitleFallback.Apply(window, [window]);
            Assert.Equal("OverTranslate · Window", NativeTitle(window));

            window.SetResourceReference(Window.TitleProperty, "Caption");
            WindowTitleFallback.Apply(window, [window]);
            Assert.Equal("OverTranslate · Window", NativeTitle(window));

            var second = new Window();
            try
            {
                second.SetResourceReference(Window.TitleProperty, "Caption");
                Assert.Empty(NativeTitle(second));
                WindowTitleFallback.Apply(second, [window, second]);
                Assert.Equal("OverTranslate · Window 2", NativeTitle(second));
            }
            finally { second.Close(); }

            window.Resources["Caption"] = "Panel";
            WindowTitleFallback.Apply(window, [window]);
            Assert.Equal("Panel", NativeTitle(window));
            window.Resources["Caption"] = "面板";
            Assert.Equal("面板", NativeTitle(window));
        }
        finally { window.Close(); }
    });

    // Read what a window picker sees. EnsureHandle creates the HWND without showing it.
    private static string NativeTitle(Window window)
    {
        Assert.NotEqual(IntPtr.Zero, new WindowInteropHelper(window).EnsureHandle());
        Assert.False(window.IsVisible);
        return WindowTitleFallback.NativeTitle(window);
    }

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
