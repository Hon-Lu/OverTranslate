using System.Drawing;
using System.Security.Cryptography;

namespace OverTranslate.Services.Realtime;

/// <summary>
/// The last few pages read by one region loop. Never retain a bitmap. Reuse
/// OCR only on an exact return, never for a confirmation or a local edit.
/// </summary>
internal sealed class RealtimeDialoguePages
{
    private const int Capacity = 4;
    private readonly Queue<(string Key, OcrTextBlock[] Blocks)> _pages = new();

    public bool Empty => _pages.Count == 0;

    // The cheap change detector can miss a small punctuation edit. Pay for
    // every pixel only on a page turn, never on every frame or poll.
    internal static unsafe string Key(Bitmap frame)
    {
        using var pixels = FramePixels.Lock(frame);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int y = 0; y < pixels.Height; y++)
            digest.AppendData(new ReadOnlySpan<byte>(pixels.Row(y), pixels.Width * 4));
        return $"{pixels.Width}x{pixels.Height}:{Convert.ToHexString(digest.GetHashAndReset())}";
    }

    public List<OcrTextBlock>? Find(string key)
    {
        foreach (var page in _pages)
            if (page.Key == key) return [.. page.Blocks];
        return null;
    }

    public void Remember(Bitmap frame, string? key, List<OcrTextBlock> blocks)
    {
        if (blocks.Count > 128 || blocks.Count(block => block.IsSpeechBalloon) < 2) return;
        if (_pages.Count == Capacity) _pages.Dequeue();
        _pages.Enqueue((key ?? Key(frame), [.. blocks]));
    }
}
