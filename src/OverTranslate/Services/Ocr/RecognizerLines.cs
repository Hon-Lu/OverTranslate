using System.Reflection;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using RapidOcrNet;
using SkiaSharp;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// RapidOcrNet 3.0.0 builds an index array per input channel and per output score.
/// A single line can have over a million scores. Reuse the detector's tensor lease
/// and read each time step as a contiguous span, keeping the existing model and keys.
/// </summary>
internal static class RecognizerLines
{
    internal const int InputHeight = 48;

    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly FieldInfo? Session = typeof(TextRecognizer).GetField("_crnnNet", Instance);
    private static readonly FieldInfo? Input = typeof(TextRecognizer).GetField("_inputName", Instance);
    private static readonly FieldInfo? Keys = typeof(TextRecognizer).GetField("_keys", Instance);
    private static readonly float[]? Mean = typeof(TextRecognizer).GetField("MeanValues", Static)?.GetValue(null) as float[];
    private static readonly float[]? Norm = typeof(TextRecognizer).GetField("NormValues", Static)?.GetValue(null) as float[];

    internal static bool Initialized(TextRecognizer recognizer) =>
        Session?.GetValue(recognizer) is InferenceSession;

    internal static void CheckOverOcr(TextRecognizer recognizer, string[] dictionary)
    {
        if (Session?.GetValue(recognizer) is not InferenceSession model ||
            Keys?.GetValue(recognizer) is not string[] keys || Input?.GetValue(recognizer) is not string ||
            Mean is null || Norm is null || dictionary.Length != 19053 || keys.Length != dictionary.Length + 2 ||
            keys[^1] != " " || !keys.AsSpan(1, dictionary.Length).SequenceEqual(dictionary) ||
            model.OutputMetadata.First().Value.Dimensions[^1] != keys.Length)
            throw new System.IO.InvalidDataException("OverOCR recognizer and CTC dictionary do not match");
    }

    internal static TextLine[] Read(TextRecognizer recognizer, SKBitmap[] parts, LineReader reader = LineReader.General)
    {
        if (Session?.GetValue(recognizer) is not InferenceSession model ||
            Input?.GetValue(recognizer) is not string name ||
            Keys?.GetValue(recognizer) is not string[] keys || Mean is null || Norm is null)
            return recognizer.GetTextLines(parts);

        var lines = new TextLine[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            int width = InputWidth(part.Width, part.Height, reader);
            using var resized = part.Resize(new SKSizeI(width, InputHeight), OnnxOcrEngine.NetworkSampling);
            using var input = DetectorInputTensor.From(resized, Mean, Norm);
            var value = NamedOnnxValue.CreateFromTensor(name, input.Tensor);
            try
            {
                using var output = model.Run(new[] { value });
                var scores = output[0].AsTensor<float>();
                if (scores is not DenseTensor<float> dense || dense.IsReversedStride ||
                    dense.Dimensions.Length != 3 || dense.Dimensions[0] != 1)
                {
                    lines[i] = recognizer.GetTextLine(part);
                    continue;
                }
                lines[i] = Decode(dense, keys);
            }
            catch (Exception) when (reader == LineReader.General)
            {
                // Match GetTextLine's per-line inference failure behaviour.
                lines[i] = new TextLine();
            }
        }
        return lines;
    }

    internal static int InputWidth(int width, int height, LineReader reader)
    {
        int scaled = (int)(width * ((float)InputHeight / height));
        if (reader == LineReader.General) return scaled;
        // Native pixel fonts have unusually wide spacing. Only compress long runs on that grid.
        if (reader == LineReader.OverOcrNativePixel && scaled > 120)
            scaled = Math.Max(112, scaled * 80 / 100);
        // Use the v1.0.1 reader's limits. A sliver or scene-wide rule must not break the whole session.
        return Math.Clamp(scaled, 8, 4096);
    }

    internal static TextLine Decode(DenseTensor<float> scores, string[] keys)
    {
        int columns = scores.Dimensions[1], classes = scores.Dimensions[2];
        var data = scores.Buffer.Span;
        List<string> text = [];
        List<float> confidence = [];
        List<int> positions = [];
        int previous = 0;
        for (int column = 0; column < columns; column++)
        {
            var row = data.Slice(column * classes, classes);
            int winner = 0;
            float best = -1000f;
            for (int k = 0; k < row.Length; k++)
            {
                if (row[k] > best)
                {
                    best = row[k];
                    winner = k;
                }
            }

            // A blank or out-of-dictionary class also breaks a run of identical symbols.
            if (winner != previous && winner > 0 && winner < keys.Length)
            {
                text.Add(keys[winner]);
                confidence.Add(best);
                positions.Add(column);
            }
            previous = winner;
        }
        return new TextLine
        {
            Chars = text.ToArray(), CharScores = confidence.ToArray(), CharCols = positions.ToArray(),
            ColCount = columns,
        };
    }
}
