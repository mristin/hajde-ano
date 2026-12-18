using System.Globalization;
using System.IO.Compression;
using System.Text;
using HajdeAno.Core;

namespace HajdeAno.Screenshots;

/// <summary>
/// The fictional documents of the screenshot case: an invoice and a reminder as PDFs and an
/// answer of an "online service" as a Word document. Everything is made up; the names,
/// addresses and numbers belong to the synthetic case tests/data/cases/06-musikschule.json.
/// </summary>
internal static class SyntheticDocuments
{
    public const string InvoiceName = "Rechnung RG-2024-5531.pdf";

    public const string ReminderName = "Mahnung.pdf";

    public const string NoteName = "Gesprächsnotiz.txt";

    public const string AnswerName = "Einsprache.docx";

    /// <summary>Entities of the PDFs that are not in the synthetic case already.</summary>
    public static readonly IReadOnlyList<ExpectedEntity> Expected =
    [
        new("Sandra Odermatt", "PERSON"),
        new("Odermatt", "PERSON"),
        new("Seetalstrasse 8", "ADDRESS"),
        new("6020", "POSTAL_CODE"),
        new("Emmenbrücke", "CITY"),
        new("041 260 11 22", "PHONE"),
        new("info@klangwerk-musik.example", "EMAIL"),
        new("K-20417", "CUSTOMER_NUMBER"),
        new("30. September 2024", "DATE"),
        new("4. November 2024", "DATE"),
        new("18. November 2024", "DATE"),
        new("CHF 840.00", "AMOUNT"),
    ];

    private const string Org = "Musikschule Klangwerk GmbH";
    private const string Iban = "CH56 0483 5012 3456 7800 9";

    /// <summary>The invoice: letter with a table and a QR payment slip at the bottom.</summary>
    public static byte[] Invoice()
    {
        var pdf = new Letter();
        pdf.Letterhead();
        pdf.Recipient("30. September 2024");

        pdf.Text(72, 556, 15, bold: true, "Rechnung RG-2024-5531");
        pdf.Text(72, 534, 9.5, bold: false, "Kundennummer: K-20417");
        pdf.Text(220, 534, 9.5, bold: false, "Schülerin: Mia Brändli");
        pdf.Text(370, 534, 9.5, bold: false, "Lehrperson: Elif Kaya");

        // Table of the positions.
        pdf.Fill(0.93, 0.95, 0.96, 66, 494, 463, 20);
        pdf.Text(72, 500, 9.5, bold: true, "Position");
        pdf.Text(400, 500, 9.5, bold: true, "Anzahl");
        pdf.TextRight(523, 500, 9.5, bold: true, "Betrag CHF");
        var rows = new[]
        {
            ("Geigenunterricht, Einzellektion 45 Min., Semester HS 2024", "12", "1'080.00"),
            ("Miete Geige 3/4, September bis Januar", "1", "120.00"),
            ("Anmeldegebühr", "1", "40.00"),
        };
        var y = 476.0;
        foreach (var (position, count, amount) in rows)
        {
            pdf.Text(72, y, 9.5, bold: false, position);
            pdf.Text(412, y, 9.5, bold: false, count);
            pdf.TextRight(523, y, 9.5, bold: false, amount);
            y -= 18;
        }

        pdf.Line(0.6, 66, y + 6, 529, y + 6, 0.8);
        pdf.Text(72, y - 10, 10.5, bold: true, "Total");
        pdf.TextRight(523, y - 10, 10.5, bold: true, "CHF 1'240.00");

        pdf.Text(
            72,
            y - 46,
            10.5,
            bold: false,
            "Zahlbar innert 30 Tagen. Vielen Dank, dass Mia bei uns musiziert!"
        );
        pdf.Text(72, y - 78, 10.5, bold: false, "Freundliche Grüsse");
        pdf.Text(72, y - 96, 10.5, bold: false, "Sandra Odermatt, Sekretariat");

        // Payment slip (like a Swiss QR-bill): receipt on the left, payment part on the right.
        pdf.Dashed(0.45, 0, 297, 595, 297);
        pdf.Dashed(0.45, 175, 0, 175, 297);
        pdf.Text(16, 275, 11, bold: true, "Empfangsschein");
        pdf.Text(190, 275, 11, bold: true, "Zahlteil");
        var payer = new[] { "Jonas Brändli", "Hirschmattstrasse 21", "6003 Luzern" };
        var payee = new[] { Iban, Org, "Seetalstrasse 8", "6020 Emmenbrücke" };
        pdf.Block(16, 252, "Konto / Zahlbar an", payee);
        pdf.Block(16, 182, "Zahlbar durch", payer);
        pdf.Block(16, 126, "Referenz", ["RG-2024-5531"]);
        pdf.Text(16, 90, 6, bold: true, "Währung");
        pdf.Text(60, 90, 6, bold: true, "Betrag");
        pdf.Text(16, 80, 8, bold: false, "CHF");
        pdf.Text(60, 80, 8, bold: false, "1'240.00");

        pdf.Qr(
            190,
            100,
            130,
            string.Join(
                "\n",
                "SPC",
                "0200",
                "1",
                Iban.Replace(" ", "", StringComparison.Ordinal),
                "S",
                Org,
                "Seetalstrasse",
                "8",
                "6020",
                "Emmenbrücke",
                "CH",
                "",
                "",
                "",
                "",
                "",
                "",
                "",
                "1240.00",
                "CHF",
                "S",
                "Jonas Brändli",
                "Hirschmattstrasse",
                "21",
                "6003",
                "Luzern",
                "CH",
                "NON",
                "",
                "RG-2024-5531",
                "EPD"
            )
        );
        pdf.Text(190, 80, 6, bold: true, "Währung");
        pdf.Text(240, 80, 6, bold: true, "Betrag");
        pdf.Text(190, 70, 8, bold: false, "CHF");
        pdf.Text(240, 70, 8, bold: false, "1'240.00");
        pdf.Block(340, 275, "Konto / Zahlbar an", payee);
        pdf.Block(340, 205, "Referenz", ["RG-2024-5531"]);
        pdf.Block(340, 175, "Zahlbar durch", payer);
        return pdf.Build();
    }

    /// <summary>The reminder: a plain letter.</summary>
    public static byte[] Reminder()
    {
        var pdf = new Letter();
        pdf.Letterhead();
        pdf.Recipient("4. November 2024");
        pdf.Text(72, 556, 15, bold: true, "1. Mahnung");
        var lines = new[]
        {
            "Sehr geehrter Herr Brändli",
            "",
            "Unsere Rechnung RG-2024-5531 vom 30. September 2024 über CHF 1'240.00 für",
            "den Geigenunterricht von Mia Brändli ist noch nicht vollständig bezahlt. Ihre",
            "Teilzahlung von CHF 400.00 haben wir dankend erhalten.",
            "",
            "Bitte überweisen Sie den Restbetrag von CHF 840.00 bis zum 18. November 2024",
            "auf das Konto CH56 0483 5012 3456 7800 9.",
            "",
            "Die Lektionen bei Frau Kaya fanden gemäss unserem Stundenplan statt. Nicht",
            "besuchte Lektionen werden nach unserem Reglement nicht zurückerstattet.",
            "",
            "Für Fragen erreichen Sie uns unter 041 260 11 22.",
            "",
            "Freundliche Grüsse",
            "",
            "Sandra Odermatt",
            "Sekretariat, Musikschule Klangwerk GmbH",
        };
        var y = 520.0;
        foreach (var line in lines)
        {
            pdf.Text(72, y, 10.5, bold: false, line);
            y -= line.Length == 0 ? 8 : 15;
        }

        return pdf.Build();
    }

    /// <summary>A note of the phone call, as a text file.</summary>
    public static string Note(SyntheticCase synthetic) => synthetic.Documents[0];

    /// <summary>
    /// A Word document as an online service would write it, with the placeholders of the
    /// case (looked up by <paramref name="placeholder"/>) and one modified placeholder.
    /// </summary>
    public static byte[] Answer(Func<string, string> placeholder)
    {
        string P(string value) => placeholder(value);
        var paragraphs = new (string Text, bool Bold)[]
        {
            (
                $"{P("Jonas Brändli")}, {P("Hirschmattstrasse 21")}, {P("6003")} {P("Luzern")}",
                false
            ),
            ($"Einschreiben an die {P("Musikschule Klangwerk GmbH")}", false),
            ($"Einsprache gegen die Rechnung {P("RG-2024-5531")}", true),
            ("Sehr geehrte Damen und Herren", false),
            (
                $"Ihre Rechnung {P("RG-2024-5531")} über {P("CHF 1'240.00")} und Ihre Mahnung vom {P("4. November 2024")} bestreite ich. "
                    + $"Meine Tochter {P("Mia")} hat bei {P("Elif Kaya")} nur vier von zwölf Lektionen erhalten.",
                false
            ),
            (
                $"Ich habe Ihnen bereits {P("CHF 400.00")} auf das Konto {P("CH56 0483 5012 3456 7800 9")} überwiesen. "
                    + "Damit sind die erteilten Lektionen und die Anmeldegebühr bezahlt.",
                false
            ),
            ($"Bitte bestätigen Sie mir dies schriftlich, gerne auch an [EMAIL 1].", false),
            ("Freundliche Grüsse", false),
            (P("Jonas Brändli"), false),
        };

        const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var body = new StringBuilder();
        foreach (var (text, bold) in paragraphs)
        {
            var props = bold ? "<w:rPr><w:b/><w:sz w:val=\"28\"/></w:rPr>" : "";
            body.Append("<w:p><w:r>")
                .Append(props)
                .Append("<w:t xml:space=\"preserve\">")
                .Append(System.Security.SecurityElement.Escape(text))
                .Append("</w:t></w:r></w:p>");
        }

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string content)
            {
                using var writer = new StreamWriter(
                    zip.CreateEntry(name).Open(),
                    new UTF8Encoding(false)
                );
                writer.Write(content);
            }

            Add(
                "[Content_Types].xml",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>"""
            );
            Add(
                "_rels/.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>"""
            );
            Add(
                "word/document.xml",
                $"""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:document xmlns:w="{W}"><w:body>{body}</w:body></w:document>"""
            );
        }

        return ms.ToArray();
    }

    /// <summary>A one-page A4 letter in Helvetica (WinAnsi), written operator by operator.</summary>
    private sealed class Letter
    {
        private readonly StringBuilder _content = new();
        private (int Width, int Height, byte[] Gray)? _image;

        private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        private static string Escape(string s) =>
            s.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("(", "\\(", StringComparison.Ordinal)
                .Replace(")", "\\)", StringComparison.Ordinal);

        public void Text(double x, double y, double size, bool bold, string text, double gray = 0.1)
        {
            if (text.Length == 0)
            {
                return;
            }

            _content.Append(
                $"BT {F(gray)} g /{(bold ? "F2" : "F1")} {F(size)} Tf 1 0 0 1 {F(x)} {F(y)} Tm ({Escape(text)}) Tj ET\n"
            );
        }

        /// <summary>Text that ends at <paramref name="right"/> (for amounts).</summary>
        public void TextRight(double right, double y, double size, bool bold, string text) =>
            Text(right - (Width(text, bold) * size / 1000), y, size, bold, text);

        public void Fill(double r, double g, double b, double x, double y, double w, double h) =>
            _content.Append($"{F(r)} {F(g)} {F(b)} rg {F(x)} {F(y)} {F(w)} {F(h)} re f\n");

        public void Line(double gray, double x0, double y0, double x1, double y1, double width) =>
            _content.Append($"{F(gray)} G {F(width)} w {F(x0)} {F(y0)} m {F(x1)} {F(y1)} l S\n");

        public void Dashed(double gray, double x0, double y0, double x1, double y1) =>
            _content.Append(
                $"q [3 3] 0 d {F(gray)} G 0.5 w {F(x0)} {F(y0)} m {F(x1)} {F(y1)} l S Q\n"
            );

        /// <summary>A heading in small bold type and lines below it.</summary>
        public void Block(double x, double y, string heading, string[] lines)
        {
            Text(x, y, 6, bold: true, heading);
            for (var i = 0; i < lines.Length; i++)
            {
                Text(x, y - 11 - (i * 10), 8, bold: false, lines[i]);
            }
        }

        public void Letterhead()
        {
            Fill(0.07, 0.42, 0.52, 0, 826, 595, 16);
            Fill(0.07, 0.42, 0.52, 72, 752, 6, 34);
            Text(88, 772, 17, bold: true, Org, gray: 0.12);
            Text(88, 756, 9, bold: false, "Seetalstrasse 8 \u00b7 6020 Emmenbrücke", gray: 0.35);
            Text(400, 772, 9, bold: false, "Tel. 041 260 11 22", gray: 0.35);
            Text(400, 760, 9, bold: false, "info@klangwerk-musik.example", gray: 0.35);
        }

        public void Recipient(string date)
        {
            Text(340, 690, 10.5, bold: false, "Herr");
            Text(340, 675, 10.5, bold: false, "Jonas Brändli");
            Text(340, 660, 10.5, bold: false, "Hirschmattstrasse 21");
            Text(340, 645, 10.5, bold: false, "6003 Luzern");
            Text(340, 598, 10.5, bold: false, $"Emmenbrücke, {date}");
        }

        /// <summary>A QR code as a grayscale image (as a scanner or a PDF printer makes it).</summary>
        public void Qr(double x, double y, double size, string content)
        {
            var matrix = new ZXing.QrCode.QRCodeWriter().encode(
                content,
                ZXing.BarcodeFormat.QR_CODE,
                0,
                0,
                new Dictionary<ZXing.EncodeHintType, object>
                {
                    [ZXing.EncodeHintType.CHARACTER_SET] = "UTF-8",
                    [ZXing.EncodeHintType.MARGIN] = 0,
                    [ZXing.EncodeHintType.ERROR_CORRECTION] = ZXing
                        .QrCode
                        .Internal
                        .ErrorCorrectionLevel
                        .M,
                }
            );
            const int Scale = 8;
            var w = matrix.Width * Scale;
            var h = matrix.Height * Scale;
            var gray = new byte[w * h];
            for (var row = 0; row < h; row++)
            {
                for (var col = 0; col < w; col++)
                {
                    gray[(row * w) + col] = matrix[col / Scale, row / Scale] ? (byte)0 : (byte)255;
                }
            }

            _image = (w, h, gray);
            _content.Append($"q {F(size)} 0 0 {F(size)} {F(x)} {F(y)} cm /Im1 Do Q\n");
        }

        public byte[] Build()
        {
            var objects = new List<byte[]>();
            int Add(byte[] body)
            {
                objects.Add(body);
                return objects.Count;
            }

            int AddText(string body) => Add(Encoding.Latin1.GetBytes(body));

            int AddStream(string dictionary, byte[] data)
            {
                var deflated = Deflate(data);
                return Add([
                    .. Encoding.Latin1.GetBytes(
                        $"<< {dictionary} /Filter /FlateDecode /Length {deflated.Length} >>\nstream\n"
                    ),
                    .. deflated,
                    .. "\nendstream"u8.ToArray(),
                ]);
            }

            var catalog = AddText("<< /Type /Catalog /Pages 2 0 R >>");
            var pages = AddText("");
            var regular = AddText(
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"
            );
            var bold = AddText(
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"
            );
            var xobjects = "";
            if (_image is { } image)
            {
                var im = AddStream(
                    $"/Type /XObject /Subtype /Image /Width {image.Width} /Height {image.Height} /ColorSpace /DeviceGray /BitsPerComponent 8",
                    image.Gray
                );
                xobjects = $" /XObject << /Im1 {im} 0 R >>";
            }

            var contents = AddStream("", Encoding.Latin1.GetBytes(_content.ToString()));
            var page = AddText(
                $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {regular} 0 R /F2 {bold} 0 R >>{xobjects} >> /Contents {contents} 0 R >>"
            );
            objects[pages - 1] = Encoding.Latin1.GetBytes(
                $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>"
            );

            using var ms = new MemoryStream();
            void Write(string s) => ms.Write(Encoding.Latin1.GetBytes(s));
            Write("%PDF-1.7\n%\u00e2\u00e3\u00cf\u00d3\n");
            var offsets = new List<long>();
            for (var i = 0; i < objects.Count; i++)
            {
                offsets.Add(ms.Position);
                Write($"{i + 1} 0 obj\n");
                ms.Write(objects[i]);
                Write("\nendobj\n");
            }

            var xref = ms.Position;
            Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
            foreach (var offset in offsets)
            {
                Write($"{offset:D10} 00000 n \n");
            }

            Write(
                $"trailer\n<< /Size {objects.Count + 1} /Root {catalog} 0 R >>\nstartxref\n{xref}\n%%EOF\n"
            );
            return ms.ToArray();
        }

        private static byte[] Deflate(byte[] data)
        {
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            {
                z.Write(data);
            }

            return ms.ToArray();
        }

        /// <summary>Width of a text in Helvetica (1/1000 em), enough to right-align amounts.</summary>
        private static double Width(string text, bool bold) =>
            text.Sum(c =>
                c switch
                {
                    >= '0' and <= '9' => 556,
                    '.' or ',' or ' ' => 278,
                    '\'' => bold ? 238 : 191,
                    'C' or 'H' => 722,
                    'F' => 611,
                    'B' => 722,
                    _ => bold ? 611 : 556,
                }
            );
    }
}
