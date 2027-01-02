using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

/// <summary>Repairs one captured frame, shared by every overlay patch in that refresh only.</summary>
internal static class RealtimeCpuBackground
{
    public static Bitmap Repair(Bitmap frame, IReadOnlyList<TranslatedBlock> blocks, CancellationToken token = default,
        RepairCoverage? coverage = null)
    {
        token.ThrowIfCancellationRequested();
        var regions = blocks.Where(b => !string.IsNullOrWhiteSpace(b.TranslatedText))
            .SelectMany(Regions).ToArray();
        if (regions.Length == 0) return (Bitmap)frame.Clone();
        using var bitmap = frame.Clone(new Rectangle(0, 0, frame.Width, frame.Height), PixelFormat.Format24bppRgb);
        using var source = ImageBuffer.Uninitialized(frame.Width, frame.Height, PixelType.U8C3);
        Transfer(bitmap, source, toImage: true);
        using var mask = CpuTextMask.Prepare(source, regions, token);
        InkGaps.Add(source, mask, blocks, token);
        using var repaired = CpuHoleRepair.Repair(source, mask, token);
        coverage?.Measure(mask, source, bitmap, blocks, repaired.Image);
        coverage?.FindTiltedPaper(bitmap, repaired.Image, blocks);
        Transfer(bitmap, repaired.Image, toImage: false);
        token.ThrowIfCancellationRequested();
        return (Bitmap)bitmap.Clone();
    }

    /// <summary>
    /// How far past its boxes the erase would take each block's ink, in <paramref name="frame"/>'s
    /// pixels — see <see cref="CpuTextMask.Overhang"/>: one entry per block, null for a block with
    /// nothing followed past its boxes, a tilted one, or one with no text.
    /// </summary>
    /// <remarks>
    /// <para>All of a window's blocks in one pass, as the erase takes them: the frame is converted
    /// once, and each line's room to its neighbours is measured against every other line the window
    /// draws, not only its own block's.</para>
    ///
    /// <para>Only the part of the frame the lines and their reach take up is converted. Converting it
    /// is not what this costs — a 1337 by 168 crop is half a millisecond to lock, copy and turn
    /// grey, against five to thirteen for the mask over it — the hats are; but there is no reason to convert picture no line is near.</para>
    /// </remarks>
    public static Rectangle?[] Overhang(Bitmap frame, IReadOnlyList<TranslatedBlock> blocks)
    {
        var reach = new Rectangle?[blocks.Count];
        var lines = new List<(int Block, System.Windows.Rect Row)>();
        for (int index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            if (block.Tilt is not null || string.IsNullOrWhiteSpace(block.TranslatedText)) continue;
            foreach (var row in block.SourceLineBounds is { Count: > 0 } rows ? rows : [block.Bounds])
                if (!row.IsEmpty && double.IsFinite(row.X + row.Y + row.Width + row.Height))
                    lines.Add((index, row));
        }
        if (lines.Count == 0) return reach;

        var union = lines.Select(line => line.Row).Aggregate(System.Windows.Rect.Union);
        int margin = CpuTextMask.FurthestReach + 2;
        var crop = Rectangle.Intersect(new Rectangle(0, 0, frame.Width, frame.Height), Rectangle.FromLTRB(
            (int)Math.Floor(union.Left) - margin, (int)Math.Floor(union.Top) - margin,
            (int)Math.Ceiling(union.Right) + margin, (int)Math.Ceiling(union.Bottom) + margin));
        if (crop.Width <= 0 || crop.Height <= 0) return reach;

        using var source = ImageBuffer.Uninitialized(crop.Width, crop.Height, PixelType.U8C3);
        Transfer(frame, crop, source);
        var regions = lines.Select(line => new CpuTextRegion(line.Row.X - crop.X, line.Row.Y - crop.Y,
            line.Row.Width, line.Row.Height, blocks[line.Block].RenderGlyphHeight)).ToArray();
        var followed = CpuTextMask.Overhang(source, regions);
        for (int index = 0; index < lines.Count; index++)
        {
            if (followed[index] is not { } line) continue;
            var placed = new Rectangle(line.X + crop.X, line.Y + crop.Y, line.Width, line.Height);
            int block = lines[index].Block;
            reach[block] = reach[block] is { } soFar ? Rectangle.Union(soFar, placed) : placed;
        }
        return reach;
    }

    // One build only. No locations or pixels are carried into the next frame.
    internal sealed class RepairCoverage
    {
        private readonly Dictionary<System.Windows.Rect, Rectangle> _outer = [];
        // Only drawn rows are repaired. Omitted rows still own their pixels.
        internal IReadOnlyList<TranslatedBlock>? Obstacles { get; init; }
        // Realtime clips one brush to these strips. A screenshot instead
        // creates a separate visual for each terminal dot, never for a strip.
        internal bool IncludeRowEdges { get; init; }
        private Dictionary<System.Windows.Rect, List<Rectangle>>? _ends;
        internal IReadOnlyList<Rectangle> Ends(System.Windows.Rect read) =>
            _ends is not null && _ends.TryGetValue(read, out var found) ? found : [];

        private readonly HashSet<System.Windows.Rect> _paper = [];
        private Dictionary<System.Windows.Rect, System.Windows.Rect>? _paired;
        private System.Windows.Rect[]? _reserved;
        private Dictionary<System.Windows.Rect, Size>? _rows;
        internal Size? RowRoom(System.Windows.Rect read) =>
            _rows != null && _rows.TryGetValue(read, out var room) ? room : null;
        internal bool RowPaper(System.Windows.Rect read) => RowRoom(read) is not null;

        internal Rectangle? Outer(System.Windows.Rect read) =>
            _outer.TryGetValue(read, out var found) ? found : null;

        internal bool Reserved(Rectangle extra)
        {
            var area = new System.Windows.Rect(extra.X, extra.Y, extra.Width, extra.Height);
            return _reserved is null || _reserved.Any(r => area.IntersectsWith(r));
        }

        private Dictionary<Ocr.TiltedText, TiltedPaper>? _tilted;
        internal TiltedPaper? Tilted(Ocr.TiltedText tilt) => _tilted?.GetValueOrDefault(tilt);

        // Only a layout pass needs the original and the finished repair side by side.
        // Refreshes simply crop the new repair through the same clip.
        internal void FindTiltedPaper(Bitmap original, ImageBuffer repaired, IReadOnlyList<TranslatedBlock> blocks)
        {
            BitmapData? raw = null;
            try
            {
                foreach (var block in blocks)
                {
                    if (block.Tilt is not { } tilt || string.IsNullOrWhiteSpace(block.TranslatedText)) continue;
                    raw ??= original.LockBits(new Rectangle(Point.Empty, original.Size),
                        ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                    if (TiltedPaper.Find(tilt, raw, repaired) is { } page)
                        (_tilted ??= [])[tilt] = page;
                }
            }
            finally
            {
                if (raw is not null) original.UnlockBits(raw);
            }
        }

        internal bool Paired(System.Windows.Rect read) => _paired?.ContainsKey(read) == true;
        internal System.Windows.Rect? Partner(System.Windows.Rect read) =>
            _paired != null && _paired.TryGetValue(read, out var other) ? other : null;
        internal bool Paper(System.Windows.Rect read) => _paper.Contains(read) || Paired(read);

        internal void Measure(ImageBuffer mask, ImageBuffer prepared, Bitmap original,
            IReadOnlyList<TranslatedBlock> blocks, ImageBuffer? finished = null)
        {
            BitmapData? raw = null;
            Dictionary<TranslatedBlock, TranslatedBlock>? neighbours = null;
            var frame = new Rectangle(Point.Empty, original.Size);
            try
            {
                foreach (var block in blocks)
                {
                    var read = block.Bounds;
                    if (read.IsEmpty || !double.IsFinite(read.X + read.Y + read.Width + read.Height) ||
                        read.Height < 10 || read.Width < 10 || read.Left < -1e6 || read.Top < -1e6 ||
                        read.Right > 1e6 || read.Bottom > 1e6 || block.Tilt is not null ||
                        string.IsNullOrWhiteSpace(block.TranslatedText)) continue;
                    var box = Rectangle.Intersect(frame, Rectangle.FromLTRB((int)Math.Floor(read.Left),
                        (int)Math.Floor(read.Top), (int)Math.Ceiling(read.Right), (int)Math.Ceiling(read.Bottom)));
                    if (box.Width < 10 || box.Height < 10) continue;
                    if (read.Height < 18 || box.Height < 18)
                    {
                        IncludeDescenders();
                        continue;
                    }
                    if (box.Width >= 48 && box.Height >= 30 && box.Width * (long)box.Height <= 350000 &&
                        finished != null && (HasCurvedSides(box, finished, frame, 10, out int paperWidth) ||
                            box.Width >= box.Height * 3 && HasCurvedSides(box, finished, frame, 4, out paperWidth)))
                    {
                        raw ??= original.LockBits(frame, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                        if (RecoveredRows(box, raw, finished, mask))
                            (_rows ??= [])[read] = block.SourceLineBounds is { Count: > 1 }
                                ? Size.Empty : SingleRowRoom(box, finished, frame, paperWidth);
                    }
                    if (box.Width >= 2 * box.Height)
                    {
                        var reach = Reach(mask, box, frame);
                        if (reach == box) continue;
                        var all = Obstacles ?? blocks;
                        if (Obstacles is null && Alone(block, reach, all)) _outer[read] = reach;
                        else if (reach.Bottom > box.Bottom) IncludeDescenders();
                        // Without room to extend a whole patch, cover only a
                        // confirmed end dot. Capture may hide a neighbour
                        // later, without asking for a new repair.
                        if (all.Count <= 1 || box.Height > 112 || block.SourceLineBounds is { Count: > 1 }) continue;
                        var line = new CpuTextRegion(read.X, read.Y, read.Width, read.Height, block.RenderGlyphHeight);
                        for (int step = -1; step <= 1; step += 2)
                        {
                            if (step < 0 ? reach.Left >= box.Left : reach.Right <= box.Right) continue;
                            if (CpuTextMask.CoveredDot(prepared, mask, line, step) is not { } dot) continue;
                            var span = Rectangle.Union(box, dot);
                            // Physical rectangles are half-open. Contact at an
                            // integer edge is safe; any pixel overlap is not.
                            if (all.Any(b => !ReferenceEquals(b, block) && !b.Bounds.IsEmpty &&
                                b.Bounds.Left < span.Right && b.Bounds.Right > span.Left &&
                                b.Bounds.Top < span.Bottom && b.Bounds.Bottom > span.Top)) continue;
                            _ends ??= [];
                            if (!_ends.TryGetValue(read, out var ends)) _ends[read] = ends = [];
                            ends.Add(dot);
                        }
                    }
                    else if (block.RenderGlyphHeight > 0 && box.Height >= 40 &&
                        box.Width * (long)box.Height <= 350000)
                    {
                        if (!PaperRoom(block, box, Obstacles ?? blocks, out var other)) continue;
                        raw ??= original.LockBits(frame, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                        if (!DirectPaper(box, raw, prepared, mask, other?.Bounds)) continue;
                        if (other is null) _paper.Add(read);
                        else if (!RealtimeHiddenText.NothingToTranslate(block.OriginalText))
                            (neighbours ??= new(ReferenceEqualityComparer.Instance))[block] = other;
                    }
                    void IncludeDescenders()
                    {
                        if (!IncludeRowEdges || finished is null || block.ReadAs == RealtimeBlockMode.Subtitle) return;
                        if (RealtimeRowEdges.Repaired(prepared, finished, box, block, Obstacles ?? blocks) is { } parts)
                            (_ends ??= [])[read] = parts;
                    }
                }

                // Both columns must have independently erased their ink on
                // this frame. A missing, omitted or third neighbour vetoes it.
                if (neighbours is not null)
                    foreach (var (block, peer) in neighbours)
                        if (neighbours.TryGetValue(peer, out var back) && ReferenceEquals(back, block))
                            (_paired ??= [])[block.Bounds] = peer.Bounds;
                if (_paired is not null)
                    _reserved = [.. (Obstacles ?? blocks).Select(b => b.Bounds)];
            }
            finally
            {
                if (raw is not null) original.UnlockBits(raw);
            }
        }

        // Connected balloons can have overlapping OCR margins. Capture
        // reuses its repair after the number filter changes, so neither
        // column may be a piece the filter can later remove.
        private static bool PaperRoom(TranslatedBlock block, Rectangle box,
            IReadOnlyList<TranslatedBlock> blocks, out TranslatedBlock? neighbour)
        {
            var room = Rectangle.Inflate(box, 12, 12);
            var area = new System.Windows.Rect(room.X, room.Y, room.Width, room.Height);
            neighbour = null;
            foreach (var other in blocks)
            {
                if (ReferenceEquals(block, other) || !area.IntersectsWith(other.Bounds)) continue;
                if (neighbour is not null || block.Hidden || block.RunsAcross ||
                    block.SourceLineBounds is { Count: > 1 })
                    return false;
                var overlap = System.Windows.Rect.Intersect(block.Bounds, other.Bounds);
                if (!overlap.IsEmpty && overlap.Width * overlap.Height * 3 > block.Bounds.Width * block.Bounds.Height)
                    return false;
                neighbour = other;
            }
            return true;
        }

        private static bool Alone(TranslatedBlock block, Rectangle patch, IReadOnlyList<TranslatedBlock> blocks)
        {
            var area = new System.Windows.Rect(patch.X, patch.Y, patch.Width, patch.Height);
            foreach (var other in blocks)
                if (!ReferenceEquals(block, other) && area.IntersectsWith(other.Bounds)) return false;
            return true;
        }

        // Only expand a horizontal patch when the computed mask actually spills.
        private static Rectangle Reach(ImageBuffer mask, Rectangle box, Rectangle frame)
        {
            var area = Rectangle.Intersect(frame,
                Rectangle.Inflate(box, CpuTextMask.FurthestReach, CpuTextMask.FurthestReach));
            int left = box.Left, top = box.Top, right = box.Right, bottom = box.Bottom;
            for (int y = area.Top; y < area.Bottom; y++)
            {
                var row = mask.RowSpan(y).Slice(area.X, area.Width);
                int first = row.IndexOfAnyExcept((byte)0);
                if (first < 0) continue;
                left = Math.Min(left, area.Left + first);
                right = Math.Max(right, area.Left + row.LastIndexOfAnyExcept((byte)0) + 1);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y + 1);
            }
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        // A white panel, menu or ruled text box should keep its normal
        // background. Look for two curved walls outside the repaired rows.
        private static unsafe bool HasCurvedSides(Rectangle box, ImageBuffer prepared, Rectangle frame,
            int divisions, out int span)
        {
            span = frame.Width;
            int reach = Math.Clamp(box.Width / 2, 40, 192);
            for (int direction = -1; direction <= 1; direction += 2)
            {
                int min = int.MaxValue, max = int.MinValue, hits = 0;
                int start = direction < 0 ? box.Left : box.Right - 1;
                for (int row = 1; row <= 9; row++)
                {
                    // A short line can be near the equator of a large balloon,
                    // where the two sides look straight within the row itself.
                    int y = box.Top + box.Height / 2 + (row - 5) * box.Height / divisions;
                    if ((uint)y >= frame.Height) continue;
                    byte* p = prepared.Row<byte>(y);
                    for (int gap = -box.Width / 6; gap <= reach; gap++)
                    {
                        int x = start + direction * gap;
                        if ((uint)x >= frame.Width) break;
                        if (p[x * 3 + 1] >= 145) continue;
                        hits++;
                        if (row is >= 4 and <= 6) span = Math.Min(span, box.Width + 2 * (gap - 5));
                        min = Math.Min(min, gap);
                        max = Math.Max(max, gap);
                        break;
                    }
                }
                if (hits < 6 || max - min < 3) return false;
            }
            return true;
        }

        // Measure the space above and below a single row, on both sides
        // of its centre. No top or bottom wall means no invitation to wrap.
        private static Size SingleRowRoom(Rectangle box, ImageBuffer paper, Rectangle frame, int span)
        {
            if (span < box.Width || span == frame.Width) return Size.Empty;
            int middle = box.Top + box.Height / 2;
            int half = Math.Min(256, Math.Min(middle, frame.Height - middle - 1));
            int height = half;
            for (int direction = -1; direction <= 1; direction += 2)
            {
                int y = 1;
                for (; y <= half; y++)
                {
                    var row = paper.RowSpan(middle + direction * y);
                    if (row[(box.Left + box.Width / 3) * 3 + 1] < 145 ||
                        row[(box.Right - box.Width / 3) * 3 + 1] < 145) break;
                }
                if (y > half) return Size.Empty;
                height = Math.Min(height, y - 4);
            }
            return new Size(span, Math.Max(0, height * 2));
        }

        // Several horizontal lines can use different erase methods. Confirm
        // the combined result, including the space between them, on the final
        // repair. A coloured illustration or unchanged white window is not paper.
        private static unsafe bool RecoveredRows(Rectangle box, BitmapData raw, ImageBuffer finished, ImageBuffer mask)
        {
            int samples = 0, white = 0, clear = 0, lifted = 0;
            for (int y = box.Top; y < box.Bottom; y += 2)
            {
                byte* before = (byte*)raw.Scan0 + (long)y * raw.Stride;
                byte* after = finished.Row<byte>(y);
                for (int x = box.Left * 3; x < box.Right * 3; x += 6)
                {
                    samples++;
                    if (before[x] >= 235 && before[x + 1] >= 235 && before[x + 2] >= 235) white++;
                    if (after[x] < 225 || after[x + 1] < 225 || after[x + 2] < 225) continue;
                    clear++;
                    if (before[x + 1] < 106) lifted++;
                }
            }
            if (white * 5 < samples * 3 || lifted * 100 < samples * 2) return false;
            if (clear * 100 >= samples * 96) return true;

            // The OCR group includes the four corners of the bounding box.
            // On a tight oval the corners are outside the balloon, even
            // when every letter was directly removed on white paper.
            if (clear * 4 < samples * 3) return false;
            var middle = Rectangle.Inflate(box, -box.Width / 6, -box.Height / 6);
            for (int y = box.Top; y < box.Bottom; y++)
            {
                if (mask.RowSpan(y).Slice(box.Left, box.Width).IndexOfAnyExcept((byte)0) >= 0) return false;
                if (y < middle.Top || y >= middle.Bottom) continue;
                if (finished.RowSpan(y).Slice(middle.Left * 3, middle.Width * 3).IndexOfAnyInRange((byte)0, (byte)210) >= 0)
                    return false;
            }
            return true;
        }

        // Require evidence of a direct repair of dark ink on light paper. A
        // general inpaint, an unchanged page and a coloured illustration do
        // not establish that the underlying paper was actually recovered.
        private static unsafe bool DirectPaper(Rectangle box, BitmapData raw, ImageBuffer prepared,
            ImageBuffer mask, System.Windows.Rect? neighbour)
        {
            // In a pair, look for white paper in the input as well. Ink
            // removed inside the shared margin cannot vouch for either side.
            int samples = 0, paper = 0, lifted = 0, white = 0;
            for (int y = box.Top; y < box.Bottom; y++)
            {
                if (mask.RowSpan(y).Slice(box.Left, box.Width).IndexOfAnyExcept((byte)0) >= 0) return false;
                if ((y - box.Top) % 2 != 0) continue;
                byte* before = (byte*)raw.Scan0 + (long)y * raw.Stride;
                byte* now = prepared.Row<byte>(y);
                for (int x = box.Left * 3; x < box.Right * 3; x += 6)
                {
                    samples++;
                    if (now[x] < 183 || now[x + 1] < 211 || now[x + 2] < 211) continue;
                    paper++;
                    if (neighbour is not null && before[x] >= 240 && before[x + 1] >= 240 && before[x + 2] >= 240)
                        white++;
                    if (before[x + 1] < 106 && neighbour?.Contains(x / 3, y) != true) lifted++;
                }
            }
            return paper * 3 >= samples * 2 && lifted * 100 >= samples &&
                (neighbour is null || white * 5 >= samples * 3);
        }
    }

    // A group off a tilted card is erased inside its lines' own quadrilaterals only: its upright
    // boxes reach off the card and into the comments either side — see Ocr.TiltedText.
    private static IEnumerable<CpuTextRegion> Regions(TranslatedBlock block)
    {
        var within = block.Tilt?.EraseQuads;
        var rows = block.SourceLineBounds is { Count: > 0 } lines ? lines : [block.Bounds];
        int cells = IsCellColumn(block, rows) ? rows.Count : 0;
        return rows.Select((r, i) => new CpuTextRegion(r.X, r.Y, r.Width, r.Height, block.RenderGlyphHeight, within)
        {
            ColumnCells = i == 0 ? cells : 0,
            BalloonRow = block.IsSpeechBalloon && rows.Count > 1 && !block.Hidden && !block.Untranslated &&
                !block.FollowedMotion && block.Tilt is null,
        });
    }

    // VerticalColumnGrouping subdivides a single upright column for layout.
    // Never combine actual neighbouring lines, columns, or tilted quads.
    private static bool IsCellColumn(TranslatedBlock block, IReadOnlyList<System.Windows.Rect> rows)
    {
        if (rows.Count is < 3 or > 25 || block.Tilt is not null || block.RunsAcross ||
            block.RenderGlyphHeight is not (>= 12 and <= 110)) return false;
        var box = block.Bounds;
        double glyph = block.RenderGlyphHeight.Value, pitch = box.Height / rows.Count;
        if (box.Width > 2 * glyph || box.Height < 2 * box.Width || Math.Round(box.Height / glyph) != rows.Count)
            return false;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Left != box.Left || row.Width != box.Width || row.Height != pitch ||
                row.Top != box.Top + i * box.Height / rows.Count) return false;
        }
        return true;
    }

    internal static unsafe void Transfer(Bitmap frame, Rectangle crop, ImageBuffer image)
    {
        var data = frame.LockBits(crop, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int bytes = crop.Width * 3;
            for (int y = 0; y < crop.Height; y++)
                Buffer.MemoryCopy((byte*)IntPtr.Add(data.Scan0, y * data.Stride), image.Row(y), bytes, bytes);
        }
        finally { frame.UnlockBits(data); }
    }

    private static unsafe void Transfer(Bitmap bitmap, ImageBuffer image, bool toImage)
    {
        var bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(bounds, toImage ? ImageLockMode.ReadOnly : ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            int bytes = bitmap.Width * 3;
            for (int y = 0; y < bounds.Height; y++)
            {
                byte* pixels = (byte*)IntPtr.Add(data.Scan0, y * data.Stride);
                if (toImage) Buffer.MemoryCopy(pixels, image.Row(y), bytes, bytes);
                else Buffer.MemoryCopy(image.Row(y), pixels, bytes, bytes);
            }
        }
        finally { bitmap.UnlockBits(data); }
    }
}
