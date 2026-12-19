using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using OverTranslate.Views.Overlay;
using OverTranslate.Views.Realtime;
using Xunit;
using Canvas = System.Windows.Controls.Canvas;
using Colors = System.Windows.Media.Colors;

namespace OverTranslate.Tests;

public sealed class HiddenColumnTests
{
    private static readonly Rect Column = new(44, 36, 42, 128);

    private static Bitmap Frame()
    {
        var bitmap = new Bitmap(280, 200, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.White);
        for (int y = 50; y <= 150; y += 25)
        {
            g.FillRectangle(Brushes.Black, 63, y - 9, 4, 18);
            g.FillRectangle(Brushes.Black, 55, y - 2, 20, 4);
        }
        g.FillRectangle(Brushes.Black, 212, 60, 4, 18);
        return bitmap;
    }

    private static List<TranslatedBlock> Lines(int x, bool hide)
    {
        var number = new Rect(x, 52, 26, 42);
        return
        [
            new("甲乙丙丁戊", "回家吧", Column, [Column], 23, Colors.White, Colors.Black),
            new("7", "7", number, [number], 20, Colors.White, Colors.Black) { Hidden = hide },
        ];
    }

    [Theory]
    [InlineData(90, false)]
    [InlineData(200, true)]
    public void OmittedNumbersOnlyReserveTheirOwnSpace(int x, bool expected)
    {
        using var frame = Frame();
        var lines = Lines(x, true);
        var coverage = new RealtimeCpuBackground.RepairCoverage { Obstacles = lines };
        using var repaired = RealtimeCpuBackground.Repair(frame, [lines[0]], coverage: coverage);
        Assert.Equal(expected, coverage.Paper(Column));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TogglingADistantNumberKeepsThePaperColumn(bool capture)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { CheckToggle(capture); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        if (failure is not null) throw failure;
    }

    private static void CheckToggle(bool capture)
    {
        using var frame = Frame();
        var lines = Lines(200, false);
        var backdrop = CaptureBubbleBackdrop.Create(frame, lines)!;
        Assert.True(backdrop.HasPaper(Column));
        var bounds = new Rectangle(0, 0, frame.Width, frame.Height);
        Window window = capture
            ? new OverlayWindow(lines, [], 0, 0, frame.Width, frame.Height, "JA", "ZH-HANT", true, backdrop)
            : new RealtimeBlockWindow(1, bounds, _ => Frame(), "JA", "ZH-HANT", "#FAFAFA", "#000000", 72,
                naturalBackground: true, orientation: RealtimeTextOrientation.Vertical);
        try
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = window.GetType();
            var canvas = (Canvas)window.FindName(capture ? "BubbleBackgroundCanvas" : "ScrimCanvas");
            if (capture)
            {
                type.GetField("_physBounds", flags)!.SetValue(window, bounds);
                type.GetField("_isLoaded", flags)!.SetValue(window, true);
                canvas.Visibility = Visibility.Hidden;
            }

            Rect Surface(bool hide)
            {
                var next = Lines(200, hide);
                if (window is OverlayWindow overlay) overlay.ApplyHidden(next);
                else
                {
                    ((RealtimeBlockWindow)window).SetLines(next);
                    type.GetMethod("Rebuild", flags)!.Invoke(window, null);
                }
                Assert.Equal(hide ? 1 : 2, canvas.Children.Count);
                Border plate = capture
                    ? Assert.IsType<OverTranslate.Controls.BalloonSurface>(canvas.Children[0])
                    : Assert.IsType<Border>(canvas.Children[0]);
                return new Rect(Canvas.GetLeft(plate), Canvas.GetTop(plate), plate.Width, plate.Height);
            }

            var original = Surface(false);
            Assert.Equal(original, Surface(true));
            Assert.Equal(original, Surface(false));
        }
        finally { window.Close(); }
    }
}
