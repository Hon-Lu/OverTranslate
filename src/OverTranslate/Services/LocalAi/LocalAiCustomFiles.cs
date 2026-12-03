using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace OverTranslate.Services.LocalAi;

internal enum LocalAiCustomStatus
{
    /// <summary>A model that can be picked.</summary>
    Usable,
    /// <summary>Not a model llama.cpp can run on its own: not a GGUF file, or a vision projector.</summary>
    Unusable,
}

/// <summary>One file of the custom folder, as the model list shows it.</summary>
internal sealed record LocalAiCustomFile(LocalAiModel Model, LocalAiCustomStatus Status);

/// <summary>What can be told of a file from its first bytes.</summary>
internal static partial class LocalAiGguf
{
    private const uint Magic = 0x46554747; // "GGUF", read little-endian
    private const string ArchitectureKey = "general.architecture";

    // Every key is read through until the architecture, and the arrays before it (a tokenizer's
    // vocabulary, if it came first) can be long: past this, the file is taken for something else.
    private const int MaxKeys = 4096;
    private const int MaxStringBytes = 1 << 20;

    // The architecture a vision projector (mmproj) declares: it is loaded next to a model, never as one.
    private const string ProjectorArchitecture = "clip";

    /// <summary>
    /// The model's architecture as the file names it; "" for a GGUF file that names none, and null
    /// for anything that is not GGUF or cannot be read as it.
    /// </summary>
    internal static string? ReadArchitecture(Stream stream)
    {
        try
        {
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (reader.ReadUInt32() != Magic) return null;
            if (reader.ReadUInt32() < 2) return null; // version 1 counted in 32 bits, and llama.cpp no longer reads it
            reader.ReadUInt64(); // tensors
            var keys = reader.ReadUInt64();
            for (ulong i = 0; i < keys && i < MaxKeys; i++)
            {
                var key = ReadString(reader);
                var type = reader.ReadUInt32();
                if (key == ArchitectureKey && type == StringType) return ReadString(reader);
                Skip(reader, type);
            }

            return "";
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Whether an architecture read by <see cref="ReadArchitecture"/> is one of a model to run.</summary>
    internal static bool IsRunnable(string? architecture) =>
        !string.IsNullOrEmpty(architecture) && architecture != ProjectorArchitecture;

    /// <summary>
    /// Whether the file is a later part of a model split over several files: llama.cpp is given the
    /// first and finds the rest, so only that one is a model to list.
    /// </summary>
    internal static bool IsLaterPart(string fileName) =>
        SplitPart().Match(fileName) is { Success: true } match && match.Groups[2].Value.TrimStart('0') != "1";

    /// <summary>
    /// Whether <paramref name="fileName"/> is a part of the model whose first part is
    /// <paramref name="firstPart"/>: the same name before the part number, and the same count of
    /// parts. A file that is not split is a part of itself alone.
    /// </summary>
    internal static bool IsPartOf(string fileName, string firstPart)
    {
        if (string.Equals(fileName, firstPart, StringComparison.OrdinalIgnoreCase)) return true;
        var first = SplitPart().Match(firstPart);
        var other = SplitPart().Match(fileName);
        return first.Success && other.Success &&
               string.Equals(first.Groups[1].Value, other.Groups[1].Value, StringComparison.OrdinalIgnoreCase) &&
               first.Groups[3].Value == other.Groups[3].Value;
    }

    [GeneratedRegex(@"^(.*)-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase)]
    private static partial Regex SplitPart();

    private const uint StringType = 8;
    private const uint ArrayType = 9;

    private static string ReadString(BinaryReader reader)
    {
        var length = reader.ReadUInt64();
        if (length > MaxStringBytes) throw new InvalidDataException("string too long");
        return Encoding.UTF8.GetString(reader.ReadBytes((int)length));
    }

    private static void Skip(BinaryReader reader, uint type)
    {
        if (type == StringType)
        {
            SkipBytes(reader, reader.ReadUInt64());
            return;
        }

        if (type == ArrayType)
        {
            var element = reader.ReadUInt32();
            var count = reader.ReadUInt64();
            if (element == StringType)
            {
                for (ulong i = 0; i < count; i++) SkipBytes(reader, reader.ReadUInt64());
                return;
            }

            if (element == ArrayType) throw new InvalidDataException("nested arrays");
            SkipBytes(reader, checked(count * (ulong)SizeOf(element)));
            return;
        }

        SkipBytes(reader, (ulong)SizeOf(type));
    }

    private static int SizeOf(uint type) => type switch
    {
        0 or 1 or 7 => 1,  // uint8, int8, bool
        2 or 3 => 2,       // uint16, int16
        4 or 5 or 6 => 4,  // uint32, int32, float32
        10 or 11 or 12 => 8, // uint64, int64, float64
        _ => throw new InvalidDataException($"unknown GGUF value type {type}"),
    };

    private static void SkipBytes(BinaryReader reader, ulong count)
    {
        var stream = reader.BaseStream;
        if (count > (ulong)(stream.Length - stream.Position)) throw new EndOfStreamException();
        stream.Seek((long)count, SeekOrigin.Current);
    }
}
