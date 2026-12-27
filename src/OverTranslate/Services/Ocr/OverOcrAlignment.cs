using System.Drawing;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// One anchor per frozen screenshot. The crop coordinates are the integer pixels actually cloned,
/// not screen coordinates or DIPs. A live region has a fixed crop and passes no offset.
/// </summary>
internal sealed class OverOcrAlignment
{
    private Rectangle _first;
    private OverOcrModel.Installation? _reader;

    internal Point Offset(Rectangle crop, OverOcrModel.Installation? reader)
    {
        if (reader is null || reader != _reader || crop.Size != _first.Size || !_first.IntersectsWith(crop))
        {
            _first = crop;
            _reader = reader;
            return Point.Empty;
        }
        return new Point(crop.X - _first.X, crop.Y - _first.Y);
    }

    internal static int Mod(int value, int stride) => (value % stride + stride) % stride;

    // A shift by one whole detector stride is equivalent. Use blank padding on either side
    // before growing the tensor. Leave two pixels next to the content and never clip it.
    internal static int? Fit(int shift, int slack, int padding, int stride)
    {
        int available = Math.Max(0, padding - 2);
        if (shift <= slack + available) return shift;
        if (shift - stride >= -available) return shift - stride;
        return null;
    }
}
