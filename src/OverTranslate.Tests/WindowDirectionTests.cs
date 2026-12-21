using System.Windows;
using System.Xml.Linq;
using OverTranslate.Views;
using Xunit;

namespace OverTranslate.Tests;

public class WindowDirectionTests
{
    [Fact]
    public void EveryWindowDeclaresItsLayoutDirection()
    {
        // Start from compiled types so new C# windows and indirect subclasses are checked too.
        var missing = typeof(App).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(Window)) && !t.IsSubclassOf(typeof(ScreenSpaceWindow)))
            .Select(t => t.FullName!).ToHashSet();

        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var views = Path.Combine(StringsParityTests.ProjectDirectory(), "Views");
        foreach (var file in Directory.EnumerateFiles(views, "*.xaml", SearchOption.AllDirectories))
        {
            var root = XDocument.Load(file).Root!;
            if ((string?)root.Attribute(x + "Class") is not { } name) continue;
            if ((string?)root.Attribute("FlowDirection") is "{DynamicResource InterfaceFlowDirection}" or "LeftToRight")
                missing.Remove(name);
        }

        Assert.True(missing.Count == 0,
            $"Missing or invalid window direction: {string.Join(", ", missing.Order())}. " +
            "Set FlowDirection=\"{DynamicResource InterfaceFlowDirection}\" on the UI root. " +
            "For screen coordinates use FlowDirection=\"LeftToRight\" or derive code-only windows from ScreenSpaceWindow. " +
            "Verify with dotnet run --project tools/LayoutProbe -- ui.");
    }
}
