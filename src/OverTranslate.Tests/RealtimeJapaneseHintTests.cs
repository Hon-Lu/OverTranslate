using OverTranslate.Controls;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using Xunit;
using static OverTranslate.Services.Ocr.JapaneseModelState;

namespace OverTranslate.Tests;

public class RealtimeJapaneseHintTests
{
    [Fact]
    public void MatchingDirectionsShareOneMessageIncludingFailedDownloads()
    {
        var both = LocalizationService.Get("S.Realtime.JapaneseBoth");
        var applied = Message(Ready, Ready);
        Assert.Equal(LocalizationService.Format("S.Realtime.JapaneseApplied", both), applied.Text);
        Assert.Equal("MangaHintApplied", applied.Brush);
        Assert.False(applied.LinkSettings);

        var missing = Message(NotDownloaded, Failed);
        Assert.Equal(Message(NotDownloaded, NotDownloaded), missing);
        Assert.Equal(LocalizationService.Format("S.Realtime.JapaneseMissing", both, RealtimeJapaneseHint.InlineSlot), missing.Text);
        Assert.True(missing.LinkSettings);
        Assert.True(Message(Outdated, Outdated).LinkSettings);
        Assert.False(Message(Disabled, Disabled).LinkSettings);
        Assert.NotEqual(missing, Message(Disabled, Disabled));
        Assert.Equal("AppWarning", Message(Unusable, Unusable).Brush);
    }

    [Fact]
    public void MixedDirectionsKeepTheirOwnStatusAndOnlyTheAppliedClauseIsEmphasized()
    {
        var horizontal = LocalizationService.Get("S.Realtime.JapaneseHorizontal");
        var vertical = LocalizationService.Get("S.Realtime.JapaneseVertical");
        var h = Message(Ready, Disabled);
        Assert.Equal(LocalizationService.Format("S.Realtime.JapaneseAppliedClause", horizontal), h.AppliedClause);
        Assert.Equal(LocalizationService.Format("S.Realtime.JapanesePartial", RealtimeJapaneseHint.InlineSlot,
            vertical, LocalizationService.Get("S.Realtime.JapaneseReasonDisabled")), h.Text);

        var v = Message(Unusable, Ready);
        Assert.Equal(LocalizationService.Format("S.Realtime.JapaneseAppliedClause", vertical), v.AppliedClause);
        Assert.Equal("AppWarning", v.Brush);
        Assert.Equal(LocalizationService.Format("S.Realtime.JapaneseMixed",
            LocalizationService.Get("S.Realtime.JapaneseReasonDownloading"),
            LocalizationService.Get("S.Realtime.JapaneseReasonOutdated")), Message(Downloading, Outdated).Text);
    }

    [Fact]
    public void OnlyVisibleJapaneseDirectionsContribute()
    {
        Assert.Null(RealtimeJapaneseHint.Create(Hidden, Hidden, "JA"));
        Assert.Equal(LocalizationService.Format("S.Realtime.JapaneseApplied",
            LocalizationService.Get("S.Realtime.JapaneseVertical")), Message(Hidden, Ready).Text);
        Assert.NotEqual(Message(Ready, Hidden), Message(Hidden, Ready));

        foreach (var h in Enum.GetValues<JapaneseModelState>())
        foreach (var v in Enum.GetValues<JapaneseModelState>())
        {
            foreach (var language in new[] { "AUTO", "EN", null })
                Assert.Null(RealtimeJapaneseHint.Create(h, v, language));

            if (h == Hidden && v == Hidden) continue;
            var message = Message(h, v);
            Assert.DoesNotContain("S.Realtime.", message.Text);
            Assert.DoesNotContain('\n', message.Text);
            Assert.Equal(message.LinkSettings || message.AppliedClause != null ? 2 : 1,
                message.Text.Split(RealtimeJapaneseHint.InlineSlot).Length);
            Assert.Equal((h == Ready && v is not (Ready or Hidden)) || (v == Ready && h is not (Ready or Hidden)),
                message.AppliedClause != null);
        }
    }

    private static RealtimeJapaneseHint Message(JapaneseModelState h, JapaneseModelState v) =>
        Assert.IsType<RealtimeJapaneseHint>(RealtimeJapaneseHint.Create(h, v, "ja"));
}
