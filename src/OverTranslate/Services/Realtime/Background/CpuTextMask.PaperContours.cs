using System.Drawing;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

internal static partial class CpuTextMask
{
    private static void Stretch(Span<int> edge, Span<int> chain, int lo, int hi, int sign)
    {
        int n = 0;
        for (int y = lo; y <= hi; y++)
        {
            while (n >= 2)
            {
                int i = chain[n - 2], j = chain[n - 1];
                if (sign * ((edge[j] - edge[i]) * (y - j) - (edge[y] - edge[j]) * (j - i)) < 0) break;
                n--;
            }
            chain[n++] = y;
        }
        for (int k = 1; k < n; k++)
        {
            int i = chain[k - 1], j = chain[k];
            for (int y = i + 1; y < j; y++)
                edge[y] = (edge[i] * (j - y) + edge[j] * (y - i) + (j - i) / 2) / (j - i);
        }
    }

    // Faint curves across a paper column can be lost even when only
    // the ink and its antialiased fringe are painted. Look for a thin
    // ridge on both sides, with the same curvature and tone. Paint only
    // inside the original stroke repair and only with support in the gap.
    private static unsafe void ContinueRidges(ImageBuffer source, ImageBuffer gray,
        Rectangle a, Span<int> left, Span<int> right, int top, int last, int tone, double glyph, byte* m, int step)
    {
        int radius = (int)Math.Round(glyph * .48);
        int reach = (int)Math.Round(glyph * .95);
        if (tone < 190 || radius < 8 || reach - radius < 5 || a.Width < 2 * reach + 5) return;
        int middle = (left[(top + last) / 2] + right[(top + last) / 2]) / 2;
        if (middle - reach < 1 || middle + reach >= a.Width - 1) return;
        int Ridge(int x, int y)
        {
            if (y < top + 4 || y > last - 4) return 0;
            int c = gray.Row(a.Y + y)[a.X + x];
            if (tone - c < 7 || tone - c > 58) return 0;
            int high = gray.Row(a.Y + y - 4)[a.X + x], low = gray.Row(a.Y + y + 4)[a.X + x];
            if (Math.Min(high, low) - c < 6 || Math.Min(high, low) < tone - 10) return 0;
            if (gray.Row(a.Y + y - 1)[a.X + x] < c || gray.Row(a.Y + y + 1)[a.X + x] < c) return 0;
            return tone - c;
        }
        int Find(int x, int y, int range)
        {
            for (int d = 0; d <= range; d++)
            {
                if (Ridge(x, y - d) > 0) return y - d;
                if (d != 0 && Ridge(x, y + d) > 0) return y + d;
            }
            return -1;
        }
        Span<int> samples = stackalloc int[120];
        for (int pass = 0; pass < 3; pass++)
        {
            radius = (int)Math.Round(glyph * (.49 + .07 * pass));
            int l = middle - radius, r = middle + radius;
            if (reach - radius < 5) break;
            for (int y = top + 6; y < last - 5; y++)
            {
                if (left[y] >= middle - reach || right[y] <= middle + reach || Ridge(l, y) == 0) continue;
                int yr = Find(r, y, 3);
                if (yr < 0 || Math.Abs(Ridge(l, y) - Ridge(r, yr)) > 14) continue;
                int outerL = Find(middle - reach, y, reach - radius);
                int outerR = Find(middle + reach, yr, reach - radius);
                if (outerL < 0 || outerR < 0 || Math.Abs(outerL - y + yr - outerR) > 3) continue;
                double curve = (outerL + outerR - y - yr) * .5 / (reach * reach - radius * radius);
                double slope = (yr - y) * .5 / radius;
                if (Math.Abs(curve) * reach > .64) continue;
                double Y(int dx) => (y + yr) * .5 + curve * (dx * dx - radius * radius) + slope * dx;
                int n = 0, w = 0, e = 0;
                double offset = 0;
                for (int d = -reach; d <= reach; d++)
                {
                    if (Math.Abs(d) < radius) continue;
                    double estimate = Y(d);
                    int v = Find(middle + d, (int)Math.Round(estimate), 1);
                    if (v < 0 || Math.Abs(v - estimate) > 1.25) continue;
                    samples[n++] = Ridge(middle + d, v);
                    if (d < 0) w++; else e++;
                    offset += v - estimate;
                }
                if (Math.Min(w, e) < (reach - radius + 1) * .76) continue;
                var values = samples[..n]; values.Sort();
                int dark = values[n / 2];
                if (values[n * 4 / 5] - values[n / 5] > Math.Max(8, dark * .5)) continue;
                double shift = offset / n;
                int matches = 0, changed = 0, empty = 0;
                for (int d = -radius + 1; d < radius; d++)
                {
                    int x = middle + d, v = (int)Math.Round(Y(d) + shift);
                    if (v < top + 4 || v > last - 4) continue;
                    if ((m[(v + 1) * step + 1 + x] & 16) != 0) { matches = -1000; break; }
                    if ((m[(v + 1) * step + 1 + x] & 8) != 0) changed++;
                    int val = tone - gray.Row(v + a.Y)[x + a.X];
                    if (val < dark * .30) empty++;
                    if (val >= dark * .55 && val <= dark * 1.55) matches++;
                }
                if (matches < Math.Max(3, radius * .28) || changed < 4 || empty > radius * .56) continue;
                for (int d = -radius; d <= radius; d++)
                {
                    int x = middle + d;
                    double actual = Y(d) + shift;
                    for (int j = (int)Math.Floor(actual) - 2; j <= actual + 2; j++)
                    {
                        if (j < top || j > last || x <= left[j] || x >= right[j] ||
                            (m[(j + 1) * step + 1 + x] & 8) == 0) continue;
                        int amount = (int)Math.Round(dark * Math.Max(0, 1 - Math.Abs(actual - j) * .45));
                        if (amount < 1) continue;
                        m[(j + 1) * step + 1 + x] |= 16;
                        var rgb = source.Row(a.Y + j) + 3 * (a.X + x);
                        for (int k = 0; k < 3; k++) rgb[k] = (byte)Math.Max(0, rgb[k] - amount);
                    }
                }
                y += 5;
            }
        }
    }

    // Look for a single closed paper surface, even when the border is
    // faint or missing. A glow follows individual strokes and its silhouette
    // repeatedly narrows between characters. Never infer a wall from the OCR box.
    private static unsafe bool TryIsland(Rectangle accent, ImageBuffer source, ImageBuffer gray, Rectangle box, double glyph,
        ImageBuffer mask, bool rimOnly = false)
    {
        if (glyph < 12 || glyph > 110 || box.Width < 16 || box.Width > glyph * 3.6 ||
            box.Height < Math.Max(box.Width, 2 * glyph) || box.Height > 640) return false;
        if (rimOnly)
        {
            // Only pre-empt the paper detector for flat surroundings.
            int y = box.Y + box.Height / 2;
            int sideMargin = (int)glyph;
            if (box.Left < sideMargin || box.Right >= gray.Width - sideMargin) return false;
            var sample = gray.Row(y);
            int shade = sample[box.Left - sideMargin];
            if (shade >= 195 || Math.Abs(shade - sample[box.Right + sideMargin]) > 13) return false;
        }
        Span<int> bins = stackalloc int[256];
        bins.Clear();
        int count = 0;
        for (int y = box.Top; y < box.Bottom; y += 2)
            for (int x = box.Left; x < box.Right; x += 2)
            {
                bins[gray.Row(y)[x]]++;
                count++;
            }
        int mode = 0, peak = 0, votes = 0;
        for (int i = 0; i < 262; i++)
        {
            if (i < 256) votes += bins[i];
            if (i >= 11) votes -= bins[i - 11];
            if (votes > peak) { mode = i - 5; peak = votes; }
        }
        if (rimOnly && mode < 244) return false;
        if (peak < count * .20 || mode is > 70 and < 164) return false;
        bool negative = mode < 128;
        int margin = Math.Clamp((int)(glyph * 1.65), 16, 75);
        Rectangle a = box;
        a.Inflate(margin, margin);
        a.Intersect(new Rectangle(Point.Empty, gray.Size));
        int w = a.Width, h = a.Height, step = w + 2;
        int x0 = box.Left - a.Left, y0 = box.Top - a.Top;
        int x1 = x0 + box.Width, y1 = y0 + box.Height;
        using var state = new ImageBuffer(step, h + 2, PixelType.U8C1);
        using var queue = ImageBuffer.Uninitialized(w, h, PixelType.F32C1);
        step = state.Stride;
        byte* m = state.Row(0);
        int* q = (int*)queue.Row(0);
        for (int y = 0; y < h; y++)
        {
            var g = gray.Row(a.Y + y) + a.X;
            var row = m + (y + 1) * step + 1;
            for (int x = 0; x < w; x++)
                row[x] = (byte)(Math.Abs(g[x] - mode) <= 24 ? 1 : 0);
        }
        Span<int> left = stackalloc int[h], right = stackalloc int[h];
        int top = 0, last = 0, inside = 0, n = 0;
        for (int sy = y0; sy < y1 && inside < box.Width * box.Height * .27; sy++)
            for (int sx = x0; sx < x1 && inside < box.Width * box.Height * .27; sx++)
            {
                int start = (sy + 1) * step + sx + 1;
                if (m[start] != 1) continue;
                q[0] = start;
                m[start] = 2;
                top = h; last = -1; n = 1; inside = 0;
                for (int j = 0; j < n; j++)
                {
                    int pos = q[j], y = pos / step - 1, x = pos % step - 1;
                    if (x >= x0 && x < x1 && y >= y0 && y < y1) inside++;
                    top = Math.Min(top, y); last = Math.Max(last, y);
                    for (int d = 0; d < 4; d++)
                    {
                        int v = pos + (d == 0 ? -1 : d == 1 ? 1 : d == 2 ? -step : step);
                        if (m[v] != 1) continue;
                        q[n++] = v; m[v] = 2;
                    }
                }
            }
        if (inside < box.Width * box.Height * .27 || top < 1 || last >= h - 1 ||
            last - top < box.Height * .80 || last - top > box.Height + 3.4 * glyph) return false;
        left.Fill(w); right.Fill(-1);
        for (int j = 0; j < n; j++)
        {
            int pos = q[j], y = pos / step - 1, x = pos % step - 1;
            left[y] = Math.Min(left[y], x); right[y] = Math.Max(right[y], x);
        }
        // Ink may cut off the tip. A separate cap must be centred,
        // narrower than the body and taper away from the text.
        for (int direction = -1; direction <= 1; direction += 2)
        {
            int edge = direction < 0 ? top : last;
            int anchor = edge - direction * (int)(glyph * .48);
            int width = right[anchor] - left[anchor] + 1;
            if (width < glyph * .50) continue;
            int mid = (left[anchor] + right[anchor]) / 2;
            // An already tapering tip is intact. Avoid jumping a real
            // boundary to include a light mark in the drawing beyond it.
            bool narrowTip = right[edge] - left[edge] < glyph * .25 && width > glyph * .94;
            int original = mid;
            for (int j = 1; j < glyph * .78; j++)
            {
                int y = edge + j * direction;
                if (y <= 0 || y >= h - 1) break;
                var check = m + (y + 1) * step + 1;
                int start = Math.Max(1, original - (int)(glyph * .28));
                int stop = Math.Min(w - 2, original + (int)(glyph * .28));
                int bestRun = 0;
                for (int x = start; x <= stop; x++)
                {
                    if (check[x] == 0) continue;
                    int l = x;
                    while (x <= stop && check[x] != 0) x++;
                    if (x - l > bestRun) { bestRun = x - l; mid = (l + x - 1) / 2; }
                }
                if (bestRun >= glyph * .28) break;
            }
            int lo = Math.Max(1, mid - (int)glyph), hi = Math.Min(w - 2, mid + (int)glyph);
            int tip = edge, widest = 0, best = 0, total = 0;
            for (int y = edge + direction; y > 0 && y < h - 1 && Math.Abs(y - edge) < glyph * 1.22; y += direction)
            {
                var row = m + (y + 1) * step + 1;
                int x = mid;
                if (row[x] == 0 || (widest == 0 && (x == 0 || x == w - 1 || row[x - 1] == 0 || row[x + 1] == 0)))
                {
                    if (widest > 0) break;
                    continue;
                }
                int l = x, rgt = x;
                while (l > lo && row[l - 1] != 0) l--;
                while (rgt < hi && row[rgt + 1] != 0) rgt++;
                int spanHere = rgt - l + 1;
                if (spanHere > Math.Max(width + 2, glyph * .8) || spanHere < 2 || l == lo || rgt == hi) break;
                if (spanHere > widest) { widest = spanHere; best = y; }
                total += spanHere;
                tip = y;
                left[y] = l; right[y] = rgt;
            }
            if (Math.Abs(best - edge) > glyph * 1.15 || widest < glyph * .30 || total < glyph * glyph * .055 || Math.Abs(tip - best) < 2) continue;
            if (narrowTip || Math.Abs(best - edge) > glyph * .80)
            {
                int y = tip + 3 * direction;
                if ((uint)y >= (uint)h) continue;
                var far = gray.Row(y + a.Y) + a.X;
                if (negative ? far[mid] < 185 : far[mid] > 72) continue;
            }
            int next = edge - direction;
            for (int y = edge + direction; y != tip + direction; y += direction)
                if (left[y] == w)
                {
                    left[y] = (left[next] * Math.Abs(best - y) + left[best] * Math.Abs(y - next)) / Math.Abs(best - next);
                    right[y] = (right[next] * Math.Abs(best - y) + right[best] * Math.Abs(y - next)) / Math.Abs(best - next);
                }
            if (direction < 0) top = tip; else last = tip;
        }
        // Limit a speech tail to the continuation of the side above
        // and below. Keep it outside the paint region. A screen edge can
        // truncate one side, but a search-window edge is not evidence.
        int reach = (int)Math.Ceiling(glyph * .65);
        for (int y = top + reach; y <= last - reach; y++)
        {
            int west = Math.Min(left[y - reach], left[y + reach]);
            int east = Math.Max(right[y - reach], right[y + reach]);
            if (left[y] < west - glyph * .18) left[y] = west;
            if (right[y] > east + glyph * .18) right[y] = east;
        }
        int area = 0, wide = 0, jagged = 0, span = 0;
        for (int y = top; y <= last; y++)
        {
            if ((left[y] < 1 && a.X != 0) || (right[y] >= w - 1 && a.Right != gray.Width) ||
                (left[y] == 0 && right[y] == w - 1)) return false;
            int width = right[y] - left[y] + 1;
            area += width;
            span = Math.Max(span, width);
            if (width > glyph * 1.22) wide++;
            if (y > top && y < last && (Math.Abs(left[y] - left[y - 1]) > 2 ||
                Math.Abs(right[y] - right[y - 1]) > 2)) jagged++;
        }
        if (n < area * .55 || wide < (last - top) * .40 || span < glyph * 1.38 ||
            jagged > (last - top) * .15) return false;
        // Repeated inward scallops between successive glyphs are
        // evidence of a rim. A tilted ellipse has gradual changes instead.
        int notches = 0, dip = Math.Max(1, (int)(glyph * .08)), pitch = (int)(glyph * .44);
        for (int y = top + pitch; y <= last - pitch; y++)
        {
            if (left[y] - Math.Max(left[y - pitch], left[y + pitch]) >= dip) notches++;
            if (Math.Min(right[y - pitch], right[y + pitch]) - right[y] >= dip) notches++;
        }
        Span<int> chain = stackalloc int[h];
        Span<int> innerLeft = stackalloc int[h], innerRight = stackalloc int[h];
        left.CopyTo(innerLeft); right.CopyTo(innerRight);
        Stretch(left, chain, top, last, 1);
        Stretch(right, chain, top, last, -1);
        int hull = 0, pixels = 0, dark = 0, first = h, end = 0, b = 0, gSum = 0, r = 0;
        for (int y = top; y <= last; y++)
        {
            hull += right[y] - left[y] + 1;
            var g = gray.Row(y + a.Y) + a.X;
            var rgb = source.Row(y + a.Y) + 3 * a.X;
            for (int x = left[y] + 1; x < right[y]; x++)
            {
                if (Math.Abs(g[x] - mode) <= 7)
                {
                    b += rgb[3 * x]; gSum += rgb[3 * x + 1]; r += rgb[3 * x + 2]; pixels++;
                }
                if ((negative ? g[x] - mode : mode - g[x]) <= 80) continue;
                if (x < x0 - glyph * .5 || x > x1 + glyph * .5 || y < y0 - glyph * .5 || y > y1 + glyph * .5)
                    return false;
                first = Math.Min(first, y); end = y; dark++;
            }
        }
        if (dark < box.Width * box.Height * .012 || end - first < box.Height * .37 || dark > hull * .33) return false;
        // When the white margin has nearly the same depth above and
        // below the text, an outline can masquerade as a closed surface.
        // Ask for independent contrast along the sides in this case.
        int lead = first - top, trail = last - end;
        bool close = Math.Max(lead, trail) <= glyph * .61 &&
            Math.Abs(lead - trail) <= glyph * .25;
        bool indented = area < hull * .895 || pixels < hull * .42;
        bool scalloped = area < hull * .95 && mode >= 244 && span <= glyph * 2.2 &&
            Math.Min(lead, trail) <= glyph * .60 && notches > (last - top) * .16;
        int supported = 0;
        if (indented || close || scalloped)
        {
            // A stroke may touch both sides of a narrow bubble. Only
            // bridge large indentations if two independently visible
            // high-contrast walls support the entire envelope.
            if (indented && (area < hull * .76 || pixels < hull * .35 || span > glyph * 2.4)) return false;
            for (int y = top; y <= last; y++)
            {
                var row = gray.Row(y + a.Y) + a.X;
                int l = left[y] - 3, rgt = right[y] + 3;
                if (l < 0 || rgt >= w) continue;
                if (negative ? row[l] > 192 && row[rgt] > 192 : row[l] < 63 && row[rgt] < 63) supported++;
            }
            if (indented && supported < (last - top + 1) * .84) return false;
            if (close && supported < (last - top + 1) * .52 && span < glyph * 2 &&
                mode >= 245 && area < hull * .982) return false;
        }
        // True outlines follow the ink at about the same distance
        // on all four sides. A border on the page can look just as dark,
        // so measure from the inside and look for support along both sides.
        if ((close || scalloped) && mode >= 244 && span < glyph * 2.2)
        {
            int inner = Math.Max(1, Math.Min(lead, trail) - 2);
            int outer = Math.Max(lead, trail) + 2;
            int near = 0, far = 0;
            for (int y = top; y <= last; y += 2)
                for (int side = 0; side < 2; side++)
                {
                    int x = side == 0 ? left[y] : right[y];
                    int closest = outer * outer + 1;
                    for (int j = Math.Max(first, y - outer); j <= Math.Min(end, y + outer); j++)
                    {
                        var row = gray.Row(j + a.Y) + a.X;
                        for (int i = Math.Max(left[j] + 1, x - outer); i <= Math.Min(right[j] - 1, x + outer); i++)
                            if (row[i] + 80 < mode) closest = Math.Min(closest, (x - i) * (x - i) + (y - j) * (y - j));
                    }
                    if (closest < inner * inner) near++;
                    if (closest > outer * outer) far++;
                }
            int samples = 2 * ((last - top) / 2 + 1);
            // A separate, nearly flat surface around the white rim
            // supplies clean donors. Require support around the whole
            // component, including the frame above and below the ends.
            if (near + far <= samples * .45 && top >= 7 && last < h - 7)
            {
                int mid = (first + end) / 2;
                int tone = left[mid] >= 7 ? gray.Row(a.Y + mid)[a.X + left[mid] - 7] : 255;
                int tested = 0, mismatch = 0;
                if (tone < 195)
                {
                    for (int y = top; y <= last; y++)
                    {
                        var row = gray.Row(a.Y + y) + a.X;
                        if (left[y] < 7 || right[y] >= w - 7) { mismatch = int.MaxValue / 2; break; }
                        for (int d = 5; d <= 7; d++)
                        {
                            tested += 2;
                            if (Math.Abs(row[left[y] - d] - tone) > 13) mismatch++;
                            if (Math.Abs(row[right[y] + d] - tone) > 13) mismatch++;
                        }
                    }
                    for (int d = 5; d <= 7; d++)
                        for (int x = left[mid]; x <= right[mid]; x++)
                        {
                            tested += 2;
                            if (Math.Abs(gray.Row(a.Y + top - d)[a.X + x] - tone) > 13) mismatch++;
                            if (Math.Abs(gray.Row(a.Y + last + d)[a.X + x] - tone) > 13) mismatch++;
                        }
                    if (mismatch <= tested * .035)
                    {
                        for (int y = top; y <= last; y++)
                            for (int j = y - 3; j <= y + 3; j++)
                                mask.RowSpan(a.Y + j).Slice(a.X + left[y] - 3, right[y] - left[y] + 7).Fill(255);
                        return true;
                    }
                }
            }
        }
        if (rimOnly) return false;
        // Repeated notches along a white strip, even when one of the
        // characters is too pale to register as ink, suggest a halo.
        // A dark outline of a real balloon remains visible on both sides.
        if (scalloped && supported < (last - top + 1) * .80) return false;
        // A keyline sits tight against the first and last strokes.
        // Demand clear paper beyond them, or a pronounced curved profile.
        if (first - top + last - end < glyph * .92 &&
            (first - top + last - end < glyph * .55 || area > (last - top + 1) * span * .80)) return false;
        b = (b + pixels / 2) / pixels; gSum = (gSum + pixels / 2) / pixels; r = (r + pixels / 2) / pixels;
        int paperTone = (b * 29 + gSum * 150 + r * 77 + 128) >> 8;
        // A translucent column may let the illustration show through.
        // Preserve midtones that run into the wall. A narrow band around
        // strong strokes still belongs to the letters, including their fringe.
        // A concave edge can sit inside the hull for many rows. A vertical
        // run connected to the outside is a wall, not an isolated stroke.
        int half = Math.Max(5, (int)(glyph * .37));
        int tolerance = Math.Max(1, (int)(glyph * .065));
        for (int y = top + half; y <= last - half; y++)
        {
            int l = innerLeft[y], rgt = innerRight[y];
            if (l > left[y] && l <= left[y] + glyph * .25 &&
                Math.Abs(innerLeft[y - half] - l) <= tolerance && Math.Abs(innerLeft[y + half] - l) <= tolerance &&
                l > 1 && (negative ? gray.Row(y + a.Y)[a.X + l - 2] - mode : mode - gray.Row(y + a.Y)[a.X + l - 2]) > 68)
                left[y] = l;
            if (rgt < right[y] && rgt >= right[y] - glyph * .25 &&
                Math.Abs(innerRight[y - half] - rgt) <= tolerance && Math.Abs(innerRight[y + half] - rgt) <= tolerance &&
                rgt < w - 2 && (negative ? gray.Row(y + a.Y)[a.X + rgt + 2] - mode : mode - gray.Row(y + a.Y)[a.X + rgt + 2]) > 68)
                right[y] = rgt;
        }
        int tail = 0, solid = 0;
        for (int y = top; y <= last; y++)
        {
            var row = m + (y + 1) * step + 1;
            var g = gray.Row(y + a.Y) + a.X;
            for (int x = left[y] + 1; x < right[y]; x++)
            {
                int shade = negative ? g[x] - paperTone : paperTone - g[x];
                if (shade > 156) solid++;
                else if (shade >= 25) row[x] = 4;
            }
        }
        // A thin alias fringe must not trigger protection. Only grow
        // connected shading from a solid patch wider than a stroke.
        if (solid > hull * .014 && !negative && paperTone > 220)
        {
            int radius = Math.Clamp((int)(glyph * .14), 3, 6);
            for (int y = top + radius; y <= last - radius; y += 2)
                for (int x = left[y] + radius + 1; x < right[y] - radius; x += 2)
                {
                    int pos = (y + 1) * step + x + 1;
                    if (m[pos] != 4) continue;
                    int filled = 0;
                    for (int j = -radius; j <= radius; j++)
                        for (int i = -radius; i <= radius; i++)
                            if (m[pos + j * step + i] >= 4) filled++;
                    if (filled < (radius * 2 + 1) * (radius * 2 + 1) * .97) continue;
                    m[pos] = 5; q[tail++] = pos;
                }
        }
        // Border shading can be narrow when most of it is underneath
        // lettering. Check the interior tone of a dense window for a solid
        // fill. A blurred stroke has a large local range even in the centre.
        bool flatShade = false;
        for (int j = 0; j < tail && !flatShade; j++)
        {
            int x = q[j] % step - 1, y = q[j] / step - 1;
            int low = 255, high = 0;
            for (int dy = -3; dy <= 3; dy++)
            {
                var row = gray.Row(y + a.Y + dy) + a.X + x;
                for (int dx = -3; dx <= 3; dx++)
                {
                    low = Math.Min(low, (int)row[dx]);
                    high = Math.Max(high, (int)row[dx]);
                }
            }
            flatShade = high - low <= 18 && high <= paperTone - 55;
        }
        // A soft glyph can fill several windows. Require a consistent
        // cluster to one side of the column, away from the text spine.
        int shadeSide = 0;
        for (int j = 0; j < tail; j++)
        {
            int x = q[j] % step - 1, y = q[j] / step - 1;
            double dx = x - (left[y] + right[y]) * .5;
            if (Math.Abs(dx) > glyph * .45) shadeSide += Math.Sign(dx);
        }
        int seeds = tail;
        for (int i = 0; i < tail; i++)
        {
            int pos = q[i];
            for (int k = pos - step; k <= pos + step; k += step)
                for (int j = k - 1; j <= k + 1; j++)
                    if (m[j] == 4) { m[j] = 5; q[tail++] = j; }
        }
        int wallHits = 0;
        for (int j = 0; j < tail; j++)
        {
            int y = q[j] / step - 1, x = q[j] % step - 1;
            if (x - left[y] <= 3 || right[y] - x <= 3) wallHits++;
        }
        // A faint or blurred glyph can occupy one solid square too.
        // Actual underlying shading has many distinct dense windows,
        // and is not necessarily connected to the bubble perimeter.
        bool drawing = Math.Abs(shadeSide) > seeds * .5 && tail > glyph * glyph * .45 && (seeds >= glyph * glyph * .095 ||
            (wallHits > glyph * 1.25 && (flatShade || seeds >= glyph * glyph * .04))) &&
            (wallHits >= glyph * .30 || (a.Left > 0 && a.Right < gray.Width && span > glyph * 2.25));
        int center = 0, weight = 0;
        if (drawing)
        {
            for (int y = top; y <= last; y++)
            {
                var row = gray.Row(y + a.Y) + a.X;
                for (int x = left[y] + 1; x < right[y]; x++)
                {
                    if (row[x] >= 57) continue;
                    center += x; weight++;
                }
            }
            center = weight >= glyph * glyph * .40 && seeds > glyph * glyph * .24 ?
                (center + weight / 2) / weight : -1;
        }
        int spine = center >= 0 ? center : (left[(top + last) / 2] + right[(top + last) / 2]) / 2;
        int shadeDirection = Math.Sign(shadeSide);
        // Check for a flat grey patch reaching under the printed column.
        // A homogeneous patch has many low-variance samples off the axis.
        // Only keep connected pixels of that tone, never cross the column.
        bool flatRegion = false;
        if (!negative && solid > hull * .014 && paperTone > 212 && span > glyph * 2.25)
        {
            bins.Clear();
            int points = 0;
            for (int y = top + 3; y <= last - 3; y += 2)
                for (int x = left[y] + 4; x < right[y] - 3; x += 2)
                {
                    if (Math.Abs(x - spine) < glyph * .52) continue;
                    int t = gray.Row(a.Y + y)[a.X + x];
                    if (t < 63 || t > paperTone - 50) continue;
                    int lo = t, hi = t;
                    for (int dy = -3; dy <= 3 && hi - lo <= 21; dy++)
                    {
                        var sample = gray.Row(a.Y + y + dy) + a.X + x;
                        for (int dx = -3; dx <= 3; dx++)
                        {
                            lo = Math.Min(lo, (int)sample[dx]);
                            hi = Math.Max(hi, (int)sample[dx]);
                        }
                    }
                    if (hi - lo > 21) continue;
                    q[points++] = (y + 1) * step + 1 + x;
                    bins[t]++;
                }
            if (points > glyph * glyph * .035)
            {
                int median = 0, total = 0;
                while (median < 255 && (total += bins[median]) <= points / 2) median++;
                int countShade = 0;
                for (int j = 0; j < points; j++)
                {
                    int pos = q[j], y = pos / step - 1, x = pos % step - 1;
                    if (Math.Abs(gray.Row(a.Y + y)[a.X + x] - median) > 17) continue;
                    q[countShade++] = pos;
                    m[pos] |= 32;
                }
                if (countShade >= points * .75)
                {
                    for (int j = 0; j < countShade; j++)
                    {
                        for (int d = 0; d < 4; d++)
                        {
                            int pos = q[j] + (d == 0 ? -1 : d == 1 ? 1 : d == 2 ? -step : step);
                            if ((m[pos] & 32) != 0) continue;
                            int y = pos / step - 1, x = pos % step - 1;
                            if (y < top || y > last || x <= left[y] || x >= right[y] ||
                                Math.Abs(x - spine) < glyph * .12 ||
                                Math.Abs(gray.Row(a.Y + y)[a.X + x] - median) > 18) continue;
                            m[pos] |= 32;
                            q[countShade++] = pos;
                        }
                    }
                    if (countShade > glyph * glyph * .36)
                    {
                        flatRegion = true;
                        for (int j = 0; j < countShade; j++) m[q[j]] |= 64;
                    }
                }
            }
        }
        for (int y = top; y <= last; y++)
        {
            var g = gray.Row(y + a.Y) + a.X;
            for (int x = left[y] + 1; x < right[y]; x++)
            {
                int shade = negative ? g[x] - paperTone : paperTone - g[x];
                if (shade < 34 || (drawing && ((center >= 0 && Math.Abs(x - center) > glyph * (g[x] < 85 ? 1.03 : .59)) ||
                    ((x - spine) * shadeDirection > glyph * .31 && shade <= 156 && (m[(y + 1) * step + x + 1] & 7) == 5)))) continue;
                for (int j = Math.Max(y - 2, top); j <= Math.Min(y + 2, last); j++)
                {
                    int start = Math.Max(x - 2, left[j] + 1), stop = Math.Min(x + 2, right[j] - 1);
                    byte* row = m + (j + 1) * step + 1;
                    for (int i = start; i <= stop; i++)
                        row[i] |= 8;
                }
            }
        }
        for (int y = top; y <= last; y++)
        {
            var rgb = source.Row(y + a.Y) + 3 * a.X;
            for (int x = left[y] + 1; x < right[y]; x++)
            {
                if ((m[(y + 1) * step + x + 1] & 64) != 0) continue;
                if ((m[(y + 1) * step + x + 1] & 8) == 0) continue;
                if (rgb[3 * x] == b && rgb[3 * x + 1] == gSum && rgb[3 * x + 2] == r) continue;
                if (!accent.IsEmpty && accent.Contains(x + a.X, y + a.Y))
                {
                    m[(y + 1) * step + x + 1] &= 7;
                    continue;
                }
                rgb[3 * x] = (byte)b; rgb[3 * x + 1] = (byte)gSum; rgb[3 * x + 2] = (byte)r;
            }
        }
        if (!negative && !drawing && !flatRegion && span >= glyph * 2.1)
            ContinueRidges(source, gray, a, left, right, top, last, paperTone, glyph, m, step);
        return true;
    }
}
