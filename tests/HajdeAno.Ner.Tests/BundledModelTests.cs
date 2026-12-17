using System.Text.Json;

namespace HajdeAno.Ner.Tests;

/// <summary>Tests with the bundled model (it is copied next to the test assembly).</summary>
public sealed class BundledModelTests : IDisposable
{
    private readonly NerEntityExtractor _extractor = NerEntityExtractor.Load(null, threads: 2);

    public void Dispose() => _extractor.Dispose();

    [Fact]
    public void The_bundled_model_is_present()
    {
        // NOTE: Without Git LFS, the model is a small pointer file.
        Assert.True(NerEntityExtractor.IsAvailable());
        Assert.True(
            new FileInfo(Path.Combine(NerEntityExtractor.DefaultDirectory, "model.onnx")).Length
                > 10_000_000
        );
    }

    [Fact]
    public void Token_offsets_point_into_the_original_text()
    {
        const string text = "  Frau Đukanović\n\nwohnt  in Genève ﬁ";
        var (ids, offsets) = _extractor.Tokenize(text);
        Assert.Equal(ids.Count, offsets.Count);
        Assert.All(offsets, o =>
            Assert.True(o.Start >= 0 && o.End <= text.Length && o.Start < o.End)
        );
        Assert.All(offsets, o => Assert.False(char.IsWhiteSpace(text[o.Start])));
        Assert.Contains(offsets, o => text[o.Start..o.End].StartsWith('Đ'));
    }

    [Fact]
    public async Task Finds_people_organizations_and_places()
    {
        const string text =
            "Beratungsnotiz: Frau Valbona Krasniqi arbeitet seit 2021 als Reinigerin bei der "
            + "Glanzwerk Reinigungen GmbH in Winterthur. Der Lohn für Oktober fehlt.";
        var json = await _extractor.ExtractRawAsync(text, null, CancellationToken.None);
        var entities = JsonSerializer.Deserialize<List<Dictionary<string, string>>>(json)!;
        Assert.Contains(entities, e => e["text"] == "Valbona Krasniqi" && e["type"] == "PERSON");
        Assert.Contains(entities, e => e["text"].Contains("Glanzwerk", StringComparison.Ordinal));
        Assert.Contains(entities, e => e["text"] == "Winterthur");
    }

    [Fact]
    public async Task Long_texts_are_processed_in_windows()
    {
        var text =
            string.Concat(Enumerable.Repeat("Der Mitarbeiter hat am Montag gearbeitet. ", 200))
            + "Frau Valbona Krasniqi wartet auf den Lohn.";
        var json = await _extractor.ExtractRawAsync(text, null, CancellationToken.None);
        Assert.Contains("Krasniqi", json, StringComparison.Ordinal);
    }
}
