using HajdeAno.Core.Llm;

namespace HajdeAno.Core.Tests;

/// <summary>The documents of a case are analyzed together (DESIGN.md, "Collection analysis").</summary>
public sealed class CollectionTests
{
    private static Task<List<AnalysisResult>> Analyze(
        IEntityExtractor extractor,
        CaseDictionary dictionary,
        params string[] texts
    ) =>
        new Anonymizer(extractor, new AnonymizationOptions()).AnalyzeCollectionAsync(
            texts,
            dictionary,
            null,
            CancellationToken.None
        );

    [Fact]
    public async Task The_same_entity_gets_the_same_placeholder_in_every_document()
    {
        var extractor = FakeExtractor.Knowing(
            ("Zora Blumenthal", "PERSON"),
            ("Velowerkstatt Speiche GmbH", "ORGANIZATION")
        );
        var dictionary = new CaseDictionary();

        var results = await Analyze(
            extractor,
            dictionary,
            "Zora Blumenthal schreibt der Velowerkstatt Speiche GmbH.",
            "Die Velowerkstatt Speiche GmbH antwortet Zora Blumenthal."
        );

        Assert.Equal("[PERSON_1] schreibt der [ORG_1].", results[0].AnonymizedText);
        Assert.Equal("Die [ORG_1] antwortet [PERSON_1].", results[1].AnonymizedText);
    }

    [Fact]
    public async Task A_name_found_in_one_document_is_replaced_in_the_others()
    {
        // The model finds the name only in the second document (e.g. because the first
        // one has too little context); it must be replaced in the first one as well.
        var extractor = new FakeExtractor(chunk =>
            chunk.Contains("Klientin", StringComparison.Ordinal)
                ? """[{"text": "Zora Blumenthal", "type": "PERSON"}]"""
                : "[]"
        );
        var dictionary = new CaseDictionary();

        var results = await Analyze(
            extractor,
            dictionary,
            "Notiz: Zora Blumenthal anrufen.",
            "Unsere Klientin Zora Blumenthal bestreitet die Forderung."
        );

        Assert.Equal("Notiz: [PERSON_1] anrufen.", results[0].AnonymizedText);
        Assert.Equal(
            "Unsere Klientin [PERSON_1] bestreitet die Forderung.",
            results[1].AnonymizedText
        );
        var propagated = Assert.Single(results[0].Detections);
        Assert.Equal("Found through another document of the case", propagated.Note);

        // The mapping covers all documents and restores any answer.
        var restored = Restorer.Restore("Antwort an [PERSON_1].", dictionary);
        Assert.Equal("Antwort an Zora Blumenthal.", restored.Text);
    }

    [Fact]
    public async Task Numbering_follows_the_order_of_the_documents()
    {
        var extractor = FakeExtractor.Knowing(
            ("Zora Blumenthal", "PERSON"),
            ("Ivo Kessler", "PERSON")
        );
        var dictionary = new CaseDictionary();

        var results = await Analyze(
            extractor,
            dictionary,
            "Ivo Kessler.",
            "Zora Blumenthal und Ivo Kessler."
        );

        Assert.Equal("[PERSON_1].", results[0].AnonymizedText);
        Assert.Equal("[PERSON_2] und [PERSON_1].", results[1].AnonymizedText);
    }

    [Fact]
    public async Task A_surname_in_one_document_links_to_the_full_name_in_another()
    {
        var extractor = FakeExtractor.Knowing(
            ("Blumenthal", "PERSON"),
            ("Zora Blumenthal", "PERSON")
        );
        var dictionary = new CaseDictionary();

        var results = await Analyze(
            extractor,
            dictionary,
            "Telefonnotiz: Frau Blumenthal ruft an.",
            "Sehr geehrte Frau Zora Blumenthal"
        );

        Assert.Equal("Telefonnotiz: Frau [PERSON_1_LAST] ruft an.", results[0].AnonymizedText);
        Assert.Equal("Sehr geehrte Frau [PERSON_1]", results[1].AnonymizedText);
    }
}
