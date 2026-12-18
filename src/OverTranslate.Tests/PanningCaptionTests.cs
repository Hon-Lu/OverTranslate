using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class PanningCaptionTests
{
    private static readonly long Step = Stopwatch.Frequency / 6;
    private static readonly OcrTextBlock Line = new("caption", new System.Windows.Rect(210, 155, 430, 54));

    private static Bitmap Picture(int dx, int dy, string? text = null, bool travels = false, bool rule = false)
    {
        var frame = new Bitmap(900, 394, PixelFormat.Format32bppArgb);
        frame.SetResolution(96, 96);
        using var g = Graphics.FromImage(frame);
        g.Clear(Color.MidnightBlue);
        var random = new Random(74);
        for (int i = 0; i < 2200; i++)
            g.FillRectangle(i % 3 == 0 ? Brushes.Gainsboro : Brushes.SteelBlue,
                random.Next(1100) - dx, random.Next(570) - dy, 20, 20);
        if (rule) g.FillRectangle(Brushes.White, 0, 72, 900, 3);
        if (text != null)
        {
            int x = 210 - (travels ? dx : 0), y = 155 - (travels ? dy : 0);
            g.FillRectangle(Brushes.Black, x, y, 430, 54);
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            using var font = new Font("Arial", 34, FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString(text, font, Brushes.White, x, y);
        }
        return frame;
    }

    [Theory]
    [InlineData(12, 0)]
    [InlineData(0, 15)]
    public void NewCaptionOverAPanIsReadableBeforeTheSceneStops(int sx, int sy)
    {
        var follow = new RealtimeScrollFollow(0, (_, _) => { });
        using var a = Picture(0, 0, "Tell me a story.");
        follow.Observe(a, 0, true);
        follow.Track(1, [Line], a, follow.BeginRead());
        follow.Publish(1, [new TranslatedBlock(Line.Text, "字幕", Line.Bounds)], 0);
        for (int i = 1; i <= 4; i++)
        {
            using var gap = Picture(i * sx, i * sy);
            Assert.Equal(ScrollPace.Scrolling, follow.Observe(gap, i * Step, true));
        }
        Assert.True(follow.TakeReadAfresh());
        using var first = Picture(5 * sx, 5 * sy, "Open the book.");
        using var next = Picture(6 * sx, 6 * sy, "Open the book.");
        follow.Observe(first, 5 * Step, true);
        Assert.Equal(ScrollPace.Readable, follow.Observe(next, 6 * Step, true));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public void MovingPageIsNotMistakenForACaption(bool captions, bool panel, bool rule)
    {
        var follow = new RealtimeScrollFollow(0, (_, _) => { });
        for (int i = 0; i < 9; i++)
        {
            using var frame = Picture(i * 16, 0, panel || !captions ? "On the list" : null, panel, rule);
            var pace = follow.Observe(frame, Step * i, captions);
            if (i > 0) Assert.Equal(ScrollPace.Scrolling, pace);
        }
    }

    [Fact]
    public void RepeatingTheSameFrameCannotConfirmAPossibleCaption()
    {
        var follow = new RealtimeScrollFollow(0, (_, _) => { });
        using var first = Picture(0, 0);
        using var next = Picture(15, 0, "Open the book.");
        follow.Observe(first, 0, true);
        Assert.Equal(ScrollPace.Scrolling, follow.Observe(next, Step, true));
        Assert.Equal(ScrollPace.Scrolling, follow.Observe(next, Step + Stopwatch.Frequency / 30, true));
    }

    [Fact]
    public void AStaticHeadingDoesNotMakeTextBeingFollowedReadable()
    {
        var follow = new RealtimeScrollFollow(0, (_, _) => { });
        for (int i = 0; i < 5; i++)
        {
            using var frame = Picture(i * 33, 0, "On the list", true);
            using (var g = Graphics.FromImage(frame))
            {
                using var font = new Font("Arial", 27, FontStyle.Bold, GraphicsUnit.Pixel);
                g.DrawString("Page heading", font, Brushes.White, 250, 310);
            }
            var pace = follow.Observe(frame, Step * i, true);
            if (i == 0)
            {
                follow.Track(1, [Line], frame, follow.BeginRead());
                follow.Publish(1, [new TranslatedBlock(Line.Text, "字幕", Line.Bounds)], 0);
            }
            else Assert.Equal(ScrollPace.Scrolling, pace);
        }
    }
}
