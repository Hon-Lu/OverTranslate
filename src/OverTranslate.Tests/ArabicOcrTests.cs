using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using OverTranslate.Models;
using OverTranslate.Services;
using OverTranslate.Services.Ocr;
using OverTranslate.Services.Ocr.Manga;
using OverTranslate.Services.Providers;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class ArabicOcrTests
{
    [Theory]
    [InlineData("ةعلقلا ىلإ لصن نأ بجي", "يجب أن نصل إلى القلعة")]
    [InlineData("؟حاتْفَملا نيأ", "أين المَفْتاح؟")]
    [InlineData("عوجرلل Esc وأ ةطيرخلا حتفل Enter طغضا", "اضغط Enter لفتح الخريطة أو Esc للرجوع")]
    [InlineData("350 / 120 :مدقتلا", "التقدم: 120 / 350")]
    [InlineData("350/ 120 :مدقتلا", "التقدم: 120 / 350")]
    [InlineData("٥٠ /٢١ قيرفلا مدقت", "تقدم الفريق ٢١ / ٥٠")]
    [InlineData("١/٢ فصنلا", "النصف ١/٢")]
    [InlineData("٢٫٤٫٧ ةخسنلا", "النسخة ٢٫٤٫٧")]
    [InlineData("ةبعللا يف Élodie رتخا", "اختر Élodie في اللعبة")]
    [InlineData("%85 ةحصلا", "الصحة 85%")]
    [InlineData("١٢:٣٠ تقولا", "الوقت ١٢:٣٠")]
    [InlineData("1.0.4 رادصإلا", "الإصدار 1.0.4")]
    [InlineData(".ةبعللا ظفحل (F5)", "(F5) لحفظ اللعبة.")]
    [InlineData("نآلا Alpha Bravo رتخا", "اختر Alpha Bravo الآن")]
    [InlineData("𝑢 زمرلا", "الرمز 𝑢")]
    [InlineData("Press F5 to save!", "Press F5 to save!")]
    [InlineData("120 / 350", "120 / 350")]
    [InlineData("٣٥٠ / ١٢٠", "١٢٠ / ٣٥٠")]
    [InlineData("١٥ / ٤٥", "٤٥ / ١٥")]
    [InlineData("٣٥٠/١٢٠", "٣٥٠/١٢٠")]
    [InlineData("١٢ / ٠٨ / ٢٠٢٦", "١٢ / ٠٨ / ٢٠٢٦")]
    [InlineData("١٢:٣٠", "١٢:٣٠")]
    [InlineData("١٢ / 34", "١٢ / 34")]
    public void VisualLabelsAreDecodedOnce(string visual, string expected) =>
        Assert.Equal(expected, ArabicReadingOrder.Decode(visual));

    [Theory]
    [InlineData("", "350", 0.99f, true)]
    [InlineData("", "٤٢", 0.92f, true)]
    [InlineData("", "٦٤٢", 0.86f, true)]
    [InlineData("", "٦٤٢", 0.84f, false)]
    [InlineData("٦٢", "٦٤٢", 0.86f, false)]
    [InlineData("٣", "٤٢", 0.98f, false)]
    [InlineData("", "٤٢", 0.65f, false)]
    [InlineData("", "٤", 0.98f, false)]
    [InlineData("12", "120", 0.99f, true)]
    [InlineData("12", "12B", 0.99f, false)]
    [InlineData("12", "105", 0.99f, false)]
    [InlineData("350", "250", 0.99f, false)]
    [InlineData("اع", "Enter", 0.98f, true)]
    [InlineData("اسم", "Enter", 0.99f, false)]
    [InlineData("زر", "Esc", 0.93f, false)]
    [InlineData("ل Space", "Space", 0.99f, false)]
    [InlineData("", "Esc", 0.52f, false)]
    public void OnlyClearMissingTokensReplaceAFragment(string before, string token, float confidence, bool expected) =>
        Assert.Equal(expected, ArabicTokenReread.CanReplace(before, token, confidence));

    [Theory]
    [InlineData("ياع", "Enter", 0.49f, 0.99f, true)]
    [InlineData("Entعr", "Enter", 0.42f, 0.99f, true)]
    [InlineData("اسم", "Enter", 0.84f, 0.99f, false)]
    [InlineData("اسم", "Enter", 0.50f, 0.91f, false)]
    [InlineData("ياع", "350", 0.49f, 0.99f, false)]
    [InlineData("ع2", "F12", 0.49f, 0.99f, false)]
    [InlineData("دقتلا", "مدقتلا", 0.76f, 0.95f, true)]
    [InlineData("ةعق", "ةعطق", 0.79f, 0.99f, true)]
    [InlineData("ةعق", "ةقعط", 0.79f, 0.99f, false)]
    [InlineData("ةعق", "ةعطق", 0.87f, 0.88f, false)]
    [InlineData("كل", "كلل", 0.74f, 0.95f, false)]
    public void AWeakWordNeedsStrongerEvidenceAndCannotChangeCounters(
        string first, string second, float mean, float again, bool expected) =>
        Assert.Equal(expected, ArabicWordReread.CanRepair(first, second, mean, again));

    [Fact]
    public void OnlyOneUncertainLetterCanChangeAndMaddaMustSurvive()
    {
        float[] first = [0.98f, 0.52f, 0.98f, 0.98f];
        float[] again = [0.98f, 0.96f, 0.98f, 0.98f];
        Assert.True(ArabicWordReread.ShouldRead("ازكش", 0.93f, 0.52f));
        Assert.False(ArabicWordReread.ShouldRead("ازكش", 0.95f, 0.92f));
        Assert.False(ArabicWordReread.ShouldRead("أ٢", 0.27f, 0.18f));
        Assert.False(ArabicWordReread.ShouldRead("شكرًا", 0.68f, 0.22f));
        Assert.True(ArabicWordReread.CanResolve("ازكش", "اركش", first, again));
        Assert.False(ArabicWordReread.CanResolve("ازكش", "اركش", again, again));
        Assert.False(ArabicWordReread.CanResolve("ازكش", "اركش", first, first));
        Assert.False(ArabicWordReread.CanResolve("ازكش", "اركس", first, again));
        Assert.False(ArabicWordReread.CanResolve("الآن", "الان", [0.9f, 0.9f, 0.2f, 0.9f], again));
        Assert.False(ArabicWordReread.CanResolve("ازكش", "اركش", first, [0.98f]));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void ALabelColonNeedsBothDotsNextToTheWord(bool upper, bool lower, bool expected)
    {
        using var label = new SkiaSharp.SKBitmap(52, 24, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque);
        label.Erase(SkiaSharp.SKColors.Black);
        label.Erase(SkiaSharp.SKColors.White, new SkiaSharp.SKRectI(7, 4, 16, 21));
        if (upper) label.Erase(SkiaSharp.SKColors.White, new SkiaSharp.SKRectI(3, 10, 5, 12));
        if (lower) label.Erase(SkiaSharp.SKColors.White, new SkiaSharp.SKRectI(3, 15, 5, 17));
        Assert.Equal(expected, ArabicNumberReread.HasLabelColon(label));
    }

    [Theory]
    [InlineData("7/9", 8, 8, true)]
    [InlineData("7/9", 2, 2, false)]
    [InlineData("7/9", 2, 8, false)]
    [InlineData("7/9", 8, 2, false)]
    [InlineData("17/9", 8, 8, false)]
    [InlineData("7/9/2", 8, 8, false)]
    [InlineData("A/B", 8, 8, false)]
    public void RecoveredSlashNeedsMatchingDigitsAndTwoVisibleSpaces(string text, int left, int right, bool spaced)
    {
        using var piece = new SkiaSharp.SKBitmap(48, 24, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque);
        piece.Erase(SkiaSharp.SKColors.Black);
        foreach (int x in new[] { 2, 8 + left, 14 + left + right })
            piece.Erase(SkiaSharp.SKColors.White, new SkiaSharp.SKRectI(x, 4, x + 6, 20));
        Assert.Equal(spaced, ArabicNumberReread.HasSpacedSlash(piece, text));
    }

    [Fact]
    public void AClockNeedsSeparateInkForTheZeroAndTwoDotsForTheColon()
    {
        List<ArabicNumberReread.Glyph> clock =
        [
            new(5, 9, 15, 19, 0), new(16, 24, 9, 23, 0), new(30, 31, 12, 23, 6),
            new(36, 46, 12, 23, 0), new(49, 58, 9, 23, 0),
        ];
        Assert.Equal("٠٤:٥٢", ArabicNumberReread.Restore("٤٢", "٤٠٥٢", clock, 0.89f));
        Assert.Equal("٠٤:٥٢", ArabicNumberReread.Restore("٤", "٤:٥٢", clock, 0.89f));
        Assert.Null(ArabicNumberReread.Restore("٤٢", "٤:٥٣", clock, 0.98f));
        Assert.Null(ArabicNumberReread.Restore("٤", "٤:٥٢", clock, 0.3f));
        Assert.Null(ArabicNumberReread.Restore("٤", "٤:٥٢", [.. clock.Take(2), .. clock.Skip(3)], 0.98f));
        Assert.Equal("٤:٥٢", ArabicNumberReread.Restore("٤", "٤:٥٢", [.. clock.Skip(1)], 0.94f));
    }

    [Fact]
    public void AnIsolatedClockCannotBecomeAnIntegerWhenTheColonWasSkipped()
    {
        List<ArabicNumberReread.Glyph> clock =
        [
            new(3, 5, 6, 23, 0), new(12, 14, 6, 23, 0), new(19, 22, 10, 23, 5),
            new(30, 34, 13, 17, 0), new(43, 47, 13, 17, 0),
        ];
        Assert.Equal("١١:٠٠", ArabicNumberReread.Restore("١١٠٠", "١١٠٠", clock, 0.94f));
        Assert.Null(ArabicNumberReread.Restore("١٤١", "١٤١", clock, 0.94f));
    }

    [Fact]
    public void ADisconnectedStrokeAtTheTopOfASevenIsNotAZero()
    {
        List<ArabicNumberReread.Glyph> percentage =
        [
            new(8, 19, 7, 28, 0), new(26, 32, 11, 25, 0),
            new(34, 37, 11, 17, 0), new(43, 54, 13, 24, 0),
        ];
        Assert.Null(ArabicNumberReread.Restore("٥", "٪٧٥", percentage, 0.9f));
    }

    [Fact]
    public void ASpacedSeparatorIsNotAnExtraOne()
    {
        List<ArabicNumberReread.Glyph> counter =
        [
            new(2, 8, 9, 18, 0), new(15, 19, 8, 19, 0), new(26, 29, 10, 18, 1),
        ];
        Assert.Null(ArabicNumberReread.Restore("٨٤", "٨١٤", counter, 0.91f));
        Assert.Equal("٨ / ٤", ArabicNumberReread.Restore("٨٤", "٨/٤", counter, 0.91f));
    }

    [Theory]
    [InlineData("٣٤", 8, 8, 1, false, "٣ / ٤")]
    [InlineData("٣/٤", 8, 8, 1, true, "٣ / ٤")]
    [InlineData("٣٤", 8, 8, -1, false, null)] // Backslash
    [InlineData("٣٤", 8, 8, 0, false, null)] // Vertical bar
    [InlineData("٣/٤", 2, 2, 1, true, null)] // Tight fraction
    [InlineData("٣٤", 8, 2, 1, false, null)]
    [InlineData("٣٤", 2, 8, 1, false, null)]
    [InlineData("٣١٤", 8, 8, 1, true, null)] // Never overwrite a digit
    [InlineData("٣٠", 8, 8, 1, true, null)] // Full-height stroke cannot be zero
    [InlineData("3/4", 8, 8, 1, true, null)]
    public void CounterNeedsOneRisingStrokeAndTwoSeparatedValues(
        string text, int left, int right, int slope, bool dark, string? expected)
    {
        using var piece = new SkiaSharp.SKBitmap(56, 24, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque);
        var ink = dark ? SkiaSharp.SKColors.White : SkiaSharp.SKColors.Black;
        piece.Erase(dark ? SkiaSharp.SKColors.Black : SkiaSharp.SKColors.White);
        piece.Erase(ink, new SkiaSharp.SKRectI(2, 4, 8, 20));
        for (int y = 0; y < 16; y++)
        {
            int x = 8 + left + (slope > 0 ? (15 - y) / 3 : slope < 0 ? y / 3 : 2);
            piece.Erase(ink, new SkiaSharp.SKRectI(x, 4 + y, x + 2, 5 + y));
        }
        int last = 15 + left + right;
        piece.Erase(ink, new SkiaSharp.SKRectI(last, 4, last + 6, 20));
        var line = ArabicNumberReread.ReadCounter(piece, text, 0.92f);
        Assert.Equal(expected, line?.Chars is { } chars ? string.Concat(chars) : null);
    }

    [Fact]
    public void ThinDigitsAndRepeatedZerosStayInOneCrop()
    {
        List<int> cuts = [0, 23, 40, 58, 77, 149, 195];
        ArabicNumberReread.JoinDigits(cuts, ["٩", "١", "٠", "ط", "ا"], [15, 34, 70, 101, 107], 1);
        Assert.Equal([0, 77, 149, 195], cuts);
    }

    [Fact]
    public void OnlyTheExplicitOcrSourceNeedsTheArabicPack()
    {
        var source = LanguageData.OcrSourceLanguages.Single(l => l.Code == "AR");
        var pack = Assert.IsType<OcrLanguagePack>(source.Pack);
        Assert.Equal(["AR"], pack.Codes);
        Assert.Same(pack, OcrLanguagePacks.ForCode("ar"));
        Assert.Equal("arabic", pack.Key);
        Assert.Equal(pack.Key, OnnxOcrEngine.GetModelKeyForLanguage("ar"));
        Assert.Equal("cjk", OnnxOcrEngine.GetModelKeyForLanguage("AUTO"));
        Assert.Equal("AR", LanguageData.GetValidSourceCode("ar"));
        Assert.Equal("AR", LanguageData.GetValidTargetCode("ar"));
        Assert.Equal("Arabic", LanguageData.GetSourceDisplayName("AR", inEnglish: true));
        Assert.Equal("Arabic", LanguageData.GetTargetDisplayName("AR", inEnglish: true));
        Assert.Equal("ar", EngineLanguage.ToEngine("AR"));
        Assert.Equal("AR", LanguageData.MapSourceToTargetCode("AR"));
        Assert.Equal("ar", EngineLanguage.SourceToEngine("AR"));
        Assert.Equal("AR", EngineLanguage.FromEngine("ar-SA"));
        if (!pack.IsReady)
        {
            Assert.True(pack.ShowsDownloadMark);
            Assert.Equal("AUTO", LanguageData.GetValidOcrSourceCode("AR"));
            Assert.Equal("EN", LanguageData.GetValidRealtimeSourceCode("AR"));
        }
    }

    // Exercise the real manifest and bytes without touching an installed pack or relying
    // on the mirrors having received a release yet.
    private sealed class Mirror(bool corrupt) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            if (url.Host != "www.modelscope.cn")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var file = url.AbsolutePath.EndsWith(".onnx", StringComparison.Ordinal) ? "rec.onnx" : "dict.txt";
            var data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ocrmodels", "onnx", "arabic", file));
            if (corrupt) data[0] ^= 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArabicPack_RequiresVerifiedBytesFromTheRemainingMirror(bool corrupt)
    {
        var root = Directory.CreateTempSubdirectory("ot-ar-");
        try
        {
            var manifest = MangaModelManifest.Parse(File.ReadAllText(
                Path.Combine(AppContext.BaseDirectory, "ocrmodels", "lang-arabic.json")));
            using var mirror = new Mirror(corrupt);
            var store = new MangaModelStore(manifest, root.FullName, mirror) { RetryDelay = TimeSpan.Zero };
            var pack = new OcrLanguagePack("arabic", "S.Lang.Arabic", ["AR"], store);
            Assert.True(pack.ShowsDownloadMark);
            await pack.DownloadAsync();
            Assert.Equal(!corrupt, pack.IsReady);
            if (corrupt)
                Assert.NotNull(pack.Failure);
            else
            {
                Assert.Null(pack.Failure);
                Assert.True(File.Exists(pack.PathOf("recognizer")));
                Assert.True(File.Exists(pack.PathOf("dictionary")));
                pack.Delete();
                Assert.False(pack.IsReady);
            }
        }
        finally
        {
            if (Directory.Exists(root.FullName)) root.Delete(recursive: true);
        }
    }

    [Fact]
    public void RowsJoinFromTheRightWithoutReversingEnglishNamesOrTheNextLine()
    {
        static OcrTextBlock At(string text, int x)
        {
            var bounds = new Rect(x, 15, 82, 30);
            return new OcrTextBlock(text, bounds, LayoutScript: OcrLayoutScript.Latin,
                LayoutBounds: bounds, LayoutGlyphHeight: 21);
        }

        OcrTextBlock[] row = [At("الآن", 0), At("Alpha", 85), At("Bravo", 170), At("اختر", 255)];
        const string expected = "اختر Alpha Bravo الآن";
        Assert.Equal(expected, Assert.Single(OcrTextBlockGrouper.GroupLines(row, GroupingProfile.General)).Text);
        Assert.Equal(expected, Assert.Single(DialogueTextGrouper.Group(row)).Text);
        Assert.Equal(expected, Assert.Single(RealtimeAutoLayout.Group(row)).Text);
        Assert.Equal("الباب مغلق عد لاحقا", OcrTextBlockGrouper.JoinLines([At("الباب مغلق", 0), At("عد لاحقا", 0)]));
        Assert.Equal("التقدم: 120 / 350", ArabicReadingOrder.JoinRow(
            [At("350", 0), At("/", 85), At("120", 170), At("التقدم:", 255)]));
        Assert.Equal(2, RealtimeAutoLayout.CountMarks("انتظر، هل سمعت ذلك؟"));
    }

    [Fact]
    public void DistantLabelsStaySeparate()
    {
        static OcrTextBlock At(string text, int x)
        {
            var box = new Rect(x, 10, 84, 28);
            return new OcrTextBlock(text, box, LayoutScript: OcrLayoutScript.Latin, LayoutBounds: box, LayoutGlyphHeight: 20);
        }

        OcrTextBlock[] row = [At("خروج", 40), At("متابعة", 470)];
        Assert.Equal(2, OcrTextBlockGrouper.GroupLines(row, GroupingProfile.General).Count);
        Assert.Equal(2, DialogueTextGrouper.Group(row).Count);
    }

    [Fact]
    public void LargeLine_ThinStrokesSurviveBetweenSamplingRows()
    {
        // Each four-pixel band has the same ink coverage, but its stroke
        // moves by one source pixel between the left and right halves.
        using var line = new SkiaSharp.SKBitmap(400, 192);
        line.Erase(SkiaSharp.SKColors.Black);
        for (int y = 0; y < line.Height; y += 4)
        {
            line.Erase(SkiaSharp.SKColors.White, new SkiaSharp.SKRectI(0, y, 200, y + 1));
            line.Erase(SkiaSharp.SKColors.White, new SkiaSharp.SKRectI(200, y + 1, 400, y + 2));
        }

        using var wide = ArabicTokenReread.Widen(line, fromSource: true);
        Assert.NotNull(wide);
        using var input = wide.Resize(new SkiaSharp.SKSizeI(180, 48), OnnxOcrEngine.NetworkSampling);
        Assert.InRange(input.GetPixel(45, 24).Red, (byte)55, (byte)75);
        Assert.InRange(input.GetPixel(135, 24).Red, (byte)55, (byte)75);
    }

    [Theory]
    [InlineData(false, 192)] // Detector crop, no original pixels available.
    [InlineData(true, 144)]  // After widening, less than a twofold reduction in width.
    public void WideRead_PreservesTheExistingScaleOutsideStrongMinification(bool fromSource, int height)
    {
        using var line = new SkiaSharp.SKBitmap(400, height);
        using var wide = ArabicTokenReread.Widen(line, fromSource);
        Assert.NotNull(wide);
        Assert.Equal((720, height), (wide.Width, wide.Height));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeLine_DifferentDetectorMarginsKeepTheSameInkAndDots(bool dark)
    {
        var paper = dark ? SkiaSharp.SKColors.Black : SkiaSharp.SKColors.White;
        var ink = dark ? SkiaSharp.SKColors.White : SkiaSharp.SKColors.Black;
        using var image = new SkiaSharp.SKBitmap(440, 210, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque);
        image.Erase(paper);
        image.Erase(ink, new SkiaSharp.SKRectI(48, 81, 380, 162));
        image.Erase(ink, new SkiaSharp.SKRectI(84, 36, 98, 47));
        image.SetPixel(11, 16, ink); // A speck in the margin should not change the crop.
        using var smaller = new SkiaSharp.SKBitmap();
        Assert.True(image.ExtractSubset(smaller, new SkiaSharp.SKRectI(23, 18, 405, 183)));

        var first = ArabicInk.ContentBounds(image);
        var second = ArabicInk.ContentBounds(smaller);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.True(first.Value.Top < 36 && first.Value.Top > 16);
        Assert.Equal(first.Value.Width, second.Value.Width);
        Assert.Equal(first.Value.Height, second.Value.Height);
        Assert.Equal(first.Value.Left, second.Value.Left + 23);
        Assert.Equal(first.Value.Top, second.Value.Top + 18);
        image.Erase(paper);
        Assert.Null(ArabicInk.ContentBounds(image));
    }

    [Fact]
    public async Task Realtime_DownscaledBrightPanelKeepsBothKeyNames()
    {
        const string text = "اضغط Space للقفز أو Ctrl للانحناء";
        using var image = new Bitmap(1139, 1226, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(image))
        using (var font = new Font("Tahoma", 19, System.Drawing.FontStyle.Regular, GraphicsUnit.Pixel))
        using (var format = new StringFormat(StringFormatFlags.DirectionRightToLeft)
               { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.WhiteSmoke);
            g.DrawString(text, font, Brushes.Black, new RectangleF(88, 926, 945, 130), format);
        }

        using var service = new OcrService();
        var (primary, _) = RealtimeDetectorSize.For(image.Width, image.Height, RealtimeBlockMode.Auto);
        var live = await service.TryRecognizeAsync(image, "AR", primary, mode: RealtimeBlockMode.Auto);
        Assert.NotNull(live);
        Assert.Equal(text, Assert.Single(live).Text);
    }

    // #495. Fixed WPF pixels, digit substitution disabled. The detector
    // crop changes with margins, so do not redraw with the machine's fonts.
    [Theory]
    [InlineData("mixed-counter.png", "لديك ١٢٠ / ٣٥٠ نقطة")]
    [InlineData("standalone-counter.png", "١٢٠ / ٣٥٠")]
    [InlineData("points.png", "لديك ١٢٠ نقطة")]
    public async Task ArabicPack_RecoversIndicDigitsInBothFlows(string fixture, string expected)
    {
        using var image = new Bitmap(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Arabic", fixture));
        using var service = new OcrService();
        var (primary, _) = RealtimeDetectorSize.For(image.Width, image.Height, RealtimeBlockMode.Auto);
        var capture = await service.RecognizeAsync(image, "AR");
        var live = await service.TryRecognizeAsync(image, "AR", primary, mode: RealtimeBlockMode.Auto);
        Assert.NotNull(live);
        Assert.Equal(expected, Assert.Single(capture).Text);
        Assert.Equal(expected, Assert.Single(live).Text);
    }

    // #485. A 19 px shift moves the same HUD across the detector grid.
    // The tracker can retain a wrong first frame, so both inputs must stand alone.
    [ScreenshotTheory("arabic-hud-a-1137x1227.png", "arabic-hud-b-1137x1227.png")]
    [InlineData("arabic-hud-a-1137x1227.png")]
    [InlineData("arabic-hud-b-1137x1227.png")]
    public async Task ArabicPack_RetainsKeyNamesAndCounterOrder(string fixture)
    {
        using var image = ExternalScreenshot.Load(fixture);
        using var service = new OcrService();
        var (primary, _) = RealtimeDetectorSize.For(image.Width, image.Height, RealtimeBlockMode.Auto);
        var live = await service.TryRecognizeAsync(image, "AR", primary, mode: RealtimeBlockMode.Auto);
        Assert.NotNull(live);
        var capture = await service.RecognizeAsync(image, "AR");
        foreach (var blocks in new[] { live, capture })
        {
            var lines = blocks.Select(b => b.Text);
            Assert.Contains("التقدم: 120 / 350", lines);
            Assert.Contains("اضغط Enter لفتح الخريطة أو Esc للرجوع", lines);
        }
    }

    [Theory]
    [InlineData("البوابة مغلقة الآن", "Arial", 24)]
    [InlineData("اضغط Enter لفتح الخريطة أو Esc للرجوع", "Segoe UI", 24)]
    [InlineData("الوقت المتبقي ٠٣:٤٥", "Arial", 32)]
    [InlineData("اتصل بفريق Alpha Bravo فورا", "Times New Roman", 40)]
    [InlineData("النتيجة 12345", "Times New Roman", 40)]
    [InlineData("Press Enter to continue", "Times New Roman", 24)]
    // An incomplete first reading suppresses the live fallback. The weak
    // line below must keep its counter even when the first pass omitted it.
    [InlineData("الآن ٤٢ ثانية", "Microsoft Sans Serif", 20, 850, 100)]
    public async Task ArabicPack_ReadsTheScreenInBothFlows(
        string text, string family, int size, int width = 1120, int height = 112)
    {
        using var image = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(image))
        using (var font = new Font(family, size, System.Drawing.FontStyle.Regular, GraphicsUnit.Pixel))
        using (var format = new StringFormat(char.IsAscii(text[0]) ? 0 : StringFormatFlags.DirectionRightToLeft)
               { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.FromArgb(18, 27, 34));
            g.DrawString(text, font, Brushes.White, new RectangleF(0, 0, image.Width, image.Height), format);
        }

        using var service = new OcrService();
        var capture = await service.RecognizeAsync(image, "AR");
        var (primary, _) = RealtimeDetectorSize.For(image.Width, image.Height, RealtimeBlockMode.Auto);
        var live = await service.TryRecognizeAsync(image, "ar", primary, mode: RealtimeBlockMode.Auto);
        Assert.NotNull(live);
        foreach (var blocks in new[] { capture, live })
            Assert.Equal(text, Assert.Single(blocks).Text);
    }
}
