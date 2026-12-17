using SkiaSharp;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace HajdeAno.Core.Documents.Pdf;

/// <summary>A rectangle of pixels: columns [X0, X1), rows [Y0, Y1), row 0 at the top.</summary>
internal readonly record struct PixelRect(int X0, int Y0, int X1, int Y1)
{
    public bool IsEmpty => X1 <= X0 || Y1 <= Y0;
}

/// <summary>
/// Erase rectangles in the pixels of a PDF image (not by drawing over it): the samples are
/// decoded, overwritten with white ("not painted" for masks), and encoded again.
/// </summary>
internal static class PdfImageEraser
{
    private static readonly HashSet<string> JpegFilters = ["DCTDecode", "DCT"];

    /// <summary>Upper bound of decoded image data, against decompression bombs.</summary>
    private const long MaxDecodedBytes = 512L * 1024 * 1024;

    /// <summary>A copy of the image stream with the rectangles erased.</summary>
    /// <exception cref="PdfAnonymizationException">The image cannot be erased safely.</exception>
    public static StreamToken Erase(
        StreamToken image,
        IReadOnlyList<PixelRect> rects,
        IPdfTokenScanner scanner
    )
    {
        var dict = image.StreamDictionary;
        var width = Int(dict, NameToken.Width, scanner);
        var height = Int(dict, NameToken.Height, scanner);
        if (width <= 0 || height <= 0)
        {
            throw new PdfAnonymizationException("An image of the PDF has no valid size.");
        }

        var isMask =
            dict.TryGet(NameToken.ImageMask, out var maskToken)
            && PdfObjectWriter.Resolve(maskToken, scanner) is BooleanToken { Data: true };
        var bpc = isMask ? 1 : Int(dict, NameToken.BitsPerComponent, scanner);
        var filters = PdfObjectWriter.FilterNames(dict, scanner).Select(n => n.Data).ToList();
        var fill = FillSamples(dict, isMask, bpc, scanner, out var components);

        StreamToken result;
        if (filters.Count > 0 && JpegFilters.Contains(filters[^1]))
        {
            result = EraseJpeg(image, rects, width, height, components, fill, scanner);
        }
        else
        {
            if (filters.Any(f => f is "JBIG2Decode" or "JPXDecode"))
            {
                throw new PdfAnonymizationException(
                    "A scanned image of the PDF uses a compression (JBIG2 or JPEG 2000) in which private information cannot be erased. Convert the PDF (e.g. re-run OCR with JPEG or lossless images) and try again."
                );
            }

            var data = PdfObjectWriter.Decode(image, scanner).ToArray();
            var rowBytes = ((width * components * bpc) + 7) / 8;
            if ((long)rowBytes * height > MaxDecodedBytes || data.Length < rowBytes * height)
            {
                throw new PdfAnonymizationException(
                    "An image of the PDF is damaged or too large to be erased."
                );
            }

            foreach (var r in rects)
            {
                for (var y = r.Y0; y < r.Y1; y++)
                {
                    for (var x = r.X0; x < r.X1; x++)
                    {
                        for (var c = 0; c < components; c++)
                        {
                            SetSample(data, (y * rowBytes), (x * components) + c, bpc, fill[c]);
                        }
                    }
                }
            }

            result = PdfObjectWriter.FlateStream(dict, data);
        }

        // The soft mask and an explicit mask belong to the image: make the erased area
        // fully opaque and painted, so that the white shows and no shape remains.
        result = EraseMask(result, NameToken.Smask, rects, width, height, scanner);
        result = EraseMask(result, NameToken.Mask, rects, width, height, scanner);
        return result;
    }

    private static StreamToken EraseMask(
        StreamToken image,
        NameToken key,
        IReadOnlyList<PixelRect> rects,
        int width,
        int height,
        IPdfTokenScanner scanner
    )
    {
        if (
            !image.StreamDictionary.TryGet(key, out var token)
            || PdfObjectWriter.Resolve(token, scanner) is not StreamToken mask
        )
        {
            return image;
        }

        var md = mask.StreamDictionary;
        var mw = Int(md, NameToken.Width, scanner);
        var mh = Int(md, NameToken.Height, scanner);
        var scaled = rects
            .Select(r => new PixelRect(
                (int)Math.Floor((double)r.X0 * mw / width),
                (int)Math.Floor((double)r.Y0 * mh / height),
                (int)Math.Ceiling((double)r.X1 * mw / width),
                (int)Math.Ceiling((double)r.Y1 * mh / height)
            ))
            .ToList();

        // Erase the mask as an image of its own, then turn the "white" into "opaque" or
        // "painted": for a soft mask (gray), white is fully opaque; for a stencil mask,
        // painting is what keeps the erased image visible.
        StreamToken erased;
        if (key == NameToken.Smask)
        {
            erased = Erase(mask, scaled, scanner);
        }
        else
        {
            var painted = EraseStencil(mask, scaled, scanner);
            erased = painted;
        }

        return new StreamToken(image.StreamDictionary.With(key, erased), image.Data);
    }

    /// <summary>Mark the rectangles of a stencil mask (/Mask stream) as painted.</summary>
    private static StreamToken EraseStencil(
        StreamToken mask,
        IReadOnlyList<PixelRect> rects,
        IPdfTokenScanner scanner
    )
    {
        var dict = mask.StreamDictionary;
        var width = Int(dict, NameToken.Width, scanner);
        var height = Int(dict, NameToken.Height, scanner);
        var decode = Numbers(dict, NameToken.Decode, scanner);
        // Sample 0 marks "painted" with the default decode array [0 1].
        var painted = decode.Count >= 2 && decode[0] > decode[1] ? 1 : 0;
        var data = PdfObjectWriter.Decode(mask, scanner).ToArray();
        var rowBytes = (width + 7) / 8;
        if (data.Length < rowBytes * height)
        {
            throw new PdfAnonymizationException("A mask of an image of the PDF is damaged.");
        }

        foreach (var r in rects)
        {
            for (var y = Math.Max(0, r.Y0); y < Math.Min(height, r.Y1); y++)
            {
                for (var x = Math.Max(0, r.X0); x < Math.Min(width, r.X1); x++)
                {
                    SetSample(data, y * rowBytes, x, 1, painted);
                }
            }
        }

        return PdfObjectWriter.FlateStream(dict, data);
    }

    private static StreamToken EraseJpeg(
        StreamToken image,
        IReadOnlyList<PixelRect> rects,
        int width,
        int height,
        int components,
        int[] fill,
        IPdfTokenScanner scanner
    )
    {
        if (components is not (1 or 3))
        {
            throw new PdfAnonymizationException(
                "A scanned image of the PDF is a CMYK JPEG, in which private information cannot be erased yet."
            );
        }

        var jpeg = PdfObjectWriter.Decode(image, scanner, JpegFilters).ToArray();
        var colorType = components == 1 ? SKColorType.Gray8 : SKColorType.Rgba8888;
        using var bitmap = SKBitmap.Decode(
            jpeg,
            new SKImageInfo(width, height, colorType, SKAlphaType.Opaque)
        );
        if (bitmap is null || bitmap.Width != width || bitmap.Height != height)
        {
            throw new PdfAnonymizationException("A JPEG image of the PDF cannot be decoded.");
        }

        var color =
            components == 1
                ? new SKColor((byte)fill[0], (byte)fill[0], (byte)fill[0])
                : new SKColor((byte)fill[0], (byte)fill[1], (byte)fill[2]);
        using (var canvas = new SKCanvas(bitmap))
        using (
            var paint = new SKPaint
            {
                Color = color,
                IsAntialias = false,
                BlendMode = SKBlendMode.Src,
            }
        )
        {
            foreach (var r in rects)
            {
                canvas.DrawRect(new SKRect(r.X0, r.Y0, r.X1, r.Y1), paint);
            }
        }

        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 92);
        if (encoded is null)
        {
            throw new PdfAnonymizationException("A JPEG image of the PDF cannot be encoded.");
        }

        var bytes = encoded.ToArray();
        var dict = image
            .StreamDictionary.Without(NameToken.Filter.Data)
            .Without(NameToken.DecodeParms.Data)
            .Without(NameToken.Length.Data)
            .With(NameToken.Filter, NameToken.DctDecode)
            .With(NameToken.Length, new NumericToken(bytes.Length));
        return new StreamToken(dict, bytes);
    }

    /// <summary>
    /// The sample value of every component that shows as white (no ink), taking the decode
    /// array into account.
    /// </summary>
    private static int[] FillSamples(
        DictionaryToken dict,
        bool isMask,
        int bpc,
        IPdfTokenScanner scanner,
        out int components
    )
    {
        var max = (1 << bpc) - 1;
        var decode = Numbers(dict, NameToken.Decode, scanner);
        if (isMask)
        {
            components = 1;
            // Sample 1 is "not painted" with the default decode array [0 1].
            return [decode.Count >= 2 && decode[0] > decode[1] ? 0 : 1];
        }

        var space = dict.TryGet(NameToken.ColorSpace, out var cs)
            ? PdfObjectWriter.Resolve(cs, scanner)
            : null;
        double[] white;
        switch (ColorSpaceName(space, scanner))
        {
            case "DeviceGray" or "CalGray" or "G":
                white = [1];
                break;
            case "DeviceRGB" or "CalRGB" or "RGB":
                white = [1, 1, 1];
                break;
            case "DeviceCMYK" or "CMYK":
                white = [0, 0, 0, 0];
                break;
            case "ICCBased":
                white = IccComponents(space!, scanner) switch
                {
                    1 => [1],
                    3 => [1, 1, 1],
                    4 => [0, 0, 0, 0],
                    _ => throw Unsupported(),
                };
                break;
            case "Separation":
                white = [0];
                break;
            case "DeviceN" when space is ArrayToken a && a.Length > 1:
                var names = PdfObjectWriter.Resolve(a[1], scanner) as ArrayToken;
                white = new double[names?.Length ?? throw Unsupported()];
                break;
            case "Indexed" or "I":
                // The decode array of an indexed image maps indices; only the default
                // [0 2^bpc-1] is supported.
                if (decode.Count >= 2 && (decode[0] != 0 || decode[1] != max))
                {
                    throw Unsupported();
                }

                components = 1;
                return [Math.Clamp(IndexedWhite(space!, scanner), 0, max)];
            default:
                throw Unsupported();
        }

        components = white.Length;
        var fill = new int[components];
        for (var c = 0; c < components; c++)
        {
            var (dMin, dMax) =
                decode.Count >= (2 * c) + 2 ? (decode[2 * c], decode[(2 * c) + 1]) : (0.0, 1.0);
            var sample =
                Math.Abs(dMax - dMin) < 1e-12
                    ? 0
                    : (int)Math.Round((white[c] - dMin) / (dMax - dMin) * max);
            fill[c] = Math.Clamp(sample, 0, max);
        }

        return fill;
    }

    private static PdfAnonymizationException Unsupported() =>
        new(
            "An image of the PDF uses a color space in which private information cannot be erased."
        );

    private static string? ColorSpaceName(IToken? space, IPdfTokenScanner scanner) =>
        space switch
        {
            NameToken n => n.Data,
            ArrayToken { Length: > 0 } a => (
                PdfObjectWriter.Resolve(a[0], scanner) as NameToken
            )?.Data,
            _ => null,
        };

    private static int IccComponents(IToken space, IPdfTokenScanner scanner)
    {
        if (
            space is ArrayToken { Length: > 1 } a
            && PdfObjectWriter.Resolve(a[1], scanner) is StreamToken profile
        )
        {
            return Int(profile.StreamDictionary, NameToken.N, scanner);
        }

        throw Unsupported();
    }

    /// <summary>The palette entry that is closest to white.</summary>
    private static int IndexedWhite(IToken space, IPdfTokenScanner scanner)
    {
        if (space is not ArrayToken { Length: 4 } a)
        {
            throw Unsupported();
        }

        var baseSpace = PdfObjectWriter.Resolve(a[1], scanner);
        var baseName = ColorSpaceName(baseSpace, scanner);
        var n = baseName switch
        {
            "DeviceGray" or "CalGray" or "G" => 1,
            "DeviceRGB" or "CalRGB" or "RGB" => 3,
            "DeviceCMYK" or "CMYK" => 4,
            "ICCBased" => IccComponents(baseSpace, scanner),
            _ => throw Unsupported(),
        };
        var lookup = PdfObjectWriter.Resolve(a[3], scanner) switch
        {
            StringToken s => s.GetBytes(),
            HexToken h => h.Bytes.ToArray(),
            StreamToken st => PdfObjectWriter.Decode(st, scanner).ToArray(),
            _ => throw Unsupported(),
        };
        var best = 0;
        var bestScore = double.MinValue;
        for (var i = 0; (i + 1) * n <= lookup.Length; i++)
        {
            var sum = 0.0;
            for (var c = 0; c < n; c++)
            {
                sum += lookup[(i * n) + c];
            }

            var score = n == 4 ? -sum : sum;
            if (score > bestScore)
            {
                bestScore = score;
                best = i;
            }
        }

        return best;
    }

    private static void SetSample(byte[] data, int rowStart, int index, int bpc, int value)
    {
        switch (bpc)
        {
            case 8:
                data[rowStart + index] = (byte)value;
                break;
            case 16:
                data[rowStart + (2 * index)] = (byte)(value >> 8);
                data[rowStart + (2 * index) + 1] = (byte)value;
                break;
            case 1 or 2 or 4:
                var bit = index * bpc;
                var b = rowStart + (bit / 8);
                var shift = 8 - bpc - (bit % 8);
                var mask = ((1 << bpc) - 1) << shift;
                data[b] = (byte)((data[b] & ~mask) | ((value << shift) & mask));
                break;
            default:
                throw new PdfAnonymizationException(
                    "An image of the PDF has an unsupported number of bits per sample."
                );
        }
    }

    private static int Int(DictionaryToken dict, NameToken key, IPdfTokenScanner scanner) =>
        dict.TryGet(key, out var t) && PdfObjectWriter.Resolve(t, scanner) is NumericToken n
            ? n.Int
            : 0;

    private static List<double> Numbers(
        DictionaryToken dict,
        NameToken key,
        IPdfTokenScanner scanner
    ) =>
        dict.TryGet(key, out var t) && PdfObjectWriter.Resolve(t, scanner) is ArrayToken a
            ? a
                .Data.Select(x => PdfObjectWriter.Resolve(x, scanner))
                .OfType<NumericToken>()
                .Select(x => x.Double)
                .ToList()
            : [];
}
