using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;

namespace OverTranslate.Controls;

/// <summary>One passive hint over the capture selection, a combined hint on the realtime page.</summary>
public sealed class JapaneseModelHintText : TextBlock
{
    private bool _vertical;
    private bool _realtime;
    private string? _sourceLanguage;

    public JapaneseModelHintText()
    {
        FontSize = 11;
        Visibility = Visibility.Collapsed;
        IsHitTestVisible = false;
        SetResourceReference(FontFamilyProperty, "AppFont");
        Loaded += (_, _) =>
        {
            JapaneseModels.Changed += OnChanged;
            LocalizationService.LanguageChanged += OnChanged;
            Render();
        };
        Unloaded += (_, _) =>
        {
            JapaneseModels.Changed -= OnChanged;
            LocalizationService.LanguageChanged -= OnChanged;
        };
    }

    internal event EventHandler? SettingsRequested;

    public void Show(bool vertical, string? sourceLanguage)
    {
        _vertical = vertical;
        _realtime = false;
        _sourceLanguage = sourceLanguage;
        Render();
    }

    public void ShowRealtime(string? sourceLanguage)
    {
        _realtime = true;
        _sourceLanguage = sourceLanguage;
        Render();
    }

    private void OnChanged(object? sender, EventArgs e) => Render();

    private void Render()
    {
        Inlines.Clear();
        IsHitTestVisible = false;
        if (_realtime)
        {
            var hint = RealtimeJapaneseHint.Create(JapaneseModels.State(vertical: false),
                JapaneseModels.State(vertical: true), _sourceLanguage);
            if (hint is { } message) AddRealtimeHint(message);
        }
        else AddCaptureHint(_vertical);
        Visibility = Inlines.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AddRealtimeHint(RealtimeJapaneseHint hint)
    {
        var sentence = new Span();
        sentence.SetResourceReference(ForegroundProperty, hint.Brush);
        var parts = hint.Text.Split(RealtimeJapaneseHint.InlineSlot, 2);
        sentence.Inlines.Add(new Run("✦ " + parts[0]));
        if (parts.Length == 2)
        {
            if (hint.LinkSettings)
            {
                var settings = new Hyperlink(new Run(LocalizationService.Get("S.Shell.Settings")));
                settings.SetResourceReference(ForegroundProperty, "AppAccent");
                settings.Click += (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty);
                sentence.Inlines.Add(settings);
                IsHitTestVisible = true;
            }
            else
            {
                var applied = new Run(hint.AppliedClause);
                applied.SetResourceReference(ForegroundProperty, "MangaHintApplied");
                sentence.Inlines.Add(applied);
            }
            sentence.Inlines.Add(new Run(parts[1]));
        }
        Inlines.Add(sentence);
    }

    private void AddCaptureHint(bool vertical)
    {
        var hint = JapaneseModelHints.For(JapaneseModels.State(vertical), _sourceLanguage, realtime: false,
            showCaptureHint: SettingsService.Instance.Current.Capture.ShowModelHint);
        if (hint == JapaneseModelHint.None) return;

        var model = LocalizationService.Get(vertical ? "S.Ocr.JapaneseVertical" : "S.Ocr.JapaneseHorizontal");
        var (key, brush) = hint switch
        {
            JapaneseModelHint.Applied => ("S.Ocr.JapaneseHintApplied", "MangaHintApplied"),
            JapaneseModelHint.ChooseJapanese => ("S.Ocr.JapaneseHintChooseJapanese", "AppTextSecondary"),
            JapaneseModelHint.NotInstalled => ("S.Ocr.JapaneseHintNotInstalled", "AppTextSecondary"),
            JapaneseModelHint.Downloading => ("S.Ocr.JapaneseHintDownloading", "AppTextSecondary"),
            JapaneseModelHint.Disabled => ("S.Ocr.JapaneseHintDisabled", "AppTextSecondary"),
            JapaneseModelHint.Outdated => ("S.Ocr.JapaneseHintOutdated", "AppWarning"),
            JapaneseModelHint.Unavailable => ("S.Ocr.JapaneseHintUnavailable", "AppWarning"),
            _ => throw new ArgumentOutOfRangeException(nameof(hint)),
        };
        var run = new Run("✦ " + LocalizationService.Format(key, model));
        run.SetResourceReference(ForegroundProperty, brush);
        Inlines.Add(run);
    }
}
