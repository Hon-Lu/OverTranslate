using System.Drawing;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using Xunit;
using Rect = System.Windows.Rect;

namespace OverTranslate.Tests;

/// <summary>
/// The confirmation pass over a page the manga models read: the previous reading stands in for a
/// new one only over the very picture it was read from.
/// </summary>
/// <remarks>
/// <para>A page that finishes drawing after its first read — an image still loading, half a spread
/// arriving a moment later — changes outside the strips the first read found, and the strips are
/// all the confirmation looks at. Reusing the reading there recorded the finished page as read, and
/// nothing asks about a still page that has been read: the balloons it had not drawn yet were not
/// shown until the page was moved.</para>
/// </remarks>
public class RealtimeMangaConfirmationTests
{
    private static readonly Rectangle FirstColumn = new(150, 20, 20, 200);
    private static readonly Rectangle LaterColumn = new(20, 20, 20, 200);

    private static Bitmap Page(params Rectangle[] columns)
    {
        var bitmap = new Bitmap(200, 300);
        using var canvas = Graphics.FromImage(bitmap);
        canvas.Clear(Color.White);
        foreach (var column in columns) canvas.FillRectangle(Brushes.Black, column);
        return bitmap;
    }

    private static Func<IReadOnlyList<Rectangle>?, FrameFingerprint> Frame(Bitmap bitmap) =>
        areas => FrameFingerprint.Capture(bitmap, areas);

    /// <summary>The first column read off <paramref name="picture"/>, as the session records it.</summary>
    private static RealtimeRegionState ReadFirstColumn(Bitmap picture)
    {
        var state = new RealtimeRegionState(RealtimeTextOrientation.Vertical);
        var bounds = new Rect(FirstColumn.X, FirstColumn.Y, FirstColumn.Width, FirstColumn.Height);
        OcrTextBlock[] read = [new("こんにちは", bounds) { LayoutBounds = bounds }];
        var merged = state.Dialogue.Merge(state.RenderedLines, read);
        state.RememberRead(read);
        state.MarkRendered([FirstColumn], Frame(picture), merged.Lines);
        return state;
    }

    [Fact]
    public void A_page_that_drew_more_since_it_was_read_is_read_again()
    {
        using var loading = Page(FirstColumn);
        using var loaded = Page(FirstColumn, LaterColumn);
        var state = ReadFirstColumn(loading);

        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Frame(loaded), dialogue: true));
        // The strips look as they did — which is what made this a confirmation — but the page does not.
        Assert.True(state.ReadingAgain);
        Assert.False(state.SamePictureAsRead);

        Assert.Equal(
            RealtimeTranslationSession.ConfirmationRead.Recognise,
            RealtimeTranslationSession.ChooseConfirmationRead(
                columnsAgain: true, mangaModels: true, hasOtherSize: false, state.SamePictureAsRead));
    }

    [Fact]
    public void The_picture_that_was_read_is_still_not_read_twice()
    {
        using var page = Page(FirstColumn, LaterColumn);
        var state = ReadFirstColumn(page);

        Assert.Equal(RealtimeReadReason.TextChanged, state.Examine(Frame(page), dialogue: true));
        Assert.True(state.SamePictureAsRead);

        Assert.Equal(
            RealtimeTranslationSession.ConfirmationRead.ReuseLastRead,
            RealtimeTranslationSession.ChooseConfirmationRead(
                columnsAgain: true, mangaModels: true, hasOtherSize: false, state.SamePictureAsRead));
    }

    /// <summary>
    /// Why reusing over the finished page could not be undone later: once it is recorded as read, a
    /// still page is never asked about again — not by the full rescan, not by the idle scan.
    /// </summary>
    [Fact]
    public void A_still_page_recorded_as_read_is_never_asked_about_again()
    {
        using var loading = Page(FirstColumn);
        using var loaded = Page(FirstColumn, LaterColumn);
        var state = ReadFirstColumn(loading);
        state.Examine(Frame(loaded), dialogue: true);
        state.MarkRendered([FirstColumn], Frame(loaded), state.Dialogue.Merge(state.RenderedLines, state.LastRead).Lines);

        for (int poll = 0; poll < RealtimeRegionState.IdleScanPolls * 3; poll++)
            Assert.Equal(RealtimeReadReason.Nothing, state.Examine(Frame(loaded), dialogue: true));
    }
}
