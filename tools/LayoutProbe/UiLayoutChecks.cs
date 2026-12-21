using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace LayoutProbe;

internal static class UiLayoutChecks
{
    // Use WPF's rendered ink and actual layout clips. Measuring a copy of the string
    // misses clipping by a parent and loses the original font fallback and inline runs.
    public static IEnumerable<string> Inspect(FrameworkElement root)
    {
        foreach (var element in Candidates(root))
        {
            var bounds = new Rect(element.RenderSize);
            if (element is TextBlock text)
                bounds.Intersect(VisualTreeHelper.GetContentBounds(text));
            if (bounds.IsEmpty || bounds.Width == 0 || bounds.Height == 0)
                continue;

            var clipped = FindClip(element, bounds, root);
            if (clipped != null)
            {
                var label = element is TextBlock t ? t.Text : (element as ButtonBase)?.Content as string;
                yield return $"{element.GetType().Name} {element.Name} '{label}' {clipped}";
            }
        }
    }

    private static IEnumerable<FrameworkElement> Candidates(Visual node)
    {
        // IsVisible is false even on a fully arranged tree with no presentation source.
        if (node is UIElement e && (e.Visibility != Visibility.Visible || e.Opacity == 0 || e is ScrollBar))
            yield break;

        if (node is TextBlock { TextTrimming: TextTrimming.None } text && text.Text.Any(char.IsLetterOrDigit))
            yield return text;
        if (node is ButtonBase { IsHitTestVisible: true } button && button is not RepeatButton)
            yield return button;

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (VisualTreeHelper.GetChild(node, i) is Visual child)
                foreach (var candidate in Candidates(child))
                    yield return candidate;
    }

    private static string? FindClip(FrameworkElement element, Rect bounds, FrameworkElement root)
    {
        const double tolerance = 2; // Font overhang and device-pixel rounding, in DIPs.
        bool checkX = true, checkY = true;
        string? result = null;
        for (Visual? parent = element; parent != null; parent = VisualTreeHelper.GetParent(parent) as Visual)
        {
            var clip = VisualTreeHelper.GetClip(parent)?.Bounds;
            if (parent == root)
                clip = Rect.Intersect(clip ?? new Rect(root.RenderSize), new Rect(root.RenderSize));
            if (clip is { } area)
            {
                var rect = parent == element ? bounds : element.TransformToAncestor(parent).TransformBounds(bounds);
                if (parent is ScrollContentPresenter { TemplatedParent: ScrollViewer scroll })
                {
                    if (!area.IntersectsWith(rect))
                        return null; // Outside the viewport. Check after scrolling instead.
                    checkX &= scroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled;
                    checkY &= scroll.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled;
                }

                if ((checkX && (rect.Left < area.Left - tolerance || rect.Right > area.Right + tolerance)) ||
                    (checkY && (rect.Top < area.Top - tolerance || rect.Bottom > area.Bottom + tolerance)))
                    result ??= FormattableString.Invariant(
                        $"bounds [{rect:F1}] clipped by {parent.GetType().Name} [{area:F1}] DIP");
            }
            if (parent == root)
                break;
        }
        return result;
    }

    public static void SelfTest()
    {
        const string sample = "A long localized label";
        Check(new TextBlock { Text = sample, Width = 30 }, true);
        Check(new TextBlock { Text = sample, TextWrapping = TextWrapping.Wrap, Width = 30, Height = 20 }, true);
        Check(new Button { Width = 50, RenderTransform = new TranslateTransform(100, 0) }, true);
        Check(new TextBlock { Text = sample, Width = 30, TextTrimming = TextTrimming.CharacterEllipsis }, false);
        Check(new TextBlock { Text = sample, Width = 30, Visibility = Visibility.Hidden }, false);
        Check(new ScrollViewer { Content = new Button { Height = 120 } }, false);

        static void Check(FrameworkElement child, bool expected)
        {
            var root = new Grid { FlowDirection = FlowDirection.RightToLeft, Children = { child } };
            root.Measure(new Size(120, 50));
            root.Arrange(new Rect(0, 0, 120, 50));
            root.UpdateLayout();
            var issues = Inspect(root).ToList();
            if (issues.Any() != expected)
                throw new InvalidOperationException($"Layout check failed for {child}: {string.Join(", ", issues)}");
        }
    }
}
