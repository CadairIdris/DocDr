using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using DocDr.App.ViewModels;
using DocDr.Pdf;

namespace DocDr.App.Views;

public partial class PdfPaneView : UserControl
{
    private PdfPaneViewModel? _pane;
    private ScrollViewer? _scrollViewer;
    private bool _programmaticScroll;

    private bool _selecting;
    private bool _inking;
    private bool _shaping;
    private bool _tableSelecting;
    private bool _movingShape;
    private bool _resizing;
    private bool _leaderTipMoving;
    private bool _lineEndpointMoving;
    private PdfPoint _moveAnchor;
    private Point _pointerDown;
    private bool _panning;
    private Point _panStart;
    private double _panStartH;
    private double _panStartV;
    private FrameworkElement? _selectionSlot;
    private int _selectionPageIndex = -1;
    private int _wheelAccumulator;

    private const int WmMouseHWheel = 0x020E;
    private HwndSource? _hwndSource;

    public PdfPaneView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
        PreviewKeyDown += OnPanePreviewKeyDown;
    }

    /// <summary>Ctrl+F anywhere inside this pane opens its find bar (the window's own Ctrl+F
    /// binding is the fallback when focus is outside every pane).</summary>
    private void OnPanePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && _pane is not null)
        {
            _pane.OpenSearchBar();
            e.Handled = true;
        }
    }

    private void SearchToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_pane is null)
        {
            return;
        }

        if (_pane.IsSearchBarOpen)
        {
            _pane.CloseSearchBarCommand.Execute(null);
            PageList.Focus();
        }
        else
        {
            _pane.OpenSearchBar();
        }
    }

    private void OnSearchBarFocusRequested()
    {
        // After layout, so the bar has become visible and can take focus.
        Dispatcher.BeginInvoke(() =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _hwndSource?.RemoveHook(HorizontalWheelHook);
        _hwndSource = null;
        PageList.LayoutUpdated -= OnPageListLayoutUpdated;
        FormatBarPopup.IsOpen = false;
        if (Window.GetWindow(this) is { } window)
        {
            window.Deactivated -= OnWindowDeactivated;
            window.Activated -= OnWindowActivated;
        }
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // The right pane starts collapsed (split view is off by default); when it is first
        // shown it needs the same kick as a fresh DataContext.
        if (e.NewValue is true && _pane is not null)
        {
            ScheduleReinitialize();
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_pane is not null)
        {
            _pane.ScrollToPageRequested -= OnScrollToPageRequested;
            _pane.ScrollToPositionRequested -= OnScrollToPositionRequested;
            _pane.PropertyChanged -= OnPanePropertyChanged;
            _pane.PagesReloaded -= OnPagesReloaded;
            _pane.SelectedFormatChanged -= OnSelectedFormatChanged;
            _pane.SearchBarFocusRequested -= OnSearchBarFocusRequested;
            _pane.ScrollToHitRequested -= OnScrollToHitRequested;
        }

        _pane = e.NewValue as PdfPaneViewModel;

        if (_pane is null)
        {
            return;
        }

        _pane.ScrollToPageRequested += OnScrollToPageRequested;
        _pane.ScrollToPositionRequested += OnScrollToPositionRequested;
        _pane.PropertyChanged += OnPanePropertyChanged;
        _pane.PagesReloaded += OnPagesReloaded;
        _pane.SelectedFormatChanged += OnSelectedFormatChanged;
        _pane.SearchBarFocusRequested += OnSearchBarFocusRequested;
        _pane.ScrollToHitRequested += OnScrollToHitRequested;

        // WPF's TabControl reuses this single PdfPaneView across every tab, swapping the
        // DataContext underneath it — so a plain event hook isn't enough. Re-establish
        // viewport metrics, the item source for the current mode, reset the scroll surface,
        // and kick a fresh render for the new pane.
        _scrollViewer ??= FindScrollViewer(PageList);
        _programmaticScroll = false;
        _scrollViewer?.ScrollToVerticalOffset(0);
        ApplyViewMode();
        ScheduleReinitialize();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _scrollViewer = FindScrollViewer(PageList);
        ApplyViewMode();
        ScheduleReinitialize();
        PageList.LayoutUpdated -= OnPageListLayoutUpdated;
        PageList.LayoutUpdated += OnPageListLayoutUpdated;

        // WPF has no routed event for the horizontal wheel — a precision-touchpad two-finger
        // sideways swipe arrives only as the Win32 WM_MOUSEHWHEEL. Hook it at the window.
        if (_hwndSource is null && PresentationSource.FromVisual(this) is HwndSource source)
        {
            _hwndSource = source;
            _hwndSource.AddHook(HorizontalWheelHook);
        }

        // A StaysOpen popup would otherwise sit topmost over other apps when the window is inactive.
        if (Window.GetWindow(this) is { } window)
        {
            window.Deactivated -= OnWindowDeactivated;
            window.Deactivated += OnWindowDeactivated;
            window.Activated -= OnWindowActivated;
            window.Activated += OnWindowActivated;
        }
    }

    /// <summary>Window dragged to a monitor with a different scale factor — re-push the device
    /// scale so pages re-rasterise at the new native resolution instead of upscaling a stale
    /// low-res bitmap.</summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        PushViewportMetrics();
        RefreshVisibleRange();
    }

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PdfPaneViewModel.Mode))
        {
            ApplyViewMode();
            _scrollViewer?.ScrollToVerticalOffset(0);
            ScheduleReinitialize();
        }
    }

    private void OnPagesReloaded()
    {
        ApplyViewMode();
        ScheduleReinitialize();
    }

    private void OnSelectedFormatChanged(object? sender, System.EventArgs e) =>
        Dispatcher.BeginInvoke(PositionFormatBar, System.Windows.Threading.DispatcherPriority.Loaded);

    private void OnPageListLayoutUpdated(object? sender, System.EventArgs e)
    {
        if (_pane?.SelectedFormat is not null || FormatBarPopup.IsOpen)
        {
            PositionFormatBar();
        }
    }

    private void OnWindowDeactivated(object? sender, System.EventArgs e) => FormatBarPopup.IsOpen = false;

    private void OnWindowActivated(object? sender, System.EventArgs e)
    {
        if (_pane?.SelectedFormat is not null)
        {
            PositionFormatBar();
        }
    }

    /// <summary>Anchor the floating format toolbar just above the selected annotation, or hide it.</summary>
    private void PositionFormatBar()
    {
        // Only the visible pane shows the bar — otherwise a nav-panel selection (which selects on
        // both panes) puts a second toolbar up from the collapsed right pane's popup.
        if (!IsVisible || _pane?.SelectedFormat is null || _scrollViewer is null || _pane.SelectedFormatPage < 0
            || PageList.ItemContainerGenerator.ContainerFromItem(PageItem(_pane.SelectedFormatPage))
                is not FrameworkElement container
            || FindDescendantSlot(container) is not { } slot)
        {
            FormatBarPopup.IsOpen = false;
            return;
        }

        Point inSv;
        try
        {
            inSv = slot.TransformToVisual(_scrollViewer).Transform(_pane.SelectedFormatAnchor);
        }
        catch (InvalidOperationException)
        {
            FormatBarPopup.IsOpen = false;
            return;
        }

        FormatBarHost.UpdateLayout();
        double barW = FormatBarHost.ActualWidth > 0 ? FormatBarHost.ActualWidth : 320;
        double barH = FormatBarHost.ActualHeight > 0 ? FormatBarHost.ActualHeight : 40;

        // Hide when the anchor is well outside the viewport.
        if (inSv.Y < -barH || inSv.Y > _scrollViewer.ViewportHeight + 40)
        {
            FormatBarPopup.IsOpen = false;
            return;
        }

        double x = Math.Clamp(inSv.X - (barW / 2), 4, Math.Max(4, _scrollViewer.ViewportWidth - barW - 4));
        double y = inSv.Y - 8 - barH;
        if (y < 4)
        {
            y = inSv.Y + 26; // no room above — drop below the anchor
        }

        FormatBarPopup.HorizontalOffset = x;
        FormatBarPopup.VerticalOffset = y;
        FormatBarPopup.IsOpen = true;
    }

    /// <summary>Point the list at the right collection + template for the pane's current mode.</summary>
    private void ApplyViewMode()
    {
        if (_pane is null)
        {
            return;
        }

        // The two-page spread panel isn't an IScrollInfo, so item-based scrolling would make the
        // ScrollViewer report its viewport in "items" and the fit-to-screen maths collapse.
        ScrollViewer.SetCanContentScroll(PageList, _pane.Mode != ViewMode.TwoPage);

        if (_pane.Mode == ViewMode.Grid)
        {
            PageList.ItemsPanel = (ItemsPanelTemplate)Resources["VerticalPagesPanel"];
            PageList.ItemTemplate = (DataTemplate)Resources["PageRowTemplate"];
            PageList.ItemsSource = _pane.Rows;
        }
        else
        {
            PageList.ItemsPanel = (ItemsPanelTemplate)Resources[
                _pane.Mode == ViewMode.TwoPage ? "SpreadPanel" : "VerticalPagesPanel"];
            PageList.ItemTemplate = (DataTemplate)Resources["PageListItemTemplate"];
            PageList.ItemsSource = _pane.PagesView;
        }
    }

    private void ScheduleReinitialize()
    {
        Dispatcher.BeginInvoke(
            () =>
            {
                if (_pane is null)
                {
                    return;
                }

                _scrollViewer ??= FindScrollViewer(PageList);
                PushViewportMetrics();
                RefreshVisibleRange();

                if (_pane.TakePendingRestore() is { } restore)
                {
                    // Reopening a document where it was left: the exact spot, not just the page.
                    OnScrollToPositionRequested(restore);
                }
                else if (_pane.CurrentPage > 1 && !_pane.IsPaged)
                {
                    OnScrollToPageRequested(_pane.CurrentPage - 1);
                }
            },
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void PushViewportMetrics()
    {
        if (_pane is null)
        {
            return;
        }

        double dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        _pane.SetDeviceScale(dpiScale);

        if (_scrollViewer is not null && _scrollViewer.ViewportWidth > 0)
        {
            _pane.SetViewport(_scrollViewer.ViewportWidth, _scrollViewer.ViewportHeight);
        }
        else
        {
            _pane.SetViewport(ActualWidth, ActualHeight);
        }
    }

    private void PageList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _scrollViewer ??= FindScrollViewer(PageList);
        if (_pane is null || _scrollViewer is null)
        {
            return;
        }

        if (e.ViewportHeightChange != 0 || e.ViewportWidthChange != 0)
        {
            _pane.SetViewport(_scrollViewer.ViewportWidth, _scrollViewer.ViewportHeight);
        }

        RefreshVisibleRange();
        PositionFormatBar();

        if (!_programmaticScroll && !_pane.IsPaged)
        {
            _pane.ReportScrolledToPage(TopVisiblePageIndex());
            ReportViewportPosition(IsUserScrolling());
        }
    }

    /// <summary>Whether a scroll that just happened came from the user — the pointer is over this
    /// page list (wheel, scrollbar, trackpad, middle-drag) or it has keyboard focus (arrows,
    /// PgUp/PgDn). A layout-driven offset change on a pane the user isn't touching (it re-flowed
    /// after a linked zoom, pages realising) isn't, so it's not broadcast to a linked pane.</summary>
    private bool IsUserScrolling() => PageList.IsMouseOver || PageList.IsKeyboardFocusWithin;

    private void ReportViewportPosition(bool userInitiated)
    {
        if (_pane is { Mode: ViewMode.Continuous } && CurrentViewportPosition() is { } position)
        {
            _pane.ReportViewportPosition(position, userInitiated);
        }
    }

    /// <summary>The page at the top edge of the viewport and how far down it the edge sits, read
    /// from the realised containers (continuous mode only — one page per container).</summary>
    private ViewportPosition? CurrentViewportPosition()
    {
        if (_scrollViewer is null || _pane is null)
        {
            return null;
        }

        double horizontal = _scrollViewer.ScrollableWidth > 0
            ? _scrollViewer.HorizontalOffset / _scrollViewer.ScrollableWidth
            : 0;
        ItemContainerGenerator generator = PageList.ItemContainerGenerator;
        (int Page, double Top)? firstVisible = null;

        foreach (object item in PageList.Items)
        {
            if (item is not PageSlotViewModel slot
                || generator.ContainerFromItem(item) is not FrameworkElement { IsVisible: true } container
                || container.ActualHeight <= 0)
            {
                continue;
            }

            double top;
            try { top = container.TransformToVisual(_scrollViewer).Transform(new Point(0, 0)).Y; }
            catch (InvalidOperationException) { continue; }

            double height = container.ActualHeight;
            if (top <= 0.5 && top + height > 0.5)
            {
                return new ViewportPosition(slot.PageIndex, Math.Clamp(-top / height, 0, 1), horizontal);
            }

            if (top > 0.5 && top < _scrollViewer.ViewportHeight && (firstVisible is null || top < firstVisible.Value.Top))
            {
                firstVisible = (slot.PageIndex, top);
            }
        }

        return firstVisible is { } f ? new ViewportPosition(f.Page, 0, horizontal) : null;
    }
    private int TopVisiblePageIndex() =>
        VisiblePageRange()?.First ?? (_pane!.CurrentPage - 1);

    /// <summary>
    /// The span of pages whose realised containers actually intersect the viewport, read straight
    /// from WPF's layout — the single source of truth for what's on screen in every scrolling mode
    /// (Continuous, SinglePage, Grid). Works off the realised container list, so it never drifts
    /// from the virtualising panel the way a <c>LayoutHeight</c>-sum estimate does right after a
    /// zoom. In Grid mode the containers are rows; their slots' page indices are unioned in.
    /// </summary>
    private (int First, int Last)? VisiblePageRange()
    {
        if (_scrollViewer is null || _pane is null)
        {
            return null;
        }

        double viewport = Math.Max(1, _scrollViewer.ViewportHeight);
        ItemContainerGenerator generator = PageList.ItemContainerGenerator;
        int first = int.MaxValue, last = -1;

        foreach (object item in PageList.Items)
        {
            if (generator.ContainerFromItem(item) is not FrameworkElement { IsVisible: true } container)
            {
                continue;
            }

            double fallbackHeight;
            int lo, hi;
            switch (container.DataContext)
            {
                case PageSlotViewModel slot:
                    fallbackHeight = slot.LayoutHeight;
                    lo = hi = slot.PageIndex;
                    break;
                case PageRowViewModel { Slots.Count: > 0 } row:
                    fallbackHeight = row.RowHeight;
                    lo = row.Slots[0].PageIndex;
                    hi = row.Slots[^1].PageIndex;
                    break;
                default:
                    continue;
            }

            double top;
            try
            {
                top = container.TransformToVisual(_scrollViewer).Transform(new Point(0, 0)).Y;
            }
            catch (InvalidOperationException)
            {
                continue; // not in the same visual tree yet
            }

            double height = container.ActualHeight > 0 ? container.ActualHeight : fallbackHeight;
            if (top + height <= 0 || top >= viewport)
            {
                continue; // fully above or below the viewport
            }

            first = Math.Min(first, lo);
            last = Math.Max(last, hi);
        }

        return last < 0 ? null : (first, last);
    }

    private void RefreshVisibleRange()
    {
        if (_pane is null || _scrollViewer is null)
        {
            return;
        }

        if (_pane.Mode == ViewMode.TwoPage)
        {
            _pane.UpdateVisibleRange(_pane.SpreadLeftIndex, _pane.SpreadLeftIndex + 1);
            return;
        }

        // Continuous / SinglePage / Grid all read the realised containers. When nothing is
        // realised yet (one frame at startup or just after a jump) fall back to the current page
        // so a container gets realised — the next pass then reads it.
        if (VisiblePageRange() is { } r)
        {
            _pane.UpdateVisibleRange(r.First, r.Last);
        }
        else
        {
            _pane.UpdateVisibleRange(_pane.CurrentPage - 1, _pane.CurrentPage - 1);
        }

        RefreshDetailRegions();
    }

    /// <summary>Tell the VM which slice of each on-screen page is actually visible, so a page
    /// zoomed past the render cap gets that slice re-rendered crisp instead of upscaled.</summary>
    private void RefreshDetailRegions()
    {
        if (_pane is null || _scrollViewer is null || _pane.Mode is ViewMode.Grid or ViewMode.TwoPage)
        {
            return;
        }

        double vw = _scrollViewer.ViewportWidth, vh = _scrollViewer.ViewportHeight;
        if (vw <= 0 || vh <= 0)
        {
            return;
        }

        ItemContainerGenerator generator = PageList.ItemContainerGenerator;
        foreach (object item in PageList.Items)
        {
            if (generator.ContainerFromItem(item) is not FrameworkElement { IsVisible: true } container
                || FindDescendantSlot(container) is not { DataContext: PageSlotViewModel slot } grid
                || grid.ActualWidth <= 0 || grid.ActualHeight <= 0)
            {
                continue;
            }

            Point tl;
            try
            {
                tl = grid.TransformToVisual(_scrollViewer).Transform(new Point(0, 0));
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            double visL = Math.Max(0, -tl.X);
            double visT = Math.Max(0, -tl.Y);
            double visR = Math.Min(grid.ActualWidth, vw - tl.X);
            double visB = Math.Min(grid.ActualHeight, vh - tl.Y);

            if (visR - visL > 1 && visB - visT > 1)
            {
                _pane.SetPageDetailRegion(slot.PageIndex, new Rect(visL, visT, visR - visL, visB - visT));
            }
            else
            {
                _pane.ClearPageDetailRegion(slot.PageIndex);
            }
        }
    }

    private void OnScrollToPageRequested(int pageIndex)
    {
        if (_scrollViewer is null || _pane is null || _pane.IsPaged)
        {
            return;
        }

        object? item = PageItem(pageIndex);
        if (item is null)
        {
            return;
        }

        // A plain ScrollToVerticalOffset(sum-of-LayoutHeights) drifts — the panel virtualises and
        // DPI-snaps each realised page a hair taller than a layout estimate, so the error
        // compounds and a jump deep into a long document lands a page or more short.
        // ScrollIntoView realises the target container; then top-align it from its real
        // on-screen position, refining as neighbours realise.
        _programmaticScroll = true;
        PageList.ScrollIntoView(item);
        AlignPage(pageIndex, fraction: 0, horizontalFraction: null, fromSync: false, attempts: 4);
    }

    /// <summary>The active search hit changed: bring its page in and centre the match itself in
    /// the viewport (vertically always; horizontally only when the page is wider than the pane).</summary>
    private void OnScrollToHitRequested(int pageIndex, double yFraction, double xFraction)
    {
        if (_scrollViewer is null || _pane is null || _pane.IsPaged || PageItem(pageIndex) is not { } item)
        {
            return;
        }

        _programmaticScroll = true;
        PageList.ScrollIntoView(item);
        AlignPage(pageIndex, yFraction, horizontalFraction: null, fromSync: false, attempts: 4, viewportAnchor: 0.5);

        Dispatcher.BeginInvoke(
            () =>
            {
                if (_scrollViewer is { ScrollableWidth: > 0 } sv)
                {
                    double offset = (xFraction * sv.ExtentWidth) - (sv.ViewportWidth / 2);
                    sv.ScrollToHorizontalOffset(Math.Clamp(offset, 0, sv.ScrollableWidth));
                }
            },
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>A linked pane moved: put the same relative spot of the (mapped) page at the top of
    /// this viewport. Treated as programmatic throughout, so it's never reported back.</summary>
    private void OnScrollToPositionRequested(ViewportPosition position)
    {
        if (_scrollViewer is null || _pane is null || _pane.IsPaged || PageItem(position.PageIndex) is not { } item)
        {
            return;
        }

        _programmaticScroll = true;
        PageList.ScrollIntoView(item);
        AlignPage(position.PageIndex, position.Fraction, position.HorizontalFraction, fromSync: true, attempts: 4);
    }

    /// <summary>
    /// Scroll so <paramref name="fraction"/> of the way down page <paramref name="pageIndex"/>'s
    /// container sits at the viewport top (0 = top-align the page), refining from the container's
    /// real position as neighbours realise. When done, the new position is reported — as a user
    /// move for a jump the user asked for (so a linked pane follows), silently for a sync.
    /// <paramref name="viewportAnchor"/> &gt; 0 (a search hit: 0.5 = mid-viewport) instead puts that
    /// point at that fraction down the viewport, with <paramref name="fraction"/> measured against the
    /// page's own layout box rather than its container (which adds the inter-page margin).
    /// </summary>
    private void AlignPage(
        int pageIndex, double fraction, double? horizontalFraction, bool fromSync, int attempts,
        double viewportAnchor = 0)
    {
        Dispatcher.BeginInvoke(
            () =>
            {
                if (_pane is null || _scrollViewer is null)
                {
                    _programmaticScroll = false;
                    return;
                }

                FrameworkElement? container = PageList.ItemContainerGenerator
                    .ContainerFromItem(PageItem(pageIndex)) as FrameworkElement;

                double top = container is null
                    ? double.NaN
                    : container.TransformToVisual(_scrollViewer).Transform(new Point(0, 0)).Y;
                double wanted = container switch
                {
                    null => 0,
                    { DataContext: PageSlotViewModel slot } when viewportAnchor > 0 && slot.LayoutHeight > 0 =>
                        (viewportAnchor * _scrollViewer.ViewportHeight)
                        - (((container.ActualHeight - slot.LayoutHeight) / 2) + (fraction * slot.LayoutHeight)),
                    _ => -fraction * container.ActualHeight,
                };

                bool aligned = !double.IsNaN(top) && Math.Abs(top - wanted) <= 1.0;
                if (!aligned && attempts > 0)
                {
                    if (!double.IsNaN(top))
                    {
                        _scrollViewer.ScrollToVerticalOffset(Math.Max(0, _scrollViewer.VerticalOffset + top - wanted));
                    }
                    else
                    {
                        PageList.ScrollIntoView(PageItem(pageIndex));
                    }

                    AlignPage(pageIndex, fraction, horizontalFraction, fromSync, attempts - 1, viewportAnchor);
                    return;
                }

                if (horizontalFraction is { } h && _scrollViewer.ScrollableWidth > 0)
                {
                    _scrollViewer.ScrollToHorizontalOffset(h * _scrollViewer.ScrollableWidth);
                }

                Dispatcher.BeginInvoke(
                    () =>
                    {
                        _programmaticScroll = false;
                        if (fromSync)
                        {
                            // Keep the page counter in step with where the sync put us.
                            _pane?.ReportScrolledToPage(pageIndex);
                        }

                        ReportViewportPosition(userInitiated: !fromSync);
                    },
                    System.Windows.Threading.DispatcherPriority.Background);
            },
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private object? PageItem(int pageIndex)
    {
        if (_pane is null)
        {
            return null;
        }

        if (_pane.Mode == ViewMode.Grid)
        {
            int columns = Math.Max(1, _pane.GridColumns);
            int row = pageIndex / columns;
            return row >= 0 && row < _pane.Rows.Count ? _pane.Rows[row] : null;
        }

        return pageIndex >= 0 && pageIndex < _pane.Pages.Count ? _pane.Pages[pageIndex] : null;
    }

    private void PageList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_pane is null)
        {
            return;
        }

        // Shift+wheel pans a zoomed-in page sideways (there's a horizontal scrollbar too).
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && (Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            _scrollViewer ??= FindScrollViewer(PageList);
            if (_scrollViewer is { ScrollableWidth: > 0 })
            {
                _scrollViewer.ScrollToHorizontalOffset(_scrollViewer.HorizontalOffset - e.Delta);
                e.Handled = true;
            }

            return;
        }

        // Read mode: a spread fills the screen, so the wheel turns pages instead of scrolling.
        if (_pane.Mode == ViewMode.TwoPage && (Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            e.Handled = true;
            _wheelAccumulator += e.Delta;
            if (Math.Abs(_wheelAccumulator) >= 120)
            {
                _pane.Advance(_wheelAccumulator < 0 ? 1 : -1);
                _wheelAccumulator = 0;
            }

            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            return; // plain wheel keeps the ScrollViewer's default scrolling
        }

        e.Handled = true;
        _scrollViewer ??= FindScrollViewer(PageList);
        if (_scrollViewer is null)
        {
            _pane.ZoomByWheel(e.Delta);
            return;
        }

        // Anchor the zoom on the point under the cursor.
        Point cursor = e.GetPosition(_scrollViewer);
        double fracX = _scrollViewer.ExtentWidth > 0
            ? (_scrollViewer.HorizontalOffset + cursor.X) / _scrollViewer.ExtentWidth
            : 0;
        double fracY = _scrollViewer.ExtentHeight > 0
            ? (_scrollViewer.VerticalOffset + cursor.Y) / _scrollViewer.ExtentHeight
            : 0;

        _pane.ZoomByWheel(e.Delta);

        _programmaticScroll = true;
        Dispatcher.BeginInvoke(
            () =>
            {
                if (_scrollViewer is not null)
                {
                    _scrollViewer.ScrollToHorizontalOffset((fracX * _scrollViewer.ExtentWidth) - cursor.X);
                    _scrollViewer.ScrollToVerticalOffset((fracY * _scrollViewer.ExtentHeight) - cursor.Y);
                }

                _programmaticScroll = false;
            },
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ModeRadio_Checked(object sender, RoutedEventArgs e)
    {
        // A RadioButton's Command doesn't fire reliably when IsChecked is also bound, and the
        // EnumEquals OneWay binding only reflects Mode outward — so drive Mode from Checked here.
        if (_pane is not null && sender is RadioButton { Tag: ViewMode mode })
        {
            _pane.Mode = mode;
        }
    }

    // --- Annotation text selection ---------------------------------------------------------

    private void PageList_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_pane is null || (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            return;
        }

        _pointerDown = e.GetPosition(this);

        // Let the note markers / popup handle their own clicks.
        if (e.OriginalSource is DependencyObject src && FindAncestor<ButtonBase>(src) is not null)
        {
            return;
        }

        (FrameworkElement Element, PageSlotViewModel Slot)? hit = FindSlot(e.OriginalSource as DependencyObject);
        if (hit is not { } target)
        {
            return;
        }

        Point local = e.GetPosition(target.Element);
        PdfPoint pagePoint = _pane.DevicePointToPage(target.Slot.PageIndex, local.X, local.Y);

        if (_pane.CommentToolActive)
        {
            _pane.AddCommentAt(target.Slot.PageIndex, pagePoint);
            e.Handled = true;
            return;
        }

        if (_pane.HighlighterToolActive)
        {
            _inking = true;
            _selectionSlot = target.Element;
            _selectionPageIndex = target.Slot.PageIndex;
            _pane.SelectedAnnotationId = null;
            _pane.BeginInk(target.Slot.PageIndex, pagePoint);
            PageList.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (_pane.IsMeasureTool)
        {
            // Click-by-click: each click places a vertex; a double-click finishes a perimeter /
            // area (its first half already placed the last vertex).
            _pane.SelectedAnnotationId = null;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            if (e.ClickCount >= 2 && !_pane.MeasureFinishesOnSecondClick)
            {
                _pane.MeasureFinish();
            }
            else
            {
                _pane.MeasureClick(target.Slot.PageIndex, pagePoint, shift,
                    suspendSnap: (Keyboard.Modifiers & ModifierKeys.Control) != 0);
            }

            PageList.Focus(); // so Enter / Backspace / Esc reach PageList_PreviewKeyDown
            e.Handled = true;
            return;
        }

        if (_pane.ShapeTool != ShapeTool.None)
        {
            _shaping = true;
            _selectionSlot = target.Element;
            _selectionPageIndex = target.Slot.PageIndex;
            _pane.SelectedAnnotationId = null;
            _pane.BeginShape(target.Slot.PageIndex, pagePoint);
            PageList.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (_pane.TableSelectActive)
        {
            _tableSelecting = true;
            _selectionSlot = target.Element;
            _selectionPageIndex = target.Slot.PageIndex;
            _pane.SelectedAnnotationId = null;
            _pane.BeginTableSelect(target.Slot.PageIndex, pagePoint);
            PageList.CaptureMouse();
            e.Handled = true;
            return;
        }

        // A selected line / arrow's end-point handle: drag to re-point that end.
        if (_pane.TryHitLineEndpoint(target.Slot.PageIndex, pagePoint) is { } endpoint)
        {
            _lineEndpointMoving = true;
            _selectionSlot = target.Element;
            _selectionPageIndex = target.Slot.PageIndex;
            _moveAnchor = pagePoint;
            _pane.BeginLineEndpointMove(endpoint.Id, endpoint.End);
            PageList.CaptureMouse();
            e.Handled = true;
            return;
        }

        // The selected callout's arrow-tip handle: drag to re-point it.
        if (_pane.TryHitLeaderTip(target.Slot.PageIndex, pagePoint) is System.Guid leaderId)
        {
            _leaderTipMoving = true;
            _selectionSlot = target.Element;
            _selectionPageIndex = target.Slot.PageIndex;
            _moveAnchor = pagePoint;
            _pane.BeginLeaderTipMove(leaderId);
            PageList.CaptureMouse();
            e.Handled = true;
            return;
        }

        // A corner handle of the selected shape: drag to resize.
        if (_pane.TryHitResizeHandle(target.Slot.PageIndex, pagePoint) is { } resize)
        {
            _resizing = true;
            _selectionSlot = target.Element;
            _selectionPageIndex = target.Slot.PageIndex;
            _moveAnchor = pagePoint;
            _pane.BeginShapeResize(resize.Id, resize.Handle);
            PageList.CaptureMouse();
            e.Handled = true;
            return;
        }

        // A shape box: click to select, drag to move, double-click to edit its text.
        if (_pane.TryHitShapeBox(target.Slot.PageIndex, pagePoint) is System.Guid shapeId)
        {
            SelectionPopup.IsOpen = false;
            if (e.ClickCount == 2)
            {
                if (_pane.EditAnnotationCommand.CanExecute(shapeId))
                {
                    _pane.EditAnnotationCommand.Execute(shapeId);
                }
            }
            else
            {
                _movingShape = true;
                _selectionSlot = target.Element;
                _selectionPageIndex = target.Slot.PageIndex;
                _moveAnchor = pagePoint;
                _pane.BeginShapeMove(shapeId);
                PageList.CaptureMouse();
            }

            PageList.Focus();
            e.Handled = true;
            return;
        }

        // A click on an existing highlight selects it (and its delete button) instead of
        // starting a new text selection.
        if (_pane.TrySelectAnnotationAt(target.Slot.PageIndex, pagePoint))
        {
            SelectionPopup.IsOpen = false;
            PageList.Focus();
            e.Handled = true;
            return;
        }

        SelectionPopup.IsOpen = false;
        _selecting = true;
        _selectionSlot = target.Element;
        _selectionPageIndex = target.Slot.PageIndex;
        _pane.BeginTextSelection(target.Slot.PageIndex, pagePoint);
        PageList.CaptureMouse();
        // Needed for Ctrl+C to reach PageList_PreviewKeyDown afterwards — a mouse-captured drag
        // doesn't move keyboard focus on its own the way a plain click does.
        PageList.Focus();
        e.Handled = true;
    }

    /// <summary>The pointer moved far enough since mouse-down to count as a drag, not a click.</summary>
    private bool PointerDragged(MouseEventArgs e)
    {
        Point now = e.GetPosition(this);
        return Math.Abs(now.X - _pointerDown.X) >= SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(now.Y - _pointerDown.Y) >= SystemParameters.MinimumVerticalDragDistance;
    }

    /// <summary>Per-notch (120-unit) horizontal-wheel distance in DIP. Flip the sign here if a
    /// touchpad swipe scrolls the wrong way.</summary>
    private const double HorizontalWheelScale = 1.0;

    private IntPtr HorizontalWheelHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (handled || msg != WmMouseHWheel || !PageList.IsMouseOver)
        {
            return IntPtr.Zero;
        }

        _scrollViewer ??= FindScrollViewer(PageList);
        if (_scrollViewer is not { ScrollableWidth: > 0 })
        {
            return IntPtr.Zero;
        }

        int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
        _scrollViewer.ScrollToHorizontalOffset(
            _scrollViewer.HorizontalOffset + (delta * HorizontalWheelScale));
        handled = true;
        return IntPtr.Zero;
    }

    // --- Pan (middle-mouse drag; Shift+wheel handled in PageList_PreviewMouseWheel) --------

    private void PageList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle)
        {
            return;
        }

        _scrollViewer ??= FindScrollViewer(PageList);
        if (_scrollViewer is null || (_scrollViewer.ScrollableWidth <= 0 && _scrollViewer.ScrollableHeight <= 0))
        {
            return;
        }

        _panning = true;
        _panStart = e.GetPosition(this);
        _panStartH = _scrollViewer.HorizontalOffset;
        _panStartV = _scrollViewer.VerticalOffset;
        PageList.CaptureMouse();
        PageList.Cursor = Cursors.ScrollAll;
        e.Handled = true;
    }

    private void PageList_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_panning && e.ChangedButton == MouseButton.Middle)
        {
            _panning = false;
            PageList.ReleaseMouseCapture();
            PageList.ClearValue(CursorProperty);
            e.Handled = true;
        }
    }

    private void PageList_MouseLeave(object sender, MouseEventArgs e) => _pane?.MeasurePointerLeft();

    private void PageList_MouseMove(object sender, MouseEventArgs e)
    {
        // Measuring: show the snap marker and rubber-band the measurement in progress (no button held).
        if (_pane is { IsMeasureTool: true } measuring && !_panning)
        {
            if (FindSlot(e.OriginalSource as DependencyObject) is { } over)
            {
                Point at = e.GetPosition(over.Element);
                measuring.MeasureHover(over.Slot.PageIndex,
                    measuring.DevicePointToPage(over.Slot.PageIndex, at.X, at.Y),
                    constrain: (Keyboard.Modifiers & ModifierKeys.Shift) != 0,
                    suspendSnap: (Keyboard.Modifiers & ModifierKeys.Control) != 0);
            }
            else
            {
                measuring.MeasurePointerLeft(); // between pages / over the gutter
            }
        }

        if (_panning && _scrollViewer is not null)
        {
            Point now = e.GetPosition(this);
            _scrollViewer.ScrollToHorizontalOffset(_panStartH - (now.X - _panStart.X));
            _scrollViewer.ScrollToVerticalOffset(_panStartV - (now.Y - _panStart.Y));
            return;
        }

        // Only continue a drag this pane started. A link button capturing the mouse on its own
        // mouse-down raises a MouseMove with the button pressed — that isn't a drag of ours.
        if (_pane is null || _selectionSlot is null || e.LeftButton != MouseButtonState.Pressed || !DragInProgress)
        {
            UpdateHoverCursor(e);
            return;
        }

        if (!_pane.HasPage(_selectionPageIndex))
        {
            AbandonDrag(); // the page went away mid-drag (a reload / page edit)
            return;
        }

        Point local = e.GetPosition(_selectionSlot);
        PdfPoint pagePoint = _pane.DevicePointToPage(_selectionPageIndex, local.X, local.Y);

        if (_inking)
        {
            _pane.ExtendInk(pagePoint);
        }
        else if (_shaping)
        {
            _pane.ExtendShape(pagePoint);
        }
        else if (_tableSelecting)
        {
            _pane.ExtendTableSelect(pagePoint);
        }
        else if (_movingShape)
        {
            _pane.PreviewShapeMove(pagePoint.X - _moveAnchor.X, pagePoint.Y - _moveAnchor.Y);
        }
        else if (_resizing)
        {
            _pane.PreviewShapeResize(pagePoint.X - _moveAnchor.X, pagePoint.Y - _moveAnchor.Y);
        }
        else if (_leaderTipMoving)
        {
            _pane.PreviewLeaderTipMove(pagePoint.X - _moveAnchor.X, pagePoint.Y - _moveAnchor.Y);
        }
        else if (_lineEndpointMoving)
        {
            _pane.PreviewLineEndpointMove(pagePoint.X - _moveAnchor.X, pagePoint.Y - _moveAnchor.Y,
                suspendSnap: (Keyboard.Modifiers & ModifierKeys.Control) != 0);
        }
        else if (_selecting)
        {
            _pane.ExtendTextSelection(pagePoint);
        }
    }

    private bool _hoverIBeam;

    /// <summary>Show the text I-beam while hovering over selectable text (no tool armed), like a
    /// text editor. The XAML style's cursor triggers still win when a tool is active.</summary>
    private void UpdateHoverCursor(MouseEventArgs e)
    {
        bool toolArmed = _pane is null
            || _pane.CommentToolActive || _pane.HighlighterToolActive
            || _pane.ShapeTool != ShapeTool.None || _pane.TableSelectActive;

        bool overText = false;
        if (!toolArmed && FindSlot(e.OriginalSource as DependencyObject) is { } hit)
        {
            Point local = e.GetPosition(hit.Element);
            PdfPoint pagePoint = _pane!.DevicePointToPage(hit.Slot.PageIndex, local.X, local.Y);
            overText = _pane.IsOverText(hit.Slot.PageIndex, pagePoint);
        }

        if (overText == _hoverIBeam)
        {
            return;
        }

        _hoverIBeam = overText;
        if (overText)
        {
            PageList.Cursor = Cursors.IBeam;
        }
        else
        {
            PageList.ClearValue(CursorProperty); // let the style triggers take over again
        }
    }

    private void PageList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        try
        {
            if (_pane is not null && DragInProgress && _selectionSlot is not null && !_pane.HasPage(_selectionPageIndex))
            {
                AbandonDrag();
                return;
            }

            EndLeftButtonDrag(e);
        }
        finally
        {
            // A finished gesture's target must not outlive it: a later mouse-move (e.g. a link
            // button's capture) would otherwise "continue" it on a page that may no longer exist.
            _selectionSlot = null;
            _selectionPageIndex = -1;
        }
    }

    /// <summary>A drag gesture this pane started and hasn't finished.</summary>
    private bool DragInProgress =>
        _selecting || _inking || _shaping || _tableSelecting || _movingShape || _resizing
        || _leaderTipMoving || _lineEndpointMoving;

    /// <summary>Drop a drag whose page vanished (reload / page edit) without committing it.</summary>
    private void AbandonDrag()
    {
        if (_pane is not null)
        {
            if (_movingShape)
            {
                _pane.CancelShapeMove();
            }
            else if (_resizing)
            {
                _pane.CancelShapeResize();
            }
            else if (_leaderTipMoving)
            {
                _pane.CancelLeaderTipMove();
            }
            else if (_lineEndpointMoving)
            {
                _pane.CancelLineEndpointMove();
            }
            else if (_shaping)
            {
                _pane.CancelShape();
            }
            else if (_selecting)
            {
                _pane.ClearTextSelection();
            }
            else if (_inking)
            {
                _pane.CancelInk();
            }
            else if (_tableSelecting)
            {
                _pane.CancelTableSelect();
            }
        }

        _selecting = _inking = _shaping = _tableSelecting = _movingShape = _resizing = false;
        _leaderTipMoving = _lineEndpointMoving = false;
        _selectionSlot = null;
        _selectionPageIndex = -1;
        PageList.ReleaseMouseCapture();
    }

    private void EndLeftButtonDrag(MouseButtonEventArgs e)
    {
        if (_pane is null)
        {
            return;
        }

        if (_inking)
        {
            _inking = false;
            PageList.ReleaseMouseCapture();
            _pane.EndInk();
            return;
        }

        if (_shaping)
        {
            _shaping = false;
            PageList.ReleaseMouseCapture();
            _pane.EndShape();
            return;
        }

        if (_tableSelecting)
        {
            _tableSelecting = false;
            PageList.ReleaseMouseCapture();
            _pane.EndTableSelect();
            return;
        }

        if (_movingShape)
        {
            _movingShape = false;
            PageList.ReleaseMouseCapture();
            Point up = e.GetPosition(_selectionSlot);
            PdfPoint p = _pane.DevicePointToPage(_selectionPageIndex, up.X, up.Y);
            _pane.EndShapeMove(p.X - _moveAnchor.X, p.Y - _moveAnchor.Y);
            return;
        }

        if (_resizing)
        {
            _resizing = false;
            PageList.ReleaseMouseCapture();
            Point up = e.GetPosition(_selectionSlot);
            PdfPoint p = _pane.DevicePointToPage(_selectionPageIndex, up.X, up.Y);
            _pane.EndShapeResize(p.X - _moveAnchor.X, p.Y - _moveAnchor.Y);
            return;
        }

        if (_leaderTipMoving)
        {
            _leaderTipMoving = false;
            PageList.ReleaseMouseCapture();
            Point up = e.GetPosition(_selectionSlot);
            PdfPoint p = _pane.DevicePointToPage(_selectionPageIndex, up.X, up.Y);
            _pane.EndLeaderTipMove(p.X - _moveAnchor.X, p.Y - _moveAnchor.Y);
            return;
        }

        if (_lineEndpointMoving)
        {
            _lineEndpointMoving = false;
            PageList.ReleaseMouseCapture();
            Point up = e.GetPosition(_selectionSlot);
            PdfPoint p = _pane.DevicePointToPage(_selectionPageIndex, up.X, up.Y);
            _pane.EndLineEndpointMove(p.X - _moveAnchor.X, p.Y - _moveAnchor.Y,
                suspendSnap: (Keyboard.Modifiers & ModifierKeys.Control) != 0);
            return;
        }

        if (!_selecting)
        {
            return;
        }

        _selecting = false;
        PageList.ReleaseMouseCapture();

        // A click (no meaningful drag) selects nothing — clear the pending run, deselect any
        // annotation, and don't raise the selection popup. Only a drag selects text.
        if (!PointerDragged(e))
        {
            _pane.ClearTextSelection();
            _pane.SelectedAnnotationId = null;
            return;
        }

        if (_pane.EndTextSelection())
        {
            SelectionPopup.IsOpen = true;
        }
    }

    private void PageList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_pane is { HasMeasureInProgress: true } measuring)
        {
            switch (e.Key)
            {
                case Key.Enter:
                    measuring.MeasureFinish();
                    e.Handled = true;
                    return;
                case Key.Back:
                    measuring.MeasureUndoVertex();
                    e.Handled = true;
                    return;
                case Key.Escape:
                    measuring.MeasureCancel(); // a second Esc then disarms the tool
                    e.Handled = true;
                    return;
            }
        }

        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && _pane is not null)
        {
            PasteAtVisibleCentre();
            e.Handled = true;
        }
        else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control
            && _pane?.HasPendingSelection == true)
        {
            _pane.CopySelectionCommand.Execute(null);
            e.Handled = true;
        }
        else if ((e.Key == Key.Delete || e.Key == Key.Back)
            && _pane?.SelectedAnnotationId is System.Guid id
            && _pane.DeleteAnnotationCommand.CanExecute(id))
        {
            _pane.DeleteAnnotationCommand.Execute(id);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _pane is not null)
        {
            if (_movingShape)
            {
                _movingShape = false;
                PageList.ReleaseMouseCapture();
                _pane.CancelShapeMove();
                e.Handled = true;
            }
            else if (_resizing)
            {
                _resizing = false;
                PageList.ReleaseMouseCapture();
                _pane.CancelShapeResize();
                e.Handled = true;
            }
            else if (_leaderTipMoving)
            {
                _leaderTipMoving = false;
                PageList.ReleaseMouseCapture();
                _pane.CancelLeaderTipMove();
                e.Handled = true;
            }
            else if (_lineEndpointMoving)
            {
                _lineEndpointMoving = false;
                PageList.ReleaseMouseCapture();
                _pane.CancelLineEndpointMove();
                e.Handled = true;
            }
            else if (_pane.ShapeTool != ShapeTool.None)
            {
                _pane.CancelShape();
                _pane.ShapeTool = ShapeTool.None;
                e.Handled = true;
            }
            else if (_tableSelecting || _pane.TableSelectActive)
            {
                _tableSelecting = false;
                PageList.ReleaseMouseCapture();
                _pane.EndTableSelect(); // small/empty region → no dialog; also clears the tool
                e.Handled = true;
            }
        }
    }

    private void ColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: string key } && _pane?.CreateHighlightCommand.CanExecute(key) == true)
        {
            _pane.CreateHighlightCommand.Execute(key);
        }

        SelectionPopup.IsOpen = false;
    }

    private void PopupAction_Click(object sender, RoutedEventArgs e) => SelectionPopup.IsOpen = false;

    private (FrameworkElement Element, PageSlotViewModel Slot)? FindSlot(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is Grid { DataContext: PageSlotViewModel slot } grid)
            {
                return (grid, slot);
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return null;
    }

    /// <summary>Paste the clipboard onto the topmost visible page, at the centre of its visible band.</summary>
    private void PasteAtVisibleCentre()
    {
        if (_pane is null || _scrollViewer is null || VisiblePageRange() is not { } range)
        {
            return;
        }

        int pageIndex = range.First;
        if (PageList.ItemContainerGenerator.ContainerFromItem(PageItem(pageIndex)) is not FrameworkElement container
            || FindDescendantSlot(container) is not { } slot)
        {
            return;
        }

        double top;
        try
        {
            top = slot.TransformToVisual(_scrollViewer).Transform(new Point(0, 0)).Y;
        }
        catch (InvalidOperationException)
        {
            return;
        }

        double bandTop = Math.Max(0, top);
        double bandBottom = Math.Min(_scrollViewer.ViewportHeight, top + slot.ActualHeight);
        var centreInScrollViewer = new Point(
            _scrollViewer.ViewportWidth / 2, (bandTop + bandBottom) / 2);
        Point local = _scrollViewer.TranslatePoint(centreInScrollViewer, slot);

        _pane.PasteFromClipboard(pageIndex, _pane.DevicePointToPage(pageIndex, local.X, local.Y));
    }

    private static FrameworkElement? FindDescendantSlot(DependencyObject root)
    {
        if (root is Grid { DataContext: PageSlotViewModel } grid)
        {
            return grid;
        }

        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindDescendantSlot(VisualTreeHelper.GetChild(root, i)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match)
            {
                return match;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return null;
    }

    private void PageBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox box)
        {
            box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer sv)
        {
            return sv;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            ScrollViewer? found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
