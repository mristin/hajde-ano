using System.Text.Json;
using HajdeAno.Core.Llm;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace HajdeAno.Ner;

/// <summary>Configuration of the bundled model (<c>ner.json</c>).</summary>
public sealed class NerConfig
{
    /// <summary>BIO labels in the order of the model output: O, B-PERSON, I-PERSON, …</summary>
    public List<string> Labels { get; set; } = [];

    /// <summary>Tokens per window, including the two special tokens.</summary>
    public int MaxLength { get; set; } = 512;

    /// <summary>Tokens shared by consecutive windows.</summary>
    public int Stride { get; set; } = 128;

    /// <summary>Minimum probability of a character to belong to an entity.</summary>
    public float Threshold { get; set; } = 0.15f;
}

/// <summary>
/// Detects private information with the small token-classification model that is bundled
/// with the application (ONNX, run in-process by ONNX Runtime). It answers in the same JSON
/// format as the language model, so the rest of the pipeline is the same.
/// </summary>
public sealed class NerEntityExtractor : IEntityExtractor, IDisposable
{
    private const int BosId = 0;
    private const int EosId = 2;
    private const int UnkId = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly InferenceSession _session;
    private readonly SentencePieceTokenizer _tokenizer;
    private readonly NerConfig _config;
    private readonly string[] _categories;

    private NerEntityExtractor(
        InferenceSession session,
        SentencePieceTokenizer tokenizer,
        NerConfig config
    )
    {
        _session = session;
        _tokenizer = tokenizer;
        _config = config;
        _categories = config
            .Labels.Where(l => l.StartsWith("B-", StringComparison.Ordinal))
            .Select(l => l[2..])
            .ToArray();
        if (config.Labels.Count != 1 + (2 * _categories.Length))
        {
            throw new InvalidDataException(
                "The labels of the model must be O, then B- and I- per category."
            );
        }
    }

    /// <summary>
    /// The folder of the bundled model: <c>ner/</c> next to the executable, or in
    /// <c>Contents/Resources/</c> of the macOS app bundle.
    /// </summary>
    public static string DefaultDirectory
    {
        get
        {
            var nextToExecutable = Path.Combine(AppContext.BaseDirectory, "ner");
            var macOsResources = Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "Resources", "ner")
            );
            return
                !File.Exists(Path.Combine(nextToExecutable, "model.onnx"))
                && File.Exists(Path.Combine(macOsResources, "model.onnx"))
                ? macOsResources
                : nextToExecutable;
        }
    }

    /// <summary>True if the bundled model is present.</summary>
    public static bool IsAvailable(string? directory = null) =>
        File.Exists(Path.Combine(directory ?? DefaultDirectory, "model.onnx"));

    /// <summary>The model works on windows of tokens; long chunks are fine.</summary>
    public int MaxChunkChars => 20_000;

    /// <summary>The threshold used for the detection.</summary>
    public float Threshold => _config.Threshold;

    /// <summary>Load the model from <paramref name="directory"/> (default: the bundled model).</summary>
    /// <param name="directory">Folder with model.onnx, sentencepiece.bpe.model and ner.json.</param>
    /// <param name="threads">CPU threads for inference; 0 means automatic.</param>
    public static NerEntityExtractor Load(string? directory = null, int threads = 0)
    {
        directory ??= DefaultDirectory;
        var modelPath = Path.Combine(directory, "model.onnx");
        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException("The bundled model is missing.", modelPath);
        }

        var config = JsonSerializer.Deserialize<NerConfig>(
            File.ReadAllText(Path.Combine(directory, "ner.json")),
            JsonOptions
        ) ?? throw new InvalidDataException("ner.json is empty.");

        SentencePieceTokenizer tokenizer;
        using (var stream = File.OpenRead(Path.Combine(directory, "sentencepiece.bpe.model")))
        {
            tokenizer = SentencePieceTokenizer.Create(stream, false, false, null);
        }

        // Privacy: ONNX Runtime sends usage telemetry on Windows unless it is turned off.
        OrtEnv.Instance().DisableTelemetryEvents();
        using var options = new SessionOptions
        {
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        if (threads > 0)
        {
            options.IntraOpNumThreads = threads;
        }

        options.InterOpNumThreads = 1;
        var session = new InferenceSession(modelPath, options);
        try
        {
            return new NerEntityExtractor(session, tokenizer, config);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public Task<string> ExtractRawAsync(
        string text,
        IProgress<InferenceProgress>? progress,
        CancellationToken cancellationToken
    )
    {
        var predictions = Predict(text, progress, cancellationToken);
        var spans = NerSpans.Detect(text, predictions, _config.Threshold);
        var entities = spans
            .Select(s => new Dictionary<string, string>
            {
                ["text"] = text[s.Start..s.End],
                ["type"] = s.Kind >= 0 ? _categories[s.Kind] : "OTHER",
            })
            .ToList();
        return Task.FromResult(JsonSerializer.Serialize(entities));
    }

    /// <summary>
    /// Tokenize like the Hugging Face tokenizer of XLM-RoBERTa: split at white space, then
    /// split every word into SentencePiece tokens. Returns the token ids (in the id space of
    /// the model) and the character range of every token in <paramref name="text"/>.
    /// </summary>
    public (List<long> Ids, List<(int Start, int End)> Offsets) Tokenize(string text)
    {
        var ids = new List<long>();
        var offsets = new List<(int, int)>();
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            var word = text[start..i];
            var tokens = _tokenizer.EncodeToTokens(word, out var normalized, false, false);
            // NOTE: Offsets refer to the normalized word, which starts with "▁". Map them
            // back directly when normalization kept the word as it is; otherwise (ligatures,
            // full-width letters, …) let every token cover the whole word.
            var direct =
                normalized is not null
                && normalized.Length == word.Length + 1
                && normalized[1..] == word;
            foreach (var token in tokens)
            {
                // SentencePiece ids are shifted by one in the model; its <unk> is 3.
                ids.Add(token.Id == 0 ? UnkId : token.Id + 1);
                if (direct)
                {
                    var s = Math.Max(token.Offset.Start.Value - 1, 0);
                    var e = Math.Max(token.Offset.End.Value - 1, s + 1);
                    offsets.Add((start + s, start + Math.Min(e, word.Length)));
                }
                else
                {
                    offsets.Add((start, i));
                }
            }
        }

        return (ids, offsets);
    }

    /// <summary>Run the model over overlapping windows and combine the predictions per character.</summary>
    public CharPredictions Predict(
        string text,
        IProgress<InferenceProgress>? progress,
        CancellationToken cancellationToken
    )
    {
        var (ids, offsets) = Tokenize(text);
        var entity = new float[text.Length];
        var kind = Enumerable.Repeat(-1, text.Length).ToArray();
        var begins = new bool[text.Length];

        var content = _config.MaxLength - 2;
        var step = content - _config.Stride;
        var processed = 0;
        for (var first = 0; first == 0 || first < ids.Count; first += step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(content, ids.Count - first);
            RunWindow(ids, offsets, first, count, entity, kind, begins);
            processed = first + count;
            progress?.Report(new InferenceProgress(ids.Count, processed, 0));
            if (first + count >= ids.Count)
            {
                break;
            }
        }

        return new CharPredictions(entity, kind, begins);
    }

    private void RunWindow(
        List<long> ids,
        List<(int Start, int End)> offsets,
        int first,
        int count,
        float[] entity,
        int[] kind,
        bool[] begins
    )
    {
        var length = count + 2;
        var inputIds = new DenseTensor<long>([1, length]);
        var mask = new DenseTensor<long>([1, length]);
        inputIds[0, 0] = BosId;
        for (var k = 0; k < count; k++)
        {
            inputIds[0, k + 1] = ids[first + k];
        }

        inputIds[0, length - 1] = EosId;
        for (var k = 0; k < length; k++)
        {
            mask[0, k] = 1;
        }

        using var results = _session.Run([
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", mask),
        ]);
        var logits = results.First(r => r.Name == "logits").AsTensor<float>();
        var labels = _config.Labels.Count;
        var categories = _categories.Length;
        var probabilities = new float[labels];
        var perCategory = new float[categories];
        for (var k = 0; k < count; k++)
        {
            // Softmax over the labels of this token.
            var max = float.NegativeInfinity;
            for (var l = 0; l < labels; l++)
            {
                max = Math.Max(max, logits[0, k + 1, l]);
            }

            var sum = 0f;
            for (var l = 0; l < labels; l++)
            {
                probabilities[l] = MathF.Exp(logits[0, k + 1, l] - max);
                sum += probabilities[l];
            }

            var pEntity = 0f;
            var pBegin = 0f;
            var pInside = 0f;
            var best = 0;
            for (var c = 0; c < categories; c++)
            {
                var b = probabilities[1 + (2 * c)] / sum;
                var inside = probabilities[2 + (2 * c)] / sum;
                perCategory[c] = b + inside;
                pBegin += b;
                pInside += inside;
                pEntity += perCategory[c];
                if (perCategory[c] > perCategory[best])
                {
                    best = c;
                }
            }

            var (start, end) = offsets[first + k];
            // NOTE: Overlapping windows: keep the more confident prediction.
            var previous = 0f;
            for (var ch = start; ch < end; ch++)
            {
                previous = Math.Max(previous, entity[ch]);
            }

            if (pEntity >= previous)
            {
                for (var ch = start; ch < end; ch++)
                {
                    entity[ch] = pEntity;
                    kind[ch] = best;
                    begins[ch] = false;
                }

                begins[start] = pBegin > pInside;
            }
        }
    }

    public void Dispose() => _session.Dispose();
}
