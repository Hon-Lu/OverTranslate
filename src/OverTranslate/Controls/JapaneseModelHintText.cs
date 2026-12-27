using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;

namespace OverTranslate.Controls;

/// <summary>One direction in capture, both in realtime. Neither surface needs the model's
/// product name or a clickable link over the user's selection.</summary>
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
        if (_realtime)
        {
            AddHint(vertical: false);
            AddHint(vertical: true);
        }
        else AddHint(_vertical);
        Visibility = Inlines.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AddHint(bool vertical)
    {
        var hint = JapaneseModelHints.For(JapaneseModels.State(vertical), _sourceLanguage, _realtime,
            SettingsService.Instance.Current.Capture.ShowModelHint);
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
        if (Inlines.Count != 0) Inlines.Add(new LineBreak());
        Inlines.Add(run);
    }
}
