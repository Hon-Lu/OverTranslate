using System.Windows;
using OverTranslate.Services.Ocr.Manga;
using static OverTranslate.Services.Realtime.RealtimeTextOrientation;

namespace OverTranslate.Services.Realtime;

/// <summary>Choose a reader from detected lines, before grouping turns a stack of rows into a tall box.</summary>
internal static class RealtimeOrientation
{
    // Use the gate's boxes when it already looked at this frame. On a changed
    // picture without a gate, a bounded detection is enough to choose a reader.
    // A busy detector is not evidence for either direction.
    internal static async Task<RealtimeTextOrientation?> ResolveAsync(
        RealtimeTextOrientation preference, RealtimeTextOrientation previous, bool confirming,
        IReadOnlyList<Rect>? detected, Func<Task<IReadOnlyList<Rect>?>> detect, double scale = 1)
    {
        if (preference != Auto) return preference;
        if (confirming) return previous;
        var lines = detected ?? await detect();
        return lines is null ? null : Choose(lines, previous, scale);
    }

    internal static int ProbeSize(int width, int height)
    {
        int side = Math.Max(width, height);
        return Math.Min(side, Math.Clamp(RealtimeDetectorSize.RoundToStride(side / 2), 480, 960));
    }

    internal static RealtimeTextOrientation Choose(IReadOnlyList<Rect> boxes, RealtimeTextOrientation previous,
        double scale = 1)
    {
        // Keep one or two glyphs, rules and small stray detections from
        // overturning a page. The vertical reader also keeps horizontal
        // captions, so give a group of columns a chance beside a wide title.
        double down = 0, across = 0;
        double leftmostRight = double.PositiveInfinity, rightmostLeft = double.NegativeInfinity;
        double longestColumn = 0;
        foreach (var box in boxes.Distinct())
        {
            double length = Math.Max(box.Width, box.Height);
            double thickness = Math.Min(box.Width, box.Height);
            if (!double.IsFinite(length) || thickness < 6 || thickness * scale < 2 || length < 20 ||
                length < MangaLineGeometry.LongLine * thickness) continue;
            if (box.Height > box.Width)
            {
                down += length;
                leftmostRight = Math.Min(leftmostRight, box.Right);
                rightmostLeft = Math.Max(rightmostLeft, box.Left);
                longestColumn = Math.Max(longestColumn, length / thickness);
            }
            else across += length;
        }

        // Stacked fragments or two detections of one short word are not
        // independent columns. One column alone needs a stronger aspect ratio.
        if (leftmostRight <= rightmostLeft && down >= across * .55 ||
            longestColumn >= 2.5 && down > across * 1.25) return Vertical;
        if (across > down * 1.25) return Horizontal;
        return previous == Vertical ? Vertical : Horizontal;
    }
}
