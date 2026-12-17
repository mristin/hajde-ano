using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using HajdeAno.App.Controls;
using HajdeAno.Core;
using HajdeAno.Core.Documents;
using HajdeAno.Core.Documents.Pdf;

namespace HajdeAno.App.ViewModels;

/// <summary>A marked area on a page, in pixels of the drawn page.</summary>
/// <param name="Points">The corners of the area.</param>
/// <param name="Kind">The colour, as in the text.</param>
/// <param name="IsCurrent">Whether this is the occurrence that was jumped to (outlined).</param>
/// <param name="Code">The code (QR code, barcode) it marks, if any: erased in the anonymized PDF.</param>
/// <param name="Detection">The detection it marks, if any (clicking it shows the entity).</param>
public sealed record PageMark(
    IReadOnlyList<Point> Points,
    SegmentKind Kind,
    bool IsCurrent,
    Detection? Detection,
    PdfCode? Code = null
);

/// <summary>
/// A page of a PDF in a preview. It is drawn when it comes into view and released when it
/// leaves, so that long documents do not fill the memory.
/// </summary>
public sealed partial class PdfPageViewModel : ViewModelBase
{
    private readonly PdfPagesViewModel _owner;
    private int _users;

    internal PdfPageViewModel(PdfPagesViewModel owner, PdfPageGeometry geometry)
    {
        _owner = owner;
        Geometry = geometry;
    }

    public PdfPageGeometry Geometry { get; }

    public int Number => Geometry.Page;

    /// <summary>The drawn page; null until it is drawn (or after it was released).</summary>
    [ObservableProperty]
    private Bitmap? _image;

    [ObservableProperty]
    private IReadOnlyList<PageMark> _marks = [];

    /// <summary>Zoom of the pages: 0 to fit the width, else the size relative to print.</summary>
    public double Zoom => _owner.Zoom;

    internal void ZoomChanged() => OnPropertyChanged(nameof(Zoom));

    /// <summary>Called by the view when the page comes into view.</summary>
    public void Acquire()
    {
        _users++;
        if (_users == 1 && Image is null)
        {
            _owner.Draw(this);
        }
    }

    /// <summary>Called by the view when the page leaves the view.</summary>
    public void Release()
    {
        _users = Math.Max(0, _users - 1);
        if (_users == 0)
        {
            var image = Image;
            Image = null;
            image?.Dispose();
        }
    }

    internal bool IsWanted => _users > 0;

    internal void Clicked(PageMark mark) => _owner.Click(mark);

    /// <summary>A mark can be removed from its document (right-click; the original only).</summary>
    public bool CanRemoveMarks => _owner.MarkRemoveRequested is not null;

    /// <summary>
    /// What "Copy" (right-click) copies: the text of the mark, else the selected text;
    /// null if there is nothing.
    /// </summary>
    public string? TextToCopy(PageMark? mark) =>
        mark?.Code is { } code ? code.Text : mark?.Detection?.Text ?? _owner.SelectedText;

    /// <summary>Copy a text (to the clipboard, by the owner).</summary>
    public void Copy(string text) => _owner.CopyRequested?.Invoke(text);

    /// <summary>Remove the occurrence of a mark from its document.</summary>
    public void Remove(PageMark mark) => _owner.MarkRemoveRequested?.Invoke(mark);

    /// <summary>The selected text on this page (one area per line), in pixels.</summary>
    [ObservableProperty]
    private IReadOnlyList<IReadOnlyList<Point>> _selection = [];

    /// <summary>Text can be selected on this page (the original, not the anonymized PDF).</summary>
    public bool CanSelect => _owner.Text is not null;

    /// <summary>The character at (or nearest to) a point in pixels of the drawn page.</summary>
    public int? CharacterAt(Point pixel) => _owner.CharacterAt(Number, pixel);

    /// <summary>Select the characters from one to the other (both included).</summary>
    internal void Select(int anchor, int focus) => _owner.Select(anchor, focus);
}

/// <summary>The pages of a PDF, drawn with PDFium, for a preview.</summary>
public sealed class PdfPagesViewModel : IDisposable
{
    /// <summary>Pixels per point: sharp enough to read, small enough for long documents.</summary>
    public const double Scale = 1.5;

    private readonly PdfPageRenderer _renderer;
    private bool _disposed;

    private PdfPagesViewModel(PdfPageRenderer renderer, List<PdfPageGeometry> geometries)
    {
        _renderer = renderer;
        foreach (var g in geometries)
        {
            Pages.Add(new PdfPageViewModel(this, g));
        }
    }

    /// <summary>
    /// Open a PDF for previewing (reads the page geometry; call off the UI thread). Throws
    /// <see cref="InvalidDataException"/> without content if PDFium cannot read it.
    /// </summary>
    public static PdfPagesViewModel Open(byte[] pdf)
    {
        var renderer = PdfPageRenderer.Open(pdf);
        try
        {
            var geometries = Enumerable
                .Range(1, renderer.PageCount)
                .Select(p => renderer.Geometry(p, Scale))
                .ToList();
            return new PdfPagesViewModel(renderer, geometries);
        }
        catch
        {
            renderer.Dispose();
            throw;
        }
    }

    public ObservableCollection<PdfPageViewModel> Pages { get; } = [];

    /// <summary>Zoom of the pages: 0 to fit the width, else the size relative to print.</summary>
    public double Zoom
    {
        get => _zoom;
        set
        {
            if (value.Equals(_zoom))
            {
                return;
            }

            _zoom = value;
            foreach (var page in Pages)
            {
                page.ZoomChanged();
            }
        }
    }

    private double _zoom;

    /// <summary>
    /// The text of the PDF, to select in (null: no selection, e.g. the anonymized PDF,
    /// whose text differs from the one under review).
    /// </summary>
    public PdfText? Text { get; set; }

    /// <summary>Called when the user selects text on a page: start and end in the text.</summary>
    public Action<int, int>? Selected { get; set; }

    private Dictionary<int, List<(int Index, Rect Box)>>? _boxes;

    /// <summary>The boxes of the characters of each page, in pixels (made when first needed).</summary>
    private Dictionary<int, List<(int Index, Rect Box)>> Boxes()
    {
        if (_boxes is not null || Text is not { } text)
        {
            return _boxes ?? [];
        }

        var pages = Pages.ToDictionary(p => p.Number);
        _boxes = [];
        for (var i = 0; i < text.Map.Count; i++)
        {
            if (text.Map[i] is not { } glyph || !pages.TryGetValue(glyph.Page, out var page))
            {
                continue;
            }

            foreach (var quad in text.Quads(i, 1))
            {
                var corners = quad.Corners.Select(c => page.Geometry.ToPixel(c.X, c.Y)).ToList();
                var box = new Rect(
                    new Point(corners.Min(c => c.X), corners.Min(c => c.Y)),
                    new Point(corners.Max(c => c.X), corners.Max(c => c.Y))
                );
                if (!_boxes.TryGetValue(quad.Page, out var list))
                {
                    _boxes[quad.Page] = list = [];
                }

                list.Add((i, box));
            }
        }

        return _boxes;
    }

    internal int? CharacterAt(int page, Point pixel)
    {
        if (!Boxes().TryGetValue(page, out var boxes) || boxes.Count == 0)
        {
            return null;
        }

        static double Distance(Rect r, Point p)
        {
            var dx = Math.Max(0, Math.Max(r.Left - p.X, p.X - r.Right));
            var dy = Math.Max(0, Math.Max(r.Top - p.Y, p.Y - r.Bottom));
            return (dx * dx) + (dy * dy * 4); // Prefer the line under the pointer.
        }

        return boxes.MinBy(b => Distance(b.Box, pixel)).Index;
    }

    internal void Select(int anchor, int focus)
    {
        var start = Math.Min(anchor, focus);
        var end = Math.Max(anchor, focus) + 1;
        ShowSelection(start, end);
        Selected?.Invoke(start, end);
    }

    /// <summary>Show a selection on the pages (empty: none).</summary>
    public void ShowSelection(int start, int end)
    {
        _selection = (start, end);
        var byPage = Pages.ToDictionary(p => p.Number, _ => new List<IReadOnlyList<Point>>());
        if (Text is { } text && end > start)
        {
            var pages = Pages.ToDictionary(p => p.Number);
            foreach (var quad in text.Quads(start, end - start))
            {
                if (pages.TryGetValue(quad.Page, out var page))
                {
                    byPage[quad.Page]
                        .Add(
                            quad.Corners.Select(c => page.Geometry.ToPixel(c.X, c.Y))
                                .Select(c => new Point(c.X, c.Y))
                                .ToList()
                        );
                }
            }
        }

        foreach (var page in Pages)
        {
            if (byPage[page.Number].Count > 0 || page.Selection.Count > 0)
            {
                page.Selection = byPage[page.Number];
            }
        }
    }

    /// <summary>Called when the user clicks a mark on a page.</summary>
    public Action<PageMark>? MarkClicked { get; set; }

    internal void Click(PageMark mark) => MarkClicked?.Invoke(mark);

    /// <summary>Called when the user copies text from a page (right-click, "Copy").</summary>
    public Action<string>? CopyRequested { get; set; }

    private (int Start, int End) _selection;

    /// <summary>The text selected on the pages, if any.</summary>
    public string? SelectedText =>
        Text is { } text && _selection.End > _selection.Start && _selection.End <= text.Text.Length
            ? text.Text[_selection.Start.._selection.End]
            : null;

    /// <summary>Called when the user asks to remove the occurrence of a mark (right-click).</summary>
    public Action<PageMark>? MarkRemoveRequested { get; set; }

    /// <summary>
    /// Mark text on the pages: every range of a text of this PDF (or of a PDF with the same
    /// pages) gets one mark per line it spans, on its page.
    /// </summary>
    public void SetMarks(
        IEnumerable<(
            PdfText Text,
            int Start,
            int Length,
            SegmentKind Kind,
            bool IsCurrent,
            Detection? Detection
        )> ranges,
        IEnumerable<PdfCode>? codes = null
    )
    {
        var pages = Pages.ToDictionary(p => p.Number);
        var byPage = Pages.ToDictionary(p => p.Number, _ => new List<PageMark>());
        foreach (var (text, start, length, kind, isCurrent, detection) in ranges)
        {
            foreach (var quad in text.Quads(start, length))
            {
                if (pages.TryGetValue(quad.Page, out var page))
                {
                    var points = quad
                        .Corners.Select(c => page.Geometry.ToPixel(c.X, c.Y))
                        .Select(c => new Point(c.X, c.Y))
                        .ToList();
                    byPage[quad.Page].Add(new PageMark(points, kind, isCurrent, detection));
                }
            }
        }

        // Codes are erased: marked like replaced text, over their whole area.
        foreach (var code in codes ?? [])
        {
            if (pages.TryGetValue(code.Page, out var page))
            {
                var points = new[]
                {
                    (code.X0, code.Y0),
                    (code.X1, code.Y0),
                    (code.X1, code.Y1),
                    (code.X0, code.Y1),
                }
                    .Select(c => page.Geometry.ToPixel(c.Item1, c.Item2))
                    .Select(c => new Point(c.X, c.Y))
                    .ToList();
                byPage[code.Page]
                    .Add(new PageMark(points, SegmentKind.Replaced, false, null, code));
            }
        }

        foreach (var page in Pages)
        {
            // The outlined mark is drawn last, on top.
            page.Marks = byPage[page.Number].OrderBy(m => m.IsCurrent).ToList();
        }
    }

    /// <summary>Draw a page in the background and show it, if it is still wanted.</summary>
    internal void Draw(PdfPageViewModel page)
    {
        _ = Task.Run(() =>
            {
                try
                {
                    return _disposed ? null : _renderer.Render(page.Number, Scale);
                }
                catch (Exception e) when (e is InvalidDataException or ObjectDisposedException)
                {
                    return null;
                }
            })
            .ContinueWith(
                t =>
                {
                    if (t.Result is { } drawn && page.IsWanted && !_disposed)
                    {
                        page.Image = ToBitmap(drawn);
                    }
                },
                TaskScheduler.FromCurrentSynchronizationContext()
            );
    }

    private static WriteableBitmap ToBitmap(PdfPageImage image)
    {
        var bitmap = new WriteableBitmap(
            new PixelSize(image.Width, image.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul
        );
        using var buffer = bitmap.Lock();
        var stride = image.Width * 4;
        for (var row = 0; row < image.Height; row++)
        {
            Marshal.Copy(
                image.Bgra,
                row * stride,
                buffer.Address + (row * buffer.RowBytes),
                stride
            );
        }

        return bitmap;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Dispatcher.UIThread.VerifyAccess();
        foreach (var page in Pages)
        {
            var image = page.Image;
            page.Image = null;
            image?.Dispose();
        }

        _renderer.Dispose();
    }
}
