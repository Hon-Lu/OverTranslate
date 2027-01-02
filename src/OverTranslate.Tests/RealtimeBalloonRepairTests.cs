using System.Drawing;
using System.Drawing.Imaging;
using OverTranslate.Imaging;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

public class RealtimeBalloonRepairTests
{
    private static readonly Rect[] Rows = [new(35, 26, 84, 22), new(47, 56, 60, 22)];

    // The contour runs one clean pixel from the first row. The mark in the gap
    // between rows belongs to the illustration, even though it is in the group.
    private static Bitmap Page(int paper, bool lettering)
    {
        var frame = new Bitmap(157, 108, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(frame);
        g.Clear(Color.FromArgb(paper, paper, paper));
        var ink = paper > 128 ? Brushes.Black : Brushes.White;
        g.FillRectangle(ink, 33, 22, 1, 31);
        g.FillRectangle(ink, 62, 50, 19, 2);
        if (!lettering) return frame;

        int edge = paper > 128 ? paper - 20 : paper + 20;
        using var fringe = new SolidBrush(Color.FromArgb(edge, edge, edge));
        foreach (var row in Rows)
            for (int x = (int)row.Left + 5; x < row.Right - 5; x += 12)
            {
                g.FillRectangle(fringe, x - 2, (int)row.Top + 2, 7, 18);
                g.FillRectangle(ink, x, (int)row.Top + 4, 3, 14);
            }
        return frame;
    }

    [Theory]
    [InlineData(255)]
    [InlineData(0)]
    [InlineData(246)]
    [InlineData(12)]
    public void OnlyTheLetteringAndItsFringeAreRemovedFromBothRows(int paper)
    {
        using var plain = Page(paper, lettering: false);
        using var frame = Page(paper, lettering: true);
        var block = new TranslatedBlock("East gate", "North trail", Rect.Union(Rows[0], Rows[1]), Rows, 16)
            { IsSpeechBalloon = true };
        using var repaired = RealtimeCpuBackground.Repair(frame, [block]);
        Assert.NotEqual(paper, frame.GetPixel(40, 31).R);
        using var expected = new ImageBuffer(plain.Size, PixelType.U8C3);
        using var actual = new ImageBuffer(repaired.Size, PixelType.U8C3);
        var bounds = new Rectangle(Point.Empty, frame.Size);
        RealtimeCpuBackground.Transfer(plain, bounds, expected);
        RealtimeCpuBackground.Transfer(repaired, bounds, actual);
        for (int y = 0; y < frame.Height; y++)
            Assert.True(expected.RowSpan(y).SequenceEqual(actual.RowSpan(y)), $"Row {y}");
    }

    [Theory]
    [InlineData("unmarked")]
    [InlineData("crossing")]
    [InlineData("coloured")]
    [InlineData("shade")]
    [InlineData("rule")]
    [InlineData("middle gray")]
    public void UncertainRowsKeepTheExistingMask(string obstacle)
    {
        using var frame = Page(obstacle == "middle gray" ? 160 : 255, lettering: true);
        using var image = new ImageBuffer(frame.Size, PixelType.U8C3);
        RealtimeCpuBackground.Transfer(frame, new Rectangle(Point.Empty, frame.Size), image);
        if (obstacle == "crossing") image.RowSpan(31).Slice(3 * 34, 12).Clear();
        if (obstacle == "coloured") image.RowSpan(37)[3 * 47] = 0;
        if (obstacle == "shade") image.RowSpan(37).Slice(3 * 47, 3).Fill(215);
        if (obstacle == "rule") image.RowSpan(32).Slice(3 * 60, 3 * 38).Clear();
        var line = new CpuTextRegion(35, 26, 84, 22, null) { BalloonRow = obstacle != "unmarked" };
        using var original = image.Clone();
        using var mask = CpuTextMask.Prepare(image, [line]);
        Assert.True(Statistics.CountNonZero(mask) > 0);
        for (int y = 0; y < frame.Height; y++)
            Assert.True(original.RowSpan(y).SequenceEqual(image.RowSpan(y)));
    }
}
