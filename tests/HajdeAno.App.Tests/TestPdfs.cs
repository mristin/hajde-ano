using System.Globalization;
using System.Text;

namespace HajdeAno.App.Tests;

/// <summary>Minimal synthetic PDFs (Helvetica text only) for the tests.</summary>
internal static class TestPdfs
{
    /// <summary>
    /// A "scan" of one page: a gray image (1 pixel per point) with a QR code encoding
    /// <paramref name="qrContent"/> at the top right, under the given lines of text.
    /// </summary>
    public static byte[] ScanWithQrCode(string qrContent, params string[] lines)
    {
        const int W = 595;
        const int H = 842;
        var gray = Enumerable.Repeat((byte)255, W * H).ToArray();
        var code = new ZXing.BarcodeWriterGeneric
        {
            Format = ZXing.BarcodeFormat.QR_CODE,
            Options = new ZXing.Common.EncodingOptions
            {
                Width = 116,
                Height = 116,
                Margin = 0,
            },
        }.Encode(qrContent);
        for (var y = 0; y < code.Height; y++)
        {
            for (var x = 0; x < code.Width; x++)
            {
                if (code[x, y])
                {
                    gray[((60 + y) * W) + 420 + x] = 0;
                }
            }
        }

        return Pages([lines], (gray, W, H));
    }

    /// <summary>A PDF with one page per entry, each with one line of text per string.</summary>
    public static byte[] Pages(params string[][] pages) => Pages(pages, null);

    private static byte[] Pages(string[][] pages, (byte[] Gray, int Width, int Height)? image)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "", // pages, below
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        };
        var kids = new List<int>();
        foreach (var lines in pages)
        {
            var content = new StringBuilder(
                image is null
                    ? "BT /F1 12 Tf 72 760 Td"
                    : "q 595 0 0 842 0 0 cm /Im1 Do Q BT /F1 12 Tf 72 760 Td"
            );
            foreach (var line in lines)
            {
                content.Append(" (").Append(line).Append(") Tj 0 -16 Td");
            }

            content.Append(" ET");
            var stream = content.ToString();
            objects.Add(
                $"<< /Length {Encoding.Latin1.GetByteCount(stream)} >>\nstream\n{stream}\nendstream"
            );
            var xobjects = "";
            if (image is { } img)
            {
                objects.Add(
                    $"<< /Type /XObject /Subtype /Image /Width {img.Width} /Height {img.Height} /ColorSpace /DeviceGray /BitsPerComponent 8 /Length {img.Gray.Length} >>\nstream\n{Encoding.Latin1.GetString(img.Gray)}\nendstream"
                );
                xobjects = $"/XObject << /Im1 {objects.Count} 0 R >>";
            }

            objects.Add(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> {xobjects} >> /Contents {objects.Count - (image is null ? 0 : 1)} 0 R >>"
            );
            kids.Add(objects.Count);
        }

        objects[1] =
            $"<< /Type /Pages /Kids [{string.Join(" ", kids.Select(k => $"{k} 0 R"))}] /Count {kids.Count} >>";

        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append(
            CultureInfo.InvariantCulture,
            $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n"
        );
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(
            CultureInfo.InvariantCulture,
            $"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"
        );
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }
}
