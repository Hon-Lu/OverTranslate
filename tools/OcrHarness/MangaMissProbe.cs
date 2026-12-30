using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Ocr.Manga;
using OverTranslate.Services.Realtime;
using Rect = System.Windows.Rect;

// "A line of a vertical manga page never appeared in 即時翻譯, and moving the page a little brought it":
// the two ways a still page can stay short of a line, measured with the manga models.
//
//   --manga-miss sequence  A page is turned to through one in-between frame (loading, a fade, a slide,
//                          a scroll still settling), then held still. The region is driven poll by poll
//                          through the real RealtimeRegionState as 字幕・漫畫 drives it, reading with the
//                          real models, under two confirmation rules: the shipped one (the manga models'
//                          confirmation reuses the last reading whenever the text strips look unchanged)
//                          and the strict one (reuse only over the picture recognition read). Counts the
//                          balloons of the still page that are never shown.
//   --manga-miss jitter    The still page read under small framing moves: which balloons come and go,
//                          and at which stage (detector, read, filter).
//
// Runs the models on the CPU so it cannot disturb a GPU someone else is measuring on.
internal static class MangaMissProbe
{
    private const string Language = "JA";
    private static readonly ResolvedProfile Profile = ResolvedProfile.Subtitle;   // 字幕・漫畫
    private static readonly Dictionary<string, List<OcrTextBlock>> ReadCache = new();
    private static OcrService _ocr = null!;
    private static int _reads;

    internal static int Run(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: --manga-miss sequence|jitter <assets-root> <image-or-list>... [--gpu]");
            return 1;
        }

        var gpu = args.Contains("--gpu");
        args = [.. args.Where(a => a != "--gpu")];
        OverTranslate.Services.AppDataPaths.UseAssetsRoot(args[1]);
        var store = MangaModelStore.CreateDefault();
        if (store.State != MangaModelState.Ready)
        {
            Console.Error.WriteLine($"manga models not ready under {args[1]}: {store.State}");
            return 2;
        }

        using var ocr = new OcrService(store);
        _ocr = ocr;
        ocr.Manga!.Device = gpu ? MangaModelDevice.Gpu : MangaModelDevice.Cpu;
        ocr.Manga.SetKeepWarm(true);

        var images = args.Skip(2).SelectMany(Expand).Where(Opens).ToList();
        return args[0] switch
        {
            "sequence" => Sequence(images).GetAwaiter().GetResult(),
            "jitter" => Jitter(images).GetAwaiter().GetResult(),
            _ => 1,
        };
    }

    // A .webp or .avif named .jpg is not something System.Drawing opens; such a page is left out.
    private static bool Opens(string path)
    {
        try
        {
            using var _ = new Bitmap(path);
            return true;
        }
        catch (ArgumentException)
        {
            Console.WriteLine($"SKIP {path}: System.Drawing cannot open it");
            return false;
        }
    }

    private static IEnumerable<string> Expand(string arg) =>
        arg.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            ? File.ReadAllLines(arg).Where(l => l.Trim().Length > 0 && !l.StartsWith('#')).Select(l => l.Trim())
            : [arg];

    // ── Reading, as ReadRegionAsync does it for a vertical block ─────────────

    private static async Task<List<OcrTextBlock>> ReadAsync(Bitmap frame)
    {
        var key = Hash(frame);
        if (ReadCache.TryGetValue(key, out var cached)) return cached;

        var (primary, _) = RealtimeDetectorSize.For(
            frame.Width, frame.Height, Profile.Layout, RealtimeTextOrientation.Vertical, Profile.DetectorFraction);
        List<OcrTextBlock>? read = null;
        for (int attempt = 0; read is null && attempt < 200; attempt++)
        {
            read = await _ocr.TryRecognizeAsync(
                frame, Language, primary, CancellationToken.None, Profile, RealtimeTextOrientation.Vertical);
            if (read is null) await Task.Delay(50);
        }
        if (read is null) throw new InvalidOperationException("recogniser stayed busy");

        _reads++;
        // Vertical: no collapse test, the constant floor — as ReadRegionAsync.
        read = RealtimeTranslationSession.RejectShortReadings(read, 0);
        ReadCache[key] = read;
        return read;
    }

    private static string Hash(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[data.Stride * data.Height];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            return $"{bitmap.Width}x{bitmap.Height}:" + Convert.ToHexString(SHA1.HashData(bytes));
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    // ── The poll loop, as RealtimeTranslationSession runs it for one region ──

    private enum Rule { Shipped, Strict }

    private sealed record Outcome(List<OcrTextBlock> Shown, int Reads, int Reuses, int ReusedOverChange);

    /// <summary>
    /// Drives one region through <paramref name="frames"/> (one per poll). The gate is not modelled:
    /// it can only turn reads away, and every read this counts as missing is one no poll asked for.
    /// </summary>
    private static async Task<Outcome> Drive(IReadOnlyList<Bitmap> frames, Rule rule)
    {
        var state = new RealtimeRegionState(RealtimeTextOrientation.Vertical, Profile.ClearAfterEmptyReads);
        List<OcrTextBlock> shown = [];
        int reads = 0, reuses = 0, reusedOverChange = 0;

        foreach (var frame in frames)
        {
            FrameFingerprint Capture(IReadOnlyList<Rectangle>? areas) => FrameFingerprint.Capture(frame, areas);
            FrameFingerprint CaptureEnds(IReadOnlyList<Rectangle> zones) => FrameFingerprint.CaptureEnds(frame, zones);

            var dialogue = Profile.Dialogue(state.ReadsAs(Profile.Layout));
            var reason = state.Examine(Capture, dialogue, CaptureEnds, Profile.SettlePolls);
            if (reason == RealtimeReadReason.Nothing) continue;

            var columnsAgain = state.ReadingAgain;
            var reuse = rule == Rule.Shipped
                ? columnsAgain                                   // manga models: reuse on every confirmation
                : columnsAgain && state.SamePictureAsRead;       // only over the picture that was read
            List<OcrTextBlock> recognized;
            if (reuse)
            {
                recognized = [.. state.LastRead];
                reuses++;
                if (!state.SamePictureAsRead) reusedOverChange++;
            }
            else
            {
                recognized = await ReadAsync(frame);
                reads++;
            }
            state.RememberRead(recognized);

            var size = new Size(frame.Width, frame.Height);
            var textBounds = recognized.Select(b => Rectangle.FromLTRB(
                (int)Math.Floor(b.Bounds.Left), (int)Math.Floor(b.Bounds.Top),
                (int)Math.Ceiling(b.Bounds.Right), (int)Math.Ceiling(b.Bounds.Bottom))).ToList();
            var endZones = RealtimeRegionState.BuildEndZones(recognized, size, RealtimeTextOrientation.Vertical);

            if (recognized.Count == 0)
            {
                state.Dialogue.Reset();
                state.MarkRendered(textBounds, Capture, [], endZones, CaptureEnds);
                if (state.ShouldClearOverlay) shown = [];
                continue;
            }

            var merged = dialogue
                ? state.Dialogue.Merge(state.RenderedLines, recognized)
                : state.Dialogue.MergePanel(state.RenderedLines, recognized);
            state.MarkRendered(textBounds, Capture, merged.Lines, endZones, CaptureEnds);
            if (merged.Changed) shown = merged.Blocks;
        }

        return new Outcome(shown, reads, reuses, reusedOverChange);
    }

    // ── Frames ───────────────────────────────────────────────────────────────

    private static Bitmap Load(string path)
    {
        using var raw = new Bitmap(path);
        var bitmap = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.DrawImage(raw, new Rectangle(0, 0, raw.Width, raw.Height));
        return bitmap;
    }

    private static Bitmap Blank(Size size, Color colour)
    {
        var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(colour);
        return bitmap;
    }

    /// <summary><paramref name="page"/> drawn at <paramref name="at"/> on a viewer's grey, region-sized.</summary>
    private static Bitmap Placed(Bitmap page, Size region, Point at)
    {
        var bitmap = Blank(region, Color.FromArgb(40, 40, 40));
        using var g = Graphics.FromImage(bitmap);
        g.DrawImage(page, new Rectangle(at, page.Size));
        return bitmap;
    }

    /// <summary>The page with a part not drawn yet — an image still loading.</summary>
    private static Bitmap Loading(Bitmap page, Rectangle missing)
    {
        var bitmap = (Bitmap)page.Clone();
        using var g = Graphics.FromImage(bitmap);
        using var white = new SolidBrush(Color.White);
        g.FillRectangle(white, missing);
        return bitmap;
    }

    private static Bitmap Fade(Bitmap from, Bitmap to, float amount)
    {
        var bitmap = (Bitmap)from.Clone();
        using var g = Graphics.FromImage(bitmap);
        var matrix = new ColorMatrix { Matrix33 = amount };
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(matrix);
        g.DrawImage(to, new Rectangle(Point.Empty, to.Size), 0, 0, to.Width, to.Height, GraphicsUnit.Pixel, attributes);
        return bitmap;
    }

    private static Bitmap Slide(Bitmap from, Bitmap to, int offset)
    {
        var bitmap = Blank(to.Size, Color.FromArgb(40, 40, 40));
        using var g = Graphics.FromImage(bitmap);
        g.DrawImage(from, new Rectangle(new Point(offset, 0), from.Size));
        g.DrawImage(to, new Rectangle(new Point(offset - to.Width, 0), to.Size));
        return bitmap;
    }

    // ── sequence ─────────────────────────────────────────────────────────────

    private static async Task<int> Sequence(List<string> images)
    {
        // Every page is turned to from the page before it in the list (the last from the first).
        var pages = images.Select(Load).ToList();
        var totals = new Dictionary<(string Scenario, Rule Rule), (int Missing, int Truth, int Reads, int Reuses, int OverChange, int PagesHit)>();
        var started = System.Diagnostics.Stopwatch.StartNew();

        for (int p = 0; p < pages.Count; p++)
        {
            var page = pages[p];
            // The previous page, fitted to this page's size so a region of one size shows both.
            using var previous = new Bitmap(pages[(p + pages.Count - 1) % pages.Count], page.Size);
            var truth = await ReadAsync(page);
            Console.WriteLine($"PAGE {Path.GetFileName(images[p])} {page.Width}x{page.Height}: {truth.Count} blocks on the still page");

            foreach (var (scenario, between) in Betweens(previous, page))
            {
                foreach (var rule in new[] { Rule.Shipped, Rule.Strict })
                {
                    // Settled on the previous page, one poll of the in-between frame, then the page held
                    // still for 40 polls (6s) — past the 2s idle scan, which is the last thing that asks.
                    var frames = new List<Bitmap>();
                    frames.AddRange(Enumerable.Repeat(previous, 12));
                    frames.AddRange(between);
                    frames.AddRange(Enumerable.Repeat(page, 40));
                    var outcome = await Drive(frames, rule);

                    var missing = truth.Where(t => !outcome.Shown.Any(s => Covers(s.Bounds, t.Bounds))).ToList();
                    var key = (scenario, rule);
                    var sum = totals.GetValueOrDefault(key);
                    totals[key] = (sum.Missing + missing.Count, sum.Truth + truth.Count, sum.Reads + outcome.Reads,
                        sum.Reuses + outcome.Reuses, sum.OverChange + outcome.ReusedOverChange,
                        sum.PagesHit + (missing.Count > 0 ? 1 : 0));
                    if (missing.Count > 0)
                        Console.WriteLine($"  {scenario,-14} {rule,-7} missing {missing.Count}/{truth.Count} " +
                            $"(reads {outcome.Reads}, reuses {outcome.Reuses}, over a change {outcome.ReusedOverChange}): " +
                            string.Join(" | ", missing.Select(m => $"{Short(m.Text)}@{(int)m.Bounds.X},{(int)m.Bounds.Y}")));
                }

                foreach (var frame in between) frame.Dispose();
            }

            Console.WriteLine($"  [{started.Elapsed:hh\\:mm\\:ss}] {_reads} reads so far");
        }

        Console.WriteLine();
        Console.WriteLine("TOTALS  scenario        rule     missing/blocks  pages-hit  reads  reuses  reused-over-change");
        foreach (var ((scenario, rule), t) in totals.OrderBy(k => k.Key.Scenario).ThenBy(k => k.Key.Rule))
            Console.WriteLine($"        {scenario,-15} {rule,-8} {t.Missing,5}/{t.Truth,-6}   {t.PagesHit,5}/{pages.Count,-4} {t.Reads,5}  {t.Reuses,6}  {t.OverChange,6}");
        return 0;
    }

    private static IEnumerable<(string Scenario, List<Bitmap> Between)> Betweens(Bitmap previous, Bitmap page)
    {
        var w = page.Width;
        var h = page.Height;
        yield return ("still", []);   // control: the page turned to at once
        yield return ("load-bottom", [Loading(page, new Rectangle(0, h * 6 / 10, w, h))]);
        yield return ("load-left", [Loading(page, new Rectangle(0, 0, w / 2, h))]);
        yield return ("load-2step", [Loading(page, new Rectangle(0, h / 3, w, h)), Loading(page, new Rectangle(0, h * 2 / 3, w, h))]);
        yield return ("fade-70", [Fade(previous, page, 0.7f)]);
        yield return ("slide-25", [Slide(previous, page, w / 4)]);
        foreach (var dy in new[] { 3, 8, 20 })
            yield return ($"scroll-{dy}", [Shifted(page, dy)]);
    }

    /// <summary>The same page a few pixels further along a scroll, the viewer's grey coming in below.</summary>
    private static Bitmap Shifted(Bitmap page, int dy) => Placed(page, page.Size, new Point(0, -dy));

    private static bool Covers(Rect shown, Rect truth)
    {
        var overlap = Rect.Intersect(shown, truth);
        if (overlap.IsEmpty) return false;
        var smaller = Math.Min(shown.Width * shown.Height, truth.Width * truth.Height);
        return smaller > 0 && overlap.Width * overlap.Height >= 0.5 * smaller;
    }

    private static string Short(string text)
    {
        var flat = text.Replace('\n', ' ');
        return flat.Length <= 12 ? flat : flat[..12] + "…";
    }

    // ── jitter ───────────────────────────────────────────────────────────────

    private static async Task<int> Jitter(List<string> images)
    {
        // The page on a viewer's grey with a margin, the region moved a few pixels at a time.
        var moves = new List<Point>();
        foreach (var d in new[] { 0, 2, 5, 9, 14, 20 })
        {
            moves.Add(new Point(d, 0));
            moves.Add(new Point(0, d));
            if (d > 0) { moves.Add(new Point(-d, 0)); moves.Add(new Point(0, -d)); moves.Add(new Point(d, d)); }
        }

        int flickering = 0, places = 0, framesWithLoss = 0, frames = 0;
        var byStage = new Dictionary<string, int>();
        var started = System.Diagnostics.Stopwatch.StartNew();

        foreach (var path in images)
        {
            using var page = Load(path);
            const int margin = 24;
            var region = new Size(page.Width + margin, page.Height + margin);
            var reads = new List<(Point Move, List<OcrTextBlock> Final, List<RectangleF> Detected)>();
            foreach (var move in moves.Distinct())
            {
                using var frame = Placed(page, region, new Point(margin / 2 - move.X, margin / 2 - move.Y));
                var final = await ReadAsync(frame);
                var detected = await DetectAsync(frame);
                // Back to page coordinates.
                var dx = margin / 2 - move.X;
                var dy = margin / 2 - move.Y;
                reads.Add((move,
                    [.. final.Select(b => b with { Bounds = new Rect(b.Bounds.X - dx, b.Bounds.Y - dy, b.Bounds.Width, b.Bounds.Height) })],
                    [.. detected.Select(r => new RectangleF(r.X - dx, r.Y - dy, r.Width, r.Height))]));
            }

            // Places: every final block seen in any framing, clustered by position.
            var clusters = new List<Rect>();
            foreach (var block in reads.SelectMany(r => r.Final))
                if (!clusters.Any(c => Covers(c, block.Bounds))) clusters.Add(block.Bounds);

            var lines = new List<string>();
            foreach (var place in clusters)
            {
                places++;
                var absent = reads.Where(r => !r.Final.Any(b => Covers(b.Bounds, place))).ToList();
                if (absent.Count == 0) continue;
                flickering++;
                var stages = absent.Select(r => r.Detected.Any(d => Covers(new Rect(d.X, d.Y, d.Width, d.Height), place))
                    ? "detected, not in final" : "not detected").ToList();
                foreach (var s in stages) byStage[s] = byStage.GetValueOrDefault(s) + 1;
                var text = reads.SelectMany(r => r.Final).First(b => Covers(b.Bounds, place)).Text;
                lines.Add($"  flicker {Short(text)}@{(int)place.X},{(int)place.Y} {place.Width:0}x{place.Height:0}: " +
                    $"absent in {absent.Count}/{reads.Count} ({string.Join(", ", stages.GroupBy(s => s).Select(g => $"{g.Key} {g.Count()}"))}) " +
                    $"moves {string.Join(" ", absent.Select(a => $"{a.Move.X},{a.Move.Y}"))}");
            }

            frames += reads.Count;
            framesWithLoss += reads.Count(r => clusters.Any(c => !r.Final.Any(b => Covers(b.Bounds, c))));
            Console.WriteLine($"PAGE {Path.GetFileName(path)}: {clusters.Count} places, {lines.Count} flicker  [{started.Elapsed:hh\\:mm\\:ss}]");
            foreach (var line in lines) Console.WriteLine(line);
        }

        Console.WriteLine();
        Console.WriteLine($"TOTALS places {places}, flickering {flickering}, framings with a loss {framesWithLoss}/{frames}");
        foreach (var (stage, count) in byStage) Console.WriteLine($"  {stage}: {count}");
        return 0;
    }

    private static async Task<List<RectangleF>> DetectAsync(Bitmap frame)
    {
        var (outcome, detection) = await _ocr.Manga!.DetectAsync(frame, wait: true, CancellationToken.None);
        if (detection is null) return [];
        using (detection)
            return [.. detection.Text, .. detection.Long];
    }
}
