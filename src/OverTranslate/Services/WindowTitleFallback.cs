using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace OverTranslate.Services;

/// <summary>
/// A last resort for window pickers. Each window should already have its own localized
/// title before it is shown. Never use translated text or the source window's title here.
/// </summary>
internal static class WindowTitleFallback
{
    // WPF can skip Loaded altogether when neither the window nor its content has
    // a local Loaded handler. The first layout also covers a plain, empty Window.
    public static void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.PreviousSize != default) return;
        Apply((Window)sender);
    }

    internal static void Apply(Window window, IEnumerable<Window>? windows = null)
    {
        if (!string.IsNullOrWhiteSpace(window.Title)) return;

        windows ??= System.Windows.Application.Current?.Windows.Cast<Window>() ?? [];
        var name = $"OverTranslate · {window.GetType().Name}";
        var taken = windows.Where(w => w != window && w.CheckAccess())
            .Select(NativeTitle).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var title = name;
        for (int n = 2; taken.Contains(title); n++)
            title = $"{name} {n}";

        // SetCurrentValue can mask subsequent DynamicResource updates. If a resource
        // is still missing, give only the HWND a caption until WPF supplies the real one.
        if (DependencyPropertyHelper.GetValueSource(window, Window.TitleProperty).IsExpression)
            SetWindowText(new WindowInteropHelper(window).Handle, title);
        else
            window.Title = title;
    }

    // A previous fallback may exist only on the HWND.
    internal static string NativeTitle(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return window.Title;
        var text = new StringBuilder(256);
        GetWindowText(hwnd, text, text.Capacity);
        return text.ToString();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowText(IntPtr hwnd, string title);
}
