using System.Globalization;
using System.Text;
using HajdeAno.Core.Documents;
using static HajdeAno.Core.Tests.PdfBuilder;

namespace HajdeAno.Core.Tests;

/// <summary>
/// Random layouts as real documents have them (words placed one by one, kerning arrays,
/// justified text, two columns, tight lines, mixed sizes, small baseline shifts), with
/// random replacements (adjacent words, long placeholders for short values). Every
/// result must have every placeholder, none of the replaced values, and the rest of the
/// text in order. Seeded, so that a failure can be replayed.
/// </summary>
public sealed class PdfLayoutFuzzTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly string[] Words =
    [
        "Mia",
        "Zora",
        "Blumenthal",
        "Ivo",
        "Kessler",
        "AG",
        "Olten",
        "5",
        "12.3.2024",
        "CHF",
        "1'200.50",
        "Klage",
        "vom",
        "gegen",
        "und",
        "die",
        "Rechnung",
        "Nr.",
        "Vertrag",
        "bestreitet",
        "Herr",
        "Frau",
        "Zeuge",
        "Gericht",
        "Bern",
        "X",
    ];

    private static readonly string[] Placeholders =
    [
        "[PERSON_1]",
        "[PERSON_2_FIRST]",
        "[PERSON_12_LAST]",
        "[ORG_3_ABBR]",
        "[CITY_1]",
        "[AMOUNT_12]",
        "[DATE_1]",
        "[CASE_NUMBER_10]",
        "[P1]",
    ];

    private const int Seeds = 1000;

    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Line(Random r, List<string> words, double x, double y, double size)
    {
        var sb = new StringBuilder();
        switch (r.Next(4))
        {
            case 0: // One string.
                sb.Append($"BT /F1 {N(size)} Tf {N(x)} {N(y)} Td ({string.Join(" ", words)}) Tj ET\n");
                break;
            case 1: // Word by word, each placed (like many PDF producers).
                var cx = x;
                foreach (var w in words)
                {
                    sb.Append($"BT /F1 {N(size)} Tf 1 0 0 1 {N(cx)} {N(y)} Tm ({w}) Tj ET\n");
                    cx +=
                        (PdfAnonymizer.HelveticaWidth(w) / 1000 * size)
                        + (size * (0.25 + (r.NextDouble() * 0.3)));
                }

                break;
            case 2: // Kerning array, spaces as gaps (no space characters).
                sb.Append($"BT /F1 {N(size)} Tf {N(x)} {N(y)} Td [");
                foreach (var w in words)
                {
                    sb.Append($"({w}) -{r.Next(250, 400)} ");
                }

                sb.Append("] TJ ET\n");
                break;
            default: // Justified: word spacing.
                sb.Append(
                    $"BT /F1 {N(size)} Tf {N(r.NextDouble() * 4)} Tw {N(x)} {N(y)} Td ({string.Join(" ", words)}) Tj ET\n"
                );
                break;
        }

        return sb.ToString();
    }

    private static string Page(Random r)
    {
        var content = new StringBuilder();
        var columns = r.Next(3) == 0 ? 2 : 1;
        var size = new[] { 8, 9.5, 10, 11, 12 }[r.Next(5)];
        var leading = size * (1.05 + (r.NextDouble() * 0.4));
        for (var c = 0; c < columns; c++)
        {
            var y = 780.0;
            for (var l = 0; l < 8; l++)
            {
                var count = r.Next(1, columns == 2 ? 4 : 7);
                var words = Enumerable
                    .Range(0, count)
                    .Select(_ => Words[r.Next(Words.Length)])
                    .ToList();
                var lineSize = r.Next(6) == 0 ? size * 1.4 : size;
                var shift = r.Next(5) == 0 ? (r.NextDouble() - 0.5) * 0.3 * size : 0;
                content.Append(Line(r, words, 60 + (c * 270), y + shift, lineSize));
                y -= leading * (lineSize / size);
            }
        }

        return content.ToString();
    }

    [Fact]
    public void Random_layouts_and_replacements_are_anonymized_and_verified()
    {
        var failures = new List<string>();
        for (var seed = 0; seed < Seeds; seed++)
        {
            var r = new Random(seed);
            var page = Page(r);
            var pdf = Document("x", page);
            var text = PdfTextReader.Read(pdf).Text;

            // Random words to replace (whole words), sometimes two adjacent ones.
            var spans = new List<(int Start, int Length)>();
            var wordStarts = new List<(int Start, int Length)>();
            for (var i = 0; i < text.Length; )
            {
                if (char.IsWhiteSpace(text[i]))
                {
                    i++;
                    continue;
                }

                var j = i;
                while (j < text.Length && !char.IsWhiteSpace(text[j]))
                {
                    j++;
                }

                wordStarts.Add((i, j - i));
                i = j;
            }

            foreach (var w in wordStarts)
            {
                if (
                    r.Next(3) == 0
                    && (spans.Count == 0 || spans[^1].Start + spans[^1].Length < w.Start)
                )
                {
                    spans.Add(w);
                }
            }

            var replacements = spans
                .Select(s => new PdfReplacement(
                    s.Start,
                    s.Length,
                    Placeholders[r.Next(Placeholders.Length)]
                ))
                .ToList();
            try
            {
                var result = PdfAnonymizer.Anonymize(pdf, replacements);
                var after = PdfTextReader.Read(result.Pdf).Text;
                var expected = Expected(text, replacements);
                var a = PdfAnonymizer.Normalize(after);
                var e = PdfAnonymizer.Normalize(expected);
                if (a != e)
                {
                    var at = 0;
                    while (at < Math.Min(a.Length, e.Length) && a[at] == e[at])
                    {
                        at++;
                    }

                    string Around(string s) =>
                        s.Substring(
                            Math.Max(0, at - 30),
                            Math.Min(s.Length, at + 40) - Math.Max(0, at - 30)
                        );
                    failures.Add(
                        $"seed {seed}: text differs at {at}: expected …{Around(e)}… actual …{Around(a)}…"
                    );
                }
            }
            catch (PdfAnonymizationException e)
            {
                failures.Add($"seed {seed}: {e.Message}");
            }
        }

        foreach (var f in failures.Take(15))
        {
            output.WriteLine(f);
        }

        Assert.True(
            failures.Count == 0,
            $"{failures.Count} of {Seeds} failed; first: {failures.FirstOrDefault()}"
        );
    }

    private static string Expected(string text, IReadOnlyList<PdfReplacement> replacements)
    {
        var sb = new StringBuilder();
        var pos = 0;
        foreach (var r in replacements)
        {
            sb.Append(text, pos, r.Start - pos).Append(r.Placeholder);
            pos = r.Start + r.Length;
        }

        return sb.Append(text, pos, text.Length - pos).ToString();
    }
}
