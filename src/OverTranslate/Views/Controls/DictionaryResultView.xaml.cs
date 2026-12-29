using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Input;
using OverTranslate.Models;
using OverTranslate.Services;
using Button = System.Windows.Controls.Button;
using FlowDirection = System.Windows.FlowDirection;
using RichTextBox = System.Windows.Controls.RichTextBox;
using TextBox = System.Windows.Controls.TextBox;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;
using UserControl = System.Windows.Controls.UserControl;

namespace OverTranslate.Views.Controls;

public partial class DictionaryResultView : UserControl
{
    public static readonly DependencyProperty IsInteractiveProperty = DependencyProperty.Register(
        nameof(IsInteractive), typeof(bool), typeof(DictionaryResultView));

    public bool IsInteractive
    {
        get => (bool)GetValue(IsInteractiveProperty);
        set => SetValue(IsInteractiveProperty, value);
    }

    internal event Action<Button, string, string>? SpeakRequested;
    internal event Action<string>? CopyRequested;

    private string? _sourceLanguage;
    private string? _targetLanguage;
    private TextBoxBase? _selection;

    public DictionaryResultView()
    {
        InitializeComponent();
        AddHandler(TextBoxBase.SelectionChangedEvent, new RoutedEventHandler(OnSelectionChanged));
        CommandManager.AddPreviewExecutedHandler(this, OnCopy);
        PreviewMouseWheel += OnPreviewWheel;
        PreviewKeyDown += OnPreviewKey;
    }

    public void Show(DictionaryLookupData? result, string? sourceLanguage = null, string? targetLanguage = null)
    {
        _selection = null;
        _sourceLanguage = sourceLanguage;
        _targetLanguage = targetLanguage;
        DataContext = result;
        MessageText.Visibility = Visibility.Collapsed;
        ResultsPanel.Visibility = Visibility.Visible;
        Visibility = result?.HasContent == true ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowMessage(string resourceKey)
    {
        Clear();
        MessageText.SetResourceReference(TextBlock.TextProperty, resourceKey);
        MessageText.Visibility = Visibility.Visible;
        ResultsPanel.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
    }

    public void Clear() => Show(null);

    // One document per entry lets a native selection span the word, its reading and the
    // back-translations, while keeping the action buttons and neighbouring entries out of it.
    private void Entry_Initialized(object sender, EventArgs e)
    {
        var grid = (Grid)sender;
        grid.DataContextChanged += (_, _) => Populate(grid);
        Populate(grid);
    }

    private void Populate(Grid grid)
    {
        if (grid.DataContext is not DictionaryEntryData entry) return;
        var row = grid.Children.OfType<RichTextBox>().Single();
        foreach (var action in grid.Children.OfType<Button>()) LabelAction(action);

        var word = new Run(entry.Text) { FontSize = 15, FontWeight = FontWeights.SemiBold };
        word.SetResourceReference(ForegroundProperty, "AppTextPrimary");
        var line = new Paragraph(word)
        {
            Margin = new Thickness(0),
            FlowDirection = Layout.TextDirection.Of(entry.Text, _targetLanguage),
        };
        if (entry.HasTransliteration)
        {
            line.Inlines.Add(new Run(" ") { FontSize = 13, FontFamily = new System.Windows.Media.FontFamily("Consolas") });
            line.Inlines.Add(new Run(entry.Transliteration) { FlowDirection = FlowDirection.LeftToRight });
        }
        var document = new FlowDocument(line) { PagePadding = new Thickness(0) };
        if (entry.BackTranslationsText is { Length: > 0 } back)
        {
            document.Blocks.Add(new Paragraph(new Run(back))
            {
                Margin = new Thickness(0, 2, 0, 0),
                FlowDirection = Layout.TextDirection.Of(back, _sourceLanguage),
            });
        }
        row.Document = document;
    }

    internal static string SelectedText(TextBoxBase box)
    {
        if (box is TextBox label) return label.SelectedText;
        var row = (RichTextBox)box;
        var range = row.Selection;
        // SelectAll also includes FlowDocument's final paragraph terminator. Keep every
        // character the user selected, including real spaces and the break between lines.
        if (range.IsEmpty || row.Document.Blocks.LastBlock is not { } last) return "";
        var end = last.ContentEnd;
        if (range.Start.CompareTo(end) >= 0) return "";
        return new TextRange(range.Start, range.End.CompareTo(end) > 0 ? end : range.End).Text;
    }

    private void OnSelectionChanged(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TextBoxBase box || _selection == box || SelectedText(box).Length == 0) return;
        var previous = _selection;
        _selection = box;
        ClearSelection(previous);
    }

    private static void ClearSelection(TextBoxBase? box)
    {
        if (box is TextBox { SelectionLength: > 0 } label) label.SelectionLength = 0;
        if (box is RichTextBox row && !row.Selection.IsEmpty)
            row.Selection.Select(row.Selection.Start, row.Selection.Start);
    }

    private void Text_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Dragging inside a previous selection would start a file-style drag operation
        // instead of refining the selection. Preserve Shift-click's original anchor.
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) ClearSelection(_selection);
    }

    private void OnPreviewKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // A row button can take focus without removing the visible text selection.
        if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control ||
            e.OriginalSource is not Button || _selection is null) return;
        var text = SelectedText(_selection);
        if (text.Length == 0) return;
        e.Handled = true;
        CopyRequested?.Invoke(text);
    }

    private void OnCopy(object sender, ExecutedRoutedEventArgs e)
    {
        if (!IsInteractive || e.Command != ApplicationCommands.Copy || e.OriginalSource is not TextBoxBase box) return;
        e.Handled = true;
        var text = SelectedText(box);
        if (text.Length > 0) CopyRequested?.Invoke(text);
    }

    private void OnPreviewWheel(object sender, MouseWheelEventArgs e)
    {
        if (!IsInteractive) return;
        // The text controls host a ScrollViewer even with scrollbars disabled. Let the
        // containing list handle the original wheel delta and the user's scroll settings.
        e.Handled = true;
        RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
    }

    private void Entry_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || e.OriginalSource is not RichTextBox text) return;
        if (e.Key is Key.Enter or Key.Space)
        {
            e.Handled = true;
            if (!e.IsRepeat)
                SpeakEntry_Click(((Grid)sender).Children.OfType<Button>().Single(b => b.Name == "SpeakEntry"), e);
        }
        else if (e.Key is Key.Up or Key.Down)
        {
            e.Handled = text.MoveFocus(new TraversalRequest(e.Key == Key.Up
                ? FocusNavigationDirection.Up : FocusNavigationDirection.Down));
        }
    }

    private void SpeakEntry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DictionaryEntryData entry } button && !string.IsNullOrEmpty(_targetLanguage))
            SpeakRequested?.Invoke(button, entry.Text, _targetLanguage);
    }

    private void CopyEntry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DictionaryEntryData entry })
            CopyRequested?.Invoke(entry.Text);
    }

    private void Action_Loaded(object sender, RoutedEventArgs e) => LabelAction((Button)sender);
    internal static void LabelAction(Button button)
    {
        if (button.DataContext is not DictionaryEntryData entry) return;
        var key = button.Content switch
        {
            TtsGlyphs.Speak => "S.Dictionary.SpeakEntry",
            TtsGlyphs.Stop => "S.Dictionary.StopEntry",
            _ => "S.Dictionary.CopyEntry",
        };
        var label = LocalizationService.Format(key, entry.Text);
        AutomationProperties.SetName(button, label);
        button.ToolTip = label;
    }
}
