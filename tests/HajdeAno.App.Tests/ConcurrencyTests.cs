using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HajdeAno.App.Services;
using HajdeAno.App.ViewModels;
using HajdeAno.App.Views;
using HajdeAno.Core.Documents;
using HajdeAno.Core.Llm;
using HajdeAno.Core.Storage;

namespace HajdeAno.App.Tests;

/// <summary>
/// What the user can do while work runs in the background: detection (on a copy of the
/// texts), drawing pages and making the anonymized PDF. Each test puts the background work
/// in a known state (an extractor that waits for the test, PDFs made without waiting for
/// them) and then does what a user could do at that moment.
/// </summary>
public sealed class ConcurrencyTests : IDisposable
{
    private static readonly string[] Names = ["Zora Blumenthal", "Ivo Kessler", "Mira Oberholzer"];

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "hajde-ano-e2e-" + Guid.NewGuid().ToString("N")
    );

    public ConcurrencyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>Finds the names; waits for <see cref="Release"/> while <see cref="Hold"/> is set.</summary>
    private sealed class GatedExtractor : IEntityExtractor
    {
        private TaskCompletionSource _gate = NewGate();

        public TaskCompletionSource Started { get; private set; } = NewGate();

        public bool Hold { get; set; }

        public int MaxChunkChars => 4000;

        private static TaskCompletionSource NewGate() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release()
        {
            Hold = false;
            _gate.TrySetResult();
        }

        public void Rearm()
        {
            _gate = NewGate();
            Started = NewGate();
            Hold = true;
        }

        public int Calls { get; private set; }

        public async Task<string> ExtractRawAsync(
            string text,
            IProgress<InferenceProgress>? progress,
            CancellationToken cancellationToken
        )
        {
            Calls++;
            Started.TrySetResult();
            if (Hold)
            {
                await _gate.Task.WaitAsync(cancellationToken);
            }

            var found = Names
                .Where(n => text.Contains(n, StringComparison.Ordinal))
                .Select(n => $$"""{"text": "{{n}}", "type": "PERSON"}""");
            return "[" + string.Join(",", found) + "]";
        }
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

    /// <summary>Wait for background work (on other threads) while the UI thread keeps running.</summary>
    private static async Task Until(Window window, Func<bool> condition, int seconds = 6)
    {
        for (var i = 0; i < seconds * 50 && !condition(); i++)
        {
            await Task.Delay(20);
            Settle(window);
        }

        Assert.True(condition(), "Timed out");
    }

    private sealed record Fixture(
        Window Window,
        AppServices Services,
        FakeUi Ui,
        WorkspaceViewModel Workspace,
        GatedExtractor Extractor
    ) : IDisposable
    {
        public InputViewModel Input => Workspace.Input;

        public ReviewViewModel Review => Workspace.Review;

        public void Dispose()
        {
            Window.Close();
            Services.Dispose();
        }
    }

    /// <summary>A case with a typed text and a two-page PDF, all with synthetic names.</summary>
    private async Task<Fixture> CaseAsync(byte[]? pdf = null)
    {
        var pdfPath = Path.Combine(_root, "akte.pdf");
        File.WriteAllBytes(
            pdfPath,
            pdf
                ?? TestPdfs.Pages(
                    [$"Frau {Names[0]} ist Klaegerin.", $"{Names[1]} ist Zeuge."],
                    ["Ohne Namen.", $"Gruss, {Names[0]}"]
                )
        );

        var extractor = new GatedExtractor();
        var services = new AppServices(Path.Combine(_root, "data"))
        {
            ExtractorOverride = extractor,
        };
        var window = new MainWindow { Width = 1400, Height = 900 };
        var ui = new FakeUi(pdfPath);
        var main = new MainWindowViewModel(services, ui);
        window.DataContext = main;
        window.Show();
        var workspace = await TestSession.OpenAsync(main, Path.Combine(_root, "session"));
        workspace.NewCaseName = "Gleichzeitig";
        workspace.CreateCaseCommand.Execute(null);

        var input = workspace.Input;
        await input.NewCommand.ExecuteAsync(null);
        input.Text = $"Herr {Names[1]} schreibt an {Names[2]}.";
        await input.OpenFileCommand.ExecuteAsync(null);
        Settle(window);
        Assert.Equal(2, input.Documents.Count);
        return new Fixture(window, services, ui, workspace, extractor);
    }

    [Fact]
    public async Task Documents_cannot_change_while_the_detection_runs()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                using var f = await CaseAsync();
                var input = f.Input;

                // Asked to remove the text before the detection, confirmed during it.
                input.SelectedDocument = input.Documents[0];
                input.RemoveDocumentCommand.Execute(null);
                Assert.True(input.IsConfirming);

                f.Extractor.Rearm();
                var detecting = input.DetectCommand.ExecuteAsync(null);
                await f.Extractor.Started.Task;
                Settle(f.Window);
                Assert.True(input.IsBusy);

                // Everything that changes the documents is disabled …
                Assert.False(input.NewCommand.CanExecute(null));
                Assert.False(input.OpenFileCommand.CanExecute(null));
                Assert.False(input.RemoveDocumentCommand.CanExecute(null));
                input.SelectedDocument = input.Documents[1];
                Assert.False(input.MoveUpCommand.CanExecute(null));
                input.SelectedDocument = input.Documents[0];
                Assert.False(input.MoveDownCommand.CanExecute(null));
                Assert.True(input.IsTextLocked);
                var textBox = f
                    .Window.GetVisualDescendants()
                    .OfType<TextBox>()
                    .Single(t => t.IsEffectivelyVisible && t.AcceptsReturn);
                Assert.True(textBox.IsReadOnly);
                // … and so is everything that changes the case.
                Assert.False(f.Workspace.CanSwitchCase);
                Assert.False(f.Workspace.DeleteCaseCommand.CanExecute(null));
                Assert.False(f.Workspace.CloseSessionCommand.CanExecute(null));

                // Doing it anyway (a stale button, a keyboard shortcut) changes nothing.
                await input.NewCommand.ExecuteAsync(null);
                await input.OpenFileCommand.ExecuteAsync(null);
                input.MoveDownCommand.Execute(null);
                await input.ConfirmCommand.ExecuteAsync(null);
                Assert.NotNull(input.Error);
                Assert.Equal(2, input.Documents.Count);
                var caseFile = f.Workspace.CurrentCase!;
                Assert.Equal(2, caseFile.Documents.Count);
                Assert.Equal(DocumentKind.Text, caseFile.Documents[0].Kind);

                f.Extractor.Release();
                await detecting;
                Settle(f.Window);

                // The review shows exactly the documents of the case, with their texts.
                Assert.False(input.IsBusy);
                Assert.True(input.CanChangeDocuments);
                Assert.Equal(
                    caseFile.Documents.Select(d => d.Id),
                    f.Review.Documents.Select(d => d.Document.Id)
                );
                Assert.Equal(
                    input.Documents.Select(d => d.Text),
                    f.Review.Documents.Select(d => d.Text)
                );
                Assert.Equal(3, f.Review.Groups.Count);
                return true;
            },
            CancellationToken.None
        );
    }

    [Fact]
    public async Task Cancelling_the_detection_leaves_the_case_as_it_was()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                using var f = await CaseAsync();
                var input = f.Input;
                var caseFile = f.Workspace.CurrentCase!;

                f.Extractor.Rearm();
                var detecting = input.DetectCommand.ExecuteAsync(null);
                await f.Extractor.Started.Task;
                input.CancelCommand.Execute(null);
                await detecting;
                Settle(f.Window);

                Assert.Equal("Cancelled.", input.Progress);
                Assert.False(input.IsBusy);
                Assert.True(input.NewCommand.CanExecute(null));
                Assert.Empty(f.Review.Documents);
                Assert.Empty(caseFile.Dictionary.Entities);
                Assert.Equal(WorkspaceViewModel.InputTab, f.Workspace.SelectedTab);

                // A second detection runs normally.
                f.Extractor.Release();
                await input.DetectCommand.ExecuteAsync(null);
                Assert.Equal(3, f.Review.Groups.Count);
                return true;
            },
            CancellationToken.None
        );
    }

    /// <summary>
    /// Random review actions (seeded, so a failure can be replayed), with anonymized PDFs
    /// started and not awaited. After every action, the anonymized text must match the
    /// decisions; at the end, the saved PDF must too, whatever order the PDFs finished in.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Random_review_actions_keep_text_pages_and_pdf_consistent(int seed)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                using var f = await CaseAsync();
                f.Extractor.Release();
                await f.Input.DetectCommand.ExecuteAsync(null);
                var review = f.Review;
                Assert.Equal(3, review.Groups.Count);

                var random = new Random(seed);
                var running = new List<Task>();
                var actions = new List<(string Name, Action Do)>
                {
                    ("anonymize", () => Pick(random, review.Groups).WillAnonymize = true),
                    ("keep", () => Pick(random, review.Groups).IsKept = true),
                    ("document", () => review.SelectedDocument = Pick(random, review.Documents)),
                    ("first", () => Pick(random, review.Groups).ShowFirstCommand.Execute(null)),
                    ("next", () => Pick(random, review.Groups).ShowNextCommand.Execute(null)),
                    ("previous", () =>
                        Pick(random, review.Groups).ShowPreviousCommand.Execute(null)
                    ),
                    ("zoom", () => review.PageZoom = Pick(random, ReviewViewModel.ZoomOptions)),
                    ("text/pages", () => review.ShowPages = !review.ShowPages),
                    ("pdf", () => running.Add(review.UpdateAnonymizedPdfAsync())),
                    ("settle", () => Settle(f.Window)),
                };

                var log = new List<string>();
                for (var step = 0; step < 60; step++)
                {
                    var (name, act) = Pick(random, actions);
                    log.Add(name);
                    act();
                    CheckText(review, string.Join(" ", log));
                }

                // Let every PDF that was started finish, in whatever order, then the last one.
                await Task.WhenAll(running);
                review.SelectedDocument = review.Documents.Single(d => d.IsPdf);
                review.ShowPages = true;
                await review.UpdateAnonymizedPdfAsync();
                Settle(f.Window);
                Assert.Null(review.AnonymizedPdfStatus);

                // The marks show the current decisions: one per anonymized occurrence.
                var anonymizedHere = review
                    .Groups.Where(g => g.WillAnonymize)
                    .Sum(g => Count(review.Text, g.Text));
                Assert.Equal(
                    anonymizedHere,
                    review.AnonymizedPages!.Pages.Sum(p => p.Marks.Count(m => !m.IsCurrent))
                );
                Assert.Equal(
                    Names.Sum(n => Count(review.Text, n)),
                    review.OriginalPages!.Pages.Sum(p => p.Marks.Count)
                );

                // The saved PDF matches the decisions.
                review.Confirmed = true;
                f.Ui.SavePdfPath = Path.Combine(_root, "out.pdf");
                await review.SavePdfCommand.ExecuteAsync(null);
                var saved = PdfTextReader.Read(File.ReadAllBytes(f.Ui.SavePdfPath)).Text;
                foreach (var group in review.Groups)
                {
                    if (group.WillAnonymize)
                    {
                        Assert.DoesNotContain(group.Text, saved, StringComparison.Ordinal);
                    }
                    else if (
                        group.IsKept && review.Text.Contains(group.Text, StringComparison.Ordinal)
                    )
                    {
                        Assert.Contains(group.Text, saved, StringComparison.Ordinal);
                    }
                }

                return true;
            },
            CancellationToken.None
        );
    }

    private static T Pick<T>(Random random, IReadOnlyList<T> items) =>
        items[random.Next(items.Count)];

    private static int Count(string text, string value)
    {
        var count = 0;
        for (
            var i = text.IndexOf(value, StringComparison.Ordinal);
            i >= 0;
            i = text.IndexOf(value, i + 1, StringComparison.Ordinal)
        )
        {
            count++;
        }

        return count;
    }

    private static void CheckText(ReviewViewModel review, string steps)
    {
        foreach (var group in review.Groups)
        {
            if (group.WillAnonymize)
            {
                Assert.False(
                    review.AnonymizedText.Contains(group.Text, StringComparison.Ordinal),
                    $"\"{group.Text}\" is still in the anonymized text after: {steps}"
                );
            }
            else if (group.IsKept)
            {
                Assert.Equal(
                    Count(review.Text, group.Text),
                    Count(review.AnonymizedText, group.Text)
                );
            }
        }
    }

    [Fact]
    public async Task Detecting_again_asks_first_and_keeps_the_review_when_cancelled()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                using var f = await CaseAsync();
                f.Extractor.Release();
                var input = f.Input;
                var review = f.Review;
                await input.DetectCommand.ExecuteAsync(null);
                var group = review.Groups[0];
                group.IsKept = true;
                Assert.True(review.HasUnexportedDecisions);

                // Asks, and says that the decision would be lost; cancelling keeps it.
                await input.DetectCommand.ExecuteAsync(null);
                Assert.True(input.IsConfirming);
                Assert.Contains("lost", input.ConfirmQuestion, StringComparison.Ordinal);
                Assert.False(input.IsBusy);
                input.CancelConfirmCommand.Execute(null);
                Assert.Same(group, review.Groups[0]);
                Assert.True(group.IsKept);

                // Confirmed: a new review, without the decision.
                await input.DetectCommand.ExecuteAsync(null);
                await input.ConfirmCommand.ExecuteAsync(null);
                Assert.NotSame(group, review.Groups[0]);
                Assert.DoesNotContain(review.Groups, g => g.IsKept);
                Assert.False(review.HasUnexportedDecisions);

                // After an export nothing is lost, and the question says so.
                review.Confirmed = true;
                await review.CopyCommand.ExecuteAsync(null);
                await input.DetectCommand.ExecuteAsync(null);
                Assert.DoesNotContain("lost", input.ConfirmQuestion, StringComparison.Ordinal);
                input.CancelConfirmCommand.Execute(null);
                return true;
            },
            CancellationToken.None
        );
    }

    [Fact]
    public async Task The_review_is_saved_automatically_and_restored_without_detecting_again()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                using var f = await CaseAsync();
                f.Extractor.Release();
                await f.Input.DetectCommand.ExecuteAsync(null);
                var review = f.Review;
                var sessionDir = Path.Combine(_root, "session");

                // Decide: keep one name, remove one occurrence of another.
                review.Groups.Single(g => g.Text == Names[1]).IsKept = true;
                var zora = review.Groups.Single(g => g.Text == Names[0]);
                review.RemoveOccurrence(zora.Detections[^1]);

                // Saved by the timer, without closing anything (as before a crash).
                await Until(
                    f.Window,
                    () =>
                    {
                        using var other = Session.Open(sessionDir);
                        var saved = Assert.Single(other.LoadAll().Cases).Review;
                        return saved is not null
                            && saved.HasUnexportedDecisions
                            && saved
                                .Documents.SelectMany(d => d.Detections)
                                .Count(d => d.Text == Names[0]) == 1;
                    },
                    seconds: 10
                );

                // Close the session and open it again: the review is back, not detected again.
                var calls = f.Extractor.Calls;
                f.Workspace.CloseSessionCommand.Execute(null);
                var main = (MainWindowViewModel)f.Window.DataContext!;
                var workspace = await TestSession.OpenAsync(main, sessionDir);
                var restored = workspace.Review;
                Assert.Equal(calls, f.Extractor.Calls);
                Assert.Equal("The review of the case was restored.", workspace.Status);
                Assert.Equal(2, restored.Documents.Count);
                Assert.True(restored.Groups.Single(g => g.Text == Names[1]).IsKept);
                Assert.Equal(1, restored.Groups.Single(g => g.Text == Names[0]).Count);
                Assert.True(restored.HasUnexportedDecisions);
                Assert.Contains(
                    Names[1],
                    restored
                        .Documents.Select(d => d.AnonymizedText)
                        .First(t => t.Contains(Names[1], StringComparison.Ordinal)),
                    StringComparison.Ordinal
                );

                // A changed document does not fit the saved review: it is not restored.
                workspace.Input.SelectedDocument = workspace.Input.Documents.First(d => !d.IsPdf);
                workspace.Input.Text += " Nachtrag.";
                workspace.CloseSessionCommand.Execute(null);
                workspace = await TestSession.OpenAsync(main, sessionDir);
                Assert.Empty(workspace.Review.Documents);
                Assert.Contains(
                    "detect the private information again",
                    workspace.Status,
                    StringComparison.Ordinal
                );
                Assert.Empty(
                    Directory.EnumerateFiles(sessionDir, "*.tmp", SearchOption.AllDirectories)
                );
                return true;
            },
            CancellationToken.None
        );
    }

    [Fact]
    public async Task A_qr_code_is_erased_and_can_be_copied_or_left_in_the_pdf()
    {
        const string Content = "Zora Blumenthal, Rosenweg 7, 4600 Olten";
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                using var f = await CaseAsync(
                    TestPdfs.ScanWithQrCode(Content, $"Frau {Names[0]} ist Klaegerin.")
                );
                f.Extractor.Release();
                await f.Input.DetectCommand.ExecuteAsync(null);
                var review = f.Review;
                var document = review.Documents.Single(d => d.IsPdf);
                var code = Assert.Single(document.Codes);
                Assert.Equal(Content, code.Text);
                Assert.Contains(review.Warnings, w =>
                    w.Contains("QR code", StringComparison.Ordinal)
                );

                // Erased in the anonymized PDF, marked green on the original page.
                review.SelectedDocument = document;
                Settle(f.Window);
                await review.UpdateAnonymizedPdfAsync();
                var output = PdfAnonymizer
                    .Anonymize(document.Pdf!, document.Detections, document.Codes)
                    .Pdf;
                Assert.Empty(PdfCodes.Find(output));
                var pages = review.OriginalPages!;
                var mark = Assert.Single(pages.Pages[0].Marks, m => m.Code is not null);
                Assert.Equal(HajdeAno.App.Controls.SegmentKind.Replaced, mark.Kind);

                // Right-click it: Copy copies the content, Remove leaves it in the PDF.
                pages.Pages[0].Acquire();
                review.PageZoom = ReviewViewModel.ZoomOptions[0];
                await Until(f.Window, () =>
                    f
                        .Window.GetVisualDescendants()
                        .OfType<HajdeAno.App.Controls.PdfPageView>()
                        .Any(v => v.DataContext == pages.Pages[0] && v.IsEffectivelyVisible)
                );
                var view = f
                    .Window.GetVisualDescendants()
                    .OfType<HajdeAno.App.Controls.PdfPageView>()
                    .First(v => v.DataContext == pages.Pages[0] && v.IsEffectivelyVisible);
                var zoom = view.Bounds.Width / pages.Pages[0].Geometry.Width;
                var center = new Avalonia.Point(
                    mark.Points.Average(p => p.X) * zoom,
                    mark.Points.Average(p => p.Y) * zoom
                );
                view.BringIntoView(new Avalonia.Rect(center, new Avalonia.Size(1, 1)));
                Settle(f.Window);
                var at = view.TranslatePoint(center, f.Window)!.Value;
                f.Window.MouseMove(at);
                f.Window.MouseDown(at, Avalonia.Input.MouseButton.Right);
                f.Window.MouseUp(at, Avalonia.Input.MouseButton.Right);
                Settle(f.Window);
                var menu = Assert.IsType<ContextMenu>(view.ContextMenu);
                var items = menu.ItemsSource!.Cast<MenuItem>().ToList();
                Assert.All(items, i => Assert.True(i.IsEnabled));
                items[0]
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(Content, f.Ui.Clipboard);
                items[1]
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
                Settle(f.Window);

                Assert.Empty(document.Codes);
                Assert.DoesNotContain(pages.Pages[0].Marks, m => m.Code is not null);
                output = PdfAnonymizer
                    .Anonymize(document.Pdf!, document.Detections, document.Codes)
                    .Pdf;
                Assert.Single(PdfCodes.Find(output));

                // The decision is saved with the review.
                review.FlushReview();
                Assert.Empty(
                    f.Workspace.CurrentCase!.Review!.Documents.Single(d =>
                        d.DocumentId == document.Document.Id
                    ).Codes
                );
                return true;
            },
            CancellationToken.None
        );
    }

    [Fact]
    public async Task Right_click_removes_one_occurrence_and_keeps_the_others()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                using var f = await CaseAsync();
                f.Extractor.Release();
                await f.Input.DetectCommand.ExecuteAsync(null);
                var review = f.Review;
                review.SelectedDocument = review.Documents.Single(d => d.IsPdf);
                Settle(f.Window);
                var pages = review.OriginalPages!;
                var group = review.Groups.Single(g => g.Text == Names[0]);
                Assert.Equal(2, group.Count);

                // Page 2 holds the second occurrence; right-click its mark.
                pages.Pages[1].Acquire();
                review.PageZoom = ReviewViewModel.ZoomOptions[0];
                group.ShowNextCommand.Execute(null);
                group.ShowNextCommand.Execute(null);
                await Until(f.Window, () =>
                    f
                        .Window.GetVisualDescendants()
                        .OfType<HajdeAno.App.Controls.PdfPageView>()
                        .Any(v => v.DataContext == pages.Pages[1] && v.IsEffectivelyVisible)
                );
                var view = f
                    .Window.GetVisualDescendants()
                    .OfType<HajdeAno.App.Controls.PdfPageView>()
                    .Single(v => v.DataContext == pages.Pages[1] && v.IsEffectivelyVisible);
                var mark = pages.Pages[1].Marks.Single(m => m.Detection?.Text == Names[0]);
                var zoom = view.Bounds.Width / pages.Pages[1].Geometry.Width;
                var center = new Avalonia.Point(
                    mark.Points.Average(p => p.X) * zoom,
                    mark.Points.Average(p => p.Y) * zoom
                );
                var at = view.TranslatePoint(center, f.Window)!.Value;
                f.Window.MouseMove(at);
                f.Window.MouseDown(at, Avalonia.Input.MouseButton.Right);
                f.Window.MouseUp(at, Avalonia.Input.MouseButton.Right);
                Settle(f.Window);
                var menu = Assert.IsType<ContextMenu>(view.ContextMenu);
                Assert.True(menu.IsOpen);
                var items = menu.ItemsSource!.Cast<MenuItem>().ToList();
                Assert.Equal(["Copy", "Remove"], items.Select(i => i.Header as string));
                Assert.All(items, i => Assert.True(i.IsEnabled));

                // Copy: the marked text.
                items[0]
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(Names[0], f.Ui.Clipboard);
                // Remove: this occurrence.
                items[1]
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                menu.Close();
                Settle(f.Window);

                // Only that occurrence is gone; the entity keeps its other one, anonymized.
                var after = review.Groups.Single(g => g.Text == Names[0]);
                Assert.Equal(1, after.Count);
                Assert.True(after.WillAnonymize);
                Assert.Empty(pages.Pages[1].Marks);
                Assert.Single(pages.Pages[0].Marks, m => m.Detection?.Text == Names[0]);
                Assert.Equal(1, Count(review.AnonymizedText, Names[0]));
                Assert.True(review.HasUnexportedDecisions);
                Assert.Null(view.ContextMenu);

                // A right-click outside of a mark, with nothing selected, offers nothing.
                f.Window.MouseDown(
                    view.TranslatePoint(new Avalonia.Point(5, 5), f.Window)!.Value,
                    Avalonia.Input.MouseButton.Right
                );
                Assert.Null(view.ContextMenu);
                return true;
            },
            CancellationToken.None
        );
    }

    [Fact]
    public async Task Deleting_the_case_while_the_anonymized_pdf_is_made_shows_nothing_of_it()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                using var f = await CaseAsync();
                f.Extractor.Release();
                await f.Input.DetectCommand.ExecuteAsync(null);
                var review = f.Review;
                review.SelectedDocument = review.Documents.Single(d => d.IsPdf);

                var making = review.UpdateAnonymizedPdfAsync();
                f.Workspace.DeleteCaseCommand.Execute(null);
                f.Workspace.DeleteCaseCommand.Execute(null);
                await making;
                Settle(f.Window);

                Assert.Null(f.Workspace.CurrentCase);
                Assert.Empty(review.Documents);
                Assert.Null(review.OriginalPages);
                Assert.Null(review.AnonymizedPages);
                return true;
            },
            CancellationToken.None
        );
    }

    [Fact]
    public async Task Pages_released_or_disposed_while_drawing_are_never_shown()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var pdf = TestPdfs.Pages(["Eins."], ["Zwei."], ["Drei."], ["Vier."]);
                var random = new Random(7);
                for (var round = 0; round < 30; round++)
                {
                    var pages = PdfPagesViewModel.Open(pdf);
                    var released = new HashSet<PdfPageViewModel>();
                    foreach (var page in pages.Pages)
                    {
                        page.Acquire();
                        if (random.Next(2) == 0)
                        {
                            page.Release();
                            released.Add(page);
                        }
                    }

                    var dispose = random.Next(2) == 0;
                    if (dispose)
                    {
                        pages.Dispose();
                    }

                    // Let the drawing finish (it runs on other threads).
                    for (var i = 0; i < 20; i++)
                    {
                        await Task.Delay(5);
                        Dispatcher.UIThread.RunJobs();
                    }

                    foreach (var page in pages.Pages)
                    {
                        if (dispose || released.Contains(page))
                        {
                            Assert.Null(page.Image);
                        }
                    }

                    pages.Dispose();
                }

                return true;
            },
            CancellationToken.None
        );
    }
}
