namespace HajdeAno.Ner.Tests;

public sealed class NerSpansTests
{
    /// <summary>Predictions where the given ranges are tagged with the given categories.</summary>
    private static CharPredictions Tag(
        string text,
        params (string Word, int Kind, bool Begins)[] tags
    )
    {
        var entity = new float[text.Length];
        var kind = Enumerable.Repeat(-1, text.Length).ToArray();
        var begins = new bool[text.Length];
        var from = 0;
        foreach (var (word, k, b) in tags)
        {
            var start = text.IndexOf(word, from, StringComparison.Ordinal);
            for (var i = start; i < start + word.Length; i++)
            {
                entity[i] = 0.9f;
                kind[i] = k;
            }

            begins[start] = b;
            from = start + word.Length;
        }

        return new CharPredictions(entity, kind, begins);
    }

    private static List<string> Spans(string text, CharPredictions p) =>
        NerSpans.Detect(text, p, 0.15f).Select(s => text[s.Start..s.End]).ToList();

    [Fact]
    public void A_continuation_of_another_category_extends_the_span()
    {
        const string text = "vor dem Arbeitsgericht Zürich klagen";
        var p = Tag(text, ("Arbeitsgericht", 5, true), ("Zürich", 4, false));
        Assert.Equal(["Arbeitsgericht Zürich"], Spans(text, p));
    }

    [Fact]
    public void A_new_beginning_starts_a_new_span()
    {
        const string text = "Anna Muster Velox AG";
        var p = Tag(text, ("Anna Muster", 0, true), ("Velox AG", 2, true));
        Assert.Equal(["Anna Muster", "Velox AG"], Spans(text, p));
    }

    [Fact]
    public void Spans_are_extended_to_whole_words_and_lose_untagged_punctuation()
    {
        const string text = "Herr Gashi, bitte";
        var p = Tag(text, ("Gash", 0, true));
        Assert.Equal(["Gashi"], Spans(text, p));
    }

    [Fact]
    public void Tagged_trailing_punctuation_is_kept()
    {
        const string text = "Lohn CHF 380.– netto";
        var p = Tag(text, ("CHF 380.–", 16, true));
        Assert.Equal(["CHF 380.–"], Spans(text, p));
    }
}
