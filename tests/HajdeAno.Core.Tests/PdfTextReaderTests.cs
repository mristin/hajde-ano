using HajdeAno.Core.Documents;
using static HajdeAno.Core.Tests.PdfBuilder;

namespace HajdeAno.Core.Tests;

public sealed class PdfTextReaderTests
{
    private static string Read(byte[] pdf) => PdfTextReader.Read(pdf).Text;

    [Fact]
    public void Reads_born_digital_lines_and_maps_every_character()
    {
        var pdf = Document(
            "x",
            "BT /F1 12 Tf 72 700 Td (Sehr geehrte Frau Zora Blumenthal,) Tj 0 -16 Td (wir bestaetigen den Eingang.) Tj ET"
        );

        var text = PdfTextReader.Read(pdf);

        Assert.Equal("Sehr geehrte Frau Zora Blumenthal,\nwir bestaetigen den Eingang.", text.Text);
        Assert.Equal(text.Text.Length, text.Map.Count);
        Assert.All(text.Text.Select((c, i) => (c, i)), x =>
            Assert.Equal(char.IsWhiteSpace(x.c), text.Map[x.i] is null)
        );
        Assert.Empty(text.PagesWithoutText);
    }

    [Fact]
    public void Reconstructs_lines_and_spaces_of_an_ocr_layer_in_shuffled_order()
    {
        // Every word positioned on its own, no spaces, in an arbitrary order, with the
        // jitter of OCR baselines.
        var words = new List<(string, double, double)>
        {
            ("Blumenthal", 150, 700.4),
            ("Betreibung", 72, 680),
            ("Zora", 115, 699.6),
            ("Frau", 72, 700),
            ("Nr.", 140, 680.3),
            ("2024-118734", 162, 679.8),
        };

        Assert.Equal("Frau Zora Blumenthal\nBetreibung Nr. 2024-118734", Read(Scan(words, 12)));
    }

    [Fact]
    public void Reads_two_columns_one_after_the_other()
    {
        var pdf = Document(
            "x",
            "BT /F1 10 Tf 50 700 Td (Links eins) Tj 0 -12 Td (Links zwei) Tj ET "
                + "BT /F1 10 Tf 320 700 Td (Rechts eins) Tj 0 -12 Td (Rechts zwei) Tj ET"
        );

        Assert.Equal("Links eins\nLinks zwei\n\nRechts eins\nRechts zwei", Read(pdf));
    }

    [Fact]
    public void Keeps_label_and_value_of_a_form_on_one_line()
    {
        var pdf = Document(
            "x",
            "BT /F1 10 Tf 50 700 Td (Name:) Tj 60 0 Td (Zora Blumenthal) Tj ET"
        );

        Assert.Equal("Name: Zora Blumenthal", Read(pdf));
    }

    [Fact]
    public void Reads_rotated_text()
    {
        // Text running upwards (rotated by 90°), e.g. a margin note or a rotated scan.
        var pdf = Document("x", "BT /F1 12 Tf 0 1 -1 0 100 300 Tm (Zora Blumenthal) Tj ET");

        Assert.Equal("Zora Blumenthal", Read(pdf));
    }

    [Fact]
    public void Drops_duplicated_glyphs_of_simulated_bold()
    {
        var pdf = Document(
            "x",
            "BT /F1 12 Tf 72 700 Td (Zora) Tj ET BT /F1 12 Tf 72.3 700 Td (Zora) Tj ET"
        );

        Assert.Equal("Zora", Read(pdf));
    }

    [Fact]
    public void Separates_pages_and_reports_scans_without_text()
    {
        var withText = Document("x", "BT /F1 12 Tf 72 700 Td (Seite eins) Tj ET");
        Assert.Equal("Seite eins", Read(withText));

        var scan = Scan([], 12);
        var text = PdfTextReader.Read(scan);
        Assert.Equal("", text.Text);
        Assert.Equal([1], text.PagesWithoutText);
    }

    [Fact]
    public void Rejects_data_that_is_not_a_pdf()
    {
        Assert.Throws<InvalidDataException>(() => PdfTextReader.Read("not a pdf"u8.ToArray()));
    }
}
