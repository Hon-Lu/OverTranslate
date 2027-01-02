using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using OverTranslate.Services;
using OverTranslate.Services.Realtime;
using OverTranslate.Views.Realtime;
using Xunit;

namespace OverTranslate.Tests;

public class RealtimeAutoOrientationDisplayTests
{
    private static readonly TranslatedBlock Line = new("sample", "星空", new Rect(360, 80, 70, 140), null, 24);

    [Fact]
    public void SameWordsAndBoxesChangeDirectionInTheSameWindow() => WithWindow(
        RealtimeTextOrientation.Auto, (window, canvas) =>
        {
            window.SetLines([Line]);
            AssertRow(canvas, 0, Line);

            var column = Line with { IsVerticalPage = true };
            window.SetLines([column]);
            AssertColumn(canvas, 0, column);
            var visual = canvas.Children[0];
            window.SetLines([column]);
            Assert.Same(visual, canvas.Children[0]);

            window.SetLines([Line]);
            AssertRow(canvas, 0, Line);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstRowAcrossDoesNotTurnTheRestOfThePageIntoRows(bool compare) => WithWindow(
        RealtimeTextOrientation.Auto, (window, canvas) =>
        {
            var caption = new TranslatedBlock("label", "日光", new Rect(50, 40, 160, 30), null, 24)
                { IsVerticalPage = true, RunsAcross = true };
            var column = Line with { IsVerticalPage = true };
            var bounds = window.DisplayBounds;
            window.SetLines([caption, column]);
            AssertRow(canvas, 0, caption);
            AssertColumn(canvas, 1, column);

            window.SetLines([]);
            Assert.Empty(canvas.Children);
            window.SetLines([Line]);
            AssertRow(canvas, 0, Line);
            Assert.Equal(bounds, window.DisplayBounds);
        }, compare);

    [Theory]
    [InlineData(RealtimeTextOrientation.Horizontal)]
    [InlineData(RealtimeTextOrientation.Vertical)]
    public void ManualOrientationOverridesPageMetadata(RealtimeTextOrientation orientation) => WithWindow(
        orientation, (window, canvas) =>
        {
            bool vertical = orientation == RealtimeTextOrientation.Vertical;
            window.SetLines([Line with { IsVerticalPage = !vertical }]);
            if (vertical) AssertColumn(canvas, 0, Line);
            else AssertRow(canvas, 0, Line);
        });

    private static void AssertRow(Canvas canvas, int index, TranslatedBlock line) =>
        Assert.Equal(line.TranslatedText, Assert.IsType<TextBlock>(Assert.IsType<Border>(canvas.Children[index]).Child).Text);

    private static void AssertColumn(Canvas canvas, int index, TranslatedBlock line)
    {
        var grid = Assert.IsType<Canvas>(Assert.IsType<Border>(canvas.Children[index]).Child);
        Assert.Equal(line.TranslatedText, string.Concat(grid.Children.Cast<TextBlock>().Select(cell => cell.Text)));
    }

    private static void WithWindow(RealtimeTextOrientation orientation,
        Action<RealtimeBlockWindow, Canvas> check, bool compare = false)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var window = new RealtimeBlockWindow(0, new System.Drawing.Rectangle(0, 0, 600, 400),
                    _ => null, "JA", "ZH-HANT", "#FFFFFF", "#000000", 70, orientation: orientation,
                    displayLocation: compare ? new System.Drawing.Point(640, 0) : null, displayScale: .75);
                try
                {
                    // Drive SetLines without showing a window or taking a screen capture.
                    typeof(RealtimeBlockWindow).GetField("_isLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(window, true);
                    check(window, (Canvas)window.FindName("TextCanvas"));
                }
                finally { window.Close(); }
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
