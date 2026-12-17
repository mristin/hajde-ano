using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HajdeAno.App.Services;
using HajdeAno.Core;
using HajdeAno.Core.Documents;
using HajdeAno.Core.Llm;
using HajdeAno.Core.Storage;

namespace HajdeAno.App.ViewModels;

/// <summary>A document of the case in the list on the Input screen.</summary>
public sealed partial class DocumentItemViewModel(CaseDocument document) : ViewModelBase
{
    public CaseDocument Document { get; } = document;

    public string Name => Document.Name;

    public bool IsPdf => Document.Kind == DocumentKind.Pdf;

    public string KindLabel => IsPdf ? "PDF" : "Text";

    /// <summary>The bytes of a PDF, loaded from the session when needed.</summary>
    public byte[]? Pdf { get; set; }

    /// <summary>The text of a PDF as read for detection.</summary>
    public PdfText? PdfText { get; set; }

    /// <summary>Why a PDF could not be read (no private content).</summary>
    public string? LoadError { get; set; }

    /// <summary>Pages, warnings, … (no private content).</summary>
    [ObservableProperty]
    private string _details = "";

    /// <summary>The text that detection works on.</summary>
    public string Text => IsPdf ? PdfText?.Text ?? "" : Document.Text ?? "";

    /// <summary>The pages of a PDF for the preview (null if they cannot be drawn).</summary>
    [ObservableProperty]
    private PdfPagesViewModel? _pages;

    public void DisposePages()
    {
        Pages?.Dispose();
        Pages = null;
    }
}

/// <summary>
/// Screen 2: the documents of the case (texts and PDFs). Text documents are edited here;
/// PDFs show the text that is read from them. Detection runs on all documents together.
/// </summary>
public sealed partial class InputViewModel : ViewModelBase, IDisposable
{
    private readonly WorkspaceViewModel _workspace;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _stopwatch = new();
    private readonly DispatcherTimer _autosave;
    private CancellationTokenSource? _cts;
    private CaseFile? _draftCase;
    private bool _dirty;
    private bool _loadingDraft;
    private DateTime _firstUnsavedChange;

    /// <summary>Save after this pause in typing…</summary>
    public static readonly TimeSpan AutosaveDelay = TimeSpan.FromSeconds(1);

    /// <summary>…but at least this often while typing continuously.</summary>
    public static readonly TimeSpan AutosaveMaxDelay = TimeSpan.FromSeconds(10);

    public InputViewModel(WorkspaceViewModel workspace)
    {
        _workspace = workspace;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => UpdateElapsed();
        _autosave = new DispatcherTimer { Interval = AutosaveDelay };
        _autosave.Tick += (_, _) => FlushDraft();
        RefreshModelInfo();
    }

    public void Dispose()
    {
        _timer.Stop();
        _autosave.Stop();
        _cts?.Dispose();
    }

    public WorkspaceViewModel Workspace => _workspace;

    public ObservableCollection<DocumentItemViewModel> Documents { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsReadOnly),
        nameof(IsTextLocked),
        nameof(HasDocument),
        nameof(ShowPdfPages),
        nameof(ShowTextBox)
    )]
    [NotifyCanExecuteChangedFor(
        nameof(RemoveDocumentCommand),
        nameof(MoveUpCommand),
        nameof(MoveDownCommand)
    )]
    private DocumentItemViewModel? _selectedDocument;

    /// <summary>The text of a PDF cannot be edited: it must match the PDF.</summary>
    public bool IsReadOnly => SelectedDocument?.IsPdf == true;

    /// <summary>
    /// The text box cannot be edited: a PDF, or a detection is running (it works on the
    /// texts as they were when it started; a change would not be in its result).
    /// </summary>
    public bool IsTextLocked => IsReadOnly || IsBusy;

    /// <summary>
    /// Documents can be added, removed and moved: not while a detection runs, whose result
    /// must match the documents of the case.
    /// </summary>
    public bool CanChangeDocuments => !IsBusy;

    /// <summary>Show PDF documents as pages (otherwise as the text read from them).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPdfPages), nameof(ShowTextBox), nameof(ShowAsText))]
    private bool _showPages = true;

    /// <summary>The opposite of <see cref="ShowPages"/>, for the "Text" switch.</summary>
    public bool ShowAsText
    {
        get => !ShowPages;
        set => ShowPages = !value;
    }

    public bool ShowPdfPages => IsReadOnly && ShowPages && SelectedDocument?.Pages is not null;

    public bool ShowTextBox => !ShowPdfPages;

    public bool HasDocument => SelectedDocument is not null;

    /// <summary>The text of the selected document.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DetectCommand))]
    private string _text = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(
        nameof(DetectCommand),
        nameof(CancelCommand),
        nameof(NewCommand),
        nameof(OpenFileCommand),
        nameof(RemoveDocumentCommand),
        nameof(MoveUpCommand),
        nameof(MoveDownCommand)
    )]
    [NotifyPropertyChangedFor(nameof(IsTextLocked), nameof(CanChangeDocuments))]
    private bool _isBusy;

    /// <summary>Whether the text has been saved (shown next to the text box).</summary>
    [ObservableProperty]
    private string? _draftStatus;

    partial void OnSelectedDocumentChanged(
        DocumentItemViewModel? oldValue,
        DocumentItemViewModel? newValue
    )
    {
        if (_loadingDraft)
        {
            return;
        }

        // Save the text of the document that is left before showing the next one.
        if (oldValue is not null && _dirty)
        {
            SaveText(oldValue);
        }

        ShowSelected();
    }

    /// <summary>Show the text of the selected document (without marking it as changed).</summary>
    private void ShowSelected()
    {
        var item = SelectedDocument;
        if (item is { IsPdf: true })
        {
            EnsurePdfLoaded(item);
        }

        _loadingDraft = true;
        try
        {
            Text = item?.Text ?? "";
        }
        finally
        {
            _loadingDraft = false;
        }

        Error = item?.LoadError;
        DetectCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowPdfPages));
        OnPropertyChanged(nameof(ShowTextBox));
    }

    partial void OnTextChanged(string value)
    {
        if (_loadingDraft || _draftCase is null)
        {
            return;
        }

        // Typing into an empty case creates a text document.
        if (SelectedDocument is null)
        {
            var document = NewTextDocument();
            _draftCase.Documents.Add(document);
            var item = new DocumentItemViewModel(document);
            Documents.Add(item);
            _loadingDraft = true;
            try
            {
                SelectedDocument = item;
            }
            finally
            {
                _loadingDraft = false;
            }
        }

        if (SelectedDocument.IsPdf)
        {
            return;
        }

        if (!_dirty)
        {
            _dirty = true;
            _firstUnsavedChange = DateTime.UtcNow;
        }

        DraftStatus = "Unsaved changes…";
        if (DateTime.UtcNow - _firstUnsavedChange >= AutosaveMaxDelay)
        {
            FlushDraft();
            return;
        }

        _autosave.Stop();
        _autosave.Start();
    }

    private CaseDocument NewTextDocument()
    {
        var used = Documents.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
        var n = 1;
        while (used.Contains($"Text {n}"))
        {
            n++;
        }

        return new CaseDocument { Name = $"Text {n}", Kind = DocumentKind.Text };
    }

    /// <summary>Switch to the documents of another case, saving the current one first.</summary>
    public void LoadDraft(CaseFile? caseFile)
    {
        FlushDraft();
        _draftCase = caseFile;
        CancelConfirm();
        _loadingDraft = true;
        try
        {
            foreach (var d in Documents)
            {
                d.DisposePages();
            }

            Documents.Clear();
            foreach (var d in caseFile?.Documents ?? [])
            {
                Documents.Add(new DocumentItemViewModel(d));
            }

            SelectedDocument = Documents.FirstOrDefault();
        }
        finally
        {
            _loadingDraft = false;
        }

        ShowSelected();
        DraftStatus = Documents.Count == 0 ? null : "Restored from the case.";
    }

    /// <summary>
    /// Save pending changes of the selected text document into the case file. Nothing is
    /// written if the text did not actually change. Errors are reported, never thrown,
    /// since this also runs from a timer and when the window closes.
    /// </summary>
    public void FlushDraft()
    {
        _autosave.Stop();
        if (!_dirty || SelectedDocument is null)
        {
            return;
        }

        SaveText(SelectedDocument);
    }

    private void SaveText(DocumentItemViewModel item)
    {
        _autosave.Stop();
        var session = _workspace.Services.Session;
        if (_draftCase is null || session is null || item.IsPdf)
        {
            _dirty = false;
            return;
        }

        var text = Text;
        if (text == (item.Document.Text ?? ""))
        {
            _dirty = false;
            DraftStatus = "Saved in the case.";
            return;
        }

        var previous = item.Document.Text;
        item.Document.Text = text;
        try
        {
            session.Save(_draftCase);
            _dirty = false;
            DraftStatus = "Saved in the case.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Keep the changes pending; the next change or flush tries again.
            item.Document.Text = previous;
            DraftStatus =
                $"Could not save the text ({e.GetType().Name}). Retrying on the next change.";
        }
    }

    /// <summary>Save the list of documents of the case.</summary>
    private void SaveCase()
    {
        var session = _workspace.Services.Session;
        if (_draftCase is null || session is null)
        {
            return;
        }

        try
        {
            session.Save(_draftCase);
            DraftStatus = "Saved in the case.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Error = $"Could not save the case ({e.GetType().Name}).";
        }
    }

    /// <summary>Drop the documents without saving (used before deleting their case).</summary>
    public void ForgetDraft()
    {
        _autosave.Stop();
        _dirty = false;
        _draftCase = null;
        CancelConfirm();
        _loadingDraft = true;
        try
        {
            foreach (var d in Documents)
            {
                d.DisposePages();
            }

            Documents.Clear();
            SelectedDocument = null;
            Text = "";
        }
        finally
        {
            _loadingDraft = false;
        }

        DraftStatus = null;
    }

    /// <summary>Load the bytes and the text of a PDF document from the session.</summary>
    private void EnsurePdfLoaded(DocumentItemViewModel item)
    {
        if (item.PdfText is not null || item.LoadError is not null)
        {
            return;
        }

        var session = _workspace.Services.Session;
        if (session is null || _draftCase is null)
        {
            return;
        }

        try
        {
            item.Pdf ??= session.LoadDocumentData(_draftCase.Id, item.Document.Id);
            SetPdf(item, item.Pdf, PdfTextReader.Read(item.Pdf));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The message of the reader never contains content of the PDF.
            item.LoadError = $"The PDF cannot be read: {e.Message}";
            item.Details = "PDF · cannot be read";
        }
    }

    private static void SetPdf(DocumentItemViewModel item, byte[] pdf, PdfText text)
    {
        item.Pdf = pdf;
        item.PdfText = text;
        item.DisposePages();
        try
        {
            item.Pages = PdfPagesViewModel.Open(pdf);
        }
        catch (InvalidDataException)
        {
            // Shown as text instead; detection does not need the pages.
            item.Pages = null;
        }

        var details = $"PDF · {text.PageCount} page(s)";
        if (text.PagesWithoutText.Count > 0)
        {
            details +=
                $" · no text on page(s) {string.Join(", ", text.PagesWithoutText)} (scan without OCR)";
        }

        item.Details = details;
    }

    [ObservableProperty]
    private string? _progress;

    /// <summary>Overall progress in percent.</summary>
    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    [ObservableProperty]
    private string? _elapsed;

    [ObservableProperty]
    private string? _error;

    /// <summary>Which model will be used, and where it is.</summary>
    [ObservableProperty]
    private string _modelInfo = "";

    public void RefreshModelInfo() => ModelInfo = ModelService.Describe();

    private void UpdateElapsed()
    {
        var t = _stopwatch.Elapsed;
        Elapsed = $"Elapsed {(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    private void SetProgress(string message, double? fraction)
    {
        Progress = message;
        IsProgressIndeterminate = fraction is null;
        if (fraction is not null)
        {
            ProgressValue = Math.Round(fraction.Value * 100, 1);
        }
    }

    /// <summary>A question waiting for the user's confirmation (null if none).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirming))]
    private string? _confirmQuestion;

    public bool IsConfirming => ConfirmQuestion is not null;

    private Func<Task>? _confirmedAction;

    [RelayCommand]
    private async Task ConfirmAsync()
    {
        var action = _confirmedAction;
        ConfirmQuestion = null;
        _confirmedAction = null;
        if (action is not null)
        {
            await action();
        }
    }

    [RelayCommand]
    private void CancelConfirm()
    {
        ConfirmQuestion = null;
        _confirmedAction = null;
    }

    /// <summary>Add an empty text document to the case.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeDocuments))]
    private Task NewAsync()
    {
        if (IsBusy)
        {
            return Task.CompletedTask;
        }

        if (_draftCase is null)
        {
            Error = "Create or select a case first.";
            return Task.CompletedTask;
        }

        FlushDraft();
        var document = NewTextDocument();
        _draftCase.Documents.Add(document);
        SaveCase();
        var item = new DocumentItemViewModel(document);
        Documents.Add(item);
        SelectedDocument = item;
        return Task.CompletedTask;
    }

    /// <summary>Add files (text, Markdown or PDF) to the case as documents.</summary>
    [RelayCommand(CanExecute = nameof(CanChangeDocuments))]
    private async Task OpenFileAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (_draftCase is null)
        {
            Error = "Create or select a case first.";
            return;
        }

        var paths = await _workspace.Ui.PickInputFilesAsync();
        if (paths.Count == 0)
        {
            return;
        }

        FlushDraft();
        var session = _workspace.Services.Session;
        DocumentItemViewModel? last = null;
        var failed = 0;
        foreach (var path in paths)
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(path);
                var name = Path.GetFileName(path);
                if (IsPdf(path, bytes))
                {
                    var text = await Task.Run(() => PdfTextReader.Read(bytes));
                    var document = new CaseDocument { Name = name, Kind = DocumentKind.Pdf };
                    session?.SaveDocumentData(_draftCase.Id, document.Id, bytes);
                    _draftCase.Documents.Add(document);
                    last = new DocumentItemViewModel(document);
                    SetPdf(last, bytes, text);
                }
                else
                {
                    var document = new CaseDocument
                    {
                        Name = name,
                        Kind = DocumentKind.Text,
                        Text = await File.ReadAllTextAsync(path),
                    };
                    _draftCase.Documents.Add(document);
                    last = new DocumentItemViewModel(document);
                }

                Documents.Add(last);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }

        SaveCase();
        if (last is not null)
        {
            SelectedDocument = last;
        }

        // The message may contain the path, which may contain names: never show it.
        Error = failed == 0 ? null : $"{failed} file(s) could not be read.";
    }

    private static bool IsPdf(string path, byte[] bytes) =>
        path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
        || bytes.AsSpan().StartsWith("%PDF"u8);

    private bool CanRemoveDocument() => !IsBusy && SelectedDocument is not null;

    /// <summary>Remove the selected document from the case (asks first).</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveDocument))]
    private void RemoveDocument()
    {
        var item = SelectedDocument;
        if (item is null || _draftCase is null)
        {
            return;
        }

        ConfirmQuestion =
            $"Remove the document \"{item.Name}\" from the case? Its text{(item.IsPdf ? " and the stored PDF" : "")} will be deleted.";
        _confirmedAction = () =>
        {
            // Confirmed only after a detection started: the documents stay as they are.
            if (IsBusy)
            {
                Error =
                    "Wait for the detection to finish (or cancel it) before removing a document.";
                return Task.CompletedTask;
            }

            _autosave.Stop();
            _dirty = false;
            _draftCase.Documents.Remove(item.Document);
            if (item.IsPdf)
            {
                try
                {
                    _workspace.Services.Session?.DeleteDocumentData(
                        _draftCase.Id,
                        item.Document.Id
                    );
                }
                catch (IOException e)
                {
                    Error = $"Could not delete the stored PDF ({e.GetType().Name}).";
                }
            }

            SaveCase();
            var index = Documents.IndexOf(item);
            _loadingDraft = true;
            try
            {
                Documents.Remove(item);
                item.DisposePages();
                SelectedDocument =
                    Documents.Count == 0 ? null : Documents[Math.Min(index, Documents.Count - 1)];
            }
            finally
            {
                _loadingDraft = false;
            }

            ShowSelected();
            return Task.CompletedTask;
        };
    }

    private bool CanMoveUp() => !IsBusy && SelectedDocument is { } d && Documents.IndexOf(d) > 0;

    private bool CanMoveDown() =>
        !IsBusy && SelectedDocument is { } d && Documents.IndexOf(d) < Documents.Count - 1;

    /// <summary>Move the selected document up (the order numbers the placeholders).</summary>
    [RelayCommand(CanExecute = nameof(CanMoveUp))]
    private void MoveUp() => Move(-1);

    [RelayCommand(CanExecute = nameof(CanMoveDown))]
    private void MoveDown() => Move(1);

    private void Move(int delta)
    {
        var item = SelectedDocument;
        if (item is null || _draftCase is null || IsBusy)
        {
            return;
        }

        FlushDraft();
        var index = Documents.IndexOf(item);
        var target = index + delta;
        if (target < 0 || target >= Documents.Count)
        {
            return;
        }

        _loadingDraft = true;
        try
        {
            Documents.Move(index, target);
            _draftCase.Documents.Remove(item.Document);
            _draftCase.Documents.Insert(target, item.Document);
            SelectedDocument = item;
        }
        finally
        {
            _loadingDraft = false;
        }

        SaveCase();
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Export the original text of the selected document to a file outside the session.
    /// The documents of the case are always saved automatically in the session.
    /// </summary>
    [RelayCommand]
    private async Task SaveAsAsync()
    {
        var path = await _workspace.Ui.PickSaveTextFileAsync("case.txt");
        if (path is null)
        {
            return;
        }

        try
        {
            await AtomicFile.WriteAsync(
                path,
                System.Text.Encoding.UTF8.GetBytes(Text),
                ownerOnly: false
            );
            Error = null;
            DraftStatus = "Exported to the file.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The message may contain the path, which may contain names.
            Error = $"Could not save the file ({e.GetType().Name}).";
        }
    }

    private bool CanDetect() =>
        !IsBusy
        && (
            !string.IsNullOrWhiteSpace(Text)
            || Documents.Any(d => d.IsPdf || !string.IsNullOrWhiteSpace(d.Document.Text))
        );

    /// <summary>
    /// Detect in all documents of the case. A review that is already there is replaced,
    /// so ask first (decisions reach the case only when the text is exported).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDetect))]
    private Task DetectAsync()
    {
        var review = _workspace.Review;
        if (review.Documents.Count == 0)
        {
            return RunDetectionAsync();
        }

        ConfirmQuestion = review.HasUnexportedDecisions
            ? "Detect again? The current review is replaced, and the decisions you made since the last export are lost (they go into the case dictionary only when you copy or save the anonymized text)."
            : "Detect again? The current review is replaced by a new one (what you exported is in the case dictionary).";
        _confirmedAction = RunDetectionAsync;
        return Task.CompletedTask;
    }

    /// <summary>
    /// The documents to review: those with text, PDFs read. Null (with the reason) if
    /// there are none or a PDF cannot be read.
    /// </summary>
    private List<ReviewDocumentViewModel>? ReviewDocuments(out string? error)
    {
        error = null;
        var documents = new List<ReviewDocumentViewModel>();
        foreach (var item in Documents)
        {
            if (item.IsPdf)
            {
                EnsurePdfLoaded(item);
                if (item.LoadError is not null)
                {
                    error = $"\"{item.Name}\": {item.LoadError}";
                    return null;
                }
            }

            if (!string.IsNullOrWhiteSpace(item.Text))
            {
                documents.Add(
                    new ReviewDocumentViewModel(item.Document, item.Text, item.Pdf, item.PdfText)
                );
            }
        }

        if (documents.Count == 0)
        {
            error =
                "There is no text to check: the documents are empty (a scanned PDF needs OCR first).";
            return null;
        }

        return documents;
    }

    /// <summary>
    /// Restore the saved review of the case (no new detection needed), if it still fits
    /// the documents. Returns a message for the user, or null if there was no review.
    /// </summary>
    public string? RestoreReview()
    {
        if (_draftCase?.Review is null)
        {
            return null;
        }

        var documents = ReviewDocuments(out _);
        return
            documents is not null
            && _workspace.Review.Restore(
                _draftCase,
                documents,
                _workspace.Services.Settings.ToOptions()
            )
            ? "The review of the case was restored."
            : "The documents changed since the last review: detect the private information again.";
    }

    private async Task RunDetectionAsync()
    {
        var caseFile = _workspace.CurrentCase;
        if (caseFile is null)
        {
            Error = "Create or select a case first.";
            return;
        }

        FlushDraft();
        Error = null;
        var documents = ReviewDocuments(out var error);
        if (documents is null)
        {
            Error = error;
            return;
        }

        IsBusy = true;
        _workspace.IsDetecting = true;
        RefreshModelInfo();
        _cts = new CancellationTokenSource();
        _stopwatch.Restart();
        UpdateElapsed();
        _timer.Start();
        try
        {
            var settings = _workspace.Services.Settings;
            IEntityExtractor? extractor = _workspace.Services.ExtractorOverride;
            if (extractor is null)
            {
                var models = _workspace.Services.Models;
                SetProgress(
                    models.IsLoadedFor(settings)
                        ? "The model is already loaded."
                        : "Loading the model…",
                    models.IsLoadedFor(settings) ? 0 : null
                );
                try
                {
                    extractor = await models.GetAsync(settings, _cts.Token);
                }
                catch (FileNotFoundException e)
                {
                    Error = e.Message;
                    return;
                }
            }

            var texts = documents.Select(d => d.Text).ToList();
            var working = caseFile.Dictionary.Clone();
            var preexisting = working.Entities.Select(e => e.Id).ToHashSet();
            var anonymizer = new Anonymizer(extractor, settings.ToOptions());

            // Reports arrive for every generated token; only show the latest one.
            AnalysisProgress? latest = null;
            var pending = 0;
            var progress = new SyncProgress<AnalysisProgress>(p =>
            {
                latest = p;
                if (Interlocked.Exchange(ref pending, 1) == 0)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        Interlocked.Exchange(ref pending, 0);
                        // Not after the end: a late report must not replace "Cancelled.".
                        if (latest is { } l && _cts is { IsCancellationRequested: false })
                        {
                            SetProgress(l.Message, l.Fraction);
                        }
                    });
                }
            });

            var token = _cts.Token;
            var results = await Task.Run(
                () => anonymizer.AnalyzeCollectionAsync(texts, working, progress, token),
                token
            );
            if (
                _workspace.CurrentCase?.Id != caseFile.Id
                || _workspace.Services.Session?.Contains(caseFile.Id) != true
            )
            {
                // Never let the names of one case end up in another (or a deleted) case.
                Error = "The case was changed during detection; the result was discarded.";
                return;
            }

            for (var i = 0; i < documents.Count; i++)
            {
                documents[i].SetResult(results[i]);
            }

            // Codes on the pages (QR codes, barcodes) may hold names and addresses too.
            SetProgress("Looking for QR codes and barcodes…", null);
            foreach (var document in documents)
            {
                if (document.Pdf is { } pdf)
                {
                    document.Codes = await Task.Run(() => PdfCodes.Find(pdf, token), token);
                    if (document.Codes.Count > 0)
                    {
                        document.Warnings.Add(
                            $"{document.Codes.Count} QR code(s) or barcode(s) found: they are erased in the anonymized PDF (marked green; right-click one to copy its content or to leave it)."
                        );
                    }
                }
            }

            _workspace.Review.Load(
                caseFile.Id,
                documents,
                working,
                preexisting,
                anonymizer.Options
            );

            // A detection takes long: keep its result right away.
            _workspace.Review.FlushReview();
            _workspace.SelectedTab = WorkspaceViewModel.ReviewTab;
            var total = _stopwatch.Elapsed;
            _workspace.Status =
                $"Detection finished in {(int)total.TotalMinutes}:{total.Seconds:00}.";
            Progress = null;
        }
        catch (OperationCanceledException)
        {
            Progress = "Cancelled.";
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            // Never show exception details that could echo private input.
            Error = $"Detection failed ({e.GetType().Name}).";
        }
#pragma warning disable CA1031 // A failed detection must not crash the program (and print details).
        catch (Exception e)
#pragma warning restore CA1031
        {
            Error = $"Detection failed because of an internal error ({e.GetType().Name}).";
        }
        finally
        {
            _workspace.IsDetecting = false;
            _timer.Stop();
            _stopwatch.Stop();
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private bool CanCancel() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _cts?.Cancel();
}
