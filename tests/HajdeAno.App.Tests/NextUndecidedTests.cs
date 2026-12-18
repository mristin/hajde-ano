using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HajdeAno.App.Services;
using HajdeAno.App.ViewModels;
using HajdeAno.App.Views;
using HajdeAno.Core.Llm;

namespace HajdeAno.App.Tests;

/// <summary>"Next" and "Previous" goes through the entities that still need a decision.</summary>
public sealed class NextUndecidedTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "hajde-ano-e2e-" + Guid.NewGuid().ToString("N")
    );

    public NextUndecidedTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>
    /// Finds the names; "Zora Blumental" and "Ivo Kesler" are similar to names found
    /// before (likely misspellings) and need a decision; "Mira Oberholzer" is certain.
    /// </summary>
    private sealed class FindsNames : IEntityExtractor
    {
        public int MaxChunkChars => 4000;

        public Task<string> ExtractRawAsync(
            string text,
            IProgress<InferenceProgress>? progress,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                """
                [{"text": "Zora Blumenthal", "type": "PERSON"}, {"text": "Zora Blumental", "type": "PERSON"},
                 {"text": "Mira Oberholzer", "type": "PERSON"},
                 {"text": "Ivo Kessler", "type": "PERSON"}, {"text": "Ivo Kesler", "type": "PERSON"}]
                """
            );
    }

    [Fact]
    public async Task Next_to_decide_visits_the_undecided_entities_in_turn()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var services = new AppServices(Path.Combine(_root, "data"))
                {
                    ExtractorOverride = new FindsNames(),
                };
                var window = new MainWindow { Width = 1400, Height = 900 };
                var main = new MainWindowViewModel(services, new FakeUi("unused"));
                window.DataContext = main;
                window.Show();
                var workspace = await TestSession.OpenAsync(main, Path.Combine(_root, "session"));
                workspace.NewCaseName = "Entscheiden";
                workspace.CreateCaseCommand.Execute(null);
                var input = workspace.Input;
                await input.NewCommand.ExecuteAsync(null);
                input.Text =
                    "Frau Zora Blumenthal schreibt an Mira Oberholzer.\n"
                    + "Herr Ivo Kessler antwortet nicht.\n"
                    + "Gruss, Zora Blumental. Kopie an Ivo Kesler.";
                await input.DetectCommand.ExecuteAsync(null);
                var review = workspace.Review;

                var undecided = review.Groups.Where(g => g.IsPendingReview).ToList();
                Assert.Equal(2, undecided.Count);
                Assert.Equal(2, review.PendingCount);

                Dispatcher.UIThread.RunJobs();
                var button = window
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(b => b.Content as string == "Next ›");
                Assert.True(button.IsEffectivelyEnabled);

                // The indicator above the buttons: how many are left, in orange.
                var indicator = window
                    .GetVisualDescendants()
                    .OfType<Border>()
                    .Single(b => b.Name == "UndecidedIndicator");
                var total = review.Groups.Count;
                Assert.True(indicator.IsEffectivelyVisible);
                Assert.Equal($"2 of {total} entities to decide", review.UndecidedLabel);
                Assert.Contains(
                    $"2 of {total} entities to decide",
                    indicator.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)
                );
                Assert.Contains("undecided", indicator.Classes);

                // From nothing selected: the first undecided one, shown in the text.
                review.NextUndecidedCommand.Execute(null);
                Assert.Same(undecided[0], review.SelectedGroup);
                var first = review.Text.IndexOf(undecided[0].Text, StringComparison.Ordinal);
                Assert.Equal(first, review.SelectionStart);

                // Then the next one, then around again.
                review.NextUndecidedCommand.Execute(null);
                Assert.Same(undecided[1], review.SelectedGroup);
                review.NextUndecidedCommand.Execute(null);
                Assert.Same(undecided[0], review.SelectedGroup);

                // Backwards, around the start.
                review.PreviousUndecidedCommand.Execute(null);
                Assert.Same(undecided[1], review.SelectedGroup);
                review.PreviousUndecidedCommand.Execute(null);
                Assert.Same(undecided[0], review.SelectedGroup);

                // A decided entity is skipped; from a decided one, the next undecided one.
                undecided[0].IsKept = true;
                Assert.Equal(1, review.PendingCount);
                Assert.Equal($"1 of {total} entities to decide", review.UndecidedLabel);
                review.SelectedGroup = review.Groups[0];
                review.NextUndecidedCommand.Execute(null);
                Assert.Same(undecided[1], review.SelectedGroup);

                // Nothing left to decide: disabled.
                undecided[1].WillAnonymize = true;
                Assert.False(review.NextUndecidedCommand.CanExecute(null));
                Assert.False(review.PreviousUndecidedCommand.CanExecute(null));
                Dispatcher.UIThread.RunJobs();
                Assert.False(button.IsEffectivelyEnabled);
                Assert.Equal($"✓ All {total} entities decided", review.UndecidedLabel);
                Assert.Contains("decided", indicator.Classes);
                Assert.DoesNotContain("undecided", indicator.Classes);

                window.Close();
                services.Dispose();
                return true;
            },
            CancellationToken.None
        );
    }
}
