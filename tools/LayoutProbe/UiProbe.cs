using System.Globalization;
using System.IO;
using System.Windows;
using OverTranslate.Services;

namespace LayoutProbe;

internal static class UiProbe
{
    public static int Run(string[] args)
    {
        if (args.Length > 3 || args.ElementAtOrDefault(1) is not (null or "light" or "dark")) return 2;
        string output = Path.GetFullPath(args.FirstOrDefault() ?? ".test-artifacts/ui");
        bool dark = args.ElementAtOrDefault(1) == "dark";

        DirectoryInfo? profile = null;
        try
        {
            if (!ProbeDesktop.IsWorker()) return ProbeDesktop.Launch();
            profile = AppDataPaths.CreateTemporaryProfile();
            if (args.Length == 3)
                CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(args[2]);
            NLog.LogManager.Configuration = new NLog.Config.LoggingConfiguration();
            if (SettingsService.FilePath != Path.Combine(profile.FullName, "appsettings.json"))
                throw new InvalidOperationException("Settings not isolated");
            File.WriteAllText(SettingsService.FilePath, "{}"); // Also bypass migration of any adjacent legacy file.
            Directory.CreateDirectory(output);
            Program.CreateApplication(dark);
            SettingsService.Instance.Current.Theme = dark ? ThemeService.Dark : ThemeService.Light;
            return new UiScenarios(output).CheckLanguages();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            if (profile != null)
            {
                try { Application.Current?.Shutdown(); }
                finally { profile.Delete(recursive: true); }
            }
        }
    }
}
