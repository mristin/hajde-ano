using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;

namespace HajdeAno.App.Controls;

/// <summary>
/// A selectable text block that renders <see cref="TextSegment"/>s with highlighting.
/// The concatenated segment texts are exactly the underlying text, so selection offsets map
/// one-to-one to offsets in the document.
/// </summary>
public sealed class HighlightedTextBlock : SelectableTextBlock
{
    public static readonly StyledProperty<IReadOnlyList<TextSegment>?> SegmentsProperty =
        AvaloniaProperty.Register<HighlightedTextBlock, IReadOnlyList<TextSegment>?>(
            nameof(Segments)
        );

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    public IReadOnlyList<TextSegment>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    /// <summary>
    /// Keep the selection when the focus moves elsewhere. SelectableTextBlock clears it,
    /// but the user selects text here and then clicks a button (or picks a category),
    /// which takes the focus; the selection must survive until the command runs.
    /// </summary>
    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        var (start, end) = (SelectionStart, SelectionEnd);
        base.OnLostFocus(e);
        SelectionStart = start;
        SelectionEnd = end;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SegmentsProperty)
        {
            Rebuild();
        }
    }

    private void Rebuild()
    {
        var inlines = new InlineCollection();
        foreach (var s in Segments ?? [])
        {
            var run = new Run(s.Text);
            switch (s.Kind)
            {
                case SegmentKind.Replaced:
                    run.Background = HighlightBrushes.Replaced;
                    break;
                case SegmentKind.Review:
                    run.Background = HighlightBrushes.Review;
                    run.FontWeight = FontWeight.SemiBold;
                    break;
                case SegmentKind.Rejected:
                    // Kept in clear: no fill, only underlined so that it can be found.
                    // A new one each time: the shared static one belongs to the first UI
                    // thread that used it (a problem with several UI threads, as in tests).
                    run.TextDecorations =
                    [
                        new Avalonia.Media.TextDecoration
                        {
                            Location = Avalonia.Media.TextDecorationLocation.Underline,
                        },
                    ];
                    break;
                case SegmentKind.Placeholder:
                    run.Background = HighlightBrushes.Placeholder;
                    run.FontWeight = FontWeight.SemiBold;
                    break;
                case SegmentKind.Problem:
                    run.Background = HighlightBrushes.Problem;
                    break;
                default:
                    break;
            }

            inlines.Add(run);
        }

        Inlines = inlines;
    }
}
