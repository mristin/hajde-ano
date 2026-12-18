using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using HajdeAno.App.Services;
using HajdeAno.App.ViewModels;
using HajdeAno.App.Views;
using HajdeAno.Core;
using HajdeAno.Core.Llm;
using HajdeAno.Core.Storage;

namespace HajdeAno.Screenshots;

/// <summary>Stand-in for the model that "detects" the annotated synthetic entities.</summary>
internal sealed class OracleExtractor(IReadOnlyList<ExpectedEntity> expected) : IEntityExtractor
{
    public int MaxChunkChars => 4000;

    public Task<string> ExtractRawAsync(
        string text,
        IProgress<InferenceProgress>? progress,
        CancellationToken cancellationToken
    ) =>
        Task.FromResult(
            JsonSerializer.Serialize(
                expected
                    .Where(e => text.Contains(e.Text, StringComparison.Ordinal))
                    .Select(e => new { text = e.Text, type = e.Type })
            )
        );
}

internal sealed class NoUi : IUiServices
{
    /// <summary>What the "Add files…" dialog returns.</summary>
    public IReadOnlyList<string> FilesToOpen { get; set; } = [];

    /// <summary>What the "Open answer…" dialog returns.</summary>
    public string? AnswerPath { get; set; }

    public Task SetClipboardTextAsync(string text) => Task.CompletedTask;

    public Task<IReadOnlyList<string>> PickInputFilesAsync() => Task.FromResult(FilesToOpen);

    public Task<string?> PickSavePdfFileAsync(string suggestedName) =>
        Task.FromResult<string?>(null);

    public Task<string?> PickSaveTextFileAsync(string suggestedName) =>
        Task.FromResult<string?>(null);

    public Task<string?> PickAnswerFileAsync() => Task.FromResult(AnswerPath);

    public Task<string?> PickSaveWordFileAsync(string suggestedName) =>
        Task.FromResult<string?>(null);

    public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
}

internal static class Program
{
    private const int Width = 1600;
    private const int Height = 960;

    public static int Main(string[] args)
    {
        var outDir = args.Length > 0 ? args[0] : "screenshots";
        var casePath =
            args.Length > 1
                ? args[1]
                : Path.Combine("tests", "data", "cases", "06-musikschule.json");
        Directory.CreateDirectory(outDir);

        // NOTE (mristin):
        // The paths of the sessions and the model are visible in the screenshots, so we
        // keep them short and readable instead of using a random folder name.
        var dataDir = Path.Combine(Path.GetTempPath(), "hajde-ano-screenshots");
        if (Directory.Exists(dataDir))
        {
            Directory.Delete(dataDir, recursive: true);
        }

        try
        {
            AppBuilder
                .Configure<App.App>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .WithInterFont()
                .SetupWithoutStarting();

            // Run the scenario on the UI thread and keep the dispatcher loop alive meanwhile;
            // blocking on the task would deadlock the awaits inside the view models.
            using var done = new CancellationTokenSource();
            Exception? error = null;
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    await Run(outDir, casePath, dataDir);
                }
                catch (Exception e)
                {
                    error = e;
                }
                finally
                {
                    done.Cancel();
                }
            });
            Dispatcher.UIThread.MainLoop(done.Token);
            if (error is not null)
            {
                Console.Error.WriteLine(error);
                return 1;
            }

            return 0;
        }
        finally
        {
            if (Directory.Exists(dataDir))
            {
                Directory.Delete(dataDir, recursive: true);
            }
        }
    }

    private static void Pump()
    {
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static void Capture(MainWindow window, string path)
    {
        Pump();
        using var frame = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("No frame rendered");
        frame.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        Console.WriteLine($"Wrote {path}");
    }

    /// <summary>Let background work (drawing pages) finish until the condition holds.</summary>
    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(20);
            Pump();
        }

        if (!condition())
        {
            throw new TimeoutException($"Timed out waiting for {what}");
        }
    }

    private static async Task Run(string outDir, string casePath, string dataDir)
    {
        var synthetic = SyntheticCase.FromJson(await File.ReadAllTextAsync(casePath));
        var services = new AppServices(dataDir)
        {
            ExtractorOverride = new OracleExtractor([
                .. synthetic.Expected,
                .. SyntheticDocuments.Expected,
            ]),
        };

        // The documents that are "opened" from disk.
        var files = Path.Combine(dataDir, "Downloads");
        Directory.CreateDirectory(files);
        var note = Path.Combine(files, SyntheticDocuments.NoteName);
        await File.WriteAllTextAsync(note, SyntheticDocuments.Note(synthetic));
        var invoice = Path.Combine(files, SyntheticDocuments.InvoiceName);
        await File.WriteAllBytesAsync(invoice, SyntheticDocuments.Invoice());
        var reminder = Path.Combine(files, SyntheticDocuments.ReminderName);
        await File.WriteAllBytesAsync(reminder, SyntheticDocuments.Reminder());

        var ui = new NoUi();
        var window = new MainWindow { Width = Width, Height = Height };
        var main = new MainWindowViewModel(services, ui);
        window.DataContext = main;
        window.Show();

        // 1. Session picker with a few (synthetic) recent sessions.
        var sessionsRoot = Path.Combine(dataDir, "Sessions");
        foreach (var name in new[] { "Mietrecht 2026", "Familie" })
        {
            Session.Create(Path.Combine(sessionsRoot, name)).Dispose();
        }

        Session
            .Create(Path.Combine(sessionsRoot, "Versicherungen"), "synthetic-password", 1000)
            .Dispose();

        foreach (var name in new[] { "Familie", "Versicherungen", "Mietrecht 2026" })
        {
            services.Settings.AddRecentSession(Path.Combine(sessionsRoot, name));
        }

        // The start screen is small: a smaller window keeps it from being mostly empty.
        window.Width = 1100;
        window.Height = 600;
        main.Current = new SessionPickerViewModel(services, ui, () => { });
        Capture(window, Path.Combine(outDir, "sessions.png"));
        window.Width = Width;
        window.Height = Height;

        services.Session = Session.Open(Path.Combine(sessionsRoot, "Mietrecht 2026"));
        var workspace = new WorkspaceViewModel(services, ui, main.CloseSession);
        main.Current = workspace;

        foreach (var name in new[] { "Beispiel – Velodiebstahl", "Muster – Musikschule" })
        {
            workspace.NewCaseName = name;
            workspace.CreateCaseCommand.Execute(null);
        }

        workspace.SelectedCase = workspace.Cases.First(c =>
            c.Name.Contains("Musikschule", StringComparison.Ordinal)
        );

        // 2. Input screen: a note, the invoice and the reminder, all opened at once.
        var input = workspace.Input;
        ui.FilesToOpen = [note, invoice, reminder];
        await input.OpenFileCommand.ExecuteAsync(null);
        input.SelectedDocument = input.Documents.First(d =>
            d.Name == SyntheticDocuments.InvoiceName
        );
        await Until(
            () => input.SelectedDocument?.Pages?.Pages.FirstOrDefault()?.Image is not null,
            "the pages on the Input tab"
        );
        Capture(window, Path.Combine(outDir, "input.png"));

        // 3. Review of the invoice (PDF), with some entities still to decide.
        await input.DetectCommand.ExecuteAsync(null);
        Pump();
        var review = workspace.Review;
        review.SelectedDocument = review.Documents.First(d =>
            d.Name == SyntheticDocuments.InvoiceName
        );
        Pump();
        foreach (var g in review.Groups.Where(g => g.IsPendingReview).Skip(2))
        {
            g.ApproveCommand.Execute(null);
        }

        await review.UpdateAnonymizedPdfAsync();
        await Until(
            () =>
                review.OriginalPages?.Pages[0].Image is not null
                && review.AnonymizedPages?.Pages[0].Image is not null,
            "the pages on the Review tab"
        );
        Capture(window, Path.Combine(outDir, "review.png"));

        // 4. Review of the note (text), the same entities with the same placeholders.
        review.SelectedDocument = review.Documents.First(d =>
            d.Name == SyntheticDocuments.NoteName
        );
        Capture(window, Path.Combine(outDir, "review-text.png"));

        // Commit the mappings so that restoration works.
        var placeholders = review
            .Groups.GroupBy(g => g.Text, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Placeholder, StringComparer.Ordinal);
        review.ApproveAllCommand.Execute(null);
        review.Confirmed = true;
        await review.CopyCommand.ExecuteAsync(null);

        // 5. Restore screen with a Word answer from an "online service".
        var answer = Path.Combine(files, SyntheticDocuments.AnswerName);
        await File.WriteAllBytesAsync(
            answer,
            SyntheticDocuments.Answer(value =>
                placeholders.TryGetValue(value, out var p)
                    ? p
                    : throw new InvalidOperationException($"No placeholder for {value}")
            )
        );
        ui.AnswerPath = answer;
        await workspace.Restore.OpenAnswerCommand.ExecuteAsync(null);
        workspace.SelectedTab = WorkspaceViewModel.RestoreTab;
        Capture(window, Path.Combine(outDir, "restore.png"));

        // 6. Entities of the case.
        workspace.SelectedTab = WorkspaceViewModel.EntitiesTab;
        Capture(window, Path.Combine(outDir, "entities.png"));

        window.Close();
        services.Dispose();
    }
}
