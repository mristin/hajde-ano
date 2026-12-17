using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HajdeAno.App.Controls;
using HajdeAno.Core;
using HajdeAno.Core.Documents;
using HajdeAno.Core.Storage;

namespace HajdeAno.App.ViewModels;

/// <summary>All occurrences of the same text mapped to the same placeholder.</summary>
public sealed partial class DetectionGroupViewModel : ViewModelBase
{
    private readonly ReviewViewModel _owner;
    private bool _suppress;

    public DetectionGroupViewModel(
        ReviewViewModel owner,
        List<(ReviewDocumentViewModel Document, Detection Detection)> occurrences
    )
    {
        _owner = owner;
        Occurrences = occurrences;
        Detections = occurrences.Select(o => o.Detection).ToList();
        _category = Detections[0].Category;
    }

    /// <summary>The occurrences in all documents of the case.</summary>
    public List<(ReviewDocumentViewModel Document, Detection Detection)> Occurrences { get; }

    public List<Detection> Detections { get; }

    /// <summary>In how many documents the entity occurs (shown only for several).</summary>
    public int DocumentCount => Occurrences.Select(o => o.Document).Distinct().Count();

    public string Text => TextUtil.NormalizeWhitespace(Detections[0].Text);

    public string Placeholder => Detections[0].Placeholder ?? "";

    public int Count => Detections.Count;

    public string CountText =>
        _owner.Documents.Count > 1 ? $"{Count}× in {DocumentCount} doc." : $"{Count}×";

    /// <summary>How the entity was found, in words for the user.</summary>
    public string Sources =>
        string.Join(", ", Detections.Select(d => SourceLabel(d.Source)).Distinct());

    public static string SourceLabel(DetectionSource source) =>
        source switch
        {
            DetectionSource.Manual => "selected by you",
            DetectionSource.Dictionary => "case dictionary",
            DetectionSource.Fuzzy => "similar to the case dictionary",
            DetectionSource.Llm => "model",
            DetectionSource.Regex => "pattern",
            DetectionSource.SecondPass => "model, second pass",
            _ => source.ToString(),
        };

    /// <summary>Show the first occurrence (double-click on the entity).</summary>
    [RelayCommand]
    private void ShowFirst() => _owner.ShowOccurrence(this, first: true, step: 0);

    /// <summary>Show the next occurrence after the cursor in the case (wraps around).</summary>
    [RelayCommand]
    private void ShowNext() => _owner.ShowOccurrence(this, first: false, step: 1);

    /// <summary>Show the previous occurrence before the cursor in the case (wraps around).</summary>
    [RelayCommand]
    private void ShowPrevious() => _owner.ShowOccurrence(this, first: false, step: -1);

    public bool NeedsReview => Detections.Any(d => d.NeedsReview);

    public string? Note => Detections.Select(d => d.Note).FirstOrDefault(n => n is not null);

    public ReviewStatus Status => Detections[0].Status;

    public bool IsPendingReview => NeedsReview && Status == ReviewStatus.Pending;

    public bool IsApproved => Status == ReviewStatus.Approved;

    public bool IsRejected => Status == ReviewStatus.Rejected;

    public string StatusText =>
        Status switch
        {
            ReviewStatus.Approved => "approved",
            ReviewStatus.Rejected => "kept in clear",
            _ => NeedsReview ? "needs review" : "auto",
        };

    public IReadOnlyList<Category> AllCategories => Categories.All;

    [ObservableProperty]
    private Category _category;

    partial void OnCategoryChanged(Category value)
    {
        if (_suppress)
        {
            return;
        }

        _owner.ChangeCategory(this, value);
    }

    [RelayCommand]
    private void Approve() => _owner.SetStatus(this, ReviewStatus.Approved);

    [RelayCommand]
    private void Reject() => _owner.SetStatus(this, ReviewStatus.Rejected);

    public void Refresh()
    {
        _suppress = true;
        Category = Detections[0].Category;
        _suppress = false;
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>Ranges of an occurrence in the original and in the anonymized text.</summary>
public sealed class OccurrenceEventArgs(int start, int end, int anonymizedStart, int anonymizedEnd)
    : EventArgs
{
    public int Start { get; } = start;

    public int End { get; } = end;

    public int AnonymizedStart { get; } = anonymizedStart;

    public int AnonymizedEnd { get; } = anonymizedEnd;
}

/// <summary>A document under review: its text, its detections and, for a PDF, the PDF.</summary>
public sealed class ReviewDocumentViewModel(
    CaseDocument document,
    string text,
    byte[]? pdf,
    PdfText? pdfText
)
{
    public CaseDocument Document { get; } = document;

    public string Name => Document.Name;

    public bool IsPdf => Pdf is not null;

    public string Label => IsPdf ? $"{Name} (PDF)" : Name;

    public string Text { get; } = text;

    public byte[]? Pdf { get; } = pdf;

    public PdfText? PdfText { get; } = pdfText;

    public List<Detection> Detections { get; set; } = [];

    public List<string> Warnings { get; } = [];

    public void SetResult(AnalysisResult result)
    {
        Detections = result.Detections;
        Warnings.Clear();
        Warnings.AddRange(result.Warnings);
    }

    public string AnonymizedText => Anonymizer.Apply(Text, Detections);

    public override string ToString() => Label;
}

/// <summary>
/// Screen 3: side-by-side review of the detections. A case may have several documents:
/// one of them is shown, the list of entities is shared by all of them, and every decision
/// applies to the whole case.
/// </summary>
public sealed partial class ReviewViewModel(WorkspaceViewModel workspace) : ViewModelBase
{
    private CaseDictionary? _working;
    private HashSet<string> _preexisting = [];
    private AnonymizationOptions _options = new();

    /// <summary>Whether the decisions of this review were saved to the case already.</summary>
    private bool _committed;

    public WorkspaceViewModel Workspace => workspace;

    public ObservableCollection<ReviewDocumentViewModel> Documents { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPdf))]
    [NotifyCanExecuteChangedFor(nameof(SavePdfCommand))]
    private ReviewDocumentViewModel? _selectedDocument;

    partial void OnSelectedDocumentChanged(ReviewDocumentViewModel? value)
    {
        Text = value?.Text ?? "";
        SelectionStart = 0;
        SelectionEnd = 0;
        RefreshDocument();
    }

    /// <summary>Whether there is more than one document (shows the selector).</summary>
    public bool HasSeveralDocuments => Documents.Count > 1;

    public bool IsPdf => SelectedDocument?.IsPdf == true;

    /// <summary>Detections of the shown document.</summary>
    private List<Detection> ShownDetections => SelectedDocument?.Detections ?? [];

    private IEnumerable<Detection> AllDetections => Documents.SelectMany(d => d.Detections);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDocument))]
    private string _text = "";

    [ObservableProperty]
    private IReadOnlyList<TextSegment> _originalSegments = [];

    [ObservableProperty]
    private IReadOnlyList<TextSegment> _anonymizedSegments = [];

    [ObservableProperty]
    private string _anonymizedText = "";

    public ObservableCollection<DetectionGroupViewModel> Groups { get; } = [];

    public ObservableCollection<string> Warnings { get; } = [];

    [ObservableProperty]
    private int _selectionStart;

    [ObservableProperty]
    private int _selectionEnd;

    [ObservableProperty]
    private Category _manualCategory = Category.Person;

    public IReadOnlyList<Category> AllCategories => Categories.All;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(
        nameof(CopyCommand),
        nameof(SavePdfCommand),
        nameof(SaveAllCommand)
    )]
    private bool _confirmed;

    /// <summary>Why "Copy anonymized text" is disabled; shown when the user clicks it anyway.</summary>
    [ObservableProperty]
    private string? _copyHint;

    partial void OnConfirmedChanged(bool value) => UpdateCopyHint();

    partial void OnPendingCountChanged(int value) => UpdateCopyHint();

    /// <summary>The reasons why the text cannot be exported yet (null if it can).</summary>
    public string? CopyBlockedReason
    {
        get
        {
            if (!HasDocument)
            {
                return "There is nothing to copy yet: paste or open the text on the Input tab and click \"Detect private information\".";
            }

            var reasons = new List<string>();
            if (PendingCount > 0)
            {
                reasons.Add(
                    $"decide on the {PendingCount} item(s) marked \"needs review\" (approve them or keep them in clear)"
                );
            }

            if (!Confirmed)
            {
                reasons.Add(
                    HasSeveralDocuments
                        ? "tick the box confirming that you have reviewed the anonymized documents"
                        : "tick the box confirming that you have reviewed the anonymized text"
                );
            }

            return reasons.Count == 0
                ? null
                : "To export the anonymized text, first " + string.Join(", and ", reasons) + ".";
        }
    }

    /// <summary>Called when the user clicks the disabled copy button.</summary>
    public void ExplainWhyCopyIsDisabled() => CopyHint = CopyBlockedReason;

    /// <summary>Keep a shown hint up to date, and hide it once copying is possible.</summary>
    private void UpdateCopyHint()
    {
        OnPropertyChanged(nameof(CopyBlockedReason));
        if (CopyHint is not null)
        {
            CopyHint = CopyBlockedReason;
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(
        nameof(CopyCommand),
        nameof(SavePdfCommand),
        nameof(SaveAllCommand)
    )]
    [NotifyPropertyChangedFor(nameof(ReviewSummary))]
    private int _pendingCount;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(
        nameof(CopyCommand),
        nameof(SavePdfCommand),
        nameof(SaveAllCommand)
    )]
    private bool _isExporting;

    public bool HasDocument => Text.Length > 0;

    public string ReviewSummary =>
        PendingCount == 0
            ? $"{Groups.Count} detected item(s). Nothing left to decide."
            : $"{PendingCount} item(s) need your decision before export.";

    public void Clear()
    {
        _caseId = null;
        _working = null;
        Documents.Clear();
        SelectedDocument = null;
        OnPropertyChanged(nameof(HasSeveralDocuments));
        Groups.Clear();
        Warnings.Clear();
        Confirmed = false;
        Message = null;
        CopyHint = null;
        Refresh();
    }

    /// <summary>Case the reviewed detections belong to.</summary>
    private string? _caseId;

    /// <summary>Review a single text (a case with one text document).</summary>
    public void Load(
        string caseId,
        AnalysisResult result,
        CaseDictionary working,
        HashSet<string> preexisting,
        AnonymizationOptions options
    )
    {
        var document = new ReviewDocumentViewModel(
            new CaseDocument { Name = "Text", Kind = DocumentKind.Text },
            result.Text,
            null,
            null
        );
        document.SetResult(result);
        Load(caseId, [document], working, preexisting, options);
    }

    /// <summary>Review the documents of a case, analyzed together.</summary>
    public void Load(
        string caseId,
        IReadOnlyList<ReviewDocumentViewModel> documents,
        CaseDictionary working,
        HashSet<string> preexisting,
        AnonymizationOptions options
    )
    {
        _caseId = caseId;
        _working = working;
        _preexisting = preexisting;
        _options = options;
        _committed = false;
        Documents.Clear();
        foreach (var d in documents)
        {
            Documents.Add(d);
        }

        OnPropertyChanged(nameof(HasSeveralDocuments));
        Warnings.Clear();
        foreach (var d in documents)
        {
            foreach (var w in d.Warnings.Distinct())
            {
                Warnings.Add(documents.Count > 1 ? $"{d.Name}: {w}" : w);
            }
        }

        Confirmed = false;
        Message = null;
        CopyHint = null;
        SelectedDocument = documents.Count == 0 ? null : documents[0];
        Rebuild();
    }

    private void Rebuild()
    {
        Groups.Clear();
        var occurrences = Documents
            .SelectMany((doc, index) => doc.Detections.Select(d => (doc, d, index)))
            .GroupBy(x => (TextUtil.Key(x.d.Text), x.d.Placeholder))
            .OrderBy(g => g.Min(x => (x.index, x.d.Start)));
        foreach (var g in occurrences)
        {
            Groups.Add(new DetectionGroupViewModel(this, g.Select(x => (x.doc, x.d)).ToList()));
        }

        Refresh();
    }

    private void Refresh()
    {
        PendingCount = Groups.Count(g => g.IsPendingReview);
        OnPropertyChanged(nameof(ReviewSummary));
        UpdateCopyHint();
        RefreshDocument();
    }

    private void RefreshDocument()
    {
        AnonymizedText = Anonymizer.Apply(Text, ShownDetections);
        OriginalSegments = BuildOriginalSegments();
        AnonymizedSegments = BuildAnonymizedSegments();
    }

    private static SegmentKind KindOf(Detection d) =>
        d.Status switch
        {
            ReviewStatus.Rejected => SegmentKind.Rejected,
            ReviewStatus.Pending when d.NeedsReview => SegmentKind.Review,
            _ => SegmentKind.Replaced,
        };

    private List<TextSegment> BuildOriginalSegments()
    {
        var segments = new List<TextSegment>();
        var pos = 0;
        foreach (var d in ShownDetections.OrderBy(d => d.Start))
        {
            if (d.Start > pos)
            {
                segments.Add(new TextSegment(Text[pos..d.Start], SegmentKind.Plain));
            }

            segments.Add(new TextSegment(d.Text, KindOf(d)));
            pos = d.End;
        }

        if (pos < Text.Length)
        {
            segments.Add(new TextSegment(Text[pos..], SegmentKind.Plain));
        }

        return segments;
    }

    private List<TextSegment> BuildAnonymizedSegments()
    {
        var segments = new List<TextSegment>();
        var pos = 0;
        foreach (var d in ShownDetections.OrderBy(d => d.Start))
        {
            if (d.Start > pos)
            {
                segments.Add(new TextSegment(Text[pos..d.Start], SegmentKind.Plain));
            }

            segments.Add(
                d.IsReplaced
                    ? new TextSegment(
                        d.Placeholder!,
                        KindOf(d) == SegmentKind.Review
                            ? SegmentKind.Review
                            : SegmentKind.Placeholder
                    )
                    : new TextSegment(d.Text, SegmentKind.Rejected)
            );
            pos = d.End;
        }

        if (pos < Text.Length)
        {
            segments.Add(new TextSegment(Text[pos..], SegmentKind.Plain));
        }

        return segments;
    }

    /// <summary>
    /// Raised when an occurrence should be brought into view: the range in the original
    /// text and in the anonymized text of the shown document.
    /// </summary>
    public event EventHandler<OccurrenceEventArgs>? OccurrenceShown;

    /// <summary>
    /// Select an occurrence of the entity in the original text, switching to its document
    /// if needed. The occurrences of the case are ordered by document, then by position.
    /// <paramref name="first"/> selects the first one; otherwise the next
    /// (<paramref name="step"/> &gt; 0) or previous one from the cursor (the start of the
    /// selection in the shown document), wrapping around at the ends.
    /// </summary>
    internal void ShowOccurrence(DetectionGroupViewModel group, bool first, int step)
    {
        var ordered = group
            .Occurrences.Select(o =>
                (o.Document, o.Detection, Index: Documents.IndexOf(o.Document))
            )
            .OrderBy(o => o.Index)
            .ThenBy(o => o.Detection.Start)
            .ToList();
        if (ordered.Count == 0)
        {
            return;
        }

        var shown = SelectedDocument is null ? 0 : Documents.IndexOf(SelectedDocument);
        var cursor = Math.Min(SelectionStart, SelectionEnd);
        int index;
        if (first)
        {
            index = 0;
        }
        else if (step > 0)
        {
            index = ordered.FindIndex(o =>
                o.Index > shown || (o.Index == shown && o.Detection.Start > cursor)
            );
            index = index < 0 ? 0 : index;
        }
        else
        {
            index = ordered.FindLastIndex(o =>
                o.Index < shown || (o.Index == shown && o.Detection.Start < cursor)
            );
            index = index < 0 ? ordered.Count - 1 : index;
        }

        var (document, detection, _) = ordered[index];
        if (SelectedDocument != document)
        {
            SelectedDocument = document;
        }

        SelectionStart = detection.Start;
        SelectionEnd = detection.End;
        var (anonymizedStart, anonymizedEnd) = AnonymizedRange(detection);
        Message =
            ordered.Count == 1
                ? null
                : $"\"{group.Text}\": occurrence {index + 1} of {ordered.Count}.";
        OccurrenceShown?.Invoke(
            this,
            new OccurrenceEventArgs(detection.Start, detection.End, anonymizedStart, anonymizedEnd)
        );
    }

    /// <summary>Where a detection of the shown document is in the anonymized text.</summary>
    private (int Start, int End) AnonymizedRange(Detection target)
    {
        var shift = 0;
        foreach (var d in ShownDetections.Where(d => d.IsReplaced).OrderBy(d => d.Start))
        {
            if (d == target)
            {
                return (d.Start + shift, d.Start + shift + d.Placeholder!.Length);
            }

            if (d.End <= target.Start)
            {
                shift += d.Placeholder!.Length - d.Length;
            }
        }

        // Kept in clear: the original text stays where it is, shifted by the replacements.
        return (target.Start + shift, target.End + shift);
    }

    internal void SetStatus(DetectionGroupViewModel group, ReviewStatus status)
    {
        foreach (var d in group.Detections)
        {
            d.Status = status;
        }

        group.Refresh();
        Refresh();
    }

    internal void ChangeCategory(DetectionGroupViewModel group, Category category)
    {
        if (_working is null)
        {
            return;
        }

        foreach (var d in group.Detections)
        {
            d.Category = category;
            d.Placeholder = null;
            d.EntityId = null;
            d.Status = ReviewStatus.Approved;
        }

        Anonymizer.AssignPlaceholders(
            group
                .Occurrences.GroupBy(o => o.Document)
                .Select(g =>
                    (g.Key.Text, (IReadOnlyList<Detection>)g.Select(o => o.Detection).ToList())
                )
                .ToList(),
            _working
        );
        Rebuild();
    }

    [RelayCommand]
    private void ApproveAll()
    {
        foreach (var d in AllDetections.Where(d => d.Status == ReviewStatus.Pending))
        {
            d.Status = ReviewStatus.Approved;
        }

        Rebuild();
    }

    [RelayCommand]
    private void AnonymizeSelection()
    {
        if (_working is null)
        {
            return;
        }

        var start = Math.Min(SelectionStart, SelectionEnd);
        var end = Math.Max(SelectionStart, SelectionEnd);
        if (end <= start || end > Text.Length)
        {
            Message = "Select some text in the original (left) first.";
            return;
        }

        var selected = SelectedDocument!;
        selected.Detections = Anonymizer.AddManual(
            Text,
            selected.Detections,
            start,
            end - start,
            ManualCategory,
            _working
        );

        // The same text in the other documents of the case is anonymized as well.
        var span = Text[start..end].Trim();
        foreach (var other in Documents.Where(d => d != selected))
        {
            foreach (var (s, l) in TextUtil.FindOccurrences(other.Text, span, ignoreCase: false))
            {
                if (!other.Detections.Any(d => d.Overlaps(s, s + l)))
                {
                    // Adds this and all further occurrences in the document.
                    other.Detections = Anonymizer.AddManual(
                        other.Text,
                        other.Detections,
                        s,
                        l,
                        ManualCategory,
                        _working
                    );
                    break;
                }
            }
        }

        Message = null;
        Rebuild();
    }

    private bool CanExport() => HasDocument && PendingCount == 0 && Confirmed && !IsExporting;

    /// <summary>
    /// Save the decisions of the review to the case: the mappings go into the case
    /// dictionary, rejected terms are remembered. Done once per review, at the first export.
    /// </summary>
    private bool Commit()
    {
        var current = workspace.CurrentCase;
        if (_working is null || current is null)
        {
            return false;
        }

        if (current.Id != _caseId)
        {
            Message = "This review belongs to another case; please run the detection again.";
            return false;
        }

        foreach (
            var d in AllDetections.Where(d =>
                d.Status == ReviewStatus.Rejected && d.Source != DetectionSource.Manual
            )
        )
        {
            _working.Ignore(d.Text);
        }

        var used = AllDetections
            .Where(d => d.IsReplaced && d.EntityId is not null)
            .Select(d => d.EntityId!)
            .ToHashSet();
        _working.Prune(_preexisting, used);

        current.Dictionary = _working.Clone();
        if (!_committed)
        {
            current.DocumentCount += Documents.Count;
            _committed = true;
        }

        workspace.SaveCurrentCase();
        workspace.Entities.Reload();
        _preexisting = _working.Entities.Select(e => e.Id).ToHashSet();
        return true;
    }

    /// <summary>
    /// Export: only the reviewed anonymized text leaves the application. The mappings are
    /// committed to the case dictionary.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task CopyAsync()
    {
        if (!Commit())
        {
            return;
        }

        await workspace.Ui.SetClipboardTextAsync(AnonymizedText);
        Message = "Anonymized text copied. The mappings were saved to the case.";
    }

    private bool CanSavePdf() => CanExport() && IsPdf;

    /// <summary>Save the anonymized PDF of the shown document.</summary>
    [RelayCommand(CanExecute = nameof(CanSavePdf))]
    private async Task SavePdfAsync()
    {
        var document = SelectedDocument;
        if (document?.Pdf is null)
        {
            return;
        }

        // A neutral name: the name of the original file may contain a name.
        var path = await workspace.Ui.PickSavePdfFileAsync(
            $"document-{Documents.IndexOf(document) + 1}-anonymized.pdf"
        );
        if (path is null || !Commit())
        {
            return;
        }

        IsExporting = true;
        try
        {
            var pdf = await Task.Run(() =>
                PdfAnonymizer.Anonymize(document.Pdf, document.Detections)
            );
            await File.WriteAllBytesAsync(path, pdf.Pdf);
            Message = "Anonymized PDF saved. The mappings were saved to the case.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Message = ExportError(e);
        }
        finally
        {
            IsExporting = false;
        }
    }

    /// <summary>
    /// The message for a failed export. The messages of the PDF anonymizer never contain
    /// content; other messages may contain a path (with names) and are not shown.
    /// </summary>
    private static string ExportError(Exception e) =>
        e is PdfAnonymizationException
            ? $"The anonymized PDF could not be made: {e.Message}"
            : $"Could not save the file ({e.GetType().Name}).";

    /// <summary>File name of an exported document (neutral: no original file names).</summary>
    private string ExportName(ReviewDocumentViewModel document) =>
        $"document-{Documents.IndexOf(document) + 1}-anonymized{(document.IsPdf ? ".pdf" : ".txt")}";

    /// <summary>
    /// Save every document of the case, anonymized, into a folder: texts as .txt, PDFs as
    /// .pdf. Existing files are never overwritten.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task SaveAllAsync()
    {
        var folder = await workspace.Ui.PickFolderAsync("Folder for the anonymized documents");
        if (folder is null)
        {
            return;
        }

        var existing = Documents
            .Select(ExportName)
            .Where(n => File.Exists(Path.Combine(folder, n)))
            .ToList();
        if (existing.Count > 0)
        {
            Message =
                $"The folder already contains {string.Join(", ", existing)}. Choose another folder; nothing was overwritten.";
            return;
        }

        if (!Commit())
        {
            return;
        }

        IsExporting = true;
        try
        {
            // Make everything first, so that a refused PDF leaves no partial export.
            var outputs = new List<(string Name, byte[] Data)>();
            foreach (var document in Documents)
            {
                var data = document.Pdf is { } pdf
                    ? (await Task.Run(() => PdfAnonymizer.Anonymize(pdf, document.Detections))).Pdf
                    : System.Text.Encoding.UTF8.GetBytes(document.AnonymizedText);
                outputs.Add((ExportName(document), data));
            }

            foreach (var (name, data) in outputs)
            {
                await using var stream = new FileStream(
                    Path.Combine(folder, name),
                    FileMode.CreateNew,
                    FileAccess.Write
                );
                await stream.WriteAsync(data);
            }

            Message =
                $"{outputs.Count} anonymized document(s) saved. The mappings were saved to the case.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Message = ExportError(e);
        }
        finally
        {
            IsExporting = false;
        }
    }
}
