using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class StationaryCaptionTests
{
    private static readonly OcrTextBlock Caption = new("caption", new System.Windows.Rect(100, 125, 310, 46));

    private static Bitmap Frame(int offset, bool moveText = false)
    {
        var frame = new Bitmap(540, 300, PixelFormat.Format32bppArgb);
        frame.SetResolution(96, 96);
        using var g = Graphics.FromImage(frame);
        g.Clear(Color.Navy);
        var random = new Random(43);
        for (int i = 0; i < 640; i++)
            g.FillRectangle(Brushes.SteelBlue, random.Next(650) - offset, random.Next(300), 9, 11);

        int x = 100 - (moveText ? offset : 0);
        g.FillRectangle(Brushes.Black, x, 125, 310, 46);
        g.TextRenderingHint = TextRenderingHint.AntiAlias;
        using var font = new Font("Arial", 30, FontStyle.Bold, GraphicsUnit.Pixel);
        g.DrawString("A line of dialogue", font, Brushes.White, x, 125);
        return frame;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ACaptionReadDuringAPanNeedsNoRereadWhenItStayedPut(bool hide, bool stillPanning)
    {
        IReadOnlyList<TranslatedBlock> drawn = [];
        var follow = new RealtimeScrollFollow(0, (lines, _) => drawn = lines, hide);
        var step = Stopwatch.Frequency / 6;
        using var first = Frame(0);
        using var read = Frame(8);
        using var during = Frame(16);
        using var after = Frame(stillPanning ? 24 : 16);
        follow.Observe(first, 0);
        follow.Observe(read, step);
        var start = follow.BeginRead();
        follow.Observe(during, 2 * step);
        follow.Track(1, [Caption], read, start);
        follow.Publish(1, [new TranslatedBlock(Caption.Text, "字幕", Caption.Bounds)], 0);

        Assert.Equal(ScrollPace.Readable, follow.Observe(after, 3 * step));
        Assert.Equal(Caption.Bounds, Assert.Single(drawn).Bounds);
        Assert.False(follow.TakeReadAfresh());
    }

    [Fact]
    public void TextCarriedWithThePageDuringTheReadStillNeedsAFreshPass()
    {
        IReadOnlyList<TranslatedBlock> drawn = [];
        var follow = new RealtimeScrollFollow(0, (lines, _) => drawn = lines);
        var step = Stopwatch.Frequency / 6;
        using var read = Frame(0, moveText: true);
        using var during = Frame(16, moveText: true);
        using var after = Frame(32, moveText: true);
        follow.Observe(read, 0);
        var start = follow.BeginRead();
        follow.Observe(during, step);
        follow.Track(1, [Caption], read, start);
        follow.Publish(1, [new TranslatedBlock(Caption.Text, "字幕", Caption.Bounds)], 0);

        Assert.Equal(ScrollPace.Scrolling, follow.Observe(after, 2 * step));
        Assert.Empty(drawn);
        Assert.True(follow.TakeReadAfresh());
        Assert.Equal(ScrollPace.Readable, follow.Observe(after, 3 * step));
        Assert.Equal(Caption.Bounds.Left - 32, Assert.Single(drawn).Bounds.Left);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACaptionLostDuringTheReadIsClearedAndReadAgain(bool stillPanning)
    {
        IReadOnlyList<TranslatedBlock> drawn = [];
        var follow = new RealtimeScrollFollow(0, (lines, _) => drawn = lines);
        var step = Stopwatch.Frequency / 6;
        using var read = Frame(0);
        using var during = Frame(8);
        using var after = Frame(stillPanning ? 16 : 8);
        using (var g = Graphics.FromImage(during))
            g.FillRectangle(Brushes.Navy, 50, 110, 400, 100);
        using (var g = Graphics.FromImage(after))
            g.FillRectangle(Brushes.Navy, 50, 110, 400, 100);

        follow.Observe(read, 0);
        var start = follow.BeginRead();
        follow.Observe(during, step);
        follow.Track(1, [Caption], read, start);
        follow.Publish(1, [new TranslatedBlock(Caption.Text, "字幕", Caption.Bounds)], 0);
        follow.Observe(after, 2 * step);

        Assert.Empty(drawn);
        Assert.True(follow.TakeReadAfresh());
    }
}
