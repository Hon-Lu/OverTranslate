using System.Windows;
using OverTranslate.Services;

namespace OverTranslate.Layout;

/// <summary>
/// Whether a block's geometry is a place on the page at all: every coordinate finite, no box empty.
/// </summary>
/// <remarks>
/// <para>A recogniser can hand back NaN. On an AMD Vega 8 the manga detector's boxes came back NaN
/// (#454): a NaN score is not below the score floor and a NaN side is not below the minimum, so
/// they went through as blocks — very likely why every page there read as exactly 100 bubbles and
/// 200 blocks. From there NaN reached the overlays, which gave it to WPF — <c>UIElement.Measure</c> refuses a NaN size, and
/// <c>Rect.Inflate</c> turns a NaN box into <see cref="Rect.Empty"/>, whose left edge is infinity,
/// which <c>Canvas.SetLeft</c> refuses. Either exception tore the capture session down, and on the
/// realtime path the same NaN took the whole application with it.</para>
///
/// <para>Such a block is dropped where recognition hands its blocks out, so nothing after —
/// translation, placement, either overlay — ever holds one; and each overlay skips one again where
/// it draws, for any that arrives some other way. Only the non-finite: a box of zero width or
/// height is still a place, every layout already copes with it, and leaving it alone keeps every
/// ordinary page exactly as it was.</para>
/// </remarks>
internal static class DrawableBox
{
    /// <summary>A finite, non-empty rectangle.</summary>
    public static bool Holds(Rect box) =>
        !box.IsEmpty
        && double.IsFinite(box.X) && double.IsFinite(box.Y)
        && double.IsFinite(box.Width) && double.IsFinite(box.Height);

    /// <summary>Its box, its lines and its glyph heights all finite.</summary>
    public static bool Holds(OcrTextBlock block) =>
        Holds(block.Bounds)
        && LinesHold(block.SourceLineBounds)
        && Finite(block.RenderGlyphHeight)
        && Finite(block.FontGlyphHeight)
        && Finite(block.LayoutGlyphHeight)
        && (block.LayoutBounds == default || Holds(block.LayoutBounds));

    /// <inheritdoc cref="Holds(OcrTextBlock)"/>
    public static bool Holds(TranslatedBlock block) =>
        Holds(block.Bounds)
        && LinesHold(block.SourceLineBounds)
        && Finite(block.RenderGlyphHeight)
        && Finite(block.FontGlyphHeight);

    /// <summary>
    /// <paramref name="blocks"/> without the ones that are not a place on the page; the same list
    /// when every block is.
    /// </summary>
    public static List<OcrTextBlock> Only(List<OcrTextBlock> blocks, out int dropped)
    {
        dropped = 0;
        foreach (var block in blocks)
            if (!Holds(block)) dropped++;
        return dropped == 0 ? blocks : blocks.Where(Holds).ToList();
    }

    private static bool LinesHold(IReadOnlyList<Rect>? lines) => lines is null || lines.All(Holds);

    private static bool Finite(double? value) => value is not { } v || double.IsFinite(v);
}
