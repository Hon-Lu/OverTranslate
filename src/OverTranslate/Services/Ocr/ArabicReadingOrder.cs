using System.Text;
using System.Text.RegularExpressions;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// The Arabic PP-OCRv5 recogniser emits columns from the left edge. Its Arabic labels,
/// including vowel marks, run backwards, but an embedded key name or number runs forwards.
/// Decode the model output once, before grouping. WPF and translators take logical text.
/// </summary>
internal static partial class ArabicReadingOrder
{
    // Keep internal punctuation in a version, clock or file name. Leave surrounding
    // punctuation to the paragraph. A spaced slash separates two counters in RTL.
    private const string Word = @"[a-zA-ZÀ-ÖØ-öø-ÿ\u0370-\u03FF\d]+";
    [GeneratedRegex(@"[\uD800-\uDBFF][\uDC00-\uDFFF]|" + Word + @"(?:(?:[._:/+\-٫٬،]| +)" + Word + ")*", RegexOptions.CultureInvariant)]
    private static partial Regex ForwardRun();

    [GeneratedRegex(@"(?<=\d)(?: +/ *|/ +)(?=\d)", RegexOptions.CultureInvariant)]
    private static partial Regex SpacedSlash();

    // Arabic-Indic digits surrounding a spaced slash form two RTL groups
    // even without a label. A tight fraction stays one forward run.
    [GeneratedRegex(@"\A[٠-٩]+ +/ +[٠-٩]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex StandaloneCounter();

    internal static string Decode(string visual)
    {
        if (!HasArabicLetter(visual) && !StandaloneCounter().IsMatch(visual)) return visual;

        // Reverse labels, keeping the dictionary’s supplementary symbols intact.
        // The model also emitted combining marks in reverse order.
        var text = visual.ToCharArray();
        foreach (Match run in ForwardRun().Matches(visual))
            Array.Reverse(text, run.Index, run.Length);
        Array.Reverse(text);
        for (int i = 0; i < text.Length; i++)
            text[i] = text[i] switch
            {
                '(' => ')', ')' => '(', '[' => ']', ']' => '[', '{' => '}', '}' => '{',
                var c => c,
            };
        var decoded = new string(text);
        return decoded.Contains('/') ? SpacedSlash().Replace(decoded, " / ") : decoded;
    }

    // This is one physical row, after the existing panel/column/gap checks. Its
    // fragments have already been decoded. Never reverse a vertical list of lines.
    internal static string? JoinRow(IReadOnlyList<OcrTextBlock> pieces)
    {
        if (pieces.Count < 2 || !pieces.Any(p => HasArabicLetter(p.Text))) return null;
        var result = new StringBuilder();
        for (int right = pieces.Count - 1; right >= 0;)
        {
            int left = right;
            while (left > 0 && ContinuesForwardRun(pieces[left - 1].Text, pieces[left].Text)) left--;

            for (int i = left; i <= right; i++)
            {
                var part = pieces[i].Text.Trim();
                if (part.Length == 0) continue;
                if (result.Length > 0 && !"؟،؛.!?:,%٪)]".Contains(part[0])) result.Append(' ');
                result.Append(part);
            }
            right = left - 1;
        }
        return result.ToString();
    }

    private static bool ContinuesForwardRun(string left, string right) =>
        !HasArabicLetter(left) && !HasArabicLetter(right) &&
        (left.Any(char.IsAsciiLetter) || right.Any(char.IsAsciiLetter)) &&
        left.Any(char.IsAsciiLetterOrDigit) && right.Any(char.IsAsciiLetterOrDigit);

    private static bool HasArabicLetter(string text)
    {
        foreach (char c in text)
            if (IsLetter(c)) return true;
        return false;
    }

    internal static bool IsLetter(char c) =>
        c is >= '\u0600' and <= '\u06FF' or >= '\u0750' and <= '\u077F' or >= '\u08A0' and <= '\u08FF'
            or >= '\uFB50' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF' && char.IsLetter(c);
}
