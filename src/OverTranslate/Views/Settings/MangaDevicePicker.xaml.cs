using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using OverTranslate.Models;
using GroupBox = System.Windows.Controls.GroupBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace OverTranslate.Views.Settings;

internal partial class MangaDevicePicker : GroupBox
{
    private bool _rendering;

    public MangaDevicePicker() => InitializeComponent();

    internal event EventHandler<MangaModelDevice>? SelectionChanged;

    internal void Render(bool gpuAvailable, MangaModelDevice runsOn, string help)
    {
        // The engine can be running on the CPU while the saved preference is still the GPU.
        // Showing that fallback must never write the effective device back to settings.
        _rendering = true;
        try
        {
            Gpu.IsEnabled = gpuAvailable;
            (runsOn == MangaModelDevice.Cpu ? Cpu : Gpu).IsChecked = true;
            AutomationProperties.SetHelpText(Gpu, help);
            AutomationProperties.SetHelpText(Cpu, help);
        }
        finally { _rendering = false; }
    }

    private void Device_Checked(object sender, RoutedEventArgs e)
    {
        if (_rendering) return;
        SelectionChanged?.Invoke(this, sender == Cpu ? MangaModelDevice.Cpu : MangaModelDevice.Gpu);
    }

    private void Device_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        var target = e.Key switch
        {
            Key.Left or Key.Right or Key.Up or Key.Down => Gpu.IsChecked == true ? Cpu : Gpu,
            Key.Home => Gpu,
            Key.End => Cpu,
            _ => null,
        };
        if (target is null) return;
        e.Handled = true;
        if (!target.IsEnabled) return;
        target.IsChecked = true;
        target.Focus();
    }
}
