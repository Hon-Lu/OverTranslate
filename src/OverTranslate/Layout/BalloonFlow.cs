using System.Windows;
using System.Windows.Media;
using OverTranslate.Services;

namespace OverTranslate.Layout;

/// <summary>One layout pass. Both halves of a joined balloon must agree on the same placement.</summary>
internal sealed class BalloonFlow
{
    private readonly Dictionary<Rect, AcrossInColumnsFit> _placed = [];

    internal AcrossInColumnsFit Place(TranslatedBlock block, IReadOnlyList<TranslatedBlock> blocks,
        CaptureBubbleBackdrop? page, Typeface face, double dpiX, double dpiY, double minimum,
        Rect limit, string? target, Func<TranslatedBlock, AcrossInColumnsFit> measure)
    {
        if (page is null || !page.HasPaper(block.Bounds) || limit.IsEmpty) return measure(block);
        if (_placed.TryGetValue(block.Bounds, out var fit)) return fit;
        BalloonLayout.Run Make(TranslatedBlock b) =>
            new(b.Bounds, measure(b), b.TranslatedText.Trim(), TextDirection.Of(b.TranslatedText.Trim(), target));

        // The repair, not proximity alone, confirms a pair. A hidden or
        // differently oriented neighbour still owns its original space.
        var first = Make(block);
        TranslatedBlock? peer = null;
        if (page.Partner(block.Bounds) is { } other)
        {
            peer = blocks.FirstOrDefault(b => b.Bounds == other);
            if (peer is null || peer.Hidden || peer.Tilt != null || peer.RunsAcross ||
                peer.LayoutIntent != block.LayoutIntent || string.IsNullOrWhiteSpace(peer.TranslatedText))
                return first.Fit;
        }

        var occupied = peer == null ? block.Bounds : Rect.Union(block.Bounds, peer.Bounds);
        var vicinity = Rect.Inflate(occupied, occupied.Width + 64, occupied.Height + 64);
        var obstacles = blocks.Where(b => b.Bounds != block.Bounds && b.Bounds != peer?.Bounds &&
            vicinity.IntersectsWith(b.Bounds)).Select(b => Rect.Inflate(b.Bounds, 2, 2)).ToArray();
        bool Paper(int x, int y)
        {
            if (!page.PaperPixel(x, y)) return false;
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
