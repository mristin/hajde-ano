using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HajdeAno.App.Controls;
using HajdeAno.App.ViewModels;

namespace HajdeAno.App.Views;

public partial class ReviewView : UserControl
{
    private ReviewViewModel? _review;

    public ReviewView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_review is not null)
        {
            _review.OccurrenceShown -= OnOccurrenceShown;
        }

        if (_review is not null)
        {
            _review.PropertyChanged -= OnReviewChanged;
        }

        _review = DataContext as ReviewViewModel;
        if (_review is not null)
        {
            _review.OccurrenceShown += OnOccurrenceShown;
            _review.PropertyChanged += OnReviewChanged;
        }
    }

    /// <summary>Explain why copying is not possible when the disabled button is clicked.</summary>
    private void OnCopyAreaPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is ReviewViewModel review && !review.CopyCommand.CanExecute(null))
        {
            review.ExplainWhyCopyIsDisabled();
            e.Handled = true;
        }
    }

    /// <summary>Double-clicking an entity shows its first occurrence (not on its buttons or lists).</summary>
    private void OnEntityDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is not Visual source)
        {
            return;
        }

        foreach (var visual in source.GetSelfAndVisualAncestors())
        {
            if (visual is Button or ComboBox or ComboBoxItem or Popup)
            {
                return;
            }

            if (visual is ListBoxItem { DataContext: DetectionGroupViewModel group })
            {
                group.ShowFirstCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }
    }

    /// <summary>Keep the entity selected in the list (e.g. after clicking a mark) in view.</summary>
    private void OnReviewChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (
            e.PropertyName == nameof(ReviewViewModel.SelectedGroup)
            && _review?.SelectedGroup is { } group
        )
        {
            EntityList.ScrollIntoView(group);
        }
    }

    private void OnOccurrenceShown(object? sender, OccurrenceEventArgs e)
    {
        // The text may just have changed (another document): wait for the layout.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (_review?.ShowPdfPages == true && e.Page is { } page)
                {
                    RevealPage(OriginalPages, page);
                    RevealPage(AnonymizedPages, page);
                    return;
                }

                Reveal(OriginalText, e.Start, e.End);
                AnonymizedText.SelectionStart = e.AnonymizedStart;
                AnonymizedText.SelectionEnd = e.AnonymizedEnd;
                Reveal(AnonymizedText, e.AnonymizedStart, e.AnonymizedEnd);
            },
            DispatcherPriority.Loaded
        );
    }

    /// <summary>Scroll the pages to the outlined mark on the page (1-based).</summary>
    private static void RevealPage(ItemsControl pages, int page)
    {
        if (page < 1 || page > pages.ItemCount)
        {
            return;
        }

        // The pages are virtualized: bring the page in first, then its mark.
        pages.ScrollIntoView(page - 1);
        Dispatcher.UIThread.Post(
            () =>
            {
                if (pages.ContainerFromIndex(page - 1) is not Control container)
                {
                    return;
                }

                var view = container
                    .GetSelfAndVisualDescendants()
                    .OfType<PdfPageView>()
                    .FirstOrDefault();
                if (view?.RevealCurrent() != true)
                {
                    container.BringIntoView();
                }
            },
            DispatcherPriority.Loaded
        );
    }

    /// <summary>Scroll the text so that the range is in view, with some lines around it.</summary>
    private static void Reveal(HighlightedTextBlock block, int start, int end)
    {
        // The text is held as runs (Inlines), so Text is empty: count the segments.
        var length = block.Segments?.Sum(s => s.Text.Length) ?? 0;
        if (start < 0 || end > length || end < start)
        {
            return;
        }

        var rects = block.TextLayout.HitTestTextRange(start, end - start).ToList();
        if (rects.Count == 0)
        {
            return;
        }

        var rect = rects.Aggregate((a, b) => a.Union(b));
        var margin = rect.Height * 3;
        block.BringIntoView(
            new Rect(
                rect.X + block.Padding.Left,
                rect.Y + block.Padding.Top - margin,
                Math.Max(1, rect.Width),
                rect.Height + (2 * margin)
            )
        );
    }
}
