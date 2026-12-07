using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// The text detector's input — the picture normalised channel by channel into a 1×3×H×W tensor —
/// held in one block of native memory that is handed from each detection to the next instead of
/// allocated for every one.
/// </summary>
/// <remarks>
/// <para>The library builds this tensor as a new managed array on every detection: three floats a
/// pixel, some 20 MB for a 1700×960 block. That is far past the size the collector puts on the large
/// object heap, which it sweeps only in a full collection, and on a live overlay — a detection every
/// time the picture changes, and the gate's besides — it was half of everything that heap was asked
/// for. The library also filled it through an indexer that allocates an index array per value, three
/// per pixel: some 40 MB a second of short-lived garbage on top.</para>
///
/// <para>One block is kept, the largest asked for, and reused by any detection it is large enough
/// for; a smaller detection does not shrink it. A second detection running at the same time gets a
/// block of its own, freed when it is done unless the kept one has gone. The kept block is freed
/// once no detection has asked for <see cref="IdleRelease"/>, so a screenshot translation does not
/// leave it behind, while a realtime session — a detection every few seconds at most — keeps it.
/// Native, so none of it is the collector's to sweep.</para>
///
/// <para>The values are the library's, computed the same way in the same order (see
/// <c>RapidOcrNet.OcrUtils.SubtractMeanNormalize</c>): <c>(byte - mean[c]) * norm[c]</c>, the first
/// three bytes of each pixel for a colour picture and the one byte three times for a grey one. A
/// test holds the two to the bit.</para>
/// </remarks>
internal sealed unsafe class DetectorInputTensor : IDisposable
{
    /// <summary>How long the kept block may go unasked for before it is freed.</summary>
    internal static readonly TimeSpan IdleRelease = TimeSpan.FromSeconds(10);

    private static readonly object Sync = new();
    private static Block? _kept;
    private static long _uses;
    private static long _usesAtLastCheck;
    private static System.Threading.Timer? _idle;

    private Block? _block;

    private DetectorInputTensor(Block block, int width, int height)
    {
        _block = block;
        Tensor = new DenseTensor<float>(
            new NativeFloats(block.Floats, 3 * width * height).Memory, [1, 3, height, width]);
    }

    /// <summary>The tensor, valid until this is disposed.</summary>
    public DenseTensor<float> Tensor { get; }

    /// <summary>
    /// <paramref name="source"/> normalised with the detector's <paramref name="mean"/> and
    /// <paramref name="norm"/>; the picture must be grey or BGRA, as the library requires.
    /// </summary>
    public static DetectorInputTensor From(SKBitmap source, float[] mean, float[] norm)
    {
        var colorType = source.Info.ColorType;
        if (colorType is not (SKColorType.Gray8 or SKColorType.Bgra8888))
            throw new ArgumentException(
                $"This image needs to be '{SKColorType.Bgra8888}' or '{SKColorType.Gray8}', but got '{colorType}'.");

        int width = source.Width, height = source.Height;
        var block = Take(3L * width * height);
        try
        {
            Fill(block.Floats, source, mean, norm);
            return new DetectorInputTensor(block, width, height);
        }
        catch
        {
            Give(block);
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _block, null) is { } block) Give(block);
    }

    /// <summary>The bytes the kept block holds now, zero when there is none; for tests.</summary>
    internal static long KeptBytes
    {
        get { lock (Sync) return _kept is null ? 0 : _kept.Count * sizeof(float); }
    }

    /// <summary>Frees the kept block if no detection has asked since the last check; for the timer and tests.</summary>
    internal static void ReleaseIfIdle()
    {
        Block? free = null;
        lock (Sync)
        {
            if (_uses != _usesAtLastCheck)
            {
                _usesAtLastCheck = _uses;
                return;
            }
            free = _kept;
            _kept = null;
            _idle?.Dispose();
            _idle = null;
        }
        free?.Free();
    }

    private static Block Take(long floats)
    {
        lock (Sync)
        {
            _uses++;
            if (_kept is { } kept && kept.Count >= floats)
            {
                _kept = null;
                return kept;
            }
        }
        return Block.Allocate(floats);
    }

    private static void Give(Block block)
    {
        Block? free = block;
        lock (Sync)
        {
            _uses++;
            if (_kept is null || _kept.Count < block.Count)
            {
                free = _kept;
                _kept = block;
                _idle ??= new System.Threading.Timer(_ => ReleaseIfIdle(), null, IdleRelease, IdleRelease);
            }
        }
        free?.Free();
    }

    private static void Fill(float* target, SKBitmap source, float[] mean, float[] norm)
    {
        int width = source.Width, height = source.Height;
        int rowBytes = source.RowBytes, bytesPerPixel = source.BytesPerPixel;
        long plane = (long)width * height;
        ReadOnlySpan<byte> pixels = source.GetPixelSpan();
        float mean0 = mean[0], mean1 = mean[1], mean2 = mean[2];
        float norm0 = norm[0], norm1 = norm[1], norm2 = norm[2];
        bool grey = source.Info.ColorType == SKColorType.Gray8;

        for (int y = 0; y < height; y++)
        {
            int row = y * rowBytes;
            float* first = target + (long)y * width;
            float* second = first + plane;
            float* third = second + plane;
            if (grey)
            {
                for (int x = 0; x < width; x++)
                {
                    float value = pixels[row + x];
                    first[x] = (value - mean0) * norm0;
                    second[x] = (value - mean1) * norm1;
                    third[x] = (value - mean2) * norm2;
                }
            }
            else
            {
                for (int x = 0; x < width; x++)
                {
                    int at = row + x * bytesPerPixel;
                    first[x] = (pixels[at] - mean0) * norm0;
                    second[x] = (pixels[at + 1] - mean1) * norm1;
                    third[x] = (pixels[at + 2] - mean2) * norm2;
                }
            }
        }
    }

    /// <summary>Native floats, freed by <see cref="Free"/> or, if that never happens, late.</summary>
    private sealed class Block
    {
        private nint _pointer;

        private Block(nint pointer, long floats)
        {
            _pointer = pointer;
            Count = floats;
        }

        ~Block()
        {
            if (_pointer != 0) NativeMemory.Free((void*)_pointer);
        }

        public float* Floats => (float*)_pointer;

        public long Count { get; }

        public static Block Allocate(long floats) =>
            new((nint)NativeMemory.Alloc((nuint)(floats * sizeof(float))), floats);

        public void Free()
        {
            var pointer = Interlocked.Exchange(ref _pointer, 0);
            if (pointer != 0) NativeMemory.Free((void*)pointer);
            GC.SuppressFinalize(this);
        }
    }

    /// <summary>Native floats as a <see cref="Memory{T}"/>, which is what a tensor is built on.</summary>
    /// <remarks>
    /// Already fixed in place, so pinning is free; the memory belongs to the block it was cut from,
    /// which outlives every use of this.
    /// </remarks>
    private sealed class NativeFloats(float* pointer, int length) : MemoryManager<float>
    {
        public override Span<float> GetSpan() => new(pointer, length);

        public override MemoryHandle Pin(int elementIndex = 0) => new(pointer + elementIndex);

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}
