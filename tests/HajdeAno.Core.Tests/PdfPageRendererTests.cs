using HajdeAno.Core.Documents;
using HajdeAno.Core.Documents.Pdf;
using static HajdeAno.Core.Tests.PdfBuilder;

namespace HajdeAno.Core.Tests;

/// <summary>
/// The previews draw PDF pages with PDFium and mark detected text on them: the marks must
/// sit exactly on the text, whatever the crop box and the rotation of the page.
/// </summary>
public sealed class PdfPageRendererTests
{
    private const string Line = "Frau Zora Blumenthal";

    /// <summary>Share of dark pixels in the pixel box around the corners.</summary>
    private static double Ink(PdfPageImage image, IEnumerable<(double X, double Y)> corners)
    {
        var points = corners.ToList();
        var x0 = Math.Clamp((int)Math.Floor(points.Min(p => p.X)), 0, image.Width);
        var x1 = Math.Clamp((int)Math.Ceiling(points.Max(p => p.X)), 0, image.Width);
        var y0 = Math.Clamp((int)Math.Floor(points.Min(p => p.Y)), 0, image.Height);
        var y1 = Math.Clamp((int)Math.Ceiling(points.Max(p => p.Y)), 0, image.Height);
        Assert.True(x1 > x0 && y1 > y0, "The box must lie on the page");
        var dark = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var i = ((y * image.Width) + x) * 4;
                if (image.Bgra[i] + image.Bgra[i + 1] + image.Bgra[i + 2] < 3 * 128)
                {
                    dark++;
                }
            }
        }

        return dark / (double)((x1 - x0) * (y1 - y0));
    }

    public static TheoryData<string, double, double> Geometries =>
        new()
        {
            { "", 595, 842 },
            { "/CropBox [40 500 400 760]", 360, 260 },
            { "/Rotate 90", 842, 595 },
            { "/Rotate 180 /CropBox [40 500 400 760]", 360, 260 },
            { "/Rotate 270 /CropBox [40 500 400 760]", 260, 360 },
        };

    [Theory]
    [MemberData(nameof(Geometries))]
    public void Marks_sit_on_the_text(string pageExtra, double shownWidth, double shownHeight)
    {
        var pdf = Document("x", ($"BT /F1 14 Tf 72 700 Td ({Line}) Tj ET", pageExtra));
        var text = PdfTextReader.Read(pdf);
        Assert.Equal(Line, text.Text);

        using var renderer = PdfPageRenderer.Open(pdf);
        Assert.Equal(1, renderer.PageCount);
        var image = renderer.Render(1, 2);

        var start = Line.IndexOf("Blumenthal", StringComparison.Ordinal);
        var quad = Assert.Single(text.Quads(start, "Blumenthal".Length));
        Assert.Equal(1, quad.Page);
        var onText = quad.Corners.Select(c => image.ToPixel(c.X, c.Y)).ToList();
        Assert.True(Ink(image, onText) > 0.1, $"No ink under the mark ({pageExtra})");

        // The same box three lines above the text is empty.
        var above = quad.Corners.Select(c => image.ToPixel(c.X, c.Y + 45)).ToList();
        Assert.Equal(0, Ink(image, above));

        // The page is drawn as displayed: cropped, and turned by /Rotate.
        var (width, height) = renderer.PageSize(1);
        Assert.Equal(shownWidth, width, 0.01);
        Assert.Equal(shownHeight, height, 0.01);
        Assert.Equal((int)Math.Round(shownWidth * 2), image.Width);
    }

    [Fact]
    public void A_mark_spans_all_lines_of_a_name_broken_over_two_lines()
    {
        var pdf = Document(
            "x",
            "BT /F1 12 Tf 72 700 Td (Frau Zora) Tj 0 -16 Td (Blumenthal kommt) Tj ET"
        );
        var text = PdfTextReader.Read(pdf);
        Assert.Equal("Frau Zora\nBlumenthal kommt", text.Text);

        var quads = text.Quads(
            text.Text.IndexOf("Zora", StringComparison.Ordinal),
            "Zora\nBlumenthal".Length
        );

        Assert.Equal(2, quads.Count);
        Assert.True(quads[0].Corners.Min(c => c.Y) > quads[1].Corners.Max(c => c.Y) - 1);
    }

    [Fact]
    public void Rejects_data_that_is_not_a_pdf()
    {
        var e = Assert.Throws<InvalidDataException>(() =>
            PdfPageRenderer.Open("Zora Blumenthal"u8.ToArray())
        );
        Assert.DoesNotContain("Blumenthal", e.Message, StringComparison.Ordinal);
    }
}
