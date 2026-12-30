using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;

namespace OverTranslate.Services;

/// <summary>One face and, only if needed, one continuous rim for a translated block.</summary>
internal readonly record struct OverlayInk(Color Text, Color? Edge = null)
{
    // A contour recoloured for a transparent band must keep its footprint.
    internal bool FineRim { get; init; }

    private const double Minimum = OverlayTextColor.MinimumContrast;

    private static readonly double[] Linear = Enumerable.Range(0, 256)
        .Select(i => OverlayTextColor.RelativeLuminance(Color.FromRgb((byte)i, (byte)i, (byte)i))).ToArray();

    internal static bool IsColoured(Color face) =>
        Math.Max(face.R, Math.Max(face.G, face.B)) - Math.Min(face.R, Math.Min(face.G, face.B)) >= 24;

    internal static OverlayInk OnSolid(Color face, Color background, OverlayInk? last = null)
    {
        if (IsColoured(face))
        {
            var contrast = new Contrast(face);
            contrast.Sample(background.R, background.G, background.B, 1);
            return contrast.Choose(last);
        }
        if (OverlayTextColor.ContrastRatio(face, background) >= Minimum) return new(face);
        return new(OverlayTextColor.ContrastRatio(Colors.Black, background) >
            OverlayTextColor.ContrastRatio(Colors.White, background) ? Colors.Black : Colors.White);
    }

    // A few isolated pixels should not switch a whole block. A continuous bad patch
    // can hide a character even if the rest of a long title is completely legible.
    internal struct Contrast(Color face)
    {
        private readonly double _face = OverlayTextColor.RelativeLuminance(face) + .05;
        private readonly bool _coloured = IsColoured(face);
        private Risk _original, _black, _white, _luminance;
        private double _area, _local, _lighter, _darker;

        internal readonly int TileSize => _coloured ? 4 : 7;

        internal void Sample(int r, int g, int b, double coverage)
        {
            double light = .2126 * Linear[r] + .7152 * Linear[g] + .0722 * Linear[b] + .05;
            _area += coverage;
            _local += coverage;
            double ratio = Math.Max(_face / light, light / _face);
            if (_coloured)
            {
                SampleColour(r, g, b, light, ratio, coverage);
                return;
            }
            _original.Add(ratio, coverage);
            _black.Add(light / .05, coverage);
            _white.Add(1.05 / light, coverage);
        }

        private void SampleColour(int r, int g, int b, double light, double ratio, double coverage)
        {
            // A hue difference helps separate strokes on a flat panel, but cannot
            // rescue equal brightness by itself. Subtract the common shift of all
            // three channels and cap the benefit for strongly opposed colours.
            const double readable = 2.1;
            if (ratio >= readable)
            {
                if (light > _face) _lighter += coverage;
                else _darker += coverage;
                return;
            }
            _luminance.Add(ratio, coverage, readable);
            int dr = face.R - r, dg = face.G - g, db = face.B - b;
            int spread = Math.Max(dr, Math.Max(dg, db)) - Math.Min(dr, Math.Min(dg, db));
            double separation = ratio + (ratio - 1) * 2 * Math.Min(1, spread / 255.0);
            if (separation >= readable) return;

            // A white contour can separate either the inside or the outside of
            // a glyph. Only count a need for black where BOTH would wash out.
            double whiteOnInk = 1.05 / _face, whiteOnPaper = 1.05 / light;
            if (whiteOnInk < 1.55 && whiteOnPaper < 2)
                _white.Add(separation, coverage, readable);
            else if (Math.Max(whiteOnInk, whiteOnPaper) < ratio + .25)
                return; // A white edge that vanishes into the paper adds nothing.
            _original.Add(separation, coverage, readable);
        }

        internal void EndTile()
        {
            if (_local >= 1.5)
            {
                // A couple of samples at a tile boundary are weak evidence.
                double weight = _coloured ? Math.Max(4, _local) : _local;
                _original.Close(weight);
                if (_coloured) _luminance.Close(weight);
                else _black.Close(weight);
                _white.Close(weight);
            }
            _original.Tile = _black.Tile = _white.Tile = _luminance.Tile = _local = 0;
        }

        internal OverlayInk Choose(OverlayInk? last = null)
        {
            if (_area == 0) return last ?? new(face);
            if (_coloured)
            {
                // Keep the face. Suppress marginal changes on a moving patch
                // and require fresh evidence before switching a white rim to black.
                const double enter = .14, retain = .10;
                double score = _original.ColourScore(_area);
                // When sizeable parts of the same run are lighter AND darker
                // than the ink, hue alone can overstate legibility through the
                // transition. Only the weak strokes contribute to either score.
                if (Math.Min(_lighter, _darker) >= .10 * _area)
                    score = (score + _luminance.ColourScore(_area)) * .5;
                if (score < (last?.Edge is null ? enter : retain))
                    return new(face);
                bool darkRim = _white.ColourScore(_area) >= (last?.Edge == Colors.Black ? retain : enter);
                return new(face, darkRim ? Colors.Black : Colors.White);
            }

            double threshold = last?.Edge is null ? .060 : .038;
            if (_original.Score(_area) < threshold) return new(face);

            double dark = _black.Score(_area), light = _white.Score(_area);
            // Keep the previous polarity on a near tie unless that would add
            // an avoidable edge. Never carry a rim onto a now-readable surface.
            bool preferDark = Math.Abs(light - dark) < .045 && (dark < threshold) == (light < threshold)
                ? (last?.Text ?? face).R < 128
                : dark < light;
            var ink = preferDark ? Colors.Black : Colors.White;
            return Math.Min(dark, light) < threshold ? new(ink) : new(ink, preferDark ? Colors.White : Colors.Black);
        }

        private struct Risk
        {
            internal double Tile;
            private double _sum, _peak;

            internal void Add(double ratio, double coverage, double minimum = Minimum)
            {
                if (ratio >= minimum) return;
                double loss = (minimum - ratio) * coverage / (minimum - 1);
                Tile += loss;
                _sum += loss;
            }

            internal void Close(double weight) => _peak = Math.Max(_peak, Tile / weight);

            // A flat brush is a single sample with no tiles. A uniform bitmap
            // should get exactly the same decision, even on a tiny text run.
            internal readonly double ColourScore(double weight)
            {
                double mean = _sum / weight;
                return mean + .22 * Math.Max(mean, _peak);
            }

            internal readonly double Score(double weight) => _sum / weight + .22 * _peak;
        }
    }
}
