using System.Globalization;
using System.Text;
using HajdeAno.Core;
using HajdeAno.Core.Documents;
using HajdeAno.Core.Documents.Pdf;
using HajdeAno.Core.Llm;
using HajdeAno.Ner;

namespace HajdeAno.App;

/// <summary>
/// Headless self-test of a published build: runs the full pipeline with the bundled model on
/// a fixed synthetic sentence, using the bundled native libraries. Used by CI to verify that the self-contained executable works; prints no
/// private data. Also reads, anonymizes and draws a synthetic PDF (PdfPig and PDFium).
/// </summary>
internal static class SelfTest
{
    private const string SyntheticText =
        "Anna Müller wohnt an der Bahnhofstrasse 12, 8001 Zürich. Tel. 079 123 45 67.";

    public static async Task<int> RunAsync()
    {
        try
        {
            using (var ner = NerEntityExtractor.Load())
            {
                var result = await RunPipelineAsync(ner);
                if (!result.Detections.Any(d => d.Category == Category.Person))
                {
                    Console.Error.WriteLine("Self-test FAILED: the bundled model found no person.");
                    return 1;
                }

                Report("bundled model", result);
            }

            return CheckPdf();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Self-test FAILED: {e}");
            return 1;
        }
    }

    /// <summary>
    /// Read, anonymize and draw a synthetic PDF: checks PdfPig, the PDF writer and the
    /// bundled PDFium library (which draws the page previews).
    /// </summary>
    private static int CheckPdf()
    {
        var pdf = SyntheticPdf("Frau Anna Muster wohnt in Zuerich.");
        var text = PdfTextReader.Read(pdf);
        var start = text.Text.IndexOf("Anna Muster", StringComparison.Ordinal);
        var anonymized = PdfAnonymizer.Anonymize(
            pdf,
            [new PdfReplacement(start, "Anna Muster".Length, "[PERSON_1]")]
        );
        if (PdfTextReader.Read(anonymized.Pdf).Text != "Frau [PERSON_1] wohnt in Zuerich.")
        {
            Console.Error.WriteLine("Self-test FAILED: the PDF was not anonymized.");
            return 1;
        }

        using var renderer = PdfPageRenderer.Open(anonymized.Pdf);
        var page = renderer.Render(1, 1);
        var ink = 0;
        for (var i = 0; i < page.Bgra.Length; i += 4)
        {
            if (page.Bgra[i] < 128)
            {
                ink++;
            }
        }

        if (ink == 0)
        {
            Console.Error.WriteLine("Self-test FAILED: PDFium drew an empty page.");
            return 1;
        }

        Console.WriteLine(
            $"Self-test OK (PDF): anonymized, drawn {page.Width}x{page.Height} with PDFium."
        );
        return 0;
    }

    private static byte[] SyntheticPdf(string line)
    {
        var content = $"BT /F1 12 Tf 72 700 Td ({line}) Tj ET";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        ];
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append(
            CultureInfo.InvariantCulture,
            $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n"
        );
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(
            CultureInfo.InvariantCulture,
            $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"
        );
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    private static Task<AnalysisResult> RunPipelineAsync(IEntityExtractor extractor) =>
        new Anonymizer(extractor, new AnonymizationOptions()).AnalyzeAsync(
            SyntheticText,
            new CaseDictionary(),
            null,
            CancellationToken.None
        );

    private static void Report(string model, AnalysisResult result)
    {
        Console.WriteLine(
            $"Self-test OK ({model}): {result.Detections.Count} detection(s), "
                + $"model chunks: {result.FirstPassStats?.Chunks ?? 0}"
        );
        Console.WriteLine(result.AnonymizedText);
    }
}
