using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace HajdeAno.App.Controls;

/// <summary>The colours of highlighted text, the same in the text and on PDF pages.</summary>
public static class HighlightBrushes
{
    public static readonly IBrush Replaced = new ImmutableSolidColorBrush(
        Color.FromArgb(0x55, 0x2E, 0xA0, 0x43)
    );

    public static readonly IBrush Review = new ImmutableSolidColorBrush(
        Color.FromArgb(0x88, 0xF5, 0xA6, 0x23)
    );

    /// <summary>Kept in clear: no fill (it stays as it is), only a thin dashed outline on pages.</summary>
    public static readonly IPen Kept = new ImmutablePen(
        new ImmutableSolidColorBrush(Color.FromArgb(0xAA, 0x6B, 0x72, 0x80)),
        1,
        new ImmutableDashStyle([3, 2], 0)
    );

    public static readonly IBrush Placeholder = new ImmutableSolidColorBrush(
        Color.FromArgb(0x55, 0x3B, 0x82, 0xF6)
    );

    public static readonly IBrush Problem = new ImmutableSolidColorBrush(
        Color.FromArgb(0x77, 0xEF, 0x44, 0x44)
    );

    /// <summary>Text selected on a page (to anonymize it by hand).</summary>
    public static readonly IBrush Selection = new ImmutableSolidColorBrush(
        Color.FromArgb(0x66, 0x60, 0xA5, 0xFA)
    );

    /// <summary>Outline of the occurrence that was jumped to.</summary>
    public static readonly IPen Current = new ImmutablePen(
        new ImmutableSolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8)),
        2.5
    );

    public static IBrush? For(SegmentKind kind) =>
        kind switch
        {
            SegmentKind.Replaced => Replaced,
            SegmentKind.Review => Review,
            SegmentKind.Placeholder => Placeholder,
            SegmentKind.Problem => Problem,
            _ => null,
        };
}
