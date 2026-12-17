using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HajdeAno.App.Controls;
using HajdeAno.App.Services;
using HajdeAno.App.ViewModels;
using HajdeAno.App.Views;
using HajdeAno.Core;
using HajdeAno.Core.Llm;

namespace HajdeAno.App.Tests;

/// <summary>
/// End-to-end: jump to the occurrences of an entity from the list of detected entities,
/// and see its state in the colour of its card.
/// </summary>
public sealed class ReviewNavigationTests : IDisposable
{
    private const string Name = "Zora Blumenthal";

    // Fictional text only: the name three times, the first one far below the top.
    private static readonly string LongText =
        string.Concat(Enumerable.Repeat("Eine Zeile ohne Namen, nur Fülltext.\n", 80))
        + $"Erstens {Name}.\n"
        + string.Concat(Enumerable.Repeat("Noch eine Zeile.\n", 20))
        + $"Zweitens {Name}.\nDrittens {Name}.\n";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "hajde-ano-e2e-" + Guid.NewGuid().ToString("N")
    );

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

    private static Point Center(Window window, Control control) =>
        control.TranslatePoint(
            new Point(control.Bounds.Width / 2, control.Bounds.Height / 2),
            window
        ) ?? throw new InvalidOperationException("The control is not in the window");

    private static void Click(Window window, Control control)
    {
        var center = Center(window, control);
        window.MouseMove(center);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Settle(window);
    }

    private static void DoubleClick(Window window, Control control)
    {
        var center = Center(window, control);
        window.MouseMove(center);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Settle(window);
    }

    private static T Visible<T>(Window window, Func<T, bool> predicate)
        where T : Control =>
        window
            .GetVisualDescendants()
            .OfType<T>()
            .First(c => c.IsEffectivelyVisible && predicate(c));

    private async Task<(
        Window Window,
        WorkspaceViewModel Workspace,
        AppServices Services
    )> StartAsync()
    {
        var services = new AppServices(Path.Combine(_root, "data"))
        {
            ExtractorOverride = new FindsTheName(),
        };
        var window = new MainWindow { Width = 1400, Height = 900 };
        var main = new MainWindowViewModel(services, new FakeUi(""));
        window.DataContext = main;
        window.Show();
        var workspace = await TestSession.OpenAsync(main, Path.Combine(_root, "session"));
        return (window, workspace, services);
    }

    [Fact]
    public async Task Double_click_shows_the_first_occurrence_and_the_arrows_go_on_from_the_cursor()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var (window, workspace, services) = await StartAsync();

                // Without a case, nothing on the right can be used.
                Settle(window);
                Assert.False(Visible<TabControl>(window, _ => true).IsEnabled);
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t =>
                    t.IsEffectivelyVisible && t.Text == "Create a case first"
                );

                workspace.NewCaseName = "Navigation";
                workspace.CreateCaseCommand.Execute(null);
                Settle(window);
                Assert.True(Visible<TabControl>(window, _ => true).IsEnabled);
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t =>
                    t.IsEffectivelyVisible && t.Text == "Create a case first"
                );

                workspace.Input.Text = LongText;
                await workspace.Input.DetectCommand.ExecuteAsync(null);
                Settle(window);
                var review = workspace.Review;
                var group = Assert.Single(review.Groups, g => g.Text == Name);
                Assert.Equal("model", group.Sources);

                var original = Visible<HighlightedTextBlock>(window, b => b.Name == "OriginalText");
                var scroller = original.FindAncestorOfType<ScrollViewer>()!;
                Assert.Equal(0, scroller.Offset.Y);

                // Double-click the entity: the first occurrence is selected and scrolled to.
                var first = LongText.IndexOf(Name, StringComparison.Ordinal);
                var second = LongText.IndexOf(Name, first + 1, StringComparison.Ordinal);
                var third = LongText.LastIndexOf(Name, StringComparison.Ordinal);
                DoubleClick(window, Visible<TextBlock>(window, t => t.Text == Name));
                Assert.Equal(first, original.SelectionStart);
                Assert.Equal(Name, original.SelectedText);
                Assert.True(scroller.Offset.Y > 0, "The occurrence must be scrolled into view");
                var selected = original.TextLayout.HitTestTextPosition(first);
                var top = original.TranslatePoint(selected.TopLeft, scroller)!.Value.Y;
                Assert.InRange(top, 0, scroller.Viewport.Height);

                // The placeholder is selected in the anonymized text as well.
                var anonymized = Visible<HighlightedTextBlock>(window, b =>
                    b.Name == "AnonymizedText"
                );
                Assert.Equal("[PERSON_1]", anonymized.SelectedText);

                // › goes to the next occurrence after the cursor, ‹ to the previous one.
                Button Arrow(string content) =>
                    Visible<Button>(window, b => b.Content as string == content);
                Click(window, Arrow("›"));
                Assert.Equal(second, review.SelectionStart);
                Click(window, Arrow("›"));
                Assert.Equal(third, review.SelectionStart);
                Click(window, Arrow("›"));
                Assert.Equal(first, review.SelectionStart);
                Click(window, Arrow("‹"));
                Assert.Equal(third, review.SelectionStart);

                // From a cursor placed somewhere else (between the second and the third).
                review.SelectionStart = review.SelectionEnd = second + Name.Length + 2;
                Click(window, Arrow("›"));
                Assert.Equal(third, review.SelectionStart);
                review.SelectionStart = review.SelectionEnd = second + Name.Length + 2;
                Click(window, Arrow("‹"));
                Assert.Equal(second, review.SelectionStart);

                // Double-click always goes back to the first one.
                DoubleClick(window, Visible<TextBlock>(window, t => t.Text == Name));
                Assert.Equal(first, review.SelectionStart);

                // The card has the colour of the text: orange while the decision is open
                // (neither choice made), green once it is anonymized, no fill when kept.
                Border Card() =>
                    Visible<Border>(window, b =>
                        b.Classes.Contains("entity") && b.DataContext == review.Groups[0]
                    );
                RadioButton Choice(string label) =>
                    Visible<RadioButton>(window, r =>
                        r.Content as string == label && r.DataContext == review.Groups[0]
                    );
                // Found with confidence: green, "Anonymize" chosen.
                Assert.False(review.Groups[0].NeedsReview);
                Assert.Contains("anonymize", Card().Classes);
                Assert.True(Choice("Anonymize").IsChecked);
                Click(window, Choice("Keep in clear"));
                Assert.Contains("kept", Card().Classes);
                Click(window, Choice("Anonymize"));
                Assert.Contains("anonymize", Card().Classes);
                Assert.DoesNotContain("review", Card().Classes);
                Assert.Equal(ReviewStatus.Approved, review.Groups[0].Status);
                Click(window, Choice("Keep in clear"));
                Assert.Contains("kept", Card().Classes);
                Assert.DoesNotContain("anonymize", Card().Classes);
                Assert.False(Choice("Anonymize").IsChecked);
                Assert.Equal(ReviewStatus.Rejected, review.Groups[0].Status);
                Assert.Equal(Colors.Transparent, ((ISolidColorBrush)Card().Background!).Color);

                window.Close();
                services.Dispose();
                return true;
            },
            CancellationToken.None
        );
    }

    [Fact]
    public async Task Jumping_switches_to_the_document_of_the_occurrence()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var (window, workspace, services) = await StartAsync();
                workspace.NewCaseName = "Zwei Dokumente";
                workspace.CreateCaseCommand.Execute(null);
                var input = workspace.Input;
                input.Text = "Ein Dokument ohne den Namen.";
                await input.NewCommand.ExecuteAsync(null);
                input.Text = $"Hier steht {Name}.";
                await input.DetectCommand.ExecuteAsync(null);
                Settle(window);

                var review = workspace.Review;
                review.SelectedDocument = review.Documents[0];
                Settle(window);
                var group = Assert.Single(review.Groups, g => g.Text == Name);
                group.ShowFirstCommand.Execute(null);
                Settle(window);
                Assert.Equal(review.Documents[1], review.SelectedDocument);
                Assert.Equal(
                    Name,
                    Visible<HighlightedTextBlock>(window, b =>
                        b.Name == "OriginalText"
                    ).SelectedText
                );

                window.Close();
                services.Dispose();
                return true;
            },
            CancellationToken.None
        );
    }
}
