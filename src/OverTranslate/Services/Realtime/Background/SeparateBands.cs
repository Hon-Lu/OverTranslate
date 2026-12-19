using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

// Additional distant lines can push the global mask bounds beyond the
// support window. Split only where a complete visible band separates
// runs, never treating masked pixels in another line as evidence.
internal static class SeparateBands
{
    public static void Apply(ImageBuffer src, ImageBuffer mask, ImageBuffer dst, Rectangle b, CancellationToken token)
    {
        if (b.Width <= 96 || b.Height <= 96 || (long)b.Width * b.Height > 10_000_000) return;
        int top = b.Top, left = b.Right, right = b.Left, end = top;
        int budget = 64;
        for (int y = b.Top; y <= b.Bottom; y++)
        {
            if ((y & 127) == 0) token.ThrowIfCancellationRequested();
            bool done = y == b.Bottom;
            var row = done ? Span<byte>.Empty : mask.RowSpan(y).Slice(b.Left, b.Width);
            int start = row.IndexOfAnyExcept((byte)0);
            if (start < 0 && !done) continue;
            if ((done || y - end >= 20) && end > top)
            {
                var local = Rectangle.FromLTRB(left, top, right, end);
                if (local != b && local.Width >= 16 && local.Height >= 10 && Math.Min(local.Width, local.Height) <= 96)
                {
                    if (--budget < 0) return;
                    if (PartitionLine.TryRepair(src, mask, local, token, dst) == null)
                        StripBridge.Apply(src, mask, dst, local, token);
                }
                top = y; left = b.Right; right = b.Left;
            }
            if (done) break;
            left = Math.Min(left, b.Left + start);
            right = Math.Max(right, b.Left + row.LastIndexOfAnyExcept((byte)0) + 1);
            end = y + 1;
        }
    }
}
