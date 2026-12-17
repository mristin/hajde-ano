using HajdeAno.Core;
using HajdeAno.Core.Llm;
using HajdeAno.Ner;

namespace HajdeAno.App;

/// <summary>
/// Headless self-test of a published build: runs the full pipeline with the bundled model on
/// a fixed synthetic sentence, using the bundled native libraries. Used by CI to verify that the self-contained executable works; prints no
/// private data.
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

            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Self-test FAILED: {e}");
            return 1;
        }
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
