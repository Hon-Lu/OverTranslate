using OverTranslate.Models;

namespace OverTranslate.Services.Ocr;

internal enum JapaneseModelState
{
    Hidden, NotDownloaded, Outdated, Downloading, Failed, Ready, Disabled, Unusable,
}

internal enum JapaneseModelHint
{
    None, ChooseJapanese, Applied, NotInstalled, Outdated, Downloading, Disabled, Unavailable,
}

internal static class JapaneseModelHints
{
    // The capture toolbar knows the direction. The realtime page only knows the language,
    // so it shows one status per direction. Its language picker does not offer Auto.
    internal static JapaneseModelHint For(JapaneseModelState state, string? language,
        bool realtime, bool showCaptureHint)
    {
        var japanese = string.Equals(language, "JA", StringComparison.OrdinalIgnoreCase);
        if (!realtime && !showCaptureHint) return JapaneseModelHint.None;
        if (!japanese && (realtime || !LanguageData.IsAutomaticSource(language)))
            return JapaneseModelHint.None;

        return state switch
        {
            JapaneseModelState.Ready => japanese ? JapaneseModelHint.Applied : JapaneseModelHint.ChooseJapanese,
            JapaneseModelState.NotDownloaded or JapaneseModelState.Failed => JapaneseModelHint.NotInstalled,
            JapaneseModelState.Outdated => JapaneseModelHint.Outdated,
            JapaneseModelState.Downloading => JapaneseModelHint.Downloading,
            JapaneseModelState.Disabled when japanese => JapaneseModelHint.Disabled,
            JapaneseModelState.Unusable => JapaneseModelHint.Unavailable,
            _ => JapaneseModelHint.None,
        };
    }
}
