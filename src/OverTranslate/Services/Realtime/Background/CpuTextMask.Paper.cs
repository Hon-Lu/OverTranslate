using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

internal static partial class CpuTextMask
{
    // Work on the private BGR copy only. The luminance image is fixed for the entire
    // pass, so a preceding repair cannot turn a neighbouring outline into paper.
    private static bool TryColumn(ImageBuffer source, ImageBuffer gray, Rectangle box,
        double glyph, ImageBuffer mask)
    {
        var marks = SideMarks(source, gray, box, glyph);
        return (box.Width <= 2.4 * glyph && box.Height > 2 * glyph &&
                TryIsland(marks, source, gray, box, glyph, mask, rimOnly: true)) ||
            TryPaper(marks, source, gray, box, glyph) ||
            TryEnclosed(marks, source, gray, box, glyph) ||
            TryIsland(marks, source, gray, box, glyph, mask) ||
            TryScreen(source, gray, box, glyph) ||
            TryKeyline(gray, box, glyph, mask);
    }

    // A thin outline can be closer to a horizontal caption than its mask's halo.
    // Accept only a flat, light fill enclosed on all four sides, with a complete
    // strip of untouched paper between the type and the frame. Never copy a
    // colour across a textured or illustrated panel.
    private static bool TryFramedRow(ImageBuffer source, ImageBuffer gray, CpuTextRegion line)
    {
        if (line.X < 0 || line.Y < 1 || line.X + line.Width >= gray.Width ||
            line.Y + line.Height >= gray.Height) return false;
        int left = (int)Math.Floor(line.X), right = (int)Math.Ceiling(line.X + line.Width);
        int top = (int)Math.Floor(line.Y) - 1, bottom = (int)Math.Ceiling(line.Y + line.Height);
        int reach = (int)Math.Ceiling(line.Height / 2);
        if (left < reach || right > gray.Width - reach || top < 0 || bottom >= gray.Height) return false;

        var sample = source.RowSpan(top).Slice(3 * ((left + right) / 2), 3);
        if (sample[0] < 200 || sample[1] < 200 || sample[2] < 200) return false;
        int start = left + reach, width = right - left - 2 * reach;
        if (!Rule(top - 1, -1) || !Rule(bottom + 1, 1)) return false;

        int insideLeft = left, insideRight = right;
        for (int y = top; y <= bottom; y++)
        {
            var row = gray.RowSpan(y);
            int a = AfterStroke(row, left - reach, 1);
            int b = AfterStroke(row, right + reach - 1, -1);
            if (a < 0 || b < 0) return false;
            insideLeft = Math.Max(insideLeft, a);
            insideRight = Math.Min(insideRight, b + 1);
        }

        int plain = 0, ink = 0, written = 0;
        for (int y = top; y <= bottom; y++)
        {
            int runs = 0, length = 0;
            var row = source.RowSpan(y);
            for (int x = insideLeft; x < insideRight; x++)
            {
                var pixel = row.Slice(3 * x, 3);
                if (pixel.SequenceEqual(sample))
                {
                    plain++;
                    length = 0;
                    continue;
                }
                if (x < insideLeft + 2 || x >= insideRight - 2 || y == top || y == bottom ||
                    Math.Abs(pixel[0] - pixel[1]) > 26 || Math.Abs(pixel[1] - pixel[2]) > 26) return false;
                if (++length > line.Height * 1.25) return false;
                if (length == 1) runs++;
                if (pixel[1] < 120) ink++;
            }
            if (runs >= 4) written++;
        }
        int area = (bottom - top + 1) * (insideRight - insideLeft);
        if (plain < area * .5 || ink < area * .04 || written < line.Height * .4) return false;

        int clearLeft = SkipIndicator(insideLeft + 2, 1);
        int clearRight = SkipIndicator(insideRight - 3, -1);
        for (int y = top + 1; y < bottom; y++)
        {
            var pixels = source.RowSpan(y);
            for (int x = clearLeft; x <= clearRight; x++)
                sample.CopyTo(pixels.Slice(3 * x, 3));
        }
        return true;

        // A small, vertically centred indicator next to the frame may be
        // included in the detection. Keep it if a clear column separates it
        // from the caption. A full-height letter or low punctuation stays in.
        int SkipIndicator(int edge, int step)
        {
            byte paper = gray.RowSpan(top)[edge];
            bool found = false;
            for (int i = 0; i < reach; i++)
            {
                int x = edge + step * i;
                bool blank = true;
                for (int y = top + 1; y < bottom; y++)
                {
                    if (gray.RowSpan(y)[x] == paper) continue;
                    if (Math.Abs(2 * y - top - bottom) > line.Height * .36) return edge;
                    blank = false;
                }
                if (blank && found) return x;
                if (!blank) found = true;
            }
            return edge;
        }

        bool Rule(int y, int step)
        {
            // A thin line surrounded by flat light paper can enclose a
            // slightly different fill. Keep the ordinary mask on dark panels.
            for (int i = 0; i < reach && (uint)y < (uint)gray.Height; i++, y += step)
            {
                if (gray.RowSpan(y).Slice(start, width).IndexOfAnyInRange((byte)120, byte.MaxValue) >= 0) continue;
                for (int j = 0; j < reach / 2; j++)
                {
                    y += step;
                    if ((uint)y >= (uint)gray.Height) break;
                    var outer = gray.RowSpan(y).Slice(start, width);
                    if (outer[0] >= 200 && outer.IndexOfAnyExcept(outer[0]) < 0) return true;
                }
                return false;
            }
            return false;
        }

        int AfterStroke(ReadOnlySpan<byte> row, int x, int step)
        {
            int limit = x + step * (reach + reach / 2);
            while (x != limit && row[x] >= 120) x += step;
            while (x != limit && row[x] < 200) x += step;
            return x == limit ? -1 : x;
        }
    }

    // A horizontal line on clean paper, separated from a darker panel by a narrow white
    // gap. Growing the ordinary mask over that gap gives the panel a path into the type.
    // Require the gap, the wide transition beyond it and clean margins on all other sides.
    // Only the isolated ink is cleared. Neither the separator nor the panel is repainted.
    private static bool TryRuledPaper(ImageBuffer source, ImageBuffer gray, Rectangle box, CpuTextRegion line)
    {
        if (line.Within is not null || line.Height is < 12 or > 108 || line.Width < 4 * line.Height ||
            box.Width * (long)box.Height > 400_000 || box.Top == 0 || box.Bottom >= gray.Height) return false;

        if (TryPanelBelowArc(source, gray, box) || TryFramedRow(source, gray, line)) return true;

        int bottom = (int)Math.Floor(line.Y + line.Height);
        int limit = Math.Min(gray.Height - 1, bottom + Math.Clamp((int)(line.Height * .28), 4, 18));
        int edge = 0;
        bool divider = false;
        for (int y = Math.Max(box.Top + 4, bottom - 2); y <= limit; y++)
        {
            var row = gray.RowSpan(y).Slice(box.Left, box.Width);
            int paper = 0, shade = 0, run = 0, longest = 0;
            foreach (byte v in row)
            {
                if (v >= 242) paper++;
                if (v < 226)
                {
                    shade++;
                    longest = Math.Max(longest, ++run);
                }
                else run = 0;
            }
            if (paper >= box.Width * .98)
            {
                edge = y + 1;
                continue;
            }
            // The tops of a second row of capitals can cover most of one scanline,
            // but leave gaps between letters. Require a continuous section of rule.
            if (edge > 0 && y <= edge + 1 && shade > box.Width * .55 &&
                longest >= Math.Max(line.Height * 1.25, box.Width * .15))
            {
                divider = true;
                break;
            }
            if (y >= limit || y > edge + 1) edge = 0;
        }
        if (!divider || edge - box.Top < line.Height * .8) return false;

        int dark = 0, white = 0, rows = 0, brokenRows = 0;
        for (int y = box.Top; y < edge; y++)
        {
            var row = gray.RowSpan(y).Slice(box.Left, box.Width);
            var pixels = source.RowSpan(y).Slice(box.Left * 3, box.Width * 3);
            int count = 0, runs = 0, length = 0;
            for (int x = 0; x < row.Length; x++)
            {
                int v = row[x];
                if (v < 210 && (y < box.Top + 2 || y >= edge - 2 || x < 2 || x >= row.Length - 2)) return false;
                if (Math.Abs(pixels[3 * x] - v) > 8 || Math.Abs(pixels[3 * x + 2] - v) > 8) return false;
                if (v >= 250) white++;
                if (v >= 105)
                {
                    length = 0;
                    continue;
                }
                if (++length > line.Height * 1.25) return false;
                if (length == 1) runs++;
                count++;
            }
            if (runs >= 4) brokenRows++;
            if (count > box.Width * .58) return false;
            if (count > box.Width * .03) rows++;
            dark += count;
        }
        int area = box.Width * (edge - box.Top);
        if (rows < line.Height * .38 || brokenRows < line.Height * .24 ||
            dark < area * .04 || white < area * .51) return false;

        for (int y = box.Top + 1; y < edge - 1; y++)
        {
            var row = gray.RowSpan(y);
            var pixels = source.RowSpan(y);
            for (int x = box.Left + 1; x < box.Right - 1; x++)
                if (row[x] < 250) pixels[3 * x] = pixels[3 * x + 1] = pixels[3 * x + 2] = 255;
        }
        return true;
    }

    // Keep detached, repeating colour marks beside a neutral printed
    // column. A coloured glyph in the column belongs to the text.
    private static unsafe Rectangle SideMarks(ImageBuffer source, ImageBuffer gray, Rectangle box,
        double glyph)
    {
        if (glyph < 14 || glyph > 96 || box.Width > 3.2 * glyph || box.Height < glyph * 3 ||
            box.Width >= box.Height || box.Height > 650) return Rectangle.Empty;
        Rectangle a = box;
        a.Inflate((int)(glyph * .45), (int)(glyph * .4));
        a.Intersect(new Rectangle(Point.Empty, gray.Size));
        int w = a.Width, h = a.Height;
        int lx = w, rx = -1, lo = h, hi = -1, color = 0;
        Span<int> hits = stackalloc int[h];
        hits.Clear();
        for (int y = 0; y < h; y++)
        {
            var row = source.Row(y + a.Top) + a.Left * 3;
            for (int x = 0; x < w; x++)
            {
                var c = row + 3 * x;
                if (Math.Max(c[0], Math.Max(c[1], c[2])) - Math.Min(c[0], Math.Min(c[1], c[2])) < 36) continue;
                color++; hits[y]++;
                lx = Math.Min(lx, x); rx = Math.Max(rx, x);
                if (rx - lx > glyph * .50) return Rectangle.Empty;
                lo = Math.Min(lo, y); hi = y;
            }
        }
        if (color < glyph * .6 || hi - lo < glyph * .46 || hi - lo > glyph * 2 || rx - lx < 2) return Rectangle.Empty;
        int groups = 0;
        for (int y = lo; y <= hi; y++) if (hits[y] != 0 && (y == lo || hits[y - 1] == 0)) groups++;
        if (groups < 2)
        {
            // Blurred marks may touch at a single pixel between lobes.
            int lobes = 0;
            for (int y = lo; y <= hi; y++)
                if (hits[y] >= 3 && (y == lo || hits[y - 1] < 3) && y < hi && hits[y + 1] >= 3) lobes++;
            if (lobes < 3) return Rectangle.Empty;
        }
        int x0 = box.Left - a.Left, x1 = box.Right - a.Left;
        int y0 = box.Top - a.Top, y1 = box.Bottom - a.Top;
        if (lo < y0 || hi >= y1) return Rectangle.Empty;
        int mark = (lx + rx) / 2;
        bool east = mark > (x0 + x1) / 2;
        if (Math.Abs(mark - (x0 + x1) / 2) < glyph * .35) return Rectangle.Empty;
        int xlo = east ? x0 : Math.Max(x0, rx + 2), xhi = east ? Math.Min(x1, lx - 1) : x1;
        if (xhi - xlo < glyph * .73) return Rectangle.Empty;
        int left = w, right = -1, first = h, last = -1, dark = 0;
        for (int y = y0; y < y1; y++)
        {
            var row = gray.Row(a.Top + y) + a.Left;
            for (int x = xlo; x < xhi; x++)
            {
                if (row[x] > 100 || Math.Abs(x - (x0 + x1) / 2) > glyph * .58) continue;
                first = Math.Min(first, y); last = y;
                left = Math.Min(left, x); right = Math.Max(right, x); dark++;
            }
        }
        if (last - first < box.Height * .68 || dark < box.Height * glyph * .045 ||
            Math.Abs(mark - (left + right) / 2) < glyph * .56) return Rectangle.Empty;
        // Marks touch neither the ink nor a coloured neighbouring stroke.
        return Rectangle.FromLTRB(lx + a.Left - 1, lo + a.Top - 1, rx + a.Left + 2, hi + a.Top + 2);
    }
    // Treat equal cells as one only on demonstrably plain paper. An outline
    // entering the first or last cell can then be traced to the outside of
    // the column. For coloured or textured pages keep the per-cell masks.
    private static unsafe bool TryCellPaper(ImageBuffer source, ImageBuffer gray, Rectangle box, double glyph)
    {
        if (box.Width < 18 || box.Height < 28 || box.Width * (long)box.Height > 350000) return false;
        Span<int> tones = stackalloc int[8];
        tones.Clear();
        for (int y = box.Top; y < box.Bottom; y++)
        {
            byte* row = source.Row(y);
            for (int x = 3 * box.Left; x < 3 * box.Right; x += 3)
            {
                byte tone = row[x];
                if (tone != row[x + 1] || tone != row[x + 2]) return false;
                if (tone >= 248) tones[tone - 248]++;
            }
        }
        for (int i = 0; i < tones.Length; i++)
            if (tones[i] * 5 >= box.Width * box.Height * 3)
                return TryPaper(Rectangle.Empty, source, gray, box, glyph, (byte)(248 + i));
        return false;
    }

    // On scaled pages grey fringes can connect several consecutive glyphs.
    // Require a narrow, ink-dense stack with a break in the dark strokes at
    // every expected character boundary. A continuous ruling is still protected.
    private static bool StackedInk(ImageBuffer gray, Rectangle box, double glyph, int dark)
    {
        if (box.Width < glyph * .55 || box.Width > glyph * 1.5 || box.Height > glyph * 6 ||
            dark * 8 < box.Width * box.Height) return false;
        int count = (int)Math.Round(box.Height / glyph);
        double pitch = (double)box.Height / count;
        for (int i = 1; i < count; i++)
        {
            int first = (int)Math.Ceiling((i - .17) * pitch);
            int last = (int)Math.Floor((i + .17) * pitch);
            int y = first;
            while (y <= last && gray.RowSpan(box.Top + y).Slice(box.X, box.Width)
                .IndexOfAnyInRange((byte)0, (byte)172) >= 0) y++;
            if (y > last) return false;
        }
        return true;
    }

    // A bubble outline often crosses the padded OCR corners. Preserve ink connected to
    // the outside of the box, including the antialias fringe. Erase only detached ink.
    // Only the exclusive, per-refresh BGR scratch buffer may be written here.
    private static unsafe bool TryPaper(Rectangle accent, ImageBuffer source, ImageBuffer gray, Rectangle box,
        double glyph, byte paperTone = 255)
    {
        if (glyph < 12 || box.Width < 18 || box.Height < 28 || box.Height < box.Width * .95 ||
            box.Width > 10 * glyph || box.Height > 25 * glyph || box.Width * (long)box.Height > 350000) return false;
        bool negative;
        byte tone;
        for (int step = 3; ; step = 1)
        {
            int count = 0, paper = 0, black = 0, mist = 0, deep = 0, sum = 0, sum2 = 0;
            for (int y = box.Top + step / 2; y < box.Bottom; y += step)
            {
                byte* row = gray.Row<byte>(y);
                byte* rgb = source.Row<byte>(y);
                for (int x = box.Left + step / 2; x < box.Right; x += step)
                {
                    if (!accent.IsEmpty && accent.Contains(x, y)) continue;
                    if (Math.Abs(rgb[3 * x] - rgb[3 * x + 1]) > 8 || Math.Abs(rgb[3 * x + 2] - rgb[3 * x + 1]) > 8) return false;
                    int t = row[x];
                    count++;
                    if (t < 30) { deep++; sum += t; sum2 += t * t; }
                    if (t >= 248) paper++;
                    else if (t < 100) black++;
                    else if (t >= 205) mist++;
                }
            }
            negative = deep > count * .64 && paper > count * .018 && black - deep < count * .055 &&
                (long)deep * sum2 - (long)sum * sum <= 9L * deep * deep;
            if (!negative && (paper < count * .62 || black < count * .015)) return false;
            if (negative || mist <= count * .115)
            {
                tone = negative ? (byte)((sum + deep / 2) / deep) : paperTone;
                break;
            }
            // A one-pixel change in the OCR box can align the 3px grid with the
            // scan's pale dots. Confirm this veto at full resolution before
            // handing a white balloon and its contour to the general inpaint.
            if (step == 1) return false;
        }
        if (!negative && IsLightKeyline(gray, box)) return false;
        int margin = Math.Clamp((int)(glyph * .29), 5, 14);
        Rectangle outer = box;
        outer.Inflate(margin, margin);
        outer.Intersect(new Rectangle(Point.Empty, gray.Size));
        int w = outer.Width, h = outer.Height;
        // States 0 paper, 1 unvisited, 2 protected, 3 text. A padded zero border
        // lets each component visit eight neighbours without crossing a scanline.
        int stride = w + 2;
        using var marks = new ImageBuffer(stride, h + 2, PixelType.U8C1);
        stride = marks.Stride;
        byte* p = marks.Row<byte>(0);
        using var stack = ImageBuffer.Uninitialized(w, h, PixelType.F32C1);
        int* queue = (int*)stack.Row<byte>(0);
        for (int y = 0; y < h; y++)
        {
            byte* src = gray.Row<byte>(y + outer.Y) + outer.X;
            byte* dst = p + (y + 1) * stride + 1;
            for (int x = 0; x < w; x++) dst[x] = (byte)((negative ? src[x] > tone + 35 : src[x] < 220) ? 1 : 0);
        }
        int ink = 0, minX = w, maxX = 0, minY = h, maxY = 0;
        int left = box.Left - outer.Left, top = box.Top - outer.Top;
        int right = left + box.Width, bottom = top + box.Height;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int first = (y + 1) * stride + x + 1;
                if (p[first] != 1) continue;
                queue[0] = first;
                p[first] = 2;
                int end = 1, l = x, r = x, b = y, inner = 0, dark = 0;
                for (int j = 0; j < end; j++)
                {
                    int pos = queue[j];
                    int yy = pos / stride - 1, xx = pos % stride - 1;
                    l = Math.Min(l, xx); r = Math.Max(r, xx); b = Math.Max(b, yy);
                    if (xx >= left && xx < right && yy >= top && yy < bottom)
                    {
                        inner++;
                        if (negative ? gray.Row<byte>(outer.Y + yy)[outer.X + xx] > 100 : gray.Row<byte>(outer.Y + yy)[outer.X + xx] < 173) dark++;
                    }
                    for (int k = pos - stride; k <= pos + stride; k += stride)
                        for (int i = k - 1; i <= k + 1; i++)
                            if (p[i] == 1) { p[i] = 2; queue[end++] = i; }
                }
                if (inner == 0 || l == 0 || r == w - 1 || b == h - 1 || y == 0 || dark == 0 ||
                    r - l > 2.2 * glyph || inner * 4 < end * 3) continue;
                if (b - y > 2.6 * glyph && (negative || inner != end ||
                    !StackedInk(gray, new Rectangle(outer.X + l, outer.Y + y, r - l + 1, b - y + 1), glyph, dark)))
                    continue;
                ink += dark;
                minX = Math.Min(minX, l); maxX = Math.Max(maxX, r);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, b);
                for (int j = 0; j < end; j++) p[queue[j]] = 3;
            }
        if (ink < box.Width * box.Height * .021 || maxY - minY < box.Height * .25 ||
            minX > left + box.Width * .65 || maxX < left + box.Width * .35) return false;
        // Reject a border that enters the heart of the text, for instance a drawing
        // crossing a glyph. Uncertain ink goes through the ordinary repair.
        int central = 0, foot = 0;
        if (!negative && box.Width > 3 * glyph)
            for (int u = left; u < right; u++)
                if (p[(bottom - 1) * stride + u + 1] == 2) foot++;
        for (int y = top + box.Height / 6; y < bottom - box.Height / 6; y++)
            for (int x = left + box.Width / 6; x < right - box.Width / 6; x++)
            {
                if (p[(y + 1) * stride + x + 1] != 2) continue;
                if (y > bottom - box.Height / 4 && foot > glyph && foot > box.Width * .24) continue;
                if (++central > 5) return false;
            }
        for (int y = Math.Max(0, minY - 2); y <= Math.Min(h - 1, maxY + 2); y++)
        {
            byte* row = source.Row<byte>(outer.Y + y) + 3 * outer.X;
            for (int x = Math.Max(0, minX - 2); x <= Math.Min(w - 1, maxX + 2); x++)
            {
                int pos = (y + 1) * stride + x + 1;
                if (p[pos] == 2) continue;
                if (p[pos] != 3)
                {
                    if (row[3 * x] == tone && row[3 * x + 1] == tone && row[3 * x + 2] == tone) continue;
                    bool near = false;
                    for (int v = Math.Max(0, y - 2); v <= Math.Min(h - 1, y + 2) && !near; v++)
                        for (int u = Math.Max(0, x - 2); u <= Math.Min(w - 1, x + 2); u++)
                            if (p[(v + 1) * stride + u + 1] == 3) { near = true; break; }
                    if (!near) continue;
                }
                if (!accent.IsEmpty && accent.Contains(x + outer.X, y + outer.Y)) continue;
                row[3 * x] = row[3 * x + 1] = row[3 * x + 2] = tone;
            }
        }
        return true;
    }

    // Tight columns and wide rows can both include the sides of the bubble.
    // Accept rows only on bright neutral paper with a distinct outline.
    private static unsafe bool TryEnclosed(Rectangle accent, ImageBuffer source, ImageBuffer gray, Rectangle box, double glyph)
    {
        bool horizontal = box.Width >= 1.5 * box.Height;
        if (horizontal)
        {
            if (glyph is not (>= 12 and <= 96) || box.Width > 24 * glyph || box.Width < 2.5 * glyph ||
                box.Height > 5 * glyph || box.Height > 140 || box.Width * (long)box.Height > 180000) return false;
        }
        else
        {
            if (glyph < 12 || box.Width < 18 || box.Height < 28 || box.Height < box.Width * .95 ||
                box.Width > 10 * glyph || box.Height > 25 * glyph || box.Width * (long)box.Height > 350000) return false;
            if (box.Width > glyph * 3.55 || box.Height < glyph * 1.65 || box.Height > 680) return false;
        }
        int margin = Math.Clamp((int)(glyph * 1.10), 12, 48);
        Rectangle outer = box;
        outer.Inflate(margin, margin);
        outer.Intersect(new Rectangle(Point.Empty, gray.Size));
        if (horizontal && !HasRowSides(gray, outer, box, glyph)) return false;

        // Use the dominant *colour* of the paper. A white fallback would
        // bleach warm scan paper and leave a visible box on a tinted balloon.
        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        int count = 0, mode = 0;
        for (int y = box.Top + 1; y < box.Bottom; y += 2)
        {
            byte* row = gray.Row(y);
            for (int x = box.Left + 1; x < box.Right; x += 2)
            {
                int value = row[x];
                if (++histogram[value] > histogram[mode]) mode = value;
                count++;
            }
        }
        if (horizontal ? mode < 248 : mode > 52 && mode < 177) return false;
        bool negative = mode < 128;
        int peak = 0, contrast = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            if (Math.Abs(i - mode) <= 5) peak += histogram[i];
            if (negative ? i > 167 : i < 90) contrast += histogram[i];
        }
        if (peak < count * .38 || contrast < count * .012) return false;
        if (!negative && IsLightKeyline(gray, box)) return false;
        // A noisy scan spreads one colour over nearby bins. Retain the
        // original narrow sample for flat colour, including clipped white.
        int narrow = 0;
        for (int i = Math.Max(0, mode - 2); i <= Math.Min(255, mode + 2); i++) narrow += histogram[i];
        int tolerance = 2;
        if (narrow < count * .34 || 2 * histogram[mode] < peak)
        {
            tolerance = 3;
            if (mode >= 6 && mode <= 249)
            {
                int best = mode, support = 0;
                for (int candidate = mode - 3; candidate <= mode + 3; candidate++)
                {
                    int votes = 0;
                    for (int i = candidate - 3; i <= candidate + 3; i++) votes += histogram[i];
                    if (votes > support || (votes == support && Math.Abs(candidate - mode) < Math.Abs(best - mode)))
                    {
                        support = votes;
                        best = candidate;
                    }
                }
                mode = best;
            }
        }
        int blue = 0, green = 0, red = 0, samples = 0, unstable = 0;
        for (int y = box.Top + 1; y < box.Bottom; y += 2)
        {
            byte* row = gray.Row(y);
            byte* rgb = source.Row(y);
            for (int x = box.Left + 1; x < box.Right; x += 2)
            {
                if (Math.Abs(row[x] - mode) > tolerance) continue;
                int b = rgb[3 * x], g = rgb[3 * x + 1], r = rgb[3 * x + 2];
                if (samples > 0 && (Math.Abs(b * samples - blue) > 8 * samples ||
                    Math.Abs(g * samples - green) > 8 * samples || Math.Abs(r * samples - red) > 8 * samples)) unstable++;
                blue += b; green += g; red += r; samples++;
            }
        }
        if (samples < count * .34 || unstable > samples * .03) return false;
        blue = (blue + samples / 2) / samples;
        green = (green + samples / 2) / samples;
        red = (red + samples / 2) / samples;
        if (horizontal && Math.Min(red, Math.Min(green, blue)) < 245) return false;
        if (mode == 255 && Math.Min(red, Math.Min(green, blue)) >= 254) blue = green = red = 255;
        int tone = mode;
        int w = outer.Width, h = outer.Height;
        // States 0 paper, 1 unvisited, 2 protected, 3 text. A padded zero border
        // lets each component visit eight neighbours without crossing a scanline.
        int stride = w + 2;
        using var marks = new ImageBuffer(stride, h + 2, PixelType.U8C1);
        stride = marks.Stride;
        byte* p = marks.Row<byte>(0);
        using var stack = ImageBuffer.Uninitialized(w, h, PixelType.F32C1);
        int* queue = (int*)stack.Row<byte>(0);
        for (int y = 0; y < h; y++)
        {
            byte* src = gray.Row<byte>(y + outer.Y) + outer.X;
            byte* dst = p + (y + 1) * stride + 1;
            for (int x = 0; x < w; x++) dst[x] = (byte)((negative ? src[x] > tone + 35 : src[x] < tone - 35) ? 1 : 0);
        }
        int ink = 0, minX = w, maxX = 0, minY = h, maxY = 0;
        int left = box.Left - outer.Left, top = box.Top - outer.Top;
        int right = left + box.Width, bottom = top + box.Height;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int first = (y + 1) * stride + x + 1;
                if (p[first] != 1) continue;
                queue[0] = first;
                p[first] = 2;
                int end = 1, l = x, r = x, b = y, inner = 0, dark = 0;
                for (int j = 0; j < end; j++)
                {
                    int pos = queue[j];
                    int yy = pos / stride - 1, xx = pos % stride - 1;
                    l = Math.Min(l, xx); r = Math.Max(r, xx); b = Math.Max(b, yy);
                    if (xx >= left && xx < right && yy >= top && yy < bottom)
                    {
                        inner++;
                        if (negative ? gray.Row<byte>(outer.Y + yy)[outer.X + xx] > 100 : gray.Row<byte>(outer.Y + yy)[outer.X + xx] < tone - 72) dark++;
                    }
                    for (int k = pos - stride; k <= pos + stride; k += stride)
                        for (int i = k - 1; i <= k + 1; i++)
                            if (p[i] == 1) { p[i] = 2; queue[end++] = i; }
                }
                if (inner == 0 || l == 0 || r == w - 1 || b == h - 1 || y == 0 || dark == 0 ||
                    l < left - 14 || r >= right + 14 || y < top - 14 || b >= bottom + 14 ||
                    r - l > 2.2 * glyph || b - y > 2.6 * glyph || inner * 2 < end) continue;
                ink += dark;
                minX = Math.Min(minX, l); maxX = Math.Max(maxX, r);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, b);
                for (int j = 0; j < end; j++) p[queue[j]] = 3;
            }
        if (ink < box.Width * box.Height * .021 || maxY - minY < (horizontal ? .4 * glyph : box.Height * .25) ||
            minX > left + box.Width * .65 || maxX < left + box.Width * .35) return false;
        // Reject a border that enters the heart of the text, for instance a drawing
        // crossing a glyph. Uncertain ink goes through the ordinary repair.
        // A bracket or a narrow stroke can touch the contour. Follow the
        // connected paper around the text with four-neighbour connectivity,
        // complementary to the eight-neighbour ink walk above. Convex chords
        // of this interior give a conservative lower bound on the bubble.
        int center = ((minY + maxY) / 2 + 1) * stride + (minX + maxX) / 2 + 1;
        if (p[center] == 2 || h > 1100) return false;
        int length = 1;
        queue[0] = center;
        p[center] |= 4;
        Span<int> west = stackalloc int[h], east = stackalloc int[h];
        west.Fill(w);
        east.Fill(-1);
        int y0 = h, y1 = -1, clean = 0, uncertain = 0, fringe = 0;
        for (int j = 0; j < length; j++)
        {
            int pos = queue[j], y = pos / stride - 1, x = pos % stride - 1;
            west[y] = Math.Min(west[y], x);
            east[y] = Math.Max(east[y], x);
            y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
            if (p[pos] == 4)
            {
                clean++;
                if (Math.Abs(gray.Row(outer.Y + y)[outer.X + x] - mode) > 12)
                {
                    uncertain++;
                    // Ignore the single-pixel antialias fringe in a second,
                    // stricter test for a uniform interior. The low bits hold
                    // the original component class throughout this walk.
                    if (((p[pos - 1] | p[pos + 1] | p[pos - stride] | p[pos + stride]) & 3) != 0) fringe++;
                }
            }
            for (int d = 0; d < 4; d++)
            {
                int next = pos + (d == 0 ? -1 : d == 1 ? 1 : d == 2 ? -stride : stride);
                if (p[next] >= 4 || p[next] == 2 || (d == 0 && x == 0) || (d == 1 && x == w - 1)
                    || (d == 2 && y == 0) || (d == 3 && y == h - 1)) continue;
                p[next] |= 4;
                queue[length++] = next;
            }
        }
        if (length < box.Width * box.Height * .41 || clean < length * .49 ||
            uncertain > clean * .20 || y1 - y0 < box.Height * .55) return false;
        bool blurred = uncertain > clean * .095;
        if (blurred && uncertain - fringe > clean * .035) return false;
        // A white keyline above a screen may form a closed island too.
        // The outside of a true balloon has an ink contour, not just a
        // drop in brightness. Require both walls to show opposite polarity.
        int walls = 0, contrastWalls = 0;
        for (int y = y0; y <= y1; y++)
        {
            if (west[y] == 0 || east[y] == w - 1) continue;
            walls++;
            var row = gray.Row(outer.Y + y) + outer.X;
            bool l = false, r = false;
            for (int d = 1; d <= 3; d++)
            {
                if (west[y] >= d && (negative ? row[west[y] - d] > 185 : row[west[y] - d] < 65)) l = true;
                if (east[y] + d < w && (negative ? row[east[y] + d] > 185 : row[east[y] + d] < 65)) r = true;
            }
            if (l && r) contrastWalls++;
        }
        bool enclosed = walls >= (y1 - y0) * .61 && contrastWalls >= walls * .63;
        if (!enclosed || (blurred && contrastWalls < walls * .80)) return false;
        if (horizontal && !CurvedOutline(gray, outer, west, east, y0, y1, glyph)) return false;
        {
            Span<int> chain = stackalloc int[h];
            Stretch(west, chain, y0, y1, 1);
            Stretch(east, chain, y0, y1, -1);
        }
        int merged = 0, deepMerge = 0;
        // A neighbouring line can enter the padding. Only follow a side
        // protrusion at the height of the detached ink in this row.
        int lowInk = minY - (int)(glyph * .20), highInk = maxY + (int)(glyph * .20);
        int inset = Math.Max(2, (int)Math.Round(glyph * .14));
        int allowance = (int)(glyph * (horizontal ? 1.4 : .21));
        int innerLeft = minX - allowance, innerRight = maxX + allowance;
        // On soft edges the contour may meet a glyph a pixel past the
        // detection box. Still reject any protrusion cut by the expanded
        // bounds. The contour itself must remain strictly outside the hull.
        int slack = blurred ? 2 : 0;
        int xMin = Math.Max(0, left - slack), xMax = Math.Min(w, right + slack);
        int yMin = Math.Max(0, top - slack), yMax = Math.Min(h, bottom + slack);
        for (int y = yMin; y < yMax; y++)
            for (int x = xMin; x < xMax; x++)
            {
                int pos = (y + 1) * stride + x + 1;
                if (p[pos] != 2) continue;
                if (horizontal && (y < lowInk || y > highInk)) continue;
                if (x <= west[y] || x >= east[y] || x < innerLeft || x > innerRight) continue;
                // Only small protrusions. A drawn head or an inset can also
                // interrupt the bubble. Never amputate it at a box edge.
                if (++merged > Math.Min(ink * .68, glyph * glyph * .72) || x == xMin || x == xMax - 1 || y == yMin || y == yMax - 1)
                    return false;
                if (y >= y0 + inset && y <= y1 - inset && x >= innerLeft && x <= innerRight &&
                    x > Math.Max(west[y - inset], west[y + inset]) + inset &&
                    x < Math.Min(east[y - inset], east[y + inset]) - inset) deepMerge++;
                p[pos] = 11;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
        if (horizontal && deepMerge >= 3)
        {
            CompleteRowEnd(gray, outer, west, 1, minY, maxY, glyph, marks, left, ref minX);
            CompleteRowEnd(gray, outer, east, -1, minY, maxY, glyph, marks, right - 1, ref maxX);
        }
        // Do not shave the crests of a scalloped contour. Merged ink
        // should extend well into the column, not just touch the hull.
        for (int i = 0; i < w * h; i++)
        {
            int pos = (i / w + 1) * stride + i % w + 1;
            if (p[pos] == 3) p[pos] = 2;
            if (p[pos] == 11 && deepMerge < 3) p[pos] = 2;
        }
        for (int i = 0; i < length; i++) p[queue[i]] &= 3;
        for (int y = yMin; y < yMax; y++)
            for (int x = xMin; x < xMax; x++) p[(y + 1) * stride + x + 1] &= 3;

        for (int y = Math.Max(0, minY - 2); y <= Math.Min(h - 1, maxY + 2); y++)
        {
            byte* row = source.Row<byte>(outer.Y + y) + 3 * outer.X;
            for (int x = Math.Max(0, minX - 2); x <= Math.Min(w - 1, maxX + 2); x++)
            {
                int pos = (y + 1) * stride + x + 1;
                if (p[pos] == 2) continue;
                if (p[pos] != 3)
                {
                    if (row[3 * x] == blue && row[3 * x + 1] == green && row[3 * x + 2] == red) continue;
                    bool near = false;
                    for (int v = Math.Max(0, y - 2); v <= Math.Min(h - 1, y + 2) && !near; v++)
                        for (int u = Math.Max(0, x - 2); u <= Math.Min(w - 1, x + 2); u++)
                            if (p[(v + 1) * stride + u + 1] == 3) { near = true; break; }
                    if (!near) continue;
                }
                if (!accent.IsEmpty && accent.Contains(x + outer.X, y + outer.Y)) continue;
                row[3 * x] = (byte)blue; row[3 * x + 1] = (byte)green; row[3 * x + 2] = (byte)red;
            }
        }
        return true;
    }

    // A flood fill covers the line plus two glyphs of context. Avoid that
    // work on ordinary light documents. Wider margins within a loose box
    // can contain both sides even when neither extends outside the box.
    private static bool HasRowSides(ImageBuffer gray, Rectangle outer, Rectangle box, double glyph)
    {
        int inset = Math.Clamp(box.Height - (int)(1.4 * glyph), 0, box.Width / 4);
        int need = Math.Max(3, box.Height / 7), previousLeft = -10, previousRight = -10;
        int minLeft = outer.Width, maxLeft = 0, minRight = outer.Width, maxRight = 0;
        for (int y = outer.Top; y < outer.Bottom; y += 3)
        {
            var row = gray.RowSpan(y);
            int left = row[outer.Left..(box.Left + inset)].IndexOfAnyInRange((byte)0, (byte)80);
            var end = row[(box.Right - inset)..outer.Right];
            int right = end.LastIndexOfAnyInRange((byte)0, (byte)80);
            if (left > 0 && right >= 0 && right < end.Length - 1 &&
                Math.Abs(previousLeft - left) <= 5 && Math.Abs(previousRight - right) <= 5)
            {
                minLeft = Math.Min(minLeft, left); maxLeft = Math.Max(maxLeft, left);
                minRight = Math.Min(minRight, right); maxRight = Math.Max(maxRight, right);
                if (--need <= 0 && maxLeft - minLeft >= 2 && maxRight - minRight >= 2) return true;
            }
            previousLeft = left; previousRight = right;
        }
        return false;
    }

    // A plain UI plate, an outlined caption and a balloon can all have two
    // dark sides. The balloon bends, with lighter pixels beyond the contour.
    private static bool CurvedOutline(ImageBuffer gray, Rectangle outer, ReadOnlySpan<int> west,
        ReadOnlySpan<int> east, int top, int bottom, double glyph)
    {
        int gap = Math.Clamp((int)(glyph * .35), 6, 16);
        int minLeft = outer.Width, maxLeft = 0, minRight = outer.Width, maxRight = 0, pairs = 0;
        for (int y = top; y <= bottom; y++)
        {
            int left = west[y], right = east[y];
            if (left < gap || right + gap >= outer.Width) continue;
            var row = gray.RowSpan(outer.Top + y).Slice(outer.Left, outer.Width);
            if (row[left - gap] < 120 || row[right + gap] < 120) continue;
            minLeft = Math.Min(minLeft, left); maxLeft = Math.Max(maxLeft, left);
            minRight = Math.Min(minRight, right); maxRight = Math.Max(maxRight, right);
            pairs++;
        }
        return pairs >= (bottom - top) * .22 && maxLeft - minLeft >= 3 && maxRight - minRight >= 3;
    }

    // A glyph touching the curve can pull a chord several pixels into the paper.
    // Infer the missing interior from the still visible outer stroke at that height.
    private static void CompleteRowEnd(ImageBuffer gray, Rectangle outer, ReadOnlySpan<int> side,
        int inward, int top, int bottom, double glyph, ImageBuffer marks, int limit, ref int bound)
    {
        int reach = Math.Clamp((int)(glyph * .5), 7, 20);
        int from = Math.Max(0, top - reach);
        int to = Math.Min(outer.Height - 1, bottom + reach);
        Span<int> widths = stackalloc int[outer.Height];
        Span<int> start = stackalloc int[outer.Height];
        int n = 0;
        for (int y = from; y <= to; y++)
        {
            var row = gray.RowSpan(outer.Y + y).Slice(outer.X, outer.Width);
            int x = side[y] - inward * reach;
            start[y] = -1;
            if ((uint)side[y] >= outer.Width || (uint)x >= outer.Width || row[x] < 138) continue;
            int threshold = row[x] / 2 + 8;
            while (x != side[y] && row[x] >= threshold) x += inward;
            if (x == side[y]) continue;
            start[y] = x;
            if ((y >= top && y <= bottom) || row[side[y]] < 220) continue;
            int width = 1;
            while (x + inward * width != side[y] && row[x + inward * width] < 128) width++;
            if (width <= reach * .7) widths[n++] = width;
        }
        if (n < reach / 2) return;
        widths[..n].Sort();
        // Samples above and below the glyph cut the curve at an angle and
        // overestimate its thickness. Use a low quantile, not the shortest run.
        int size = widths[n / 8];
        for (int y = top; y <= bottom; y++)
        {
            if (start[y] < 0) continue;
            int x = start[y] + inward * (size - 1);
            int shift = inward * (side[y] - x);
            if (shift <= 0 || shift > reach * .6 || (x - limit) * inward < 0) continue;
            // Extend only an already confirmed protrusion (11) on this scanline.
            int edge = side[y];
            var line = marks.RowSpan(y + 1).Slice(1, outer.Width);
            int first = Math.Max(0, Math.Min(edge + inward, edge + inward * reach));
            int last = Math.Min(outer.Width - 1, Math.Max(edge + inward, edge + inward * reach));
            if (first > last || !line[first..(last + 1)].Contains((byte)11)) continue;
            var row = gray.RowSpan(outer.Y + y).Slice(outer.X, outer.Width);
            if (shift > 1 && row[x + 2 * inward] >= 180) x += inward;
            for (int u = edge; u != x; u -= inward)
            {
                if (line[u] != 2) continue;
                line[u] = 11;
                if ((u - bound) * inward < 0) bound = u;
            }
        }
    }
}
