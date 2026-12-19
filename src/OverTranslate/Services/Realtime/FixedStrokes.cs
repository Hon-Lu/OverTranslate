namespace OverTranslate.Services.Realtime;

/// <summary>Looks for a line standing still over a picture that is passing by.</summary>
internal sealed class FixedStrokes
{
    private short[] _last = [];
    private int _width, _height;
    private bool _ready;

    public void Reset() => _ready = false;

    public bool Observe(FramePixels frame, ScrollShift shift)
    {
        const int gap = 2;
        int width = frame.Width, height = frame.Height;
        int step = Math.Max(2, (int)Math.Ceiling(Math.Sqrt((double)width * height / 24000)));
        if (_width != width || _height != height)
        {
            _width = width;
            _height = height;
            _last = new short[((width + step - 1) / step) * ((height + step - 1) / step)];
            Reset();
        }

        // Both sides of strokes, at a number of places. A plain divider
        // or the edge of a panel is not evidence of a new caption.
        int light = 0, dark = 0, left = width, top = height, right = 0, bottom = 0;
        int i = 0;
        for (int y = 0; y < height - gap; y += step)
        for (int x = 0; x < width - gap; x += step)
        {
            int edge = frame.Brightness(x + gap, y + gap) - frame.Brightness(x, y);
            int previous = _last[i];
            _last[i++] = (short)edge;
            if (!_ready || Math.Abs(edge) < 80 || Math.Abs(edge - previous) > 8) continue;

            // Reject an edge that also arrived where the picture took it.
            // This matters on repeats such as a row of identical menu icons.
            int u = x + shift.Dx, v = y + shift.Dy;
            if (u < 0 || v < 0 || u >= width - gap || v >= height - gap) continue;
            int moved = frame.Brightness(u + gap, v + gap) - frame.Brightness(u, v);
            if (Math.Abs(moved - previous) < 48) continue;

            if (edge > 0) light++;
            else dark++;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x);
            bottom = Math.Max(bottom, y);
        }

        // A sparser grid hits fewer edges on the same strip of text. Keep
        // a lower bound on independent samples even for large regions.
        int threshold = Math.Clamp(160 / (step * step), 4, 12);
        _ready = true;
        return light >= threshold && dark >= threshold && right - left >= 32 && bottom - top >= 8;
    }
}
