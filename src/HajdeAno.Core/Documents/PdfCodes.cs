using HajdeAno.Core.Documents.Pdf;
using ZXing;
using ZXing.Common;

namespace HajdeAno.Core.Documents;

/// <summary>
/// A machine-readable code on a page of a PDF (QR code, Data Matrix, barcode), which may
/// hold names, addresses or customer numbers.
/// </summary>
/// <param name="Page">The page (1-based).</param>
/// <param name="X0">The area of the code in the coordinates of the page (user space), with a margin.</param>
/// <param name="Y0">See <paramref name="X0"/>.</param>
/// <param name="X1">See <paramref name="X0"/>.</param>
/// <param name="Y1">See <paramref name="X0"/>.</param>
/// <param name="Kind">2D code or barcode.</param>
/// <param name="Format">The format, if the code could be decoded (e.g. "DATA_MATRIX").</param>
/// <param name="Text">The content, if the code could be decoded.</param>
public sealed record PdfCode(
    int Page,
    double X0,
    double Y0,
    double X1,
    double Y1,
    CodeKind Kind,
    string? Format,
    string? Text
)
{
    public bool Overlaps(int page, double x0, double y0, double x1, double y1) =>
        page == Page && x0 < X1 && x1 > X0 && y0 < Y1 && y1 > Y0;
}

/// <summary>Finds the codes on the pages of a PDF (all offline, see <see cref="CodeFinder"/>).</summary>
public static class PdfCodes
{
    /// <summary>The resolution at which codes are searched.</summary>
    internal const double FindDpi = 150;

    /// <summary>The resolution at which codes are decoded.</summary>
    private const double DecodeDpi = 300;

    /// <summary>Margin around a code (its quiet zone and blurred edges), in points.</summary>
    private const double Margin = 3;

    /// <exception cref="InvalidDataException">The data is not a readable PDF.</exception>
    public static List<PdfCode> Find(
        ReadOnlyMemory<byte> pdf,
        CancellationToken cancellationToken = default
    )
    {
        using var renderer = PdfPageRenderer.Open(pdf.ToArray());
        var result = new List<PdfCode>();
        for (var page = 1; page <= renderer.PageCount; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Without annotations: the anonymized PDF has none (and note icons look dense).
            var image = renderer.Render(page, FindDpi / 72, annotations: false);
            var found = CodeFinder.Find(image.Bgra, image.Width, image.Height, FindDpi);
            if (found.Count == 0)
            {
                continue;
            }

            var fine = renderer.Render(page, DecodeDpi / 72, annotations: false);
            foreach (var code in found)
            {
                var corners = new[]
                {
                    image.Geometry.ToPage(code.X0, code.Y0),
                    image.Geometry.ToPage(code.X1, code.Y0),
                    image.Geometry.ToPage(code.X1, code.Y1),
                    image.Geometry.ToPage(code.X0, code.Y1),
                };
                var decoded = Decode(fine, code, DecodeDpi / FindDpi);
                if (code.Coarse && decoded is null)
                {
                    continue; // Dense, but not a code that can be read (e.g. a logo).
                }

                result.Add(
                    new PdfCode(
                        page,
                        corners.Min(c => c.X) - Margin,
                        corners.Min(c => c.Y) - Margin,
                        corners.Max(c => c.X) + Margin,
                        corners.Max(c => c.Y) + Margin,
                        code.Kind,
                        decoded?.BarcodeFormat.ToString(),
                        decoded?.Text
                    )
                );
            }
        }

        return result;
    }

    /// <summary>The codes found in an image of a page, in the coordinates of the page.</summary>
    internal static List<(double X0, double Y0, double X1, double Y1)> FindOnImage(
        PdfPageImage image
    ) =>
        CodeFinder
            .Find(image.Bgra, image.Width, image.Height, FindDpi)
            .Select(code =>
            {
                var a = image.Geometry.ToPage(code.X0, code.Y0);
                var b = image.Geometry.ToPage(code.X1, code.Y1);
                return (
                    Math.Min(a.X, b.X),
                    Math.Min(a.Y, b.Y),
                    Math.Max(a.X, b.X),
                    Math.Max(a.Y, b.Y)
                );
            })
            .ToList();

    /// <summary>Decode a code from a crop of a finer image (with a white margin), if possible.</summary>
    private static Result? Decode(PdfPageImage fine, FoundCode code, double factor)
    {
        var pad = (int)Math.Round(10 * factor);
        var x0 = Math.Max(0, (int)(code.X0 * factor) - pad);
        var y0 = Math.Max(0, (int)(code.Y0 * factor) - pad);
        var x1 = Math.Min(fine.Width, (int)Math.Ceiling(code.X1 * factor) + pad);
        var y1 = Math.Min(fine.Height, (int)Math.Ceiling(code.Y1 * factor) + pad);
        var w = x1 - x0;
        var h = y1 - y0;
        if (w <= 0 || h <= 0)
        {
            return null;
        }

        var crop = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            Array.Copy(fine.Bgra, (((y0 + y) * fine.Width) + x0) * 4, crop, y * w * 4, w * 4);
        }

        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions { TryHarder = true },
        };
        try
        {
            return reader.Decode(
                new RGBLuminanceSource(crop, w, h, RGBLuminanceSource.BitmapFormat.BGRA32)
            );
        }
        catch (Exception e)
            when (e is ArgumentException or IndexOutOfRangeException or InvalidOperationException)
        {
            return null; // A damaged code: it is erased all the same.
        }
    }
}
