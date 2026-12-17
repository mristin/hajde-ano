using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HajdeAno.App.Controls;
using HajdeAno.App.Services;
using HajdeAno.App.ViewModels;
using HajdeAno.App.Views;
using HajdeAno.Core.Llm;

namespace HajdeAno.App.Tests;

/// <summary>
/// End-to-end: a PDF is shown as pages, with the detections marked on the original and
/// the anonymized PDF next to it.
/// </summary>
public sealed class PdfPreviewTests : IDisposable
{
    private const string Name = "Zora Blumenthal";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "hajde-ano-e2e-" + Guid.NewGuid().ToString("N")
    );

    public PdfPreviewTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FindsTheName : IEntityExtractor
    {
        public int MaxChunkChars => 4000;

        public Task<string> ExtractRawAsync(
            string text,
            IProgress<InferenceProgress>? progress,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                text.Contains(Name, StringComparison.Ordinal)
                    ? $$"""[{"text": "{{Name}}", "type": "PERSON"}]"""
                    : "[]"
            );
    }

    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            window.UpdateLayout();
        }
    }

    /// <summary>Let background work (drawing pages) finish until the condition holds.</summary>
    private static async Task Until(Window window, Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(20);
            Settle(window);
        }

        Assert.True(condition(), "Timed out");
    }

    private static IEnumerable<PdfPageView> Pages(Window window, string list) =>
        window
            .GetVisualDescendants()
            .OfType<ItemsControl>()
            .Single(c => c.Name == list)
            .GetVisualDescendants()
            .OfType<PdfPageView>()
            .Where(v => v.IsEffectivelyVisible);

    [Fact]
    public async Task Pdf_pages_are_shown_with_marks_and_the_anonymized_pdf()
    {
        var pdfPath = Path.Combine(_root, "brief.pdf");
        File.WriteAllBytes(
            pdfPath,
            TestPdfs.Pages(
                ["Seite eins ohne Namen."],
                ["Seite zwei ohne Namen."],
                ["Seite drei.", $"Frau {Name} bestreitet die Rechnung."]
            )
        );

        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var services = new AppServices(Path.Combine(_root, "data"))
                {
                    ExtractorOverride = new FindsTheName(),
                };
                var window = new MainWindow { Width = 1400, Height = 900 };
                var ui = new FakeUi(pdfPath);
                var main = new MainWindowViewModel(services, ui);
                window.DataContext = main;
                window.Show();
                var workspace = await TestSession.OpenAsync(main, Path.Combine(_root, "session"));
                workspace.NewCaseName = "Vorschau";
                workspace.CreateCaseCommand.Execute(null);

                // Input: the PDF is shown as pages.
                var input = workspace.Input;
                await input.OpenFileCommand.ExecuteAsync(null);
                Settle(window);
                await Until(window, () =>
                    input.SelectedDocument!.Pages!.Pages[0].Image is not null
                );
                Assert.True(input.ShowPdfPages);
                Assert.Equal(3, input.SelectedDocument!.Pages!.Pages.Count);
                input.ShowAsText = true;
                Assert.True(input.ShowTextBox);
                input.ShowPages = true;

                await input.DetectCommand.ExecuteAsync(null);
                Settle(window);
                var review = workspace.Review;
                Assert.True(review.ShowPdfPages);
                await review.UpdateAnonymizedPdfAsync();
                Assert.Null(review.AnonymizedPdfStatus);
                Settle(window);

                // The first page is drawn; the name is marked on page 3 only.
                var original = review.OriginalPages!;
                await Until(window, () => original.Pages[0].Image is not null);
                Assert.Empty(original.Pages[0].Marks);
                var mark = Assert.Single(original.Pages[2].Marks);
                Assert.False(mark.IsCurrent);
                Assert.All(mark.Points, p =>
                {
                    Assert.InRange(p.X, 0, original.Pages[2].Geometry.Width);
                    Assert.InRange(p.Y, 0, original.Pages[2].Geometry.Height);
                });

                // The anonymized PDF has the placeholder, marked, at the same place.
                var anonymized = review.AnonymizedPages!;
                var placeholder = Assert.Single(anonymized.Pages[2].Marks);
                Assert.Equal(mark.Points[0].X, placeholder.Points[0].X, 1);
                Assert.Equal(mark.Points[0].Y, placeholder.Points[0].Y, 1);

                // Zooming makes the pages larger than the column (it scrolls sideways).
                var fit = Pages(window, "OriginalPages").First().Bounds.Width;
                review.PageZoom = ReviewViewModel.ZoomOptions.Single(z => z.Factor == 1.5);
                Settle(window);
                var zoomed = Pages(window, "OriginalPages").First().Bounds.Width;
                Assert.Equal(595 * 1.5 * 96 / 72, zoomed, 1);
                Assert.True(zoomed > fit);

                // Showing the entity scrolls to page 3 and outlines the occurrence.
                var scroller = window
                    .GetVisualDescendants()
                    .OfType<ItemsControl>()
                    .Single(c => c.Name == "OriginalPages")
                    .FindAncestorOfType<ScrollViewer>()!;
                Assert.Equal(0, scroller.Offset.Y);
                var group = Assert.Single(review.Groups);
                group.ShowFirstCommand.Execute(null);
                await Until(window, () => scroller.Offset.Y > 0);
                Assert.True(Assert.Single(original.Pages[2].Marks).IsCurrent);
                await Until(window, () =>
                    original.Pages[2].Image is not null && anonymized.Pages[2].Image is not null
                );
                Assert.Contains(anonymized.Pages[2].Marks, m => m.IsCurrent);

                // Clicking the mark on the page selects its entity in the list.
                review.SelectedGroup = null;
                await Until(window, () =>
                    Pages(window, "OriginalPages").Any(v => v.DataContext == original.Pages[2])
                );
                var view = Pages(window, "OriginalPages")
                    .Single(v => v.DataContext == original.Pages[2]);
                var zoom = view.Bounds.Width / original.Pages[2].Geometry.Width;
                var center = new Point(
                    mark.Points.Average(p => p.X) * zoom,
                    mark.Points.Average(p => p.Y) * zoom
                );
                var at = view.TranslatePoint(center, window)!.Value;
                window.MouseMove(at);
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                Settle(window);
                Assert.Same(group, review.SelectedGroup);

                // Dragging over a word on the page (even not to its very end) selects the
                // whole word in the text, shown on the page; "Anonymize selection" then
                // anonymizes it like a detection.
                var pdfText = review.SelectedDocument!.PdfText!;
                // Fit the page into the column (zoomed, the word may be outside of it), and
                // find the view again: scrolling may have given it another page.
                review.PageZoom = ReviewViewModel.ZoomOptions[0];
                Settle(window);
                view = Pages(window, "OriginalPages")
                    .Single(v => v.DataContext == original.Pages[2]);
                zoom = view.Bounds.Width / original.Pages[2].Geometry.Width;
                var word = pdfText.Text.IndexOf("bestreitet", StringComparison.Ordinal);
                var quad = Assert.Single(pdfText.Quads(word, "bestreitet".Length));
                var pixels = quad
                    .Corners.Select(c => original.Pages[2].Geometry.ToPixel(c.X, c.Y))
                    .ToList();
                var midY = pixels.Average(c => c.Y) * zoom;
                var from = view.TranslatePoint(
                    new Point((pixels.Min(c => c.X) * zoom) + 2, midY),
                    window
                )!.Value;
                var to = view.TranslatePoint(
                    new Point((pixels.Max(c => c.X) * zoom) - 2, midY),
                    window
                )!.Value;
                window.MouseMove(from);
                window.MouseDown(from, MouseButton.Left);
                window.MouseMove(
                    new Point((from.X + to.X) / 2, from.Y),
                    RawInputModifiers.LeftMouseButton
                );
                window.MouseMove(to, RawInputModifiers.LeftMouseButton);
                window.MouseUp(to, MouseButton.Left);
                Settle(window);
                Assert.Equal(word, review.SelectionStart);
                Assert.Equal(word + "bestreitet".Length, review.SelectionEnd);
                Assert.Single(original.Pages[2].Selection);
                // A drag over a mark does not select its entity.
                Assert.Same(group, review.SelectedGroup);

                // Right-click on the selection: "Copy" copies it; "Remove" needs a mark.
                window.MouseDown(to, MouseButton.Right);
                window.MouseUp(to, MouseButton.Right);
                var menu = Assert.IsType<ContextMenu>(view.ContextMenu);
                var items = menu.ItemsSource!.Cast<MenuItem>().ToList();
                Assert.True(items[0].IsEnabled);
                Assert.False(items[1].IsEnabled);
                items[0]
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
                Assert.Equal("bestreitet", ui.Clipboard);

                review.AnonymizeSelectionCommand.Execute(null);
                Assert.Empty(original.Pages[2].Selection);
                Assert.Contains(review.Groups, g => g.Text == "bestreitet" && g.WillAnonymize);
                await review.UpdateAnonymizedPdfAsync();
                Assert.Null(review.AnonymizedPdfStatus);
                Assert.Equal(2, review.AnonymizedPages!.Pages[2].Marks.Count(m => !m.IsCurrent));

                // Keeping the name in clear updates the marks and the anonymized PDF.
                group.RejectCommand.Execute(null);
                Assert.Equal(
                    SegmentKind.Rejected,
                    original.Pages[2].Marks.Single(m => m.Detection?.Text == Name).Kind
                );
                await review.UpdateAnonymizedPdfAsync();
                Assert.Single(review.AnonymizedPages!.Pages[2].Marks, m => !m.IsCurrent);

                // The text view is still there.
                review.ShowAsText = true;
                Assert.True(review.ShowTextView);
                Assert.False(review.ShowPdfPages);

                window.Close();
                services.Dispose();
                return true;
            },
            CancellationToken.None
        );
    }
}
