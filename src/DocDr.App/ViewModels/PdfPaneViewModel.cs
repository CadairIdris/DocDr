using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DocDr.App.Services;
using DocDr.App.Views;
using DocDr.Pdf;

namespace DocDr.App.ViewModels;

/// <summary>
/// One viewer pane. Owns <em>all</em> per-view state — view mode, current page, zoom, and its
/// own independent text search — so the two panes never affect each other. Both panes share a
/// single <see cref="PdfDocument"/>; every PDFium call is serialised inside that type.
/// </summary>
public sealed partial class PdfPaneViewModel : ObservableObject, IDisposable, IAnnotationFormatHost
{
    private const double MinZoom = 0.25;
    private const double MaxZoom = 8.0;
    private const double ZoomStep = 1.2;
    private const double FitMargin = 24.0;
    private const int MaxGridColumns = 6;

    private readonly PdfDocument _document;
    private readonly IRenderQueue _queue;
    private readonly PdfSearch _search;
    private IReadOnlyList<PdfSize> _pageSizes;

    private CancellationTokenSource? _searchCts;
    private IReadOnlyList<SearchHit> _hits = [];
    private int _activeHit = -1;
    private double _deviceScale = 1.0;
    private double _viewportWidth;
    private double _viewportHeight;
    private bool _suppressScrollSync;
    private bool _deferRerender;
    private DispatcherTimer? _rerenderTimer;
    private DispatcherTimer? _detailTimer;
    private readonly Dictionary<int, System.Windows.Rect> _detailRegions = [];

    public PdfPaneViewModel(string title, PdfDocument document, IReadOnlyList<PdfSize> pageSizes, IRenderQueue queue)
    {
        Title = title;
        _document = document;
        _pageSizes = pageSizes;
        _queue = queue;
        _search = new PdfSearch(document);

        Pages = new ObservableCollection<PageSlotViewModel>(
            pageSizes.Select((size, index) => new PageSlotViewModel(index, size)));
        Rows = [];

        PagesView = CollectionViewSource.GetDefaultView(Pages);
        PagesView.Filter = o =>
        {
            if (o is not PageSlotViewModel slot)
            {
                return true;
            }

            return Mode switch
            {
                ViewMode.SinglePage => slot.PageIndex == CurrentPage - 1,
                ViewMode.TwoPage => slot.PageIndex == SpreadLeftIndex || slot.PageIndex == SpreadLeftIndex + 1,
                _ => true,
            };
        };

        _currentPage = PageCount > 0 ? 1 : 0;
        _zoom = 1.0;
        ApplyLayout();
    }

    public string Title { get; }

    public ObservableCollection<PageSlotViewModel> Pages { get; }

    /// <summary>Grid-view rows. Rebuilt when the column count changes. Slots are shared with <see cref="Pages"/>.</summary>
    public ObservableCollection<PageRowViewModel> Rows { get; }

    public ICollectionView PagesView { get; }

    public int PageCount => _pageSizes.Count;

    [ObservableProperty]
    private int _gridColumns = 1;

    /// <summary>Raised when the pane wants the view to bring a page into view (0-based).</summary>
    public event Action<int>? ScrollToPageRequested;

    /// <summary>Raised after <see cref="ReloadPages"/> rebuilds the page list (the view re-initialises).</summary>
    public event Action? PagesReloaded;

    /// <summary>Raised when the user moves a continuous-scroll pane (scrolling, or a jump they asked
    /// for) — never for a move another pane's sync caused. Scroll linking listens to this.</summary>
    public event Action<PdfPaneViewModel, ViewportPosition>? ViewportScrolled;

    /// <summary>Raised when the pane wants the view to put a page at a precise spot (continuous mode).</summary>
    public event Action<ViewportPosition>? ScrollToPositionRequested;

    /// <summary>The position the view last reported (or was last asked to show).</summary>
    public ViewportPosition LastViewportPosition { get; private set; }

    /// <summary>The view reports where it is. <paramref name="userInitiated"/> is false for moves
    /// the view made on its own (layout settling, a sync from the other pane) — those update
    /// <see cref="LastViewportPosition"/> but aren't broadcast, so two linked panes can't echo.</summary>
    public void ReportViewportPosition(ViewportPosition position, bool userInitiated)
    {
        LastViewportPosition = position;
        if (userInitiated)
        {
            ViewportScrolled?.Invoke(this, position);
        }
    }

    /// <summary>Follow another pane: in continuous mode, put <paramref name="position"/>'s page
    /// at the same relative spot; in the paged / grid modes (no fine position), just go to the page.</summary>
    public void SyncTo(ViewportPosition position)
    {
        if (PageCount == 0)
        {
            return;
        }

        ViewportPosition clamped = position with
        {
            PageIndex = Math.Clamp(position.PageIndex, 0, PageCount - 1),
            Fraction = Math.Clamp(position.Fraction, 0, 1),
            HorizontalFraction = Math.Clamp(position.HorizontalFraction, 0, 1),
        };

        if (Mode == ViewMode.Continuous)
        {
            LastViewportPosition = clamped;
            ScrollToPositionRequested?.Invoke(clamped);
        }
        else if (clamped.PageIndex != CurrentPage - 1)
        {
            GoToPage(clamped.PageIndex + 1);
        }
    }

    private ViewportPosition? _pendingRestore;

    /// <summary>Where the view is now, for <see cref="RestoreView"/> next time: the reported position in
    /// continuous mode (if it's about the current page — a jump may not have reported back yet), else
    /// the current page's top.</summary>
    public (ViewportPosition Position, ViewMode Mode, ZoomMode ZoomMode, double Zoom) CaptureView()
    {
        ViewportPosition pos = LastViewportPosition;
        if (Mode != ViewMode.Continuous || Math.Abs(pos.PageIndex - (CurrentPage - 1)) > 1)
        {
            pos = new ViewportPosition(Math.Max(0, CurrentPage - 1), 0, 0);
        }

        return (pos, Mode, ZoomMode, Zoom);
    }

    /// <summary>Put the pane back where <see cref="CaptureView"/> left it: mode and zoom now, the page
    /// now, and the exact spot once the view has laid out (see <see cref="TakePendingRestore"/>).
    /// Called right after the tab is created, before the view has attached.</summary>
    public void RestoreView(ViewportPosition position, ViewMode mode, ZoomMode zoomMode, double zoom)
    {
        if (PageCount == 0)
        {
            return;
        }

        if (mode != Mode)
        {
            Mode = mode;
        }

        ApplyZoom(zoom > 0 ? zoom : 1, zoomMode);
        int page = Math.Clamp(position.PageIndex, 0, PageCount - 1);
        if (Mode == ViewMode.TwoPage)
        {
            page -= page % 2; // a spread starts on its left page
        }

        _suppressScrollSync = true;
        CurrentPage = page + 1;
        _suppressScrollSync = false;
        _pendingRestore = Mode == ViewMode.Continuous
            ? position with { PageIndex = page, Fraction = Math.Clamp(position.Fraction, 0, 1), HorizontalFraction = Math.Clamp(position.HorizontalFraction, 0, 1) }
            : null;
        LastViewportPosition = _pendingRestore ?? new ViewportPosition(page, 0, 0);
    }

    /// <summary>The spot <see cref="RestoreView"/> asked for, once — the view scrolls to it when it
    /// first lays this pane out (instead of the page top).</summary>
    public ViewportPosition? TakePendingRestore()
    {
        ViewportPosition? p = _pendingRestore;
        _pendingRestore = null;
        return p;
    }

    /// <summary>Match another pane's zoom: the same fit mode, or the same custom scale. Re-rendering
    /// is debounced like a wheel zoom, since a linked pane follows every step of a pinch.</summary>
    public void ApplyZoom(double zoom, ZoomMode mode)
    {
        _deferRerender = true;
        try
        {
            switch (mode)
            {
                case ZoomMode.FitWidth:
                    FitWidth();
                    break;
                case ZoomMode.FitPage:
                    FitPage();
                    break;
                default:
                    SetZoom(zoom, ZoomMode.Custom);
                    break;
            }
        }
        finally
        {
            _deferRerender = false;
        }
    }

    /// <summary>
    /// Rebuild the page list after the document's pages changed (rotate / delete / insert / undo).
    /// Search state is dropped because hit coordinates and page indices are no longer valid.
    /// </summary>
    public void ReloadPages(IReadOnlyList<PdfSize> pageSizes)
    {
        _pageSizes = pageSizes;

        ResetSearchState();
        SearchText = string.Empty;
        _searchCts?.Cancel();
        _searchCts = null;
        IsSearching = false; // the cancelled run's finally no longer owns _searchCts
        _charBoxCache.Clear();
        _charBoxOrder.Clear();
        _linkCache.Clear();
        _crossRefCache.Clear();
        _snapCache.Clear();
        _snapLoading.Clear();
        InvalidatePageDataLoads();
        ClearTextSelection();
        _detailTimer?.Stop();
        _detailRegions.Clear();

        Pages.Clear();
        for (int i = 0; i < pageSizes.Count; i++)
        {
            Pages.Add(new PageSlotViewModel(i, pageSizes[i]));
        }

        int clamped = PageCount == 0 ? 0 : Math.Clamp(CurrentPage, 1, PageCount);
        _suppressScrollSync = true;
        CurrentPage = clamped;
        _suppressScrollSync = false;

        if (Mode == ViewMode.Grid)
        {
            RebuildGrid();
        }
        else
        {
            ApplyLayout();
        }

        PagesView.Refresh();
        OnPropertyChanged(nameof(PageCount));
        OnPropertyChanged(nameof(PageCountText));
        NextPageCommand.NotifyCanExecuteChanged();
        PreviousPageCommand.NotifyCanExecuteChanged();
        PagesReloaded?.Invoke();
    }

    [ObservableProperty]
    private ViewMode _mode = ViewMode.Continuous;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZoomPercentText))]
    private double _zoom;

    [ObservableProperty]
    private ZoomMode _zoomMode = ZoomMode.Custom;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousPageCommand))]
    private int _currentPage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MatchSummary))]
    [NotifyCanExecuteChangedFor(nameof(NextMatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousMatchCommand))]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _matchCase;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MatchSummary))]
    [NotifyCanExecuteChangedFor(nameof(NextMatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousMatchCommand))]
    private int _totalMatches;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MatchSummary))]
    private int _currentMatchNumber;

    public string ZoomPercentText => $"{Math.Round(Zoom * 100)}%";

    public string PageCountText
    {
        get
        {
            if (PageCount > 0 && CurrentPage >= 1 && CurrentPage <= PageCount
                && _document.GetPageLabel(CurrentPage - 1) is { } label)
            {
                return $"{label} / {PageCount}";
            }

            return $"/ {PageCount}";
        }
    }

    public string MatchSummary => TotalMatches > 0
        ? $"{CurrentMatchNumber} / {TotalMatches}"
        : string.IsNullOrWhiteSpace(SearchText) ? string.Empty : "No matches";

    // --- View → VM notifications -------------------------------------------------------------

    /// <summary>The view reports DPI so renders are produced at native device resolution.</summary>
    public void SetDeviceScale(double scale)
    {
        scale = scale <= 0 ? 1.0 : scale;
        if (Math.Abs(scale - _deviceScale) < 0.001)
        {
            return;
        }

        _deviceScale = scale;
        ClearAllDetail();
        ApplyLayout(); // re-snap page boxes to the new device-pixel grid
        RerenderRealized(clearQueue: true);
    }

    private void ClearAllDetail()
    {
        _detailTimer?.Stop();
        _detailRegions.Clear();
        foreach (PageSlotViewModel slot in Pages)
        {
            slot.DetailImage = null;
            slot.DetailRequestKey = default;
        }
    }

    /// <summary>Round a DIP length so it maps to a whole number of device pixels at the current
    /// DPI. The page bitmap is rasterised at exactly <c>length * _deviceScale</c> pixels, so a
    /// snapped box lets WPF blit it 1:1 with no resampling blur.</summary>
    private double SnapToDevicePixels(double dip) =>
        _deviceScale > 0 ? Math.Round(dip * _deviceScale) / _deviceScale : dip;

    /// <summary>The view reports its scroll viewport so Fit modes and the grid column count can be computed.</summary>
    public void SetViewport(double width, double height)
    {
        bool widthChanged = Math.Abs(width - _viewportWidth) > 0.5;
        _viewportWidth = width;
        _viewportHeight = height;

        if (ZoomMode != ZoomMode.Custom)
        {
            RecomputeFitZoom();
        }

        if (Mode == ViewMode.Grid && widthChanged)
        {
            RebuildGrid();
        }
        else if (Mode == ViewMode.TwoPage)
        {
            ApplyTwoPageLayout();
            RerenderRealized(clearQueue: false);
        }
    }

    /// <summary>Vertical gap (DIP) between stacked pages in continuous mode. The view must match this.</summary>
    public const double PageSpacing = 16.0;

    /// <summary>The view reports which page indices are on-screen (inclusive, 0-based).</summary>
    // Cap on how many pages can be realised (and queued for render) at once. A continuous view
    // shows ~3 pages; grid a couple of rows. Without this, a transient bad scroll-offset reading
    // right after a zoom would mark the whole document visible and queue hundreds of large renders.
    private const int MaxRealizedPages = 16;

    /// <summary>Pages this far outside the realised window keep their rendered bitmap; beyond it the
    /// bitmap is freed so a long document doesn't retain every page it has ever shown.</summary>
    private const int ImageKeepMargin = 6;

    public void UpdateVisibleRange(int firstVisible, int lastVisible)
    {
        if (firstVisible > lastVisible)
        {
            (firstVisible, lastVisible) = (lastVisible, firstVisible);
        }

        int first = Math.Max(0, firstVisible - GridColumns);
        int last = Math.Min(PageCount - 1, lastVisible + GridColumns);
        if (last - first + 1 > MaxRealizedPages)
        {
            last = Math.Min(PageCount - 1, first + MaxRealizedPages - 1);
        }

        // Keep rendered bitmaps for a band a bit wider than the realised window so scrolling
        // back a page or two doesn't re-render; free everything beyond it. Without this a slot's
        // ~4 MB bitmap lives for the whole session and a long standard leaks hundreds of MB.
        int keepFrom = Math.Max(0, first - ImageKeepMargin);
        int keepTo = Math.Min(PageCount - 1, last + ImageKeepMargin);

        for (int i = 0; i < Pages.Count; i++)
        {
            bool visible = i >= first && i <= last;
            Pages[i].IsRealized = visible;
            if (visible)
            {
                RequestRender(Pages[i]);
            }
            else if ((i < keepFrom || i > keepTo) && Pages[i].Image is not null)
            {
                Pages[i].Image = null;
                Pages[i].PlaceholderImage = null;
                Pages[i].RenderedPixelWidth = 0;
                Pages[i].IsPixelExact = false;
            }

            if (!visible && Pages[i].DetailImage is not null)
            {
                ClearPageDetailRegion(i);
            }
        }

        // Renders queued for pages that have since scrolled out of the window are dead weight:
        // the worker would still rasterise each one (holding the global PDFium lock) only for the
        // result to be thrown away, and after a fast fling through a long document that backlog
        // delays the page actually on screen. Drop them; a page coming back re-requests itself.
        _queue.RemoveWhere(r => r.Owner == this && (r.PageIndex < first || r.PageIndex > last));

        BuildLinkOverlays();
    }

    /// <summary>The view scrolled; <paramref name="topPageIndex"/> is the top-most visible page (0-based).</summary>
    public void ReportScrolledToPage(int topPageIndex)
    {
        if (_suppressScrollSync || IsPaged)
        {
            return;
        }

        int oneBased = topPageIndex + 1;
        if (oneBased >= 1 && oneBased <= PageCount && oneBased != CurrentPage)
        {
            _suppressScrollSync = true;
            CurrentPage = oneBased;
            _suppressScrollSync = false;
        }
    }

    // --- Navigation -------------------------------------------------------------------------

    /// <summary>One screenful at a time (no vertical scroll to sync): single page, or a spread.</summary>
    public bool IsPaged => Mode is ViewMode.SinglePage or ViewMode.TwoPage;

    /// <summary>0-based index of the left page of the spread that holds <see cref="CurrentPage"/>.</summary>
    public int SpreadLeftIndex => ((CurrentPage - 1) / 2) * 2;

    [RelayCommand(CanExecute = nameof(CanGoNextPage))]
    private void NextPage() => GoToPage(CurrentPage + (Mode == ViewMode.TwoPage ? 2 : 1));

    private bool CanGoNextPage() =>
        Mode == ViewMode.TwoPage ? SpreadLeftIndex + 2 < PageCount : CurrentPage < PageCount;

    [RelayCommand(CanExecute = nameof(CanGoPreviousPage))]
    private void PreviousPage() => GoToPage(CurrentPage - (Mode == ViewMode.TwoPage ? 2 : 1));

    private bool CanGoPreviousPage() =>
        Mode == ViewMode.TwoPage ? SpreadLeftIndex > 0 : CurrentPage > 1;

    /// <summary>Turn one spread (or page) — <paramref name="direction"/> is +1 forward, -1 back.</summary>
    public void Advance(int direction)
    {
        if (direction > 0 && NextPageCommand.CanExecute(null))
        {
            NextPage();
        }
        else if (direction < 0 && PreviousPageCommand.CanExecute(null))
        {
            PreviousPage();
        }
    }

    public void GoToPage(int oneBasedPage)
    {
        int clamped = Math.Clamp(oneBasedPage, 1, Math.Max(1, PageCount));
        if (Mode == ViewMode.TwoPage)
        {
            clamped = Math.Min(PageCount, (((clamped - 1) / 2) * 2) + 1); // snap to the spread's left page
        }

        if (clamped == CurrentPage)
        {
            ScrollToPageRequested?.Invoke(clamped - 1);
            return;
        }

        CurrentPage = clamped;
    }

    partial void OnCurrentPageChanged(int value)
    {
        OnPropertyChanged(nameof(ScaleText));

        if (_document.HasPageLabels)
        {
            OnPropertyChanged(nameof(PageCountText));
        }

        if (IsPaged)
        {
            PagesView.Refresh();
            RequestRenderForCurrentPage();
        }

        if (!_suppressScrollSync)
        {
            ScrollToPageRequested?.Invoke(value - 1);
        }
    }

    partial void OnModeChanged(ViewMode value)
    {
        if (value == ViewMode.Grid)
        {
            RebuildGrid();
        }
        else
        {
            if (value == ViewMode.TwoPage)
            {
                _suppressScrollSync = true;
                CurrentPage = Math.Min(PageCount, SpreadLeftIndex + 1);
                _suppressScrollSync = false;
            }

            ApplyLayout();
        }

        PagesView.Refresh();
        RerenderRealized(clearQueue: true);
        NextPageCommand.NotifyCanExecuteChanged();
        PreviousPageCommand.NotifyCanExecuteChanged();

        if (IsPaged)
        {
            RequestRenderForCurrentPage();
        }
        else
        {
            ScrollToPageRequested?.Invoke(CurrentPage - 1);
        }
    }

    // --- Zoom -----------------------------------------------------------------------------

    /// <summary>
    /// Ctrl+wheel / trackpad pinch zoom. <paramref name="wheelDelta"/> is the raw delta
    /// (±120 per mouse notch, small values from a precision trackpad); the factor is smooth so a
    /// single notch ≈ one <see cref="ZoomIn"/> step.
    /// </summary>
    public void ZoomByWheel(int wheelDelta)
    {
        if (wheelDelta == 0)
        {
            return;
        }

        _deferRerender = true;
        try
        {
            SetZoom(Zoom * Math.Pow(1.0015, wheelDelta), ZoomMode.Custom);
        }
        finally
        {
            _deferRerender = false;
        }
    }

    [RelayCommand]
    private void ZoomIn() => SetZoom(Zoom * ZoomStep, ZoomMode.Custom);

    [RelayCommand]
    private void ZoomOut() => SetZoom(Zoom / ZoomStep, ZoomMode.Custom);

    [RelayCommand]
    private void ActualSize() => SetZoom(1.0, ZoomMode.Custom);

    [RelayCommand]
    private void FitWidth()
    {
        ZoomMode = ZoomMode.FitWidth;
        RecomputeFitZoom();
    }

    [RelayCommand]
    private void FitPage()
    {
        ZoomMode = ZoomMode.FitPage;
        RecomputeFitZoom();
    }

    private void RecomputeFitZoom()
    {
        if (PageCount == 0 || _viewportWidth <= 0)
        {
            return;
        }

        PdfSize page = _pageSizes[Math.Clamp(CurrentPage - 1, 0, PageCount - 1)];
        double pageWidthDip = page.Width * PdfCoordinates.PointToDip;
        double pageHeightDip = page.Height * PdfCoordinates.PointToDip;

        double widthZoom = (_viewportWidth - FitMargin) / pageWidthDip;
        double zoom = widthZoom;

        if (ZoomMode == ZoomMode.FitPage && _viewportHeight > 0)
        {
            double heightZoom = (_viewportHeight - FitMargin) / pageHeightDip;
            zoom = Math.Min(widthZoom, heightZoom);
        }

        SetZoom(zoom, ZoomMode);
    }

    private void SetZoom(double value, ZoomMode mode)
    {
        double clamped = Math.Clamp(value, MinZoom, MaxZoom);
        ZoomMode = mode;

        if (Math.Abs(clamped - Zoom) < 0.0001)
        {
            return;
        }

        Zoom = clamped;
    }

    partial void OnZoomChanged(double value)
    {
        // Detail tiles are pinned to the old zoom's pixel grid — drop them; the view re-reports
        // visible regions once layout settles.
        ClearAllDetail();

        if (Mode == ViewMode.Grid)
        {
            RebuildGrid();
        }
        else
        {
            ApplyLayout();
        }

        if (_deferRerender)
        {
            // Wheel / pinch zoom: let the old bitmaps stretch during the gesture, re-render once
            // it settles.
            _rerenderTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            _rerenderTimer.Tick -= OnRerenderTimerTick;
            _rerenderTimer.Tick += OnRerenderTimerTick;
            _rerenderTimer.Stop();
            _rerenderTimer.Start();
        }
        else
        {
            _rerenderTimer?.Stop();
            RerenderRealized(clearQueue: true);
        }
    }

    private void OnRerenderTimerTick(object? sender, EventArgs e)
    {
        _rerenderTimer!.Stop();
        RerenderRealized(clearQueue: true);
    }

    // --- Search ---------------------------------------------------------------------------

    /// <summary>The floating find bar over the page area (Ctrl+F / the strip's magnifier).</summary>
    [ObservableProperty]
    private bool _isSearchBarOpen;

    /// <summary>Asks the view to move keyboard focus into the find bar's text box.</summary>
    public event Action? SearchBarFocusRequested;

    /// <summary>Show the find bar and focus its box (Ctrl+F, or the strip's search button).</summary>
    [RelayCommand]
    public void OpenSearchBar()
    {
        IsSearchBarOpen = true;
        SearchBarFocusRequested?.Invoke();
    }

    /// <summary>Hide the find bar and drop the current search highlights (Esc / ✕).</summary>
    [RelayCommand]
    private void CloseSearchBar()
    {
        IsSearchBarOpen = false;
        ClearSearch();
    }

    /// <summary>The term + case option the current <see cref="_hits"/> came from — Enter on an
    /// unchanged query steps to the next match instead of searching again.</summary>
    private (string Term, bool MatchCase)? _searchedQuery;

    /// <summary>
    /// Search the document, streaming results in as pages are scanned (<see cref="PdfSearch.Search"/>):
    /// it starts at the page being read and wraps round, and the first batch selects the first
    /// match at or after that page — so on a big standard the nearest hit shows almost at once.
    /// Later batches only add to the list and the count; they never move the view (the reader may
    /// already be looking at that first hit, or have moved on). Page text is cached per document,
    /// so refining or repeating a search only re-reads pages that match.
    /// </summary>
    [RelayCommand]
    private async Task SearchAsync()
    {
        string term = SearchText;

        // Enter again on the same query = next match (Ctrl+F, type, Enter, Enter, Enter…).
        if (!IsSearching && _hits.Count > 0 && _searchedQuery == (term, MatchCase))
        {
            MoveToHit((_activeHit + 1) % _hits.Count);
            return;
        }

        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;

        ResetSearchState();

        if (string.IsNullOrWhiteSpace(term))
        {
            OnPropertyChanged(nameof(MatchSummary));
            return;
        }

        int startPage = Mode == ViewMode.TwoPage ? SpreadLeftIndex : Math.Max(0, CurrentPage - 1);
        SynchronizationContext? ui = SynchronizationContext.Current;

        void OnBatch(IReadOnlyList<SearchHit> batch)
        {
            // Worker thread. Batches are ≤ ~8/s (PdfSearch.BatchInterval), so posting each is cheap.
            ui?.Post(_ =>
            {
                if (ReferenceEquals(_searchCts, cts) && !cts.IsCancellationRequested)
                {
                    MergeSearchHits(batch, startPage);
                }
            }, null);
        }

        IsSearching = true;
        try
        {
            PdfSearchOptions options = MatchCase ? PdfSearchOptions.MatchCase : PdfSearchOptions.None;
            IReadOnlyList<SearchHit> hits = await Task.Run(
                () => _search.Search(term, options, startPage, ui is null ? null : new Action<IReadOnlyList<SearchHit>>(OnBatch), cts.Token),
                cts.Token).ConfigureAwait(true);

            if (cts.Token.IsCancellationRequested)
            {
                return;
            }

            // The complete, sorted list — normally identical to what the batches built up (they're
            // posted ahead of this continuation), so this just settles the count and selection.
            ReplaceSearchHits(hits, startPage);
            _searchedQuery = (term, MatchCase);
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer search
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                IsSearching = false;
                _searchCts = null;
            }
        }
    }

    private static int CompareHits(SearchHit a, SearchHit b) =>
        a.PageIndex != b.PageIndex ? a.PageIndex.CompareTo(b.PageIndex) : a.CharStart.CompareTo(b.CharStart);

    private void MergeSearchHits(IReadOnlyList<SearchHit> batch, int startPage)
    {
        var merged = new List<SearchHit>(_hits.Count + batch.Count);
        merged.AddRange(_hits);
        merged.AddRange(batch);
        merged.Sort(CompareHits);
        ReplaceSearchHits(merged, startPage);
    }

    /// <summary>Swap in a new hit list, keeping the selected hit selected (by identity — page +
    /// char range). With nothing selected yet, select the first hit at or after
    /// <paramref name="startPage"/> (wrapping) and scroll to it; otherwise only the count, the
    /// "n / total" label and the highlights update.</summary>
    private void ReplaceSearchHits(IReadOnlyList<SearchHit> hits, int startPage)
    {
        SearchHit? active = _activeHit >= 0 && _activeHit < _hits.Count ? _hits[_activeHit] : null;
        _hits = hits;
        TotalMatches = hits.Count;
        if (hits.Count == 0)
        {
            _activeHit = -1;
            CurrentMatchNumber = 0;
            ApplyHighlights();
            OnPropertyChanged(nameof(MatchSummary));
            return;
        }

        if (active is null)
        {
            int first = 0;
            for (int i = 0; i < hits.Count; i++)
            {
                if (hits[i].PageIndex >= startPage)
                {
                    first = i;
                    break;
                }
            }

            MoveToHit(first);
            return;
        }

        int kept = -1;
        for (int i = 0; i < hits.Count; i++)
        {
            if (hits[i].PageIndex == active.PageIndex && hits[i].CharStart == active.CharStart
                && hits[i].CharCount == active.CharCount)
            {
                kept = i;
                break;
            }
        }

        _activeHit = kept >= 0 ? kept : 0;
        CurrentMatchNumber = _activeHit + 1;
        ApplyHighlights();
    }

    [RelayCommand(CanExecute = nameof(CanNavigateMatches))]
    private async Task NextMatch()
    {
        // Pressing Prev/Next with a typed-but-not-yet-run term should search, not do nothing —
        // unless a search is already streaming in, which would only be restarted from scratch.
        if (_hits.Count == 0)
        {
            if (!IsSearching)
            {
                await SearchAsync();
            }

            return;
        }

        MoveToHit((_activeHit + 1) % _hits.Count);
    }

    [RelayCommand(CanExecute = nameof(CanNavigateMatches))]
    private async Task PreviousMatch()
    {
        if (_hits.Count == 0)
        {
            if (!IsSearching)
            {
                await SearchAsync();
                if (_hits.Count > 0)
                {
                    MoveToHit(_hits.Count - 1);
                }
            }

            return;
        }

        MoveToHit((_activeHit - 1 + _hits.Count) % _hits.Count);
    }

    private bool CanNavigateMatches() => _hits.Count > 0 || !string.IsNullOrWhiteSpace(SearchText);

    /// <summary>
    /// Used by folder-wide "Find in files": land on one match without re-searching the document.
    /// <paramref name="knownHits"/> is every hit the folder scan already found in this file (its
    /// exact page + character range), so this only has to resolve rects for those specific pages
    /// — <see cref="PdfSearch.HitAt"/> touches one page each, versus <see cref="PdfSearch.FindAll"/>
    /// scanning every page in the document, which made opening a match in a large book feel like
    /// it was being searched all over again (because it was). A hit whose range no longer checks
    /// out (the file changed since the scan) is silently dropped rather than failing the whole
    /// jump.
    /// </summary>
    public async Task GoToSearchHitAsync(
        IReadOnlyList<FolderSearchHit> knownHits, int targetPageIndex, int targetCharStart, int targetCharCount,
        string term, bool matchCase)
    {
        _searchCts?.Cancel();
        _searchCts = null;

        MatchCase = matchCase;
        SearchText = term;
        IsSearchBarOpen = true;
        ResetSearchState();

        IsSearching = true;
        try
        {
            IReadOnlyList<SearchHit> hits = await Task.Run(() =>
            {
                var resolved = new List<SearchHit>(knownHits.Count);
                foreach (FolderSearchHit known in knownHits)
                {
                    if (_search.HitAt(known.PageIndex, known.CharStart, known.CharCount) is { } hit)
                    {
                        resolved.Add(hit);
                    }
                }

                return (IReadOnlyList<SearchHit>)resolved;
            }).ConfigureAwait(true);

            _hits = hits;
            TotalMatches = hits.Count;

            if (hits.Count == 0)
            {
                GoToPage(targetPageIndex + 1);
                return;
            }

            int index = 0;
            for (int i = 0; i < hits.Count; i++)
            {
                if (hits[i].PageIndex == targetPageIndex && hits[i].CharStart == targetCharStart)
                {
                    index = i;
                    break;
                }
            }

            MoveToHit(index);
        }
        finally
        {
            IsSearching = false;
        }
    }

    [RelayCommand]
    private void ClearSearch()
    {
        _searchCts?.Cancel();
        _searchCts = null;
        IsSearching = false; // the cancelled run's finally no longer owns _searchCts, so it won't
        SearchText = string.Empty;
        ResetSearchState();
        OnPropertyChanged(nameof(MatchSummary));
    }

    private void ResetSearchState()
    {
        _searchedQuery = null;
        _hits = [];
        _activeHit = -1;
        TotalMatches = 0;
        CurrentMatchNumber = 0;
        foreach (PageSlotViewModel slot in Pages)
        {
            if (slot.Highlights.Count > 0)
            {
                slot.Highlights = [];
            }
        }
    }

    private void MoveToHit(int index)
    {
        _activeHit = index;
        CurrentMatchNumber = index + 1;
        SearchHit hit = _hits[index];
        ApplyHighlights();

        _suppressScrollSync = true;
        CurrentPage = Mode == ViewMode.TwoPage
            ? Math.Min(PageCount, ((hit.PageIndex / 2) * 2) + 1)
            : hit.PageIndex + 1;
        _suppressScrollSync = false;

        if (IsPaged)
        {
            PagesView.Refresh();
            RequestRenderForCurrentPage();
        }

        // Continuous scrolling: put the match itself in the middle of the viewport rather than
        // top-aligning its page (which leaves a hit near the foot of the page off-screen or at the
        // very bottom edge). Paged / grid modes keep the page-level jump.
        if (!IsPaged && Mode != ViewMode.Grid && HitCentreFraction(hit) is { } centre)
        {
            ScrollToHitRequested?.Invoke(hit.PageIndex, centre.Y, centre.X);
            return;
        }

        ScrollToPageRequested?.Invoke(hit.PageIndex);
    }

    /// <summary>Scroll so the given point of a page — (page index, fraction down, fraction across)
    /// of its layout box — sits in the middle of the viewport. Raised for the active search hit.</summary>
    public event Action<int, double, double>? ScrollToHitRequested;

    /// <summary>Where the centre of a hit's rects falls on its page, as fractions of the page's
    /// layout box (rotation- and crop-aware, same transform as the highlight overlay).</summary>
    private Point? HitCentreFraction(SearchHit hit)
    {
        if (hit.Rects.Count == 0 || hit.PageIndex < 0 || hit.PageIndex >= Pages.Count)
        {
            return null;
        }

        PageSlotViewModel slot = Pages[hit.PageIndex];
        if (slot.LayoutWidth <= 0 || slot.LayoutHeight <= 0)
        {
            return null;
        }

        double scale = SlotScale(slot);
        PdfSize unrotated = _document.GetUnrotatedPageSize(hit.PageIndex);
        PdfRotation rotation = _document.GetPageRotation(hit.PageIndex);
        PdfPoint crop = _document.GetCropOrigin(hit.PageIndex);

        double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
        foreach (PdfRect rect in hit.Rects)
        {
            DeviceRect d = PdfCoordinates.PageToDevice(rect, unrotated, rotation, scale, crop);
            left = Math.Min(left, d.X);
            top = Math.Min(top, d.Y);
            right = Math.Max(right, d.X + d.Width);
            bottom = Math.Max(bottom, d.Y + d.Height);
        }

        return new Point(
            Math.Clamp((left + right) / 2 / slot.LayoutWidth, 0, 1),
            Math.Clamp((top + bottom) / 2 / slot.LayoutHeight, 0, 1));
    }

    /// <summary>Breathing room around a search highlight, as a fraction of the line box's height
    /// (on top of the small pad <see cref="PdfTextExtractor.MergeIntoLineRects"/> already adds,
    /// which is shared with the tighter text-selection highlight). PDFium's char boxes hug the
    /// glyph ink, so without this a match reads as a box drawn flush against the letters.</summary>
    private const double SearchHighlightPadY = 0.22;
    private const double SearchHighlightPadX = 0.30;

    private void ApplyHighlights()
    {
        var byPage = _hits
            .Select((hit, index) => (hit, index))
            .GroupBy(x => x.hit.PageIndex)
            .ToDictionary(g => g.Key, g => g.ToList());

        foreach (PageSlotViewModel slot in Pages)
        {
            if (!byPage.TryGetValue(slot.PageIndex, out var pageHits))
            {
                if (slot.Highlights.Count > 0)
                {
                    slot.Highlights = [];
                }

                continue;
            }

            double scale = SlotScale(slot);
            PdfSize unrotated = _document.GetUnrotatedPageSize(slot.PageIndex);
            PdfRotation rotation = _document.GetPageRotation(slot.PageIndex);
            PdfPoint crop = _document.GetCropOrigin(slot.PageIndex);
            var rects = new List<HighlightRect>();

            foreach ((SearchHit hit, int hitIndex) in pageHits)
            {
                bool active = hitIndex == _activeHit;
                foreach (PdfRect rect in hit.Rects)
                {
                    DeviceRect d = PdfCoordinates.PageToDevice(rect, unrotated, rotation, scale, crop);
                    // Pad relative to the line's thickness on screen; on a page turned 90/270
                    // the text runs vertically, so thickness is the width and the pads swap.
                    bool sideways = rotation is PdfRotation.Clockwise90 or PdfRotation.CounterClockwise90;
                    double line = sideways ? d.Width : d.Height;
                    double padY = Math.Max(1.5, line * SearchHighlightPadY);
                    double padX = Math.Max(2.0, line * SearchHighlightPadX);
                    if (sideways)
                    {
                        (padX, padY) = (padY, padX);
                    }

                    rects.Add(new HighlightRect(
                        new Rect(d.X - padX, d.Y - padY, d.Width + (2 * padX), d.Height + (2 * padY)), active));
                }
            }

            slot.Highlights = rects;
        }
    }

    // --- Annotations ------------------------------------------------------------------------

    private readonly Dictionary<int, IReadOnlyList<PdfCharBox>> _charBoxCache = [];

    private int _selectionPage = -1;
    private int _selectionAnchor = -1;
    private int _selectionHead = -1;
    private IReadOnlyList<PdfRect> _pendingQuads = [];

    /// <summary>Selected text flattened to one line — what a citation quote wants; the PDF's own
    /// line-wrap points are just where that line happened to run out of column width.</summary>
    private string _pendingText = string.Empty;

    /// <summary>Selected text with its original line breaks kept (just normalised to
    /// <see cref="Environment.NewLine"/>) — what a plain copy wants, e.g. a list or an address.</summary>
    private string _pendingRawText = string.Empty;

    [ObservableProperty]
    private bool _commentToolActive;

    /// <summary>When on, dragging on a page draws a freehand highlighter stroke. Mirrored to both panes.</summary>
    [ObservableProperty]
    private bool _highlighterToolActive;

    /// <summary>Palette key the highlighter pen uses ("Yellow" … or "Custom").</summary>
    [ObservableProperty]
    private string _inkColorKey = AnnotationColors.Default;

    /// <summary>The ARGB for the current palette key, resolving "Custom" against the shared value.</summary>
    public uint CurrentAnnotationColorArgb =>
        AnnotationColors.ToArgb(InkColorKey, AnnotationColors.CustomColorArgb);

    /// <summary>Highlighter stroke width, in PDF points.</summary>
    private const double InkStrokeWidthPoints = 12.0;

    private int _inkPage = -1;
    private List<PdfPoint>? _inkStroke;

    /// <summary>Id of the annotation to draw as selected (e.g. picked from the annotations list).</summary>
    [ObservableProperty]
    private System.Guid? _selectedAnnotationId;

    /// <summary>Format-toolbar model for the current selection, or null when the bar shouldn't show.</summary>
    [ObservableProperty]
    private AnnotationFormatViewModel? _selectedFormat;

    /// <summary>Page the format toolbar anchors to, or -1.</summary>
    public int SelectedFormatPage { get; private set; } = -1;

    /// <summary>Top-centre of the selected annotation in that page slot's DIP space (the bar hangs above it).</summary>
    public Point SelectedFormatAnchor { get; private set; }

    /// <summary>Raised when the format toolbar's target or anchor changes; the view repositions it.</summary>
    public event System.EventHandler? SelectedFormatChanged;

    /// <summary>Raised when the user picks a colour from the "Custom…" swatch (new ARGB) — the tab persists it.</summary>
    public event System.Action<uint>? CustomColorPicked;

    /// <summary>Page a finished text selection is on, or -1. The view watches this to raise the popup.</summary>
    public int PendingSelectionPage { get; private set; } = -1;

    /// <summary>Bounding box of a finished text selection, in that page slot's DIP space.</summary>
    public Rect PendingSelectionBounds { get; private set; }

    public bool HasPendingSelection => PendingSelectionPage >= 0 && _pendingQuads.Count > 0;

    /// <summary>Author stamped on annotations this session.</summary>
    private static string Author => System.Environment.UserName;

    /// <summary>The fixed highlight palette, for the selection popup.</summary>
    public IReadOnlyList<string> HighlightColorKeys => AnnotationColors.Keys;

    /// <summary>Whether <paramref name="pageIndex"/> is a page this pane currently shows.</summary>
    public bool HasPage(int pageIndex) => pageIndex >= 0 && pageIndex < Pages.Count;

    /// <summary>Map a point within a page slot (DIP, top-left origin) to unrotated page space
    /// (MediaBox origin — the space char boxes, quads and ink points live in).</summary>
    public PdfPoint DevicePointToPage(int pageIndex, double deviceX, double deviceY)
    {
        PageSlotViewModel slot = Pages[pageIndex];
        return PdfCoordinates.DeviceToPage(deviceX, deviceY,
            _document.GetUnrotatedPageSize(pageIndex), _document.GetPageRotation(pageIndex),
            SlotScale(slot), _document.GetCropOrigin(pageIndex));
    }

    partial void OnSelectedAnnotationIdChanged(System.Guid? value) => BuildAnnotationOverlays();

    /// <summary>Kinds whose selection raises the floating format toolbar (not ink / image — no styling there).</summary>
    internal static bool HasFormatBar(PdfAnnotationKind kind) => kind is not (PdfAnnotationKind.Ink or PdfAnnotationKind.Image);

    /// <summary>Rebuild <see cref="SelectedFormat"/> + its anchor from the current selection. Called at the
    /// end of <see cref="BuildAnnotationOverlays"/> (and so on every selection / annotation change).</summary>
    private void RefreshSelectedFormat()
    {
        bool dragging = _movingShapeId is not null || _resizingShapeId is not null
            || _leaderTipId is not null || _lineEndpointId is not null;

        if (!AnnotationsVisible || dragging || SelectedAnnotationId is not System.Guid id)
        {
            SetFormat(null, -1, default);
            return;
        }

        (int page, PdfAnnotation? found) = FindAnnotation(id);
        if (found is not { } a || !HasFormatBar(a.Kind) || page < 0 || page >= Pages.Count)
        {
            SetFormat(null, -1, default);
            return;
        }

        PageSlotViewModel slot = Pages[page];
        double scale = SlotScale(slot);
        DeviceRect d = PdfCoordinates.PageToDevice(
            a.Bounds, _document.GetUnrotatedPageSize(page), _document.GetPageRotation(page),
            scale, _document.GetCropOrigin(page));
        SetFormat(new AnnotationFormatViewModel(this, a), page, new Point(d.X + (d.Width / 2), d.Y));
    }

    private void SetFormat(AnnotationFormatViewModel? vm, int page, Point anchor)
    {
        SelectedFormat = vm;
        SelectedFormatPage = page;
        SelectedFormatAnchor = anchor;
        SelectedFormatChanged?.Invoke(this, System.EventArgs.Empty);
    }

    void IAnnotationFormatHost.DeleteAnnotation(System.Guid id) => DeleteAnnotationCommand.Execute(id);

    /// <summary>Apply a styling edit to one annotation (used by the format toolbar).</summary>
    public void ApplyFormat(System.Guid id, System.Func<PdfAnnotation, PdfAnnotation> mutate)
    {
        (int page, PdfAnnotation? found) = FindAnnotation(id);
        if (found is { } a)
        {
            _document.UpdateAnnotation(page, mutate(a) with { Modified = System.DateTimeOffset.Now });
        }
    }

    /// <summary>Open the colour picker seeded with <paramref name="fallback"/>; returns the picked ARGB or null.</summary>
    public uint? PickCustomColor(uint fallback)
    {
        // Let the triggering popup click unwind so the modal activates properly (see OpenEditor note).
        Application.Current?.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        uint? picked = ColorPickerWindow.Pick(fallback, Application.Current?.MainWindow);
        if (picked is { } c)
        {
            AnnotationColors.CustomColorArgb = c;
            CustomColorPicked?.Invoke(c);
        }

        return picked;
    }

    /// <summary>Re-fit a text box / callout after its font size changed from the format toolbar.</summary>
    public void ResizeTextBoxForFont(System.Guid id, double fontSize)
    {
        (int page, PdfAnnotation? found) = FindAnnotation(id);
        if (found is not { } a || a.Kind is not (PdfAnnotationKind.TextBox or PdfAnnotationKind.Callout))
        {
            return;
        }

        string? text = a.Contents;
        PdfRect box = a.AutoSize ? FitTextBox(a.Box, text, fontSize) : GrowToFitText(a.Box, text, fontSize);
        PdfAnnotation updated = a with { FontSize = fontSize, Quads = [box], Modified = System.DateTimeOffset.Now };
        if (a.Kind == PdfAnnotationKind.Callout && a.Leader.Count >= 1)
        {
            PdfPoint tip = a.Leader[0];
            updated = updated with { Strokes = [new[] { tip, BoxAttachPoint(box, tip) }] };
        }

        _document.UpdateAnnotation(page, updated);
    }

    /// <summary>
    /// Select the topmost highlight band or ink stroke under <paramref name="pt"/> (unrotated
    /// page space). Returns true when one was hit; clears the selection and returns false otherwise.
    /// </summary>
    public bool TrySelectAnnotationAt(int pageIndex, PdfPoint pt)
    {
        if (!AnnotationsVisible)
        {
            return false;
        }

        IReadOnlyList<PdfAnnotation> annotations = _document.GetAnnotations(pageIndex);
        for (int i = annotations.Count - 1; i >= 0; i--)
        {
            PdfAnnotation a = annotations[i];

            if (a.Kind == PdfAnnotationKind.Highlight)
            {
                foreach (PdfRect q in a.Quads)
                {
                    if (pt.X >= q.Left && pt.X <= q.Right && pt.Y >= q.Bottom && pt.Y <= q.Top)
                    {
                        SelectedAnnotationId = a.Id;
                        return true;
                    }
                }
            }
            else if (a.Kind == PdfAnnotationKind.Ink && HitsInk(a, pt))
            {
                SelectedAnnotationId = a.Id;
                return true;
            }
            else if (a.Kind is PdfAnnotationKind.TextBox or PdfAnnotationKind.Callout or PdfAnnotationKind.Cloud)
            {
                PdfRect b = a.Box;
                double left = Math.Min(b.Left, b.Right), right = Math.Max(b.Left, b.Right);
                double bottom = Math.Min(b.Top, b.Bottom), top = Math.Max(b.Top, b.Bottom);
                if (pt.X >= left && pt.X <= right && pt.Y >= bottom && pt.Y <= top)
                {
                    SelectedAnnotationId = a.Id;
                    return true;
                }
            }
        }

        SelectedAnnotationId = null;
        return false;
    }

    private static bool HitsInk(PdfAnnotation ink, PdfPoint pt)
    {
        double tolerance = (Math.Max(1, ink.StrokeWidth) / 2) + 3;
        double toleranceSq = tolerance * tolerance;

        foreach (IReadOnlyList<PdfPoint> stroke in ink.Strokes)
        {
            for (int i = 1; i < stroke.Count; i++)
            {
                if (DistanceSqToSegment(pt, stroke[i - 1], stroke[i]) <= toleranceSq)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static double DistanceSqToSegment(PdfPoint p, PdfPoint a, PdfPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double lenSq = (dx * dx) + (dy * dy);
        double t = lenSq <= 0 ? 0 : Math.Clamp((((p.X - a.X) * dx) + ((p.Y - a.Y) * dy)) / lenSq, 0, 1);
        double cx = a.X + (t * dx), cy = a.Y + (t * dy);
        return ((p.X - cx) * (p.X - cx)) + ((p.Y - cy) * (p.Y - cy));
    }

    /// <summary>When false, the annotation overlay is hidden on every page (a view-only toggle;
    /// the annotations are untouched and still saved).</summary>
    [ObservableProperty]
    private bool _annotationsVisible = true;

    partial void OnAnnotationsVisibleChanged(bool value) => BuildAnnotationOverlays();

    /// <summary>Project every page's annotations into its slot's DIP space for the overlay.</summary>
    public void BuildAnnotationOverlays()
    {
        foreach (PageSlotViewModel slot in Pages)
        {
            IReadOnlyList<PdfAnnotation> annotations = AnnotationsVisible
                ? _document.GetAnnotations(slot.PageIndex)
                : [];
            if (annotations.Count == 0)
            {
                if (slot.Annotations.Count > 0)
                {
                    slot.Annotations = [];
                }

                continue;
            }

            double scale = SlotScale(slot);
            PdfSize unrotated = _document.GetUnrotatedPageSize(slot.PageIndex);
            PdfRotation rotation = _document.GetPageRotation(slot.PageIndex);
            PdfPoint crop = _document.GetCropOrigin(slot.PageIndex);

            var visuals = new List<AnnotationVisual>(annotations.Count);
            foreach (PdfAnnotation stored in annotations)
            {
                // Show a shape being dragged / resized / re-pointed at its live offset without committing it.
                PdfAnnotation annotation =
                    stored.Id == _movingShapeId ? MoveShape(stored, _moveOffsetPage.Dx, _moveOffsetPage.Dy)
                    : stored.Id == _resizingShapeId ? ResizeShape(stored, _resizeHandle, _resizeDeltaPage.Dx, _resizeDeltaPage.Dy)
                    : stored.Id == _leaderTipId ? MoveLeaderTip(stored, _leaderTipDeltaPage.Dx, _leaderTipDeltaPage.Dy)
                    : stored.Id == _lineEndpointId ? MoveLineEndpoint(stored, _lineEndpointIndex, _lineEndpointDeltaPage.Dx, _lineEndpointDeltaPage.Dy)
                    : stored;

                var rects = new List<Rect>();
                if (annotation.Kind == PdfAnnotationKind.Highlight)
                {
                    foreach (PdfRect quad in annotation.Quads)
                    {
                        DeviceRect d = PdfCoordinates.PageToDevice(quad, unrotated, rotation, scale, crop);
                        rects.Add(new Rect(d.X, d.Y, d.Width, d.Height));
                    }
                }

                var strokes = new List<PointCollection>();
                if (annotation.Kind == PdfAnnotationKind.Ink)
                {
                    foreach (IReadOnlyList<PdfPoint> stroke in annotation.Strokes)
                    {
                        var pts = new PointCollection(stroke.Count);
                        foreach (PdfPoint p in stroke)
                        {
                            (double x, double y) = PdfCoordinates.PageToDevicePoint(p, unrotated, rotation, scale, crop);
                            pts.Add(new Point(x, y));
                        }

                        strokes.Add(pts);
                    }
                }

                DeviceRect bounds = PdfCoordinates.PageToDevice(annotation.Bounds, unrotated, rotation, scale, crop);
                var marker = new Rect(Math.Max(0, bounds.X + bounds.Width - 8), Math.Max(0, bounds.Y - 6), 17, 17);

                Rect box = default;
                var leader = new PointCollection();
                var leaderArrow = new PointCollection();
                var handles = new List<Rect>();
                var endpointHandles = new List<Rect>();
                Rect leaderTipHandle = default;
                Geometry? cloud = null;
                var tick = new PointCollection();
                var measure = new PointCollection();
                Geometry? measureTicks = null;
                string measureLabel = string.Empty;
                Rect measureLabelBox = default;

                if (annotation.Kind == PdfAnnotationKind.Comment)
                {
                    // A fixed-size note pin anchored at the marker spot (constant on screen at any zoom).
                    DeviceRect d = PdfCoordinates.PageToDevice(annotation.Box, unrotated, rotation, scale, crop);
                    const double pin = 26;
                    box = new Rect(d.X, Math.Max(0, d.Y + d.Height - pin), pin, pin);
                    marker = new Rect(box.Right - 4, Math.Max(0, box.Top - 22), 18, 18); // trash, above the pin
                }
                else if (annotation.IsMeasurement)
                {
                    foreach (PdfPoint p in annotation.Vertices)
                    {
                        (double x, double y) = PdfCoordinates.PageToDevicePoint(p, unrotated, rotation, scale, crop);
                        measure.Add(new Point(x, y));
                    }

                    if (annotation.Kind == PdfAnnotationKind.MeasureDistance)
                    {
                        var bars = new GeometryGroup();
                        foreach ((PdfPoint from, PdfPoint to) in PdfMeasure.EndTicks(annotation.Vertices))
                        {
                            (double x1, double y1) = PdfCoordinates.PageToDevicePoint(from, unrotated, rotation, scale, crop);
                            (double x2, double y2) = PdfCoordinates.PageToDevicePoint(to, unrotated, rotation, scale, crop);
                            bars.Children.Add(new LineGeometry(new Point(x1, y1), new Point(x2, y2)));
                        }

                        bars.Freeze();
                        measureTicks = bars;
                    }

                    // The caption: same text and Helvetica-metric box as the saved appearance, kept
                    // upright on screen (a rotated page's saved caption turns with the page).
                    measureLabel = PdfMeasure.Caption(annotation);
                    PdfPoint anchor = PdfMeasure.CaptionAnchor(annotation.Kind, annotation.Vertices);
                    (double ax, double ay) = PdfCoordinates.PageToDevicePoint(anchor, unrotated, rotation, scale, crop);
                    double lw = (PdfTextWrap.MeasureHelvetica(measureLabel, PdfMeasure.CaptionFontSize)
                        + (2 * PdfMeasure.CaptionPadding)) * scale * 1.08; // slack: system font vs AFM
                    double lh = (PdfMeasure.CaptionFontSize + (2 * PdfMeasure.CaptionPadding)) * scale;
                    measureLabelBox = new Rect(ax - (lw / 2), ay - (lh / 2), lw, lh);
                    marker = new Rect(Math.Max(0, measureLabelBox.Right - 4), Math.Max(0, measureLabelBox.Top - 22), 18, 18);

                    if (annotation.Id == SelectedAnnotationId)
                    {
                        const double es = 11;
                        foreach (Point v in measure)
                        {
                            endpointHandles.Add(new Rect(v.X - (es / 2), v.Y - (es / 2), es, es));
                        }
                    }
                }
                else if (annotation.Kind is PdfAnnotationKind.Line or PdfAnnotationKind.Arrow)
                {
                    foreach (PdfPoint p in annotation.Leader)
                    {
                        (double x, double y) = PdfCoordinates.PageToDevicePoint(p, unrotated, rotation, scale, crop);
                        leader.Add(new Point(x, y));
                    }

                    if (annotation.Kind == PdfAnnotationKind.Arrow && leader.Count >= 2)
                    {
                        leaderArrow = LeaderArrowHead(leader[0], leader[1]);
                    }

                    if (leader.Count >= 1)
                    {
                        marker = new Rect(Math.Max(0, leader[0].X - 6), Math.Max(0, leader[0].Y - 26), 18, 18);
                    }

                    if (annotation.Id == SelectedAnnotationId && leader.Count >= 2)
                    {
                        const double es = 11;
                        endpointHandles.Add(new Rect(leader[0].X - (es / 2), leader[0].Y - (es / 2), es, es));
                        endpointHandles.Add(new Rect(leader[1].X - (es / 2), leader[1].Y - (es / 2), es, es));
                    }
                }
                else if (annotation.Kind is PdfAnnotationKind.TextBox or PdfAnnotationKind.Callout
                    or PdfAnnotationKind.Cloud or PdfAnnotationKind.Image or PdfAnnotationKind.Rectangle
                    or PdfAnnotationKind.Ellipse or PdfAnnotationKind.Tick)
                {
                    DeviceRect d = PdfCoordinates.PageToDevice(annotation.Box, unrotated, rotation, scale, crop);
                    box = new Rect(d.X, d.Y, d.Width, d.Height);

                    // Float the trash button above the box's top-right, clear of the corner
                    // resize handle and (usually) the leader / its tip handle.
                    marker = new Rect(Math.Max(0, box.Right - 6), Math.Max(0, box.Top - 26), 18, 18);

                    foreach (PdfPoint p in annotation.Leader)
                    {
                        (double x, double y) = PdfCoordinates.PageToDevicePoint(p, unrotated, rotation, scale, crop);
                        leader.Add(new Point(x, y));
                    }

                    if (leader.Count >= 2)
                    {
                        leaderArrow = LeaderArrowHead(leader[0], leader[1]);
                    }

                    if (annotation.Kind == PdfAnnotationKind.Cloud)
                    {
                        cloud = ShapeGeometry.Cloud(box, 8 * scale);
                    }

                    if (annotation.Kind == PdfAnnotationKind.Tick)
                    {
                        // Page-space points mapped one by one, so a tick on a rotated page turns
                        // with the page exactly as its saved appearance does.
                        foreach (PdfPoint p in PdfAnnotation.TickPoints(annotation.Box))
                        {
                            (double x, double y) = PdfCoordinates.PageToDevicePoint(p, unrotated, rotation, scale, crop);
                            tick.Add(new Point(x, y));
                        }
                    }

                    if (annotation.Id == SelectedAnnotationId)
                    {
                        const double hs = 9;
                        foreach (Point c in new[]
                        {
                            box.TopLeft, box.TopRight, box.BottomLeft, box.BottomRight,
                        })
                        {
                            handles.Add(new Rect(c.X - (hs / 2), c.Y - (hs / 2), hs, hs));
                        }

                        if (annotation.Kind == PdfAnnotationKind.Callout && leader.Count >= 1)
                        {
                            const double ts = 11;
                            leaderTipHandle = new Rect(leader[0].X - (ts / 2), leader[0].Y - (ts / 2), ts, ts);

                            // Keep the trash button clear of the leader: put it on the side of the
                            // box the leader does NOT come out of (attach point is leader[1]).
                            bool leaderOnTopOrRight = leader.Count >= 2
                                && (leader[1].X >= box.Right - 1 || leader[1].Y <= box.Top + 1);
                            marker = leaderOnTopOrRight
                                ? new Rect(Math.Max(0, box.Left - 12), Math.Max(0, box.Top - 26), 18, 18)
                                : new Rect(Math.Max(0, box.Right - 6), Math.Max(0, box.Top - 26), 18, 18);
                        }
                    }
                }

                Brush? fillBrush = annotation.FillArgb is { } fa
                    ? new SolidColorBrush(AnnotationColors.ToColor(fa)) { Opacity = ((fa >> 24) & 0xFF) / 255.0 }
                    : null;

                visuals.Add(new AnnotationVisual(annotation.Id, annotation.Kind, rects, marker,
                    AnnotationColors.ToColor(annotation.ColorArgb), annotation.HasNote,
                    annotation.Id == SelectedAnnotationId)
                {
                    Strokes = strokes,
                    StrokeThickness = Math.Max(1, annotation.StrokeWidth * scale),
                    ShapeStrokeThickness = Math.Max(0.5, annotation.EffectiveLineWidth * scale),
                    ShapeDash = annotation.Dashed ? [3.0, 2.5] : null,
                    ShapeFillBrush = fillBrush,
                    TextBrush = new SolidColorBrush(annotation.TextColorArgb is { } tc
                        ? AnnotationColors.ToColor(tc) : Colors.Black),
                    ShowBorder = !annotation.Borderless,
                    Box = box,
                    Leader = leader,
                    LeaderArrow = leaderArrow,
                    ResizeHandles = handles,
                    EndpointHandles = endpointHandles,
                    LeaderTipHandle = leaderTipHandle,
                    CloudGeometry = cloud,
                    TickPoints = tick,
                    MeasurePoints = measure,
                    MeasureEndTicks = measureTicks,
                    MeasureLabel = measureLabel,
                    MeasureLabelBox = measureLabelBox,
                    MeasureLabelFontSize = Math.Max(4, PdfMeasure.CaptionFontSize * scale),
                    BoxText = annotation.Contents ?? string.Empty,
                    BoxFontSize = Math.Max(4, (annotation.FontSize > 0 ? annotation.FontSize : PdfAnnotation.DefaultFontSize) * scale),
                    NoteText = annotation.Contents ?? string.Empty,
                    NoteMeta = FormatNoteMeta(annotation),
                    ReplyCount = annotation.Replies.Count,
                    Image = annotation.Kind == PdfAnnotationKind.Image ? DecodeImage(annotation) : null,
                });
            }

            slot.Annotations = visuals;
        }

        RefreshSelectedFormat();
    }

    private double SlotScale(PageSlotViewModel slot) =>
        slot.SizePoints.Width > 0 ? slot.LayoutWidth / slot.SizePoints.Width : PdfCoordinates.PointToDip * Zoom;

    private readonly Dictionary<System.Guid, System.Windows.Media.ImageSource> _imageCache = [];

    private System.Windows.Media.ImageSource? DecodeImage(PdfAnnotation annotation)
    {
        if (annotation.ImageData is not { Length: > 0 } bytes)
        {
            return null;
        }

        if (_imageCache.TryGetValue(annotation.Id, out System.Windows.Media.ImageSource? cached))
        {
            return cached;
        }

        try
        {
            var image = new System.Windows.Media.Imaging.BitmapImage();
            image.BeginInit();
            image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            image.StreamSource = new System.IO.MemoryStream(bytes, writable: false);
            image.EndInit();
            image.Freeze();
            _imageCache[annotation.Id] = image;
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static string FormatNoteMeta(PdfAnnotation annotation)
    {
        string author = annotation.Author?.Trim() ?? string.Empty;
        string date = (annotation.Modified ?? annotation.Created) is { } when
            ? when.LocalDateTime.ToString("d MMM yyyy")
            : string.Empty;
        return string.Join(
            " · ",
            new[] { author, date }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    // --- In-document links ----------------------------------------------------------------

    /// <summary>Raw link regions per page (from PDFium), read once and kept until the pages reload.</summary>
    private readonly Dictionary<int, IReadOnlyList<PdfLink>> _linkCache = [];

    /// <summary>Detected textual cross-references per page, resolved against <see cref="_clausePageMap"/>.</summary>
    private readonly Dictionary<int, IReadOnlyList<PdfCrossRef>> _crossRefCache = [];

    private IReadOnlyDictionary<string, int> _clausePageMap = new Dictionary<string, int>();

    private PdfLinkTerms _linkTerms = PdfLinkTerms.Default;

    /// <summary>Supply the clause-number → page map so cross-references become clickable.</summary>
    public void SetClausePageMap(IReadOnlyDictionary<string, int> map) => SetClausePageMap(map, _linkTerms);

    /// <summary>As <see cref="SetClausePageMap(IReadOnlyDictionary{string, int})"/>, finding references with
    /// <paramref name="terms"/>' clause cues and table / figure words.</summary>
    public void SetClausePageMap(IReadOnlyDictionary<string, int> map, PdfLinkTerms terms)
    {
        _linkTerms = terms;
        _clausePageMap = map;
        _crossRefCache.Clear();
        InvalidatePageDataLoads();
        BuildLinkOverlays();
    }

    /// <summary>
    /// Project each realised page's <c>/Link</c> regions (and detected cross-references) into its
    /// slot's DIP space. Only what's already cached is drawn; a page not read yet is queued for
    /// <see cref="LoadLinkDataAsync"/>, which fills the caches off the UI thread and calls back
    /// here. So this stays cheap to call on every scroll / zoom / layout change.
    /// </summary>
    /// <remarks>
    /// The reads used to happen inline, on the UI thread. <see cref="PdfLinks.Read"/> loads the
    /// page's text layer for web-link detection and <see cref="PdfCrossReferences.Scan"/> walks
    /// every char box — and both take the global PDFium lock, which the render worker holds for
    /// the whole of a page render. So scrolling a new page into view could stall the UI thread
    /// behind a large render before it even started its own read. A link overlay that turns up a
    /// few tens of milliseconds after the page does is invisible to the user; a stalled scroll is not.
    /// </remarks>
    public void BuildLinkOverlays()
    {
        List<int>? toLoad = null;

        foreach (PageSlotViewModel slot in Pages)
        {
            if (!slot.IsRealized)
            {
                ClearLinkOverlay(slot);
                continue;
            }

            bool haveLinks = _linkCache.TryGetValue(slot.PageIndex, out IReadOnlyList<PdfLink>? links);
            IReadOnlyList<PdfCrossRef> crossRefs = Array.Empty<PdfCrossRef>();
            bool haveCrossRefs = _clausePageMap.Count == 0
                || _crossRefCache.TryGetValue(slot.PageIndex, out crossRefs!);

            if (!haveLinks || !haveCrossRefs)
            {
                (toLoad ??= []).Add(slot.PageIndex);
                crossRefs ??= Array.Empty<PdfCrossRef>();
            }

            links ??= Array.Empty<PdfLink>();

            if (links.Count == 0 && crossRefs.Count == 0)
            {
                ClearLinkOverlay(slot);
                continue;
            }

            double scale = SlotScale(slot);
            PdfSize unrotated = _document.GetUnrotatedPageSize(slot.PageIndex);
            PdfRotation rotation = _document.GetPageRotation(slot.PageIndex);
            PdfPoint crop = _document.GetCropOrigin(slot.PageIndex);

            // This runs on every scroll event. Rebuilding an unchanged page's overlay replaced its
            // list with fresh LinkVisuals, which made WPF recreate every link button on the page —
            // a contents page with hundreds of links did that many times a second, and scrolling
            // stuttered wherever link-heavy pages were on screen. Only rebuild when the inputs
            // (the cached lists, by reference, and the page geometry) actually changed.
            var key = (links, crossRefs, scale, unrotated, rotation, crop);
            if (slot.LinkOverlayKey is { } previous && previous.Equals(key))
            {
                continue;
            }

            slot.LinkOverlayKey = key;

            var visuals = new List<LinkVisual>(links.Count + crossRefs.Count);
            foreach (PdfLink link in links)
            {
                DeviceRect d = PdfCoordinates.PageToDevice(link.Rect, unrotated, rotation, scale, crop);
                visuals.Add(new LinkVisual(new Rect(d.X, d.Y, d.Width, d.Height), link.TargetPageIndex, link.Uri)
                {
                    Follow = FollowLinkCommand,
                });
            }

            foreach (PdfCrossRef reference in crossRefs)
            {
                DeviceRect d = PdfCoordinates.PageToDevice(reference.Rect, unrotated, rotation, scale, crop);
                visuals.Add(new LinkVisual(
                    new Rect(d.X, d.Y, d.Width, d.Height), reference.TargetPageIndex, null, reference.Label)
                {
                    Follow = FollowLinkCommand,
                });
            }

            slot.Links = visuals;
        }

        if (toLoad is not null)
        {
            _ = LoadLinkDataAsync(toLoad);
        }
    }

    private static void ClearLinkOverlay(PageSlotViewModel slot)
    {
        slot.LinkOverlayKey = null;
        if (slot.Links.Count > 0)
        {
            slot.Links = [];
        }
    }

    /// <summary>Bumped whenever the per-page link / cross-ref / char-box caches are invalidated, so
    /// a background read that finishes afterwards knows its result is stale and drops it.</summary>
    private int _pageDataGeneration;

    /// <summary>Pages with a background link / cross-ref read in progress (current generation only).</summary>
    private readonly HashSet<int> _linkLoadsInFlight = [];

    /// <summary>Pages with a background char-box read in progress (current generation only).</summary>
    private readonly HashSet<int> _charBoxLoadsInFlight = [];

    private bool _disposed;

    private void InvalidatePageDataLoads()
    {
        _pageDataGeneration++;
        _linkLoadsInFlight.Clear();
        _charBoxLoadsInFlight.Clear();
    }

    /// <summary>Read the links (and, once a clause map is set, the cross-references) of
    /// <paramref name="pages"/> on a worker thread, then cache them and redraw the overlays. Runs
    /// on, and resumes on, the UI thread — only the PDFium reads leave it, so the caches are
    /// never touched concurrently.</summary>
    private async Task LoadLinkDataAsync(List<int> pages)
    {
        pages.RemoveAll(p => !_linkLoadsInFlight.Add(p));
        if (pages.Count == 0)
        {
            return;
        }

        int generation = _pageDataGeneration;
        IReadOnlyDictionary<string, int> clauseMap = _clausePageMap;
        PdfLinkTerms terms = _linkTerms;
        var work = pages
            .Select(p => (Page: p, NeedLinks: !_linkCache.ContainsKey(p),
                NeedCrossRefs: clauseMap.Count > 0 && !_crossRefCache.ContainsKey(p)))
            .ToList();
        PdfDocument document = _document;

        List<(int Page, IReadOnlyList<PdfLink>? Links, IReadOnlyList<PdfCrossRef>? CrossRefs)>? results = null;
        try
        {
            results = await Task.Run(() => work.Select(w => (
                    w.Page,
                    w.NeedLinks ? ReadOrEmpty(() => PdfLinks.Read(document, w.Page)) : null,
                    w.NeedCrossRefs ? ReadOrEmpty(() => PdfCrossReferences.Scan(document, w.Page, clauseMap, terms)) : null))
                .ToList());
        }
        catch (Exception ex) when (ex is ObjectDisposedException or ArgumentOutOfRangeException)
        {
            // The tab closed, or pages were removed, mid-read — the result is moot either way.
        }
        finally
        {
            if (generation == _pageDataGeneration)
            {
                _linkLoadsInFlight.ExceptWith(pages);
            }
        }

        if (results is null || _disposed || generation != _pageDataGeneration)
        {
            return; // superseded — whatever invalidated the caches has already asked for a rebuild
        }

        foreach ((int page, IReadOnlyList<PdfLink>? links, IReadOnlyList<PdfCrossRef>? crossRefs) in results)
        {
            if (links is not null)
            {
                _linkCache[page] = links;
            }

            if (crossRefs is not null)
            {
                _crossRefCache[page] = crossRefs;
            }
        }

        BuildLinkOverlays();
    }

    /// <summary>A page whose links / text can't be read just contributes nothing.</summary>
    private static IReadOnlyList<T> ReadOrEmpty<T>(Func<IReadOnlyList<T>> read)
    {
        try
        {
            return read();
        }
        catch (PdfException)
        {
            return [];
        }
    }

    /// <summary>Follow a link the user clicked: jump to its page, or open its URL.</summary>
    [RelayCommand]
    private void FollowLink(LinkVisual? link)
    {
        if (link is null)
        {
            return;
        }

        if (link.TargetPageIndex is int page)
        {
            GoToPage(page + 1);
            return;
        }

        if (link.Uri is { Length: > 0 } uri
            && Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed)
            && parsed.Scheme is "http" or "https" or "mailto")
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(parsed.AbsoluteUri)
                {
                    UseShellExecute = true,
                });
            }
            catch (System.Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Nothing to do — the OS declined to open the link.
            }
        }
    }

    // --- Text selection (driven by PdfPaneView mouse handlers) --------------------------

    public void BeginTextSelection(int pageIndex, PdfPoint pagePoint)
    {
        ClearTextSelection();
        _selectionPage = pageIndex;
        _selectionAnchor = _selectionHead = NearestCharIndex(pageIndex, pagePoint);
        UpdateSelectionRects();
    }

    public void ExtendTextSelection(PdfPoint pagePoint)
    {
        if (_selectionPage < 0)
        {
            return;
        }

        _selectionHead = NearestCharIndex(_selectionPage, pagePoint);
        UpdateSelectionRects();
    }

    /// <summary>Finish a drag. Returns true when a non-empty run of text was selected.</summary>
    public bool EndTextSelection()
    {
        if (_selectionPage < 0 || _selectionAnchor < 0 || _selectionHead < 0)
        {
            ClearTextSelection();
            return false;
        }

        int lo = Math.Min(_selectionAnchor, _selectionHead);
        int hi = Math.Max(_selectionAnchor, _selectionHead);
        IReadOnlyList<PdfRect> quads = BuildLineQuads(_selectionPage, lo, hi);
        if (quads.Count == 0)
        {
            ClearTextSelection();
            return false;
        }

        _pendingQuads = quads;
        PendingSelectionPage = _selectionPage;

        IReadOnlyList<PdfCharBox> pageChars = CharBoxes(_selectionPage);
        string rawConcat = hi >= lo && hi < pageChars.Count
            ? string.Concat(Enumerable.Range(lo, hi - lo + 1).Select(i => pageChars[i].Text))
            : string.Empty;
        _pendingText = rawConcat.ReplaceLineEndings(" ").Trim();
        _pendingRawText = rawConcat.ReplaceLineEndings().Trim();

        double scale = SlotScale(Pages[_selectionPage]);
        PdfSize unrotated = _document.GetUnrotatedPageSize(_selectionPage);
        PdfRotation rotation = _document.GetPageRotation(_selectionPage);
        PdfPoint crop = _document.GetCropOrigin(_selectionPage);
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (PdfRect quad in quads)
        {
            DeviceRect d = PdfCoordinates.PageToDevice(quad, unrotated, rotation, scale, crop);
            minX = Math.Min(minX, d.X);
            minY = Math.Min(minY, d.Y);
            maxX = Math.Max(maxX, d.X + d.Width);
            maxY = Math.Max(maxY, d.Y + d.Height);
        }

        PendingSelectionBounds = new Rect(minX, minY, maxX - minX, maxY - minY);
        OnPropertyChanged(nameof(HasPendingSelection));
        return true;
    }

    public void ClearTextSelection()
    {
        _selectionPage = _selectionAnchor = _selectionHead = -1;
        _pendingQuads = [];
        _pendingText = string.Empty;
        _pendingRawText = string.Empty;
        PendingSelectionPage = -1;
        foreach (PageSlotViewModel slot in Pages)
        {
            if (slot.SelectionRects.Count > 0)
            {
                slot.SelectionRects = [];
            }
        }

        OnPropertyChanged(nameof(HasPendingSelection));
    }

    // --- Freehand highlighter (driven by PdfPaneView mouse handlers) --------------------

    public void BeginInk(int pageIndex, PdfPoint pagePoint)
    {
        _inkPage = pageIndex;
        _inkStroke = [pagePoint];
        UpdateInkPreview();
    }

    public void ExtendInk(PdfPoint pagePoint)
    {
        if (_inkStroke is null)
        {
            return;
        }

        PdfPoint last = _inkStroke[^1];
        double dx = pagePoint.X - last.X, dy = pagePoint.Y - last.Y;
        if ((dx * dx) + (dy * dy) < 1.5) // ~1.2pt: keep the polyline light
        {
            return;
        }

        _inkStroke.Add(pagePoint);
        UpdateInkPreview();
    }

    /// <summary>Drop a highlighter stroke in progress without adding it.</summary>
    public void CancelInk()
    {
        _inkStroke = null;
        _inkPage = -1;
        ClearInkPreview();
    }

    /// <summary>Finish a highlighter stroke; commits it as an ink annotation when it has length.</summary>
    public void EndInk()
    {
        List<PdfPoint>? stroke = _inkStroke;
        int page = _inkPage;
        _inkStroke = null;
        _inkPage = -1;
        ClearInkPreview();

        if (stroke is null || page < 0 || stroke.Count < 2)
        {
            return; // a stray click with no drag draws nothing
        }

        _document.AddAnnotation(page, PdfAnnotation.NewInk(
            [stroke], CurrentAnnotationColorArgb, InkStrokeWidthPoints, Author));
    }

    private void UpdateInkPreview()
    {
        if (_inkStroke is null || _inkPage < 0)
        {
            return;
        }

        PageSlotViewModel slot = Pages[_inkPage];
        double scale = SlotScale(slot);
        PdfSize unrotated = _document.GetUnrotatedPageSize(_inkPage);
        PdfRotation rotation = _document.GetPageRotation(_inkPage);
        PdfPoint crop = _document.GetCropOrigin(_inkPage);

        var pts = new System.Windows.Media.PointCollection(_inkStroke.Count);
        foreach (PdfPoint p in _inkStroke)
        {
            (double x, double y) = PdfCoordinates.PageToDevicePoint(p, unrotated, rotation, scale, crop);
            pts.Add(new Point(x, y));
        }

        slot.InkPreview = pts;
        var brush = new SolidColorBrush(AnnotationColors.ToColor(InkColorKey)) { Opacity = 0.45 };
        brush.Freeze();
        slot.InkPreviewBrush = brush;
        slot.InkPreviewThickness = Math.Max(1, InkStrokeWidthPoints * scale);
    }

    private void ClearInkPreview()
    {
        foreach (PageSlotViewModel slot in Pages)
        {
            if (slot.InkPreview is not null)
            {
                slot.InkPreview = null;
            }
        }
    }

    // --- Table extraction: drag a rectangle over a table -------------------------------

    /// <summary>When on, dragging a rectangle over a page marks a region to reconstruct as a table.</summary>
    [ObservableProperty]
    private bool _tableSelectActive;

    /// <summary>Raised on drop with the 0-based page and the region in MediaBox page space.</summary>
    public event Action<int, PdfRect>? TableRegionSelected;

    private int _tablePage = -1;
    private PdfPoint _tableAnchor;
    private PdfPoint _tableHead;

    public void BeginTableSelect(int pageIndex, PdfPoint pagePoint)
    {
        _tablePage = pageIndex;
        _tableAnchor = _tableHead = pagePoint;
        UpdateTablePreview();
    }

    public void ExtendTableSelect(PdfPoint pagePoint)
    {
        if (_tablePage < 0)
        {
            return;
        }

        _tableHead = pagePoint;
        UpdateTablePreview();
    }

    /// <summary>Drop a table marquee in progress (the tool stays armed).</summary>
    public void CancelTableSelect()
    {
        _tablePage = -1;
        ClearShapePreview();
    }

    public void EndTableSelect()
    {
        int page = _tablePage;
        PdfPoint a = _tableAnchor, b = _tableHead;
        _tablePage = -1;
        ClearShapePreview();
        TableSelectActive = false;

        var region = new PdfRect(
            Math.Min(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.X, b.X), Math.Min(a.Y, b.Y));
        if (page >= 0 && region.Width > 6 && region.Height > 6)
        {
            TableRegionSelected?.Invoke(page, region);
        }
    }

    private void UpdateTablePreview()
    {
        if (_tablePage < 0)
        {
            return;
        }

        PageSlotViewModel slot = Pages[_tablePage];
        double scale = SlotScale(slot);
        var pageRect = new PdfRect(
            Math.Min(_tableAnchor.X, _tableHead.X), Math.Max(_tableAnchor.Y, _tableHead.Y),
            Math.Max(_tableAnchor.X, _tableHead.X), Math.Min(_tableAnchor.Y, _tableHead.Y));
        DeviceRect d = PdfCoordinates.PageToDevice(
            pageRect, _document.GetUnrotatedPageSize(_tablePage), _document.GetPageRotation(_tablePage),
            scale, _document.GetCropOrigin(_tablePage));
        slot.ShapePreview = new Rect(d.X, d.Y, d.Width, d.Height);
        slot.ShapePreviewLeader = null;
        slot.ShapePreviewArrow = null;
    }

    // --- Shape tools: drag a rectangle to drop a text box / cloud ------------------------

    /// <summary>The armed shape tool (mirrored from the tab). Cleared once a shape is placed.</summary>
    [ObservableProperty]
    private ShapeTool _shapeTool;

    /// <summary>Side (points) of a tick dropped with a plain click.</summary>
    internal const double DefaultTickSize = 18;

    private int _shapePage = -1;
    private PdfPoint _shapeAnchor;
    private PdfPoint _shapeHead;

    public void BeginShape(int pageIndex, PdfPoint pagePoint)
    {
        _shapePage = pageIndex;
        _shapeAnchor = _shapeHead = pagePoint;
        UpdateShapePreview();
    }

    public void ExtendShape(PdfPoint pagePoint)
    {
        if (_shapePage < 0)
        {
            return;
        }

        _shapeHead = pagePoint;
        UpdateShapePreview();
    }

    /// <summary>Finish the drag; drops the shape and (for text kinds) opens the editor for its text.</summary>
    public void EndShape()
    {
        int page = _shapePage;
        PdfPoint a = _shapeAnchor, b = _shapeHead;
        ShapeTool tool = ShapeTool;
        _shapePage = -1;
        ClearShapePreview();

        if (page < 0)
        {
            return;
        }

        uint shapeColour = CurrentAnnotationColorArgb;

        if (tool == ShapeTool.Tick)
        {
            // Not one-shot: checking a drawing means ticking item after item. A click drops a
            // standard-size tick centred on the point; a drag sizes it. Not selected, so no format
            // bar pops up per tick (click one afterwards to restyle it). Esc / the toolbar disarms.
            var dragged = new PdfRect(
                Math.Min(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.X, b.X), Math.Min(a.Y, b.Y));
            PdfRect tickBox = dragged.Width >= 8 && dragged.Height >= 8
                ? dragged
                : new PdfRect(a.X - (DefaultTickSize / 2), a.Y + (DefaultTickSize / 2),
                              a.X + (DefaultTickSize / 2), a.Y - (DefaultTickSize / 2));
            _document.AddAnnotation(page, PdfAnnotation.NewTick(tickBox, shapeColour, Author));
            return;
        }

        ShapeTool = ShapeTool.None; // one-shot

        if (tool is ShapeTool.Line or ShapeTool.Arrow)
        {
            // Too short to be a real drag → a small default segment so a click still works.
            double dx = b.X - a.X, dy = b.Y - a.Y;
            if ((dx * dx) + (dy * dy) < 25)
            {
                b = new PdfPoint(a.X + 60, a.Y);
            }

            PdfAnnotation line = tool == ShapeTool.Arrow
                ? PdfAnnotation.NewArrow(a, b, shapeColour, Author)
                : PdfAnnotation.NewLine(a, b, shapeColour, Author);
            _document.AddAnnotation(page, line);
            SelectedAnnotationId = line.Id;
            return;
        }

        if (tool is ShapeTool.Rectangle or ShapeTool.Ellipse)
        {
            var r = new PdfRect(
                Math.Min(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.X, b.X), Math.Min(a.Y, b.Y));
            if (r.Width < 8 || r.Height < 8)
            {
                r = DefaultBoxAt(a, 160, 100);
            }

            PdfAnnotation shape = tool == ShapeTool.Ellipse
                ? PdfAnnotation.NewEllipse(r, shapeColour, Author)
                : PdfAnnotation.NewRectangle(r, shapeColour, Author);
            _document.AddAnnotation(page, shape);
            SelectedAnnotationId = shape.Id;
            return;
        }

        if (tool == ShapeTool.Callout)
        {
            // Drag from the thing you're pointing at (a = tip) to where the note goes (b).
            PdfPoint tip = a, boxCorner = b;
            uint calloutColor = CurrentAnnotationColorArgb;
            OpenEditor(PdfAnnotationKind.Callout, string.Empty, null,
                canDelete: false, Author, System.DateTimeOffset.Now, null, result =>
                {
                    if (result.Outcome == AnnotationEditorOutcome.Save)
                    {
                        string? text = string.IsNullOrWhiteSpace(result.Contents) ? null : result.Contents;
                        PdfRect cBox = FitTextBox(DefaultBoxAt(boxCorner, 190, 60), text, result.FontSize);
                        PdfAnnotation callout = PdfAnnotation.NewCallout(
                            cBox, [tip, BoxAttachPoint(cBox, tip)], text,
                            calloutColor, result.FontSize, Author) with { Replies = result.Replies };
                        _document.AddAnnotation(page, callout);
                        SelectedAnnotationId = callout.Id;
                    }
                });
            return;
        }

        var box = new PdfRect(
            Math.Min(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.X, b.X), Math.Min(a.Y, b.Y));

        // A stray click with no real drag: give a sensible default box so the tool still works.
        if (box.Width < 8 || box.Height < 8)
        {
            box = tool == ShapeTool.Cloud ? DefaultBoxAt(a, 160, 90) : DefaultBoxAt(a, 180, 60);
        }

        if (tool == ShapeTool.Cloud)
        {
            _document.AddAnnotation(page, PdfAnnotation.NewCloud(box, CurrentAnnotationColorArgb, Author));
            return;
        }

        // Text box: place it, then open the editor for its text (styling is on the format bar).
        PdfRect draggedBox = box;
        uint color = CurrentAnnotationColorArgb;
        OpenEditor(PdfAnnotationKind.TextBox, string.Empty, null, canDelete: false,
            Author, System.DateTimeOffset.Now, null, result =>
            {
                if (result.Outcome == AnnotationEditorOutcome.Save)
                {
                    string? text = string.IsNullOrWhiteSpace(result.Contents) ? null : result.Contents;
                    PdfAnnotation textBox = PdfAnnotation.NewTextBox(
                        FitTextBox(draggedBox, text, result.FontSize), text, color, result.FontSize, Author)
                        with { Replies = result.Replies };
                    _document.AddAnnotation(page, textBox);
                    SelectedAnnotationId = textBox.Id;
                }
            });
    }

    /// <summary>
    /// Paste the clipboard onto <paramref name="pageIndex"/> around <paramref name="centre"/>
    /// (unrotated page points): an image / screenshot / image file → an image annotation, else
    /// text → a text box. The new annotation is selected so it can be dragged into place.
    /// </summary>
    public void PasteFromClipboard(int pageIndex, PdfPoint centre)
    {
        if (pageIndex < 0 || pageIndex >= _document.PageCount)
        {
            return;
        }

        PdfSize pageSize = _document.GetUnrotatedPageSize(pageIndex);

        if (ClipboardImagePng() is { } png && DecodedSize(png) is var (dw, dh) && dw > 0 && dh > 0)
        {
            // px → pt at 1:1, then cap to ~85 % of the page so it lands visible.
            double w = dw, h = dh;
            double k = Math.Min(1, Math.Min(pageSize.Width * 0.85 / w, pageSize.Height * 0.85 / h));
            w *= k;
            h *= k;
            var box = new PdfRect(centre.X - (w / 2), centre.Y + (h / 2), centre.X + (w / 2), centre.Y - (h / 2));
            PdfAnnotation image = PdfAnnotation.NewImage(box, png, Author);
            _document.AddAnnotation(pageIndex, image);
            SelectedAnnotationId = image.Id;
            AnnotationsVisible = true;
            return;
        }

        string? text = ClipboardText();
        if (!string.IsNullOrWhiteSpace(text))
        {
            double fontSize = PdfAnnotation.DefaultFontSize;
            PdfRect box = FitTextBox(DefaultBoxAt(new PdfPoint(centre.X - 110, centre.Y + 40), 220, 80), text, fontSize);
            PdfAnnotation textBox = PdfAnnotation.NewTextBox(box, text, CurrentAnnotationColorArgb, fontSize, Author);
            _document.AddAnnotation(pageIndex, textBox);
            SelectedAnnotationId = textBox.Id;
            AnnotationsVisible = true;
        }
    }

    private static byte[]? ClipboardImagePng()
    {
        try
        {
            if (System.Windows.Clipboard.ContainsImage() &&
                System.Windows.Clipboard.GetImage() is { } source)
            {
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
                using var ms = new System.IO.MemoryStream();
                encoder.Save(ms);
                return ms.ToArray();
            }

            if (System.Windows.Clipboard.ContainsFileDropList())
            {
                foreach (string? file in System.Windows.Clipboard.GetFileDropList())
                {
                    if (file is not null && IsImageFile(file) && System.IO.File.Exists(file))
                    {
                        return System.IO.File.ReadAllBytes(file);
                    }
                }
            }
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // clipboard busy / unreadable
        }

        return null;
    }

    private static string? ClipboardText()
    {
        try
        {
            return System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : null;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private static bool IsImageFile(string path)
    {
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff";
    }

    private static (double Width, double Height)? DecodedSize(byte[] encoded)
    {
        try
        {
            var frame = System.Windows.Media.Imaging.BitmapFrame.Create(
                new System.IO.MemoryStream(encoded, writable: false),
                System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,
                System.Windows.Media.Imaging.BitmapCacheOption.None);
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or System.IO.FileFormatException)
        {
            return null;
        }
    }

    /// <summary>Shrink-wrap <paramref name="box"/> to just fit <paramref name="text"/> at
    /// <paramref name="fontSize"/> — never wider than the box, keeping its top-left anchored.</summary>
    private static PdfRect FitTextBox(PdfRect box, string? text, double fontSize)
    {
        if (fontSize <= 0)
        {
            fontSize = PdfAnnotation.DefaultFontSize;
        }

        double maxW = box.Width >= 40 ? box.Width : 220;
        (double w, double h) = PdfTextWrap.FittedSize(text, maxW, fontSize);
        double width = Math.Max(40, w);
        double height = Math.Max(fontSize * 1.7, h);
        return new PdfRect(box.Left, box.Top, box.Left + width, box.Top - height);
    }

    /// <summary>Keep a user-sized box's width but grow its height if the text no longer fits (never shrink).</summary>
    private static PdfRect GrowToFitText(PdfRect box, string? text, double fontSize)
    {
        if (fontSize <= 0)
        {
            fontSize = PdfAnnotation.DefaultFontSize;
        }

        double top = Math.Max(box.Top, box.Bottom), bottom = Math.Min(box.Top, box.Bottom);
        double left = Math.Min(box.Left, box.Right), right = Math.Max(box.Left, box.Right);
        (_, double needed) = PdfTextWrap.FittedSize(text, right - left, fontSize);
        double height = Math.Max(top - bottom, needed);
        return new PdfRect(left, top, right, top - height);
    }

    /// <summary>Near any segment (incl. an area's closing edge), inside an area, or on the caption.</summary>
    internal static bool HitsMeasurement(PdfAnnotation a, PdfPoint pt, double tolerance)
    {
        IReadOnlyList<PdfPoint> v = a.Vertices;
        bool closed = a.Kind == PdfAnnotationKind.MeasureArea;
        int segments = closed ? v.Count : v.Count - 1;
        for (int i = 0; i < segments; i++)
        {
            if (DistanceToSegment(pt, v[i], v[(i + 1) % v.Count]) <= tolerance)
            {
                return true;
            }
        }

        if (closed && PointInPolygon(pt, v))
        {
            return true;
        }

        PdfRect c = PdfMeasure.CaptionRect(a);
        return pt.X >= c.Left && pt.X <= c.Right && pt.Y >= c.Bottom && pt.Y <= c.Top;
    }

    private static bool PointInPolygon(PdfPoint p, IReadOnlyList<PdfPoint> poly)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            if ((poly[i].Y > p.Y) != (poly[j].Y > p.Y)
                && p.X < ((poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y)) + poly[i].X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private static double DistanceToSegment(PdfPoint p, PdfPoint a, PdfPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double lenSq = (dx * dx) + (dy * dy);
        double t = lenSq < 1e-6 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0, 1);
        double cx = a.X + (t * dx), cy = a.Y + (t * dy);
        return Math.Sqrt(((p.X - cx) * (p.X - cx)) + ((p.Y - cy) * (p.Y - cy)));
    }

    /// <summary>A box of the given point size with its top-left at <paramref name="topLeft"/>.</summary>
    private static PdfRect DefaultBoxAt(PdfPoint topLeft, double width, double height) =>
        new(topLeft.X, topLeft.Y, topLeft.X + width, topLeft.Y - height);

    /// <summary>The point on the edge of <paramref name="box"/> that a leader from <paramref name="target"/>
    /// should attach to (nearest edge midpoint).</summary>
    private static PdfPoint BoxAttachPoint(PdfRect box, PdfPoint target)
    {
        double l = Math.Min(box.Left, box.Right), r = Math.Max(box.Left, box.Right);
        double bt = Math.Min(box.Top, box.Bottom), tp = Math.Max(box.Top, box.Bottom);
        double cx = (l + r) / 2, cy = (bt + tp) / 2;

        if (target.X < l) return new PdfPoint(l, cy);
        if (target.X > r) return new PdfPoint(r, cy);
        return target.Y > cy ? new PdfPoint(cx, tp) : new PdfPoint(cx, bt);
    }

    // --- Moving a placed shape box -------------------------------------------------------

    private System.Guid? _movingShapeId;
    private (double Dx, double Dy) _moveOffsetPage;

    /// <summary>The topmost text box / callout / cloud / note marker under <paramref name="pt"/>, or null.</summary>
    public System.Guid? TryHitShapeBox(int pageIndex, PdfPoint pt)
    {
        if (!AnnotationsVisible)
        {
            return null;
        }

        double scale = SlotScale(Pages[pageIndex]);
        IReadOnlyList<PdfAnnotation> annotations = _document.GetAnnotations(pageIndex);
        for (int i = annotations.Count - 1; i >= 0; i--)
        {
            PdfAnnotation a = annotations[i];

            if (a.Kind is PdfAnnotationKind.Line or PdfAnnotationKind.Arrow
                && a.Leader.Count >= 2
                && DistanceToSegment(pt, a.Leader[0], a.Leader[1]) <= 6 / Math.Max(0.05, scale))
            {
                return a.Id;
            }

            if (a.IsMeasurement && HitsMeasurement(a, pt, 6 / Math.Max(0.05, scale)))
            {
                return a.Id;
            }

            if (a.Kind is not (PdfAnnotationKind.TextBox or PdfAnnotationKind.Callout
                or PdfAnnotationKind.Cloud or PdfAnnotationKind.Comment or PdfAnnotationKind.Image
                or PdfAnnotationKind.Rectangle or PdfAnnotationKind.Ellipse or PdfAnnotationKind.Tick))
            {
                continue;
            }

            PdfRect b = a.Box;
            double l = Math.Min(b.Left, b.Right), r = Math.Max(b.Left, b.Right);
            double bt = Math.Min(b.Top, b.Bottom), tp = Math.Max(b.Top, b.Bottom);

            if (a.Kind == PdfAnnotationKind.Comment)
            {
                // The note pin is a fixed ~26px badge anchored at the marker's bottom-left.
                double sz = 28 / Math.Max(0.05, scale);
                r = l + sz;
                tp = bt + sz;
            }

            if (pt.X >= l && pt.X <= r && pt.Y >= bt && pt.Y <= tp)
            {
                return a.Id;
            }
        }

        return null;
    }

    public void BeginShapeMove(System.Guid id)
    {
        _movingShapeId = id;
        _moveOffsetPage = (0, 0);
        SelectedAnnotationId = id;
    }

    public void PreviewShapeMove(double dxPage, double dyPage)
    {
        if (_movingShapeId is null)
        {
            return;
        }

        _moveOffsetPage = (dxPage, dyPage);
        BuildAnnotationOverlays();
    }

    /// <summary>Commit a move; a delta under ~1pt is treated as a click (no edit).</summary>
    public void EndShapeMove(double dxPage, double dyPage)
    {
        System.Guid? id = _movingShapeId;
        _movingShapeId = null;
        _moveOffsetPage = (0, 0);
        if (id is null)
        {
            return;
        }

        (int page, PdfAnnotation? found) = FindAnnotation(id.Value);
        if (found is not { } a || (Math.Abs(dxPage) < 1 && Math.Abs(dyPage) < 1))
        {
            BuildAnnotationOverlays();
            return;
        }

        _document.UpdateAnnotation(page, MoveShape(a, dxPage, dyPage) with { Modified = System.DateTimeOffset.Now });
    }

    public void CancelShapeMove()
    {
        _movingShapeId = null;
        _moveOffsetPage = (0, 0);
        BuildAnnotationOverlays();
    }

    /// <summary>Offset a shape's box by (dx, dy) page points; a callout keeps its tip and re-attaches the leader.</summary>
    internal static PdfAnnotation MoveShape(PdfAnnotation a, double dx, double dy)
    {
        if (a.Kind is PdfAnnotationKind.Line or PdfAnnotationKind.Arrow && a.Leader.Count >= 2)
        {
            PdfPoint[] shifted = a.Leader.Select(p => new PdfPoint(p.X + dx, p.Y + dy)).ToArray();
            return a with { Strokes = [shifted] };
        }

        if (a.IsMeasurement)
        {
            return a with { Strokes = [a.Vertices.Select(p => new PdfPoint(p.X + dx, p.Y + dy)).ToArray()] };
        }

        var box = new PdfRect(a.Box.Left + dx, a.Box.Top + dy, a.Box.Right + dx, a.Box.Bottom + dy);
        if (a.Kind == PdfAnnotationKind.Callout && a.Leader.Count >= 1)
        {
            PdfPoint tip = a.Leader[0];
            return a with { Quads = [box], Strokes = [new[] { tip, BoxAttachPoint(box, tip) }] };
        }

        return a with { Quads = [box] };
    }

    // --- Resizing a placed shape box ----------------------------------------------------

    private const double MinBoxWidth = 24;
    private const double MinBoxHeight = 14;

    private System.Guid? _resizingShapeId;
    private BoxHandle _resizeHandle;
    private (double Dx, double Dy) _resizeDeltaPage;

    /// <summary>If <paramref name="pt"/> lands on a corner handle of the currently-selected shape, which one.</summary>
    public (System.Guid Id, BoxHandle Handle)? TryHitResizeHandle(int pageIndex, PdfPoint pt)
    {
        if (!AnnotationsVisible || SelectedAnnotationId is not System.Guid sel)
        {
            return null;
        }

        PdfAnnotation? a = _document.GetAnnotations(pageIndex).FirstOrDefault(x => x.Id == sel);
        if (a is null || a.Kind is not (PdfAnnotationKind.TextBox or PdfAnnotationKind.Callout
            or PdfAnnotationKind.Cloud or PdfAnnotationKind.Image or PdfAnnotationKind.Rectangle
            or PdfAnnotationKind.Ellipse or PdfAnnotationKind.Tick))
        {
            return null;
        }

        double tol = 11 / Math.Max(0.05, SlotScale(Pages[pageIndex]));
        PdfRect b = a.Box;
        double l = Math.Min(b.Left, b.Right), r = Math.Max(b.Left, b.Right);
        double bt = Math.Min(b.Top, b.Bottom), tp = Math.Max(b.Top, b.Bottom);

        (double X, double Y, BoxHandle H)[] corners =
        [
            (l, tp, BoxHandle.TopLeft), (r, tp, BoxHandle.TopRight),
            (l, bt, BoxHandle.BottomLeft), (r, bt, BoxHandle.BottomRight),
        ];

        foreach ((double cx, double cy, BoxHandle h) in corners)
        {
            if (Math.Abs(pt.X - cx) <= tol && Math.Abs(pt.Y - cy) <= tol)
            {
                return (a.Id, h);
            }
        }

        return null;
    }

    public void BeginShapeResize(System.Guid id, BoxHandle handle)
    {
        _resizingShapeId = id;
        _resizeHandle = handle;
        _resizeDeltaPage = (0, 0);
        SelectedAnnotationId = id;
    }

    public void PreviewShapeResize(double dxPage, double dyPage)
    {
        if (_resizingShapeId is null)
        {
            return;
        }

        _resizeDeltaPage = (dxPage, dyPage);
        BuildAnnotationOverlays();
    }

    public void EndShapeResize(double dxPage, double dyPage)
    {
        System.Guid? id = _resizingShapeId;
        BoxHandle handle = _resizeHandle;
        _resizingShapeId = null;
        _resizeDeltaPage = (0, 0);
        if (id is null)
        {
            return;
        }

        (int page, PdfAnnotation? found) = FindAnnotation(id.Value);
        if (found is not { } a || (Math.Abs(dxPage) < 1 && Math.Abs(dyPage) < 1))
        {
            BuildAnnotationOverlays();
            return;
        }

        _document.UpdateAnnotation(page, ResizeShape(a, handle, dxPage, dyPage) with { Modified = System.DateTimeOffset.Now });
    }

    public void CancelShapeResize()
    {
        _resizingShapeId = null;
        _resizeDeltaPage = (0, 0);
        BuildAnnotationOverlays();
    }

    /// <summary>Move one corner of the shape's box by (dx, dy) page points, keeping a minimum size and
    /// (for a callout) re-attaching the leader. Sets <see cref="PdfAnnotation.AutoSize"/> off.</summary>
    internal static PdfAnnotation ResizeShape(PdfAnnotation a, BoxHandle handle, double dx, double dy)
    {
        PdfRect b = a.Box;
        double l = Math.Min(b.Left, b.Right), r = Math.Max(b.Left, b.Right);
        double bt = Math.Min(b.Top, b.Bottom), tp = Math.Max(b.Top, b.Bottom);

        switch (handle)
        {
            case BoxHandle.TopLeft: l += dx; tp += dy; break;
            case BoxHandle.TopRight: r += dx; tp += dy; break;
            case BoxHandle.BottomLeft: l += dx; bt += dy; break;
            case BoxHandle.BottomRight: r += dx; bt += dy; break;
        }

        if (r - l < MinBoxWidth)
        {
            if (handle is BoxHandle.TopLeft or BoxHandle.BottomLeft)
            {
                l = r - MinBoxWidth;
            }
            else
            {
                r = l + MinBoxWidth;
            }
        }

        if (tp - bt < MinBoxHeight)
        {
            if (handle is BoxHandle.TopLeft or BoxHandle.TopRight)
            {
                tp = bt + MinBoxHeight;
            }
            else
            {
                bt = tp - MinBoxHeight;
            }
        }

        var box = new PdfRect(l, tp, r, bt);
        PdfAnnotation resized = a with { Quads = [box], AutoSize = false };
        if (a.Kind == PdfAnnotationKind.Callout && a.Leader.Count >= 1)
        {
            PdfPoint tip = a.Leader[0];
            resized = resized with { Strokes = [new[] { tip, BoxAttachPoint(box, tip) }] };
        }

        return resized;
    }

    // --- Moving a callout's arrow tip --------------------------------------------------

    private System.Guid? _leaderTipId;
    private (double Dx, double Dy) _leaderTipDeltaPage;

    /// <summary>If <paramref name="pt"/> lands on the selected callout's arrow-tip handle, its id.</summary>
    public System.Guid? TryHitLeaderTip(int pageIndex, PdfPoint pt)
    {
        if (!AnnotationsVisible || SelectedAnnotationId is not System.Guid sel)
        {
            return null;
        }

        PdfAnnotation? a = _document.GetAnnotations(pageIndex).FirstOrDefault(x => x.Id == sel);
        if (a is not { Kind: PdfAnnotationKind.Callout } || a.Leader.Count < 1)
        {
            return null;
        }

        double tol = 12 / Math.Max(0.05, SlotScale(Pages[pageIndex]));
        PdfPoint tip = a.Leader[0];
        return Math.Abs(pt.X - tip.X) <= tol && Math.Abs(pt.Y - tip.Y) <= tol ? a.Id : null;
    }

    public void BeginLeaderTipMove(System.Guid id)
    {
        _leaderTipId = id;
        _leaderTipDeltaPage = (0, 0);
        SelectedAnnotationId = id;
    }

    public void PreviewLeaderTipMove(double dxPage, double dyPage)
    {
        if (_leaderTipId is null)
        {
            return;
        }

        _leaderTipDeltaPage = (dxPage, dyPage);
        BuildAnnotationOverlays();
    }

    public void EndLeaderTipMove(double dxPage, double dyPage)
    {
        System.Guid? id = _leaderTipId;
        _leaderTipId = null;
        _leaderTipDeltaPage = (0, 0);
        if (id is null)
        {
            return;
        }

        (int page, PdfAnnotation? found) = FindAnnotation(id.Value);
        if (found is not { } a || (Math.Abs(dxPage) < 1 && Math.Abs(dyPage) < 1))
        {
            BuildAnnotationOverlays();
            return;
        }

        _document.UpdateAnnotation(page, MoveLeaderTip(a, dxPage, dyPage) with { Modified = System.DateTimeOffset.Now });
    }

    public void CancelLeaderTipMove()
    {
        _leaderTipId = null;
        _leaderTipDeltaPage = (0, 0);
        BuildAnnotationOverlays();
    }

    /// <summary>Move a callout's arrow tip by (dx, dy) page points; the box stays and the leader re-attaches.</summary>
    private static PdfAnnotation MoveLeaderTip(PdfAnnotation a, double dx, double dy)
    {
        if (a.Kind != PdfAnnotationKind.Callout || a.Leader.Count < 1)
        {
            return a;
        }

        var tip = new PdfPoint(a.Leader[0].X + dx, a.Leader[0].Y + dy);
        return a with { Strokes = [new[] { tip, BoxAttachPoint(a.Box, tip) }] };
    }

    // --- Dragging a line / arrow end point --------------------------------------------

    private System.Guid? _lineEndpointId;
    private int _lineEndpointIndex;
    private (double Dx, double Dy) _lineEndpointDeltaPage;

    /// <summary>If <paramref name="pt"/> lands on an end point of the selected line / arrow, its id + which end (0/1).</summary>
    public (System.Guid Id, int End)? TryHitLineEndpoint(int pageIndex, PdfPoint pt)
    {
        if (!AnnotationsVisible || SelectedAnnotationId is not System.Guid sel)
        {
            return null;
        }

        PdfAnnotation? a = _document.GetAnnotations(pageIndex).FirstOrDefault(x => x.Id == sel);
        if (a is null)
        {
            return null;
        }

        // Line / arrow: its two ends. Measurement: any vertex (the value follows the drag).
        IReadOnlyList<PdfPoint> points = a.IsMeasurement ? a.Vertices
            : a.Kind is PdfAnnotationKind.Line or PdfAnnotationKind.Arrow ? a.Leader
            : [];
        if (points.Count < 2)
        {
            return null;
        }

        double tol = 12 / Math.Max(0.05, SlotScale(Pages[pageIndex]));
        for (int i = 0; i < points.Count; i++)
        {
            if (Math.Abs(pt.X - points[i].X) <= tol && Math.Abs(pt.Y - points[i].Y) <= tol)
            {
                return (a.Id, i);
            }
        }

        return null;
    }

    /// <summary>Page + start position of a measurement vertex being dragged (null for a line /
    /// arrow end, which doesn't snap) — looked up once at the start, not on every mouse move.</summary>
    private (int Page, PdfPoint Origin)? _vertexSnapOrigin;

    public void BeginLineEndpointMove(System.Guid id, int end)
    {
        _lineEndpointId = id;
        _lineEndpointIndex = end;
        _lineEndpointDeltaPage = (0, 0);
        SelectedAnnotationId = id;

        (int page, PdfAnnotation? found) = FindAnnotation(id);
        _vertexSnapOrigin = found is { IsMeasurement: true } a && end >= 0 && end < a.Vertices.Count
            ? (page, a.Vertices[end])
            : null;
    }

    /// <summary>A measurement vertex dragged by (dx, dy) snaps to the drawing like a measuring click
    /// (corner > crossing > midpoint > line; Ctrl suspends): returns the adjusted drag. Lines and
    /// arrows (markup, not measurements) move freely.</summary>
    private (double Dx, double Dy) SnapVertexDrag(double dxPage, double dyPage, bool suspendSnap)
    {
        if (_vertexSnapOrigin is not { } v)
        {
            return (dxPage, dyPage);
        }

        var target = new PdfPoint(v.Origin.X + dxPage, v.Origin.Y + dyPage);
        PdfPoint snapped = Snap(v.Page, target, suspendSnap);
        return (snapped.X - v.Origin.X, snapped.Y - v.Origin.Y);
    }

    public void PreviewLineEndpointMove(double dxPage, double dyPage, bool suspendSnap = false)
    {
        if (_lineEndpointId is null)
        {
            return;
        }

        _lineEndpointDeltaPage = SnapVertexDrag(dxPage, dyPage, suspendSnap);
        BuildAnnotationOverlays();
    }

    public void EndLineEndpointMove(double dxPage, double dyPage, bool suspendSnap = false)
    {
        System.Guid? id = _lineEndpointId;
        int end = _lineEndpointIndex;
        // "Did the pointer actually move?" is judged on the raw drag; a snap may then move the
        // vertex by less than a point (onto a corner it was already next to), which still counts.
        bool moved = Math.Abs(dxPage) >= 1 || Math.Abs(dyPage) >= 1;
        (double dx, double dy) = SnapVertexDrag(dxPage, dyPage, suspendSnap);
        _lineEndpointId = null;
        _lineEndpointDeltaPage = (0, 0);
        _vertexSnapOrigin = null;
        ClearSnapMarker();
        if (id is null)
        {
            return;
        }

        (int page, PdfAnnotation? found) = FindAnnotation(id.Value);
        if (found is not { } a || !moved)
        {
            BuildAnnotationOverlays();
            return;
        }

        _document.UpdateAnnotation(page, MoveLineEndpoint(a, end, dx, dy) with { Modified = System.DateTimeOffset.Now });
    }

    public void CancelLineEndpointMove()
    {
        _lineEndpointId = null;
        _lineEndpointDeltaPage = (0, 0);
        _vertexSnapOrigin = null;
        ClearSnapMarker();
        BuildAnnotationOverlays();
    }

    internal static PdfAnnotation MoveLineEndpoint(PdfAnnotation a, int end, double dx, double dy)
    {
        IReadOnlyList<PdfPoint> source = a.IsMeasurement ? a.Vertices : a.Leader;
        if (source.Count < 2 || end < 0 || end >= source.Count)
        {
            return a;
        }

        PdfPoint[] pts = source.ToArray();
        pts[end] = new PdfPoint(pts[end].X + dx, pts[end].Y + dy);
        return a with { Strokes = [pts] };
    }

    // --- Measuring ---------------------------------------------------------------------------
    // Click-by-click (not drag): distance / calibrate finish on the second click; perimeter / area
    // on a double-click or Enter. Backspace drops the last vertex, Esc abandons the measurement,
    // Shift snaps the segment to 45°. The tool stays armed for the next measurement.

    private int _measurePage = -1;
    private readonly List<PdfPoint> _measurePoints = [];
    private PdfPoint? _measureHover;

    /// <summary>The colour a measurement gets when the swatch is still the highlighter's default
    /// yellow, which is unreadable as a thin line on white paper.</summary>
    internal const uint DefaultMeasureColorArgb = 0xFFC62828;

    /// <summary>The drawing scale for a page (set by the tab, which owns per-page scales).</summary>
    public Func<int, PdfMeasureScale>? ScaleProvider { get; set; }

    public PdfMeasureScale ScaleForPage(int pageIndex) =>
        ScaleProvider?.Invoke(pageIndex) ?? PdfMeasureScale.Default;

    /// <summary>"Scale 1:50 · m" for the current page — the status strip's scale button.</summary>
    public string ScaleText
    {
        get
        {
            PdfMeasureScale s = ScaleForPage(Math.Max(0, CurrentPage - 1));
            return $"Scale {s.Label} · {s.Unit}";
        }
    }

    /// <summary>The tab changed a scale: refresh the strip (existing measurements keep their own).</summary>
    public void RefreshScale() => OnPropertyChanged(nameof(ScaleText));

    /// <summary>The status strip's scale button was clicked.</summary>
    public event Action? SetScaleRequested;

    [RelayCommand]
    private void RequestSetScale() => SetScaleRequested?.Invoke();

    /// <summary>A calibration line was drawn: (page index, its length in PDF points).</summary>
    public event Action<int, double>? CalibrationMeasured;

    public bool IsMeasureTool => ShapeTool is ShapeTool.MeasureDistance or ShapeTool.MeasurePerimeter
        or ShapeTool.MeasureArea or ShapeTool.Calibrate;

    /// <summary>At least one vertex placed (Esc / Backspace / Enter act on it).</summary>
    public bool HasMeasureInProgress => _measurePoints.Count > 0;

    /// <summary>Distance / calibrate take exactly two clicks; the others finish on demand.</summary>
    public bool MeasureFinishesOnSecondClick => ShapeTool is ShapeTool.MeasureDistance or ShapeTool.Calibrate;

    partial void OnShapeToolChanged(ShapeTool value)
    {
        ClearMeasure();
        ClearSnapMarker();
        OnPropertyChanged(nameof(IsMeasureTool));
    }

    private PdfAnnotationKind MeasureKind => ShapeTool switch
    {
        ShapeTool.MeasurePerimeter => PdfAnnotationKind.MeasurePerimeter,
        ShapeTool.MeasureArea => PdfAnnotationKind.MeasureArea,
        _ => PdfAnnotationKind.MeasureDistance,
    };

    // --- Snapping to the drawing ----------------------------------------------------------
    // A page's linework is extracted once (PdfSnapGeometry, background thread, like link data)
    // the first time the pointer measures over it, then every hover / click snaps to the nearest
    // corner, crossing, midpoint or line within SnapTolerancePx on screen. Ctrl suspends it;
    // Shift's 45° constraint takes precedence over it.

    /// <summary>How close (screen pixels) the pointer must be for a snap.</summary>
    internal const double SnapTolerancePx = 9;

    private readonly Dictionary<int, PdfSnapGeometry> _snapCache = [];
    private readonly HashSet<int> _snapLoading = [];
    private int _snapMarkerPage = -1;

    /// <summary>Snap measuring clicks to the drawing's lines (mirrored from the tab; on by default).</summary>
    [ObservableProperty]
    private bool _snapEnabled = true;

    partial void OnSnapEnabledChanged(bool value)
    {
        if (!value)
        {
            ClearSnapMarker();
        }
    }

    /// <summary>Use known geometry for a page (tests; also how a background load lands).</summary>
    internal void SetSnapGeometry(int pageIndex, PdfSnapGeometry geometry) => _snapCache[pageIndex] = geometry;

    /// <summary><paramref name="point"/> snapped to the page's drawing if snapping is on and something
    /// drawn is close enough; the marker is updated either way. Kicks off the page's geometry load
    /// on first use (that hover just doesn't snap yet).</summary>
    private PdfPoint Snap(int pageIndex, PdfPoint point, bool suspend)
    {
        if (!SnapEnabled || suspend || pageIndex < 0 || pageIndex >= Pages.Count)
        {
            ClearSnapMarker();
            return point;
        }

        if (!_snapCache.TryGetValue(pageIndex, out PdfSnapGeometry? geometry))
        {
            LoadSnapGeometryAsync(pageIndex);
            ClearSnapMarker();
            return point;
        }

        PageSlotViewModel slot = Pages[pageIndex];
        double scale = SlotScale(slot);
        PdfSnap? snap = geometry.Snap(point, SnapTolerancePx / Math.Max(0.05, scale));
        if (snap is not { } s)
        {
            ClearSnapMarker();
            return point;
        }

        if (_snapMarkerPage != pageIndex)
        {
            ClearSnapMarker();
        }

        (double x, double y) = PdfCoordinates.PageToDevicePoint(s.Point,
            _document.GetUnrotatedPageSize(pageIndex), _document.GetPageRotation(pageIndex), scale,
            _document.GetCropOrigin(pageIndex));
        slot.SnapMarker = new Point(x, y);
        slot.SnapKind = s.Kind.ToString();
        _snapMarkerPage = pageIndex;
        return s.Point;
    }

    private void ClearSnapMarker()
    {
        if (_snapMarkerPage >= 0 && _snapMarkerPage < Pages.Count)
        {
            Pages[_snapMarkerPage].SnapMarker = null;
            Pages[_snapMarkerPage].SnapKind = string.Empty;
        }

        _snapMarkerPage = -1;
    }

    private async void LoadSnapGeometryAsync(int pageIndex)
    {
        if (!_snapLoading.Add(pageIndex))
        {
            return;
        }

        int generation = _pageDataGeneration;
        PdfSnapGeometry geometry;
        try
        {
            geometry = await Task.Run(() => PdfSnapGeometry.Extract(_document, pageIndex)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is PdfException or ObjectDisposedException or OperationCanceledException)
        {
            geometry = PdfSnapGeometry.Empty; // nothing to snap to on this page — don't retry forever
        }

        _snapLoading.Remove(pageIndex);
        if (!_disposed && generation == _pageDataGeneration)
        {
            _snapCache[pageIndex] = geometry;
        }
    }

    /// <summary>The pointer left the pages (or the tool was put away): drop the snap marker.</summary>
    public void MeasurePointerLeft() => ClearSnapMarker();

    public void MeasureClick(int pageIndex, PdfPoint point, bool constrain, bool suspendSnap = false)
    {
        if (!IsMeasureTool || pageIndex < 0 || pageIndex >= Pages.Count)
        {
            return;
        }

        if (!(constrain && _measurePoints.Count > 0 && pageIndex == _measurePage))
        {
            point = Snap(pageIndex, point, suspendSnap);
        }

        if (_measurePoints.Count > 0 && pageIndex != _measurePage)
        {
            ClearMeasure(); // a measurement lives on one page
        }

        _measurePage = pageIndex;
        if (constrain && _measurePoints.Count > 0)
        {
            point = PdfMeasure.Constrain45(_measurePoints[^1], point);
        }

        // A second click on the same spot (the first half of a double-click already placed it)
        // adds nothing.
        if (_measurePoints.Count == 0 || PdfMeasure.Distance(_measurePoints[^1], point) >= 0.5)
        {
            _measurePoints.Add(point);
        }

        _measureHover = null;
        if (MeasureFinishesOnSecondClick && _measurePoints.Count >= 2)
        {
            MeasureFinish();
            return;
        }

        UpdateMeasurePreview();
    }

    /// <summary>The pointer moved with a measuring tool armed: show where it would snap, and
    /// rubber-band the measurement in progress (if any, on that page) to it.</summary>
    public void MeasureHover(int pageIndex, PdfPoint point, bool constrain, bool suspendSnap = false)
    {
        if (!IsMeasureTool)
        {
            return;
        }

        bool inProgressHere = HasMeasureInProgress && pageIndex == _measurePage;
        if (inProgressHere && constrain)
        {
            ClearSnapMarker();
            point = PdfMeasure.Constrain45(_measurePoints[^1], point);
        }
        else
        {
            point = Snap(pageIndex, point, suspendSnap);
        }

        if (inProgressHere)
        {
            _measureHover = point;
            UpdateMeasurePreview();
        }
    }

    /// <summary>Finish (double-click / Enter): add the measurement, or report the calibration line.
    /// Too few points just abandons it.</summary>
    public void MeasureFinish()
    {
        PdfAnnotationKind kind = MeasureKind;
        int page = _measurePage;
        PdfPoint[] points = [.. _measurePoints];
        bool calibrating = ShapeTool == ShapeTool.Calibrate;
        ClearMeasure();

        if (page < 0)
        {
            return;
        }

        if (calibrating)
        {
            ShapeTool = ShapeTool.None; // one-shot: the dialog takes over
            if (points.Length >= 2)
            {
                CalibrationMeasured?.Invoke(page, PdfMeasure.Distance(points[0], points[1]));
            }

            return;
        }

        if (points.Length < PdfMeasure.MinimumPoints(kind))
        {
            return;
        }

        uint colour = InkColorKey == AnnotationColors.Default ? DefaultMeasureColorArgb : CurrentAnnotationColorArgb;
        _document.AddAnnotation(page, PdfAnnotation.NewMeasurement(kind, points, colour, ScaleForPage(page), Author));
    }

    /// <summary>Backspace: drop the last placed vertex.</summary>
    public void MeasureUndoVertex()
    {
        if (_measurePoints.Count == 0)
        {
            return;
        }

        _measurePoints.RemoveAt(_measurePoints.Count - 1);
        if (_measurePoints.Count == 0)
        {
            ClearMeasure();
        }
        else
        {
            UpdateMeasurePreview();
        }
    }

    /// <summary>Esc: abandon the measurement in progress (the tool stays armed).</summary>
    public void MeasureCancel() => ClearMeasure();

    private void ClearMeasure()
    {
        if (_measurePage >= 0 && _measurePage < Pages.Count)
        {
            PageSlotViewModel slot = Pages[_measurePage];
            slot.MeasurePreview = null;
            slot.MeasurePreviewLabel = string.Empty;
        }

        _measurePoints.Clear();
        _measureHover = null;
        _measurePage = -1;
    }

    private void UpdateMeasurePreview()
    {
        if (_measurePage < 0 || _measurePage >= Pages.Count)
        {
            return;
        }

        PageSlotViewModel slot = Pages[_measurePage];
        double scale = SlotScale(slot);
        PdfSize unrotated = _document.GetUnrotatedPageSize(_measurePage);
        PdfRotation rotation = _document.GetPageRotation(_measurePage);
        PdfPoint crop = _document.GetCropOrigin(_measurePage);

        var points = new List<PdfPoint>(_measurePoints);
        if (_measureHover is { } hover)
        {
            points.Add(hover);
        }

        var device = new PointCollection(points.Count);
        foreach (PdfPoint p in points)
        {
            (double x, double y) = PdfCoordinates.PageToDevicePoint(p, unrotated, rotation, scale, crop);
            device.Add(new Point(x, y));
        }

        bool area = ShapeTool == ShapeTool.MeasureArea;
        PdfAnnotationKind kind = area && points.Count >= 3 ? PdfAnnotationKind.MeasureArea : PdfAnnotationKind.MeasureDistance;
        PdfMeasureScale pageScale = ScaleForPage(_measurePage);
        string label = points.Count >= 2
            ? PdfMeasure.Format(kind, PdfMeasure.Value(kind, points, pageScale), pageScale)
            : string.Empty;
        if (area && points.Count >= 3)
        {
            // Show the running perimeter too — handy when you need both.
            PdfMeasureScale s = pageScale;
            label += "  ·  " + PdfMeasure.Format(PdfAnnotationKind.MeasureDistance,
                PdfMeasure.ClosedLength(points) * s.UnitsPerPoint, s);
        }

        slot.MeasurePreview = device;
        slot.MeasurePreviewClosed = area && points.Count >= 3;
        slot.MeasurePreviewLabel = label;
        Point last = device.Count > 0 ? device[^1] : default;
        slot.MeasurePreviewLabelAt = new Point(last.X + 14, last.Y + 10);
    }

    public void CancelShape()
    {
        _shapePage = -1;
        ClearShapePreview();
    }

    private void UpdateShapePreview()
    {
        if (_shapePage < 0)
        {
            return;
        }

        PageSlotViewModel slot = Pages[_shapePage];
        double scale = SlotScale(slot);
        PdfSize unrotated = _document.GetUnrotatedPageSize(_shapePage);
        PdfRotation rotation = _document.GetPageRotation(_shapePage);
        PdfPoint crop = _document.GetCropOrigin(_shapePage);

        Point ToDip(PdfPoint p)
        {
            (double x, double y) = PdfCoordinates.PageToDevicePoint(p, unrotated, rotation, scale, crop);
            return new Point(x, y);
        }

        if (ShapeTool is ShapeTool.Line or ShapeTool.Arrow)
        {
            Point from = ToDip(_shapeAnchor), to = ToDip(_shapeHead);
            slot.ShapePreview = new Rect(from, new Size(0, 0)); // keeps the preview canvas visible
            slot.ShapePreviewLeader = [from, to];
            slot.ShapePreviewArrow = ShapeTool == ShapeTool.Arrow ? LeaderArrowHead(to, from) : null;
            return;
        }

        PdfRect pageRect = ShapeTool == ShapeTool.Callout
            ? DefaultBoxAt(_shapeHead, 190, 60)
            : new PdfRect(
                Math.Min(_shapeAnchor.X, _shapeHead.X), Math.Max(_shapeAnchor.Y, _shapeHead.Y),
                Math.Max(_shapeAnchor.X, _shapeHead.X), Math.Min(_shapeAnchor.Y, _shapeHead.Y));
        DeviceRect d = PdfCoordinates.PageToDevice(pageRect, unrotated, rotation, scale, crop);
        slot.ShapePreview = new Rect(d.X, d.Y, d.Width, d.Height);

        if (ShapeTool == ShapeTool.Callout)
        {
            Point tip = ToDip(_shapeAnchor);
            Point attach = ToDip(BoxAttachPoint(pageRect, _shapeAnchor));
            slot.ShapePreviewLeader = [tip, attach];
            slot.ShapePreviewArrow = LeaderArrowHead(tip, attach);
        }
        else
        {
            slot.ShapePreviewLeader = null;
            slot.ShapePreviewArrow = null;
        }
    }

    private void ClearShapePreview()
    {
        foreach (PageSlotViewModel slot in Pages)
        {
            if (slot.ShapePreview is not null)
            {
                slot.ShapePreview = null;
            }

            if (slot.ShapePreviewLeader is not null)
            {
                slot.ShapePreviewLeader = null;
                slot.ShapePreviewArrow = null;
            }
        }
    }

    /// <summary>An open arrowhead (base, tip, base) at <paramref name="tip"/>, aimed away from
    /// <paramref name="towards"/>, in DIP space.</summary>
    private static PointCollection LeaderArrowHead(Point tip, Point towards)
    {
        var dir = towards - tip;
        double len = dir.Length;
        if (len < 0.01)
        {
            return [];
        }

        dir /= len;
        var perp = new Vector(-dir.Y, dir.X);
        const double ah = 12, aw = 4.5;
        Point basePt = tip + (dir * ah);
        return [basePt + (perp * aw), tip, basePt - (perp * aw)];
    }

    private void UpdateSelectionRects()
    {
        if (_selectionPage < 0)
        {
            return;
        }

        int lo = Math.Min(_selectionAnchor, _selectionHead);
        int hi = Math.Max(_selectionAnchor, _selectionHead);
        PageSlotViewModel slot = Pages[_selectionPage];
        double scale = SlotScale(slot);
        PdfSize unrotated = _document.GetUnrotatedPageSize(_selectionPage);
        PdfRotation rotation = _document.GetPageRotation(_selectionPage);
        PdfPoint crop = _document.GetCropOrigin(_selectionPage);

        var rects = new List<Rect>();
        foreach (PdfRect quad in BuildLineQuads(_selectionPage, lo, hi))
        {
            DeviceRect d = PdfCoordinates.PageToDevice(quad, unrotated, rotation, scale, crop);
            rects.Add(new Rect(d.X, d.Y, d.Width, d.Height));
        }

        slot.SelectionRects = rects;
    }

    /// <summary>Keep char boxes for at most this many pages — one page's worth is ~200 KB on a
    /// dense standard, and hover hit-testing would otherwise cache every page the pointer crosses.</summary>
    private const int MaxCharBoxPages = 8;

    private readonly LinkedList<int> _charBoxOrder = new();

    private IReadOnlyList<PdfCharBox> CharBoxes(int pageIndex)
    {
        if (_charBoxCache.TryGetValue(pageIndex, out IReadOnlyList<PdfCharBox>? boxes))
        {
            _charBoxOrder.Remove(pageIndex);
            _charBoxOrder.AddLast(pageIndex);
            return boxes;
        }

        boxes = PdfTextExtractor.GetCharBoxes(_document, pageIndex);
        CacheCharBoxes(pageIndex, boxes);
        return boxes;
    }

    private void CacheCharBoxes(int pageIndex, IReadOnlyList<PdfCharBox> boxes)
    {
        _charBoxCache[pageIndex] = boxes;
        _charBoxOrder.Remove(pageIndex);
        _charBoxOrder.AddLast(pageIndex);
        while (_charBoxOrder.Count > MaxCharBoxPages && _charBoxOrder.First is { } oldest)
        {
            _charBoxCache.Remove(oldest.Value);
            _charBoxOrder.RemoveFirst();
        }
    }

    /// <summary>Read a page's char boxes on a worker thread and cache them. Used by the hover
    /// hit-test, which runs on every mouse move: a cold synchronous read there would wait on the
    /// global PDFium lock behind whatever page the render worker is rasterising.</summary>
    private async Task PrefetchCharBoxesAsync(int pageIndex)
    {
        if (!_charBoxLoadsInFlight.Add(pageIndex))
        {
            return;
        }

        int generation = _pageDataGeneration;
        PdfDocument document = _document;
        IReadOnlyList<PdfCharBox>? boxes = null;
        try
        {
            boxes = await Task.Run(() => ReadOrEmpty(() => PdfTextExtractor.GetCharBoxes(document, pageIndex)));
        }
        catch (Exception ex) when (ex is ObjectDisposedException or ArgumentOutOfRangeException)
        {
            // The tab closed, or pages were removed, mid-read.
        }
        finally
        {
            if (generation == _pageDataGeneration)
            {
                _charBoxLoadsInFlight.Remove(pageIndex);
            }
        }

        if (boxes is not null && !_disposed && generation == _pageDataGeneration
            && !_charBoxCache.ContainsKey(pageIndex))
        {
            CacheCharBoxes(pageIndex, boxes);
        }
    }

    /// <summary>True when <paramref name="pt"/> (unrotated page space) sits on or just beside a
    /// glyph — used to show the text I-beam cursor on hover.</summary>
    public bool IsOverText(int pageIndex, PdfPoint pt)
    {
        if (pageIndex < 0 || pageIndex >= _document.PageCount)
        {
            return false;
        }

        if (!_charBoxCache.ContainsKey(pageIndex))
        {
            // Not read yet: fetch it in the background and report "not text" for now — the cursor
            // catches up on the next mouse move, rather than the UI thread blocking on PDFium.
            _ = PrefetchCharBoxesAsync(pageIndex);
            return false;
        }

        IReadOnlyList<PdfCharBox> boxes = CharBoxes(pageIndex); // cached — just bumps the LRU

        const double pad = 1.5; // points of slack so the gaps between glyphs still count
        foreach (PdfCharBox c in boxes)
        {
            PdfRect b = c.Box;
            if (b.Width <= 0 && b.Height <= 0)
            {
                continue; // a space / control char has no box
            }

            double l = Math.Min(b.Left, b.Right) - pad, r = Math.Max(b.Left, b.Right) + pad;
            double bot = Math.Min(b.Top, b.Bottom) - pad, top = Math.Max(b.Top, b.Bottom) + pad;
            if (pt.X >= l && pt.X <= r && pt.Y >= bot && pt.Y <= top)
            {
                return true;
            }
        }

        return false;
    }

    private int NearestCharIndex(int pageIndex, PdfPoint pt)
    {
        IReadOnlyList<PdfCharBox> boxes = CharBoxes(pageIndex);
        int best = -1;
        double bestDist = double.MaxValue;
        for (int i = 0; i < boxes.Count; i++)
        {
            PdfRect b = boxes[i].Box;
            double cx = (b.Left + b.Right) / 2;
            double cy = (b.Top + b.Bottom) / 2;
            if (pt.X >= b.Left && pt.X <= b.Right && pt.Y >= b.Bottom && pt.Y <= b.Top)
            {
                return i;
            }

            double dist = ((pt.X - cx) * (pt.X - cx)) + ((pt.Y - cy) * (pt.Y - cy));
            if (dist < bestDist)
            {
                bestDist = dist;
                best = i;
            }
        }

        return best;
    }

    /// <summary>Merge the char boxes over [start, end] into one rectangle per text line, via the
    /// same heuristic <see cref="PdfSearch"/> uses for search-hit highlights.</summary>
    private IReadOnlyList<PdfRect> BuildLineQuads(int pageIndex, int start, int end)
    {
        IReadOnlyList<PdfCharBox> boxes = CharBoxes(pageIndex);
        if (boxes.Count == 0)
        {
            return [];
        }

        start = Math.Clamp(start, 0, boxes.Count - 1);
        end = Math.Clamp(end, 0, boxes.Count - 1);

        return PdfTextExtractor.MergeIntoLineRects(
            Enumerable.Range(start, end - start + 1).Select(i => boxes[i].Box));
    }

    // --- Annotation commands ----------------------------------------------------------------

    [RelayCommand]
    private void CreateHighlight(string colorKey)
    {
        if (!HasPendingSelection)
        {
            return;
        }

        uint argb = colorKey == AnnotationColors.Custom
            ? (PickCustomColor(AnnotationColors.CustomColorArgb) ?? AnnotationColors.CustomColorArgb)
            : AnnotationColors.ToArgb(colorKey);
        _document.AddAnnotation(PendingSelectionPage,
            PdfAnnotation.NewHighlight(_pendingQuads, argb, null, Author));
        ClearTextSelection();
    }

    /// <summary>Copy the selected passage's plain text to the clipboard (Ctrl+C, or the popup's
    /// "Copy" button) — with its original line breaks kept, unlike the flattened quote a citation
    /// wants. Doesn't clear the selection — same expectation as copying anywhere else.</summary>
    [RelayCommand]
    private void CopySelection()
    {
        if (!HasPendingSelection || string.IsNullOrEmpty(_pendingRawText))
        {
            return;
        }

        Citations.CopyToClipboard(_pendingRawText);
    }

    /// <summary>Copy a citation for the selected passage to the clipboard.</summary>
    [RelayCommand]
    private void CiteSelection()
    {
        if (!HasPendingSelection)
        {
            return;
        }

        string citation = Citations.Format(
            CitationSource(), CurrentClauseNumber(PendingSelectionPage),
            _document.GetPageLabel(PendingSelectionPage) ?? (PendingSelectionPage + 1).ToString(),
            _pendingText);
        ClearTextSelection();
        Citations.CopyToClipboard(citation);
    }

    private string CitationSource() =>
        _document.FilePath is { Length: > 0 } path
            ? System.IO.Path.GetFileNameWithoutExtension(path)
            : "this document";

    /// <summary>The deepest detected clause that starts on or before <paramref name="page"/>, if any.</summary>
    private string? CurrentClauseNumber(int page)
    {
        string? best = null;
        int bestPage = -1;
        foreach ((string number, int clausePage) in _clausePageMap)
        {
            if (clausePage <= page &&
                (clausePage > bestPage || (clausePage == bestPage && number.Length > (best?.Length ?? 0))))
            {
                best = number;
                bestPage = clausePage;
            }
        }

        return best;
    }

    [RelayCommand]
    private void CommentOnSelection()
    {
        if (!HasPendingSelection)
        {
            return;
        }

        int page = PendingSelectionPage;
        IReadOnlyList<PdfRect> quads = _pendingQuads;
        ClearTextSelection();

        OpenEditor(PdfAnnotationKind.Highlight, string.Empty, AnnotationColors.Default, canDelete: false,
            Author, System.DateTimeOffset.Now, null, result =>
        {
            if (result.Outcome == AnnotationEditorOutcome.Save)
            {
                _document.AddAnnotation(page, PdfAnnotation.NewHighlight(
                    quads, AnnotationColors.ToArgb(result.ColorKey),
                    string.IsNullOrWhiteSpace(result.Contents) ? null : result.Contents, Author)
                    with { Replies = result.Replies });
            }
        });
    }

    /// <summary>Drop a standalone note where the Comment tool was clicked.</summary>
    public void AddCommentAt(int pageIndex, PdfPoint pagePoint)
    {
        var iconRect = new PdfRect(pagePoint.X, pagePoint.Y + 18, pagePoint.X + 18, pagePoint.Y);
        CommentToolActive = false;

        OpenEditor(PdfAnnotationKind.Comment, string.Empty, null, canDelete: false,
            Author, System.DateTimeOffset.Now, null, result =>
        {
            if (result.Outcome == AnnotationEditorOutcome.Save)
            {
                _document.AddAnnotation(pageIndex, PdfAnnotation.NewComment(
                    iconRect, string.IsNullOrWhiteSpace(result.Contents) ? null : result.Contents, Author)
                    with { Replies = result.Replies });
            }
        });
    }

    [RelayCommand]
    private void EditAnnotation(System.Guid id)
    {
        (int page, PdfAnnotation? found) = FindAnnotation(id);
        if (found is not { } annotation)
        {
            return;
        }

        // Shapes / lines have no note — they're edited via the floating format toolbar.
        if (annotation.Kind is not (PdfAnnotationKind.Highlight or PdfAnnotationKind.Comment
            or PdfAnnotationKind.TextBox or PdfAnnotationKind.Callout))
        {
            return;
        }

        bool colored = annotation.Kind is PdfAnnotationKind.Highlight;
        string? colorKey = colored ? AnnotationColors.FromArgb(annotation.ColorArgb) : null;

        OpenEditor(annotation.Kind, annotation.Contents, colorKey, canDelete: true,
            annotation.Author, annotation.Created, annotation.Modified, result =>
        {
            switch (result.Outcome)
            {
                case AnnotationEditorOutcome.Save:
                    string? text = string.IsNullOrWhiteSpace(result.Contents) ? null : result.Contents;
                    bool isTextShape = annotation.Kind is PdfAnnotationKind.TextBox or PdfAnnotationKind.Callout;
                    PdfAnnotation updated = annotation with
                    {
                        Contents = text,
                        ColorArgb = colored ? AnnotationColors.ToArgb(result.ColorKey) : annotation.ColorArgb,
                        FontSize = isTextShape ? result.FontSize : annotation.FontSize,
                        Replies = result.Replies,
                        Modified = System.DateTimeOffset.Now,
                    };

                    if (isTextShape)
                    {
                        PdfRect box = annotation.AutoSize
                            ? FitTextBox(annotation.Box, text, result.FontSize)
                            : GrowToFitText(annotation.Box, text, result.FontSize);
                        updated = updated with { Quads = [box] };
                        if (annotation.Kind == PdfAnnotationKind.Callout && annotation.Leader.Count >= 1)
                        {
                            PdfPoint tip = annotation.Leader[0];
                            updated = updated with { Strokes = [new[] { tip, BoxAttachPoint(box, tip) }] };
                        }
                    }

                    _document.UpdateAnnotation(page, updated);
                    break;
                case AnnotationEditorOutcome.Delete:
                    _document.RemoveAnnotation(page, id);
                    break;
            }
        }, annotation.Replies, annotation.FontSize);
    }

    [RelayCommand]
    private void DeleteAnnotation(System.Guid id)
    {
        (int page, PdfAnnotation? found) = FindAnnotation(id);
        if (found is not null)
        {
            if (SelectedAnnotationId == id)
            {
                SelectedAnnotationId = null;
            }

            _document.RemoveAnnotation(page, id);
        }
    }

    private (int Page, PdfAnnotation? Annotation) FindAnnotation(System.Guid id)
    {
        for (int page = 0; page < _document.PageCount; page++)
        {
            foreach (PdfAnnotation annotation in _document.GetAnnotations(page))
            {
                if (annotation.Id == id)
                {
                    return (page, annotation);
                }
            }
        }

        return (-1, null);
    }

    private static void OpenEditor(
        PdfAnnotationKind kind, string? contents, string? colorKey, bool canDelete,
        string? author, System.DateTimeOffset? created, System.DateTimeOffset? modified,
        Action<AnnotationEditorResult> onClosed, IReadOnlyList<PdfReply>? replies = null, double fontSize = 0)
    {
        // Defer past the current input event: a modal ShowDialog raised directly from a
        // mouse-down / popup-click handler opens without activating.
        Application.Current?.Dispatcher.BeginInvoke(
            () =>
            {
                var viewModel = new AnnotationEditorViewModel(
                    kind, contents, colorKey, canDelete, author, created, modified, replies, Author, fontSize);
                var window = new AnnotationEditorWindow(viewModel) { Owner = Application.Current?.MainWindow };
                AnnotationEditorResult? result = null;
                viewModel.Closed = r =>
                {
                    result = r;
                    window.Close();
                };

                window.ShowDialog();
                if (result is not null && result.Outcome != AnnotationEditorOutcome.Cancel)
                {
                    onClosed(result);
                }
            },
            DispatcherPriority.Input);
    }

    // --- Rendering ----------------------------------------------------------------------

    private void ApplyLayout()
    {
        if (Mode == ViewMode.Grid)
        {
            ApplyGridLayout();
        }
        else if (Mode == ViewMode.TwoPage)
        {
            ApplyTwoPageLayout();
        }
        else
        {
            double dipScale = PdfCoordinates.PointToDip * Zoom;
            foreach (PageSlotViewModel slot in Pages)
            {
                SetLayoutSize(slot, slot.SizePoints.Width * dipScale, slot.SizePoints.Height * dipScale);
            }
        }

        if (_hits.Count > 0)
        {
            ApplyHighlights();
        }

        BuildAnnotationOverlays();
        BuildLinkOverlays();
    }

    /// <summary>Read mode: size the two pages of the current spread to fill the viewport.</summary>
    private void ApplyTwoPageLayout()
    {
        if (PageCount == 0)
        {
            return;
        }

        int leftIndex = SpreadLeftIndex;
        int rightIndex = Math.Min(PageCount - 1, leftIndex + 1);

        // Fit the widest page of the pair; both pages then share that scale so the spread
        // is centred and the shorter page isn't stretched.
        double pairWidthPoints = _pageSizes[leftIndex].Width + _pageSizes[rightIndex].Width;
        double maxHeightPoints = Math.Max(_pageSizes[leftIndex].Height, _pageSizes[rightIndex].Height);
        if (pairWidthPoints <= 0 || maxHeightPoints <= 0)
        {
            return;
        }

        double availableWidth = (_viewportWidth > 0 ? _viewportWidth : 1200) - FitMargin - PageSpacing;
        double availableHeight = (_viewportHeight > 0 ? _viewportHeight : 900) - FitMargin;
        double scale = Math.Min(availableWidth / pairWidthPoints, availableHeight / maxHeightPoints);
        scale = Math.Clamp(scale, MinZoom * PdfCoordinates.PointToDip, MaxZoom * PdfCoordinates.PointToDip);

        foreach (PageSlotViewModel slot in Pages)
        {
            SetLayoutSize(slot, slot.SizePoints.Width * scale, slot.SizePoints.Height * scale);
        }
    }

    private void ApplyGridLayout()
    {
        int columns = Math.Max(1, GridColumns);
        double available = _viewportWidth > 0 ? _viewportWidth : columns * 220.0;
        double tile = ((available - FitMargin) - (PageSpacing * (columns - 1))) / columns;
        if (tile < 40)
        {
            tile = 40;
        }

        foreach (PageSlotViewModel slot in Pages)
        {
            double aspect = slot.SizePoints.Width > 0
                ? slot.SizePoints.Height / slot.SizePoints.Width
                : 1.294;
            SetLayoutSize(slot, tile, tile * aspect);
        }
    }

    /// <summary>Size a slot's layout box (snapped to the device-pixel grid) and re-check whether its
    /// current bitmap still fits it 1:1.</summary>
    private void SetLayoutSize(PageSlotViewModel slot, double widthDip, double heightDip)
    {
        slot.LayoutWidth = SnapToDevicePixels(widthDip);
        slot.LayoutHeight = SnapToDevicePixels(heightDip);
        UpdatePixelExact(slot);
    }

    /// <summary>A bitmap is pixel-exact when it was rendered at the box's full device-pixel size —
    /// not an older zoom's size still being stretched, and not capped at <see cref="MaxRenderEdge"/>.</summary>
    private void UpdatePixelExact(PageSlotViewModel slot) =>
        slot.IsPixelExact = slot.Image is not null
            && !NeedsDetailRender(slot)
            && slot.RenderedPixelWidth == (int)Math.Round(slot.LayoutWidth * _deviceScale);

    /// <summary>Recompute the auto-fit column count, regroup the rows, and re-lay-out.</summary>
    private void RebuildGrid()
    {
        if (PageCount == 0)
        {
            return;
        }

        PdfSize reference = _pageSizes[Math.Clamp(CurrentPage - 1, 0, PageCount - 1)];
        double targetWidth = reference.Width * PdfCoordinates.PointToDip * Zoom;
        double available = _viewportWidth > 0 ? _viewportWidth - FitMargin : targetWidth;

        int columns = targetWidth > 0
            ? (int)Math.Round(available / (targetWidth + PageSpacing))
            : 1;
        columns = Math.Clamp(columns, 1, Math.Min(MaxGridColumns, Math.Max(1, PageCount)));

        if (columns != GridColumns)
        {
            GridColumns = columns;
        }

        ApplyGridLayout();
        RegroupRows(columns);

        if (_hits.Count > 0)
        {
            ApplyHighlights();
        }

        BuildAnnotationOverlays();
        BuildLinkOverlays();
    }

    private void RegroupRows(int columns)
    {
        Rows.Clear();
        for (int start = 0; start < Pages.Count; start += columns)
        {
            int count = Math.Min(columns, Pages.Count - start);
            var slots = new PageSlotViewModel[count];
            for (int i = 0; i < count; i++)
            {
                slots[i] = Pages[start + i];
            }

            Rows.Add(new PageRowViewModel(start / columns, slots));
        }
    }

    private void RerenderRealized(bool clearQueue)
    {
        if (clearQueue)
        {
            _queue.Clear(this);
        }

        foreach (PageSlotViewModel slot in Pages)
        {
            if (slot.IsRealized)
            {
                RequestRender(slot);
            }
        }
    }

    private void RequestRenderForCurrentPage()
    {
        if (Mode == ViewMode.TwoPage)
        {
            for (int i = SpreadLeftIndex; i <= SpreadLeftIndex + 1 && i < Pages.Count; i++)
            {
                Pages[i].IsRealized = true;
                RequestRender(Pages[i]);
            }

            return;
        }

        if (CurrentPage >= 1 && CurrentPage <= Pages.Count)
        {
            RequestRender(Pages[CurrentPage - 1]);
        }
    }

    private void RequestRender(PageSlotViewModel slot)
    {
        int pixelWidth = ExpectedPixelWidth(slot);
        int pixelHeight = ExpectedPixelHeight(slot);
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            return;
        }

        if (slot.Image is not null && slot.RenderedPixelWidth == pixelWidth)
        {
            return;
        }

        // Already rendered (scrolling back to a page whose bitmap was freed, the other pane showing
        // it at the same zoom, …): show it now rather than queue behind the worker's current render.
        if (_queue.TryGetCached(_document, slot.PageIndex, pixelWidth, pixelHeight, _deviceScale) is { } cached)
        {
            ShowPageImage(slot, pixelWidth, cached);
            return;
        }

        if (slot.Image is null)
        {
            RequestPlaceholder(slot, pixelWidth);
        }

        _queue.Enqueue(new RenderRequest
        {
            Owner = this,
            Document = _document,
            PageIndex = slot.PageIndex,
            PixelWidth = pixelWidth,
            PixelHeight = pixelHeight,
            DeviceScale = _deviceScale,
            OnRendered = OnPageRendered,
        });
    }

    /// <summary>
    /// Give a page that has nothing to show yet a cheap stand-in: its thumbnail-sized render,
    /// stretched. The queue serves thumbnail-sized requests ahead of page renders, so this lands
    /// well before the full-size bitmap and the page shows its layout instead of blank white. It's
    /// rendered at exactly the thumbnail strip's size, so the two share cache entries.
    /// </summary>
    private void RequestPlaceholder(PageSlotViewModel slot, int fullPixelWidth)
    {
        if (slot.PlaceholderImage is not null)
        {
            return;
        }

        (int w, int h) = ThumbnailStripViewModel.ThumbnailPixelSize(slot.SizePoints, _deviceScale);
        if (w <= 0 || h <= 0 || fullPixelWidth <= w * 2)
        {
            return; // the real render is barely bigger (a small grid tile) — no point
        }

        if (_queue.TryGetCached(_document, slot.PageIndex, w, h, _deviceScale) is { } cached)
        {
            slot.PlaceholderImage = cached;
            return;
        }

        _queue.Enqueue(new RenderRequest
        {
            Owner = this,
            Document = _document,
            PageIndex = slot.PageIndex,
            PixelWidth = w,
            PixelHeight = h,
            DeviceScale = _deviceScale,
            OnRendered = OnPlaceholderRendered,
        });
    }

    private void OnPlaceholderRendered(int pageIndex, int pixelWidth, ImageSource image)
    {
        if (pageIndex >= 0 && pageIndex < Pages.Count && Pages[pageIndex] is { Image: null } slot)
        {
            slot.PlaceholderImage = image; // ignored once the real image has beaten it
        }
    }

    private void OnPageRendered(int pageIndex, int pixelWidth, ImageSource image)
    {
        if (pageIndex < 0 || pageIndex >= Pages.Count)
        {
            return;
        }

        PageSlotViewModel slot = Pages[pageIndex];
        if (pixelWidth != ExpectedPixelWidth(slot))
        {
            return; // stale (zoom/DPI changed since this was queued)
        }

        ShowPageImage(slot, pixelWidth, image);
    }

    private void ShowPageImage(PageSlotViewModel slot, int pixelWidth, ImageSource image)
    {
        slot.RenderedPixelWidth = pixelWidth;
        slot.Image = image;
        slot.PlaceholderImage = null;
        UpdatePixelExact(slot);
    }

    // --- Viewport (detail) render --------------------------------------------------------------
    // Past MaxRenderEdge the full-page bitmap is downscaled then blown back up by WPF -> blur.
    // So the view reports which slice of each on-screen page is actually visible, and we render
    // just that slice at native resolution and lay it over the soft base image.

    /// <summary>The view reports the visible slice of a page (page-local DIP). Ignored unless the
    /// page is zoomed past the render cap.</summary>
    public void SetPageDetailRegion(int pageIndex, System.Windows.Rect regionDip)
    {
        if (pageIndex < 0 || pageIndex >= Pages.Count)
        {
            return;
        }

        if (!NeedsDetailRender(Pages[pageIndex]))
        {
            ClearPageDetailRegion(pageIndex);
            return;
        }

        _detailRegions[pageIndex] = regionDip;
        _detailTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
        _detailTimer.Tick -= OnDetailTimerTick;
        _detailTimer.Tick += OnDetailTimerTick;
        _detailTimer.Stop();
        _detailTimer.Start();
    }

    /// <summary>The page is off-screen or no longer zoomed past the cap — drop its detail tile.</summary>
    public void ClearPageDetailRegion(int pageIndex)
    {
        _detailRegions.Remove(pageIndex);
        if (pageIndex >= 0 && pageIndex < Pages.Count)
        {
            Pages[pageIndex].DetailImage = null;
            Pages[pageIndex].DetailRequestKey = default;
        }
    }

    private bool NeedsDetailRender(PageSlotViewModel slot) =>
        Math.Max(slot.LayoutWidth, slot.LayoutHeight) * _deviceScale > MaxRenderEdge + 0.5;

    private void OnDetailTimerTick(object? sender, EventArgs e)
    {
        _detailTimer!.Stop();
        foreach ((int pageIndex, System.Windows.Rect region) in _detailRegions.ToList())
        {
            if (pageIndex >= 0 && pageIndex < Pages.Count)
            {
                RequestDetailRender(Pages[pageIndex], region);
            }
        }
    }

    private void RequestDetailRender(PageSlotViewModel slot, System.Windows.Rect regionDip)
    {
        if (!NeedsDetailRender(slot))
        {
            slot.DetailImage = null;
            return;
        }

        double ds = _deviceScale;
        int fullW = (int)Math.Round(slot.LayoutWidth * ds);
        int fullH = (int)Math.Round(slot.LayoutHeight * ds);

        // The tile is padded (below) precisely so small scrolls stay inside it — so while the tile
        // on screen covers the visible rect plus a little margin, there's nothing to do.
        // Re-rendering on every scroll stop, as this used to (any pixel of movement changed the
        // tile's offset), cost a render of up to MaxRenderEdge² for a view that already looked right.
        if (slot.DetailImage is not null
            && DetailTileCovers(slot.DetailShownKey, fullW, fullH, regionDip, slot.LayoutWidth, slot.LayoutHeight, ds))
        {
            return;
        }

        // Pad the visible rect so a small scroll doesn't immediately expose the soft base layer.
        const double padDip = 120;
        double x0 = Math.Clamp(regionDip.X - padDip, 0, slot.LayoutWidth);
        double y0 = Math.Clamp(regionDip.Y - padDip, 0, slot.LayoutHeight);
        double x1 = Math.Clamp(regionDip.Right + padDip, 0, slot.LayoutWidth);
        double y1 = Math.Clamp(regionDip.Bottom + padDip, 0, slot.LayoutHeight);
        if (x1 - x0 < 1 || y1 - y0 < 1)
        {
            slot.DetailImage = null;
            return;
        }

        int offX = (int)Math.Round(x0 * ds);
        int offY = (int)Math.Round(y0 * ds);
        (int tileW, int tileH) = CapToMaxEdge((x1 - x0) * ds, (y1 - y0) * ds, MaxRenderEdge);
        if (tileW < 1 || tileH < 1)
        {
            return;
        }

        var key = (offX, offY, tileW, tileH, fullW, fullH);
        if (slot.DetailImage is not null && slot.DetailRequestKey == key)
        {
            return;
        }

        slot.DetailRequestKey = key;
        int pageIndex = slot.PageIndex;
        double placeLeft = offX / ds, placeTop = offY / ds, placeW = tileW / ds, placeH = tileH / ds;

        _queue.Enqueue(new RenderRequest
        {
            Owner = this,
            Document = _document,
            PageIndex = pageIndex,
            PixelWidth = tileW,
            PixelHeight = tileH,
            DeviceScale = ds,
            Region = new PageRenderRegion(fullW, fullH, offX, offY),
            OnRendered = (_, _, image) => OnDetailRendered(pageIndex, key, placeLeft, placeTop, placeW, placeH, image),
        });
    }

    /// <summary>Whether a detail tile (<paramref name="tileKey"/> = offsetX, offsetY, tileW, tileH,
    /// fullW, fullH in device px) rendered for the current full page size still covers the visible
    /// <paramref name="regionDip"/> plus a small margin (clamped to the page, since the tile is too).</summary>
    internal static bool DetailTileCovers(
        (int, int, int, int, int, int) tileKey, int fullW, int fullH,
        System.Windows.Rect regionDip, double pageWidthDip, double pageHeightDip, double deviceScale)
    {
        (int kx, int ky, int kw, int kh, int kfw, int kfh) = tileKey;
        if (kw <= 0 || kh <= 0 || kfw != fullW || kfh != fullH)
        {
            return false; // no tile, or one rendered for a different zoom / DPI
        }

        const double marginDip = 32;
        double x0 = Math.Clamp(regionDip.X - marginDip, 0, pageWidthDip) * deviceScale;
        double y0 = Math.Clamp(regionDip.Y - marginDip, 0, pageHeightDip) * deviceScale;
        double x1 = Math.Clamp(regionDip.Right + marginDip, 0, pageWidthDip) * deviceScale;
        double y1 = Math.Clamp(regionDip.Bottom + marginDip, 0, pageHeightDip) * deviceScale;

        const double slop = 0.5; // the tile's edges were rounded to whole pixels
        return x0 >= kx - slop && y0 >= ky - slop && x1 <= kx + kw + slop && y1 <= ky + kh + slop;
    }

    private void OnDetailRendered(
        int pageIndex, (int, int, int, int, int, int) key,
        double left, double top, double width, double height, ImageSource image)
    {
        if (pageIndex < 0 || pageIndex >= Pages.Count)
        {
            return;
        }

        PageSlotViewModel slot = Pages[pageIndex];
        if (slot.DetailRequestKey != key || !NeedsDetailRender(slot))
        {
            return; // superseded by a later scroll/zoom
        }

        slot.DetailLeft = left;
        slot.DetailTop = top;
        slot.DetailWidth = width;
        slot.DetailHeight = height;
        slot.DetailShownKey = key;
        slot.DetailImage = image;
    }

    // A page is never rasterised larger than this on its long edge. Beyond it the buffer
    // (long*short*4 bytes) gets big enough to risk its allocation at extreme zoom (the worker
    // catches that and skips the page). WPF upscales the capped bitmap into the (larger) layout
    // box past this point, so the visible slice is re-rendered crisp via SetPageDetailRegion;
    // the render cache bypasses entries this large so one doesn't evict the whole cache.
    private const int MaxRenderEdge = 4800;

    // Renders are produced at the slot's on-screen size (zoom, grid tiling and DPI already folded
    // in) then capped, so a stale render from a previous layout is easy to detect.
    private int ExpectedPixelWidth(PageSlotViewModel slot) => CappedRenderSize(slot).Width;

    private int ExpectedPixelHeight(PageSlotViewModel slot) => CappedRenderSize(slot).Height;

    private (int Width, int Height) CappedRenderSize(PageSlotViewModel slot) =>
        CapToMaxEdge(slot.LayoutWidth * _deviceScale, slot.LayoutHeight * _deviceScale, MaxRenderEdge);

    /// <summary>Round a device-pixel page size to ints, scaling it down proportionally if its
    /// longest edge would exceed <paramref name="maxEdge"/>.</summary>
    internal static (int Width, int Height) CapToMaxEdge(double w, double h, double maxEdge)
    {
        double longest = Math.Max(w, h);
        if (longest > maxEdge)
        {
            double k = maxEdge / longest;
            w *= k;
            h *= k;
        }

        return ((int)Math.Round(w), (int)Math.Round(h));
    }

    public void Dispose()
    {
        _disposed = true;
        _rerenderTimer?.Stop();
        _detailTimer?.Stop();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
    }
}
