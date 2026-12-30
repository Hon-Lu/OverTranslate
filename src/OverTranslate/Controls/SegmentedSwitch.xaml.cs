using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using UserControl = System.Windows.Controls.UserControl;

namespace OverTranslate.Controls;

/// <summary>
/// A choice between two, as a tray with a marker that slides under the chosen half — 自動／固定,
/// 隨機／固定 (#355) — or between three, given three labels (譯文對齊).
/// </summary>
/// <remarks>
/// The halves are given their words by resource key, so they follow the interface language like
/// every other label. Setting <see cref="IsSecondSelected"/> from code moves the marker without
/// raising <see cref="SelectionChanged"/>: that event is the user choosing, and a value being shown
/// is not a choice. The host sets Grid.IsSharedSizeScope above its switches, so their halves come
/// out one width — see the markup.
/// </remarks>
public partial class SegmentedSwitch : UserControl
{
    private bool _showing;

    public SegmentedSwitch()
    {
        InitializeComponent();

        // Each switch its own group: radios with no group name are grouped by parent, which is one
        // grid per switch, but saying so costs nothing and survives a change of layout.
        var group = Guid.NewGuid().ToString("N");
        FirstRadio.GroupName = group;
        SecondRadio.GroupName = group;
        ThirdRadio.GroupName = group;

        // Here rather than in XAML: checked while the markup is still loading, the first half would
        // raise Checked before the second half exists.
        _showing = true;
        FirstRadio.IsChecked = true;
        _showing = false;
    }

    /// <summary>Raised with true for the second half, false for the first, when the user picks one.</summary>
    /// <remarks>On a switch of three, true for either of the last two — see <see cref="IndexChanged"/>.</remarks>
    public event EventHandler<bool>? SelectionChanged;

    /// <summary>Raised with the part's index, from 0, when the user picks one.</summary>
    public event EventHandler<int>? IndexChanged;

    /// <summary>The chosen part, from 0. Set from code, it moves the marker and raises nothing.</summary>
    public int SelectedIndex
    {
        get => ThirdRadio.IsChecked == true ? 2 : SecondRadio.IsChecked == true ? 1 : 0;
        set
        {
            int index = Math.Clamp(value, 0, LastIndex);
            if (SelectedIndex == index) return;
            _showing = true;
            (index switch { 2 => ThirdRadio, 1 => SecondRadio, _ => FirstRadio }).IsChecked = true;
            _showing = false;
        }
    }

    public bool IsSecondSelected
    {
        get => SecondRadio.IsChecked == true;
        set => SelectedIndex = value ? 1 : 0;
    }

    /// <summary>The device picker keeps the full radio targets beyond its smaller painted tray.</summary>
    internal void UseCompactPair()
    {
        Tray.Style = null;
        Tray.Padding = new Thickness(2, 0, 2, 0);
        CompactTray.Visibility = Visibility.Visible;
        Thumb.Height = 21;
        Thumb.CornerRadius = new CornerRadius(4);
        FirstRadio.MinWidth = SecondRadio.MinWidth = 68;
        FirstRadio.Height = SecondRadio.Height = 36;
        FirstRadio.FontSize = SecondRadio.FontSize = 12;
    }

    /// <summary>The words on the two halves, as string resource keys.</summary>
    public void SetLabels(string firstKey, string secondKey)
    {
        FirstRadio.SetResourceReference(ContentProperty, firstKey);
        SecondRadio.SetResourceReference(ContentProperty, secondKey);
    }

    /// <summary>
    /// The words on three parts, as string resource keys: the third is unfolded and takes the same
    /// width as the other two.
    /// </summary>
    public void SetLabels(string firstKey, string secondKey, string thirdKey)
    {
        SetLabels(firstKey, secondKey);
        ThirdRadio.SetResourceReference(ContentProperty, thirdKey);
        ThirdColumn.SharedSizeGroup = "SegmentedSwitchHalf";
        ThirdRadio.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Lets a part be picked or not. One that cannot is dimmed, as the page's disabled controls are;
    /// it is still shown chosen if it is the chosen one.
    /// </summary>
    public void SetPartEnabled(int index, bool enabled)
    {
        var radio = index switch { 2 => ThirdRadio, 1 => SecondRadio, _ => FirstRadio };
        radio.IsEnabled = enabled;
        radio.Opacity = enabled ? 1 : 0.45;
    }

    private int LastIndex =>
        ThirdRadio.Visibility == Visibility.Visible ? 2 : SecondRadio.Visibility == Visibility.Visible ? 1 : 0;

    /// <summary>
    /// The words on one to three parts as text, for words made at run time — 區塊 1, 區塊 2 on the
    /// 模式 panel, as many as there are blocks. A null part folds away with every part after it; one
    /// part alone is shown chosen, so a single block is still named the way several are.
    /// </summary>
    public void SetTexts(string first, string? second = null, string? third = null)
    {
        if (second is null) third = null;
        FirstRadio.Content = first;
        SecondRadio.Content = second;
        ThirdRadio.Content = third;
        SecondColumn.SharedSizeGroup = second is null ? null : "SegmentedSwitchHalf";
        SecondRadio.Visibility = second is null ? Visibility.Collapsed : Visibility.Visible;
        ThirdColumn.SharedSizeGroup = third is null ? null : "SegmentedSwitchHalf";
        ThirdRadio.Visibility = third is null ? Visibility.Collapsed : Visibility.Visible;
        if (SelectedIndex > LastIndex) SelectedIndex = LastIndex;
    }

    private void Radio_Checked(object sender, RoutedEventArgs e)
    {
        MoveThumb(animate: !_showing);
        if (_showing) return;
        SelectionChanged?.Invoke(this, SelectedIndex > 0);
        IndexChanged?.Invoke(this, SelectedIndex);
    }

    // A half's width is not known until the tray is laid out.
    private void Thumb_SizeChanged(object sender, SizeChangedEventArgs e) => MoveThumb(animate: false);

    /// <summary>
    /// The marker is the width of one half and starts under the first, so the second is one of its
    /// own widths to the right, the third two — the same slide as the page's trays.
    /// </summary>
    private void MoveThumb(bool animate)
    {
        var target = SelectedIndex * Thumb.ActualWidth;

        if (!animate || Thumb.ActualWidth <= 0 || !SystemParameters.ClientAreaAnimation)
        {
            ThumbShift.BeginAnimation(TranslateTransform.XProperty, null);
            ThumbShift.X = target;
            return;
        }

        ThumbShift.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(target, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
    }
}
