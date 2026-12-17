using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace HajdeAno.Core.Tests;

/// <summary>
/// Writes small synthetic PDFs byte by byte, so that tests control every detail (fonts,
/// text operators, images, metadata). Never use real documents in tests.
/// </summary>
internal sealed partial class PdfBuilder
{
    private readonly List<byte[]> _objects = [];

    public static readonly Encoding Latin1 = Encoding.Latin1;

    /// <summary>Reserve an object number; fill it with <see cref="Set"/>.</summary>
    public int Reserve()
    {
        _objects.Add([]);
        return _objects.Count;
    }

    public void Set(int number, string body) => _objects[number - 1] = Latin1.GetBytes(body);

    public int Object(string body)
    {
        var n = Reserve();
        Set(n, body);
        return n;
    }

    /// <summary>A stream object; <paramref name="dictionary"/> without the angle brackets.</summary>
    public int Stream(string dictionary, byte[] data, bool flate = false)
    {
        if (flate)
        {
            data = Deflate(data);
            dictionary += " /Filter /FlateDecode";
        }

        var head = Latin1.GetBytes($"<< {dictionary} /Length {data.Length} >>\nstream\n");
        var tail = Latin1.GetBytes("\nendstream");
        var n = Reserve();
        _objects[n - 1] = [.. head, .. data, .. tail];
        return n;
    }

    public int Stream(string dictionary, string content, bool flate = false) =>
        Stream(dictionary, Latin1.GetBytes(content), flate);

    public static byte[] Deflate(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(data);
        }

        return ms.ToArray();
    }

    public byte[] Build(int root, int? info = null)
    {
        using var ms = new MemoryStream();
        void W(string s) => ms.Write(Latin1.GetBytes(s));
        W("%PDF-1.7\n%\u00e2\u00e3\u00cf\u00d3\n");
        var offsets = new List<long>();
        for (var i = 0; i < _objects.Count; i++)
        {
            offsets.Add(ms.Position);
            W($"{i + 1} 0 obj\n");
            ms.Write(_objects[i]);
            W("\nendobj\n");
        }

        var xref = ms.Position;
        W($"xref\n0 {_objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets)
        {
            W($"{o:D10} 00000 n \n");
        }

        var infoPart = info is null ? "" : $" /Info {info} 0 R";
        W(
            $"trailer\n<< /Size {_objects.Count + 1} /Root {root} 0 R{infoPart} >>\nstartxref\n{xref}\n%%EOF\n"
        );
        return ms.ToArray();
    }

    /// <summary>A Helvetica font object (WinAnsi, so Latin-1 text is written as is).</summary>
    public int Helvetica(string name = "Helvetica") =>
        Object($"<< /Type /Font /Subtype /Type1 /BaseFont /{name} /Encoding /WinAnsiEncoding >>");

    /// <summary>
    /// A document with one page per content stream, all with font /F1 (Helvetica), plus
    /// metadata, an annotation, an outline and an attachment that contain
    /// <paramref name="secret"/>.
    /// </summary>
    public static byte[] Document(string secret, params string[] pages) =>
        Document(secret, pages.Select(p => (p, "")).ToArray());

    public static byte[] Document(string secret, params (string Content, string PageExtra)[] pages)
    {
        var b = new PdfBuilder();
        var catalog = b.Reserve();
        var pagesObj = b.Reserve();
        var font = b.Helvetica();
        var kids = new List<int>();
        foreach (var (content, extra) in pages)
        {
            var contents = b.Stream("", content, flate: true);
            var page = b.Reserve();
            var annot = b.Object(
                $"<< /Type /Annot /Subtype /Text /Rect [10 10 20 20] /Contents ({secret}) /P {page} 0 R >>"
            );
            b.Set(
                page,
                $"<< /Type /Page /Parent {pagesObj} 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {contents} 0 R /Annots [{annot} 0 R] {extra} >>"
            );
            kids.Add(page);
        }

        b.Set(
            pagesObj,
            $"<< /Type /Pages /Kids [{string.Join(" ", kids.Select(k => $"{k} 0 R"))}] /Count {kids.Count} >>"
        );
        var metadata = b.Stream(
            "/Type /Metadata /Subtype /XML",
            $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><dc:title>{secret}</dc:title></x:xmpmeta>"
        );
        var outlineItem = b.Reserve();
        var outlines = b.Object(
            $"<< /Type /Outlines /First {outlineItem} 0 R /Last {outlineItem} 0 R /Count 1 >>"
        );
        b.Set(
            outlineItem,
            $"<< /Title ({secret}) /Parent {outlines} 0 R /Dest [{kids[0]} 0 R /Fit] >>"
        );
        var embedded = b.Stream("/Type /EmbeddedFile", $"Notes about {secret}");
        var filespec = b.Object(
            $"<< /Type /Filespec /F (notes.txt) /EF << /F {embedded} 0 R >> >>"
        );
        b.Set(
            catalog,
            $"<< /Type /Catalog /Pages {pagesObj} 0 R /Metadata {metadata} 0 R /Outlines {outlines} 0 R /Names << /EmbeddedFiles << /Names [(notes.txt) {filespec} 0 R] >> >> >>"
        );
        var info = b.Object($"<< /Title ({secret}) /Author ({secret}) >>");
        return b.Build(catalog, info);
    }

    /// <summary>
    /// A scanned page: a gray image covering the page, with a black bar where each word
    /// is, and an invisible OCR text layer that positions every word on its own (in the
    /// given order, without spaces).
    /// </summary>
    public static byte[] Scan(
        IReadOnlyList<(string Word, double X, double Y)> words,
        double size,
        string imageKind = "flate",
        string pageExtra = ""
    )
    {
        const int Dpi = 100;
        const double Width = 595;
        const double Height = 842;
        var w = (int)(Width / 72 * Dpi);
        var h = (int)(Height / 72 * Dpi);
        var pixels = ScanPixels(words, size, w, h, Width, Height);

        var b = new PdfBuilder();
        var catalog = b.Reserve();
        var pagesObj = b.Reserve();
        var font = b.Helvetica();
        int image = imageKind switch
        {
            "flate" => b.Stream(
                $"/Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceGray /BitsPerComponent 8",
                pixels,
                flate: true
            ),
            "jpeg" => b.Stream(
                $"/Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /DCTDecode",
                Jpeg(pixels, w, h)
            ),
            "bitonal" => b.Stream(
                $"/Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceGray /BitsPerComponent 1",
                Pack1(pixels, w, h),
                flate: true
            ),
            _ => throw new ArgumentException(imageKind),
        };

        var content = new StringBuilder();
        content.Append(Inv($"q {Width} 0 0 {Height} 0 0 cm /Im1 Do Q\n"));
        content.Append("BT 3 Tr\n");
        foreach (var (word, x, y) in words)
        {
            content.Append(Inv($"/F1 {size} Tf 1 0 0 1 {x} {y} Tm ({Escape(word)}) Tj\n"));
        }

        content.Append("ET\n");
        var contents = b.Stream("", content.ToString(), flate: true);
        var page = b.Object(
            $"<< /Type /Page /Parent {pagesObj} 0 R /MediaBox [0 0 {Width} {Height}] /Resources << /Font << /F1 {font} 0 R >> /XObject << /Im1 {image} 0 R >> >> /Contents {contents} 0 R {pageExtra} >>"
        );
        b.Set(pagesObj, $"<< /Type /Pages /Kids [{page} 0 R] /Count 1 >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pagesObj} 0 R >>");
        return b.Build(catalog);
    }

    /// <summary>White page with a black bar over the area of every word (row 0 on top).</summary>
    public static byte[] ScanPixels(
        IReadOnlyList<(string Word, double X, double Y)> words,
        double size,
        int w,
        int h,
        double width,
        double height
    )
    {
        var pixels = Enumerable.Repeat((byte)255, w * h).ToArray();
        foreach (var (word, x, y) in words)
        {
            var (x0, y0, x1, y1) = WordPixels(word, x, y, size, w, h, width, height);
            for (var row = y0; row < y1; row++)
            {
                for (var col = x0; col < x1; col++)
                {
                    pixels[(row * w) + col] = 0;
                }
            }
        }

        return pixels;
    }

    /// <summary>The pixels of the "ink" of a word: from the baseline to the cap height.</summary>
    public static (int X0, int Y0, int X1, int Y1) WordPixels(
        string word,
        double x,
        double y,
        double size,
        int w,
        int h,
        double width,
        double height
    )
    {
        var wordWidth = HajdeAno.Core.Documents.PdfAnonymizer.HelveticaWidth(word) / 1000 * size;
        var x0 = (int)(x / width * w) + 1;
        var x1 = (int)((x + wordWidth) / width * w) - 1;
        var y0 = (int)((height - (y + (0.7 * size))) / height * h) + 1;
        var y1 = (int)((height - y) / height * h) - 1;
        return (x0, y0, x1, y1);
    }

    private static byte[] Pack1(byte[] pixels, int w, int h)
    {
        var rowBytes = (w + 7) / 8;
        var data = new byte[rowBytes * h];
        for (var row = 0; row < h; row++)
        {
            for (var col = 0; col < w; col++)
            {
                if (pixels[(row * w) + col] >= 128)
                {
                    data[(row * rowBytes) + (col / 8)] |= (byte)(0x80 >> (col % 8));
                }
            }
        }

        return data;
    }

    private static byte[] Jpeg(byte[] pixels, int w, int h)
    {
        using var bitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(
                w,
                h,
                SkiaSharp.SKColorType.Gray8,
                SkiaSharp.SKAlphaType.Opaque
            )
        );
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 95);
        return data.ToArray();
    }

    public static string Escape(string s) =>
        s.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("(", "\\(", StringComparison.Ordinal)
            .Replace(")", "\\)", StringComparison.Ordinal);

    public static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Everything a reader of the raw file could get at: the file itself and every stream
    /// decompressed, each read as Latin-1 and UTF-16 (both byte alignments).
    /// </summary>
    public static IEnumerable<string> RawContents(byte[] pdf)
    {
        var latin = Latin1.GetString(pdf);
        yield return latin;
        foreach (Match m in StreamRegex().Matches(latin))
        {
            var data = Latin1.GetBytes(m.Groups[1].Value);
            byte[] decoded;
            try
            {
                using var input = new ZLibStream(
                    new MemoryStream(data),
                    CompressionMode.Decompress
                );
                using var output = new MemoryStream();
                input.CopyTo(output);
                decoded = output.ToArray();
            }
            catch (InvalidDataException)
            {
                decoded = data;
            }

            yield return Latin1.GetString(decoded);
            yield return Encoding.UTF8.GetString(decoded);
            yield return Encoding.BigEndianUnicode.GetString(decoded);
            if (decoded.Length > 1)
            {
                yield return Encoding.BigEndianUnicode.GetString(decoded, 1, decoded.Length - 1);
            }
        }
    }

    [GeneratedRegex(@"stream\r?\n(.*?)\r?\nendstream", RegexOptions.Singleline)]
    private static partial Regex StreamRegex();
}
