using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using RapidOcrNet;

namespace OverTranslate.Services.Ocr;

internal enum LineReader
{
    General,
    OverOcr,
    OverOcrNativePixel,
}

/// <summary>Owns the dynamic-width CPU recognizer and the small pixel detector for a single installation.</summary>
internal sealed class OverOcrReader : IDisposable
{
    internal TextRecognizer Recognizer { get; }
    private readonly bool _ownsRecognizer;
    private readonly Lazy<InferenceSession> _pixelDetector;
    internal InferenceSession PixelDetector => _pixelDetector.Value;

    internal OverOcrReader(OcrLanguagePack pack, int threads, TextRecognizer? shared = null)
    {
        VerifyFiles(pack);
        _ownsRecognizer = shared is null;
        Recognizer = shared ?? new TextRecognizer();
        try
        {
            var pixelPath = pack.PathOf("pixelDetector");
            _pixelDetector = new Lazy<InferenceSession>(() =>
            {
                using var options = OnnxOcrEngine.CreateDetectorSessionOptions();
                return new InferenceSession(pixelPath, options);
            });

            using var options = RapidOcr.GetDefaultSessionOptions(threads);
            string dictionary = pack.PathOf("dictionary");
            Recognizer.InitModel(pack.PathOf("recognizer"), dictionary, options);
            RecognizerLines.CheckOverOcr(Recognizer, File.ReadAllLines(dictionary));
        }
        catch
        {
            if (_ownsRecognizer && RecognizerLines.Initialized(Recognizer)) Recognizer.Dispose();
            throw;
        }
    }

    // The store checks sizes at startup. Verify content once per load, never in a frame loop.
    internal static void VerifyFiles(OcrLanguagePack pack)
    {
        var manifest = pack.Store.Manifest ?? throw new InvalidDataException("Missing OverOCR manifest");
        foreach (var file in manifest.Files)
        {
            using var input = File.OpenRead(pack.PathOf(file.Role));
            if (input.Length != file.Size ||
                !Convert.ToHexString(SHA256.HashData(input)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Invalid OverOCR file: {file.Name}");
        }

        using var config = JsonDocument.Parse(File.ReadAllBytes(pack.PathOf("config")));
        var root = config.RootElement;
        var recognition = root.GetProperty("recognition");
        var ctc = root.GetProperty("ctc");
        if (root.GetProperty("model").GetString() != "OverOCR-JA-PP-OCRv6" ||
            root.GetProperty("version").GetString() != "v" + manifest.Version ||
            recognition.GetProperty("height").GetInt32() != RecognizerLines.InputHeight ||
            recognition.GetProperty("channel_order").GetString() != "BGR" ||
            recognition.GetProperty("mean").GetDouble() != 127.5 ||
            recognition.GetProperty("std").GetDouble() != 127.5 ||
            ctc.GetProperty("blank").GetInt32() != 0 || ctc.GetProperty("space").GetInt32() != 19054 ||
            ctc.GetProperty("classes").GetInt32() != 19055)
            throw new InvalidDataException("Unsupported OverOCR configuration");
    }

    public void Dispose()
    {
        if (_pixelDetector.IsValueCreated) _pixelDetector.Value.Dispose();
        if (_ownsRecognizer) Recognizer.Dispose();
    }
}
