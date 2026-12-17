using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using HajdeAno.App.ViewModels;

namespace HajdeAno.App.Controls;

/// <summary>
/// Shows a page of a PDF (see <see cref="PdfPageViewModel"/>) as wide as there is room,
/// with its marks on top. The page is drawn when the control is shown and released when it
/// is removed (e.g. scrolled out of a virtualizing list).
/// </summary>
public sealed class PdfPageView : Control
{
    private static readonly IBrush Paper = Brushes.White;

    // Immutable: a mutable brush or pen belongs to the thread that first used it.
    private static readonly IPen Edge = new ImmutablePen(
        new ImmutableSolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)),
        1
    );

    private PdfPageViewModel? _page;

    public PdfPageView()
    {
        Cursor = new Cursor(StandardCursorType.Arrow);
    }

    private PdfPageViewModel? Page => DataContext as PdfPageViewModel;

    /// <summary>Pixels of the drawn page per device-independent pixel of this control.</summary>
    private double Zoom => Page is { } p && Bounds.Width > 0 ? Bounds.Width / p.Geometry.Width : 1;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Swap(IsAttached ? Page : null);
        InvalidateMeasure();
        InvalidateVisual();
    }

    private bool IsAttached { get; set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        IsAttached = true;
        Swap(Page);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        IsAttached = false;
        Swap(null);
    }

    /// <summary>Hold the page that is shown (so it is drawn) and let go of the previous one.</summary>
    private void Swap(PdfPageViewModel? page)
    {
        if (ReferenceEquals(page, _page))
        {
            return;
        }

        if (_page is not null)
        {
            _page.PropertyChanged -= OnPageChanged;
            _page.Release();
        }

        _page = page;
        if (_page is not null)
        {
            _page.PropertyChanged += OnPageChanged;
            _page.Acquire();
        }
    }

    private void OnPageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PdfPageViewModel.Zoom))
        {
            InvalidateMeasure();
        }

        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Page is not { } page)
        {
            return default;
        }

        // Zoomed: the size relative to print (points to device-independent pixels);
        // otherwise as wide as there is room.
        var print = page.Geometry.Width / PdfPagesViewModel.Scale * 96 / 72;
        var width =
            page.Zoom > 0 ? print * page.Zoom
            : double.IsInfinity(availableSize.Width) ? print
            : availableSize.Width;
        return new Size(width, width * page.Geometry.Height / page.Geometry.Width);
    }

    public override void Render(DrawingContext context)
    {
        if (Page is not { } page)
        {
            return;
        }

        var bounds = new Rect(Bounds.Size);
        context.DrawRectangle(Paper, Edge, bounds);
        if (page.Image is { } image)
        {
            context.DrawImage(image, new Rect(image.Size), bounds);
        }

        var zoom = Zoom;
        foreach (var mark in page.Marks)
        {
            var geometry = Polygon(mark.Points, zoom);
            context.DrawGeometry(
                HighlightBrushes.For(mark.Kind),
                mark.IsCurrent ? HighlightBrushes.Current
                    : mark.Kind == SegmentKind.Rejected ? HighlightBrushes.Kept
                    : null,
                geometry
            );
        }

        foreach (var area in page.Selection)
        {
            context.DrawGeometry(HighlightBrushes.Selection, null, Polygon(area, zoom));
        }
    }

    private static StreamGeometry Polygon(IReadOnlyList<Point> points, double zoom)
    {
        var geometry = new StreamGeometry();
        using var g = geometry.Open();
        g.BeginFigure(points[0] * zoom, true);
        foreach (var p in points.Skip(1))
        {
            g.LineTo(p * zoom);
        }

        g.EndFigure(true);
        return geometry;
    }

    /// <summary>The mark under the pointer, if any.</summary>
    private PageMark? MarkAt(Point point)
    {
        if (Page is not { } page)
        {
            return null;
        }

        var zoom = Zoom;
        return page
            .Marks.Where(m => m.Detection is not null || m.Code is not null)
            .LastOrDefault(m => Polygon(m.Points, zoom).FillContains(point));
    }

    // Pressing starts a selection; dragging selects text (on the original); releasing
    // without dragging on a mark shows its entity.
    private Point? _pressedAt;
    private int? _anchor;
    private bool _dragging;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        if (_pressedAt is { } start && Page is { } page)
        {
            var moved = point - start;
            _dragging |= Math.Abs(moved.X) + Math.Abs(moved.Y) > 4;
            if (_dragging && _anchor is { } anchor && page.CharacterAt(point / Zoom) is { } focus)
            {
                page.Select(anchor, focus);
            }

            e.Handled = true;
            return;
        }

        Cursor = new Cursor(
            MarkAt(point) is not null ? StandardCursorType.Hand
            : Page?.CanSelect == true ? StandardCursorType.Ibeam
            : StandardCursorType.Arrow
        );
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Page is not { } page)
        {
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed)
        {
            if (ShowMenu(page, MarkAt(e.GetPosition(this))))
            {
                e.Handled = true;
            }

            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var point = e.GetPosition(this);
        _pressedAt = point;
        _dragging = false;
        _anchor = page.CanSelect ? page.CharacterAt(point / Zoom) : null;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_pressedAt is null)
        {
            return;
        }

        var point = e.GetPosition(this);
        if (!_dragging && MarkAt(point) is { } mark && Page is { } page)
        {
            page.Clicked(mark);
        }

        _pressedAt = null;
        _anchor = null;
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    /// <summary>
    /// The menu of a right-click: copy the marked (or selected) text; remove the marked
    /// occurrence from its document. Not shown if neither is possible.
    /// </summary>
    private bool ShowMenu(PdfPageViewModel page, PageMark? mark)
    {
        var text = page.TextToCopy(mark);
        var canRemove =
            (mark?.Detection is not null || mark?.Code is not null) && page.CanRemoveMarks;
        if (text is null && !canRemove)
        {
            return false;
        }

        var copy = new MenuItem { Header = "Copy", IsEnabled = text is not null };
        if (mark?.Code is { Text: null })
        {
            ToolTip.SetTip(copy, "The code cannot be read; it is erased all the same");
        }
        copy.Click += (_, _) => page.Copy(text!);
        var remove = new MenuItem { Header = "Remove", IsEnabled = canRemove };
        ToolTip.SetTip(
            remove,
            mark?.Code is not null
                ? "Leave this code in the PDF: it is not erased"
                : "Remove this occurrence only: it stays as it is here"
        );
        remove.Click += (_, _) => page.Remove(mark!);

        // Set while it is open only: a right-click elsewhere must not offer it.
        var menu = new ContextMenu { ItemsSource = new[] { copy, remove } };
        menu.Closed += (_, _) =>
        {
            if (ContextMenu == menu)
            {
                ContextMenu = null;
            }
        };
        ContextMenu = menu;
        menu.Open(this);
        return true;
    }

    /// <summary>Scroll so that the outlined mark is in view, with some room around it.</summary>
    public bool RevealCurrent()
    {
        if (Page?.Marks.LastOrDefault(m => m.IsCurrent) is not { } mark)
        {
            return false;
        }

        var zoom = Zoom;
        var xs = mark.Points.Select(p => p.X * zoom).ToList();
        var ys = mark.Points.Select(p => p.Y * zoom).ToList();
        var height = ys.Max() - ys.Min();
        var margin = Math.Max(40, height * 4);
        this.BringIntoView(
            new Rect(
                xs.Min(),
                ys.Min() - margin,
                Math.Max(1, xs.Max() - xs.Min()),
                height + (2 * margin)
            )
        );
        return true;
    }
}
