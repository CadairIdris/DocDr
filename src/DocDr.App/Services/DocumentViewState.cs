using DocDr.App.ViewModels;

namespace DocDr.App.Services;

/// <summary>
/// Where a document was left: the left pane's page (and how far down it, in continuous mode), its view
/// mode and zoom, and whether the navigation panel was open on which section. Saved per file path when
/// its tab closes or the app exits, and restored when the file is opened again.
/// </summary>
public sealed record DocumentViewState
{
    /// <summary>0-based page at the top of the view.</summary>
    public int Page { get; init; }

    /// <summary>How far down that page the viewport top sits (0–1; continuous mode).</summary>
    public double Fraction { get; init; }

    public double HorizontalFraction { get; init; }

    public ViewMode Mode { get; init; } = ViewMode.Continuous;

    public ZoomMode ZoomMode { get; init; } = ZoomMode.FitWidth;

    public double Zoom { get; init; } = 1;

    public bool PanelOpen { get; init; }

    public NavigationTab Panel { get; init; } = NavigationTab.Pages;

    public DateTime SavedUtc { get; init; }
}
