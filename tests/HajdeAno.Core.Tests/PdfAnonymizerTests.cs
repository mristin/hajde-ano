using HajdeAno.Core.Documents;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using static HajdeAno.Core.Tests.PdfBuilder;

namespace HajdeAno.Core.Tests;

/// <summary>
/// The anonymized PDF must really not contain the original text any more (not just cover
/// it) and must really contain the placeholders as text. Every test checks both, on the
/// raw bytes of the file as well as on the text a PDF reader extracts.
/// </summary>
public sealed class PdfAnonymizerTests
{
    private const string Secret = "Zora Blumenthal";

    /// <summary>Replace every occurrence of each value in the text of the PDF.</summary>
    private static (byte[] Output, PdfText Before) Anonymize(
        byte[] pdf,
        params (string Value, string Placeholder)[] replacements
    )
    {
        var text = PdfTextReader.Read(pdf);
        var list = new List<PdfReplacement>();
        foreach (var (value, placeholder) in replacements)
        {
            var found = false;
            for (
                var i = text.Text.IndexOf(value, StringComparison.Ordinal);
                i >= 0;
                i = text.Text.IndexOf(value, i + value.Length, StringComparison.Ordinal)
            )
            {
                list.Add(new PdfReplacement(i, value.Length, placeholder));
                found = true;
            }

            Assert.True(found, $"\"{value}\" is not in the text of the test PDF");
        }

        return (PdfAnonymizer.Anonymize(pdf, list).Pdf, text);
    }

    /// <summary>The original value is gone: from the extracted text and from the file.</summary>
    private static void AssertGone(byte[] output, params string[] values)
    {
        using var document = PdfDocument.Open(output);
        var letters = string.Concat(
            document.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)
        );
        var text = PdfTextReader.Read(output).Text;
        foreach (var value in values)
        {
            Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(
                value.Replace(" ", "", StringComparison.Ordinal),
                letters,
                StringComparison.OrdinalIgnoreCase
            );
            foreach (var raw in RawContents(output))
            {
                Assert.DoesNotContain(value, raw, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>The placeholder is there as real text (glyphs), found by a reader.</summary>
    private static void AssertPlaceholder(byte[] output, string placeholder, int count = 1)
    {
        var text = PdfTextReader.Read(output).Text;
        var found = 0;
        for (
            var i = text.IndexOf(placeholder, StringComparison.Ordinal);
            i >= 0;
            i = text.IndexOf(placeholder, i + 1, StringComparison.Ordinal)
        )
        {
            found++;
        }

        Assert.Equal(count, found);
    }

    private static List<Letter> Letters(byte[] pdf, int page = 1)
    {
        using var document = PdfDocument.Open(pdf);
        return document.GetPage(page).Letters.ToList();
    }

    [Fact]
    public void Removes_the_name_and_writes_the_placeholder_instead()
    {
        var pdf = Document(
            Secret,
            "BT /F1 12 Tf 72 700 Td (Sehr geehrte Frau Zora Blumenthal, wir danken Ihnen.) Tj ET"
        );

        var (output, _) = Anonymize(pdf, (Secret, "[PERSON_1]"));

        AssertGone(output, Secret, "Zora", "Blumenthal");
        AssertPlaceholder(output, "[PERSON_1]");
        Assert.Equal(
            "Sehr geehrte Frau [PERSON_1], wir danken Ihnen.",
            PdfTextReader.Read(output).Text
        );
    }

    [Fact]
    public void Writes_the_placeholder_where_the_name_was_not_over_it()
    {
        var pdf = Document(Secret, "BT /F1 12 Tf 72 700 Td (Frau Zora Blumenthal) Tj ET");
        var before = Letters(pdf);
        var nameStart = before.First(l => l.Value == "Z").StartBaseLine;

        var (output, _) = Anonymize(pdf, (Secret, "[PERSON_1]"));
        var after = Letters(output);

        // The placeholder starts where the name started, on the same baseline...
        var bracket = after.First(l => l.Value == "[");
        Assert.Equal(nameStart.X, bracket.StartBaseLine.X, 2);
        Assert.Equal(nameStart.Y, bracket.StartBaseLine.Y, 2);

        // ...and there is nothing else under it: every glyph in the area of the name is a
        // glyph of the placeholder.
        var nameEnd = before.Last(l => l.Value == "l").EndBaseLine.X;
        var underneath = after
            .Where(l =>
                l.StartBaseLine.X >= nameStart.X - 0.1
                && l.StartBaseLine.X < nameEnd
                && Math.Abs(l.StartBaseLine.Y - nameStart.Y) < 1
            )
            .Select(l => l.Value);
        Assert.Equal("[PERSON_1]", string.Concat(underneath));
        Assert.All(
            after.Where(l =>
                "[PERSON_1]".Contains(l.Value, StringComparison.Ordinal)
                && l.StartBaseLine.X >= nameStart.X - 0.1
            ),
            l => Assert.Equal(TextRenderingMode.Fill, l.RenderingMode)
        );
    }

    [Fact]
    public void Keeps_the_other_text_exactly_where_it_was()
    {
        // Kerning, character and word spacing, horizontal scaling, a text matrix and a
        // transformation: the glyphs after the removed name must not move.
        var pdf = Document(
            Secret,
            "q 1.2 0 0 1.2 10 20 cm BT /F1 11 Tf 0.5 Tc 1.5 Tw 90 Tz 1 0 0 1 50 600 Tm "
                + "[(Frau ) -120 (Zora) 80 ( Blumenthal) -40 (, Betreibung Nr. 2024-118734) 30 ( vom Amt.)] TJ ET Q"
        );
        var before = Letters(pdf);

        var (output, _) = Anonymize(pdf, (Secret, "[PERSON_1]"));
        var after = Letters(output);

        AssertGone(output, Secret, "Zora", "Blumenthal");
        AssertPlaceholder(output, "[PERSON_1]");

        // All glyphs that were not removed are still there, at the same position.
        var nameStart = before.First(x => x.Value == "Z").StartBaseLine.X;
        var nameEnd = before.First(x => x.Value == ",").StartBaseLine.X;
        var kept = before
            .Where(l => l.StartBaseLine.X < nameStart - 0.01 || l.StartBaseLine.X > nameEnd - 0.01)
            .ToList();
        foreach (var l in kept.Where(l => !string.IsNullOrWhiteSpace(l.Value)))
        {
            Assert.Contains(after, a =>
                a.Value == l.Value
                && Math.Abs(a.StartBaseLine.X - l.StartBaseLine.X) < 0.01
                && Math.Abs(a.StartBaseLine.Y - l.StartBaseLine.Y) < 0.01
            );
        }

        Assert.True(kept.Count > 30);
    }

    [Fact]
    public void Removes_names_in_forms_only_where_they_are_replaced()
    {
        // A form XObject (e.g. a letterhead) drawn on two pages; the name is replaced on
        // the first page only (e.g. kept in clear on the second): the second keeps it.
        var b = new PdfBuilder();
        var catalog = b.Reserve();
        var pagesObj = b.Reserve();
        var font = b.Helvetica();
        var form = b.Stream(
            $"/Type /XObject /Subtype /Form /BBox [0 0 595 842] /Resources << /Font << /F1 {font} 0 R >> >>",
            "BT /F1 10 Tf 72 800 Td (Kanzlei Zora Blumenthal) Tj ET",
            flate: true
        );
        var c1 = b.Stream("", "/Fm1 Do BT /F1 12 Tf 72 700 Td (Seite eins) Tj ET");
        var c2 = b.Stream("", "/Fm1 Do BT /F1 12 Tf 72 700 Td (Seite zwei) Tj ET");
        var res = $"<< /Font << /F1 {font} 0 R >> /XObject << /Fm1 {form} 0 R >> >>";
        var p1 = b.Object(
            $"<< /Type /Page /Parent {pagesObj} 0 R /MediaBox [0 0 595 842] /Resources {res} /Contents {c1} 0 R >>"
        );
        var p2 = b.Object(
            $"<< /Type /Page /Parent {pagesObj} 0 R /MediaBox [0 0 595 842] /Resources {res} /Contents {c2} 0 R >>"
        );
        b.Set(pagesObj, $"<< /Type /Pages /Kids [{p1} 0 R {p2} 0 R] /Count 2 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pagesObj} 0 R >>");
        var pdf = b.Build(catalog);

        var text = PdfTextReader.Read(pdf);
        var first = text.Text.IndexOf(Secret, StringComparison.Ordinal);
        Assert.True(first >= 0);
        Assert.True(text.Text.IndexOf(Secret, first + 1, StringComparison.Ordinal) > first);

        var output = PdfAnonymizer
            .Anonymize(pdf, [new PdfReplacement(first, Secret.Length, "[PERSON_1]")])
            .Pdf;
        var after = PdfTextReader.Read(output).Text;

        Assert.Equal(
            "Kanzlei [PERSON_1]\n\nSeite eins\n\nKanzlei Zora Blumenthal\n\nSeite zwei",
            after
        );
    }

    [Fact]
    public void Removes_metadata_annotations_outlines_and_attachments()
    {
        var pdf = Document(Secret, "BT /F1 12 Tf 72 700 Td (Frau Zora Blumenthal) Tj ET");

        var (output, _) = Anonymize(pdf, (Secret, "[PERSON_1]"));

        AssertGone(output, Secret);
        var raw = Latin1.GetString(output);
        foreach (
            var key in new[]
            {
                "/Info",
                "/Annots",
                "/Outlines",
                "/Metadata",
                "/EmbeddedFiles",
                "/Names",
                "/Title",
                "/Author",
            }
        )
        {
            Assert.DoesNotContain(key, raw, StringComparison.Ordinal);
        }

        using var document = PdfDocument.Open(output);
        Assert.Empty(document.GetPage(1).GetAnnotations());
        Assert.False(document.TryGetBookmarks(out _));
    }

    [Fact]
    public void Drops_earlier_revisions_of_the_file()
    {
        // An incremental update: the first revision contains the name, the second one
        // replaced the page. The old object must not survive in the output.
        var old = Document(Secret, "BT /F1 12 Tf 72 700 Td (Frau Zora Blumenthal) Tj ET");
        var fresh = Document("anonym", "BT /F1 12 Tf 72 700 Td (Frau Muster) Tj ET");
        // Simulate: the old content as an unreferenced leftover object after %%EOF.
        var pdf = fresh
            .Concat(Latin1.GetBytes("\n99 0 obj\n(Frau Zora Blumenthal)\nendobj\n"))
            .ToArray();

        var (output, _) = Anonymize(pdf, ("Muster", "[PERSON_1]"));

        AssertGone(output, Secret, "Muster", "anonym");
        AssertPlaceholder(output, "[PERSON_1]");
        Assert.NotEmpty(old);
    }

    [Fact]
    public void Replaces_several_names_over_several_lines()
    {
        var pdf = Document(
            Secret,
            "BT /F1 12 Tf 72 700 Td (Zora Blumenthal wohnt an der) Tj 0 -15 Td (Seestrasse 12 in Zuerich bei Ivo) Tj 0 -15 Td (Blumenthal.) Tj ET"
        );

        var (output, _) = Anonymize(
            pdf,
            (Secret, "[PERSON_1]"),
            ("Seestrasse 12", "[ADDRESS_1]"),
            ("Ivo\nBlumenthal", "[PERSON_2]")
        );

        AssertGone(output, Secret, "Seestrasse", "Ivo", "Blumenthal");
        AssertPlaceholder(output, "[PERSON_1]");
        AssertPlaceholder(output, "[ADDRESS_1]");
        AssertPlaceholder(output, "[PERSON_2]");
        Assert.Contains(
            "in Zuerich bei [PERSON_2]",
            PdfTextReader.Read(output).Text,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void Keeps_a_value_that_was_kept_in_clear_elsewhere()
    {
        // The user replaced the first "Blumenthal" but kept the second one: that is not a
        // leak and must not fail the verification.
        var pdf = Document(Secret, "BT /F1 12 Tf 72 700 Td (Blumenthal und Blumenthal) Tj ET");
        var text = PdfTextReader.Read(pdf);

        var output = PdfAnonymizer
            .Anonymize(pdf, [new PdfReplacement(0, "Blumenthal".Length, "[PERSON_1_LAST]")])
            .Pdf;

        Assert.Equal("[PERSON_1_LAST] und Blumenthal", PdfTextReader.Read(output).Text);
        Assert.Equal("Blumenthal und Blumenthal", text.Text);
    }

    public static TheoryData<string, string> ScanKinds =>
        new()
        {
            { "flate", "" },
            { "jpeg", "" },
            { "bitonal", "" },
            // Scans are often turned with /Rotate, and cropped: positions read from the
            // letters are as displayed, the images are placed in user space.
            { "flate", "/Rotate 90" },
            { "flate", "/Rotate 180" },
            { "flate", "/Rotate 270" },
            { "flate", "/CropBox [30 600 500 800]" },
            { "bitonal", "/Rotate 90 /CropBox [30 600 500 800]" },
            { "jpeg", "/Rotate 270 /CropBox [30 600 500 800]" },
        };

    [Theory]
    [MemberData(nameof(ScanKinds))]
    public void Erases_the_name_in_the_scanned_image_and_the_ocr_layer(
        string kind,
        string pageExtra
    )
    {
        const double Size = 14;
        var words = new List<(string, double, double)>
        {
            ("Blumenthal", 145, 700),
            ("Frau", 72, 700),
            ("Zora", 108, 700),
            ("Betreibung", 72, 650),
            ("2024-118734", 160, 650),
        };
        var pdf = Scan(words, Size, kind, pageExtra);
        Assert.Equal(
            "Frau Zora Blumenthal\n\nBetreibung 2024-118734",
            PdfTextReader.Read(pdf).Text
        );

        var (output, _) = Anonymize(pdf, (Secret, "[PERSON_1]"), ("2024-118734", "[CASE_ID_1]"));

        // The OCR layer no longer has the words, the placeholders are real text.
        AssertGone(output, Secret, "Zora", "Blumenthal", "2024-118734");
        AssertPlaceholder(output, "[PERSON_1]");
        AssertPlaceholder(output, "[CASE_ID_1]");
        Assert.Equal("Frau [PERSON_1]\n\nBetreibung [CASE_ID_1]", PdfTextReader.Read(output).Text);

        // The placeholder starts where the name started, as the page is displayed.
        var zora = Assert.Single(Letters(pdf), l => l.Value == "Z");
        var bracket = Letters(output).First(l => l.Value == "[");
        Assert.InRange(bracket.StartBaseLine.X - zora.StartBaseLine.X, -1, 1);
        Assert.InRange(bracket.StartBaseLine.Y - zora.StartBaseLine.Y, -1, 1);

        // The placeholders are visible (the pixels underneath are gone).
        Assert.All(Letters(output).Where(l => l.Value == "["), l =>
            Assert.Equal(TextRenderingMode.Fill, l.RenderingMode)
        );

        // The ink of the removed words is gone from the pixels; the other words are not.
        var (pixels, w, h) = Image(output);
        foreach (var (word, x, y) in words)
        {
            var (x0, y0, x1, y1) = WordPixels(word, x, y, Size, w, h, 595, 842);
            var dark = 0;
            var total = 0;
            for (var row = y0; row < y1; row++)
            {
                for (var col = x0; col < x1; col++)
                {
                    total++;
                    if (pixels[(row * w) + col] < 128)
                    {
                        dark++;
                    }
                }
            }

            if (word is "Zora" or "Blumenthal" or "2024-118734")
            {
                Assert.Equal(0, dark);
            }
            else
            {
                Assert.True(dark > total * 0.9, $"{word} must stay ({dark} of {total} dark)");
            }
        }
    }

    /// <summary>All image streams stored in a PDF (drawn or not), as their raw data.</summary>
    private static List<byte[]> StoredImages(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        var scanner = document.Structure.TokenScanner;
        var images = new List<byte[]>();
        foreach (var reference in document.Structure.CrossReferenceTable.ObjectOffsets.Keys)
        {
            if (
                scanner.Get(reference)?.Data is UglyToad.PdfPig.Tokens.StreamToken stream
                && stream.StreamDictionary.Data.GetValueOrDefault("Subtype")
                    is UglyToad.PdfPig.Tokens.NameToken { Data: "Image" }
            )
            {
                images.Add(stream.Data.ToArray());
            }
        }

        return images;
    }

    [Theory]
    [MemberData(nameof(ScanKinds))]
    public void The_original_scan_is_not_stored_in_the_file(string kind, string pageExtra)
    {
        // Regression: the erased copy was drawn, but the original stayed in the resources
        // of the page, so tools that extract all images found it.
        var pdf = Scan([("Frau", 72, 700), ("Zora", 108, 700)], 14, kind, pageExtra);
        var original = Assert.Single(StoredImages(pdf));

        var (output, _) = Anonymize(pdf, ("Zora", "[PERSON_1]"));

        var stored = Assert.Single(StoredImages(output));
        Assert.NotEqual(original, stored);
    }

    /// <summary>Decode the (single) image of the first page as 8-bit gray, row 0 on top.</summary>
    private static (byte[] Pixels, int Width, int Height) Image(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        var image = Assert.Single(document.GetPage(1).GetImages());
        var w = image.WidthInSamples;
        var h = image.HeightInSamples;
        if (image.TryGetBytesAsMemory(out var samples))
        {
            var data = samples.ToArray();
            if (image.BitsPerComponent == 8)
            {
                return (data[..(w * h)], w, h);
            }

            // 1 bit per pixel, rows padded to whole bytes.
            var rowBytes = (w + 7) / 8;
            var pixels = new byte[w * h];
            for (var row = 0; row < h; row++)
            {
                for (var col = 0; col < w; col++)
                {
                    var bit = (data[(row * rowBytes) + (col / 8)] >> (7 - (col % 8))) & 1;
                    pixels[(row * w) + col] = (byte)(bit * 255);
                }
            }

            return (pixels, w, h);
        }

        // JPEG: decode the raw bytes.
        using var jpeg = SKBitmap.Decode(
            image.RawBytes.ToArray(),
            new SKImageInfo(w, h, SKColorType.Gray8, SKAlphaType.Opaque)
        );
        return (jpeg.Bytes, w, h);
    }

    [Fact]
    public void Refuses_a_scan_without_ocr()
    {
        var pdf = Scan([], 12);

        var e = Assert.Throws<PdfAnonymizationException>(() =>
            PdfAnonymizer.Anonymize(pdf, Array.Empty<PdfReplacement>())
        );
        Assert.Contains("OCR", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Copies_a_pdf_without_replacements_without_its_metadata()
    {
        var pdf = Document(Secret, "BT /F1 12 Tf 72 700 Td (Ein Text ohne Namen.) Tj ET");

        var output = PdfAnonymizer.Anonymize(pdf, Array.Empty<PdfReplacement>()).Pdf;

        Assert.Equal("Ein Text ohne Namen.", PdfTextReader.Read(output).Text);
        AssertGone(output, Secret);
    }

    [Fact]
    public void Keeps_the_page_geometry()
    {
        var pdf = Document(
            Secret,
            (
                "BT /F1 12 Tf 72 300 Td (Frau Zora Blumenthal) Tj ET",
                "/Rotate 90 /CropBox [10 10 500 800]"
            )
        );

        var (output, _) = Anonymize(pdf, (Secret, "[PERSON_1]"));

        using var document = PdfDocument.Open(output);
        var page = document.GetPage(1);
        Assert.Equal(90, page.Rotation.Value);
        Assert.Equal(new PdfRectangle(10, 10, 500, 800), page.CropBox.Bounds);
        Assert.Equal(new PdfRectangle(0, 0, 595, 842), page.MediaBox.Bounds);
        AssertPlaceholder(output, "[PERSON_1]");
        AssertGone(output, Secret);
    }

    /// <summary>
    /// A page with a composite (Type0, two bytes per glyph, Identity-H) font, as written by
    /// most word processors for embedded TrueType fonts.
    /// </summary>
    private static byte[] TwoByteDocument(string text)
    {
        var b = new PdfBuilder();
        var catalog = b.Reserve();
        var pagesObj = b.Reserve();
        // Glyph id = Unicode code point, so that the ToUnicode map is the identity.
        var cmap = new System.Text.StringBuilder();
        cmap.Append(
            "/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /T def /CMapType 2 def 1 begincodespacerange <0000> <FFFF> endcodespacerange "
        );
        var chars = text.Distinct().ToList();
        cmap.Append(Inv($"{chars.Count} beginbfchar "));
        foreach (var c in chars)
        {
            cmap.Append(Inv($"<{(int)c:X4}> <{(int)c:X4}> "));
        }

        cmap.Append("endbfchar endcmap CMapName currentdict /CMap defineresource pop end end");
        var toUnicode = b.Stream("", cmap.ToString());
        var descriptor = b.Object(
            "<< /Type /FontDescriptor /FontName /Sans /Flags 32 /FontBBox [0 -200 1000 900] /ItalicAngle 0 /Ascent 900 /Descent -200 /CapHeight 700 /StemV 80 >>"
        );
        var cid = b.Object(
            $"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Sans /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor {descriptor} 0 R /DW 600 /CIDToGIDMap /Identity >>"
        );
        var font = b.Object(
            $"<< /Type /Font /Subtype /Type0 /BaseFont /Sans /Encoding /Identity-H /DescendantFonts [{cid} 0 R] /ToUnicode {toUnicode} 0 R >>"
        );
        var hex = string.Concat(text.Select(c => Inv($"{(int)c:X4}")));
        var contents = b.Stream("", $"BT /F2 12 Tf 72 700 Td <{hex}> Tj ET", flate: true);
        var page = b.Object(
            $"<< /Type /Page /Parent {pagesObj} 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F2 {font} 0 R >> >> /Contents {contents} 0 R >>"
        );
        b.Set(pagesObj, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pagesObj} 0 R >>");
        return b.Build(catalog);
    }

    [Fact]
    public void Removes_text_of_a_two_byte_font()
    {
        var pdf = TwoByteDocument("Frau Zora Blumenthal, Bern");
        Assert.Equal("Frau Zora Blumenthal, Bern", PdfTextReader.Read(pdf).Text);
        var before = Letters(pdf);

        var (output, _) = Anonymize(pdf, (Secret, "[PERSON_1]"));

        AssertGone(output, Secret, "Zora", "Blumenthal");
        AssertPlaceholder(output, "[PERSON_1]");
        var after = Letters(output);
        foreach (
            var l in before.Where(l =>
                l.Value is "," or "B" && l.StartBaseLine.X > 150 || l.Value == "F"
            )
        )
        {
            Assert.Contains(after, a =>
                a.Value == l.Value && Math.Abs(a.StartBaseLine.X - l.StartBaseLine.X) < 0.01
            );
        }
    }

    [Fact]
    public void Removes_the_replacement_text_of_tagged_content()
    {
        // Tagged PDFs may repeat the text in /ActualText (or /Alt) of marked content.
        var pdf = Document(
            Secret,
            "/Span << /ActualText (Zora Blumenthal) >> BDC BT /F1 12 Tf 72 700 Td (Frau Zora Blumenthal) Tj ET EMC"
        );

        var (output, _) = Anonymize(pdf, (Secret, "[PERSON_1]"));

        AssertGone(output, Secret, "Zora", "Blumenthal");
        AssertPlaceholder(output, "[PERSON_1]");
    }

    [Fact]
    public void Refuses_an_inline_image_under_a_removed_name()
    {
        var pdf = Document(
            Secret,
            "q 200 0 0 20 60 695 cm BI /W 2 /H 1 /CS /G /BPC 8 ID \u0000\u00ff EI Q BT /F1 12 Tf 72 700 Td (Frau Zora Blumenthal) Tj ET"
        );

        var e = Assert.Throws<PdfAnonymizationException>(() =>
            Anonymize(pdf, (Secret, "[PERSON_1]"))
        );
        Assert.Contains("inline image", e.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A page with visible text over a gray image which has the name in its pixels too
    /// (e.g. a letterhead or a printed-and-scanned form under a born-digital text layer).
    /// </summary>
    private static byte[] TextOverImage(string patternObjects, string fill)
    {
        const int W = 300;
        const int H = 100;
        var gray = new byte[W * H];
        var b = new PdfBuilder();
        var catalog = b.Reserve();
        var pagesObj = b.Reserve();
        var font = b.Helvetica();
        var image = b.Stream(
            $"/Type /XObject /Subtype /Image /Width {W} /Height {H} /ColorSpace /DeviceGray /BitsPerComponent 8",
            gray,
            flate: true
        );
        var patterns =
            patternObjects.Length == 0
                ? ""
                : $"/Pattern << /P1 {b.Stream(patternObjects.Replace("IMAGE", $"{image} 0 R", StringComparison.Ordinal), "q 10 0 0 10 0 0 cm /Im1 Do Q 0 0 5 5 re f")} 0 R >>";
        var contents = b.Stream(
            "",
            fill
                + "q 300 0 0 100 50 650 cm /Im1 Do Q BT /F1 12 Tf 72 700 Td (Frau Zora Blumenthal) Tj ET",
            flate: true
        );
        var page = b.Object(
            $"<< /Type /Page /Parent {pagesObj} 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {font} 0 R >> /XObject << /Im1 {image} 0 R >> {patterns} >> /Contents {contents} 0 R >>"
        );
        b.Set(pagesObj, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pagesObj} 0 R >>");
        return b.Build(catalog);
    }

    [Fact]
    public void Erases_the_pixels_under_visible_text()
    {
        var pdf = TextOverImage("", "");

        var (output, _) = Anonymize(pdf, (Secret, "[PERSON_1]"));

        AssertGone(output, Secret);
        AssertPlaceholder(output, "[PERSON_1]");

        // The image covers x 50..350 and y 650..750 at one pixel per point (row 0 on top);
        // the text is on the baseline y = 700, "Zora Blumenthal" from x ≈ 101 to 190.
        var (pixels, w, _) = Image(output);
        int Pixel(double x, double y) => pixels[((int)(750 - y) * w) + (int)(x - 50)];
        foreach (var x in new[] { 105.0, 140, 185 })
        {
            foreach (var y in new[] { 698.0, 703, 708 })
            {
                Assert.Equal(255, Pixel(x, y));
            }
        }

        // Kept text, and the image away from the name, are left as they were.
        Assert.Equal(0, Pixel(80, 703));
        Assert.Equal(0, Pixel(140, 740));
        Assert.Equal(0, Pixel(140, 660));
        Assert.Equal(0, Pixel(300, 703));
    }

    [Fact]
    public void Refuses_a_fill_pattern_with_an_image_on_a_page_with_removed_text()
    {
        // A tiling pattern is copied as it is; if it holds an image, the removed name
        // could stay visible in it.
        var pdf = TextOverImage(
            "/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 10 10] /XStep 10 /YStep 10 /Resources << /XObject << /Im1 IMAGE >> >>",
            "/Pattern cs /P1 scn 0 0 595 842 re f "
        );

        var e = Assert.Throws<PdfAnonymizationException>(() =>
            Anonymize(pdf, (Secret, "[PERSON_1]"))
        );
        Assert.Contains("fill pattern", e.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The letters of each placeholder do not overlap any other letter of the page: an
    /// overlap would garble the extracted text for every reader (and for ChatGPT).
    /// </summary>
    private static void AssertNoOverlap(byte[] output)
    {
        foreach (var line in Letters(output).GroupBy(l => Math.Round(l.StartBaseLine.Y)))
        {
            // Spaces are invisible and ignored by readers: a placeholder may cover them.
            var letters = line.Where(l => !string.IsNullOrWhiteSpace(l.Value))
                .OrderBy(l => l.StartBaseLine.X)
                .ToList();
            for (var i = 1; i < letters.Count; i++)
            {
                Assert.True(
                    letters[i].StartBaseLine.X >= letters[i - 1].EndBaseLine.X - 0.01,
                    $"Letters overlap at x = {letters[i].StartBaseLine.X:0.##} on the line at y = {line.Key}: \"{letters[i - 1].Value}\" ({letters[i - 1].StartBaseLine.X:0.##}-{letters[i - 1].EndBaseLine.X:0.##}, {letters[i - 1].PointSize:0.#} pt) and \"{letters[i].Value}\" ({letters[i].EndBaseLine.X:0.##}, {letters[i].PointSize:0.#} pt)"
                );
            }
        }
    }

    public static TheoryData<string, string[], string[], string> ShortValues =>
        new()
        {
            {
                "Liebe Mia, wie geht es?",
                ["Mia"],
                ["[PERSON_2_FIRST]"],
                "Liebe [PERSON_2_FIRST], wie geht es?"
            },
            { "CHF 5 bezahlt", ["5"], ["[AMOUNT_12]"], "CHF [AMOUNT_12] bezahlt" },
            {
                "Am 1.2. in Olten",
                ["1.2.", "Olten"],
                ["[DATE_1]", "[CITY_1]"],
                "Am [DATE_1] in [CITY_1]"
            },
            // Adjacent values: the first placeholder must stop before the second one.
            {
                "Frau Zora Blumenthal kommt",
                ["Zora", "Blumenthal"],
                ["[PERSON_1_FIRST]", "[PERSON_1_LAST]"],
                "Frau [PERSON_1_FIRST] [PERSON_1_LAST] kommt"
            },
            // Many short values on one line.
            {
                "A B C D E",
                ["A", "B", "C", "D"],
                ["[ORG_1_ABBR]", "[ORG_2_ABBR]", "[ORG_3_ABBR]", "[ORG_4_ABBR]"],
                "[ORG_1_ABBR] [ORG_2_ABBR] [ORG_3_ABBR] [ORG_4_ABBR] E"
            },
        };

    [Theory]
    [MemberData(nameof(ShortValues))]
    public void A_long_placeholder_for_a_short_value_does_not_overlap_the_next_word(
        string line,
        string[] values,
        string[] placeholders,
        string expected
    )
    {
        var pdf = Document(Secret, $"BT /F1 12 Tf 72 700 Td ({line}) Tj ET");

        var (output, _) = Anonymize(pdf, values.Zip(placeholders).ToArray());

        Assert.Equal(expected, PdfTextReader.Read(output).Text);
        AssertNoOverlap(output);
    }

    [Fact]
    public void A_long_placeholder_uses_the_room_after_the_value_at_full_size()
    {
        // At the end of a line there is room: the placeholder keeps the size of the text.
        var pdf = Document(Secret, "BT /F1 12 Tf 72 700 Td (Liebe Mia) Tj ET");

        var (output, _) = Anonymize(pdf, ("Mia", "[PERSON_2_FIRST]"));

        var bracket = Letters(output).First(l => l.Value == "[");
        Assert.Equal(12, bracket.PointSize, 0.01);
        Assert.Equal("Liebe [PERSON_2_FIRST]", PdfTextReader.Read(output).Text);
    }

    // Regression tests for an OCR'd scan (synthetic re-creations of what it showed).

    [Fact]
    public void Adjacent_values_on_a_slightly_rotated_scan_line_do_not_mix()
    {
        // Word by word, as OCR places them: the angles differ slightly (0.004 and 0.006
        // rad), so they must still count as one line, and the long placeholder of the
        // postal code must stop before the next one.
        var pdf = Document(
            Secret,
            "BT /F1 9 Tf 0.99998 0.006 -0.006 0.99998 72 700 Tm (8000) Tj ET\n"
                + "BT /F1 9 Tf 0.99999 0.004 -0.004 0.99999 96 700.15 Tm (Zuerich) Tj ET\n"
                + "BT /F1 9 Tf 1 0 0 1 72 680 Tm (Weiter im Text.) Tj ET"
        );

        var (output, _) = Anonymize(pdf, ("8000", "[POSTAL_CODE_2]"), ("Zuerich", "[PERSON_4]"));

        Assert.Equal(
            "[POSTAL_CODE_2] [PERSON_4]\n\nWeiter im Text.",
            PdfTextReader.Read(output).Text
        );
        AssertNoOverlap(output);
    }

    [Fact]
    public void A_placeholder_stops_before_a_word_whose_box_overlaps_the_value()
    {
        // OCR word boxes overlap: "Kunde" starts 1 pt before "Muster" ends.
        var width = PdfAnonymizer.HelveticaWidth("Muster") / 1000 * 10;
        var pdf = Document(
            Secret,
            "BT /F1 10 Tf 1 0 0 1 72 700 Tm (Muster) Tj ET\n"
                + $"BT /F1 10 Tf 1 0 0 1 {(72 + width - 1).ToString(System.Globalization.CultureInfo.InvariantCulture)} 700 Tm (Kunde) Tj ET"
        );

        var (output, _) = Anonymize(pdf, ("Muster", "[CASE_ID_4]"));

        Assert.Equal(
            "[CASE_ID_4]Kunde",
            PdfTextReader.Read(output).Text.Replace(" ", "", StringComparison.Ordinal)
        );
        AssertNoOverlap(output);
    }

    [Fact]
    public void A_speck_of_tiny_text_does_not_split_the_line_it_is_on()
    {
        // A tiny glyph (OCR noise) on the baseline first, then a slightly sloping line.
        var pdf = Document(
            Secret,
            "BT /F1 1 Tf 1 0 0 1 500 700.4 Tm (.) Tj ET\n"
                + "BT /F1 6 Tf 1 0 0 1 72 700.2 Tm (Frau) Tj ET\n"
                + "BT /F1 6 Tf 1 0 0 1 90 699.9 Tm (Zora) Tj ET\n"
                + "BT /F1 6 Tf 1 0 0 1 108 699.8 Tm (Blumenthal) Tj ET"
        );

        Assert.StartsWith(
            "Frau Zora Blumenthal",
            PdfTextReader.Read(pdf).Text,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void A_replaced_amount_is_not_found_in_the_numbers_of_the_drawing_operators()
    {
        // "0.001 Tc" contains "0.00", but is not the amount: no false alarm.
        var pdf = Document(Secret, "BT /F1 10 Tf 0.001 Tc 72 700 Td (Saldo CHF 0.00 offen) Tj ET");

        var (output, _) = Anonymize(pdf, ("0.00", "[AMOUNT_1]"));

        Assert.Equal("Saldo CHF [AMOUNT_1] offen", PdfTextReader.Read(output).Text);
        Assert.True(PdfAnonymizer.ContainsValue("x 0.00 y", "0.00"));
        Assert.False(PdfAnonymizer.ContainsValue("x 10.0045 y", "0.00"));
        Assert.True(PdfAnonymizer.ContainsValue("zora0.00", "0.00"));
    }

    [Fact]
    public void Placeholders_in_an_ocr_layer_have_the_size_of_the_printed_text()
    {
        // OCR layers give the line height as font size and compress the letters: they
        // advance by about a third of the font size.
        var pdf = Document(
            Secret,
            "BT /F1 12 Tf 70 Tz 3 Tr 72 700 Td (Herr Ivo Kessler, Bern) Tj ET"
        );

        var (output, _) = Anonymize(pdf, ("Ivo Kessler", "[PERSON_1]"));

        var bracket = Letters(output).First(l => l.Value == "[");
        Assert.InRange(bracket.PointSize, 6, 9);
        Assert.Equal("Herr [PERSON_1], Bern", PdfTextReader.Read(output).Text);
    }

    [Fact]
    public void A_placeholder_at_the_end_of_a_line_is_not_stretched()
    {
        var pdf = Document(
            Secret,
            "BT /F1 10 Tf 72 700 Td (Firma Versicherungs-Gesellschaft Muster AG) Tj ET"
        );

        var (output, _) = Anonymize(pdf, ("Versicherungs-Gesellschaft Muster AG", "[ORG_2]"));

        var letters = Letters(output)
            .Where(l => l.FontName?.Contains("Helvetica", StringComparison.Ordinal) == true)
            .ToList();
        var first = letters.First(l => l.Value == "[");
        var last = letters.Last(l => l.Value == "]");
        Assert.Equal(
            PdfAnonymizer.HelveticaWidth("[ORG_2]") / 1000 * 10,
            last.EndBaseLine.X - first.StartBaseLine.X,
            0.5
        );
    }

    [Fact]
    public void Vertical_text_read_by_ocr_as_a_column_of_pieces_gets_upright_placeholders()
    {
        // A code printed upwards along the right edge; the OCR made short horizontal
        // pieces of it, stacked from top to bottom.
        var pdf = Document(
            Secret,
            "BT /F1 10 Tf 72 700 Td (Ein Brief.) Tj ET\n"
                + "BT /F1 6 Tf 582 140 Td (QG) Tj ET\n"
                + "BT /F1 6 Tf 582 130 Td (16) Tj ET\n"
                + "BT /F1 6 Tf 582 120 Td (30) Tj ET\n"
                + "BT /F1 6 Tf 582 110 Td (9S) Tj ET"
        );

        var (output, _) = Anonymize(pdf, ("16", "[PHONE_1]"), ("30", "[PHONE_2]"));

        var text = PdfTextReader.Read(output).Text;
        Assert.Contains("[PHONE_1]", text, StringComparison.Ordinal);
        Assert.Contains("[PHONE_2]", text, StringComparison.Ordinal);
        var margin = Letters(output).Where(l => l.StartBaseLine.X > 500).ToList();
        var placed = margin.Where(l => PdfTextReader.AngleOf(l) > 1).ToList();
        Assert.Equal("QG9S", string.Concat(margin.Except(placed).Select(l => l.Value)));
        Assert.Equal(18, placed.Count);
        Assert.All(placed, l =>
        {
            // Upright (running upwards), in the column, on the page.
            Assert.Equal(Math.PI / 2, PdfTextReader.AngleOf(l), 0.05);
            Assert.InRange(l.StartBaseLine.X, 582, 595);
            Assert.InRange(l.BoundingBox.Left, 580, 595);
        });
        // Each between its value and the next piece above: under "QG" (y = 140).
        Assert.All(placed, l => Assert.InRange(l.EndBaseLine.Y, 118, 140));
        Assert.Contains("QG", text, StringComparison.Ordinal);
        Assert.Contains("9S", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_short_value_near_the_edge_without_a_column_stays_horizontal()
    {
        var pdf = Document(Secret, "BT /F1 6 Tf 72 130 Td (Telefon) Tj 510 0 Td (16) Tj ET");

        var (output, _) = Anonymize(pdf, ("16", "[PHONE_1]"));

        Assert.Equal("Telefon [PHONE_1]", PdfTextReader.Read(output).Text);
        Assert.All(Letters(output).Where(l => l.Value == "["), l =>
            Assert.Equal(0, PdfTextReader.AngleOf(l), 0.01)
        );
    }

    [Fact]
    public void Placeholders_fit_into_tight_table_cells()
    {
        // Cells 40 points apart: "Mia" in the first one, a kept value in the next.
        var pdf = Document(
            Secret,
            "BT /F1 10 Tf 72 700 Td (Mia) Tj 40 0 Td (12) Tj 40 0 Td (Ivo) Tj 40 0 Td (34) Tj ET"
        );

        var (output, _) = Anonymize(
            pdf,
            ("Mia", "[PERSON_12_FIRST]"),
            ("Ivo", "[PERSON_13_FIRST]")
        );

        Assert.Equal("[PERSON_12_FIRST] 12 [PERSON_13_FIRST] 34", PdfTextReader.Read(output).Text);
        AssertNoOverlap(output);
    }

    [Fact]
    public void A_long_placeholder_fits_on_a_rotated_page()
    {
        var pdf = Document(
            Secret,
            ("BT /F1 12 Tf 72 700 Td (Liebe Mia, wie geht es?) Tj ET", "/Rotate 90")
        );

        var (output, _) = Anonymize(pdf, ("Mia", "[PERSON_2_FIRST]"));

        Assert.Equal("Liebe [PERSON_2_FIRST], wie geht es?", PdfTextReader.Read(output).Text);
    }

    [Fact]
    public void Erases_rgb_scans_with_a_soft_mask()
    {
        // An RGB scan with a soft mask: the erased area must be white and opaque.
        const int W = 200;
        const int H = 100;
        var rgb = new byte[W * H * 3];
        Array.Fill(rgb, (byte)30);
        var alpha = new byte[W * H];
        Array.Fill(alpha, (byte)40);
        var b = new PdfBuilder();
        var catalog = b.Reserve();
        var pagesObj = b.Reserve();
        var font = b.Helvetica();
        var smask = b.Stream(
            $"/Type /XObject /Subtype /Image /Width {W} /Height {H} /ColorSpace /DeviceGray /BitsPerComponent 8",
            alpha,
            flate: true
        );
        var image = b.Stream(
            $"/Type /XObject /Subtype /Image /Width {W} /Height {H} /ColorSpace /DeviceRGB /BitsPerComponent 8 /SMask {smask} 0 R",
            rgb,
            flate: true
        );
        var contents = b.Stream(
            "",
            "q 200 0 0 100 50 650 cm /Im1 Do Q BT 3 Tr /F1 12 Tf 72 700 Td (Frau Zora Blumenthal) Tj ET",
            flate: true
        );
        var page = b.Object(
            $"<< /Type /Page /Parent {pagesObj} 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {font} 0 R >> /XObject << /Im1 {image} 0 R >> >> /Contents {contents} 0 R >>"
        );
        b.Set(pagesObj, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pagesObj} 0 R >>");
        var pdf = b.Build(catalog);

        var (output, _) = Anonymize(pdf, (Secret, "[PERSON_1]"));

        AssertGone(output, Secret);
        AssertPlaceholder(output, "[PERSON_1]");
        using var document = PdfDocument.Open(output);
        var img = Assert.Single(document.GetPage(1).GetImages());
        Assert.True(img.TryGetBytesAsMemory(out var samples));
        var data = samples.ToArray();
        Assert.True(img.MaskImage!.TryGetBytesAsMemory(out var maskSamples));
        var mask = maskSamples.ToArray();

        // "Zora" starts at x = 72 + width("Frau ") on the page: pixel column (x - 50) / 200 * W.
        var x = (int)(
            (72 + (PdfAnonymizer.HelveticaWidth("Frau Zo") / 1000 * 12) - 50) / 200.0 * W
        );
        var y = (int)((1 - ((700 + 4 - 650) / 100.0)) * H);
        Assert.Equal(255, data[((y * W) + x) * 3]);
        Assert.Equal(255, mask[(y * W) + x]);
        // Outside of the name, the image is unchanged.
        Assert.Equal(30, data[((5 * W) + 5) * 3]);
        Assert.Equal(40, mask[(5 * W) + 5]);
    }
}
