using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using OverTranslate.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using OverTranslate.Views.Realtime;
using Xunit;
using Rect = System.Windows.Rect;
using Colors = System.Windows.Media.Colors;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using ImageBrush = System.Windows.Media.ImageBrush;
using Border = System.Windows.Controls.Border;

namespace OverTranslate.Tests;

public sealed class DisplayRepairTests
{
    private static readonly Rect Column = new(20, 12, 36, 82);
    private static readonly Rect Line = new(12, 32, 80, 22);

    private static Bitmap Frame(Color colour)
    {
        var image = new Bitmap(108, 106, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(image);
        g.Clear(colour);
        return image;
    }

    private static CaptureBubbleBackdrop ColumnScene(bool conflict = false, bool residual = false)
    {
        var block = new TranslatedBlock("原文", "譯文", Column, [Column], 16);
        using var original = Frame(Color.White);
        using (var g = Graphics.FromImage(original)) g.FillRectangle(Brushes.Black, 33, 26, 8, 42);
        using var mask = new ImageBuffer(original.Size, PixelType.U8C1);
        if (residual) mask.RowSpan(40)[35] = 255;
        using var direct = ImageBuffer.Solid(original.Size, 255, 255, 255);
        var coverage = new RealtimeCpuBackground.RepairCoverage();
        coverage.Measure(mask, direct, original, [block]);
        using var restored = Frame(Color.White);
        if (conflict)
            using (var g = Graphics.FromImage(restored)) g.FillRectangle(Brushes.Black, 20, 12, 14, 60);
        return CaptureBubbleBackdrop.FromRepaired(restored, coverage)!;
    }

    [Fact]
    public void SpillRequiresAnActualMaskAndAnUnobstructedEdge()
    {
        var block = new TranslatedBlock("text", "譯文", Line, [Line]);
        using var frame = Frame(Color.White);
        using var direct = ImageBuffer.Solid(frame.Size, 255, 255, 255);
        using var mask = new ImageBuffer(frame.Size, PixelType.U8C1);
        var coverage = new RealtimeCpuBackground.RepairCoverage();
        mask.RowSpan(42)[51] = 255;
        coverage.Measure(mask, direct, frame, [block]);
        Assert.Null(coverage.Outer(Line));
        mask.RowSpan(42)[107] = 255;
        coverage.Measure(mask, direct, frame, [block]);
        Assert.Equal(Rectangle.FromLTRB(12, 32, 108, 54), coverage.Outer(Line));
        var backdrop = CaptureBubbleBackdrop.FromRepaired(frame, coverage)!;
        Assert.NotNull(backdrop.RepairGuard(Line, Line));
        Assert.Null(backdrop.RepairGuard(Line, new Rect(0, 0, 108, 106)));

        var blocked = new RealtimeCpuBackground.RepairCoverage();
        blocked.Measure(mask, direct, frame, [block, new("9", "9", new Rect(100, 35, 8, 14)) { Hidden = true }]);
        Assert.Null(blocked.Outer(Line));
    }

    [Fact]
    public void EmptyTranslationAndUnrepairedPixelsCannotCreatePaper()
    {
        var missing = ColumnScene(residual: true);
        Assert.False(missing.HasPaper(Column));
        var scene = ColumnScene();
        Assert.True(scene.HasPaper(Column));
        Assert.Null(scene.PaperColumn(Column, Rect.Empty, Colors.White, 20));
        Assert.Null(scene.PaperColumn(Column, new Rect(20, 10, 80, 60), Colors.White, 20));
        using var frame = Frame(Color.Black);
        using var mask = new ImageBuffer(frame.Size, PixelType.U8C1);
        using var prepared = ImageBuffer.Solid(frame.Size, 255, 255, 255);
        var coverage = new RealtimeCpuBackground.RepairCoverage();
        coverage.Measure(mask, prepared, frame, [new TranslatedBlock("原文", "  ", Column, [Column], 16)]);
        Assert.False(coverage.Paper(Column));
    }

    [Fact]
    public void ColumnGoesOnlyWhereEveryLetterIsLegible()
    {
        var scene = ColumnScene(conflict: true);
        var picked = scene.PaperColumn(Column, new Rect(30, 20, 14, 44), Colors.White, 16);
        Assert.NotNull(picked);
        var paper = picked.Value;
        Assert.Equal((4, 0), (paper.X, paper.Y));
        Assert.True(paper.Area.Contains(paper.Cells));
        Assert.True(OverlayTextColor.ContrastRatio(Colors.White, paper.Text) >= 7);
        Assert.Null(scene.PaperColumn(Column, new Rect(22, 20, 18, 40), Colors.Black, 16));
    }

    [Fact]
    public void DarkRefreshReplacesOldPaperAndBrightRefreshRestoresTheCrop()
    {
        var scene = ColumnScene();
        var paper = scene.PaperColumn(Column, new Rect(28, 24, 16, 44), Colors.Black, 16)!.Value;
        using var dark = Frame(Color.Black);
        var changed = CaptureBubbleBackdrop.FromRepaired(dark)!;
        var fallback = Assert.IsType<SolidColorBrush>(changed.RepaintColumn(paper.Area, paper.Cells, paper.Text));
        Assert.True(fallback.IsFrozen);
        Assert.True(OverlayTextColor.ContrastRatio(paper.Text, fallback.Color) >= 4.5);
        using var cream = Frame(Color.FromArgb(251, 243, 214));
        var again = CaptureBubbleBackdrop.FromRepaired(cream)!;
        var image = Assert.IsType<ImageBrush>(again.RepaintColumn(paper.Area, paper.Cells, paper.Text));
        Assert.True(image.IsFrozen);
        var pixels = new byte[3];
        ((BitmapSource)image.ImageSource).CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), pixels, 3, 0);
        Assert.Equal(new byte[] { 214, 243, 251 }, pixels);
    }

    [Theory]
    [InlineData(1.25, RealtimeBlockMode.Subtitle)]
    [InlineData(1.75, RealtimeBlockMode.Panel)]
    public void NaturalCropMatchesThePhysicalBitmapExactly(double dpi, RealtimeBlockMode mode)
    {
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                var window = new RealtimeBlockWindow(1, new Rectangle(0, 0, 108, 106), _ => Frame(Color.Teal),
                    "JA", "ZH-HANT", "#FFFFFF", "#000000", 70, naturalBackground: true, mode: mode);
                try
                {
                    var flags = BindingFlags.NonPublic | BindingFlags.Instance;
                    var type = window.GetType();
                    type.GetField("_dpiX", flags)!.SetValue(window, dpi);
                    type.GetField("_dpiY", flags)!.SetValue(window, dpi);
                    window.SetLines([new("原文", "譯", new Rect(21.2, 30.3, 65.3, 26.2))]);
                    type.GetMethod("Rebuild", flags)!.Invoke(window, null);
                    var canvas = (Canvas)window.FindName("ScrimCanvas");
                    var layer = Assert.IsType<Border>(Assert.Single(canvas.Children));
                    var brush = Assert.IsType<ImageBrush>(layer.Background);
                    var image = (BitmapSource)brush.ImageSource;
                    Assert.Equal(image.PixelWidth, layer.Width * dpi, 6);
                    Assert.Equal(image.PixelHeight, layer.Height * dpi, 6);
                    Assert.Equal(Math.Round(Canvas.GetTop(layer) * dpi), Canvas.GetTop(layer) * dpi, 6);
                    Assert.Equal(Math.Round(Canvas.GetLeft(layer) * dpi), Canvas.GetLeft(layer) * dpi, 6);
                }
                finally { window.Close(); }
            }
            catch (Exception error) { failure = error; }
        });
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        worker.Join();
        Assert.Null(failure);
    }
}
