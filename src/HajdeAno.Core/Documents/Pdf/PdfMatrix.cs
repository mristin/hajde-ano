namespace HajdeAno.Core.Documents.Pdf;

/// <summary>An affine PDF matrix [a b c d e f]: (x, y) ↦ (a·x + c·y + e, b·x + d·y + f).</summary>
internal readonly record struct PdfMatrix(
    double A,
    double B,
    double C,
    double D,
    double E,
    double F
)
{
    public static readonly PdfMatrix Identity = new(1, 0, 0, 1, 0, 0);

    /// <summary>
    /// From the coordinates PdfPig reports for letters to PDF user space. PdfPig gives
    /// positions as the page is displayed: relative to the lower left corner of the crop
    /// box and turned by /Rotate (y up). Content streams, images and PDFium work in user
    /// space, so areas found on the letters must go through this before they meet them.
    /// </summary>
    public static PdfMatrix DisplayToUser(UglyToad.PdfPig.Content.Page page)
    {
        var crop = page.CropBox.Bounds;
        var (cx, cy, w, h) = (crop.Left, crop.Bottom, crop.Width, crop.Height);
        var rotation = ((page.Rotation.Value % 360) + 360) % 360;
        return rotation switch
        {
            90 => new PdfMatrix(0, 1, -1, 0, w + cx, cy),
            180 => new PdfMatrix(-1, 0, 0, -1, w + cx, h + cy),
            270 => new PdfMatrix(0, -1, 1, 0, cx, h + cy),
            _ => new PdfMatrix(1, 0, 0, 1, cx, cy),
        };
    }

    public static PdfMatrix FromArray(IReadOnlyList<double> v) =>
        v.Count == 6 ? new PdfMatrix(v[0], v[1], v[2], v[3], v[4], v[5]) : Identity;

    /// <summary>This transformation followed by <paramref name="then"/> (PDF: this × then).</summary>
    public PdfMatrix Then(PdfMatrix then) =>
        new(
            (A * then.A) + (B * then.C),
            (A * then.B) + (B * then.D),
            (C * then.A) + (D * then.C),
            (C * then.B) + (D * then.D),
            (E * then.A) + (F * then.C) + then.E,
            (E * then.B) + (F * then.D) + then.F
        );

    public (double X, double Y) Apply(double x, double y) =>
        ((A * x) + (C * y) + E, (B * x) + (D * y) + F);

    public double Determinant => (A * D) - (B * C);

    public PdfMatrix? Invert()
    {
        var det = Determinant;
        if (Math.Abs(det) < 1e-12)
        {
            return null;
        }

        return new PdfMatrix(
            D / det,
            -B / det,
            -C / det,
            A / det,
            ((C * F) - (D * E)) / det,
            ((B * E) - (A * F)) / det
        );
    }
}

/// <summary>
/// A rectangle in the frame of a text line: <c>x</c> along the baseline, <c>y</c>
/// perpendicular to it, both rotated by <see cref="Angle"/> from page space.
/// </summary>
internal sealed record PdfArea(int Page, double Angle, double X0, double X1, double Y0, double Y1)
{
    public (double X, double Y) ToFrame(double x, double y)
    {
        var cos = Math.Cos(Angle);
        var sin = Math.Sin(Angle);
        return ((x * cos) + (y * sin), (-x * sin) + (y * cos));
    }

    public (double X, double Y) ToPage(double x, double y)
    {
        var cos = Math.Cos(Angle);
        var sin = Math.Sin(Angle);
        return ((x * cos) - (y * sin), (x * sin) + (y * cos));
    }

    public bool Contains(double x, double y)
    {
        var (fx, fy) = ToFrame(x, y);
        return fx >= X0 && fx <= X1 && fy >= Y0 && fy <= Y1;
    }

    public IEnumerable<(double X, double Y)> Corners()
    {
        yield return ToPage(X0, Y0);
        yield return ToPage(X1, Y0);
        yield return ToPage(X1, Y1);
        yield return ToPage(X0, Y1);
    }

    public PdfArea Grow(double along, double across) =>
        this with
        {
            X0 = X0 - along,
            X1 = X1 + along,
            Y0 = Y0 - across,
            Y1 = Y1 + across,
        };
}
