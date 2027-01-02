using System.Text.Json.Serialization;

namespace OverTranslate.Services.Realtime;

/// <summary>
/// How to choose the writing direction of a watched block.
/// </summary>
/// <remarks>
/// The choice belongs to the block independently of its profile. A saved framing keeps
/// that choice, including Auto, even when the current page has a known direction.
/// <see cref="Models.RealtimeSettings.TextOrientation"/> supplies the next new block's choice.
/// Keep Horizontal at zero for older placements that omit a direction.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RealtimeTextOrientation
{
    /// <summary>Read horizontal rows.</summary>
    Horizontal,

    /// <summary>Written down the column, top to bottom, columns running right to left.</summary>
    Vertical,

    /// <summary>Detect horizontal rows or vertical columns from the text in this block.</summary>
    Auto,
}
