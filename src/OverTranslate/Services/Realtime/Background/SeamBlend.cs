using System.Buffers;
using System.Drawing;
using System.Numerics;
using OverTranslate.Imaging;

namespace OverTranslate.Services.Realtime;

/// <summary>
/// Reconcile a structured fill with visible picture at its edge. A dark strip showing through
/// gaps between letters can be real scenery. Closing the mask would take away the only samples
/// of that strip. Instead, use them as boundary values and change only the inside of the hole.
/// </summary>
internal static unsafe class SeamBlend
{
    // Distances in device pixels. Only a narrow band near a new cut can move.
    private const int Reach = 24;
    private const int Passes = 20;
    private const int Finish = 6;
    private const int Search = 48;
    private const int Angles = 32;
    private const int Support = 7;
    private const int Dark = 25;
    private const int Light = 216;

    private struct Cell
    {
        public Vector3 Colour;
        public Vector3 Prior;
        public float Weight;
        public float Strength;
        public bool Reject;
        public bool Join;
    }

    public static void Apply(ImageBuffer source, ImageBuffer mask, ImageBuffer filled, ImageBuffer target,
        Rectangle tile, CancellationToken token)
    {
        // Read the same pre-grain image on both sides of a tile boundary. The guard includes
        // every step of both the influence map and the Jacobi solve, including the last neighbour.
        var area = Rectangle.Intersect(Rectangle.Inflate(tile, Reach + Passes + 1, Reach + Passes + 1),
            new Rectangle(Point.Empty, source.Size));
        int w = area.Width, h = area.Height;
        if (w < 3 || h < 3) return;
        token.ThrowIfCancellationRequested();
        var cells = ArrayPool<Cell>.Shared.Rent(w * h);
        try
        {
            var band = cells.AsSpan(0, w * h);
            band.Clear();
            if (!FindJoins(source, mask, filled, area, band)) return;
            token.ThrowIfCancellationRequested();
            Spread(band, w);
            Solve(source, mask, filled, target, area, tile, band, token);
        }
        finally { ArrayPool<Cell>.Shared.Return(cells); }
    }

    private static int Difference(byte* a, byte* b) => Math.Max(Math.Abs(a[0] - b[0]),
        Math.Max(Math.Abs(a[1] - b[1]), Math.Abs(a[2] - b[2])));

    private static Vector3 Read(byte* p) => new(p[0], p[1], p[2]);

    // Call only on interior pixels. Views can have different strides for mask and picture.
    private static bool AtBoundary(byte* m, int stride) =>
        *m == 0 && (m[-1] | m[1] | m[-stride] | m[stride]) != 0;

    private static bool FindJoins(ImageBuffer source, ImageBuffer mask, ImageBuffer filled,
        Rectangle area, Span<Cell> band)
    {
        bool found = false;
        ReadOnlySpan<int> neighbours = [-1, 1, -area.Width, area.Width];
        for (int y = area.Top + 1; y < area.Bottom - 1; y++)
        {
            byte* m = mask.Row(y);
            for (int x = area.Left + 1; x < area.Right - 1; x++)
            {
                if (!AtBoundary(m + x, mask.Stride))
                    continue;
                int p = (y - area.Top) * area.Width + x - area.Left;
                if (PossibleRim(source, mask, x, y))
                {
                    band[p].Reject = true;
                    continue;
                }
                byte* outside = source.Row(y) + 3 * x;
                foreach (int step in neighbours)
                {
                    int u = Math.Abs(step) == 1 ? x + step : x;
                    int v = y + step / area.Width;
                    if (mask.Row(v)[u] == 0) continue;
                    // Don't soften a line that was already here before painting.
                    int before = Difference(outside, source.Row(v) + 3 * u);
                    if (before > 25) continue;
                    int extra = Difference(outside, filled.Row(v) + 3 * u) - before;
                    if (extra < 22) continue;
                    // Even a short gap can border a cut. It may follow a nearby trusted
                    // join, but cannot start a new band or guide a continuation alone.
                    band[p + step].Join = true;
                    if (!Supported(source, mask, x, y, 1, 0) && !Supported(source, mask, x, y, 0, 1)) continue;
                    ref float strength = ref band[p + step].Strength;
                    strength = Math.Max(strength, Math.Min(1, extra / 36f));
                    found = true;
                }
            }
        }
        return found;
    }

    // A noise spike or a tiny exposed island cannot establish a cut by itself.
    // Require supporting picture out to the same distance as the rim check.
    private static bool Supported(ImageBuffer source, ImageBuffer mask, int x, int y, int dx, int dy)
    {
        byte* start = source.Row(y) + x * 3;
        int length = 1;
        for (int sign = -1; sign <= 1; sign += 2)
        for (int i = 1; i < Support; i++)
        {
            int u = x + sign * i * dx, v = y + sign * i * dy;
            if ((uint)u >= source.Width || (uint)v >= source.Height || mask.Row(v)[u] != 0 ||
                Difference(start, source.Row(v) + u * 3) > 30) break;
            if (++length >= Support) return true;
        }
        return false;
    }

    private static int Luma(byte* p) => (29 * p[0] + 150 * p[1] + 77 * p[2] + 128) >> 8;

    // A narrow black or white rim beside opposite ink is not a reliable donor. A surface of
    // the same polarity continuing out beyond the outline is evidence that it is background.
    private static bool SameSurface(ImageBuffer source, ImageBuffer mask, int x, int y, bool dark)
    {
        if ((uint)x >= source.Width || (uint)y >= source.Height || mask.Row(y)[x] != 0) return false;
        int level = Luma(source.Row(y) + 3 * x);
        return dark ? level <= Dark : level >= Light;
    }

    private static bool PossibleRim(ImageBuffer source, ImageBuffer mask, int x, int y)
    {
        int luma = Luma(source.Row(y) + 3 * x);
        bool dark = luma <= Dark;
        if (!dark && luma < Light) return false;
        bool Across(int dx, int dy)
        {
            for (int i = 1; i <= 3; i++)
                if (!SameSurface(source, mask, x - dy * i, y + dx * i, dark)) return false;
            return true;
        }
        ReadOnlySpan<Point> directions = [new(1, 0), new(-1, 0), new(0, 1), new(0, -1),
            new(1, 1), new(1, -1), new(-1, 1), new(-1, -1)];
        foreach (var d in directions)
        {
            // A long stroke can run parallel to the cut. In that direction
            // count only a surface, not a narrow stripe along the outline.
            if (mask.Row(y - d.Y)[x - d.X] == 0 &&
                !Across(d.X, d.Y) && !Across(-d.X, -d.Y)) continue;
            int i = 1;
            while (i <= Support && SameSurface(source, mask, x + d.X * i, y + d.Y * i, dark)) i++;
            if (i > Support) return false;
        }
        // Within 6.6 px of opposite ink, the same band used for checking outline residue.
        for (int j = Math.Max(-y, -6); j <= Math.Min(source.Height - y - 1, 6); j++)
        for (int i = Math.Max(-x, -6); i <= Math.Min(source.Width - x - 1, 6); i++)
        {
            if (i * i + j * j > 43 || mask.Row(y + j)[x + i] == 0) continue;
            int other = Luma(source.Row(y + j) + 3 * (x + i));
            if (dark ? other >= Light : other <= Dark) return true;
        }
        return false;
    }

    // A forward and backward pass on each axis give a linear fade with Manhattan distance.
    private static void Spread(Span<Cell> band, int width)
    {
        const float decay = 1f / Reach;
        for (int start = 0; start < band.Length; start += width)
        {
            var row = band.Slice(start, width);
            for (int x = 1; x < width; x++)
                row[x].Strength = Math.Max(row[x].Strength, row[x - 1].Strength - decay);
            for (int x = width - 2; x >= 0; x--)
                row[x].Strength = Math.Max(row[x].Strength, row[x + 1].Strength - decay);
        }
        for (int i = width; i < band.Length; i++)
            band[i].Strength = Math.Max(band[i].Strength, band[i - width].Strength - decay);
        for (int i = band.Length - width - 1; i >= 0; i--)
            band[i].Strength = Math.Max(band[i].Strength, band[i + width].Strength - decay);
    }

    private static readonly Point[][] Rays = Enumerable.Range(0, Angles).Select(i =>
    {
        double angle = i * Math.PI / Angles;
        double dx = Math.Cos(angle), dy = Math.Sin(angle);
        double scale = Math.Max(Math.Abs(dx), dy);
        return Enumerable.Range(1, Search).Select(k =>
            new Point((int)Math.Round(k * dx / scale), (int)Math.Round(k * dy / scale))).ToArray();
    }).ToArray();

    // Adjacent angles share their first step. Test that step once per run
    // without reordering tied candidates.
    private static readonly (Point Step, int First, int End)[] RayGroups = Rays
        .Select((ray, index) => (Step: ray[0], Index: index))
        .GroupBy(item => item.Step)
        .Select(g => (g.Key, g.First().Index, g.Last().Index + 1)).ToArray();

    // Each coordinate is monotone along a ray. Its final point tells whether
    // the entire walk is inside the one-pixel border needed for the far donor.
    private static int FindEnd(ImageBuffer mask, int x, int y, Point[] ray, ReadOnlySpan<int> offsets)
    {
        int last = x + ray[^1].X;
        if (last >= 1 && last < mask.Width - 1 && y + ray[^1].Y < mask.Height - 1)
        {
            byte* start = mask.Row(y) + x;
            for (int j = 1; j < offsets.Length; j++)
                if (start[offsets[j]] == 0) return j;
        }
        else
        {
            for (int j = 1; j < ray.Length; j++)
            {
                int u = x + ray[j].X, v = y + ray[j].Y;
                if (u < 1 || u >= mask.Width - 1 || v >= mask.Height - 1) break;
                if (mask.Row(v)[u] == 0) return j;
            }
        }
        return -1;
    }

    // Walk a gap once from its exposed edge. Sampling every nth image pixel instead
    // would change which guide wins whenever a caption moves by a single pixel.
    private static void Guide(ImageBuffer source, ImageBuffer mask, Rectangle tile, Rectangle area,
        Span<Cell> band, CancellationToken token)
    {
        var scan = Rectangle.Intersect(Rectangle.Inflate(tile, Passes + Search, Passes + Search),
            new Rectangle(1, 1, source.Width - 2, source.Height - 2));
        // Every ray is monotone. Its last pixel bounds the whole walk. For
        // interior rays reuse precomputed mask offsets rather than recomputing
        // row addresses and checking four image boundaries at every step.
        Span<int> offsets = stackalloc int[Angles * Search];
        for (int a = 0; a < Angles; a++)
        for (int j = 0; j < Search; j++)
            offsets[a * Search + j] = Rays[a][j].Y * mask.Stride + Rays[a][j].X;

        for (int y = scan.Top; y < scan.Bottom; y++)
        {
            if ((y & 15) == 0) token.ThrowIfCancellationRequested();
            byte* m = mask.Row(y);
            for (int x = scan.Left; x < scan.Right; x++)
            {
                if (!AtBoundary(m + x, mask.Stride))
                    continue;
                // The guarded area already classified the same boundary.
                bool visited = x > area.Left && x < area.Right - 1 && y > area.Top && y < area.Bottom - 1;
                if (visited ? band[(y - area.Top) * area.Width + x - area.Left].Reject :
                    PossibleRim(source, mask, x, y)) continue;
                byte* first = source.Row(y) + x * 3;
                foreach (var group in RayGroups)
                {
                    var d = group.Step;
                    if (mask.Row(y + d.Y)[x + d.X] == 0 || mask.Row(y - d.Y)[x - d.X] != 0) continue;
                    int left = Difference(first, source.Row(y - d.Y) + 3 * (x - d.X));
                    if (left >= 50) continue;
                    for (int a = group.First; a < group.End; a++)
                    {
                        var ray = Rays[a];
                        int j = FindEnd(mask, x, y, ray, offsets.Slice(a * Search, Search));
                        if (j < 3) continue;
                        int u = x + ray[j].X, v = y + ray[j].Y;
                        if (mask.Row(v + d.Y)[u + d.X] != 0) continue;
                        byte* last = source.Row(v) + 3 * u;
                        int right = Difference(last, source.Row(v + d.Y) + 3 * (u + d.X));
                        int mismatch = Difference(first, last);
                        if (left + right >= 60 || right >= 50 || mismatch >= 44) continue;
                        float confidence = (1 - j / 64f) * (1 - mismatch / 44f) * (1 - Math.Max(left, right) / 50f);
                        if (confidence <= .15f || PossibleRim(source, mask, u, v)) continue;
                        var colour = (Read(first) + Read(last)) * .5f;
                        for (int i = 1; i < j - 1; i++)
                        {
                            int xx = x + ray[i].X, yy = y + ray[i].Y;
                            if (!area.Contains(xx, yy)) continue;
                            ref Cell c = ref band[(yy - area.Top) * area.Width + xx - area.Left];
                            if (c.Join || c.Strength < .1f || confidence <= c.Weight) continue;
                            c.Weight = confidence;
                            c.Prior = colour * confidence;
                        }
                    }
                }
            }
        }
    }

    private static void Solve(ImageBuffer source, ImageBuffer mask, ImageBuffer filled, ImageBuffer target,
        Rectangle area, Rectangle tile, Span<Cell> band, CancellationToken token)
    {
        int w = area.Width;
        var indices = ArrayPool<int>.Shared.Rent(band.Length);
        Vector3[]? scratch = null;
        try
        {
            int count = 0;
            for (int y = area.Top; y < area.Bottom; y++)
            {
                if ((y & 15) == 0) token.ThrowIfCancellationRequested();
                for (int x = area.Left; x < area.Right; x++)
                {
                    int p = (y - area.Top) * w + x - area.Left;
                    ref Cell cell = ref band[p];
                    cell.Colour = Read(filled.Row(y) + x * 3);
                    if (cell.Strength < .01f || mask.Row(y)[x] == 0 || x == area.Left || y == area.Top ||
                        x == area.Right - 1 || y == area.Bottom - 1) continue;
                    indices[count++] = p;
                    cell.Weight = .015f + .18f * (1 - cell.Strength) * (1 - cell.Strength);
                    cell.Prior = cell.Colour * cell.Weight;
                    if (cell.Join) cell.Strength = Math.Min(1, cell.Strength * 2);

                }
            }
            if (count == 0) return;
            Guide(source, mask, tile, area, band, token);
            scratch = ArrayPool<Vector3>.Shared.Rent(count);
            // Solve with the fill and line continuations as soft anchors. For the final
            // passes ease off at the cut so a strong but incorrect ray cannot create a seam.
            for (int i = 0; i < Passes; i++)
            {
                token.ThrowIfCancellationRequested();
                if (i == Passes - Finish)
                {
                    for (int j = 0; j < count; j++)
                    {
                        ref Cell guide = ref band[indices[j]];
                        guide.Weight = guide.Join ? .005f : .16f;
                        guide.Prior = guide.Colour * guide.Weight;
                    }
                }
                for (int j = 0; j < count; j++)
                {
                    int p = indices[j];
                    ref Cell c = ref band[p];
                    var sum = (band[p - 1].Reject ? c.Colour : band[p - 1].Colour)
                            + (band[p + 1].Reject ? c.Colour : band[p + 1].Colour)
                            + (band[p - w].Reject ? c.Colour : band[p - w].Colour)
                            + (band[p + w].Reject ? c.Colour : band[p + w].Colour);
                    scratch[j] = (sum + c.Prior) / (4 + c.Weight);
                }
                for (int j = 0; j < count; j++) band[indices[j]].Colour = scratch[j];
            }
            for (int j = 0; j < count; j++)
            {
                int p = indices[j];
                int x = area.Left + p % w, y = area.Top + p / w;
                if (!tile.Contains(x, y)) continue;
                byte* dest = target.Row(y) + x * 3;
                ref Cell c = ref band[p];
                var value = Vector3.Lerp(Read(dest), c.Colour, Math.Min(c.Strength * 1.8f, 1));
                for (int k = 0; k < 3; k++)
                    dest[k] = (byte)Math.Clamp((int)MathF.Round(value[k]), 0, 255);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(indices);
            if (scratch != null) ArrayPool<Vector3>.Shared.Return(scratch);
        }
    }
}
