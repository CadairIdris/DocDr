using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocDr.App.Services;
using DocDr.App.ViewModels;
using DocDr.Pdf;

namespace DocDr.App.Tests;

/// <summary>Reopening a document where it was left (page, spot, mode, zoom, panel).</summary>
public sealed class DocumentViewStateTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly PdfDocument _doc;

    public DocumentViewStateTests() =>
        _doc = PdfDocument.Load(TestPdfBuilder.WritePdf(_dir.File("d.pdf"), ["one", "two", "three", "four", "five"]));

    public void Dispose()
    {
        _doc.Dispose();
        _dir.Dispose();
    }

    private PdfPaneViewModel Pane() => new("Left", _doc, _doc.GetPageSizes(), new FakeRenderQueue());

    [Fact]
    public void A_restored_pane_is_on_the_page_with_the_spot_waiting_for_the_view()
    {
        PdfPaneViewModel pane = Pane();
        pane.RestoreView(new ViewportPosition(3, 0.4, 0.1), ViewMode.Continuous, ZoomMode.Custom, 1.75);

        Assert.Equal(4, pane.CurrentPage);
        Assert.Equal(1.75, pane.Zoom, 3);
        Assert.Equal(ZoomMode.Custom, pane.ZoomMode);
        Assert.Equal(new ViewportPosition(3, 0.4, 0.1), pane.TakePendingRestore());
        Assert.Null(pane.TakePendingRestore()); // once only

        (ViewportPosition pos, ViewMode mode, ZoomMode zoomMode, double zoom) = pane.CaptureView();
        Assert.Equal((3, 0.4, ViewMode.Continuous, ZoomMode.Custom, 1.75), (pos.PageIndex, pos.Fraction, mode, zoomMode, zoom));
    }

    [Fact]
    public void Out_of_range_state_is_clamped_and_a_spread_starts_on_its_left_page()
    {
        PdfPaneViewModel pane = Pane();
        pane.RestoreView(new ViewportPosition(99, 3, -1), ViewMode.Continuous, ZoomMode.FitWidth, 0);
        Assert.Equal(5, pane.CurrentPage);
        Assert.Equal(new ViewportPosition(4, 1, 0), pane.TakePendingRestore());

        PdfPaneViewModel spread = Pane();
        spread.RestoreView(new ViewportPosition(3, 0.5, 0), ViewMode.TwoPage, ZoomMode.FitPage, 1);
        Assert.Equal(ViewMode.TwoPage, spread.Mode);
        Assert.Equal(3, spread.CurrentPage); // pages 3 and 4 make one spread
        Assert.Null(spread.TakePendingRestore()); // no fine position outside continuous mode
    }

    [Fact]
    public void Settings_remember_views_by_path_case_insensitively_and_forget_the_oldest()
    {
        var settings = new AppSettings();
        string path = _dir.File("Report.pdf");
        settings.RememberView(path, new DocumentViewState { Page = 7, Mode = ViewMode.SinglePage });
        Assert.Equal(7, settings.GetViewState(path.ToLowerInvariant())?.Page);
        Assert.Null(settings.GetViewState(_dir.File("other.pdf")));

        for (int i = 0; i < AppSettings.MaxViewStates + 5; i++)
        {
            settings.RememberView(_dir.File($"f{i}.pdf"), new DocumentViewState { Page = i });
        }

        Assert.Equal(AppSettings.MaxViewStates, settings.ViewStates.Count);
        Assert.Null(settings.GetViewState(path)); // the longest-unseen went first
        Assert.NotNull(settings.GetViewState(_dir.File($"f{AppSettings.MaxViewStates + 4}.pdf")));
    }

    [Fact]
    public void View_states_and_link_terms_round_trip_through_the_settings_json()
    {
        var settings = new AppSettings();
        settings.RememberView(_dir.File("a.pdf"), new DocumentViewState
        {
            Page = 12, Fraction = 0.25, Mode = ViewMode.TwoPage, ZoomMode = ZoomMode.FitPage, PanelOpen = true, Panel = NavigationTab.Clauses,
        });
        settings.SetLinkTerms(new PdfLinkTerms { TableWords = ["Table", "Tab."], ClauseCues = ["see"] });

        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        AppSettings back = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, options), options)!;

        DocumentViewState s = back.GetViewState(_dir.File("a.pdf"))!;
        Assert.Equal((12, 0.25, ViewMode.TwoPage, ZoomMode.FitPage, true, NavigationTab.Clauses),
            (s.Page, s.Fraction, s.Mode, s.ZoomMode, s.PanelOpen, s.Panel));
        PdfLinkTerms terms = back.GetLinkTerms();
        Assert.Equal(["Table", "Tab."], terms.TableWords);
        Assert.Equal(["see"], terms.ClauseCues);
        Assert.Equal(PdfLinkTerms.DefaultFigureWords, terms.FigureWords);
    }

    [Fact]
    public void Link_terms_dialog_reads_one_term_per_line()
    {
        var vm = new LinkTermsViewModel(PdfLinkTerms.Default) { TableWords = "Table\r\n  Tab. \n\nTABLE" };
        vm.SaveCommand.Execute(null);
        Assert.Equal(["Table", "Tab."], vm.Result!.TableWords);
        vm.RestoreDefaultsCommand.Execute(null);
        Assert.Equal(string.Join(System.Environment.NewLine, PdfLinkTerms.DefaultClauseCues), vm.ClauseCues);
    }
}
