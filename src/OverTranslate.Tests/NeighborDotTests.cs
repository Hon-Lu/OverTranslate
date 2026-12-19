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
using Border = System.Windows.Controls.Border;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public sealed class NeighborDotTests
{
    private const int Width = 334, Height = 124, TipX = 265, Y = 62;
    private static readonly Rect Line = new(42, 42, 216, 40);
    private static Rect Flip(Rect r) => new(Width - r.Right, r.Top, r.Width, r.Height);

    private static Bitmap Scene(bool mirror, int offset = 0, bool following = false)
    {
        using var source = new Bitmap(Width, Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(source)) g.Clear(Color.FromArgb(22, 22, 22));
        for (int i = following ? -1 : 0; i < 7; i++)
            for (int y = -3; y <= 3; y++)
                for (int x = -3; x <= 3; x++)
                {
                    if (x * x + y * y > 9) continue;
                    int u = TipX - i * 16 + x;
                    source.SetPixel(mirror ? Width - 1 - u : u, Y + y + (i == 0 ? offset : 0), Color.White);
                }
        return (Bitmap)source.Clone();
    }

    [Theory]
    [InlineData(false, 18, 0, false, true)]
    [InlineData(true, 18, 0, false, true)]
    [InlineData(false, 6, 0, false, false)]
    [InlineData(true, 6, 0, false, false)]
    [InlineData(false, 18, 6, false, false)]
    [InlineData(true, 18, 6, false, false)]
    [InlineData(false, 18, 0, true, false)]
    [InlineData(true, 18, 0, true, false)]
    public void ConfirmedDotStaysOutsideOmittedSource(bool mirror, int gap, int offset, bool following, bool accept)
    {
        var second = new Rect(Line.Right + gap, Line.Y, 40, 40);
        var line = mirror ? Flip(Line) : Line;
        var current = new TranslatedBlock("A", "譯", line, [line]);
        var omitted = new TranslatedBlock("7", "7", mirror ? Flip(second) : second) { Hidden = true };
        using var frame = Scene(mirror, offset, following);
        var coverage = new RealtimeCpuBackground.RepairCoverage { Obstacles = [current, omitted] };
        using var clean = RealtimeCpuBackground.Repair(frame, [current], coverage: coverage);
        Assert.Null(coverage.Outer(line));
        var ends = coverage.Ends(line);
        Assert.Equal(accept, ends.Count == 1);
        if (!accept) return;
        var dot = Assert.Single(ends);
        int x = mirror ? Width - 1 - TipX : TipX;
        Assert.True(dot.Contains(x, Y));
        Assert.InRange(dot.Width, 5, 13);
        Assert.InRange(dot.Height, 5, 13);
        Assert.True(dot.Left >= omitted.Bounds.Right || dot.Right <= omitted.Bounds.Left);
        Assert.True(clean.GetPixel(x, Y).G < 80);
        Assert.Equal(255, frame.GetPixel(x, Y).G);
    }

    [Fact]
    public void ProbeRequiresMaskAndLeavesTheMaskUnchanged()
    {
        using var source = ImageBuffer.Solid(new Size(Width, Height), 25, 25, 25);
        using var mask = new ImageBuffer(Width, Height, PixelType.U8C1);
        var line = new CpuTextRegion(Line.Left, Line.Top, Line.Width, Line.Height, null);
        for (int i = 0; i < 7; i++)
            for (int y = -3; y <= 3; y++)
                for (int x = -3; x <= 3; x++)
                {
                    if (x * x + y * y > 9) continue;
                    int u = TipX - i * 16 + x;
                    source.RowSpan(Y + y).Slice(u * 3, 3).Fill(255);
                    if (i != 0) mask.RowSpan(Y + y)[u] = 255;
                }
        Assert.Null(CpuTextMask.CoveredDot(source, mask, line, 1));
        mask.RowSpan(Y)[TipX] = 255;
        using var before = mask.Clone();
        Assert.NotNull(CpuTextMask.CoveredDot(source, mask, line, 1));
        Assert.Null(CpuTextMask.CoveredDot(source, mask, line, -1));
        Assert.Null(CpuTextMask.CoveredDot(source, mask, line, 0));
        for (int y = 0; y < Height; y++)
            Assert.True(before.RowSpan(y).SequenceEqual(mask.RowSpan(y)));
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.75)]
    public void RebuildCanRemoveTheGuardWhenTheEndNoLongerMatches(double dpi)
    {
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                int delta = 0;
                var window = new RealtimeBlockWindow(1, new Rectangle(0, 0, Width, Height),
                    _ => Scene(false, delta), "JA", "ZH-HANT", "#FFFFFF", "#000000", 72,
                    naturalBackground: true, mode: RealtimeBlockMode.Panel);
                try
                {
                    var flags = BindingFlags.NonPublic | BindingFlags.Instance;
                    var type = window.GetType();
                    type.GetField("_dpiX", flags)!.SetValue(window, dpi);
                    type.GetField("_dpiY", flags)!.SetValue(window, dpi);
                    window.SetLines([new("A", "譯", Line, [Line]),
                        new("7", "7", new Rect(276,42,40,40)) { Hidden = true }]);
                    foreach (int y in new[] { 0, 6, 0 })
                    {
                        delta = y;
                        type.GetMethod("Rebuild", flags)!.Invoke(window, null);
                        var canvas = (Canvas)window.FindName("ScrimCanvas");
                        var layer = Assert.IsType<Border>(Assert.Single(canvas.Children));
                        var brush = Assert.IsType<System.Windows.Media.ImageBrush>(layer.Background);
                        var picture = Assert.IsAssignableFrom<BitmapSource>(brush.ImageSource);
                        Assert.Equal(picture.PixelWidth, layer.Width * dpi, 6);
                        Assert.Equal(delta == 0, layer.Clip != null);
                        Assert.Equal(delta == 0, picture.PixelWidth > Line.Width);
                    }
                }
                finally { window.Close(); }
            }
            catch (Exception e) { failure = e; }
        });
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        worker.Join();
        Assert.Null(failure);
    }
}
