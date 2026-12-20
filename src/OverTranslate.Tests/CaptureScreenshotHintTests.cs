using OverTranslate.Views.Capture;
using Xunit;

namespace OverTranslate.Tests;

public class CaptureScreenshotHintTests
{
    [Theory]
    [InlineData(false, true, "將框選畫面複製到剪貼簿")]
    [InlineData(false, false, "將框選畫面複製到剪貼簿")]
    [InlineData(true, true, "將含有譯文的畫面複製到剪貼簿。\n若要截取原圖，請先按「顯示原文」。")]
    [InlineData(true, false, "將原文畫面複製到剪貼簿")]
    public void HintMatchesTheImageAndOnlyOffersAnAvailableToggle(
        bool canToggle, bool bubblesVisible, string expected) =>
        Assert.Equal(expected, ToolbarWindow.ResolveScreenshotHint(canToggle, bubblesVisible));
}
