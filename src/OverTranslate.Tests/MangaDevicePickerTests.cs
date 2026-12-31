using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using OverTranslate.Models;
using OverTranslate.Views.Settings;
using Xunit;

namespace OverTranslate.Tests;

public sealed class MangaDevicePickerTests
{
    [Fact]
    public void ShowingTheEffectiveDeviceDoesNotReplaceThePreference() => OnUiThread(() =>
    {
        var picker = new MangaDevicePicker();
        var edits = new List<MangaModelDevice>();
        picker.SelectionChanged += (_, device) => edits.Add(device);

        picker.Render(true, MangaModelDevice.Gpu, "GPU");
        picker.Render(false, MangaModelDevice.Cpu, "No DirectX 12");
        Assert.False(picker.Gpu.IsEnabled);
        Assert.True(picker.Cpu.IsChecked);
        Assert.True(picker.Cpu.IsTabStop);
        Assert.False(picker.Gpu.IsTabStop);
        Assert.Equal("No DirectX 12", new RadioButtonAutomationPeer(picker.Cpu).GetHelpText());
        picker.Render(true, MangaModelDevice.Gpu, "GPU");
        Assert.True(picker.Gpu.IsEnabled);
        Assert.True(picker.Gpu.IsChecked);
        Assert.False(picker.Cpu.IsChecked);
        Assert.Empty(edits);

        // Assistive technology can select a radio without raising a mouse Click.
        var cpu = (ISelectionItemProvider)new RadioButtonAutomationPeer(picker.Cpu);
        cpu.Select();
        picker.Render(true, MangaModelDevice.Cpu, "CPU");
        cpu.Select();
        Assert.True(cpu.IsSelected);
        Assert.False(picker.Gpu.IsChecked);
        Assert.Equal([MangaModelDevice.Cpu], edits);
    });

    [Fact]
    public void ArrowKeysChangeTheOnlyTabStopAndSkipTheUnavailableGpu() => OnUiThread(() =>
    {
        var picker = new MangaDevicePicker();
        picker.Render(true, MangaModelDevice.Gpu, "GPU");
        var edits = new List<MangaModelDevice>();
        picker.SelectionChanged += (_, device) => edits.Add(device);

        // A message-only source for routed key events. No visual is attached to a window.
        using var source = new HwndSource(new HwndSourceParameters("MangaDevicePickerTests")
        {
            ParentWindow = new IntPtr(-3), WindowStyle = 0,
        });
        void Press(RadioButton item, Key key) =>
            item.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });

        Press(picker.Gpu, Key.Right);
        Assert.True(picker.Cpu.IsChecked);
        Assert.True(picker.Cpu.IsTabStop);
        Assert.False(picker.Gpu.IsTabStop);
        Press(picker.Cpu, Key.Left);
        Assert.True(picker.Gpu.IsChecked);
        Press(picker.Gpu, Key.Home);
        picker.Render(false, MangaModelDevice.Cpu, "No DirectX 12");
        Press(picker.Cpu, Key.Left);
        Press(picker.Cpu, Key.Home);
        Assert.True(picker.Cpu.IsChecked);
        Assert.Equal([MangaModelDevice.Cpu, MangaModelDevice.Gpu], edits);
    });

    [Fact]
    public void BothLabelsAndTheSpaceAroundThemBelongToTheirRadio() => OnUiThread(() =>
    {
        var picker = new MangaDevicePicker();
        picker.Gpu.Content = "顯示卡";
        picker.Cpu.Content = "CPU";
        picker.Render(true, MangaModelDevice.Gpu, "GPU");
        // The narrowest text column is 188 DIP minus two 12 DIP margins and a 22 DIP info icon.
        picker.Measure(new Size(142, 36));
        picker.Arrange(new Rect(picker.DesiredSize));
        Assert.InRange(picker.ActualWidth, 136, 142);
        foreach (var item in new[] { picker.Gpu, picker.Cpu })
        {
            Assert.Equal(new Size(68, 36), item.RenderSize);
            foreach (var point in new[] { new Point(0.5, 0.5), new Point(35, 18), new Point(67.5, 35.5) })
            {
                var hit = VisualTreeHelper.HitTest(picker, item.TranslatePoint(point, picker));
                Assert.NotNull(hit);
                Assert.True(item.IsAncestorOf(hit.VisualHit));
            }
        }
    });

    private static void OnUiThread(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { test(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
