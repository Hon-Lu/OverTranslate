using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Media.Imaging;
using OverTranslate.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;
using Colors = System.Windows.Media.Colors;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using ImageBrush = System.Windows.Media.ImageBrush;

namespace OverTranslate.Tests;

public sealed class VerticalPaperTests
{
    private static readonly Rect Read = new(24, 25, 108, 186);
    private static readonly Rect Long = new(38, 25, 80, 170);

    private static CaptureBubbleBackdrop Scene(Rectangle dark, bool neighbour = false)
    {
        using var bitmap = new Bitmap(160, 240, PixelFormat.Format24bppRgb);
        using var mask = new ImageBuffer(bitmap.Size, PixelType.U8C1);
        using var direct = ImageBuffer.Solid(bitmap.Size, 255, 255, 255);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.White);
            graphics.FillRectangle(Brushes.Black, 62, 40, 16, 100);
        }
        var blocks = new List<TranslatedBlock> { new("原文", "畫面", Read, [Read], 20) };
        if (neighbour) blocks.Add(new("旁", "邊", new Rect(135, 70, 24, 84)) { Hidden = true });
        var cover = new RealtimeCpuBackground.RepairCoverage();
        cover.Measure(mask, direct, bitmap, blocks);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.White);
            graphics.FillRectangle(Brushes.Black, dark);
        }
        return CaptureBubbleBackdrop.FromRepaired(bitmap, cover)!;
    }

    private static byte Gray(ImageBrush brush, Rectangle area, int x, int y)
    {
        byte[] color = new byte[3];
        ((BitmapSource)brush.ImageSource).CopyPixels(
            new System.Windows.Int32Rect(x - area.X, y - area.Y, 1, 1), color, 3, 0);
        Assert.Equal(color[0], color[1]);
        Assert.Equal(color[1], color[2]);
        return color[0];
    }

    [Fact]
    public void ThreeColumnsMoveUpTogetherWithoutHidingTheDrawingBelow()
    {
        var backdrop = Scene(new Rectangle(30, 188, 100, 30));
        var plate = backdrop.PaperColumn(Read, Long, Colors.Black, 20)!.Value;
        Assert.Equal((0, -7), (plate.X, plate.Y));
        Assert.Equal(new Rectangle(38, 18, 80, 170), plate.Cells);
        Assert.True(plate.Area.Left <= Read.Left - 8);
        Assert.True(plate.Area.Contains(plate.Cells));
        Assert.Equal(0, Gray(plate.Brush, plate.Area, 60, 196));
        Assert.Equal(255, Gray(plate.Brush, plate.Area, 60, 187));
    }

    [Fact]
    public void PartialContactLiftsOnlyTheIntrudingPixelsAndNeverChangesTheReusableSource()
    {
        var backdrop = Scene(new Rectangle(90, 181, 50, 32));
        var plate = backdrop.PaperColumn(Read, Long, Colors.White, 20)!.Value;
        Assert.InRange(plate.X * plate.X + plate.Y * plate.Y, 0, 100);
        Assert.True(plate.Area.Contains(plate.Cells));
        Assert.Equal(0, Gray(plate.Brush, plate.Area, 106, 205));
        Assert.Equal(255, Gray(plate.Brush, plate.Area, 64, 140));
        Assert.Equal(190, Gray(plate.Brush, plate.Area, 100, 182));
        Assert.Equal(0, Gray(backdrop.CropBrush(plate.Area), plate.Area, 100, 182));
        Assert.True(OverlayTextColor.ContrastRatio(plate.Text, System.Windows.Media.Color.FromRgb(190, 190, 190)) >= 7);
        var repaint = Assert.IsType<ImageBrush>(backdrop.RepaintColumn(plate.Area, plate.Cells, plate.Text));
        Assert.True(repaint.IsFrozen);
        Assert.Equal(190, Gray(repaint, plate.Area, 100, 182));
        Assert.Equal(0, Gray(repaint, plate.Area, 106, 205));
        var next = Scene(new Rectangle(10, 10, 140, 200));
        var changed = Assert.IsType<SolidColorBrush>(next.RepaintColumn(plate.Area, plate.Cells, plate.Text));
        Assert.True(OverlayTextColor.ContrastRatio(plate.Text, changed.Color) >= 4.5);
    }

    [Fact]
    public void CentralIntrusionOrNearbyHiddenBlockRequiresTheUsualCard()
    {
        var crossing = Scene(new Rectangle(67, 25, 4, 190));
        Assert.Null(crossing.PaperColumn(Read, Long, Colors.Black, 20));
        var beside = Scene(new Rectangle(30, 188, 100, 30), true);
        Assert.False(beside.HasPaper(Read));
        Assert.Null(beside.PaperColumn(Read, Long, Colors.Black, 20));
        Assert.Null(crossing.PaperColumn(Read, new Rect(-100, 20, 80, 156), Colors.Black, 20));
    }
}
