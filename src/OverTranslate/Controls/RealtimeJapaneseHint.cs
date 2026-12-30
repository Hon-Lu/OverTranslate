using OverTranslate.Services;
using OverTranslate.Services.Ocr;

namespace OverTranslate.Controls;

/// <summary>One localized message for the two directions available to realtime regions.</summary>
internal readonly record struct RealtimeJapaneseHint(
    string Text, string Brush, string? AppliedClause = null, bool LinkSettings = false)
{
    // A format argument marks the position of the inline, including in right-to-left languages.
    internal const string InlineSlot = "\uFFFC";

    internal static RealtimeJapaneseHint? Create(JapaneseModelState horizontal, JapaneseModelState vertical, string? language)
    {
        var h = JapaneseModelHints.For(horizontal, language, realtime: true, showCaptureHint: false);
        var v = JapaneseModelHints.For(vertical, language, realtime: true, showCaptureHint: false);
        if (h == JapaneseModelHint.None && v == JapaneseModelHint.None) return null;

        var brush = IsWarning(h) || IsWarning(v) ? "AppWarning" : "AppTextSecondary";
        var across = LocalizationService.Get("S.Realtime.JapaneseHorizontal");
        var down = LocalizationService.Get("S.Realtime.JapaneseVertical");
        if (h == v || h == JapaneseModelHint.None || v == JapaneseModelHint.None)
        {
            var direction = h == v ? LocalizationService.Get("S.Realtime.JapaneseBoth")
                : h == JapaneseModelHint.None ? down : across;
            var hint = h == JapaneseModelHint.None ? v : h;
            var key = hint switch
            {
                JapaneseModelHint.Applied => "S.Realtime.JapaneseApplied",
                JapaneseModelHint.NotInstalled => "S.Realtime.JapaneseMissing",
                JapaneseModelHint.Downloading => "S.Realtime.JapaneseDownloading",
                JapaneseModelHint.Outdated => "S.Realtime.JapaneseOutdated",
                JapaneseModelHint.Disabled => "S.Realtime.JapaneseDisabled",
                JapaneseModelHint.Unavailable => "S.Realtime.JapaneseUnavailable",
                _ => throw new ArgumentOutOfRangeException(nameof(hint)),
            };
            return new(LocalizationService.Format(key, direction, InlineSlot),
                hint == JapaneseModelHint.Applied ? "MangaHintApplied" : brush,
                LinkSettings: hint is JapaneseModelHint.NotInstalled or JapaneseModelHint.Outdated);
        }

        if (h == JapaneseModelHint.Applied || v == JapaneseModelHint.Applied)
        {
            var acrossApplied = h == JapaneseModelHint.Applied;
            var applied = LocalizationService.Format("S.Realtime.JapaneseAppliedClause", acrossApplied ? across : down);
            return new(LocalizationService.Format("S.Realtime.JapanesePartial",
                InlineSlot, acrossApplied ? down : across, Reason(acrossApplied ? v : h)), brush, applied);
        }

        return new(LocalizationService.Format("S.Realtime.JapaneseMixed", Reason(h), Reason(v)), brush);
    }

    private static bool IsWarning(JapaneseModelHint hint) =>
        hint is JapaneseModelHint.Outdated or JapaneseModelHint.Unavailable;

    private static string Reason(JapaneseModelHint hint) => LocalizationService.Get(hint switch
    {
        JapaneseModelHint.NotInstalled => "S.Realtime.JapaneseReasonMissing",
        JapaneseModelHint.Downloading => "S.Realtime.JapaneseReasonDownloading",
        JapaneseModelHint.Outdated => "S.Realtime.JapaneseReasonOutdated",
        JapaneseModelHint.Disabled => "S.Realtime.JapaneseReasonDisabled",
        JapaneseModelHint.Unavailable => "S.Realtime.JapaneseReasonUnavailable",
        _ => throw new ArgumentOutOfRangeException(nameof(hint)),
    });
}
