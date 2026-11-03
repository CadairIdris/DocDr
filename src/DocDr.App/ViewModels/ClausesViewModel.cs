using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DocDr.App.Services;
using DocDr.Pdf;

namespace DocDr.App.ViewModels;

/// <summary>One node of the detected clause tree (a numbered section of a design code).</summary>
public sealed partial class ClauseNodeViewModel : ObservableObject
{
    public ClauseNodeViewModel(PdfClause clause, int depth, Func<int, string> pageLabel)
    {
        Number = clause.Number;
        Title = clause.Title;
        Display = clause.Display;
        PageIndex = clause.PageIndex;
        PageLabel = pageLabel(clause.PageIndex);
        Children = new ObservableCollection<ClauseNodeViewModel>(
            clause.Children.Select(c => new ClauseNodeViewModel(c, depth + 1, pageLabel)));
        _isExpanded = depth < 1; // chapters open, subclauses collapsed
    }

    /// <summary>A table / figure caption row ("Table 3.1  Strength classes").</summary>
    public ClauseNodeViewModel(PdfCaption caption, Func<int, string> pageLabel)
    {
        Number = caption.Key;
        Title = caption.Title;
        Display = caption.Title.Length == 0 ? caption.Key : $"{caption.Key}  {caption.Title}";
        PageIndex = caption.PageIndex;
        PageLabel = pageLabel(caption.PageIndex);
        Children = [];
    }

    /// <summary>A collapsible group heading ("Tables (24)") — not a link itself.</summary>
    private ClauseNodeViewModel(string heading, IEnumerable<ClauseNodeViewModel> children)
    {
        Children = new ObservableCollection<ClauseNodeViewModel>(children);
        Number = heading;
        Title = $"({Children.Count})";
        Display = $"{heading} {Title}";
        PageIndex = -1;
        PageLabel = string.Empty;
        IsGroup = true;
    }

    public static ClauseNodeViewModel Group(string heading, IEnumerable<ClauseNodeViewModel> children) => new(heading, children);

    /// <summary>A "Tables" / "Figures" heading: expands, but doesn't jump or cite.</summary>
    public bool IsGroup { get; }

    public string Number { get; }

    public string Title { get; }

    public string Display { get; }

    public int PageIndex { get; }

    public string PageLabel { get; }

    public ObservableCollection<ClauseNodeViewModel> Children { get; }

    [ObservableProperty]
    private bool _isExpanded;
}

/// <summary>
/// The clause index for a tab — built in the background from <see cref="PdfClauses.ReadStructure(PdfDocument, PdfLinkTerms, CancellationToken)"/>
/// since the scan reads every page — followed by "Tables" and "Figures" groups listing every caption
/// found. Clicking a node jumps the left pane to that page.
/// </summary>
public sealed partial class ClausesViewModel : ObservableObject
{
    private CancellationTokenSource? _load;
    private string _sourceName = "this document";

    public ObservableCollection<ClauseNodeViewModel> Roots { get; } = [];

    public bool HasClauses => Roots.Count > 0;

    [ObservableProperty]
    private bool _isLoading;

    /// <summary>True once a scan has finished and found nothing (so we can show the "none" hint).</summary>
    public bool IsEmptyResult => !IsLoading && Roots.Count == 0 && _hasScanned;

    /// <summary>True before the first scan (or cache load) of this session — the panel shows a
    /// "scan for clause headings" invitation rather than an empty result.</summary>
    public bool NotYetScanned => !IsLoading && Roots.Count == 0 && !_hasScanned;

    private bool _hasScanned;

    /// <summary>Raised when a clause is chosen; carries the 0-based page index.</summary>
    public event Action<int>? ClauseActivated;

    /// <summary>Raised on the UI thread when a scan finishes, with the clause tree + caption map.</summary>
    public event Action<PdfCodeStructure>? Scanned;

    /// <summary>
    /// Populate immediately from a structure already cached in the file (see
    /// <see cref="PdfDocument.CachedClauseStructure"/>) — synchronous, no scan, so it's safe to
    /// call right when a tab opens without the page-by-page cost <see cref="Load"/> pays.
    /// </summary>
    public void LoadFromCache(PdfCodeStructure structure, PdfDocument document)
    {
        _sourceName = SourceName(document);
        Fill(structure, document);

        _hasScanned = true;
        IsLoading = false;
        RaiseState();
        Scanned?.Invoke(structure);
    }

    /// <summary>
    /// Scan the document for clause headings on a background thread — a full page-by-page text
    /// pass (~5s on a 400-page standard), so this is on-demand (a button in the panel) rather than
    /// automatic on every open; most documents aren't standards and never need it. A non-empty
    /// result is cached on <paramref name="document"/> (<see cref="PdfDocument.SetClauseStructure"/>)
    /// so a later open can skip straight to <see cref="LoadFromCache"/> once saved.
    /// </summary>
    public void Load(PdfDocument document) => Load(document, PdfLinkTerms.Default);

    /// <summary>As <see cref="Load(PdfDocument)"/>, recognising captions by <paramref name="terms"/>.</summary>
    public void Load(PdfDocument document, PdfLinkTerms terms)
    {
        _sourceName = SourceName(document);

        _load?.Cancel();
        _load?.Dispose();
        _load = new CancellationTokenSource();
        CancellationToken token = _load.Token;

        Roots.Clear();
        _hasScanned = false;
        IsLoading = true;
        RaiseState();

        Task.Run(() => PdfClauses.ReadStructure(document, terms, token), token).ContinueWith(
            task =>
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                PdfCodeStructure result = task.Status == TaskStatus.RanToCompletion ? task.Result : PdfCodeStructure.Empty;
                Fill(result, document);

                if (result.Clauses.Count > 0 || result.CaptionList.Count > 0)
                {
                    document.SetClauseStructure(result);
                }

                _hasScanned = true;
                IsLoading = false;
                RaiseState();
                Scanned?.Invoke(result);
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>The clause tree, then a "Tables" and a "Figures" group (collapsed) when there are any.</summary>
    private void Fill(PdfCodeStructure structure, PdfDocument document)
    {
        Roots.Clear();
        Func<int, string> label = p => PageDisplay.Label(document, p);
        foreach (PdfClause clause in structure.Clauses)
        {
            Roots.Add(new ClauseNodeViewModel(clause, 0, label));
        }

        foreach ((string kind, string heading) in new[] { ("Table", "Tables"), ("Figure", "Figures") })
        {
            ClauseNodeViewModel[] rows = [.. structure.AllCaptions
                .Where(c => c.Kind == kind)
                .Select(c => new ClauseNodeViewModel(c, label))];
            if (rows.Length > 0)
            {
                Roots.Add(ClauseNodeViewModel.Group(heading, rows));
            }
        }
    }

    private static string SourceName(PdfDocument document) =>
        document.FilePath is { Length: > 0 } path ? System.IO.Path.GetFileNameWithoutExtension(path) : "this document";

    public void Activate(ClauseNodeViewModel? node)
    {
        if (node is { IsGroup: false })
        {
            ClauseActivated?.Invoke(node.PageIndex);
        }
    }

    [RelayCommand]
    private void CopyCitation(ClauseNodeViewModel? node)
    {
        if (node is { IsGroup: false })
        {
            Citations.CopyToClipboard(
                Citations.ForClause(_sourceName, node.Number, node.Title, node.PageLabel));
        }
    }

    public void CancelLoad()
    {
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
    }

    private void RaiseState()
    {
        OnPropertyChanged(nameof(HasClauses));
        OnPropertyChanged(nameof(IsEmptyResult));
        OnPropertyChanged(nameof(NotYetScanned));
    }

    partial void OnIsLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEmptyResult));
        OnPropertyChanged(nameof(NotYetScanned));
    }
}
