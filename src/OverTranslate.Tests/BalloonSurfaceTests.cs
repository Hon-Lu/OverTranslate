using System.Drawing;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using System.Runtime.ExceptionServices;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverTranslate.Controls;
using OverTranslate.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Brushes = System.Windows.Media.Brushes;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public sealed class BalloonSurfaceTests
{
    private static BitmapSource Patch(int width, int height, int blackFrom, bool live = false)
    {
        int bpp = live ? 4 : 3;
        var buffer = new byte[width * height * bpp];
        for (int i = 0; i < width * height; i++)
        {
            if (i / width < blackFrom) Array.Fill<byte>(buffer, 255, i * bpp, 3);
            if (live) buffer[i * bpp + 3] = 255;
        }
        return BitmapSource.Create(width, height, 96, 96,
            live ? PixelFormats.Bgra32 : PixelFormats.Bgr24, null, buffer, width * bpp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyDarkContactGetsBacking(bool live) => OnSta(() =>
    {
        var page = new BalloonSurface();
        var original = Patch(60, 40, 20, live);
        var mask = new byte[60 * 40];
        mask[18 * 60 + 18] = 255;
        Assert.Same(original, page.Protect(original, mask, 60, 40, Colors.Black));
        mask[22 * 60 + 22] = 220;
        mask[22 * 60 + 38] = 200;
        Assert.Same(original, page.Protect(original, mask, 60, 40, Colors.Yellow));
        var image = page.Protect(original, mask, 60, 40, Colors.Black);
        Assert.NotSame(original, image);
        Assert.True(page.Background.IsFrozen);
        int bpp = live ? 4 : 3;
        var data = new byte[mask.Length * bpp];
        image.CopyPixels(data, bpp * 60, 0);
        byte Level(int x, int y) => data[(y * 60 + x) * bpp];
        Assert.Equal(245, Level(22, 22));
        Assert.Equal(245, Level(38, 22));
        Assert.InRange(Level(25, 22), 1, 244);
        Assert.Equal(0, Level(30, 22));
        Assert.Equal(0, Level(22, 30));
        Assert.Equal(255, Level(22, 19));
        if (live) Assert.Equal(255, data[(22 * 60 + 22) * 4 + 3]);
    });

    [Fact]
    public void ANewFrameUsesTheSameGlyphsAndDropsObsoleteBacking() => OnSta(() =>
    {
        var canvas = new Canvas();
        var dark = new ImageBrush(Patch(240, 64, 30));
        var paper = new BalloonSurface { Width = 240, Height = 64, Background = dark };
        canvas.Children.Add(paper);
        var body = new TextBlock { Text = "藥品  лекарство", Foreground = Brushes.Black, FontSize = 24 };
        var glyph = Assert.IsType<GlyphOutline>(GlyphOutline.Automatic(body, true));
        Canvas.SetLeft(glyph, 14);
        Canvas.SetTop(glyph, 18);
        canvas.Children.Add(glyph);
        var plan = Assert.IsType<OverlayInkPlan>(OverlayInkPlan.Create(paper, [glyph]));
        Assert.NotSame(dark, paper.Background);
        var size = glyph.DesiredSize;
        var bright = new ImageBrush(Patch(240, 64, 64, true));
        plan.Refresh(paper.Background = bright);
        Assert.Same(bright, paper.Background);
        plan.Refresh(paper.Background = dark);
        Assert.NotSame(dark, paper.Background);
        Assert.Same(body, glyph.Child);
        Assert.Equal(size, glyph.DesiredSize);
        Assert.Equal(Colors.Black, ((SolidColorBrush)body.Foreground).Color);
        Assert.False(glyph.HasEdge);
        plan.Refresh(paper.Background = new SolidColorBrush(Colors.Black));
        Assert.True(glyph.HasEdge);
        plan.Refresh(paper.Background = dark);
        Assert.NotSame(dark, paper.Background);
        Assert.True(glyph.HasEdge);
    });

    [Fact]
    public void ARowCanMoveToPaperButNotOntoAHiddenNeighbour() => OnSta(() =>
    {
        var image = Patch(120, 80, 52);
        var mask = new byte[120 * 80];
        mask[55 * 120 + 60] = 255;
        Rect box = new(10, 20, 100, 40);
        var page = new BalloonSurface();
        page.Reserve(box, box, []);
        Assert.Equal(-4, page.ClearOffset(image, mask, 120, 80));
        page.Reserve(box, box, [new TranslatedBlock("123", "123", new Rect(25, 0, 12, 19)) { Hidden = true }]);
        Assert.Equal(0, page.ClearOffset(image, mask, 120, 80));
    });

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void RecogniseCurvedPaperWithNoSourcePitchOnlyAfterErasure(bool arc, bool erased, bool expected)
    {
        using var original = new Bitmap(250, 180, PixelFormat.Format24bppRgb);
        using var clean = ImageBuffer.Solid(original.Size, 255, 255, 255);
        using var mask = new ImageBuffer(original.Size, PixelType.U8C1);
        var box = new Rect(52, 50, 146, 80);
        using (var g = Graphics.FromImage(original))
        {
            g.Clear(System.Drawing.Color.White);
            if (erased) for (int i = 0; i < 8; i++)
                g.FillRectangle(System.Drawing.Brushes.Black, 60 + 16 * i, 59, 7, 45);
        }
        for (int y = 0; y < original.Height; y++)
        {
            int x = 15 + (arc ? (y - 90) * (y - 90) / 110 : 0);
            clean.RowSpan(y).Slice(3 * x, 6).Clear();
            clean.RowSpan(y).Slice(3 * (248 - x), 6).Clear();
        }
        var coverage = new RealtimeCpuBackground.RepairCoverage();
        coverage.Measure(mask, clean, original, [new TranslatedBlock("원문", "translate", box)], clean);
        Assert.Equal(expected, coverage.RowPaper(box));
    }

    [Theory]
    [InlineData(180, 48, false)]
    [InlineData(112, 166, true)]
    public void WhitePaperMayHaveCornersOutsideTheBalloon(int width, int height, bool grouped)
    {
        using var original = new Bitmap(280, 260, PixelFormat.Format24bppRgb);
        using var paper = ImageBuffer.Solid(original.Size, 255, 255, 255);
        using var mask = new ImageBuffer(original.Size, PixelType.U8C1);
        var box = new Rect(140 - width / 2, 130 - height / 2, width, height);
        using (var g = Graphics.FromImage(original))
        {
            g.Clear(System.Drawing.Color.White);
            for (int i = -3; i <= 3; i++)
                g.FillRectangle(System.Drawing.Brushes.Black, 138 + 12 * i, 112, 4, 36);
        }
        for (int y = 0; y < original.Height; y++)
        for (int x = 0; x < original.Width; x++)
        {
            double dx = (x - 140.0) / (.55 * width), dy = (y - 130.0) / (.56 * height);
            if (dx * dx + dy * dy >= 1) paper.RowSpan(y).Slice(x * 3, 3).Clear();
        }
        var block = new TranslatedBlock("Original", "譯文", box,
            grouped ? [new Rect(84, 47, 112, 83), new Rect(84, 130, 112, 83)] : [box]);
        bool HasRow()
        {
            var coverage = new RealtimeCpuBackground.RepairCoverage();
            coverage.Measure(mask, paper, original, [block], paper);
            return coverage.RowPaper(box);
        }
        Assert.True(HasRow());
        mask.RowSpan(130)[140] = 255;
        Assert.False(HasRow());
        mask.RowSpan(130)[140] = 0;
        paper.RowSpan(130).Slice(140 * 3, 3).Clear();
        Assert.False(HasRow());
    }

    [Fact]
    public void HiddenCaptureNumbersAreExcludedAtPhysicalCoordinates() => OnSta(() =>
    {
        using var original = new Bitmap(140, 100, PixelFormat.Format24bppRgb);
        var page = CaptureBubbleBackdrop.FromRepaired(original)!;
        var hidden = new TranslatedBlock("7", "7", new Rect(60, 45, 25, 30)) { Hidden = true };
        var layer = BalloonSurface.Place(page, new Rectangle(10, 20, 110, 75), 1.25, 1.25, 300, 200, [hidden]);
        Assert.True(layer.Clip.FillContains(new System.Windows.Point(14, 16)));
        Assert.False(layer.Clip.FillContains(new System.Windows.Point(46, 24)));
        Assert.Equal(248, Canvas.GetLeft(layer));
    });

    [Fact]
    public void ShorterTranslationDoesNotExposeAnAdjacentCardOverTheLowerRim()
    {
        using var image = new Bitmap(360, 340, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(image))
        {
            g.Clear(System.Drawing.Color.LightBlue);
            g.FillEllipse(System.Drawing.Brushes.White, 20, 20, 320, 300);
            g.DrawEllipse(System.Drawing.Pens.Black, 20, 20, 320, 300);
        }
        var page = CaptureBubbleBackdrop.FromRepaired(image)!;
        Rect read = new(60, 84, 240, 160);
        var area = page.RowArea(read, new Rect(60, 84, 240, 142));
        Assert.True(area.Contains(180, 320));
        Assert.InRange(area.Bottom, 321, 328);
    }

    private static void OnSta(Action test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
