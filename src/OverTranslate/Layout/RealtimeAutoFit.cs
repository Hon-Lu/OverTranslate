using System.Windows;

namespace OverTranslate.Layout;

/// <summary>
/// Separates a run of overlapping labels along one axis. Each label can use the spare
/// space inside its own backing, while its ink must stay anchored to its source row.
/// All distances have the same units. Transpose the rectangles for a vertical stack.
/// </summary>
internal static class RealtimeAutoFit
{
    internal readonly record struct Item(
        Rect Ink, Rect Room, Rect Source, double MinimumScale, double MaxShift, bool AlignLeft, bool AlignTop);

    internal readonly record struct Placement(Rect Ink, double Scale);

    // In source order, placing each item as early as possible leaves the most
    // space for its successors. This gives a linear feasibility test at a given
    // scale, even when several rows have to move together.
    internal static Placement[]? Fit(Item[] items, double gap)
    {
        var answer = new Placement[items.Length];
        if (!Place(1))
        {
            double lo = 0, hi = 1;
            if (!Place(lo))
            {
                // Shrinking a centred label too far can pull it off a short
                // source at the screen edge. Look for a feasible middle
                // scale before giving up, without relaxing the anchor.
                const double step = 1.0 / 16;
                for (lo = 1 - step; lo > 0 && !Place(lo); lo -= step)
                    hi = lo;
                if (lo == 0) return null;
            }
            for (int i = 0; i < 9; i++)
            {
                double scale = (lo + hi) / 2;
                if (Place(scale)) lo = scale;
                else hi = scale;
            }
            Place(lo);
        }

        // Move back towards the original positions, with the next label
        // setting the latest possible start. Spend any remaining room on
        // type size, particularly where a long neighbour did all the shrinking.
        for (int i = items.Length - 1; i >= 0; i--)
        {
            var old = answer[i];
            var item = items[i];
            double end = i + 1 == items.Length ? item.Room.Right : answer[i + 1].Ink.Left - gap;
            if (TryPlace(item, old.Scale, old.Ink.Left, end, out var closer)) answer[i] = closer;
        }
        for (int i = 0; i < items.Length; i++)
        {
            var entry = items[i];
            double start = i == 0 ? entry.Room.Left : answer[i - 1].Ink.Right + gap;
            double end = i + 1 == items.Length ? entry.Room.Right : answer[i + 1].Ink.Left - gap;
            if (TryPlace(entry, 1, start, end, out var full))
            {
                answer[i] = full;
                continue;
            }
            double min = answer[i].Scale, max = 1;
            for (int k = 0; k < 7; k++)
            {
                double scale = (min + max) / 2;
                if (TryPlace(entry, scale, start, end, out var p))
                {
                    min = scale;
                    answer[i] = p;
                }
                else max = scale;
            }
        }
        return answer;

        bool Place(double scale)
        {
            double next = double.NegativeInfinity;
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                if (!TryPlace(item, Math.Max(item.MinimumScale, scale), next, double.PositiveInfinity,
                        out answer[i], earliest: true)) return false;
                next = answer[i].Ink.Right + gap;
            }
            return true;
        }
    }

    private static double Preferred(Item item, double width) =>
        item.Ink.Left + (item.AlignLeft ? 0 : (item.Ink.Width - width) / 2);

    private static bool TryPlace(Item item, double scale, double start, double end,
        out Placement result, bool earliest = false)
    {
        result = default;
        if (item.Room.IsEmpty) return false;
        double w = item.Ink.Width * scale, h = item.Ink.Height * scale;
        if (h > item.Room.Height) return false;

        double ideal = Preferred(item, w);
        double overlap = Math.Min(item.Source.Width, w) * .28;
        double lower = Math.Max(Math.Max(item.Room.Left, start),
            Math.Max(ideal - item.MaxShift, item.Source.Left + overlap - w));
        double upper = Math.Min(Math.Min(item.Room.Right, end) - w,
            Math.Min(ideal + item.MaxShift, item.Source.Right - overlap));
        if (lower > upper) return false;

        double x = earliest ? lower : Math.Clamp(ideal, lower, upper);
        double y = Math.Clamp(item.Ink.Top + (item.AlignTop ? 0 : (item.Ink.Height - h) / 2),
            item.Room.Top, Math.Max(item.Room.Top, item.Room.Bottom - h));
        if (Math.Min(y + h, item.Source.Bottom) - Math.Max(y, item.Source.Top) <
            .2 * Math.Min(h, item.Source.Height)) return false;

        result = new Placement(new Rect(x, y, w, h), scale);
        return true;
    }
}
