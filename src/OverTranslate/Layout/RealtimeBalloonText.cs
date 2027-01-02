using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OverTranslate.Services.Ocr;
using Size = System.Windows.Size;

namespace OverTranslate.Layout;

/// <summary>Balance a short Chinese paragraph within the space already reserved for a balloon.</summary>
internal sealed class RealtimeBalloonText
{
    // The same paragraph moves with its balloon during a scroll. Keep only
    // the resulting text, never a visual or the source picture.
    private readonly record struct Layout(string Text, Typeface Face, double FontSize, Size Room, DpiScale Dpi);
    private readonly Dictionary<Layout, string> _wrapped = [];

    // Retain the translator's explicit line breaks. Bound the search on the UI thread,
    // where the total cost matters on a page with several speakers.
    internal string Wrap(string text, Typeface face, double size, Size room, DpiScale dpi)
    {
        if (text.Length is < 4 or > 144 || !text.Any(LayoutScriptDetection.IsHanIdeograph) ||
            text.IndexOfAny(['\r', '\n', '\u2028', '\u2029', '\u00A0', '\u202F', '\u2060']) >= 0 ||
            room.Width <= 0 || room.Height <= 0) return text;

        var layout = new Layout(text, face, size, room, dpi);
        if (_wrapped.TryGetValue(layout, out var wrapped)) return wrapped;
        if (_wrapped.Count >= 64) _wrapped.Clear();
        return _wrapped[layout] = Measure(text, face, size, room, dpi);
    }

    private static string Measure(string text, Typeface face, double size, Size room, DpiScale dpi)
    {
        // Use the same font, weight and monitor as the live label. The original
        // wrapped height is a ceiling even if the source band has spare space.
        var label = new TextBlock
        {
            FontFamily = face.FontFamily, FontWeight = face.Weight, FontStyle = face.Style,
            FontStretch = face.Stretch, FontSize = size, TextWrapping = TextWrapping.Wrap,
            Text = text,
        };
        VisualTreeHelper.SetRootDpi(label, dpi);
        var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
        var available = new Size(room.Width, double.PositiveInfinity);
        label.Measure(unbounded);
        var single = label.DesiredSize;
        if (single.Width <= room.Width || single.Height <= 0) return text;
        label.Measure(available);
        double height = Math.Min(room.Height, label.DesiredSize.Height);
        int rows = (int)Math.Round(height / single.Height);
        if (rows is < 2 or > 10) return text;

        var candidate = Balance(text, rows);
        if (candidate is null) return text;
        label.Text = candidate;
        label.Measure(unbounded);
        if (label.DesiredSize.Width > room.Width) return text;
        // A fallback face or a punctuation pair can change the line metrics.
        // Reject a further soft wrap, clipping, or any growth towards a neighbour.
        label.Measure(available);
        return label.DesiredSize.Height <= height ? candidate : text;
    }

    // Search only at grapheme boundaries. Prefer a nearby clause ending to
    // an exactly even split, without leaving a single glyph or a mark alone.
    private static string? Balance(string text, int rows)
    {
        var starts = StringInfo.ParseCombiningCharacters(text);
        int n = starts.Length;
        if (n < 2 * rows) return null;
        var letters = new int[n + 1];
        var cuts = new List<int> { 0 };
        for (int i = 0; i < n; i++)
        {
            char c = text[starts[i]];
            letters[i + 1] = letters[i] + (char.IsLetterOrDigit(text, starts[i]) ? 1 : 0);
            if (i == 0) continue;
            char before = text[starts[i - 1]];
            if ("，。、？！：；）】》〉」』”’…,.!?:;)]".Contains(c) ||
                "（【《〈「『“‘([".Contains(before) || char.IsWhiteSpace(c)) continue;
            // Keep Latin names and numbers together, including decimals.
            if (LayoutScriptDetection.IsHanIdeograph(c) || LayoutScriptDetection.IsHanIdeograph(before) ||
                char.IsWhiteSpace(before)) cuts.Add(i);
        }
        if (letters[n] < 2 * rows) return null;
        cuts.Add(n);

        double ideal = (double)n / rows;
        var previous = new int[rows + 1, n + 1];
        var cost = Enumerable.Repeat(double.PositiveInfinity, n + 1).ToArray();
        cost[0] = 0;
        for (int row = 1; row <= rows; row++)
        {
            var next = Enumerable.Repeat(double.PositiveInfinity, n + 1).ToArray();
            foreach (int end in cuts)
            {
                if (end == 0 || letters[n] - letters[end] < (rows - row) * 2) continue;
                double penalty = end == n || "，。、？！；：,!?;".Contains(text[starts[end - 1]]) ? 0 : 2;
                foreach (int start in cuts)
                {
                    if (start >= end) break;
                    if (!double.IsFinite(cost[start]) || letters[end] - letters[start] < 2) continue;
                    double error = end - start - ideal;
                    double score = cost[start] + error * error + penalty;
                    if (score >= next[end]) continue;
                    previous[row, end] = start;
                    next[end] = score;
                }
            }
            cost = next;
        }
        if (!double.IsFinite(cost[n])) return null;
        var lines = new string[rows];
        int until = n;
        for (int row = rows; row > 0; row--)
        {
            int from = previous[row, until];
            lines[row - 1] = text[starts[from]..(until == n ? text.Length : starts[until])];
            until = from;
        }
        return string.Join('\n', lines);
    }
}
