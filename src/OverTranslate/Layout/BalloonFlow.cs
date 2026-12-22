using System.Windows;
using System.Windows.Media;
using OverTranslate.Services;

namespace OverTranslate.Layout;

/// <summary>One layout pass. Both halves of a joined balloon must agree on the same placement.</summary>
internal sealed class BalloonFlow
{
    private readonly Dictionary<Rect, AcrossInColumnsFit> _placed = [];

    // A horizontal caption embedded in a vertical page may have several rows
    // of room of its own. Don't expand its centre line into another column.
    internal static bool CrossesColumn(TranslatedBlock line, IReadOnlyList<TranslatedBlock> blocks, double width)
    {
        if (!line.RunsAcross || width <= line.Bounds.Width) return false;
        double midX = line.Bounds.X + line.Bounds.Width / 2;
        double midY = line.Bounds.Y + line.Bounds.Height / 2;
        return blocks.Any(b => !b.RunsAcross && b.Bounds.Top < midY && b.Bounds.Bottom > midY &&
            ((b.Bounds.Right <= line.Bounds.Left && b.Bounds.Right > midX - width / 2) ||
             (b.Bounds.Left >= line.Bounds.Right && b.Bounds.Left < midX + width / 2)));
    }

    internal AcrossInColumnsFit Place(TranslatedBlock block, IReadOnlyList<TranslatedBlock> blocks,
        CaptureBubbleBackdrop? page, Typeface face, double dpiX, double dpiY, double minimum,
        Rect limit, string? target, Func<TranslatedBlock, AcrossInColumnsFit> measure)
    {
        if (limit.IsEmpty) return measure(block);
        if (_placed.TryGetValue(block.Bounds, out var fit)) return fit;
        bool onPaper = page?.HasPaper(block.Bounds) == true;
        BalloonLayout.Run Make(TranslatedBlock b) =>
            new(b.Bounds, measure(b), b.TranslatedText.Trim(), TextDirection.Of(b.TranslatedText.Trim(), target));

        var first = Make(block);
        TranslatedBlock? peer = null;
        if (onPaper)
        {
            if (page!.Partner(block.Bounds) is { } other)
            {
                peer = blocks.FirstOrDefault(b => b.Bounds == other);
                if (peer is null || !Compatible(peer)) return first.Fit;
            }
        }
        else
        {
            // A plate or comparison copy has no usable paper map. Overlapping OCR
            // boxes can still put two English lines on top of one another. Allow
            // only a unique, mutual overlap to share placement, never a background.
            peer = Overlap(block);
            if (block.Hidden || peer is null || !Compatible(peer) || page?.HasPaper(peer.Bounds) == true ||
                !ReferenceEquals(Overlap(peer), block)) return first.Fit;
        }

        bool Compatible(TranslatedBlock b) => !b.Hidden && b.Tilt == null && !b.RunsAcross &&
            b.LayoutIntent == block.LayoutIntent && !string.IsNullOrWhiteSpace(b.TranslatedText);

        TranslatedBlock? Overlap(TranslatedBlock source)
        {
            TranslatedBlock? found = null;
            foreach (var other in blocks)
            {
                if (ReferenceEquals(source, other)) continue;
                var shared = Rect.Intersect(source.Bounds, other.Bounds);
                if (shared.IsEmpty || shared.Width <= 0 || shared.Height <= 0) continue;
                if (found != null || shared.Width * shared.Height * 3 > source.Bounds.Width * source.Bounds.Height)
                    return null;
                found = other;
            }
            return found;
        }

        var occupied = peer == null ? block.Bounds : Rect.Union(block.Bounds, peer.Bounds);
        var vicinity = Rect.Inflate(occupied, occupied.Width + 64, occupied.Height + 64);
        var obstacles = blocks.Where(b => b.Bounds != block.Bounds && b.Bounds != peer?.Bounds &&
            vicinity.IntersectsWith(b.Bounds)).Select(b => Rect.Inflate(b.Bounds, 2, 2)).ToArray();
        // Without a contour, keep the ink near its source instead of resolving
        // a clash by pushing both paragraphs out towards the illustration.
        var margin = Rect.Inflate(occupied, 4, 4);
        bool Paper(int x, int y)
        {
            if (onPaper ? !page!.PaperPixel(x, y) : !margin.Contains(x, y)) return false;
            foreach (var box in obstacles)
                if (box.Contains(x, y)) return false;
            return true;
        }

        if (peer is null)
            BalloonLayout.TrySingle(first, face, dpiX, dpiY, minimum, limit, Paper, out fit);
        else
        {
            var second = Make(peer);
            BalloonLayout.TryPair(first, second, face, dpiX, dpiY, minimum, limit, Paper, out fit, out var peerFit);
            _placed[peer.Bounds] = peerFit;
        }
        return fit;
    }
}
