using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using OverTranslate.Models;
using OverTranslate.Views.Controls;
using Xunit;

namespace OverTranslate.Tests;

public class DictionaryInteractionTests
{
    private static readonly DictionaryLookupData Result = new("dog", "Bing", "dog", null,
        [new("noun", [new("犬", "inu", ["dog", "hound"]), new("ドッグ", null, ["dog"])])]);

    [Fact]
    public void Fragments_and_ranges_stay_in_one_entry_without_the_document_terminator() => OnSta(() =>
    {
        var view = Card(interactive: true);
        var rows = Children<RichTextBox>(view).ToArray();
        Assert.Equal(2, rows.Length);
        var first = rows[0];
        Assert.True(first.IsReadOnly);
        Assert.False(first.IsReadOnlyCaretVisible);
        Assert.Equal(Result.Groups[0].Entries[0], first.DataContext);
        Assert.False(first.AutoWordSelection);
        var top = Assert.IsType<Paragraph>(first.Document.Blocks.FirstBlock);
        var back = Assert.IsType<Paragraph>(first.Document.Blocks.LastBlock);
        var reading = Assert.IsType<Run>(top.Inlines.LastInline);
        var meanings = Assert.IsType<Run>(back.Inlines.FirstInline);
        first.Selection.Select(reading.ContentStart, reading.ContentEnd);
        Assert.Equal("inu", DictionaryResultView.SelectedText(first));
        first.Selection.Select(meanings.ContentStart.GetPositionAtOffset(7), meanings.ContentStart.GetPositionAtOffset(10));
        Assert.Equal("oun", DictionaryResultView.SelectedText(first));
        first.Selection.Select(reading.ContentStart, meanings.ContentEnd);
        Assert.Equal("inu\r\ndog · hound", DictionaryResultView.SelectedText(first));
        first.SelectAll();
        Assert.Equal("犬 inu\r\ndog · hound", DictionaryResultView.SelectedText(first));

        rows[1].SelectAll();
        Assert.True(first.Selection.IsEmpty);
        Assert.Equal("ドッグ\r\ndog", DictionaryResultView.SelectedText(rows[1]));
        Assert.Contains(Children<TextBox>(view), t => t.Text == "dog" && t.IsReadOnly);
        Assert.Contains(Children<TextBox>(view), t => t.Text == "Bing" && t.IsReadOnly);
        Assert.All(Children<TextBox>(view), t => Assert.False(t.IsReadOnlyCaretVisible));
    });

    [Fact]
    public void Actions_use_their_own_word_and_result_language_even_with_another_selection() => OnSta(() =>
    {
        var view = Card(interactive: true);
        var first = Children<RichTextBox>(view).First();
        var meanings = Assert.IsType<Run>(((Paragraph)first.Document.Blocks.LastBlock!).Inlines.FirstInline);
        first.Selection.Select(meanings.ContentStart.GetPositionAtOffset(6), meanings.ContentEnd);
        string? copied = null;
        (string, string)? spoken = null;
        view.CopyRequested += text => copied = text;
        view.SpeakRequested += (_, text, lang) => spoken = (text, lang);
        var actions = Children<Button>(view).ToArray();
        Assert.Equal(4, actions.Length);
        Assert.All(actions, b =>
        {
            Assert.True(b.Focusable && b.IsTabStop);
            Assert.Contains(((DictionaryEntryData)b.DataContext).Text, AutomationProperties.GetName(b));
        });
        actions[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("犬", copied);
        actions[3].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("ドッグ", copied);
        actions[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(("ドッグ", "JA"), spoken);
        Assert.Equal("hound", DictionaryResultView.SelectedText(first));
    });

    [Fact]
    public void Quick_lookup_keeps_the_display_only_card() => OnSta(() =>
    {
        var view = Card(interactive: false);
        Assert.Empty(Children<RichTextBox>(view));
        Assert.Empty(Children<TextBox>(view));
        Assert.Empty(Children<Button>(view));
        Assert.Contains(Children<TextBlock>(view), t => t.Text == "dog · hound");
    });

    [Fact]
    public void Opposite_directions_do_not_move_the_action_column_or_add_empty_lines() => OnSta(() =>
    {
        var view = Card(interactive: true);
        view.Show(new("dog", "Google", "dog", null,
            [new("NOUN", [new("كلب", null, ["dog"]), new("ABC", null, [])])]), "EN", "AR");
        Layout(view);
        var rows = Children<RichTextBox>(view).ToArray();
        Assert.Equal(FlowDirection.RightToLeft, rows[0].Document.Blocks.FirstBlock!.FlowDirection);
        Assert.Equal(FlowDirection.LeftToRight, rows[0].Document.Blocks.LastBlock!.FlowDirection);
        Assert.Equal(FlowDirection.LeftToRight, rows[1].Document.Blocks.FirstBlock!.FlowDirection);
        rows[1].SelectAll();
        Assert.Equal("ABC", DictionaryResultView.SelectedText(rows[1]));
        Assert.All(rows, row => Assert.True(row.ExtentWidth <= row.ViewportWidth + 1));
    });

    [Fact]
    public void Selection_preserves_real_spaces_and_keyboard_extensions() => OnSta(() =>
    {
        var view = Card(interactive: true);
        var row = Children<RichTextBox>(view).First();
        var meanings = Assert.IsType<Run>(((Paragraph)row.Document.Blocks.LastBlock!).Inlines.FirstInline);
        row.Selection.Select(meanings.ContentStart.GetPositionAtOffset(3), meanings.ContentStart.GetPositionAtOffset(6));
        Assert.Equal(" · ", DictionaryResultView.SelectedText(row));
        for (var i = 0; i < 5; i++) EditingCommands.SelectRightByCharacter.Execute(null, row);
        Assert.Equal(" · hound", DictionaryResultView.SelectedText(row));
    });

    private static DictionaryResultView Card(bool interactive)
    {
        var view = new DictionaryResultView { IsInteractive = interactive };
        if (interactive) view.Show(Result, "EN", "JA");
        else view.Show(Result);
        Layout(view);
        return view;
    }

    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(240, double.PositiveInfinity));
        element.Arrange(new Rect(new Point(), element.DesiredSize));
        element.UpdateLayout();
        element.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        element.UpdateLayout();
    }

    private static IEnumerable<T> Children<T>(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Children<T>(child)) yield return nested;
        }
    }

    private static void OnSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
