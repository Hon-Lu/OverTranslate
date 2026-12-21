using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OverTranslate.Layout;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Views.Capture;
using OverTranslate.Views.Overlay;
using OverTranslate.Views.QuickLookup;
using OverTranslate.Views.Realtime;
using OverTranslate.Views.Settings;
using OverTranslate.Views.Shell;

namespace LayoutProbe;

internal sealed class UiScenarios(string output)
{
    private readonly List<object> _screens = [];
    private readonly List<string> _errors = [];
    private readonly List<string> _clipping = [];
    private readonly List<object> _placements = [];
    private string _code = "";
    private FlowDirection Direction => LocalizationService.DirectionFor(_code);

    public int CheckLanguages()
    {
        UiLayoutChecks.SelfTest();
        var settings = SettingsService.Instance.Current;
        _code = settings.UiLanguage = LocalizationService.ResolveSystemDefault();
        LocalizationService.Apply(settings.UiLanguage);
        var shell = Show(new ShellWindow());
        Capture("startup", shell);
        // Create without the selection/translation entry point and keep it pinned through language changes.
        var quick = Show((QuickLookupWindow)Activator.CreateInstance(typeof(QuickLookupWindow), nonPublic: true)!);
        quick.PinBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var update = Show(new UpdateWindow(null, new ReleaseNotesFeed(
            [new ReleaseEntry("2.15.2", DateTimeOffset.UnixEpoch,
                "<details><summary>English</summary>\n### Screenshot translation\n- Use Ctrl + Enter to translate.\n</details>", "")], 1, false)));
        var overlay = Show(new OverlayWindow(
            [new TranslatedBlock("Source", "تم جمع 120 من 350", new Rect(54, 64, 300, 50),
                BackgroundColor: Colors.White, TextColor: Colors.Black)], [], 100, 200, 800, 400, "EN", "AR", false));
        var toolbar = Show(new ToolbarWindow(200, 200, 800, 400, "AUTO", "ZH-TW"));
        var dock = Show(new RealtimeDockHandleWindow());
        var bubble = (Border)overlay.BubbleTextCanvas.Children[0];
        var original = Bounds(bubble);
        byte[]? firstOverlay = null;
        double dpi = VisualTreeHelper.GetDpi(shell).DpiScaleX;

        // Keep the same windows alive across switches. Creating everything from scratch
        // would miss stale bindings and pages reattached in the previous language.
        foreach (var option in LocalizationService.Options)
        {
            Switch(shell, option.Code);
            Check(update.FlowDirection == Direction, "update window direction");
            Check(overlay.FlowDirection == FlowDirection.LeftToRight && toolbar.FlowDirection == FlowDirection.LeftToRight &&
                  dock.FlowDirection == FlowDirection.LeftToRight, "screen-space window mirrored");
            Check(Bounds(bubble) == original && Find<TextBlock>(bubble).FlowDirection == FlowDirection.RightToLeft,
                $"overlay moved or lost its Arabic text direction ({Bounds(bubble)} vs {original})");
            var rendered = overlay.RenderOverlayForSelection(100, 200, 800, 180);
            if (rendered == null) throw new InvalidOperationException("Empty overlay");
            Save("overlay", rendered);
            var png = File.ReadAllBytes(Path.Combine(output, $"{_code}-overlay.png"));
            firstOverlay ??= png;
            Check(png.AsSpan().SequenceEqual(firstOverlay), "changing UI language changed the rendered overlay");
            Capture("update", update);

            foreach (var page in Enum.GetValues<ShellPage>())
            {
                shell.Navigate(page);
                Settle();
                Capture(page.ToString().ToLowerInvariant(), shell);
                if (page == ShellPage.Realtime)
                {
                    ObsSettings(shell);
                    Scroll("realtime", Find<ScrollViewer>(Find<RealtimePage>(shell)), shell);
                }
                if (page == ShellPage.Settings) Scroll("settings", Find<SettingsPage>(shell).CardsScroll, shell);
                if (page == ShellPage.Translation) LanguageList(shell.TranslationPage.TgtLangBox);
            }
            Panels(shell);
            QuickLookup(quick);
            var tray = Show(new TrayMenuWindow());
            Capture("tray", tray);
            tray.OpenWindowBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Console.WriteLine($"{_code} checked");
        }
        quick.Close();
        Switch(shell, LocalizationService.English);
        Capture("return", shell);

        File.WriteAllText(Path.Combine(output, "results.json"), JsonSerializer.Serialize(
            new { dpi, culture = System.Globalization.CultureInfo.CurrentCulture.Name, theme = settings.Theme,
                screens = _screens, placements = _placements, errors = _errors, clipping = _clipping }, new JsonSerializerOptions { WriteIndented = true }));
        foreach (string message in _errors.Concat(_clipping)) Console.Error.WriteLine(message);
        Console.WriteLine($"{_screens.Count} views, {_errors.Count} failures, {_clipping.Count} clipping findings. {output}");
        return _errors.Count + _clipping.Count == 0 ? 0 : 1;
    }

    private void Switch(ShellWindow shell, string code)
    {
        _code = code;
        shell.Navigate(ShellPage.Settings);
        Settle();
        Find<SettingsPage>(shell).UiLanguageBox.SelectedValue = code;
        Settle();
        Check(LocalizationService.Current == code && shell.FlowDirection == Direction, "language switch");
        var nav = Bounds(shell.SettingsNav);
        var window = Bounds(shell);
        Check(nav.Contains(Bounds(shell.NavIndicator)), "navigation indicator");
        Check((nav.Left + nav.Right > window.Left + window.Right) == (Direction == FlowDirection.RightToLeft),
            "navigation on the wrong side");
    }

    private void Scroll(string name, ScrollViewer scroll, ShellWindow shell)
    {
        double step = scroll.ViewportHeight * .9;
        if (step <= 0) throw new InvalidOperationException("Empty scroll viewport");
        var pages = (int)Math.Ceiling(scroll.ScrollableHeight / step);
        for (int i = 1; i <= pages; i++)
        {
            scroll.ScrollToVerticalOffset(i * step);
            Settle(70);
            Capture($"{name}-{i}", shell);
        }
        scroll.ScrollToTop();
        Settle(70);
    }

    private void LanguageList(ComboBox picker)
    {
        var target = (LangItem)picker.SelectedItem;
        var closed = Find<TextBlock>(picker).Text;
        Check(closed == (Direction == FlowDirection.RightToLeft ? target.ShortName : target.Display),
            $"selected language: {closed}");
        picker.IsDropDownOpen = true;
        Settle();
        var selected = picker.ItemContainerGenerator.ContainerFromIndex(picker.SelectedIndex);
        Check(selected != null && Find<TextBlock>(selected).Text == target.Display, "language list label");
        picker.IsDropDownOpen = false;
        Settle(100);
    }

    private void ObsSettings(ShellWindow shell)
    {
        var page = Find<RealtimePage>(shell);
        var panel = shell.ObsSettings;
        void Click(ButtonBase button)
        {
            if (button is CheckBox toggle)
                ((IToggleProvider)new CheckBoxAutomationPeer(toggle)).Toggle();
            else
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Settle(160);
        }

        Click(page.ObsSettingsButton);
        var body = Bounds(panel);
        var dialog = Bounds(panel.Dialog);
        var offset = (dialog.Left + dialog.Right - body.Left - body.Right) / 2;
        Check(body.Contains(dialog) && Math.Abs(offset) <= 2, $"OBS dialog offset {offset}px");
        Check(panel.Merge.IsChecked == false && panel.Compatibility.IsChecked == false &&
              panel.SourceExample.Text.EndsWith(LocalizationService.Format("S.Window.RealtimeBlock", 1)), "OBS default source");
        Capture("obs", shell, panel);

        Click(panel.Merge);
        Check(panel.SourceExample.Text.EndsWith(LocalizationService.Get("S.Window.RealtimeObs")) &&
              panel.Compatibility.IsChecked == false, "OBS merged source");
        Capture("obs-merged", shell, panel);
        Click(panel.Compatibility);
        var saved = SettingsService.Parse(File.ReadAllText(SettingsService.FilePath)).Realtime;
        Check(saved.ObsOverlayEnabled && saved.ObsWindowCaptureCompatibility, "OBS profile not saved");
        Click(panel.CloseButton);
        Check(!panel.IsVisible && page.ObsSummary.Text == LocalizationService.Get("S.Realtime.Obs.Both"), "OBS summary");
        Capture("obs-enabled", shell);

        var size = (shell.Width, shell.Height);
        (shell.Width, shell.Height) = (shell.MinWidth, shell.MinHeight);
        Click(page.ObsSettingsButton);
        Check(panel.Merge.IsChecked == true && panel.Compatibility.IsChecked == true, "OBS settings on reopen");
        Check(Bounds(panel).Contains(Bounds(panel.Dialog)), "OBS dialog exceeds small window");
        Capture("obs-small", shell, panel);
        panel.Body.ScrollToBottom();
        Settle(80);
        Check(Bounds(panel.Body).Contains(Bounds(panel.Compatibility)), "OBS compatibility out of reach");
        Click(panel.Merge);
        Click(panel.CloseButton);
        Check(page.ObsSummary.Text == LocalizationService.Get("S.Realtime.Obs.Enabled"), "OBS compatibility summary");
        Click(page.ObsSettingsButton);
        Click(panel.Compatibility);
        Click(panel.CloseButton);
        Check(page.ObsSummary.Text == LocalizationService.Get("S.Realtime.Obs.Summary"), "OBS default summary");
        (shell.Width, shell.Height) = size;
        Settle();
    }

    // Add new modal surfaces here once. The loop above supplies every registered locale.
    private void Panels(ShellWindow shell)
    {
        shell.About.Open();
        Settle();
        Capture("about", shell, shell.About);
        shell.About.Close();
        Settle();
        shell.OpenGlossary();
        Settle();
        Capture("glossary", shell, shell.Glossary);
        shell.Glossary.Close();
        Settle();
        shell.OpenQuickTranslateSettings();
        Settle();
        Capture("replacement", shell, shell.QuickTranslateSettings);
        shell.QuickTranslateSettings.Close();
        Settle();
        shell.OpenServiceSettings(TranslationProvider.OpenAI);
        Settle();
        Capture("service", shell, shell.ServiceSettings);
        var editor = shell.ServiceSettings.PromptEditor;
        editor.Open(new OpenAiModelProfile { Name = "Example", Model = "test-model", Template = "Translate {text} into Arabic." }, "");
        Settle();
        editor.TemplateBox.BringIntoView();
        Settle();
        Check(editor.TemplateBox.FlowDirection == FlowDirection.LeftToRight &&
              editor.TemplateLayer.FlowDirection == FlowDirection.LeftToRight, "English template direction");
        Capture("prompt", shell, editor);
        if (Direction == FlowDirection.RightToLeft)
        {
            editor.TemplateBox.Text = "اقرأ {context} ثم ترجم {text} إلى الإنجليزية.";
            Settle();
            Check(editor.TemplateBox.FlowDirection == Direction && editor.TemplateLayer.FlowDirection == Direction, "Arabic template direction");
            Capture("tokens", shell);
        }
        editor.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Settle();
        shell.ServiceSettings.Close();
        Settle();
    }

    private void QuickLookup(QuickLookupWindow quick)
    {
        var label = Find<TextBlock>(quick.TgtLangBox);
        var target = (LangItem)quick.TgtLangBox.SelectedItem;
        Check(label.Text == target.ShortName, $"lookup target '{label.Text}' expected '{target.ShortName}'");
        var work = SystemParameters.WorkArea;
        var dpi = VisualTreeHelper.GetDpi(quick);
        var point = new System.Drawing.Point((int)((work.Left + work.Width * .5) * dpi.DpiScaleX),
            (int)((work.Top + work.Height * .4) * dpi.DpiScaleY));
        quick.PositionAt(point);
        Settle();
        var anchor = new Point(point.X, point.Y);
        _placements.Add(new { language = _code, lookupInside = Bounds(quick).Contains(anchor), onClose = Bounds(quick.CloseBtn).Contains(anchor) });
        Check(Bounds(quick).Contains(anchor) && !Bounds(quick.CloseBtn).Contains(anchor), "lookup opens under close button");
        Capture("lookup", quick);
        if (Direction == FlowDirection.RightToLeft)
        {
            typeof(QuickLookupWindow).GetField("_suppressAuto", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(quick, true);
            foreach (var (lang, text, expected) in new[] { ("EN", "Go (now)!", FlowDirection.LeftToRight), ("AR", "اذهب (الآن)!", FlowDirection.RightToLeft) })
            {
                quick.SrcLangBox.SelectedValue = lang;
                quick.SourceTextBox.Text = text;
                Settle();
                Check(quick.SourceTextBox.FlowDirection == expected, $"lookup {lang} direction");
                Capture("input-" + lang, quick);
            }
        }
    }

    private void Check(bool ok, string message)
    {
        if (!ok) _errors.Add($"{_code}: {message}");
    }

    private void Capture(string name, FrameworkElement view, FrameworkElement? panel = null)
    {
        view.UpdateLayout();
        var subject = panel ?? view;
        Check(subject.IsVisible && subject.ActualWidth > 0 && subject.FlowDirection == Direction, $"{name} hidden or wrong direction");
        var root = view is Window window ? (FrameworkElement)window.Content : view;
        _clipping.AddRange(UiLayoutChecks.Inspect(root).Select(issue => $"{_code}-{name}: {issue}"));
        var width = (int)Math.Ceiling(view.ActualWidth + view.Margin.Left + view.Margin.Right);
        var height = (int)Math.Ceiling(view.ActualHeight + view.Margin.Top + view.Margin.Bottom);
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        if (view is Window)
            image.Render(view);
        else
        {
            var visual = new DrawingVisual();
            var rect = new Rect(0, 0, width, height);
            using (var context = visual.RenderOpen())
                context.DrawRectangle(new VisualBrush(view) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = rect }, null, rect);
            image.Render(visual);
        }
        Save(name, image);
        _screens.Add(new { language = _code, name, width, height, direction = view.FlowDirection.ToString() });
    }

    private void Save(string name, BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(Path.Combine(output, $"{_code}-{name}.png"));
        encoder.Save(stream);
    }

    private static Rect Bounds(FrameworkElement view) => new(view.PointToScreen(new Point()),
        view.PointToScreen(new Point(view.ActualWidth, view.ActualHeight)));

    private static T Find<T>(DependencyObject root) where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.TryDequeue(out var node))
        {
            if (node is T match) return match;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                queue.Enqueue(VisualTreeHelper.GetChild(node, i));
        }
        throw new InvalidOperationException($"Missing {typeof(T).Name}");
    }

    private static T Show<T>(T window) where T : Window
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Show();
        Settle();
        return window;
    }

    private static void Settle(int milliseconds = 270)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
