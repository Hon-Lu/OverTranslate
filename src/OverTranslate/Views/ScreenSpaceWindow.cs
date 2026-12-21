using System.Windows;

namespace OverTranslate.Views;

/// <summary>Code-only windows whose geometry follows screen coordinates in every UI language.</summary>
internal abstract class ScreenSpaceWindow : Window
{
    protected ScreenSpaceWindow() => FlowDirection = System.Windows.FlowDirection.LeftToRight;
}
