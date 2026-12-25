using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Providers;
// UseWindowsForms puts System.Windows.Forms in the implicit usings, so these names collide
using UserControl = System.Windows.Controls.UserControl;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using TextBox = System.Windows.Controls.TextBox;
using CheckBox = System.Windows.Controls.CheckBox;
using Size = System.Windows.Size;

namespace OverTranslate.Views.Settings;

/// <summary>Edits a connection and model together. The library commits the draft on confirmation.</summary>
public partial class PromptEditOverlay : UserControl
{
    private static readonly Duration FadeDuration = new(TimeSpan.FromMilliseconds(140));

    /// <summary>How many lines the template box accepts.</summary>
    private const int PromptMaxLines = 200;

    /// <summary>True while the box is being cut back to the line limit, so its own edit is ignored.</summary>
    private bool _trimming;

    /// <summary>True while the card is being filled in, so initialization never trims or writes.</summary>
    private bool _loading;

    private bool _copy;
    private bool _discard;
    private bool _keyCleared;
    private object? _initial;
    private OpenAiModelProfile? _original;
    internal Action<OpenAiSettings, Action, Action<string>> SaveProfiles { get; set; } = null!;

    private string _editingId = "";

    /// <summary>Whether the setting on this card sends as a batch — the two cards above the template.</summary>
    private bool _batch;

    /// <summary>Raised once the card has gone, saved or not, so the panel behind can take focus back.</summary>
    public event EventHandler? Closed;

    public PromptEditOverlay()
    {
        InitializeComponent();

        // On the control rather than checked on save: a name too long to fit the row it is drawn in
        // should stop being typed, not be silently shortened once it is too late to see.
        NameBox.MaxLength = OpenAiSettings.MaxNameLength;

        TemplateLayer.Placeholders = OpenAiCompatibleProvider.Placeholders;
    }

    public void Open(OpenAiModelProfile? profile, string suggestedName, bool copy = false)
    {
        _copy = copy;
        _original = profile;
        _keyCleared = false;
        SaveError.Visibility = Visibility.Collapsed;
        _editingId = profile?.Id ?? "";

        _loading = true;
        try
        {
            UpdateTitle();
            NameBox.Text = profile?.Name ?? suggestedName;

            // An empty template is the application's for the way the setting sends, and opens as its
            // text in the interface's language rather than as an empty box: what is sent is what is
            // on screen.
            var built = OpenAiCompatibleProvider.BuiltInProfile();
            _batch = (profile ?? built).Batch;
            SegmentRadio.IsChecked = !_batch;
            BatchRadio.IsChecked = _batch;
            ShowParamDescriptions();
            _defaultTemplate = OpenAiCompatibleProvider.DefaultTemplate(_batch);
            var template = profile?.Template ?? built.Template;
            TemplateBox.Text = template.Trim().Length == 0
                ? _defaultTemplate
                : OpenAiSettings.NormaliseLineBreaks(template);

            // The model opens on the built-in one like everything else on this card. A new setting is
            // a copy of what ships, and the reset beside this box puts the same name back — a box
            // that opened empty while its own reset filled it in would be two answers to one
            // question. Whoever is here for a different model is replacing a name either way.
            ModelBox.Text = profile?.Model ?? built.Model;

            var sampling = profile ?? built;
            ThinkingOffCheckBox.IsChecked = sampling.ThinkingOff;
            TemperatureEnabledCheckBox.IsChecked = sampling.TemperatureEnabled;
            TemperatureBox.Text = FormatNumber(sampling.Temperature);
            TopPEnabledCheckBox.IsChecked = sampling.TopPEnabled;
            TopPBox.Text = FormatNumber(sampling.TopP);
            SeedEnabledCheckBox.IsChecked = sampling.SeedEnabled;
            SeedBox.Text = sampling.Seed.ToString(CultureInfo.InvariantCulture);

            OpenAiBaseUrlBox.Text = sampling.BaseUrl;
            OpenAiApiKeyBox.Reset(sampling.ApiKey);
            OpenAiTimeoutBox.Text = sampling.TimeoutSeconds?.ToString(CultureInfo.InvariantCulture) ?? "";
            OpenAiBaseUrlPlaceholder.Text = OpenAiCompatibleProvider.DefaultBaseUrl;
            OpenAiTimeoutPlaceholder.Text = OpenAiCompatibleProvider.DefaultTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            TemplateHost.Visibility = Visibility.Collapsed;
            TemplateChevronRotation.Angle = 0;
            CopyButton.Visibility = profile is null ? Visibility.Collapsed : Visibility.Visible;
            CopyButton.IsEnabled = SettingsService.Instance.Current.OpenAi.Profiles.Count < OpenAiSettings.MaxProfiles;
            DeleteButton.Visibility = profile is null ? Visibility.Collapsed : Visibility.Visible;

            // Left open by a card that was closed from inside the confirmation, otherwise.
            ConfirmLayer.Visibility = Visibility.Collapsed;
            ModeConfirmLayer.Visibility = Visibility.Collapsed;

            // The fold shut and the card at its top, however it was left: what is folded is looked
            // up when it is wanted, and a card that opened further down would put the name, the one
            // thing a new setting is missing, out of sight.
            _advancedExpanded = false;
            ++_advancedTransition;
            ShutFold(AdvancedHost, AdvancedChevronRotation);
            Scroller.ScrollToTop();
        }
        finally
        {
            _loading = false;
        }

        UpdateAdvancedChrome();
        UpdateChrome();
        _initial = Draft();

        Visibility = Visibility.Visible;

        LocalizationService.LanguageChanged += OnLanguageChanged;

        Card.CacheMode = new BitmapCache { SnapsToDevicePixels = true };

        var fade = new DoubleAnimation { From = 0, To = 1, Duration = FadeDuration };
        fade.Completed += (_, _) => ReleaseAnimations();
        BeginAnimation(OpacityProperty, fade);

        var grow = new DoubleAnimation
        {
            From = 0.96, To = 1,
            Duration = FadeDuration,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);

        // The name is what a new prompt is missing, and selected rather than merely focused so the
        // suggested one is replaced by typing instead of typed around.
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void Close()
    {
        LocalizationService.LanguageChanged -= OnLanguageChanged;

        var fade = new DoubleAnimation { From = 1, To = 0, Duration = FadeDuration };
        fade.Completed += (_, _) =>
        {
            OpenAiApiKeyBox.Reset();
            _initial = _original = null;
            Visibility = Visibility.Collapsed;
            ReleaseAnimations();
            Closed?.Invoke(this, EventArgs.Empty);
        };
        BeginAnimation(OpacityProperty, fade);
    }

    // See ServiceSettingsOverlay.ReleaseAnimations: HoldEnd would keep these properties under the
    // animation clock, and the composition layer with them, long after the move is over.
    private void ReleaseAnimations()
    {
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;

        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        CardScale.ScaleX = 1;
        CardScale.ScaleY = 1;

        Card.CacheMode = null;
    }

    private void UpdateTitle()
    {
        TitleText.Text = LocalizationService.Get(_editingId.Length != 0 ? "S.Profiles.EditTitle" :
            _copy ? "S.Profiles.CopyTitle" : "S.Profiles.NewTitle");
        SaveButton.Content = LocalizationService.Get(_editingId.Length != 0 ? "S.Common.Save" :
            _copy ? "S.Profiles.SaveCopy" : "S.Profiles.SaveUse");
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        UpdateTitle();
        var wasDefault = IsDefault(TemplateBox.Text);
        _defaultTemplate = OpenAiCompatibleProvider.DefaultTemplate(_batch);
        if (wasDefault) TemplateBox.Text = _defaultTemplate;
        UpdateTemplateDirection();
        UpdateChrome();

        // Each language has its own font, so the placeholders' baseline is measured again.
        TemplateLayer.FontChanged();

        // Only while the question is on screen; it names the prompt, so it is composed rather than
        // bound and has to be written again in the new language.
        if (ConfirmLayer.Visibility == Visibility.Visible) WriteConfirmMessage();
        if (ModeConfirmLayer.Visibility == Visibility.Visible) WriteModeConfirm();
    }

    /// <summary>
    /// Swallows the click without dismissing. Handled so it does not reach the panel behind, whose
    /// own scrim does close on a click.
    /// </summary>
    private void Scrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // Handled, or the panel behind this one would take the same Escape and close as well.
        if (e.Key == Key.Escape)
        {
            // The question first: Escape answers the thing on top, and dismissing the card out from
            // under an unanswered confirmation would look like the delete had happened. On the
            // switch's question it is the safe answer, keeping the box as it is.
            if (ConfirmLayer.Visibility == Visibility.Visible) CloseConfirm();
            else if (ModeConfirmLayer.Visibility == Visibility.Visible) CloseModeConfirm();
            else RequestClose();

            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    // ── Editing ──────────────────────────────────────────────────────────────

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateChrome();

    private void ModelBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateChrome();

    // The editor and its highlight layer must agree on the origin. An English
    // template keeps its punctuation on the right even in an Arabic interface.
    private void UpdateTemplateDirection()
    {
        if (TemplateBox.Text.Length == 0)
            TemplateField.ClearValue(FlowDirectionProperty);
        else
            TemplateField.FlowDirection = Layout.TextDirection.Of(TemplateBox.Text, LocalizationService.Current);
    }

    private void TemplateBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // The trim below raises this event again for its own edit.
        if (_trimming) return;

        if (!_loading) TrimToLineLimit(TemplateBox);
        UpdateTemplateDirection();
        UpdateChrome();
    }

    /// <summary>
    /// The application's template for the way the setting sends, in the interface's language, as
    /// the box was last given it — what the box is compared against to tell the default from the
    /// user's own.
    /// </summary>
    private string _defaultTemplate = "";

    /// <summary>Whether the box reads as the default, which is what saving it as empty means.</summary>
    /// <remarks>The same comparison the save makes — see <see cref="OpenAiCompatibleProvider.TemplateToStore"/>.</remarks>
    private bool IsDefault(string text)
    {
        var trimmed = OpenAiSettings.NormaliseLineBreaks(text).Trim();
        return trimmed.Length == 0 || trimmed == _defaultTemplate;
    }

    /// <summary>Puts the application's template for the way the setting sends back, undoably.</summary>
    private void TemplateResetButton_Click(object sender, RoutedEventArgs e)
    {
        Refill(TemplateBox, _defaultTemplate);
        UpdateChrome();
    }

    // ── 翻譯模式 ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Switches the way the setting sends, and the template with it while the box is the default:
    /// the other way's default goes in without a question. A template of the user's own is asked
    /// about — see <see cref="OpenAiCompatibleProvider.TemplateOnSwitch"/>.
    /// </summary>
    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        var toBatch = ReferenceEquals(sender, BatchRadio);
        if (toBatch == _batch) return;

        var next = OpenAiCompatibleProvider.TemplateOnSwitch(TemplateBox.Text, toBatch);
        _batch = toBatch;
        _defaultTemplate = OpenAiCompatibleProvider.DefaultTemplate(_batch);
        ShowParamDescriptions();

        if (next is not null)
        {
            // Assigned rather than put in through Refill, as on a language change: nothing of the
            // user's is replaced.
            TemplateBox.Text = next;
            UpdateChrome();
            return;
        }

        UpdateChrome();
        WriteModeConfirm();
        Scrim.IsEnabled = false;
        ModeConfirmLayer.Visibility = Visibility.Visible;
        ModeKeepButton.Focus();
    }

    /// <summary>
    /// Describes <c>{text}</c> for the way picked: one block, or numbered blocks the template has to
    /// ask for back by number, and a description of both at once was mostly about the other one.
    /// </summary>
    /// <remarks>A resource reference rather than a copy, so the text follows the interface language.</remarks>
    private void ShowParamDescriptions() =>
        ParamTextDescription.SetResourceReference(TextBlock.TextProperty,
            _batch ? "S.Settings.PromptParamTextBatch" : "S.Settings.PromptParamText");

    /// <summary>The question, naming the way switched to.</summary>
    private void WriteModeConfirm() =>
        ModeConfirmMessage.Text = LocalizationService.Get(
            _batch ? "S.Settings.PromptModeSwitchToBatch" : "S.Settings.PromptModeSwitchToSegment");

    private void CloseModeConfirm()
    {
        Scrim.IsEnabled = true;
        ModeConfirmLayer.Visibility = Visibility.Collapsed;
        (_batch ? BatchRadio : SegmentRadio).Focus();
    }

    /// <summary>Leaves the box as the user wrote it; the way stays switched.</summary>
    private void ModeKeepButton_Click(object sender, RoutedEventArgs e) => CloseModeConfirm();

    /// <summary>Puts the new way's default in, undoably: Ctrl+Z brings the user's text back.</summary>
    private void ModeUseDefaultButton_Click(object sender, RoutedEventArgs e)
    {
        CloseModeConfirm();
        Refill(TemplateBox, OpenAiCompatibleProvider.TemplateAfterAnswer(TemplateBox.Text, _batch, useDefault: true));
        UpdateChrome();
    }

    /// <summary>Puts the text in the box, to write over or to write from.</summary>
    /// <remarks>
    /// Through the selection rather than by assigning Text, which would throw away the undo history:
    /// this replaces something the user wrote, and Ctrl+Z getting it back is what makes a
    /// confirmation unnecessary.
    /// </remarks>
    private static void Refill(TextBox box, string text)
    {
        box.SelectAll();
        box.SelectedText = text;
        box.Focus();
    }

    /// <summary>Puts the model the guide recommends in the box.</summary>
    /// <remarks>
    /// A suggestion rather than a fallback, which is the difference that matters here: leaving the
    /// box empty is still a configuration error and still refuses to send, and this name only ever
    /// arrives because somebody asked for it. It is the one the Ollama guide tells the user to pull.
    /// </remarks>
    private void ModelResetButton_Click(object sender, RoutedEventArgs e)
    {
        Refill(ModelBox, OpenAiCompatibleProvider.RecommendedModel);
        UpdateChrome();
    }

    /// <summary>
    /// Brings the save button in line with what is on screen: a setting needs a name to be picked
    /// out of the list by and a model to send to, and neither can be supplied later.
    /// </summary>
    /// <remarks>
    /// The template is not asked for. Empty is the application's template, which is a complete
    /// request — not a setting someone forgot to finish.
    /// </remarks>
    private void UpdateChrome()
    {
        NamePlaceholder.Visibility = NameBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ModelPlaceholder.Visibility = ModelBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        TemplateResetButton.IsEnabled = !IsDefault(TemplateBox.Text);

        if (_loading) return;
        OpenAiBaseUrlPlaceholder.Visibility = OpenAiBaseUrlBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenAiTimeoutPlaceholder.Visibility = OpenAiTimeoutBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var address = OpenAiBaseUrlBox.Text.Trim();
        var valid = address.Length == 0 || OverTranslate.Translation.OpenAi.OpenAiChatEndpoint.Resolve(address) != null;
        var timeout = TryTimeout(out _);
        var keyRequired = (_original?.KeyUnavailable == true || _original?.Source?.RequiresKey == true) &&
            address == _original?.BaseUrl && OpenAiApiKeyBox.Secret.Trim().Length == 0;
        KeyPlaceholder.Visibility = OpenAiApiKeyBox.Secret.Length == 0 && !keyRequired
            ? Visibility.Visible : Visibility.Collapsed;
        var error = !valid ? LocalizationService.Get("S.Error.OpenAiBadUrl")
            : !timeout ? LocalizationService.Format("S.Settings.OpenAiTimeoutMin", OpenAiCompatibleProvider.MinTimeoutSeconds)
            : keyRequired ? LocalizationService.Get("S.Profiles.KeyRequired")
            : _keyCleared ? LocalizationService.Get("S.Profiles.Cleared") : "";
        ConnectionHint.Text = error;
        ConnectionHint.Visibility = error.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.IsEnabled = valid && timeout && !keyRequired && NameBox.Text.Trim().Length > 0 &&
            ModelBox.Text.Trim().Length > 0 && !OpenAiApiKeyBox.Secret.Any(char.IsControl);
        var defaults = OpenAiCompatibleProvider.BuiltInProfile();
        bool standard = ThinkingOffCheckBox.IsChecked == defaults.ThinkingOff &&
            TemperatureEnabledCheckBox.IsChecked == defaults.TemperatureEnabled &&
            TopPEnabledCheckBox.IsChecked == defaults.TopPEnabled &&
            SeedEnabledCheckBox.IsChecked == defaults.SeedEnabled &&
            ReadNumber(TemperatureBox, MaxTemperature) == defaults.Temperature &&
            ReadNumber(TopPBox, MaxTopP) == defaults.TopP && ReadSeed() == defaults.Seed;
        AdvancedSummary.Text = Summary(standard);
        TemplateSummary.Text = Summary(IsDefault(TemplateBox.Text));

        static string Summary(bool standard) => LocalizationService.Get(
            standard ? "S.Settings.PromptDefaultName" : "S.Profiles.Custom");
    }

    private object Draft() => (NameBox.Text, ModelBox.Text, OpenAiBaseUrlBox.Text, OpenAiApiKeyBox.Secret,
        OpenAiTimeoutBox.Text, _batch, OpenAiCompatibleProvider.TemplateToStore(TemplateBox.Text, _batch),
        TemperatureEnabledCheckBox.IsChecked, TemperatureBox.Text, TopPEnabledCheckBox.IsChecked, TopPBox.Text,
        SeedEnabledCheckBox.IsChecked, SeedBox.Text, ThinkingOffCheckBox.IsChecked);

    private void Address_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        if (OpenAiApiKeyBox.Secret.Length > 0)
        {
            OpenAiApiKeyBox.Reset();
            _keyCleared = true;
        }
        UpdateChrome();
    }

    private void OpenAiSecret_SecretChanged(object? sender, EventArgs e)
    {
        _keyCleared = false;
        UpdateChrome();
    }

    private bool TryTimeout(out int? seconds)
    {
        seconds = null;
        var text = OpenAiTimeoutBox.Text.Trim();
        if (text.Length == 0) return true;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value < OpenAiCompatibleProvider.MinTimeoutSeconds) return false;
        seconds = value;
        return true;
    }

    private void Timeout_Changed(object sender, TextChangedEventArgs e) => UpdateChrome();

    private void TemplateToggle_Click(object sender, RoutedEventArgs e)
    {
        bool show = TemplateHost.Visibility != Visibility.Visible;
        TemplateHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        TemplateChevronRotation.Angle = show ? 180 : 0;
        if (show) TemplateField.BringIntoView();
    }

    /// <summary>
    /// Drops anything past <see cref="PromptMaxLines"/> lines, silently.
    /// </summary>
    /// <remarks>
    /// A cap on the input rather than a check further in: the instruction goes into every request,
    /// so a pasted document is a real cost repeated on each one, and the place to
    /// stop it is where it arrives. Nothing is said about it — the box visibly refuses to grow,
    /// which is the whole message, and a warning about a limit nobody reaches by writing an
    /// instruction would only be in the way.
    ///
    /// Removed through the selection so the paste stays undoable; the trim is then simply applied
    /// again if the undone text is still too long.
    /// </remarks>
    private void TrimToLineLimit(TextBox box)
    {
        var overflow = LineLimitOverflowIndex(box.Text, PromptMaxLines);
        if (overflow < 0) return;

        _trimming = true;
        try
        {
            box.Select(overflow, box.Text.Length - overflow);
            box.SelectedText = "";
            box.CaretIndex = overflow;
        }
        finally
        {
            _trimming = false;
        }
    }

    /// <summary>
    /// Where the text passes <paramref name="maxLines"/> lines, or -1 when it does not.
    /// </summary>
    /// <remarks>
    /// Hard line breaks only. <see cref="TextBox.LineCount"/> counts the lines actually drawn, so
    /// with wrapping on it would make the cap depend on how wide the window happens to be.
    /// </remarks>
    internal static int LineLimitOverflowIndex(string text, int maxLines)
    {
        var index = -1;
        for (var line = 0; line < maxLines; line++)
        {
            index = text.IndexOf('\n', index + 1);
            if (index < 0) return -1;
        }

        // Cut before the break that would have started the next line, and before the carriage
        // return in front of it, so the kept text does not end on a half of a CRLF pair.
        return index > 0 && text[index - 1] == '\r' ? index - 1 : index;
    }



    // ── Advanced fold ───────────────────────────────────────────────

    /// <summary>How long the advanced section takes to open or close.</summary>
    private static readonly Duration AdvancedDuration = TimeSpan.FromMilliseconds(180);

    private bool _advancedExpanded;

    /// <summary>
    /// Which open/close is current, so a run that is replaced part way through does not then finish
    /// and hand the section a height belonging to the state it was leaving.
    /// </summary>
    private int _advancedTransition;

    private void AdvancedToggle_Click(object sender, RoutedEventArgs e) =>
        SetAdvancedExpanded(!_advancedExpanded);

    /// <remarks>
    /// The height is animated from the content's measured height rather than from a number written
    /// here, and handed back to Auto once open: the sentences inside are localized and wrap against
    /// the card's width, so today's measurement is not tomorrow's.
    /// </remarks>
    /// <summary>
    /// Shuts a fold at once, without the animation: the host at zero height, see-through and out of
    /// the tab order, its chevron pointing down.
    /// </summary>
    /// <remarks>
    /// What <see cref="Open"/> starts from every time, so an 進階 left open is closed again the next
    /// time the card comes up. Static so a test can hold it to that without the application's
    /// resources, which the card itself cannot be built without.
    /// </remarks>
    internal static void ShutFold(FrameworkElement host, RotateTransform chevron)
    {
        host.BeginAnimation(HeightProperty, null);
        host.BeginAnimation(OpacityProperty, null);
        host.Height = 0;
        host.Opacity = 0;
        host.IsEnabled = false;

        chevron.BeginAnimation(RotateTransform.AngleProperty, null);
        chevron.Angle = 0;
    }

    private void SetAdvancedExpanded(bool expanded)
    {
        _advancedExpanded = expanded;
        var transition = ++_advancedTransition;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        AdvancedChevronRotation.BeginAnimation(
            RotateTransform.AngleProperty,
            new DoubleAnimation(expanded ? 180 : 0, AdvancedDuration) { EasingFunction = ease });

        // Enabled for the whole of the opening move, and only switched off once the closing one has
        // finished - closed, its content has to be out of the tab order as well as out of sight,
        // which a zero height alone would not manage.
        if (expanded) AdvancedHost.IsEnabled = true;

        var to = 0d;
        if (expanded)
        {
            AdvancedContent.Measure(new Size(
                AdvancedHost.ActualWidth > 0 ? AdvancedHost.ActualWidth : double.PositiveInfinity,
                double.PositiveInfinity));
            to = AdvancedContent.DesiredSize.Height;
        }

        var height = new DoubleAnimation(AdvancedHost.ActualHeight, to, AdvancedDuration)
        {
            EasingFunction = ease
        };
        height.Completed += (_, _) =>
        {
            if (transition != _advancedTransition) return;

            AdvancedHost.BeginAnimation(HeightProperty, null);
            if (_advancedExpanded)
            {
                AdvancedHost.Height = double.NaN;
            }
            else
            {
                AdvancedHost.Height = 0;
                AdvancedHost.IsEnabled = false;
            }
        };

        AdvancedHost.BeginAnimation(HeightProperty, height);
        AdvancedHost.BeginAnimation(
            OpacityProperty, new DoubleAnimation(expanded ? 1 : 0, AdvancedDuration) { EasingFunction = ease });
    }

    // ── Advanced parameters ──────────────────────────────────────────────────

    /// <summary>Widest value any of these APIs accepts; the field is clamped to it.</summary>
    /// <remarks>
    /// Clamped rather than refused, because a number outside the range is a typo rather than a
    /// decision — and a card that refused to save over one would leave the reader hunting for it
    /// behind a fold.
    /// </remarks>
    private const double MaxTemperature = 2;

    /// <inheritdoc cref="MaxTemperature"/>
    private const double MaxTopP = 1;

    /// <remarks>
    /// One handler for all four rows rather than one each: what they do is identical, and the
    /// difference between them is which box is disabled, which is read off the sender's own row.
    ///
    /// Moved here from the panel with the model name they belong beside. They were in an 進階 fold at
    /// the top of the page, which made them look like preferences of the application's — they are
    /// numbers a model's own documentation asks for, and they change when the model does.
    /// </remarks>
    private void AdvancedParam_Toggled(object sender, RoutedEventArgs e)
    {
        UpdateAdvancedChrome();
        UpdateChrome();
    }

    /// <inheritdoc cref="AdvancedParam_Toggled"/>
    private void AdvancedParam_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateAdvancedChrome();
        UpdateChrome();
    }

    /// <summary>
    /// Puts the box back into the shape the value is stored in once the caret leaves, so a half-typed
    /// "1." is not what the card carries away.
    /// </summary>
    private void TemperatureBox_LostFocus(object sender, RoutedEventArgs e) =>
        Settle(TemperatureBox, FormatNumber(ReadNumber(TemperatureBox, MaxTemperature)));

    /// <inheritdoc cref="TemperatureBox_LostFocus"/>
    private void TopPBox_LostFocus(object sender, RoutedEventArgs e) =>
        Settle(TopPBox, FormatNumber(ReadNumber(TopPBox, MaxTopP)));

    /// <inheritdoc cref="TemperatureBox_LostFocus"/>
    private void SeedBox_LostFocus(object sender, RoutedEventArgs e) =>
        Settle(SeedBox, ReadSeed().ToString(CultureInfo.InvariantCulture));

    /// <inheritdoc cref="TemperatureBox_LostFocus"/>
    private void Settle(TextBox box, string text)
    {
        if (box.Text != text) box.Text = text;
        UpdateAdvancedChrome();
    }

    /// <summary>What is in one box, clamped, or 0 when it is not a number at all.</summary>
    /// <remarks>
    /// Both cultures are tried, in that order. The value is stored and sent as invariant, but the
    /// separator someone types is the one their keyboard and their locale give them.
    /// </remarks>
    private static double ReadNumber(TextBox box, double max)
    {
        var text = box.Text.Trim();
        if (text.Length == 0) return 0;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
            !double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
            return 0;

        return double.IsFinite(value) ? Math.Clamp(value, 0, max) : 0;
    }

    /// <summary>What is in the seed box, or 0 when it is not a whole number at all.</summary>
    /// <remarks>
    /// Parsed as a long and clamped down, so pasting something longer than an int is a number at the
    /// end of the range rather than an overflow. Negative seeds are not offered: the servers this
    /// talks to disagree about them, and there is nothing a negative one can express that a positive
    /// one cannot.
    /// </remarks>
    private int ReadSeed()
    {
        var text = SeedBox.Text.Trim();
        if (text.Length == 0) return 0;
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) &&
            !long.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out value))
            return 0;

        return (int)Math.Clamp(value, 0, int.MaxValue);
    }

    private static string FormatNumber(double value) =>
        value.ToString("G", CultureInfo.InvariantCulture);

    /// <summary>
    /// Brings the four cards in line with what is on screen: a parameter that is not sent has its
    /// name greyed and nothing to type into. The box keeps its value, so ticking it again is the one
    /// click that sends the number it had.
    /// </summary>
    private void UpdateAdvancedChrome()
    {
        Card(ThinkingOffCheckBox, ThinkingOffName, null);
        Card(TemperatureEnabledCheckBox, TemperatureName, TemperatureBox);
        Card(TopPEnabledCheckBox, TopPName, TopPBox);
        Card(SeedEnabledCheckBox, SeedName, SeedBox);

        static void Card(CheckBox enabled, TextBlock name, TextBox? box)
        {
            var on = enabled.IsChecked == true;
            name.SetResourceReference(TextBlock.ForegroundProperty, on ? "AppTextPrimary" : "AppTextSecondary");
            if (box is not null) box.IsEnabled = on;
        }
    }

    // ── Committing ───────────────────────────────────────────────────────────

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var library = SettingsService.Instance.Current.OpenAi;
        if (library.Profiles.Count >= OpenAiSettings.MaxProfiles) return;
        _editingId = "";
        _copy = true;
        _original = null;
        _keyCleared = OpenAiApiKeyBox.Secret.Length > 0;
        OpenAiApiKeyBox.Reset();
        NameBox.Text = library.UniqueName(NameBox.Text.Trim());
        DeleteButton.Visibility = CopyButton.Visibility = Visibility.Collapsed;
        UpdateTitle();
        UpdateChrome();
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateChrome();
        if (!SaveButton.IsEnabled || !TryTimeout(out var timeout)) return;
        var name = NameBox.Text.Trim();
        var model = ModelBox.Text.Trim();
        var openAi = SettingsService.Instance.Current.OpenAi.Snapshot();
        var profile = _original?.Copy() ?? new OpenAiModelProfile();
        if (_editingId.Length == 0)
        {
            if (openAi.Profiles.Count >= OpenAiSettings.MaxProfiles)
            {
                Failed(LocalizationService.Get("S.Profiles.Full"));
                return;
            }
            profile.Id = OpenAiSettings.NewId();
            openAi.Profiles.Add(profile);
            if (!_copy) openAi.SelectedProfileId = profile.Id;
        }
        else
        {
            var index = openAi.Profiles.FindIndex(p => ReferenceEquals(p, _original));
            if (index < 0) { Failed(LocalizationService.Get("S.Profiles.SaveFailed")); return; }
            openAi.Profiles[index] = profile;
        }

        profile.BaseUrl = OpenAiBaseUrlBox.Text.Trim();
        if (_original?.BaseUrl != profile.BaseUrl && profile.Source is { } origin)
            profile.Source = origin with { CustomConnection = true, RequiresKey = false };
        profile.ApiKey = OpenAiApiKeyBox.Secret.Trim();
        profile.TimeoutSeconds = timeout;
        profile.Name = name;
        profile.Model = model;
        profile.ThinkingOff = ThinkingOffCheckBox.IsChecked == true;
        profile.TemperatureEnabled = TemperatureEnabledCheckBox.IsChecked == true;
        profile.Temperature = ReadNumber(TemperatureBox, MaxTemperature);
        profile.TopPEnabled = TopPEnabledCheckBox.IsChecked == true;
        profile.TopP = ReadNumber(TopPBox, MaxTopP);
        profile.SeedEnabled = SeedEnabledCheckBox.IsChecked == true;
        profile.Seed = ReadSeed();
        profile.Batch = _batch;
        profile.Template = OpenAiCompatibleProvider.TemplateToStore(TemplateBox.Text, _batch);

        SaveProfiles(openAi, Close, Failed);
    }

    private void Failed(string message)
    {
        SaveError.Text = message;
        SaveError.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SaveButton.Focus();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => RequestClose();

    internal void RequestClose()
    {
        if (ConfirmLayer.Visibility == Visibility.Visible) { CloseConfirm(); return; }
        if (ModeConfirmLayer.Visibility == Visibility.Visible) { CloseModeConfirm(); return; }
        if (Equals(_initial, Draft())) Close();
        else ShowConfirm(true);
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e) => ShowConfirm(false);

    private void ShowConfirm(bool discard)
    {
        _discard = discard;
        Scrim.IsEnabled = false;
        WriteConfirmMessage();
        ConfirmLayer.Visibility = Visibility.Visible;
        ConfirmCancelButton.Focus();
    }

    private void WriteConfirmMessage()
    {
        ConfirmTitle.Text = LocalizationService.Get(_discard ? "S.Profiles.Discard" : "S.Settings.PromptDeleteTitle");
        ConfirmAction.Content = LocalizationService.Get(_discard ? "S.Profiles.Discard" : "S.Settings.PromptDelete");
        ConfirmMessage.Text = _discard ? LocalizationService.Get("S.Profiles.DiscardHint")
            : LocalizationService.Format("S.Settings.PromptDeleteConfirm", _original?.Name ?? "");
    }

    private void CloseConfirm()
    {
        ConfirmLayer.Visibility = Visibility.Collapsed;
        Scrim.IsEnabled = true;
        CancelButton.Focus();
    }

    private void ConfirmCancelButton_Click(object sender, RoutedEventArgs e) => CloseConfirm();

    /// <summary>Swallows the click. Dismissing on it would answer the question by accident.</summary>
    private void ConfirmScrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        e.Handled = true;

    private void ConfirmDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        CloseConfirm();
        if (_discard) { Close(); return; }
        var openAi = SettingsService.Instance.Current.OpenAi.Snapshot();
        openAi.Profiles.RemoveAll(p => p.Id == _editingId);
        if (openAi.SelectedProfileId == _editingId) openAi.SelectedProfileId = "";
        SaveProfiles(openAi, Close, Failed);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();
}
