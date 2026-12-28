using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace OverTranslate.Services;

public static class ThemeService
{
    public const string Light = "Light";
    public const string Dark  = "Dark";
    public const string FollowSystem = "System";

    private static readonly Uri LightUri = new("Themes/LightTheme.xaml", UriKind.Relative);
    private static readonly Uri DarkUri  = new("Themes/DarkTheme.xaml",  UriKind.Relative);

    // The choice in Settings, even when it resolves to the same colours as a fixed theme.
    public static string Current => SettingsService.Instance.Current.Theme;

    /// <summary>
    /// Raised once the new dictionary is in place.
    /// </summary>
    /// <remarks>
    /// For the colours a DynamicResource cannot reach — the shell window's outer edge is drawn by
    /// the desktop compositor from a value handed over once, so nothing repaints it on its own.
    /// </remarks>
    public static event EventHandler? Changed;

    // Some panels build rows with actual brushes (including local overrides of AppAccent).
    // Limit those refreshes to their lifetime in the visual tree, just like a DynamicResource.
    internal static void RefreshWhileLoaded(FrameworkElement element, Action refresh)
    {
        void OnChanged(object? sender, EventArgs e) => refresh();
        element.Loaded += (_, _) =>
        {
            // Opening the local model picker can raise Loaded again without an intervening Unloaded.
            Changed -= OnChanged;
            Changed += OnChanged;
        };
        element.Unloaded += (_, _) => Changed -= OnChanged;
    }

    private static object? ReadAppsUseLightTheme()
    {
        // Windows lets apps and the taskbar use different colours.
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme");
    }

    internal static string Resolve(string? preference, Func<object?> readAppsUseLightTheme)
    {
        if (preference is Light or Dark) return preference;

        // If Windows has no readable app preference, use dark colours until the next
        // notification. The saved choice remains System.
        try
        {
            return readAppsUseLightTheme() is 1 ? Light : Dark;
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return Dark;
        }
    }

    public static void Apply(string theme) => ApplyColours(Resolve(theme, ReadAppsUseLightTheme));

    private static void ApplyColours(string theme)
    {
        var dicts = System.Windows.Application.Current.Resources.MergedDictionaries;
        var source = theme == Light ? LightUri : DarkUri;
        var old = dicts.FirstOrDefault(d =>
            d.Source?.OriginalString.EndsWith("Theme.xaml", StringComparison.OrdinalIgnoreCase) == true);
        if (old?.Source.OriginalString.EndsWith(source.OriginalString, StringComparison.OrdinalIgnoreCase) == true)
            return;

        var replacement = new ResourceDictionary { Source = source };
        if (old is null) dicts.Insert(0, replacement);
        else dicts[dicts.IndexOf(old)] = replacement;

        Changed?.Invoke(null, EventArgs.Empty);
    }

    // The hidden main window lives even when the shell is closed to the tray. Its hook runs on
    // the UI thread and goes away with the HWND. Windows can send several messages per change.
    internal static void WatchSystemTheme(HwndSource source, Func<object?>? readAppsUseLightTheme = null)
    {
        const int WM_SETTINGCHANGE = 0x001A, WM_THEMECHANGED = 0x031A;
        DispatcherOperation? pending = null;

        void Refresh()
        {
            pending = null;
            if (!source.IsDisposed && !source.Dispatcher.HasShutdownStarted && Current == FollowSystem)
                ApplyColours(Resolve(FollowSystem, readAppsUseLightTheme ?? ReadAppsUseLightTheme));
        }

        source.AddHook((IntPtr _, int message, IntPtr _, IntPtr _, ref bool handled) =>
        {
            if ((message is WM_SETTINGCHANGE or WM_THEMECHANGED) && pending is null &&
                !source.Dispatcher.HasShutdownStarted && Current == FollowSystem)
                pending = source.Dispatcher.InvokeAsync(Refresh);
            return IntPtr.Zero;
        });
        source.Disposed += (_, _) => pending?.Abort();

        // Cover a change between the initial application of the theme and creation of the HWND.
        Refresh();
    }
}
