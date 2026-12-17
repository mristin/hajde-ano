using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Headless;
using HajdeAno.App.Services;
using HajdeAno.App.ViewModels;
using HajdeAno.App.Views;
using HajdeAno.Core.Documents;
using HajdeAno.Core.Llm;

// Avalonia's platform is global per process: run the headless sessions one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace HajdeAno.App.Tests;

/// <summary>
/// Builds the real application on the headless platform, with real text layout (Skia),
/// which is needed to select text with the mouse. All tests use the same builder.
/// </summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder
            .Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .WithInterFont();
}

/// <summary>Opens sessions the way the user does, through the session picker.</summary>
internal static class TestSession
{
    /// <summary>
    /// Create the session in <paramref name="directory"/> (or open it if it exists),
    /// encrypted with <paramref name="password"/> if one is given.
    /// </summary>
    public static async Task<WorkspaceViewModel> OpenAsync(
        MainWindowViewModel main,
        string directory,
        string? password = null
    )
    {
        var picker = Assert.IsType<SessionPickerViewModel>(main.Current);
        picker.CreateSession(directory);
        if (picker.IsCreating)
        {
            picker.Encrypt = password is not null;
            picker.Password = password ?? "";
            picker.ConfirmPassword = password ?? "";
            await picker.ConfirmCreateCommand.ExecuteAsync(null);
        }
        else if (picker.IsUnlocking)
        {
            picker.Password = password ?? "";
            await picker.ConfirmUnlockCommand.ExecuteAsync(null);
        }

        Assert.Null(picker.Error);
        return Assert.IsType<WorkspaceViewModel>(main.Current);
    }
}

/// <summary>File dialog that "opens" a fixed file; clipboard is ignored.</summary>
internal sealed class FakeUi(string fileToOpen) : IUiServices
{
    /// <summary>What the next "open files" dialog returns (default: the fixed file).</summary>
    public IReadOnlyList<string>? FilesToOpen { get; set; }

    /// <summary>What the next "save PDF" dialog returns.</summary>
    public string? SavePdfPath { get; set; }

    /// <summary>The text last copied to the clipboard.</summary>
    public string? Clipboard { get; private set; }

    /// <summary>What the next "Save as" dialog returns.</summary>
    public string? SaveAsPath { get; set; }

    public int SaveDialogs { get; private set; }

    public Task SetClipboardTextAsync(string text)
    {
        Clipboard = text;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> PickInputFilesAsync() =>
        Task.FromResult(FilesToOpen ?? (IReadOnlyList<string>)[fileToOpen]);

    public Task<string?> PickSavePdfFileAsync(string suggestedName) => Task.FromResult(SavePdfPath);

    public Task<string?> PickSaveTextFileAsync(string suggestedName)
    {
        SaveDialogs++;
        return Task.FromResult(SaveAsPath);
    }

    /// <summary>What the next "open answer" dialog returns.</summary>
    public string? AnswerPath { get; set; }

    /// <summary>What the next "save Word document" dialog returns.</summary>
    public string? SaveWordPath { get; set; }

    public Task<string?> PickAnswerFileAsync() => Task.FromResult(AnswerPath);

    public Task<string?> PickSaveWordFileAsync(string suggestedName) =>
        Task.FromResult(SaveWordPath);

    /// <summary>What the next folder dialog returns.</summary>
    public string? FolderPath { get; set; }

    public Task<string?> PickFolderAsync(string title) => Task.FromResult(FolderPath);
}

/// <summary>
/// End-to-end: open a file in the program, close the program, start it again and reopen
/// the session: the text must be back.
/// </summary>
public sealed class DraftPersistenceTests : IDisposable
{
    // Fictional text only.
    private const string SyntheticText =
        "Zora Blumenthal aus Olten bestreitet die Rechnung der Velowerkstatt Speiche GmbH über CHF 380.00.";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "hajde-ano-e2e-" + Guid.NewGuid().ToString("N")
    );

    private string DataDir => Path.Combine(_root, "data");

    private string SessionDir => Path.Combine(_root, "session");

    private string InputFile => Path.Combine(_root, "brief.txt");

    public DraftPersistenceTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(InputFile, SyntheticText);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>Start the program: window, view models and services on a data directory.</summary>
    private FakeUi _ui = null!;

    private (MainWindow Window, MainWindowViewModel Main, AppServices Services) Start()
    {
        var services = new AppServices(DataDir);
        var window = new MainWindow();
        _ui = new FakeUi(InputFile);
        var main = new MainWindowViewModel(services, _ui);
        window.DataContext = main;
        window.Show();
        return (window, main, services);
    }

    private Task<WorkspaceViewModel> OpenSessionAsync(MainWindowViewModel main) =>
        TestSession.OpenAsync(main, SessionDir);

    /// <summary>Close the program like the user does: close the window, then exit.</summary>
    private static void Close(MainWindow window, AppServices services)
    {
        window.Close();
        services.Dispose();
    }

    [Fact]
    public async Task Opened_file_is_shown_again_after_restarting_the_program()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                // First run: create the session and a case, open the file, close at once
                // (before the autosave timer fires).
                var (window, main, services) = Start();
                var workspace = await OpenSessionAsync(main);
                workspace.NewCaseName = "Synthetischer Fall";
                workspace.CreateCaseCommand.Execute(null);
                await workspace.Input.OpenFileCommand.ExecuteAsync(null);
                Assert.Equal(SyntheticText, workspace.Input.Text);
                Close(window, services);

                // Second run: reopen the session from the recent list; the case is
                // selected and the text is back.
                (window, main, services) = Start();
                var picker = Assert.IsType<SessionPickerViewModel>(main.Current);
                var recent = Assert.Single(picker.Recent);
                Assert.Equal(Path.GetFullPath(SessionDir), recent.Directory);
                recent.OpenCommand.Execute(null);
                workspace = Assert.IsType<WorkspaceViewModel>(main.Current);
                Assert.Equal("Synthetischer Fall", workspace.SelectedCase?.Name);
                Assert.Equal(SyntheticText, workspace.Input.Text);
                Assert.Equal("Restored from the case.", workspace.Input.DraftStatus);
                Close(window, services);
                return true;
            },
            CancellationToken.None
        );
    }

    [Fact]
    public async Task Each_case_keeps_its_own_text()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var (window, main, services) = Start();
                var workspace = await OpenSessionAsync(main);

                workspace.NewCaseName = "Fall A";
                workspace.CreateCaseCommand.Execute(null);
                await workspace.Input.OpenFileCommand.ExecuteAsync(null);
                var caseA = workspace.SelectedCase!;

                workspace.NewCaseName = "Fall B";
                workspace.CreateCaseCommand.Execute(null);
                Assert.Equal("Fall B", workspace.SelectedCase?.Name);
                Assert.Equal("", workspace.Input.Text);
                workspace.Input.Text = "Nur für Fall B.";

                workspace.SelectedCase = workspace.Cases.Single(c => c.File.Id == caseA.File.Id);
                Assert.Equal(SyntheticText, workspace.Input.Text);

                workspace.SelectedCase = workspace.Cases.Single(c => c.Name == "Fall B");
                Assert.Equal("Nur für Fall B.", workspace.Input.Text);

                // Closing the session saves the draft as well.
                workspace.Input.Text = "Geändert vor dem Schliessen.";
                workspace.CloseSessionCommand.Execute(null);
                workspace = await OpenSessionAsync(main);
                workspace.SelectedCase = workspace.Cases.Single(c => c.Name == "Fall B");
                Assert.Equal("Geändert vor dem Schliessen.", workspace.Input.Text);

                Close(window, services);
                return true;
            },
            CancellationToken.None
        );
    }

    [Fact]
    public async Task Deleting_a_case_deletes_its_text()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var (window, main, services) = Start();
                var workspace = await OpenSessionAsync(main);
                workspace.NewCaseName = "Zu löschen";
                workspace.CreateCaseCommand.Execute(null);
                await workspace.Input.OpenFileCommand.ExecuteAsync(null);

                // The first click asks for confirmation, the second deletes.
                workspace.DeleteCaseCommand.Execute(null);
                workspace.DeleteCaseCommand.Execute(null);
                Assert.Empty(workspace.Cases);
                Assert.Equal("", workspace.Input.Text);
                Close(window, services);
                return true;
            },
            CancellationToken.None
        );

        Assert.Empty(Directory.EnumerateFiles(Path.Combine(SessionDir, "cases")));
    }

    [Fact]
    public async Task Add_text_and_open_add_documents_remove_asks_and_save_as_exports()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var (window, main, services) = Start();
                var workspace = await OpenSessionAsync(main);
                workspace.NewCaseName = "Dateien";
                workspace.CreateCaseCommand.Execute(null);
                var input = workspace.Input;

                // Opening a file adds a document and shows it.
                await input.OpenFileCommand.ExecuteAsync(null);
                Assert.Equal(SyntheticText, input.Text);
                Assert.Equal("brief.txt", Assert.Single(input.Documents).Name);

                // "Add text" adds an empty document; the first one keeps its text.
                input.Text = "Bearbeitet.";
                await input.NewCommand.ExecuteAsync(null);
                Assert.Equal(2, input.Documents.Count);
                Assert.Equal("", input.Text);
                input.SelectedDocument = input.Documents[0];
                Assert.Equal("Bearbeitet.", input.Text);

                // Removing asks first; cancelling keeps the document.
                input.RemoveDocumentCommand.Execute(null);
                Assert.True(input.IsConfirming);
                input.CancelConfirmCommand.Execute(null);
                Assert.Equal(2, input.Documents.Count);
                input.RemoveDocumentCommand.Execute(null);
                await input.ConfirmCommand.ExecuteAsync(null);
                Assert.Single(input.Documents);
                Assert.Single(workspace.CurrentCase!.Documents);

                // Save as exports the text; cancelling the dialog writes nothing.
                input.Text = "Exportierte Fassung.";
                await input.SaveAsCommand.ExecuteAsync(null);
                Assert.Equal(1, _ui.SaveDialogs);
                var target = Path.Combine(_root, "export.txt");
                _ui.SaveAsPath = target;
                await input.SaveAsCommand.ExecuteAsync(null);
                Assert.Equal(2, _ui.SaveDialogs);
                Assert.Equal("Exportierte Fassung.", File.ReadAllText(target));
                Close(window, services);
                return true;
            },
            CancellationToken.None
        );
    }

    /// <summary>A minimal synthetic PDF with one line of Helvetica text per string.</summary>
    private static byte[] SyntheticPdf(params string[] lines)
    {
        var content = new StringBuilder("BT /F1 12 Tf 72 700 Td");
        foreach (var line in lines)
        {
            content.Append(" (").Append(line).Append(") Tj 0 -16 Td");
        }

        content.Append(" ET");
        var stream = Encoding.Latin1.GetBytes(content.ToString());
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length {stream.Length} >>\nstream\n{Encoding.Latin1.GetString(stream)}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        ];
        var pdf = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = pdf.Length;
        pdf.Append(
            CultureInfo.InvariantCulture,
            $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n"
        );
        foreach (var offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(
            CultureInfo.InvariantCulture,
            $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"
        );
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }

    /// <summary>Finds the name only where the city is mentioned (i.e. in the text file).</summary>
    private sealed class OnlyWithCity : IEntityExtractor
    {
        public int MaxChunkChars => 4000;

        public Task<string> ExtractRawAsync(
            string text,
            IProgress<InferenceProgress>? progress,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                text.Contains("Olten", StringComparison.Ordinal)
                    ? """[{"text": "Zora Blumenthal", "type": "PERSON"}]"""
                    : "[]"
            );
    }

    [Fact]
    public async Task A_case_with_a_pdf_and_a_text_is_anonymized_together()
    {
        // The file name contains the name, like real file names often do.
        var pdfPath = Path.Combine(_root, "Blumenthal_Brief.pdf");
        File.WriteAllBytes(
            pdfPath,
            SyntheticPdf("Telefonnotiz vom 3. Mai", "Zora Blumenthal ruft wegen der Rechnung an.")
        );
        var output = Path.Combine(_root, "out");
        Directory.CreateDirectory(output);

        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var (window, main, services) = Start();
                var workspace = await OpenSessionAsync(main);
                workspace.NewCaseName = "Sammlung";
                workspace.CreateCaseCommand.Execute(null);
                var input = workspace.Input;

                _ui.FilesToOpen = [pdfPath, InputFile];
                await input.OpenFileCommand.ExecuteAsync(null);
                Assert.Equal(2, input.Documents.Count);
                input.SelectedDocument = input.Documents[0];
                Assert.True(input.IsReadOnly);
                Assert.Equal(
                    "Telefonnotiz vom 3. Mai\nZora Blumenthal ruft wegen der Rechnung an.",
                    input.Text
                );

                // The model finds the name only in the text; the PDF gets it from the case.
                services.ExtractorOverride = new OnlyWithCity();
                await input.DetectCommand.ExecuteAsync(null);
                Assert.Null(input.Error);
                var review = workspace.Review;
                Assert.True(review.HasSeveralDocuments);
                var group = Assert.Single(review.Groups, g => g.Text == "Zora Blumenthal");
                Assert.Equal(2, group.DocumentCount);
                Assert.Equal("[PERSON_1]", group.Placeholder);

                // Nothing can be exported before the review is confirmed.
                Assert.False(review.SaveAllCommand.CanExecute(null));
                review.ApproveAllCommand.Execute(null);
                review.Confirmed = true;

                _ui.FolderPath = output;
                await review.SaveAllCommand.ExecuteAsync(null);
                Assert.Equal(
                    ["document-1-anonymized.pdf", "document-2-anonymized.txt"],
                    Directory.GetFiles(output).Select(f => Path.GetFileName(f)).Order().ToArray()
                );
                var pdf = File.ReadAllBytes(Path.Combine(output, "document-1-anonymized.pdf"));
                var pdfText = PdfTextReader.Read(pdf).Text;
                Assert.Contains(
                    "[PERSON_1] ruft wegen der Rechnung an.",
                    pdfText,
                    StringComparison.Ordinal
                );
                Assert.DoesNotContain("Blumenthal", pdfText, StringComparison.Ordinal);
                Assert.DoesNotContain(
                    "Blumenthal",
                    Encoding.Latin1.GetString(pdf),
                    StringComparison.Ordinal
                );
                var text = File.ReadAllText(Path.Combine(output, "document-2-anonymized.txt"));
                Assert.StartsWith("[PERSON_1] aus", text, StringComparison.Ordinal);

                // Existing files are never overwritten.
                await review.SaveAllCommand.ExecuteAsync(null);
                Assert.Contains(
                    "nothing was overwritten",
                    review.Message,
                    StringComparison.Ordinal
                );

                // The shown document can be saved as PDF and copied.
                review.SelectedDocument = review.Documents[0];
                Assert.True(review.SavePdfCommand.CanExecute(null));
                _ui.SavePdfPath = Path.Combine(_root, "single.pdf");
                await review.SavePdfCommand.ExecuteAsync(null);
                Assert.True(File.Exists(_ui.SavePdfPath));
                await review.CopyCommand.ExecuteAsync(null);
                Assert.Equal(
                    "Telefonnotiz vom 3. Mai\n[PERSON_1] ruft wegen der Rechnung an.",
                    _ui.Clipboard
                );

                // One review counts its documents once, however often it is exported.
                Assert.Equal(2, workspace.CurrentCase!.DocumentCount);
                Assert.Equal(
                    "Zora Blumenthal",
                    workspace.CurrentCase.Dictionary.Resolve("PERSON_1")
                );
                Close(window, services);

                // After a restart, the documents are back, the PDF from the session.
                (window, main, services) = Start();
                var picker = Assert.IsType<SessionPickerViewModel>(main.Current);
                Assert.Single(picker.Recent).OpenCommand.Execute(null);
                workspace = Assert.IsType<WorkspaceViewModel>(main.Current);
                input = workspace.Input;
                Assert.Equal(
                    ["Blumenthal_Brief.pdf", "brief.txt"],
                    input.Documents.Select(d => d.Name)
                );
                Assert.Contains("Zora Blumenthal ruft", input.Text, StringComparison.Ordinal);

                // Removing the PDF deletes the stored copy.
                var stored = Path.Combine(SessionDir, "cases", workspace.CurrentCase!.Id);
                Assert.Single(Directory.GetFiles(stored, "*.pdf"));
                input.RemoveDocumentCommand.Execute(null);
                await input.ConfirmCommand.ExecuteAsync(null);
                Assert.Empty(Directory.GetFiles(stored));
                Close(window, services);
                return true;
            },
            CancellationToken.None
        );
    }

    [Fact]
    public async Task Autosave_only_writes_when_the_text_changed()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var (window, main, services) = Start();
                var workspace = await OpenSessionAsync(main);
                workspace.NewCaseName = "Autosave";
                workspace.CreateCaseCommand.Execute(null);
                var input = workspace.Input;
                var caseFile = workspace.CurrentCase!;

                input.Text = "Erste Fassung.";
                input.FlushDraft();
                var revision = caseFile.Revision;

                // Typing and undoing leaves the text unchanged: nothing is written.
                input.Text = "Erste Fassung!";
                input.Text = "Erste Fassung.";
                input.FlushDraft();
                Assert.Equal(revision, caseFile.Revision);

                input.Text = "Zweite Fassung.";
                input.FlushDraft();
                Assert.Equal(revision + 1, caseFile.Revision);
                Close(window, services);
                return true;
            },
            CancellationToken.None
        );
    }

    [Fact]
    public async Task Encrypted_session_asks_for_the_password_and_keeps_no_plaintext_on_disk()
    {
        const string password = "synthetic password 123";
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var (window, main, services) = Start();
                var workspace = await TestSession.OpenAsync(main, SessionDir, password);
                Assert.Equal("SESSION · ENCRYPTED", workspace.SessionLabel);
                workspace.NewCaseName = "Synthetischer Fall";
                workspace.CreateCaseCommand.Execute(null);
                await workspace.Input.OpenFileCommand.ExecuteAsync(null);
                Close(window, services);

                // Reopening from the recent list asks for the password.
                (window, main, services) = Start();
                var picker = Assert.IsType<SessionPickerViewModel>(main.Current);
                var recent = Assert.Single(picker.Recent);
                Assert.True(recent.IsEncrypted);
                recent.OpenCommand.Execute(null);
                Assert.True(picker.IsUnlocking);

                picker.Password = "wrong password!";
                await picker.ConfirmUnlockCommand.ExecuteAsync(null);
                Assert.Equal("Wrong password.", picker.Error);
                Assert.IsType<SessionPickerViewModel>(main.Current);

                picker.Password = password;
                await picker.ConfirmUnlockCommand.ExecuteAsync(null);
                workspace = Assert.IsType<WorkspaceViewModel>(main.Current);
                Assert.Equal("Synthetischer Fall", workspace.SelectedCase?.Name);
                Assert.Equal(SyntheticText, workspace.Input.Text);
                Assert.Equal("", picker.Password);
                Close(window, services);
                return true;
            },
            CancellationToken.None
        );

        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            if (file == InputFile)
            {
                continue;
            }

            var bytes = File.ReadAllBytes(file);
            foreach (var secret in new[] { "Blumenthal", "Velowerkstatt", "Synthetischer" })
            {
                Assert.False(
                    bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) >= 0,
                    $"\"{secret}\" found in plaintext in {Path.GetFileName(file)}"
                );
            }
        }
    }

    /// <summary>Extractor which waits until the test lets it finish.</summary>
    private sealed class GatedExtractor : IEntityExtractor
    {
        public TaskCompletionSource Gate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaxChunkChars => 4000;

        public async Task<string> ExtractRawAsync(
            string text,
            IProgress<InferenceProgress>? progress,
            CancellationToken cancellationToken
        )
        {
            await Gate.Task.WaitAsync(cancellationToken);
            return text.Contains("Zora Blumenthal", StringComparison.Ordinal)
                ? """[{"text": "Zora Blumenthal", "type": "PERSON"}]"""
                : "[]";
        }
    }

    [Fact]
    public async Task Detection_result_never_goes_into_another_case()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
        await session.Dispatch(
            async () =>
            {
                var (window, main, services) = Start();
                var workspace = await OpenSessionAsync(main);
                workspace.NewCaseName = "Fall B";
                workspace.CreateCaseCommand.Execute(null);
                workspace.NewCaseName = "Fall A";
                workspace.CreateCaseCommand.Execute(null);
                await workspace.Input.OpenFileCommand.ExecuteAsync(null);

                // While the detection runs, the case cannot be switched or deleted, and the
                // session cannot be closed.
                var extractor = new GatedExtractor();
                services.ExtractorOverride = extractor;
                var detection = workspace.Input.DetectCommand.ExecuteAsync(null);
                Assert.True(workspace.IsDetecting);
                Assert.False(workspace.CanSwitchCase);
                Assert.False(workspace.DeleteCaseCommand.CanExecute(null));
                Assert.False(workspace.CloseSessionCommand.CanExecute(null));
                workspace.NewCaseName = "Fall C";
                Assert.False(workspace.CreateCaseCommand.CanExecute(null));

                // Even if the case changes anyway, the result is discarded.
                workspace.SelectedCase = workspace.Cases.Single(c => c.Name == "Fall B");
                extractor.Gate.SetResult();
                await detection;
                Assert.False(workspace.IsDetecting);
                Assert.Contains("discarded", workspace.Input.Error, StringComparison.Ordinal);
                Assert.False(workspace.Review.HasDocument);
                Assert.Empty(workspace.CurrentCase!.Dictionary.Entities);

                // A normal detection goes to the review of the case it ran on.
                workspace.SelectedCase = workspace.Cases.Single(c => c.Name == "Fall A");
                extractor = new GatedExtractor();
                services.ExtractorOverride = extractor;
                extractor.Gate.SetResult();
                await workspace.Input.DetectCommand.ExecuteAsync(null);
                Assert.Null(workspace.Input.Error);
                Assert.True(workspace.Review.HasDocument);
                Close(window, services);
                return true;
            },
            CancellationToken.None
        );
    }
}
