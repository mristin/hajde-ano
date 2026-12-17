using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using HajdeAno.Core;
using HajdeAno.Core.Documents;
using HajdeAno.Core.Llm;
using HajdeAno.Core.Storage;
using HajdeAno.Ner;

namespace HajdeAno.Cli;

/// <summary>
/// Developer command-line interface: run extraction on synthetic texts, anonymize, restore
/// and evaluate detection quality. Never use it with real private case descriptions in a
/// context where its output could leave your machine.
/// </summary>
internal static class Program
{
    private const string Usage = """
        Usage: hajde-ano-cli <command> [options]

        Commands:
          extract   [--raw] FILE
                    Run the model on FILE and print the validated entities as JSON.
          anonymize [--patterns-only] [--dictionary IN.dict]
                    [--save-dictionary OUT.dict] [--lenient] [--no-second-pass]
                    [--keep-codes] [--output-dir DIR] FILE...
                    Anonymize the files (text or PDF) together, as one case. Without
                    --output-dir, print the anonymized text of every file; with it,
                    write document-N.txt for texts and document-N.pdf (anonymized
                    PDF) for PDFs into DIR. QR codes and barcodes in the PDFs are
                    erased, unless --keep-codes is given.
          pdf-text  FILE.pdf
                    Print the text of a PDF as it is read for detection.
          restore   --dictionary DICT.dict FILE
                    Restore the placeholders in FILE.
          evaluate  [--patterns-only] [--data DIR] [--report OUT.md]
                    [--no-second-pass]
                    Measure recall on the annotated synthetic cases.

        Dictionary files are JSON and map names to placeholders; keep them private.

        Options:
          --ner DIR        Use the model in DIR instead of the bundled one (ner/)
          --patterns-only  Use no model: patterns and dictionary only
          --threads N      CPU threads (default: automatic)
        """;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 1 : 0;
        }

        try
        {
            var options = Options.Parse(args.Skip(1).ToArray());
            return args[0] switch
            {
                "extract" => await ExtractAsync(options),
                "anonymize" => await AnonymizeAsync(options),
                "pdf-text" => PdfText(options),
                "restore" => Restore(options),
                "evaluate" => await EvaluateAsync(options),
                _ => Fail($"Unknown command: {args[0]}\n\n{Usage}"),
            };
        }
        catch (ArgumentException e)
        {
            return Fail(e.Message);
        }
        catch (FileNotFoundException e)
        {
            return Fail($"{e.Message} ({e.FileName})");
        }
        catch (UnauthorizedAccessException e)
        {
            return Fail(e.Message);
        }
        catch (InvalidDataException e)
        {
            return Fail(e.Message);
        }
        catch (PdfAnonymizationException e)
        {
            return Fail(e.Message);
        }
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    private sealed class Options
    {
        public Dictionary<string, string> Values { get; } = [];

        public HashSet<string> Flags { get; } = [];

        public List<string> Positional { get; } = [];

        private static readonly HashSet<string> FlagNames =
        [
            "--raw",
            "--lenient",
            "--no-second-pass",
            "--keep-codes",
            "--patterns-only",
        ];

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (FlagNames.Contains(a))
                {
                    o.Flags.Add(a);
                }
                else if (a.StartsWith("--", StringComparison.Ordinal))
                {
                    if (i + 1 >= args.Length)
                    {
                        throw new ArgumentException($"Missing value for {a}");
                    }

                    o.Values[a] = args[++i];
                }
                else
                {
                    o.Positional.Add(a);
                }
            }

            return o;
        }

        public string? Get(string name) => Values.GetValueOrDefault(name);

        public int GetInt(string name, int fallback) =>
            Values.TryGetValue(name, out var v)
                ? int.Parse(v, CultureInfo.InvariantCulture)
                : fallback;

        public string File(int index = 0) =>
            index < Positional.Count
                ? Positional[index]
                : throw new ArgumentException("Missing input file");
    }

    private static NerEntityExtractor? LoadModel(Options o)
    {
        if (o.Flags.Contains("--patterns-only"))
        {
            return null;
        }

        var started = Stopwatch.StartNew();
        var ner = NerEntityExtractor.Load(o.Get("--ner"), o.GetInt("--threads", 0));
        Console.Error.WriteLine($"Model loaded in {started.Elapsed.TotalSeconds:F1} s");
        return ner;
    }

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static async Task<int> ExtractAsync(Options o)
    {
        var text = await File.ReadAllTextAsync(o.File());
        var extractor = LoadModel(o)
            ?? throw new ArgumentException("extract needs a model (not --patterns-only)");
        using var disposable = extractor as IDisposable;

        if (o.Flags.Contains("--raw"))
        {
            var sw0 = Stopwatch.StartNew();
            var raw = await extractor.ExtractRawAsync(text, null, CancellationToken.None);
            Console.WriteLine(raw);
            Console.Error.WriteLine($"Inference: {sw0.Elapsed.TotalSeconds:F1} s");
            return 0;
        }

        var detector = new LlmDetector(extractor);
        var (detections, stats) = await detector.DetectAsync(
            text,
            DetectionSource.Llm,
            null,
            CancellationToken.None
        );
        var entities = detections
            .GroupBy(d => (d.Text, d.Category))
            .Select(g => new
            {
                text = g.Key.Text,
                type = g.Key.Category.LlmLabel(),
                occurrences = g.Count(),
            })
            .ToList();
        Console.WriteLine(JsonSerializer.Serialize(entities, PrettyJson));
        PrintStats(stats);
        return 0;
    }

    private static void PrintStats(LlmRunStats stats)
    {
        using var process = Process.GetCurrentProcess();
        Console.Error.WriteLine(
            $"Chunks: {stats.Chunks}, invalid JSON: {stats.InvalidJsonChunks}, "
                + $"reported: {stats.ReportedEntities}, hallucinated: {stats.HallucinatedEntities}, "
                + $"inference: {stats.Elapsed.TotalSeconds:F1} s, "
                + $"peak working set: {process.PeakWorkingSet64 / (1024.0 * 1024.0):F0} MiB"
        );
    }

    /// <summary>A file of the case: its text and, for a PDF, its bytes.</summary>
    private sealed record InputDocument(string Path, string Text, byte[]? Pdf);

    private static bool IsPdf(string path, byte[] bytes) =>
        path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
        || bytes.AsSpan().StartsWith("%PDF"u8);

    private static async Task<InputDocument> ReadDocumentAsync(string path)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        if (!IsPdf(path, bytes))
        {
            return new InputDocument(path, await File.ReadAllTextAsync(path), null);
        }

        var text = PdfTextReader.Read(bytes);
        foreach (var page in text.PagesWithoutText)
        {
            Console.Error.WriteLine(
                $"Warning: {path}: page {page} is an image without text (no OCR); it cannot be checked."
            );
        }

        return new InputDocument(path, text.Text, bytes);
    }

    private static int PdfText(Options o)
    {
        var text = PdfTextReader.Read(File.ReadAllBytes(o.File()));
        Console.WriteLine(text.Text);
        Console.Error.WriteLine(
            $"{text.PageCount} page(s), {text.Lines.Count} line(s); pages without text: {(text.PagesWithoutText.Count == 0 ? "none" : string.Join(", ", text.PagesWithoutText))}"
        );
        return 0;
    }

    private static async Task<int> AnonymizeAsync(Options o)
    {
        if (o.Positional.Count == 0)
        {
            throw new ArgumentException("Missing input file");
        }

        var documents = new List<InputDocument>();
        foreach (var path in o.Positional)
        {
            documents.Add(await ReadDocumentAsync(path));
        }

        var extractor = LoadModel(o);
        using var disposable = extractor as IDisposable;
        var dictionary = o.Get("--dictionary") is { } dictPath
            ? ReadDictionary(dictPath)
            : new CaseDictionary();

        var anonymizer = new Anonymizer(
            extractor,
            new AnonymizationOptions
            {
                StrictMode = !o.Flags.Contains("--lenient"),
                SecondPass = !o.Flags.Contains("--no-second-pass"),
            }
        );
        var results = await anonymizer.AnalyzeCollectionAsync(
            documents.Select(d => d.Text).ToList(),
            dictionary,
            null,
            CancellationToken.None
        );

        var outputDir = o.Get("--output-dir");
        if (outputDir is not null)
        {
            Directory.CreateDirectory(outputDir);
        }

        for (var i = 0; i < documents.Count; i++)
        {
            var (document, result) = (documents[i], results[i]);
            foreach (var w in result.Warnings)
            {
                Console.Error.WriteLine($"Warning: {document.Path}: {w}");
            }

            var review = result.Detections.Count(d => d.NeedsReview);
            Console.Error.WriteLine(
                $"{document.Path}: {result.Detections.Count} detection(s), {review} need(s) review."
            );

            if (outputDir is null)
            {
                if (documents.Count > 1)
                {
                    Console.WriteLine($"===== {document.Path} =====");
                }

                Console.WriteLine(result.AnonymizedText);
                continue;
            }

            // Neutral names: the names of the inputs may contain private information.
            var name = Path.Combine(
                outputDir,
                $"document-{i + 1}{(document.Pdf is null ? ".txt" : ".pdf")}"
            );
            if (document.Pdf is null)
            {
                AtomicFile.Write(
                    name,
                    Encoding.UTF8.GetBytes(result.AnonymizedText),
                    ownerOnly: false
                );
            }
            else
            {
                var codes = o.Flags.Contains("--keep-codes") ? [] : PdfCodes.Find(document.Pdf);
                Console.Error.WriteLine(
                    $"{document.Path}: {codes.Count} code(s) erased ({codes.Count(c => c.Text is not null)} readable)."
                );
                var pdf = PdfAnonymizer.Anonymize(document.Pdf, result.Detections, codes);
                AtomicFile.Write(name, pdf.Pdf, ownerOnly: false);
            }

            Console.Error.WriteLine($"{document.Path} -> {name}");
        }

        if (o.Get("--save-dictionary") is { } outPath)
        {
            WriteDictionary(outPath, dictionary);
        }

        return 0;
    }

    private static int Restore(Options o)
    {
        var dictPath = o.Get("--dictionary")
            ?? throw new ArgumentException("--dictionary is required");
        var dictionary = ReadDictionary(dictPath);
        var result = Restorer.Restore(File.ReadAllText(o.File()), dictionary);
        Console.WriteLine(result.Text);
        foreach (var issue in result.Issues)
        {
            Console.Error.WriteLine($"Warning: {issue.Kind} placeholder: {issue.Text}");
        }

        return result.Issues.Count == 0 ? 0 : 2;
    }

    private static CaseDictionary ReadDictionary(string path) =>
        CaseDictionary.FromJson(File.ReadAllText(path));

    private static void WriteDictionary(string path, CaseDictionary dictionary)
    {
        AtomicFile.Write(path, Encoding.UTF8.GetBytes(dictionary.ToJson()), ownerOnly: true);
    }

    private static async Task<int> EvaluateAsync(Options o)
    {
        var dataDir = o.Get("--data") ?? Path.Combine("tests", "data", "cases");
        var cases = SyntheticCase.LoadAll(dataDir);
        if (cases.Count == 0)
        {
            return Fail($"No synthetic cases found in {dataDir}");
        }

        var extractor = LoadModel(o);
        using var disposable = extractor as IDisposable;
        var modelName = extractor is null
            ? "(no model: patterns only)"
            : "built-in model (mMiniLMv2-L12, ONNX)";
        var report = await Evaluation.RunAsync(
            cases,
            extractor,
            new AnonymizationOptions { SecondPass = !o.Flags.Contains("--no-second-pass") },
            modelName
        );

        Console.WriteLine(report);
        if (o.Get("--report") is { } reportPath)
        {
            AtomicFile.Write(reportPath, Encoding.UTF8.GetBytes(report), ownerOnly: false);
        }

        return 0;
    }
}
