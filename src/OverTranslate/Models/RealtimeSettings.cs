using System.Text.Json.Serialization;

namespace OverTranslate.Models;

/// <summary>Where a realtime session reads its pixels from, as the user chose on the page.</summary>
/// <remarks>
/// Asked rather than inferred. <c>SourceWindowResolver</c> used to work this out from where the
/// blocks landed, which is invisible to the user and gives them nothing to correct when it lands
/// somewhere they did not mean — and the two answers are not interchangeable: one reads a window and
/// keeps working when something covers it, the other reads the screen and needs this application's
/// own overlays excluded from capture to be safe at all.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RealtimeCaptureMode
{
    /// <summary>The whole screen, as composited. Needs the overlays excluded — see #94.</summary>
    Screen,

    /// <summary>One window the user named, read directly. Isolated by construction.</summary>
    Window,
}

/// <summary>How the border around a realtime subtitle band picks its colour — 顯示外觀 → 邊框.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RealtimeBorderColorMode
{
    /// <summary>Each translated group gets its own colour, chosen from its source text.</summary>
    Random,

    /// <summary>Every band uses <see cref="RealtimeSettings.BorderColor"/>.</summary>
    Fixed,
}

/// <summary>How the translation's type size is chosen — 顯示外觀 → 文字大小.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RealtimeFontSizeMode
{
    /// <summary>Sized from the source line, and made smaller when a sentence will not fit.</summary>
    Auto,

    /// <summary>
    /// Every horizontal line at <see cref="RealtimeSettings.FixedFontSize"/>, wrapping rather than
    /// shrinking when a sentence will not fit. Vertical writing stays on <see cref="Auto"/>.
    /// </summary>
    Fixed,
}

/// <summary>
/// Everything 即時翻譯 keeps between sittings, under one key.
/// </summary>
/// <remarks>
/// The group that introduced grouped settings, and the shape every later one should copy. The
/// keys left in <see cref="AppSettings"/> are flat because they shipped that way: the file is read
/// by matching a JSON property to a property name, so moving an existing key under a group renames
/// it, and the user who updates silently gets the default back.
///
/// Several of these moved anyway, on the owner's call and knowing the cost: everything 即時翻譯's own
/// page shows is set again in one visit to that page, so the reset is a minute of someone's time
/// against a settings file that stays legible for the life of the product. What did not move is
/// everything set from somewhere else — the shortcuts, which 設定 owns as one set — because there the
/// same reset would be a user hunting through a page they did not touch. That is why the shortcuts
/// stay flat despite having 即時翻譯 in their names: 設定 owns every shortcut on one page and treats
/// them as one set.
/// </remarks>
public class RealtimeSettings
{
    /// <summary>
    /// The language 即時翻譯 reads from.
    /// </summary>
    /// <remarks>
    /// English rather than <see cref="LanguageData.DefaultOcrSourceLanguage"/>, which is 自動: the
    /// realtime picker does not offer that mode, because recognition there gets one look at a frame
    /// and no retry.
    ///
    /// This was deliberately blank once, on the reasoning that a guessed source language is worse
    /// than a question — a blank field asks, a default answers badly. It was changed because the
    /// question had to be asked from somewhere, and the shortcut that opens block framing has no
    /// page to ask from; the alternative was a notification refusing to start, which is friction on
    /// every first use to protect against a setting one trip to the page fixes.
    ///
    /// The cost is real and worth writing down: someone whose content is not English, who never
    /// opens the realtime page and starts from the shortcut, gets English recognition over it and
    /// nothing says why. See <see cref="LanguageData.GetValidRealtimeSourceCode"/>, which is where a
    /// blank from before this default is resolved.
    /// </remarks>
    public string SourceLanguage { get; set; } = LanguageData.DefaultRealtimeSourceLanguage;

    /// <summary>
    /// The language 即時翻譯 writes. Kept apart from the screenshot side's own pair, deliberately:
    /// watching a game and translating a document are different jobs, and the pair that suits one is
    /// not the pair that suits the other.
    /// </summary>
    public string TargetLanguage { get; set; } = LanguageData.DefaultTargetLanguage;

    /// <inheritdoc cref="TargetLanguage"/>
    public TranslationProvider Provider { get; set; } = TranslationProvider.Microsoft;

    /// <summary>
    /// Subtitle colours, "#RRGGBB". Kept between sittings, unlike the framing: which screen and how
    /// many blocks belong to one sitting, but a reader who needs yellow on dark blue needs it every
    /// time.
    /// </summary>
    public string TextColor { get; set; } = Services.Realtime.RealtimeSubtitleColors.DefaultText;

    /// <inheritdoc cref="TextColor"/>
    public string ScrimColor { get; set; } = Services.Realtime.RealtimeSubtitleColors.DefaultScrim;

    /// <summary>
    /// How opaque the band behind the subtitle is drawn, 0–100 — see
    /// <see cref="Services.Realtime.RealtimeSubtitleColors.MinScrimOpacity"/>.
    /// </summary>
    /// <remarks>
    /// Its own key rather than an alpha channel on <see cref="ScrimColor"/>, which could have carried
    /// one as <c>#AARRGGBB</c>. Two reasons, and the second is the one that decided it: the colour is
    /// picked in a picker that has no alpha to give back, so the two values do not arrive
    /// together; and a reader who wants the band lighter over one game and heavier over the next is
    /// changing this and not their colour, which a combined key would make them redo.
    /// </remarks>
    public int ScrimOpacity { get; set; } =
        Services.Realtime.RealtimeSubtitleColors.DefaultScrimOpacity;

    /// <summary>
    /// Whether a solid border is drawn around the band. Off by default; its thickness is not a
    /// setting.
    /// </summary>
    public bool BorderEnabled { get; set; } = false;

    /// <summary>Random until the user asks for one colour — see <see cref="RealtimeBorderColorMode"/>.</summary>
    public RealtimeBorderColorMode BorderColorMode { get; set; } = RealtimeBorderColorMode.Random;

    /// <summary>The colour used in <see cref="RealtimeBorderColorMode.Fixed"/>, "#RRGGBB".</summary>
    public string BorderColor { get; set; } = Services.Realtime.RealtimeSubtitleColors.DefaultBorder;

    /// <summary>
    /// 自動 unless the user asks for one size — see <see cref="RealtimeFontSizeMode"/>.
    /// </summary>
    /// <remarks>
    /// 自動 by default because it is what every build before this one drew, and a settings file
    /// carried across must not arrive at a different-looking overlay. What 固定 is for is the
    /// complaint 自動 earns over dialogue: a long sentence is shrunk to fit its band and a short one
    /// is not, so consecutive lines of the same speaker come out at different sizes.
    /// </remarks>
    public RealtimeFontSizeMode FontSizeMode { get; set; } = RealtimeFontSizeMode.Auto;

    /// <summary>Smallest and largest <see cref="FixedFontSize"/> — the page's slider obeys this pair.</summary>
    /// <remarks>
    /// In WPF's device-independent units, the same as a FontSize, so it grows with Windows' display
    /// scaling like the rest of the overlay. The range is set by what is being read: a small game
    /// interface is written at about 12–14, and a visual novel's dialogue or a video's subtitles on a
    /// 1080p screen at about 28–40.
    /// </remarks>
    public const int MinFixedFontSize = 10;

    /// <inheritdoc cref="MinFixedFontSize"/>
    public const int MaxFixedFontSize = 48;

    /// <summary>The size used in <see cref="RealtimeFontSizeMode.Fixed"/>, 10–48.</summary>
    /// <remarks>
    /// Clamped as it is read, so a hand-edited file cannot hand the overlay a size the slider could
    /// never have set.
    /// </remarks>
    public int FixedFontSize
    {
        get => _fixedFontSize;
        set => _fixedFontSize = Math.Clamp(value, MinFixedFontSize, MaxFixedFontSize);
    }

    private int _fixedFontSize = 24;

    /// <summary>Let OBS capture the translated blocks on older Windows. Independent of the input source.</summary>
    public bool ObsWindowCaptureCompatibility { get; set; }

    /// <summary>Opt in to a single monitor-sized translation layer for OBS window capture.</summary>
    public bool ObsOverlayEnabled { get; set; }

    /// <summary>Which of the two capture sources the user last chose. Step 1 on the page.</summary>
    public RealtimeCaptureMode CaptureMode { get; set; } = RealtimeCaptureMode.Screen;

    /// <summary>
    /// The monitor last used in <see cref="RealtimeCaptureMode.Screen"/>, by device name.
    /// </summary>
    /// <remarks>
    /// A device name rather than an index, because indices move: unplugging one monitor renumbers
    /// the rest, and a stored 2 would then mean a different screen rather than a missing one. Empty
    /// until the user picks one, which is not the same as a stored name that no longer resolves —
    /// the first falls back to the monitor the window is on, the second to the primary.
    /// </remarks>
    public string CaptureScreenDeviceName { get; set; } = "";

    /// <summary>
    /// The application whose window was last captured, by process name.
    /// </summary>
    /// <remarks>
    /// A window handle cannot be stored — it dies with the window — so what is kept is the pair a
    /// human would use to recognise it again: which application, and what the window called itself.
    /// See <c>CaptureWindowList.FindStored</c> for how loosely that is matched, and why.
    /// </remarks>
    public string CaptureWindowProcess { get; set; } = "";

    /// <inheritdoc cref="CaptureWindowProcess"/>
    public string CaptureWindowTitle { get; set; } = "";

    /// <summary>Most blocks a session may frame at once.</summary>
    /// <remarks>
    /// Fixed rather than a setting (#338). It was a stepper on the page, defaulting to 1, and all it
    /// ever did was refuse a second drag: how many blocks a sitting uses is decided while framing,
    /// where they are drawn and removed. A setting that only stood in the way of that is gone; an old
    /// file's BlockCount is simply not read.
    /// </remarks>
    public const int MaxBlockCount = 3;

    /// <summary>
    /// The mode a newly drawn block is set to, by id, and which way its text runs: whatever the user
    /// last chose on a block, restored for the next one and for the next sitting.
    /// </summary>
    /// <remarks>
    /// <para>The pair the edit layer sets. They are stored the way <see cref="CompareDisplay"/> is —
    /// the last choice wins, written on the press rather than at the end of a session — and they are
    /// worth keeping because the framing itself is not kept: every sitting begins by drawing the
    /// blocks again, and without this every
    /// one of them begins on the same two answers however many times the user has corrected
    /// them.</para>
    ///
    /// <para>標準 for the mode: the block works out, group by group, which way its text reads — see
    /// <see cref="Services.Realtime.RealtimeAutoLayout"/> — and the other modes are there for the
    /// screen it gets wrong. An id that names no mode any more, a custom mode deleted since, is read
    /// as 標準 — see <see cref="NewBlockProfileOrStandard"/>. 橫排 for the direction, because all but
    /// a handful of blocks are, and a vertical block left on it reads as a stack of one-character
    /// lines, which is visibly wrong rather than quietly wrong. The direction is not part of a mode:
    /// either can be read with any mode.</para>
    ///
    /// <para>Written under a name of its own, not the <c>BlockMode</c> every file up to 2.12.0 holds.
    /// That key was 字幕 in nearly all of them only because 字幕 was the default and the one
    /// alternative, so reading it would leave everyone who never touched the tray on a mode they did
    /// not choose. An old file's answer is not read; what is chosen from here on is kept.</para>
    ///
    /// <para>Deliberately not on the settings page, like <see cref="CompareDisplay"/>: this is a
    /// state the edit layer sets by being used, not a preference anyone would go looking for.</para>
    /// </remarks>
    public string NewBlockProfile { get; set; } = RealtimePresets.StandardId;

    /// <inheritdoc cref="NewBlockProfile"/>
    public Services.Realtime.RealtimeTextOrientation TextOrientation { get; set; } =
        Services.Realtime.RealtimeTextOrientation.Horizontal;

    /// <summary>The most custom modes the list keeps.</summary>
    public const int MaxCustomProfiles = 10;

    /// <summary>The most framings the list keeps — a few per screen and window the user has framed.</summary>
    /// <remarks>
    /// One target may hold several: a game's subtitle strip and its dialogue box are two framings of
    /// one screen, and a reader who switches between them should not have to draw either again. The
    /// cap is over the whole list rather than per target, because it is the page's list that has to
    /// stay readable. Reaching it does not take an entry away: 儲存框選 refuses the new one and says
    /// why, so a named or selected preset is never dropped to make room.
    /// </remarks>
    public const int MaxFramingPresets = 20;

    /// <summary>
    /// The framings kept for next time, newest first — see <see cref="RealtimeFramingPreset"/>.
    /// </summary>
    /// <remarks>
    /// Several per target, one of them selected — the one a session on that target opens on. Read in
    /// one piece, then one entry at a time if the piece will not read, as <see cref="Profiles"/> is;
    /// then tidied by <see cref="CleanFramingPresets"/>. Changed through
    /// <c>SettingsService.UpdateRealtimeFramingPresets</c>.
    /// </remarks>
    public List<RealtimeFramingPreset> FramingPresets { get; set; } = [];

    /// <summary>
    /// The targets the user chose 不套用 for in the framing bar's list — each a
    /// <see cref="RealtimeFramingPreset.TargetKey"/> — which open empty whatever is kept for them.
    /// </summary>
    /// <remarks>
    /// Beside the presets rather than written as all of a target's presets unselected, so the one
    /// that was selected keeps its mark; a deleted selection reads as 不套用 too. Ended for a target by picking or saving one of its
    /// presets; a key whose presets have all been deleted does no harm, as there is nothing to apply.
    /// Most recent first, and no more than <see cref="MaxFramingSkipped"/>.
    /// </remarks>
    public List<string> FramingSkippedTargets { get; set; } = [];

    /// <summary>The most targets <see cref="FramingSkippedTargets"/> remembers.</summary>
    public const int MaxFramingSkipped = 50;

    /// <summary>
    /// <see cref="FramingSkippedTargets"/> as the file can hold them: no blank or repeated key, the
    /// most recent <see cref="MaxFramingSkipped"/>.
    /// </summary>
    public static List<string> CleanFramingSkipped(IEnumerable<string?>? keys) =>
        [.. (keys ?? []).Where(key => !string.IsNullOrWhiteSpace(key)).Select(key => key!)
            .Distinct(StringComparer.Ordinal).Take(MaxFramingSkipped)];

    /// <summary>
    /// The user's own modes, in the order they were made. The presets are not here: they are built
    /// in — see <see cref="RealtimePresets"/>.
    /// </summary>
    /// <remarks>
    /// Read in one piece, then one entry at a time if the piece will not read, so one damaged entry
    /// costs only itself; then tidied by <see cref="CleanProfiles"/>. Changed through
    /// <c>SettingsService.UpdateRealtimeProfiles</c>, which tells a running session.
    /// </remarks>
    public List<RealtimeProfile> Profiles { get; set; } = [];

    /// <summary><see cref="NewBlockProfile"/> if it still names a mode, otherwise 標準.</summary>
    public string NewBlockProfileOrStandard() => KnownProfileId(NewBlockProfile);

    /// <summary>The id itself if it names a preset or one of <see cref="Profiles"/>, otherwise 標準's.</summary>
    public string KnownProfileId(string? id) =>
        RealtimePresets.IsPreset(id) || Profiles.Any(profile => profile.Id == id) ? id! : RealtimePresets.StandardId;

    /// <summary>The mode a block on this id reads with — 標準 for one that names no mode.</summary>
    public Services.Realtime.ResolvedProfile ResolveProfile(string? id) =>
        Services.Realtime.ResolvedProfile.Resolve(id, Profiles);

    /// <summary>
    /// Replaces the custom modes with <paramref name="profiles"/>: copies of them, so the caller may
    /// go on editing what it passed, tidied as a file's list is (see <see cref="CleanProfiles"/>).
    /// </summary>
    /// <remarks>
    /// A mode deleted while it was the one new blocks start on takes that with it: they start on
    /// 標準, and the file says so rather than naming a mode that is gone.
    /// </remarks>
    /// <returns>Whether anything changed.</returns>
    internal bool SetProfiles(IEnumerable<RealtimeProfile> profiles)
    {
        var stored = CleanProfiles(profiles.Select(profile => profile?.Clone()));
        var newBlock = RealtimePresets.IsPreset(NewBlockProfile) || stored.Any(profile => profile.Id == NewBlockProfile)
            ? NewBlockProfile
            : RealtimePresets.StandardId;

        if (newBlock == NewBlockProfile &&
            System.Text.Json.JsonSerializer.Serialize(stored) == System.Text.Json.JsonSerializer.Serialize(Profiles))
            return false;

        Profiles = stored;
        NewBlockProfile = newBlock;
        return true;
    }

    /// <summary>
    /// The custom modes as the list can hold them: none missing an id or claiming a preset's, no id
    /// twice (the first kept), every entry with a name and a preset to follow, and no more than
    /// <see cref="MaxCustomProfiles"/>.
    /// </summary>
    /// <remarks>
    /// Values are not touched: one out of range or unknown is held to its range, or follows the
    /// preset, as the mode is resolved — see <see cref="RealtimeProfile.Filled"/> — and the file
    /// keeps what was written, so a later version with a wider range reads it as meant.
    /// </remarks>
    public static List<RealtimeProfile> CleanProfiles(IEnumerable<RealtimeProfile?>? profiles)
    {
        var clean = new List<RealtimeProfile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in profiles ?? [])
        {
            if (profile is null || string.IsNullOrWhiteSpace(profile.Id) ||
                RealtimePresets.IsPreset(profile.Id) || !seen.Add(profile.Id)) continue;
            profile.Name ??= "";
            if (!RealtimePresets.IsPreset(profile.BasedOn)) profile.BasedOn = RealtimePresets.StandardId;
            clean.Add(profile);
            if (clean.Count == MaxCustomProfiles) break;
        }
        return clean;
    }

    /// <summary>
    /// Replaces the kept framings with <paramref name="presets"/>: copies of them, so the caller may
    /// go on editing what it passed, tidied as a file's list is (see <see cref="CleanFramingPresets"/>).
    /// </summary>
    /// <returns>Whether anything changed.</returns>
    /// <param name="skipped">The targets chosen 不套用 for, or null to leave them as they are.</param>
    internal bool SetFramingPresets(IEnumerable<RealtimeFramingPreset> presets, IEnumerable<string>? skipped = null)
    {
        var stored = CleanFramingPresets(presets.Select(preset => preset?.Clone()));
        var keys = skipped is null ? FramingSkippedTargets : CleanFramingSkipped(skipped);

        if (System.Text.Json.JsonSerializer.Serialize(stored) ==
            System.Text.Json.JsonSerializer.Serialize(FramingPresets) &&
            keys.SequenceEqual(FramingSkippedTargets ?? []))
            return false;

        FramingPresets = stored;
        FramingSkippedTargets = keys;
        return true;
    }

    /// <summary>
    /// The framings as the list can hold them — newest first, several per target, each with at least
    /// one block, no more than <see cref="MaxBlockCount"/> and a number of its own, and at most one of
    /// a target's selected — see <see cref="RealtimeFramingPreset.Clean"/>.
    /// </summary>
    public static List<RealtimeFramingPreset> CleanFramingPresets(IEnumerable<RealtimeFramingPreset?>? presets) =>
        RealtimeFramingPreset.Clean(presets, MaxBlockCount, MaxFramingPresets);

    /// <summary>
    /// Whether 對照顯示 is on: the source is left showing and each translation is drawn in a copy of
    /// its block beside it, instead of over it.
    /// </summary>
    /// <remarks>
    /// Off by default, because covering the source is what this feature is for — the reader who wants
    /// to compare the two is the one who goes looking for the switch. Kept between sittings, and
    /// written on the press, from the floating bar that owns the button, because it is a way of
    /// watching rather than a fact about
    /// one picture. Deliberately not on the page — it is switched while looking at the screen, often
    /// mid-session, and the bar is the one control on screen then.
    ///
    /// Where each copy sits is not kept here: that belongs to the blocks, which are not kept either.
    /// See <see cref="Services.Realtime.RealtimeBlockPlacement.CompareOffset"/>.
    /// </remarks>
    public bool CompareDisplay { get; set; } = false;

    /// <summary>
    /// Whether the floating bar's running capsule is docked to the right edge of its screen (#459).
    /// Kept between sittings like <see cref="CompareDisplay"/> and for the same reason: someone who
    /// docks it away over a game wants it docked the next time too, and it is written on the press
    /// from the bar that owns the button.
    /// </summary>
    /// <remarks>
    /// Replaces the collapsed capsule of #319, whose key is not read: docking took its button and
    /// its place on the bar, and a collapsed bar is not a docked one.
    ///
    /// Whether it was tucked away is not kept: a docked bar starts opened out — see
    /// Layout.RealtimeBarDock.ToSettings. Files from before that still carry ControlBarDockOpen; it is
    /// not read.
    /// </remarks>
    public bool ControlBarDocked { get; set; } = false;

    /// <summary>
    /// Smallest and largest <see cref="DockHandleOpacity"/>, in percent. The floor is what keeps the
    /// handle findable: under half, over a bright or busy picture, it all but disappears, and a
    /// handle nobody can see is a bar nobody can get back.
    /// </summary>
    public const int MinDockHandleOpacity = 50;

    /// <inheritdoc cref="MinDockHandleOpacity"/>
    public const int MaxDockHandleOpacity = 100;

    /// <inheritdoc cref="DockHandleOpacity"/>
    public const int DefaultDockHandleOpacity = 100;

    /// <summary>
    /// How opaque the docked bar's handle is drawn while the bar is tucked away and the pointer is
    /// not on it, 50–100 percent. Under the pointer, while pressed and while the bar is open it is
    /// always fully opaque — see Layout.RealtimeBarDock.HandleOpacity.
    /// </summary>
    /// <remarks>
    /// One value for every mode, kept with the rest of 顯示外觀 and set from both of its places.
    /// Clamped as it is set, so a hand-edited file — or any other way in — cannot make the handle
    /// fainter than the slider could.
    /// </remarks>
    public int DockHandleOpacity
    {
        get => _dockHandleOpacity;
        set => _dockHandleOpacity = Math.Clamp(value, MinDockHandleOpacity, MaxDockHandleOpacity);
    }

    private int _dockHandleOpacity = DefaultDockHandleOpacity;

    /// <summary>
    /// Docked, the handle's height along the edge: DIP from the top of the work area to its centre.
    /// Null until the bar has been docked, when it docks at the height it floats at. Pulled back
    /// inside the screen when read, should the screen have got shorter since.
    /// </summary>
    public double? ControlBarDockTop { get; set; }

    /// <summary>
    /// Whether the band behind a subtitle is replaced by a repair of the picture underneath: the
    /// source line is erased and filled in from the pixels around it, and the translation is drawn
    /// back where it was.
    /// </summary>
    /// <remarks>
    /// Off by default, and deliberately not because it is new. The repair interpolates from the edges
    /// of the line it erases, so it is close to invisible over a subtitle's own dark strip or a
    /// dialogue panel and visibly a smeared patch over texture, a face or a grid — a higher ceiling
    /// than the band and a lower floor. Which of the two is better is a judgement about the picture
    /// the user is watching, and only they can see it, so the honest default is the one whose result
    /// is predictable. It also costs a screen grab several times a second, which the band does not:
    /// see <see cref="SampleSourceTextColor"/> for the other half of the same trade.
    /// </remarks>
    public bool NaturalBackgroundEnabled { get; set; } = false;

    /// <summary>
    /// Whether the translation is drawn in a colour sampled from the source line rather than in
    /// <see cref="AppSettings.RealtimeTextColor"/>.
    /// </summary>
    /// <remarks>
    /// Its own key rather than travelling with <see cref="NaturalBackgroundEnabled"/>, because the
    /// two fail in different places and a reader may well want one without the other: "repair the
    /// background, but keep my high-contrast yellow" is a reasonable arrangement, and sampling is
    /// exactly what stops being reliable on the busy pictures where that yellow earns its keep.
    ///
    /// Sampling averages the pixels that stand out from the local background, so it has no outline,
    /// shadow or gradient to give back. Source text that depends on one of those to stay readable
    /// comes back as a colour that does not, which is what the readability check falls back to this
    /// setting for.
    /// </remarks>
    public bool SampleSourceTextColor { get; set; } = false;

    /// <summary>
    /// Puts every 顯示外觀 value back to what it ships as: both colours and the mode each is in, the
    /// weight of the band, the border with its own two values, and the text size with its own.
    /// </summary>
    /// <remarks>
    /// One place for the page's reset and the realtime bar's (#355), so the two cannot come to cover
    /// different values. The defaults are read off a fresh instance rather than written out again
    /// here, so that a default changed in one place does not leave a reset restoring the old one.
    /// </remarks>
    public void ResetAppearance()
    {
        var defaults = new RealtimeSettings();
        SampleSourceTextColor = defaults.SampleSourceTextColor;
        TextColor = defaults.TextColor;
        NaturalBackgroundEnabled = defaults.NaturalBackgroundEnabled;
        ScrimColor = defaults.ScrimColor;
        ScrimOpacity = defaults.ScrimOpacity;
        BorderEnabled = defaults.BorderEnabled;
        BorderColorMode = defaults.BorderColorMode;
        BorderColor = defaults.BorderColor;
        FontSizeMode = defaults.FontSizeMode;
        FixedFontSize = defaults.FixedFontSize;
        DockHandleOpacity = defaults.DockHandleOpacity;
    }

    /// <summary>
    /// Whether every 顯示外觀 value is still what it ships as, which is what decides whether a reset
    /// has anything to do.
    /// </summary>
    /// <remarks>
    /// A reset that would do nothing still looks like it might, and the user has to press it to find
    /// out. The opacity and the size can be passed in rather than read from here: mid-drag a slider
    /// is deliberately ahead of what is stored, and a button that comes back to life a beat late
    /// reads as having missed the drag.
    /// </remarks>
    public bool HasDefaultAppearance(
        int? shownOpacity = null, int? shownFixedFontSize = null, int? shownDockHandleOpacity = null)
    {
        var defaults = new RealtimeSettings();

        return SampleSourceTextColor == defaults.SampleSourceTextColor
            && (shownDockHandleOpacity ?? DockHandleOpacity) == defaults.DockHandleOpacity
            && FontSizeMode == defaults.FontSizeMode
            && (shownFixedFontSize ?? FixedFontSize) == defaults.FixedFontSize
            && NaturalBackgroundEnabled == defaults.NaturalBackgroundEnabled
            && BorderEnabled == defaults.BorderEnabled
            && BorderColorMode == defaults.BorderColorMode
            && (shownOpacity ?? ScrimOpacity) == defaults.ScrimOpacity
            && string.Equals(TextColor, defaults.TextColor, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ScrimColor, defaults.ScrimColor, StringComparison.OrdinalIgnoreCase)
            && string.Equals(BorderColor, defaults.BorderColor, StringComparison.OrdinalIgnoreCase);
    }
}
