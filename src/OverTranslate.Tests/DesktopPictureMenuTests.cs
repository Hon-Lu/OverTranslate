using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using OverTranslate.Services;
using OverTranslate.Views.Capture;
using OverTranslate.Views.Pin;
using Xunit;

namespace OverTranslate.Tests;

public class DesktopPictureMenuTests
{
    [Fact]
    public void WheelZoomUpdatesTheDragOffsetBeforeTheNextMove() => OnSta(() =>
    {
        var image = BitmapSource.Create(160, 90, 96, 96, PixelFormats.Bgra32, null, new byte[160 * 90 * 4], 640);
        var pin = new PinWindow(new SelectionSnapshot(image, null, false), new Rect(0, 0, 160, 90));
        try
        {
            var work = System.Windows.Forms.Screen.FromPoint(System.Drawing.Point.Empty).WorkingArea;
            pin.BeginDrag(System.Drawing.Point.Empty);
            pin.DragTo(new System.Drawing.Point(work.Left + 64, work.Top + 48));
            var anchor = new System.Drawing.Point(pin.Bounds.Left + 50, pin.Bounds.Top + 25);
            pin.BeginDrag(anchor);
            pin.Zoom(1.1, anchor);
            var zoomed = pin.Bounds;
            pin.DragTo(new System.Drawing.Point(anchor.X + 1, anchor.Y + 1));
            Assert.Equal(zoomed.Left + 1, pin.Bounds.Left);
            Assert.Equal(zoomed.Top + 1, pin.Bounds.Top);
        }
        finally { pin.Close(); }
    });

    [Theory]
    [InlineData("zh-Hant", 1.25)]
    [InlineData("zh-Hans", 1)]
    [InlineData("en", 1.5)]
    [InlineData("ko", 2)]
    [InlineData("ja", 1.5)]
    [InlineData("ru", 1.25)]
    [InlineData("ar", 2)]
    public void PictureListOffersOnlyAnExplicitCloseForEachRow(string language, double dpi) => OnSta(() =>
    {
        var list = new PinListWindow(new PinBoard(), new System.Drawing.Rectangle(0, 0, 180, 40));
        try
        {
            var rows = list.Rows;
            Assert.False(rows.Focusable);
            Assert.False(rows.IsTabStop);
            var body = (Border)list.Content;
            list.Content = null;
            body.Resources.MergedDictionaries.Add(list.Resources);
            body.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/OverTranslate;component/Resources/Strings.{language}.xaml")
            });
            body.FlowDirection = LocalizationService.DirectionFor(language);
            body.Width = 274;
            body.UseLayoutRounding = true;
            var surface = new Grid { Children = { body } };
            VisualTreeHelper.SetRootDpi(surface, new DpiScale(dpi, dpi));
            var preview = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
            for (int n = 1; n <= PinBoard.Capacity; n++)
            {
                string Name(string key) => string.Format((string)body.FindResource(key), n);
                rows.Items.Add(new
                {
                    Picture = preview, Label = Name("S.Pin.ListItem"), CloseLabel = Name("S.Pin.CloseItem"),
                    Size = "3840 × 2160", Details = "3840 × 2160",
                    Through = Visibility.Visible, Protected = Visibility.Visible
                });
                Layout(surface);
                var actions = Descendants<Button>(body).ToArray();
                Assert.Equal(n + 1, actions.Length);
                Assert.Same(list.DismissBtn, actions[0]);
                var action = actions[^1];
                Assert.Equal("ClosePicture", AutomationProperties.GetAutomationId(action));
                Assert.Equal(Name("S.Pin.CloseItem"), AutomationProperties.GetName(action));
                Assert.Equal(Name("S.Pin.CloseItem"), action.ToolTip);
                foreach (var button in new[] { list.DismissBtn, action })
                {
                    Assert.True(button.Focusable && button.IsTabStop);
                    var hit = Assert.Single(Descendants<Border>(button));
                    Assert.Equal(new Thickness(0), hit.BorderThickness);
                    var focus = new Control { Style = button.FocusVisualStyle };
                    var fill = Assert.IsType<Border>(focus.Template.LoadContent());
                    Assert.Equal(new Thickness(0), fill.BorderThickness);
                    Assert.InRange(fill.Opacity, .01, .99);
                }
                var dismiss = Assert.Single(Descendants<System.Windows.Shapes.Path>(list.DismissBtn));
                var delete = Assert.Single(Descendants<System.Windows.Shapes.Path>(action));
                Assert.NotEqual(dismiss.Data.ToString(), delete.Data.ToString());
                var ink = delete.TransformToAncestor(action).TransformBounds(delete.Data.Bounds);
                Assert.InRange(Math.Abs(ink.Left + ink.Width / 2 - action.ActualWidth / 2) * dpi, 0, 1);
                Assert.InRange(Math.Abs(ink.Top + ink.Height / 2 - action.ActualHeight / 2) * dpi, 0, 1);
                var bounds = action.TransformToAncestor(surface).TransformBounds(new Rect(action.RenderSize));
                Assert.True(bounds.Width >= 31 && bounds.Height >= 31);
                Assert.Equal(language == "ar", bounds.Left < body.ActualWidth / 2);
                Assert.True(bounds.Bottom <= body.ActualHeight);
            }
        }
        finally
        {
            list.Rows.Items.Clear();
            list.Close();
        }
    });

    [Theory]
    [InlineData(.2)]
    [InlineData(.35)]
    [InlineData(.5)]
    [InlineData(.75)]
    [InlineData(1)]
    public void PassThroughKeepsTheCurrentOpacityOnTheSamePicture(double opacity) => OnSta(() =>
    {
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        var pin = new PinWindow(new SelectionSnapshot(image, null, false), new Rect(0, 0, 1, 1));
        try
        {
            Assert.False(pin.Guard.Enabled);
            pin.SetOpacity(opacity);
            foreach (bool enabled in new[] { true, true, false, true, false, false })
            {
                pin.SetPassThrough(enabled);
                Assert.Equal(enabled, pin.PassThrough);
                Assert.Equal(opacity, pin.Opacity);
            }

            pin.SetPassThrough(true);
            pin.SetOpacity(.67);
            pin.SetPassThrough(false);
            Assert.Equal(.67, pin.Opacity);
            pin.SetPassThrough(true);
            pin.SetOpacity(0);
            pin.SetPassThrough(false);
            Assert.Equal(.2, pin.Opacity);
            Assert.False(pin.PassThrough);
            Assert.Equal(IntPtr.Zero, pin.Handle);
        }
        finally { pin.Close(); }
    });

    [Theory]
    [InlineData("zh-Hant", false)]
    [InlineData("ar", true)]
    public void BothSwitchesKeepTheirPhysicalDirectionAndSingleTabStop(string language, bool rtl) => OnSta(() =>
    {
        var menu = Menu(language);
        var zoom = (Slider)menu.FindName("ZoomLevel");
        var opacity = (Slider)menu.FindName("OpacityLevel");
        var pass = (CheckBox)menu.FindName("Pass");
        var protect = (CheckBox)menu.FindName("Protect");
        var compare = (Button)menu.FindName("MenuCompare");
        var copy = (Button)menu.FindName("MenuCopy");
        var close = (Button)menu.FindName("MenuClose");
        compare.Content = menu.FindResource("S.Toolbar.ShowSource");
        close.Content = menu.FindResource("S.Pin.Close");
        Assert.Equal(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetTabNavigation(menu));
        foreach (bool through in new[] { false, true })
        foreach (bool guard in new[] { false, true })
        {
            pass.IsChecked = through;
            protect.IsChecked = guard;
            Layout(menu);
            Assert.Equal(rtl, Left(zoom) > Left(opacity));
            Assert.Equal(Top(zoom), Top(opacity));
            Assert.True(Top(zoom) < Top(pass));
            Assert.Equal(rtl, Left(pass) > Left(protect));
            Assert.Equal(Top(pass), Top(protect));
            Assert.Equal(Top(compare), Top(copy));
            Assert.True(Top(protect) < Top(copy) && Top(copy) < Top(close));
            foreach (var cell in new[] { pass, protect })
            {
                Assert.True(cell.IsTabStop);
                Assert.NotNull(cell.ToolTip);
                Assert.NotEmpty(AutomationProperties.GetHelpText(cell));
                var status = cell.IsChecked == true ? "S.Realtime.CompareDisplayOn" : "S.Realtime.CompareDisplayOff";
                Assert.Equal(menu.FindResource(status), AutomationProperties.GetItemStatus(cell));
                foreach (double x in new[] { 1, cell.ActualWidth / 2, cell.ActualWidth - 1 })
                    Assert.NotNull(VisualTreeHelper.HitTest(cell, new Point(x, cell.ActualHeight / 2)));
                var track = (Border)cell.Template.FindName("Track", cell);
                var knob = (FrameworkElement)cell.Template.FindName("Knob", cell);
                Assert.Equal(cell.IsChecked, Left(knob) + knob.ActualWidth / 2 > Left(track) + track.ActualWidth / 2);
            }
        }

        double compactHeight = menu.ActualHeight;
        compare.Visibility = copy.Visibility = Visibility.Collapsed;
        Layout(menu);
        Assert.InRange(compactHeight - menu.ActualHeight, 54, 56);
        if (!rtl)
        {
            Assert.InRange(menu.ActualWidth, 245, 247);
            Assert.InRange(menu.ActualHeight, 196, 198);
        }

        double Top(FrameworkElement element) => element.TranslatePoint(new Point(), menu).Y;
        double Left(FrameworkElement element) => element.TranslatePoint(new Point(), menu).X;
    });

    [Theory]
    [InlineData("zh-Hant", 1)]
    [InlineData("zh-Hant", 1.25)]
    [InlineData("zh-Hans", 1.5)]
    [InlineData("en", 1.5)]
    [InlineData("ja", 1.25)]
    [InlineData("ja", 1.75)]
    [InlineData("ko", 2)]
    [InlineData("ru", 1.25)]
    [InlineData("ar", 1.25)]
    [InlineData("ar", 2)]
    public void CloseIconAndLabelAreCentredTogetherEvenDuringConfirmation(string language, double dpi) => OnSta(() =>
    {
        var menu = Menu(language);
        var close = (Button)menu.FindName("MenuClose");
        // Instantiate the template first so its visuals also receive the simulated monitor DPI.
        Layout(menu);
        VisualTreeHelper.SetRootDpi(menu, new DpiScale(dpi, dpi));
        // Measure in the menu's coordinate space so a mirrored button has the same physical axes.
        Rect Bounds(UIElement element) =>
            element.TransformToAncestor(menu).TransformBounds(new Rect(element.RenderSize));

        foreach (var key in new[] { "S.Pin.Close", "S.Pin.Confirm" })
        {
            close.Content = menu.FindResource(key);
            Layout(menu);
            var icon = (System.Windows.Shapes.Path)close.Template.FindName("CloseIcon", close);
            var label = (TextBlock)close.Template.FindName("CloseLabel", close);
            Assert.Equal(Visibility.Visible, icon.Visibility);
            Assert.False(icon.RenderedGeometry.Bounds.IsEmpty);
            Assert.Same(close.Foreground, icon.Stroke);
            Assert.True(Assert.IsType<SolidColorBrush>(icon.Stroke).Color.A > 0);
            Assert.Equal(dpi, VisualTreeHelper.GetDpi(label).DpiScaleX);
            Assert.Equal(close.Content, label.Text);
            Assert.Null(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(label));

            var button = Bounds(close);
            var glyph = Bounds(icon);
            var text = Bounds(label);
            var group = Rect.Union(glyph, text);
            Assert.True(button.Contains(group));
            Assert.True(language == "ar" ? glyph.Left > text.Right : glyph.Right < text.Left);
            double centreX = group.Left + group.Width / 2;
            double centreY = button.Top + button.Height / 2;
            Assert.InRange(Math.Abs(centreX - menu.ActualWidth / 2) * dpi, 0, 1.001);
            Assert.InRange(Math.Abs(centreX - (button.Left + button.Width / 2)) * dpi, 0, 1.001);
            Assert.InRange(Math.Abs(glyph.Top + glyph.Height / 2 - centreY) * dpi, 0, 1.001);
            Assert.InRange(Math.Abs(text.Top + text.Height / 2 - centreY) * dpi, 0, 1.001);

            var row = Bounds((FrameworkElement)close.Parent);
            foreach (double x in new[] { row.Left + 1, centreX, row.Right - 1 })
            {
                var hit = VisualTreeHelper.HitTest(menu, new Point(x, centreY));
                Assert.NotNull(hit);
                Assert.True(close.IsAncestorOf(hit.VisualHit));
            }
        }
    });

    [Theory]
    [InlineData("zh-Hant", 1)]
    [InlineData("zh-Hant", 1.25)]
    [InlineData("zh-Hans", 1.5)]
    [InlineData("en", 1)]
    [InlineData("ja", 1.75)]
    [InlineData("ko", 2)]
    [InlineData("ru", 1.25)]
    [InlineData("ar", 1.25)]
    [InlineData("ar", 2)]
    public void ActionKeysShareColumnsAndKeepTheEntireTileClickable(string language, double dpi) => OnSta(() =>
    {
        var menu = Menu(language);
        var compare = (Button)menu.FindName("MenuCompare");
        var copy = (Button)menu.FindName("MenuCopy");
        var reset = (Button)menu.FindName("MenuReset");
        var center = (Button)menu.FindName("MenuCenter");
        var close = (Button)menu.FindName("MenuClose");
        compare.Content = menu.FindResource("S.Toolbar.ShowSource");
        close.Content = menu.FindResource("S.Pin.Close");
        Layout(menu);
        VisualTreeHelper.SetRootDpi(menu, new DpiScale(dpi, dpi));
        Layout(menu);

        Rect Bounds(UIElement element) =>
            element.TransformToAncestor(menu).TransformBounds(new Rect(element.RenderSize));
        static double MidX(Rect r) => r.Left + r.Width / 2;
        void Near(double value, double expected) => Assert.InRange(Math.Abs(value - expected) * dpi, 0, 1.001);

        foreach (var key in new[] { compare, copy, reset, center })
        {
            var icon = (Viewbox)key.Template.FindName("ActionIcon", key);
            var label = (TextBlock)key.Template.FindName("ActionLabel", key);
            var button = Bounds(key);
            var glyph = Bounds(icon);
            var text = Bounds(label);
            Assert.Same(menu.FindResource("AppButtonBg"), key.Background);
            Assert.Same(menu.FindResource("ToolbarBorder"), key.BorderBrush);
            Assert.True(key.IsTabStop && key.Focusable);
            Assert.NotNull(key.FocusVisualStyle);
            Assert.Equal(label.Text, new ButtonAutomationPeer(key).GetName());
            Assert.NotEmpty(label.Text);
            Assert.Null(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(label));
            Assert.True(button.Contains(glyph) && button.Contains(text));
            Near(MidX(glyph), MidX(button));
            Near(MidX(text), MidX(button));
            Near(text.Top - glyph.Bottom, 2);
            Near((glyph.Top + text.Bottom) / 2, button.Top + button.Height / 2);
            if (language == "zh-Hant")
            {
                Near(button.Width, 113);
                Near(button.Height, 50);
            }

            foreach (var point in new[] { new Point(MidX(glyph), glyph.Top + glyph.Height / 2),
                         new Point(MidX(text), text.Top + text.Height / 2),
                         new Point(button.Left + .5 / dpi, button.Top + button.Height / 2),
                         new Point(button.Right - .5 / dpi, button.Top + button.Height / 2) })
            {
                var hit = VisualTreeHelper.HitTest(menu, point);
                Assert.NotNull(hit);
                Assert.True(key.IsAncestorOf(hit.VisualHit));
            }
        }

        Assert.Equal(language == "ar", Bounds(compare).Left > Bounds(copy).Left);
        Near(Bounds(compare).Left, Bounds(reset).Left);
        Near(Bounds(copy).Left, Bounds(center).Left);
        Near(Bounds(reset).Width, Bounds(center).Width);
        Near(Math.Max(Bounds(reset).Left, Bounds(center).Left) - Math.Min(Bounds(reset).Right, Bounds(center).Right), 6);
        Near(Bounds(reset).Top - Bounds(compare).Bottom, 5);
        Near(Bounds(close).Top - Bounds(reset).Bottom, 6);
        Near(Bounds(close).Left, Math.Min(Bounds(reset).Left, Bounds(center).Left));
        Near(Bounds(close).Right, Math.Max(Bounds(reset).Right, Bounds(center).Right));

        // A capture without a translation needs only the copy key on the first row.
        compare.Visibility = Visibility.Collapsed;
        Layout(menu);
        Near(Bounds(copy).Width, Bounds(close).Width);
    });

    [Theory]
    [InlineData("zh-Hant")]
    [InlineData("ru")]
    [InlineData("ar")]
    public void ShortWorkAreaKeepsBothSlidersAlignedAndCloseReachable(string language) => OnSta(() =>
    {
        var menu = Menu(language);
        var scroll = (ScrollViewer)menu.FindName("MenuScroll");
        var close = (Button)menu.FindName("MenuClose");
        close.Content = menu.FindResource("S.Pin.Close");
        ((Button)menu.FindName("MenuCompare")).Content = menu.FindResource("S.Toolbar.ShowTranslation");
        menu.MaxHeight = 182;
        menu.MaxWidth = 270;
        Layout(menu);

        var zoom = (Slider)menu.FindName("ZoomLevel");
        var opacity = (Slider)menu.FindName("OpacityLevel");
        Assert.Equal(zoom.TranslatePoint(new Point(), menu).Y, opacity.TranslatePoint(new Point(), menu).Y);
        Assert.True(menu.ActualHeight <= menu.MaxHeight && menu.ActualWidth <= menu.MaxWidth);
        Assert.True(scroll.ScrollableHeight > 0);
        Assert.Equal(0, scroll.ScrollableWidth);
        scroll.ScrollToBottom();
        Layout(menu);
        var bottom = close.TranslatePoint(new Point(0, close.ActualHeight), menu).Y;
        Assert.InRange(bottom, close.ActualHeight, menu.ActualHeight);
        var point = close.TranslatePoint(new Point(close.ActualWidth / 2, close.ActualHeight / 2), menu);
        var hit = VisualTreeHelper.HitTest(menu, point);
        Assert.NotNull(hit);
        Assert.True(close.IsAncestorOf(hit.VisualHit));
    });

    [Fact]
    public void AutomationInvokesJustTheSelectedKeyAfterSwitchingToTheTranslationLabel() => OnSta(() =>
    {
        var menu = Menu("zh-Hant");
        var compare = (Button)menu.FindName("MenuCompare");
        compare.Content = menu.FindResource("S.Toolbar.ShowSource");
        Layout(menu);
        var peer = new ButtonAutomationPeer(compare);
        Assert.Equal("顯示原文", peer.GetName());
        compare.Content = menu.FindResource("S.Toolbar.ShowTranslation");
        Layout(menu);
        Assert.Equal("顯示譯文", peer.GetName());

        var clicks = new List<object>();
        menu.AddHandler(Button.ClickEvent, new RoutedEventHandler((_, e) => clicks.Add(e.Source)));
        ((System.Windows.Automation.Provider.IInvokeProvider)peer).Invoke();
        menu.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        Assert.Same(compare, Assert.Single(clicks));
    });

    // Measure just the menu and its styles without a popup HWND or a process-wide Application.
    private static Border Menu(string language)
    {
        var source = XElement.Load(Path.Combine(StringsParityTests.ProjectDirectory(), "Views", "Pin", "PinToolbarWindow.xaml"));
        var ns = source.Name.Namespace;
        var menu = source.Descendants(ns + "Popup").Single().Element(ns + "Border")!;
        menu.DescendantsAndSelf().Attributes().Where(a =>
            a.Name.LocalName is "Click" or "ValueChanged" or "PreviewKeyDown").Remove();
        menu.Add(new XAttribute(XNamespace.Xmlns + "x", source.GetNamespaceOfPrefix("x")!));
        menu.AddFirst(new XElement(ns + "Border.Resources", new XElement(ns + "ResourceDictionary",
            new XElement(ns + "ResourceDictionary.MergedDictionaries",
                new[] { "Themes/SharedStyles.xaml", "Themes/DarkTheme.xaml", $"Resources/Strings.{language}.xaml" }
                    .Select(path => new XElement(ns + "ResourceDictionary",
                        new XAttribute("Source", $"pack://application:,,,/OverTranslate;component/{path}")))),
            source.Element(ns + "Window.Resources")!.Elements())));
        var panel = (Border)XamlReader.Parse(menu.ToString());
        panel.Resources["InterfaceFlowDirection"] = LocalizationService.DirectionFor(language);
        panel.UseLayoutRounding = true;
        VisualTreeHelper.SetRootDpi(panel, new DpiScale(1, 1));
        return panel;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Layout(FrameworkElement panel)
    {
        panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        panel.Arrange(new Rect(panel.DesiredSize));
        panel.UpdateLayout();
    }

    private static void OnSta(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
