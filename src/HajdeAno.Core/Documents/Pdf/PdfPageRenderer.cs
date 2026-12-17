using System.Runtime.InteropServices;

namespace HajdeAno.Core.Documents.Pdf;

/// <summary>A page of a PDF drawn into pixels (BGRA, premultiplied, rows top to bottom).</summary>
public sealed class PdfPageImage
{
    private readonly PdfMatrix _toPixel;

    internal PdfPageImage(int page, int width, int height, byte[] bgra, PdfMatrix toPixel)
    {
        Page = page;
        Width = width;
        Height = height;
        Bgra = bgra;
        _toPixel = toPixel;
    }

    /// <summary>The 1-based page number.</summary>
    public int Page { get; }

    public int Width { get; }

    public int Height { get; }

    public byte[] Bgra { get; }

    /// <summary>Map PDF user space (points, y up) of the page to pixels of the image.</summary>
    public (double X, double Y) ToPixel(double x, double y) => _toPixel.Apply(x, y);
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

    /// <summary>Draw the page (1-based) at <paramref name="scale"/> pixels per point.</summary>
    public PdfPageImage Render(int page, double scale)
    {
        lock (Gate)
        {
            var handle = LoadPage(page);
            try
            {
                var width = Math.Clamp(
                    (int)Math.Round(FPDF_GetPageWidthF(handle) * scale),
                    1,
                    10_000
                );
                var height = Math.Clamp(
                    (int)Math.Round(FPDF_GetPageHeightF(handle) * scale),
                    1,
                    10_000
                );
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
                            RenderAnnotations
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

                return new PdfPageImage(
                    page,
                    width,
                    height,
                    pixels,
                    ToPixel(handle, width, height)
                );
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
