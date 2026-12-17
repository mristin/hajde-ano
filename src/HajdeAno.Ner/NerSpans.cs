using System.Globalization;

namespace HajdeAno.Ner;

/// <summary>Per-character predictions of the model over a text.</summary>
/// <param name="Entity">Probability that the character belongs to an entity (not <c>O</c>).</param>
/// <param name="Kind">Most likely category (index into the categories), -1 outside any token.</param>
/// <param name="Begins">True at the first character of a token that more likely begins an entity.</param>
public sealed record CharPredictions(float[] Entity, int[] Kind, bool[] Begins);

/// <summary>A detected span with the index of its category.</summary>
public readonly record struct NerSpan(int Start, int End, int Kind);

/// <summary>
/// Turns per-character predictions into spans. This is the same algorithm as
/// <c>detect</c> in <c>dev/train_ner.py</c>, which measured the recall of the model.
/// </summary>
public static class NerSpans
{
    /// <summary>Same as <c>str.isalnum</c> in Python (per UTF-16 code unit).</summary>
    public static bool IsAlnum(char c) =>
        char.GetUnicodeCategory(c)
            is UnicodeCategory.UppercaseLetter
                or UnicodeCategory.LowercaseLetter
                or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter
                or UnicodeCategory.OtherLetter
                or UnicodeCategory.DecimalDigitNumber
                or UnicodeCategory.LetterNumber
                or UnicodeCategory.OtherNumber;

    /// <summary>
    /// Find the spans. Tagged tokens separated only by spaces or tabs form one span if the
    /// right token is a continuation (of any category: the model sometimes switches from
    /// <c>B-COURT</c> to <c>I-GOVERNMENT_AGENCY</c> inside a name). Spans are extended to
    /// whole words, since the application replaces whole words.
    /// </summary>
    public static List<NerSpan> Detect(string text, CharPredictions p, float threshold)
    {
        var n = text.Length;
        var marked = new bool[n];
        for (var k = 0; k < n; k++)
        {
            marked[k] = p.Entity[k] >= threshold;
        }

        var spans = new List<NerSpan>();
        var i = 0;
        while (i < n)
        {
            if (!marked[i] || char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            var start = i;
            while (start > 0 && IsAlnum(text[start - 1]))
            {
                start--;
            }

            var end = i;
            while (end < n)
            {
                if (marked[end] && !char.IsWhiteSpace(text[end]))
                {
                    end++;
                    continue;
                }

                var j = end;
                while (j < n && text[j] is ' ' or '\t')
                {
                    j++;
                }

                if (j > end && j < n && marked[j] && !p.Begins[j])
                {
                    end = j;
                    continue;
                }

                break;
            }

            while (end < n && IsAlnum(text[end]))
            {
                end++;
            }

            // Drop trailing punctuation only if the model did not tag it ("CHF 380.-" keeps ".-").
            while (end > start && !IsAlnum(text[end - 1]) && !marked[end - 1])
            {
                end--;
            }

            if (end > start)
            {
                spans.Add(new NerSpan(start, end, MajorityKind(p.Kind, start, end)));
            }

            i = Math.Max(end, i + 1);
        }

        return spans;
    }

    /// <summary>The most frequent category in the range; ties go to the one seen first.</summary>
    private static int MajorityKind(int[] kinds, int start, int end)
    {
        var counts = new Dictionary<int, int>();
        var order = new List<int>();
        for (var k = start; k < end; k++)
        {
            var kind = kinds[k];
            if (kind < 0)
            {
                continue;
            }

            if (!counts.TryGetValue(kind, out var c))
            {
                order.Add(kind);
            }

            counts[kind] = c + 1;
        }

        var best = -1;
        foreach (var kind in order)
        {
            if (best < 0 || counts[kind] > counts[best])
            {
                best = kind;
            }
        }

        return best;
    }
}
