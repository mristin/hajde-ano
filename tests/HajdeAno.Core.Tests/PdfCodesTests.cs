using HajdeAno.Core.Documents;
using ZXing;
using ZXing.Common;

namespace HajdeAno.Core.Tests;

/// <summary>QR codes and barcodes on PDF pages: found, decoded and erased. Synthetic only.</summary>
public sealed class PdfCodesTests
{
    private const string QrContent = "Zora Blumenthal, Rosenweg 7, 4600 Olten";
    private const string BarContent = "KD-118734";

    // The scan: 2 pixels per point over the whole A4 page, row 0 on top.
    private const int W = 1190;
    private const int H = 1684;

    private static BitMatrix Encode(BarcodeFormat format, string content, int width, int height) =>
        new BarcodeWriterGeneric
        {
            Format = format,
            Options = new EncodingOptions
            {
                Width = width,
                Height = height,
                Margin = 0,
            },
        }.Encode(content);

    /// <summary>Paint a code into the gray pixels with its top left at (x, y).</summary>
    private static void Paint(byte[] gray, BitMatrix code, int x, int y)
    {
        for (var row = 0; row < code.Height; row++)
        {
            for (var col = 0; col < code.Width; col++)
            {
                if (code[col, row])
                {
                    gray[((y + row) * W) + x + col] = 0;
                }
            }
        }
    }

    /// <summary>Lines of "text": word blocks with gaps between them and between lines.</summary>
    private static void PaintTextLines(byte[] gray, int x, int y, int lines)
    {
        var random = new Random(7);
        for (var line = 0; line < lines; line++)
        {
            var col = x;
            while (col < x + 700)
            {
                var word = random.Next(20, 90);
                for (var row = 0; row < 16; row++)
                {
                    for (var c = col; c < col + word; c++)
                    {
                        // Letters: vertical strokes with gaps, as text has.
                        if ((c - col) % 7 < 3 && (row + c) % 11 != 0)
                        {
                            gray[((y + (line * 34) + row) * W) + c] = 0;
                        }
                    }
                }

                col += word + random.Next(10, 18);
            }
        }
    }

    /// <summary>A scanned page with an OCR layer, a QR code, a barcode and text.</summary>
    private static byte[] ScanWithCodes()
    {
        var gray = Enumerable.Repeat((byte)255, W * H).ToArray();
        Paint(gray, Encode(BarcodeFormat.QR_CODE, QrContent, 120, 120), 900, 200);
        Paint(gray, Encode(BarcodeFormat.CODE_128, BarContent, 260, 60), 200, 1400);
        PaintTextLines(gray, 140, 500, 8);

        var b = new PdfBuilder();
        var catalog = b.Reserve();
        var pagesObj = b.Reserve();
        var font = b.Helvetica();
        var image = b.Stream(
            $"/Type /XObject /Subtype /Image /Width {W} /Height {H} /ColorSpace /DeviceGray /BitsPerComponent 8",
            gray,
            flate: true
        );
        var contents = b.Stream(
            "",
            PdfBuilder.Latin1.GetBytes(
                "q 595 0 0 842 0 0 cm /Im1 Do Q BT 3 Tr /F1 12 Tf 72 580 Td (Rechnung an Frau Zora Blumenthal) Tj ET"
            ),
            flate: true
        );
        var page = b.Object(
            $"<< /Type /Page /Parent {pagesObj} 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {font} 0 R >> /XObject << /Im1 {image} 0 R >> >> /Contents {contents} 0 R >>"
        );
        b.Set(pagesObj, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pagesObj} 0 R >>");
        return b.Build(catalog);
    }

    /// <summary>A born-digital page with a QR code drawn as filled squares (no image).</summary>
    private static byte[] VectorCode()
    {
        var code = Encode(BarcodeFormat.QR_CODE, QrContent, 25, 25);
        var squares = new System.Text.StringBuilder();
        for (var row = 0; row < code.Height; row++)
        {
            for (var col = 0; col < code.Width; col++)
            {
                if (code[col, row])
                {
                    squares.Append(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"{400 + (col * 3)} {700 - (row * 3)} 3 3 re f\n"
                    );
                }
            }
        }

        return PdfBuilder.Document(
            "Geheim",
            "BT /F1 12 Tf 72 700 Td (Rechnung an Frau Zora Blumenthal) Tj ET\n" + squares
        );
    }

    [Fact]
    public void Finds_and_decodes_a_qr_code_and_a_barcode_in_a_scan()
    {
        var codes = PdfCodes.Find(ScanWithCodes());

        Assert.Equal(2, codes.Count);
        var qr = Assert.Single(codes, c => c.Kind == CodeKind.Matrix);
        Assert.Equal(QrContent, qr.Text);
        Assert.Equal("QR_CODE", qr.Format);
        // Pixels 900..1020, 200..320 at 2 per point, row 0 on top of an 842 pt page.
        Assert.InRange(qr.X0, 440, 450);
        Assert.InRange(qr.X1, 510, 520);
        Assert.InRange(qr.Y0, 674, 684);
        Assert.InRange(qr.Y1, 742, 752);
        var bars = Assert.Single(codes, c => c.Kind == CodeKind.Bars);
        Assert.Equal(BarContent, bars.Text);
    }

    [Fact]
    public void Erases_the_codes_and_leaves_the_rest_of_the_scan()
    {
        var pdf = ScanWithCodes();
        var codes = PdfCodes.Find(pdf);

        var output = PdfAnonymizer.Anonymize(pdf, new List<PdfReplacement>(), codes).Pdf;

        Assert.Empty(PdfCodes.Find(output));
        using var document = UglyToad.PdfPig.PdfDocument.Open(output);
        var image = Assert.Single(document.GetPage(1).GetImages());
        Assert.True(image.TryGetBytesAsMemory(out var samples));
        var pixels = samples.ToArray();
        int Dark(int x0, int y0, int x1, int y1)
        {
            var dark = 0;
            for (var y = y0; y < y1; y++)
            {
                for (var x = x0; x < x1; x++)
                {
                    dark += pixels[(y * W) + x] < 128 ? 1 : 0;
                }
            }

            return dark;
        }

        Assert.Equal(0, Dark(900, 200, 1020, 320));
        Assert.Equal(0, Dark(200, 1400, 460, 1460));
        Assert.True(Dark(140, 500, 840, 760) > 10_000, "The text must stay");
        Assert.Equal("Rechnung an Frau Zora Blumenthal", PdfTextReader.Read(output).Text);
    }

    [Fact]
    public void A_page_of_text_has_no_codes()
    {
        var lines = string.Concat(
            Enumerable
                .Range(0, 40)
                .Select(i =>
                    $"BT /F1 {(i % 10 == 0 ? 16 : 10)} Tf 72 {780 - (i * 17)} Td (Die Klaegerin bestreitet die Rechnung vom 3. Mai 2024 ueber CHF 380.00 und verlangt) Tj ET\n"
                )
        );
        Assert.Empty(PdfCodes.Find(PdfBuilder.Document("Geheim", lines)));
    }

    [Fact]
    public void A_code_that_is_not_an_image_is_refused()
    {
        var pdf = VectorCode();
        var codes = PdfCodes.Find(pdf);
        var qr = Assert.Single(codes);
        Assert.Equal(QrContent, qr.Text);

        var e = Assert.Throws<PdfAnonymizationException>(() =>
            PdfAnonymizer.Anonymize(pdf, new List<PdfReplacement>(), codes)
        );
        Assert.Contains("could not be erased", e.Message, StringComparison.Ordinal);
    }
}
