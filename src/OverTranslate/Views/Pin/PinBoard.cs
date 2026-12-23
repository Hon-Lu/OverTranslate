using System.Windows;
using System.Windows.Threading;
using OverTranslate.Services.Realtime.Capture;
using OverTranslate.Views.Capture;
using Cursor = System.Windows.Forms.Cursor;

namespace OverTranslate.Views.Pin;

/// <summary>Owns the pictures beyond the capture session. At most one toolbar follows the pointer.</summary>
internal sealed class PinBoard
{
    internal const int Capacity = 5;
    // Five pairs of 4K BGRA frames fit. Bound retained pixels as well as the number of windows.
    internal const long PixelBudget = 384L * 1024 * 1024 / 4;
    private readonly List<PinWindow> _windows = [];
    private readonly DispatcherTimer _pointer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    internal IReadOnlyList<PinWindow> Pictures => _windows;
    internal event Action? CountChanged;
    internal event Action? CaptureStarting;

    private PinWindow? _active;
    private bool _capturing;
    private long _lastOver;

    public PinBoard() => _pointer.Tick += (_, _) => TrackPointer();

    public string? CheckLimit(Rect area, bool translated) => Limit(_windows.Count, _windows.Sum(w => w.Pixels),
        (long)Math.Ceiling(area.Width) * (long)Math.Ceiling(area.Height), translated);

    internal static string? Limit(int count, long used, long pixels, bool translated)
    {
        if (count >= Capacity) return "S.Pin.Limit";
        return pixels > (PixelBudget - used) / (translated ? 2 : 1) ? "S.Pin.TooLarge" : null;
    }

    public void Show(SelectionSnapshot snapshot, Rect area)
    {
        // Keep each open picture's number stable even when a different one is removed.
        int number = Enumerable.Range(1, Capacity).First(n => _windows.All(w => w.Number != n));
        var pin = new PinWindow(snapshot, area) { Number = number };
        pin.MouseEnter += (_, _) => TrackPointer();
        // A keyboard request can arrive after the pointer has left this picture.
        pin.MenuRequested += () =>
        {
            if (_capturing) return;
            Activate(pin);
            pin.OpenMenu();
        };
        pin.Closed += (_, _) =>
        {
            if (!_windows.Remove(pin)) return;
            if (_active == pin) _active = null;
            UpdatePolling();
            CountChanged?.Invoke();
        };
        _windows.Add(pin);
        try
        {
            pin.Show();
        }
        catch
        {
            _windows.Remove(pin);
            pin.Close();
            throw;
        }
        CountChanged?.Invoke();
    }

    public void CloseAll()
    {
        _pointer.Stop();
        foreach (var pin in _windows.ToArray()) pin.Close();
    }

    public void SetCapturing(bool capturing)
    {
        _capturing = capturing;
        if (!capturing)
        {
            TrackPointer();
            return;
        }

        CaptureStarting?.Invoke();
        // Only pay for one compositor frame when a bar is actually showing.
        _active?.HideTools(beforeScreenshot: true);
        _active = null;
        UpdatePolling();
    }

    // Ordinary pictures wake this up with MouseEnter. During pass-through the picture no longer
    // gets mouse messages. One shared timer checks the physical cursor, without a global input hook.
    private void UpdatePolling() =>
        _pointer.IsEnabled = !_capturing && (_active != null || _windows.Any(p => p.PassThrough));

    private void TrackPointer()
    {
        if (_capturing || _active?.HoldingTools == true) return;
        var point = Cursor.Position;
        PinWindow? target = null;
        foreach (var pin in _windows)
        {
            if (!pin.Bounds.Contains(point) || !(pin.IsMouseOver || pin.PassThrough || pin.ToolsUnderMouse))
                continue;
            if (target != null)
            {
                // A transparent picture can overlap a second picture which receives the click.
                // Only pay for a Z-order query in that case.
                var order = OwnTopLevelWindows.Visible();
                target = _windows.Where(p => p.Bounds.Contains(point) && order.Contains(p.Handle))
                    .MinBy(p => order.IndexOf(p.Handle));
                break;
            }
            target = pin;
        }

        long now = Environment.TickCount64;
        if (target != null) _lastOver = now;
        else if (_active != null && now - _lastOver < 150) return;
        Activate(target);
    }

    private void Activate(PinWindow? next)
    {
        if (_active != next)
        {
            _active?.HideTools();
            _active = next;
            next?.ShowTools();
        }
        UpdatePolling();
    }
}
