using System.Collections.ObjectModel;
using Avalonia.Threading;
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

    /// <summary>
    /// Will be anonymized: approved, or found with confidence and not rejected (the green
    /// of the text). The "Anonymize" choice of the card.
    /// </summary>
    public bool WillAnonymize
    {
        get => Status == ReviewStatus.Approved || (Status == ReviewStatus.Pending && !NeedsReview);
        set
        {
            if (value && Status != ReviewStatus.Approved)
            {
                Approve();
            }
        }
    }

    /// <summary>Kept in clear: the "Keep in clear" choice of the card.</summary>
    public bool IsKept
    {
        get => IsRejected;
        set
        {
            if (value && !IsRejected)
            {
                Reject();
            }
        }
    }

    public string StatusText =>
        Status switch
        {
            ReviewStatus.Approved => "confirmed",
            ReviewStatus.Rejected => "kept in clear",
            _ => NeedsReview ? "decide: anonymize or keep?" : "found automatically",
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
public sealed class OccurrenceEventArgs(
    int start,
    int end,
    int anonymizedStart,
    int anonymizedEnd,
    int? page = null
) : EventArgs
{
    /// <summary>For a PDF: the page (1-based) where the occurrence starts.</summary>
    public int? Page { get; } = page;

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

    /// <summary>The codes (QR codes, barcodes) of a PDF that are erased in the anonymized PDF.</summary>
    public List<PdfCode> Codes { get; set; } = [];

    public List<string> Warnings { get; } = [];

    public void SetResult(AnalysisResult result)
    {
        Detections = result.Detections;
        Warnings.Clear();
        Warnings.AddRange(result.Warnings);
    }

    public string AnonymizedText => Anonymizer.Apply(Text, Detections);

    /// <summary>The pages of the PDF for the preview (opened when first shown).</summary>
    public PdfPagesViewModel? Pages { get; set; }

    /// <summary>Why the pages cannot be shown (no content of the PDF), if so.</summary>
    public string? PagesError { get; set; }

    public void DisposePages()
    {
        Pages?.Dispose();
        Pages = null;
    }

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

    /// <summary>
    /// Decisions were made since the review was loaded or last exported: they reach the
    /// case only on export, so a new detection would lose them.
    /// </summary>
    public bool HasUnexportedDecisions { get; private set; }

    public WorkspaceViewModel Workspace => workspace;

    public ObservableCollection<ReviewDocumentViewModel> Documents { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPdf), nameof(ShowPdfPages), nameof(ShowTextView))]
    [NotifyCanExecuteChangedFor(nameof(SavePdfCommand))]
    private ReviewDocumentViewModel? _selectedDocument;

    partial void OnSelectedDocumentChanged(ReviewDocumentViewModel? value)
    {
        Text = value?.Text ?? "";
        SelectionStart = 0;
        SelectionEnd = 0;
        _current = null;
        _pdfKey = null;
        AnonymizedPages?.Dispose();
        AnonymizedPages = null;
        AnonymizedPdfStatus = null;
        OriginalPages = OpenPages(value);
        RefreshDocument();
    }

    // ---------------------------------------------------------------------------------
    // PDF previews: the pages of the original with the detections marked, and the pages
    // of the anonymized PDF exactly as it will be saved.
    // ---------------------------------------------------------------------------------

    /// <summary>Show PDF documents as pages (otherwise as text, e.g. to select by hand).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPdfPages), nameof(ShowTextView))]
    private bool _showPages = true;

    partial void OnShowPagesChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAsText));
        RefreshDocument();
    }

    /// <summary>The opposite of <see cref="ShowPages"/>, for the "Text" switch.</summary>
    public bool ShowAsText
    {
        get => !ShowPages;
        set => ShowPages = !value;
    }

    public bool ShowPdfPages => IsPdf && ShowPages && OriginalPages is not null;

    /// <summary>A choice of zoom for the pages: 0 fits the width.</summary>
    public sealed record ZoomOption(string Label, double Factor)
    {
        public override string ToString() => Label;
    }

    public static IReadOnlyList<ZoomOption> ZoomOptions { get; } =
    [new("Fit width", 0), new("100 %", 1), new("150 %", 1.5), new("200 %", 2)];

    /// <summary>Zoom of both page previews.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageScrolling))]
    private ZoomOption _pageZoom = ZoomOptions[0];

    partial void OnPageZoomChanged(ZoomOption value) => ApplyZoom();

    /// <summary>Scroll sideways only when zoomed (fitting the width needs no scrolling).</summary>
    public Avalonia.Controls.Primitives.ScrollBarVisibility PageScrolling =>
        PageZoom.Factor > 0
            ? Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
            : Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;

    private void ApplyZoom()
    {
        if (OriginalPages is not null)
        {
            OriginalPages.Zoom = PageZoom.Factor;
        }

        if (AnonymizedPages is not null)
        {
            AnonymizedPages.Zoom = PageZoom.Factor;
        }
    }

    partial void OnOriginalPagesChanged(PdfPagesViewModel? value) => ApplyZoom();

    partial void OnAnonymizedPagesChanged(PdfPagesViewModel? value) => ApplyZoom();

    public bool ShowTextView => !ShowPdfPages;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPdfPages), nameof(ShowTextView))]
    private PdfPagesViewModel? _originalPages;

    [ObservableProperty]
    private PdfPagesViewModel? _anonymizedPages;

    /// <summary>"Updating…", or why the anonymized PDF cannot be made (no content).</summary>
    [ObservableProperty]
    private string? _anonymizedPdfStatus;

    /// <summary>The group shown in the list (selected when a mark is clicked).</summary>
    [ObservableProperty]
    private DetectionGroupViewModel? _selectedGroup;

    /// <summary>The occurrence that was jumped to (outlined on the pages).</summary>
    private Detection? _current;

    /// <summary>The text of the anonymized PDF shown (to mark its placeholders).</summary>
    private PdfText? _anonymizedPdfText;

    /// <summary>The replacements the shown anonymized PDF was made with.</summary>
    private string? _pdfKey;

    private int _pdfVersion;
    private DispatcherTimer? _pdfTimer;

    /// <summary>
    /// Text was selected on a page: select it, extended to whole words (dragging over a
    /// small page is not precise, and a part of a word is hardly ever what is meant), without
    /// spaces at the ends.
    /// </summary>
    private void SelectOnPage(int start, int end)
    {
        static bool InWord(char c) => char.IsLetterOrDigit(c);

        while (start > 0 && start < Text.Length && InWord(Text[start]) && InWord(Text[start - 1]))
        {
            start--;
        }

        while (end < Text.Length && end > 0 && InWord(Text[end - 1]) && InWord(Text[end]))
        {
            end++;
        }

        while (start < end && char.IsWhiteSpace(Text[start]))
        {
            start++;
        }

        while (end > start && char.IsWhiteSpace(Text[end - 1]))
        {
            end--;
        }

        SelectionStart = start;
        SelectionEnd = end;
        Message =
            end > start ? "Choose the category below and click \"Anonymize selection\"." : null;
    }

    private PdfPagesViewModel? OpenPages(ReviewDocumentViewModel? document)
    {
        if (document?.Pdf is not { } pdf)
        {
            return null;
        }

        if (document.Pages is null && document.PagesError is null)
        {
            try
            {
                document.Pages = PdfPagesViewModel.Open(pdf);
                document.Pages.MarkClicked = mark => ShowDetection(mark.Detection);
                document.Pages.MarkRemoveRequested = mark =>
                {
                    if (mark.Code is { } code)
                    {
                        RemoveCode(code);
                    }
                    else
                    {
                        RemoveOccurrence(mark.Detection);
                    }
                };
                // Copying text of the original stays on this computer (the clipboard).
                document.Pages.CopyRequested = text => _ = workspace.Ui.SetClipboardTextAsync(text);
                if (document.PdfText is { } pdfText && pdfText.Text == document.Text)
                {
                    // Text selected on the pages is the selection to anonymize by hand.
                    document.Pages.Text = pdfText;
                    document.Pages.Selected = (start, end) =>
                    {
                        SelectOnPage(start, end);
                        document.Pages.ShowSelection(SelectionStart, SelectionEnd);
                    };
                }
            }
            catch (InvalidDataException e)
            {
                // The message of the renderer never contains content of the PDF.
                document.PagesError = e.Message;
            }
        }

        if (document.PagesError is not null)
        {
            Message = $"The pages cannot be shown ({document.PagesError}); showing the text.";
        }

        return document.Pages;
    }

    /// <summary>The replacements of the shown PDF, as the anonymized PDF is made from them.</summary>
    private List<PdfReplacement> Replacements() =>
        ShownDetections
            .Where(d => d.IsReplaced)
            .OrderBy(d => d.Start)
            .Select(d => new PdfReplacement(d.Start, d.Length, d.Placeholder!))
            .ToList();

    /// <summary>What the anonymized PDF is made of: replacements and erased codes.</summary>
    private string PdfKey() =>
        string.Join("|", Replacements()) + "#" + string.Join("|", SelectedDocument?.Codes ?? []);

    /// <summary>Make the anonymized PDF again (soon) if the replacements changed.</summary>
    private void ScheduleAnonymizedPdf()
    {
        if (!IsPdf || OriginalPages is null)
        {
            return;
        }

        var key = PdfKey();
        if (key == _pdfKey)
        {
            return;
        }

        _pdfKey = key;
        AnonymizedPdfStatus = "Updating the anonymized PDF…";
        if (_pdfTimer is null)
        {
            _pdfTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _pdfTimer.Tick += async (_, _) => await UpdateAnonymizedPdfAsync();
        }

        _pdfTimer.Stop();
        _pdfTimer.Start();
    }

    /// <summary>
    /// Make the anonymized PDF of the shown document now and show its pages (also used by
    /// the tests, instead of waiting for the timer).
    /// </summary>
    public async Task UpdateAnonymizedPdfAsync()
    {
        _pdfTimer?.Stop();
        var document = SelectedDocument;
        if (document?.Pdf is not { } pdf || OriginalPages is null)
        {
            return;
        }

        var version = ++_pdfVersion;
        var replacements = Replacements();
        var codes = document.Codes.ToList();
        _pdfKey = PdfKey();
        AnonymizedPdfStatus = "Updating the anonymized PDF…";
        try
        {
            var (pages, text) = await Task.Run(() =>
            {
                var output = PdfAnonymizer.Anonymize(pdf, replacements, codes).Pdf;
                return (PdfPagesViewModel.Open(output), PdfTextReader.Read(output));
            });
            if (version != _pdfVersion || SelectedDocument != document)
            {
                pages.Dispose();
                return;
            }

            AnonymizedPages?.Dispose();
            AnonymizedPages = pages;
            _anonymizedPdfText = text;
            AnonymizedPdfStatus = null;
            UpdatePageMarks();
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            if (version != _pdfVersion)
            {
                return;
            }

            AnonymizedPages?.Dispose();
            AnonymizedPages = null;
            // Messages of the anonymizer and the renderer never contain content.
            AnonymizedPdfStatus =
                $"The anonymized PDF cannot be made: {e.Message} Saving it would fail as well.";
        }
#pragma warning disable CA1031 // Runs from a timer: an error must not crash the program.
        catch (Exception e)
#pragma warning restore CA1031
        {
            if (version != _pdfVersion)
            {
                return;
            }

            AnonymizedPages?.Dispose();
            AnonymizedPages = null;
            // Other messages may quote the content: only the type.
            AnonymizedPdfStatus =
                $"The anonymized PDF cannot be made because of an internal error ({e.GetType().Name}).";
        }
    }

    /// <summary>Mark the detections on the pages, in the colours of the text.</summary>
    private void UpdatePageMarks()
    {
        if (SelectedDocument?.PdfText is not { } text)
        {
            return;
        }

        OriginalPages?.SetMarks(
            ShownDetections.Select(d =>
                (text, d.Start, d.Length, KindOf(d), d == _current, (Detection?)d)
            ),
            SelectedDocument.Codes
        );

        if (AnonymizedPages is null || _anonymizedPdfText is not { } anonymized)
        {
            return;
        }

        // Placeholders are blue (orange while their entity needs a decision); the occurrence
        // that was jumped to is outlined at the same place, since the pages keep their layout.
        var review = ShownDetections
            .Where(d => KindOf(d) == SegmentKind.Review)
            .Select(d => d.Placeholder)
            .ToHashSet();
        var marks = PlaceholderPattern()
            .Matches(anonymized.Text)
            .Select(m =>
                (
                    anonymized,
                    m.Index,
                    m.Length,
                    review.Contains(m.Value) ? SegmentKind.Review : SegmentKind.Placeholder,
                    false,
                    (Detection?)null
                )
            )
            .ToList();
        if (_current is { } current)
        {
            marks.Add((text, current.Start, current.Length, SegmentKind.Plain, true, null));
        }

        AnonymizedPages.SetMarks(marks);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\[[A-Z][A-Z0-9_]*\]")]
    private static partial System.Text.RegularExpressions.Regex PlaceholderPattern();

    /// <summary>A mark on a page was clicked: show its entity in the list and outline it.</summary>
    /// <summary>
    /// Remove one occurrence (a span) from its document: it stays there as it is, not
    /// marked. Unlike "Keep in clear", this is only this span: the decision about the
    /// entity stays for its other occurrences (e.g. a word that is a name only here).
    /// </summary>
    /// <summary>Leave a code (QR code, barcode) in the PDF: it is no longer erased.</summary>
    public void RemoveCode(PdfCode code)
    {
        var document = Documents.FirstOrDefault(d => d.Codes.Contains(code));
        if (document is null)
        {
            return;
        }

        HasUnexportedDecisions = true;
        document.Codes = document.Codes.Where(c => c != code).ToList();
        Message = "The code stays in the anonymized PDF as it is.";
        Refresh();
    }

    public void RemoveOccurrence(Detection? detection)
    {
        var document = Documents.FirstOrDefault(d =>
            detection is not null && d.Detections.Contains(detection)
        );
        if (document is null)
        {
            return;
        }

        HasUnexportedDecisions = true;
        document.Detections = document.Detections.Where(d => d != detection).ToList();
        if (_current == detection)
        {
            _current = null;
        }

        Message =
            $"Removed this occurrence of \"{detection!.Text}\": it stays as it is in the document.";
        Rebuild();
    }

    private void ShowDetection(Detection? detection)
    {
        if (detection is null)
        {
            return;
        }

        _current = detection;
        SelectionStart = detection.Start;
        SelectionEnd = detection.End;
        SelectedGroup = Groups.FirstOrDefault(g => g.Detections.Contains(detection));
        UpdatePageMarks();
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
        nameof(SaveAllCommand),
        nameof(NextUndecidedCommand),
        nameof(PreviousUndecidedCommand)
    )]
    [NotifyPropertyChangedFor(
        nameof(ReviewSummary),
        nameof(UndecidedLabel),
        nameof(HasUndecidedEntities)
    )]
    private int _pendingCount;

    /// <summary>Whether entities still need a decision (orange indicator), else green.</summary>
    public bool HasUndecidedEntities => PendingCount > 0;

    /// <summary>How many entities still need a decision, shown above Previous/Next.</summary>
    public string UndecidedLabel =>
        Groups.Count == 0 ? ""
        : PendingCount == 0 ? $"✓ All {Groups.Count} entities decided"
        : $"{PendingCount} of {Groups.Count} entities to decide";

    private bool HasUndecided() => PendingCount > 0;

    /// <summary>
    /// Select the next entity that still needs a decision, after the selected one in the
    /// list (wrapping around), and show its first occurrence.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasUndecided))]
    private void NextUndecided() => GoToUndecided(1);

    /// <summary>The same as <see cref="NextUndecided"/>, backwards.</summary>
    [RelayCommand(CanExecute = nameof(HasUndecided))]
    private void PreviousUndecided() => GoToUndecided(-1);

    private void GoToUndecided(int step)
    {
        var start =
            SelectedGroup is { } selected ? Groups.IndexOf(selected)
            : step > 0 ? -1
            : Groups.Count;
        for (var i = 1; i <= Groups.Count; i++)
        {
            var group = Groups[
                (((start + (i * step)) % Groups.Count) + Groups.Count) % Groups.Count
            ];
            if (group.IsPendingReview)
            {
                group.ShowFirstCommand.Execute(null);
                return;
            }
        }
    }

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
        FlushReview();
        _caseFile = null;
        _caseId = null;
        _working = null;
        SelectedDocument = null;
        foreach (var d in Documents)
        {
            d.DisposePages();
        }

        Documents.Clear();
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

    /// <summary>The case file the review is saved into (see <see cref="FlushReview"/>).</summary>
    private CaseFile? _caseFile;

    /// <summary>The review changed since it was last saved.</summary>
    private bool _unsaved;

    /// <summary>Set while a review is loaded: nothing to save yet.</summary>
    private bool _loading;

    /// <summary>
    /// Unsaved changes of the review are saved this long after the first of them (so at
    /// most every 5 seconds); nothing is written while nothing changes.
    /// </summary>
    public static readonly TimeSpan AutosaveDelay = TimeSpan.FromSeconds(5);

    private DispatcherTimer? _autosave;

    /// <summary>Save the review soon (after <see cref="AutosaveDelay"/>).</summary>
    private void ScheduleSave()
    {
        if (_loading || _caseFile is null || _working is null)
        {
            return;
        }

        _unsaved = true;
        if (_autosave is null)
        {
            _autosave = new DispatcherTimer { Interval = AutosaveDelay };
            _autosave.Tick += (_, _) => FlushReview();
        }

        if (!_autosave.IsEnabled)
        {
            _autosave.Start(); // Not restarted by later changes: saved within 5 s.
        }
    }

    /// <summary>
    /// Save the review into its case file now, if it changed. The case file is replaced
    /// atomically, so a crash leaves the previous or the new review, never a damaged file.
    /// Errors are reported, never thrown (this also runs when the window closes).
    /// </summary>
    public void FlushReview()
    {
        _autosave?.Stop();
        var session = workspace.Services.Session;
        if (!_unsaved || _caseFile is not { } caseFile || _working is null || session is null)
        {
            return;
        }

        // Never write a deleted case back.
        if (!session.Contains(caseFile.Id))
        {
            _unsaved = false;
            return;
        }

        var previous = caseFile.Review;
        caseFile.Review = ToSaved();
        try
        {
            session.Save(caseFile);
            _unsaved = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            caseFile.Review = previous;
            Message =
                $"Could not save the review ({e.GetType().Name}); retrying on the next change.";
        }
    }

    /// <summary>Forget the review without saving it (before its case is deleted).</summary>
    public void ForgetSaved()
    {
        _autosave?.Stop();
        _unsaved = false;
        _caseFile = null;
    }

    private SavedReview ToSaved() =>
        new()
        {
            Dictionary = _working!.Clone(),
            Preexisting = [.. _preexisting],
            Exported = _committed,
            HasUnexportedDecisions = HasUnexportedDecisions,
            Documents =
            [
                .. Documents.Select(d => new SavedReviewDocument
                {
                    DocumentId = d.Document.Id,
                    TextHash = SavedReviewDocument.HashOf(d.Text),
                    Detections = [.. d.Detections.Select(SavedDetection.From)],
                    Codes = [.. d.Codes],
                    Warnings = [.. d.Warnings],
                }),
            ],
        };

    /// <summary>
    /// Restore the saved review of a case for its documents. Returns false (and restores
    /// nothing) if the documents changed since: the detections would not fit them.
    /// </summary>
    public bool Restore(
        CaseFile caseFile,
        IReadOnlyList<ReviewDocumentViewModel> documents,
        AnonymizationOptions options
    )
    {
        if (
            caseFile.Review is not { } saved
            || saved.Documents.Count != documents.Count
            || saved
                .Documents.Zip(documents)
                .Any(x =>
                    x.First.DocumentId != x.Second.Document.Id
                    || x.First.TextHash != SavedReviewDocument.HashOf(x.Second.Text)
                    || x.First.Detections.Any(d =>
                        d.Start < 0
                        || d.Text.Length == 0
                        || d.Start + d.Text.Length > x.Second.Text.Length
                        || string.CompareOrdinal(x.Second.Text, d.Start, d.Text, 0, d.Text.Length)
                            != 0
                    )
                )
        )
        {
            return false;
        }

        foreach (var (document, savedDocument) in documents.Zip(saved.Documents))
        {
            document.Detections = [.. savedDocument.Detections.Select(d => d.ToDetection())];
            document.Codes = [.. savedDocument.Codes];
            document.Warnings.Clear();
            document.Warnings.AddRange(savedDocument.Warnings);
        }

        _loading = true;
        try
        {
            Load(caseFile.Id, documents, saved.Dictionary.Clone(), [.. saved.Preexisting], options);
            _committed = saved.Exported;
            HasUnexportedDecisions = saved.HasUnexportedDecisions;
        }
        finally
        {
            _loading = false;
        }

        return true;
    }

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
        FlushReview();
        _caseId = caseId;
        _caseFile = workspace.CurrentCase?.Id == caseId ? workspace.CurrentCase : null;
        _working = working;
        _preexisting = preexisting;
        _options = options;
        _committed = false;
        HasUnexportedDecisions = false;
        SelectedDocument = null;
        foreach (var d in Documents.Except(documents))
        {
            d.DisposePages();
        }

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
        ScheduleSave();
        PendingCount = Groups.Count(g => g.IsPendingReview);
        OnPropertyChanged(nameof(ReviewSummary));
        OnPropertyChanged(nameof(UndecidedLabel));
        UpdateCopyHint();
        RefreshDocument();
    }

    private void RefreshDocument()
    {
        AnonymizedText = Anonymizer.Apply(Text, ShownDetections);
        OriginalSegments = BuildOriginalSegments();
        AnonymizedSegments = BuildAnonymizedSegments();
        if (ShowPdfPages)
        {
            UpdatePageMarks();
            ScheduleAnonymizedPdf();
        }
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
        SelectedDocument?.Pages?.ShowSelection(0, 0);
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
        _current = detection;
        SelectedGroup = group;
        UpdatePageMarks();
        var quads = document.PdfText?.Quads(detection.Start, detection.Length);
        int? page = quads is { Count: > 0 } ? quads[0].Page : null;
        var (anonymizedStart, anonymizedEnd) = AnonymizedRange(detection);
        Message =
            ordered.Count == 1
                ? null
                : $"\"{group.Text}\": occurrence {index + 1} of {ordered.Count}.";
        OccurrenceShown?.Invoke(
            this,
            new OccurrenceEventArgs(
                detection.Start,
                detection.End,
                anonymizedStart,
                anonymizedEnd,
                page
            )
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
        HasUnexportedDecisions = true;
        foreach (var d in group.Detections)
        {
            d.Status = status;
        }

        group.Refresh();
        Refresh();
    }

    internal void ChangeCategory(DetectionGroupViewModel group, Category category)
    {
        HasUnexportedDecisions = true;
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
        HasUnexportedDecisions = true;
        foreach (var d in AllDetections.Where(d => d.Status == ReviewStatus.Pending))
        {
            d.Status = ReviewStatus.Approved;
        }

        Rebuild();
    }

    [RelayCommand]
    private void AnonymizeSelection()
    {
        HasUnexportedDecisions = true;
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
        selected.Pages?.ShowSelection(0, 0);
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

        HasUnexportedDecisions = false;

        // The review is saved with the case (it then fits the new dictionary).
        _autosave?.Stop();
        _unsaved = false;
        current.Review = ToSaved();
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
                PdfAnonymizer.Anonymize(document.Pdf, document.Detections, document.Codes)
            );
            await AtomicFile.WriteAsync(path, pdf.Pdf, ownerOnly: false);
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
                    ? (
                        await Task.Run(() =>
                            PdfAnonymizer.Anonymize(pdf, document.Detections, document.Codes)
                        )
                    ).Pdf
                    : System.Text.Encoding.UTF8.GetBytes(document.AnonymizedText);
                outputs.Add((ExportName(document), data));
            }

            foreach (var (name, data) in outputs)
            {
                // Never overwrites a file; each one appears whole or not at all.
                await AtomicFile.WriteAsync(
                    Path.Combine(folder, name),
                    data,
                    ownerOnly: false,
                    overwrite: false
                );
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
