using System.Runtime.InteropServices;

namespace HajdeAno.Core.Documents.Pdf;

/// <summary>Where a page of a PDF lands in pixels when it is drawn at some scale.</summary>
public sealed class PdfPageGeometry
{
    private readonly PdfMatrix _toPixel;

    internal PdfPageGeometry(int page, int width, int height, PdfMatrix toPixel)
    {
        Page = page;
        Width = width;
        Height = height;
        _toPixel = toPixel;
    }

    /// <summary>The 1-based page number.</summary>
    public int Page { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Map PDF user space (points, y up) of the page to pixels (y down).</summary>
    public (double X, double Y) ToPixel(double x, double y) => _toPixel.Apply(x, y);

    /// <summary>The point of the page (user space) at a pixel.</summary>
    public (double X, double Y) ToPage(double x, double y) =>
        (_toPixel.Invert() ?? PdfMatrix.Identity).Apply(x, y);
}

/// <summary>A page of a PDF drawn into pixels (BGRA, premultiplied, rows top to bottom).</summary>
public sealed class PdfPageImage(PdfPageGeometry geometry, byte[] bgra)
{
    public PdfPageGeometry Geometry { get; } = geometry;

    public int Page => Geometry.Page;

    public int Width => Geometry.Width;

    public int Height => Geometry.Height;

    public byte[] Bgra { get; } = bgra;

    public (double X, double Y) ToPixel(double x, double y) => Geometry.ToPixel(x, y);
}

/// <summary>
/// Draws the pages of a PDF with PDFium (as shown, i.e. with crop box and rotation), for the
/// previews of the application. Works in memory only: the PDF is never written to a file.
/// PDFium is not thread-safe, so all calls go through one lock.
/// </summary>
public sealed partial class PdfPageRenderer : IDisposable
{
    private static readonly Lock Gate = new();
    private static bool _initialized;

    private readonly IntPtr _data;
    private IntPtr _document;

    private PdfPageRenderer(IntPtr data, IntPtr document, int pageCount)
    {
        _data = data;
        _document = document;
        PageCount = pageCount;
    }

    public int PageCount { get; }

    /// <summary>
    /// Open a PDF for drawing. Throws <see cref="InvalidDataException"/> (without any
    /// content of the PDF in the message) if PDFium cannot read it.
    /// </summary>
    public static PdfPageRenderer Open(byte[] pdf)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        lock (Gate)
        {
            if (!_initialized)
            {
                FPDF_InitLibrary();
                _initialized = true;
            }

            // PDFium reads from the buffer as long as the document is open.
            var data = Marshal.AllocHGlobal(Math.Max(1, pdf.Length));
            Marshal.Copy(pdf, 0, data, pdf.Length);
            var document = FPDF_LoadMemDocument64(data, (nuint)pdf.Length, null);
            if (document == IntPtr.Zero)
            {
                var error = FPDF_GetLastError();
                Marshal.FreeHGlobal(data);
                throw new InvalidDataException(
                    error == 4
                        ? "The PDF is protected by a password."
                        : $"The PDF cannot be drawn (PDFium error {error})."
                );
            }

            return new PdfPageRenderer(data, document, FPDF_GetPageCount(document));
        }
    }

    /// <summary>Size of the page as shown (after rotation), in points.</summary>
    public (double Width, double Height) PageSize(int page)
    {
        lock (Gate)
        {
            var handle = LoadPage(page);
            try
            {
                return (FPDF_GetPageWidthF(handle), FPDF_GetPageHeightF(handle));
            }
            finally
            {
                FPDF_ClosePage(handle);
            }
        }
    }

    /// <summary>Where the page (1-based) lands in pixels at <paramref name="scale"/> pixels per point.</summary>
    public PdfPageGeometry Geometry(int page, double scale)
    {
        lock (Gate)
        {
            var handle = LoadPage(page);
            try
            {
                return Geometry(handle, page, scale);
            }
            finally
            {
                FPDF_ClosePage(handle);
            }
        }
    }

    private static PdfPageGeometry Geometry(IntPtr handle, int page, double scale)
    {
        var width = Math.Clamp((int)Math.Round(FPDF_GetPageWidthF(handle) * scale), 1, 10_000);
        var height = Math.Clamp((int)Math.Round(FPDF_GetPageHeightF(handle) * scale), 1, 10_000);
        return new PdfPageGeometry(page, width, height, ToPixel(handle, width, height));
    }

    /// <summary>
    /// Draw the page (1-based) at <paramref name="scale"/> pixels per point; with
    /// <paramref name="annotations"/>, also its annotations (notes, stamps, form fields).
    /// </summary>
    public PdfPageImage Render(int page, double scale, bool annotations = true)
    {
        lock (Gate)
        {
            var handle = LoadPage(page);
            try
            {
                var geometry = Geometry(handle, page, scale);
                var (width, height) = (geometry.Width, geometry.Height);
                var stride = width * 4;
                var pixels = new byte[stride * height];
                var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                try
                {
                    var bitmap = FPDFBitmap_CreateEx(
                        width,
                        height,
                        BitmapBgra,
                        pin.AddrOfPinnedObject(),
                        stride
                    );
                    if (bitmap == IntPtr.Zero)
                    {
                        throw new InvalidDataException("The page cannot be drawn (out of memory).");
                    }

                    try
                    {
                        FPDFBitmap_FillRect(bitmap, 0, 0, width, height, 0xFFFFFFFF);
                        FPDF_RenderPageBitmap(
                            bitmap,
                            handle,
                            0,
                            0,
                            width,
                            height,
                            0,
                            annotations ? RenderAnnotations : 0
                        );
                    }
                    finally
                    {
                        FPDFBitmap_Destroy(bitmap);
                    }
                }
                finally
                {
                    pin.Free();
                }

                return new PdfPageImage(geometry, pixels);
            }
            finally
            {
                FPDF_ClosePage(handle);
            }
        }
    }

    /// <summary>
    /// The affine map from page space to pixels, measured with PDFium itself (so that crop
    /// box, rotation and user unit are handled exactly as in the drawing). PDFium returns
    /// whole pixels; a 100 times larger device gives sub-pixel precision.
    /// </summary>
    private static PdfMatrix ToPixel(IntPtr page, int width, int height)
    {
        const int Fine = 100;
        const double Step = 1000;
        (double X, double Y) Map(double x, double y)
        {
            if (
                !FPDF_PageToDevice(
                    page,
                    0,
                    0,
                    width * Fine,
                    height * Fine,
                    0,
                    x,
                    y,
                    out var dx,
                    out var dy
                )
            )
            {
                throw new InvalidDataException("The page geometry cannot be computed.");
            }

            return (dx / (double)Fine, dy / (double)Fine);
        }

        var origin = Map(0, 0);
        var xAxis = Map(Step, 0);
        var yAxis = Map(0, Step);
        return new PdfMatrix(
            (xAxis.X - origin.X) / Step,
            (xAxis.Y - origin.Y) / Step,
            (yAxis.X - origin.X) / Step,
            (yAxis.Y - origin.Y) / Step,
            origin.X,
            origin.Y
        );
    }

    private IntPtr LoadPage(int page)
    {
        ObjectDisposedException.ThrowIf(_document == IntPtr.Zero, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(page, PageCount);
        var handle = FPDF_LoadPage(_document, page - 1);
        return handle == IntPtr.Zero
            ? throw new InvalidDataException($"Page {page} of the PDF cannot be drawn.")
            : handle;
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_document == IntPtr.Zero)
            {
                return;
            }

            FPDF_CloseDocument(_document);
            _document = IntPtr.Zero;
            Marshal.FreeHGlobal(_data);
        }
    }

    private const int BitmapBgra = 4;
    private const int RenderAnnotations = 0x01;
    private const string Library = "pdfium";

    [LibraryImport(Library)]
    private static partial void FPDF_InitLibrary();

    [LibraryImport(Library)]
    private static partial uint FPDF_GetLastError();

    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr FPDF_LoadMemDocument64(IntPtr data, nuint size, string? password);

    [LibraryImport(Library)]
    private static partial void FPDF_CloseDocument(IntPtr document);

    [LibraryImport(Library)]
    private static partial int FPDF_GetPageCount(IntPtr document);

    [LibraryImport(Library)]
    private static partial IntPtr FPDF_LoadPage(IntPtr document, int index);

    [LibraryImport(Library)]
    private static partial void FPDF_ClosePage(IntPtr page);

    [LibraryImport(Library)]
    private static partial float FPDF_GetPageWidthF(IntPtr page);

    [LibraryImport(Library)]
    private static partial float FPDF_GetPageHeightF(IntPtr page);

    [LibraryImport(Library)]
    private static partial IntPtr FPDFBitmap_CreateEx(
        int width,
        int height,
        int format,
        IntPtr buffer,
        int stride
    );

    [LibraryImport(Library)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FPDFBitmap_FillRect(
        IntPtr bitmap,
        int left,
        int top,
        int width,
        int height,
        uint color
    );

    [LibraryImport(Library)]
    private static partial void FPDFBitmap_Destroy(IntPtr bitmap);

    [LibraryImport(Library)]
    private static partial void FPDF_RenderPageBitmap(
        IntPtr bitmap,
        IntPtr page,
        int startX,
        int startY,
        int sizeX,
        int sizeY,
        int rotate,
        int flags
    );

    [LibraryImport(Library)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FPDF_PageToDevice(
        IntPtr page,
        int startX,
        int startY,
        int sizeX,
        int sizeY,
        int rotate,
        double pageX,
        double pageY,
        out int deviceX,
        out int deviceY
    );
}
