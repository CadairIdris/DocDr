using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DocDr.Pdf.Tests;

/// <summary>Table / figure captions with titles, and configurable link terms.</summary>
public sealed class PdfTableLinksTests
{
    private static PdfDocument Load(TempWorkspace ws, params string[] pageLines) =>
        PdfDocument.Load(TestPdfBuilder.WritePdf(ws.Path("code.pdf"), pageLines));

    private static string[] Pad(string first) => [first, "b", "c", "d", "e", "f", "g", "h"];

    [Fact]
    public void Captions_are_found_with_or_without_a_dash_and_keep_their_titles()
    {
        using var ws = new TempWorkspace();
        using var doc = Load(
            ws,
            "Table 3.1 - Strength and deformation characteristics for concrete",
            "Table 7.1N Recommended values of wmax",
            "Figure 8.5 Anchorage of links\nTable 3.1 (continued)",
            "Table 4.4\nMinimum cover requirements for durability",
            "Table 3.2 gives the values for lightweight concrete");

        PdfCodeStructure s = PdfClauses.ReadStructure(doc);

        Assert.Equal(
            ["Table 3.1|Strength and deformation characteristics for concrete|0",
             "Table 7.1N|Recommended values of wmax|1",
             "Figure 8.5|Anchorage of links|2",
             "Table 4.4|Minimum cover requirements for durability|3"],
            s.CaptionList.Select(c => $"{c.Key}|{c.Title}|{c.PageIndex}"));
        Assert.Equal(0, s.Captions["Table 3.1"]); // the "(continued)" line over the page doesn't move it
        Assert.False(s.Captions.ContainsKey("Table 3.2")); // a sentence about a table isn't its caption
    }

    [Fact]
    public void Configured_words_find_abbreviated_captions_and_references()
    {
        using var ws = new TempWorkspace();
        using var doc = Load(ws, Pad("Tab. 2.1: Load combinations"));
        var terms = new PdfLinkTerms { TableWords = ["Table", "Tab."] };

        PdfCaption caption = Assert.Single(PdfClauses.ReadStructure(doc, terms).CaptionList);
        Assert.Equal("Table 2.1", caption.Key); // filed under the table kind, whatever the word
        Assert.Equal("Load combinations", caption.Title);
        Assert.Empty(PdfClauses.ReadStructure(doc).CaptionList); // the default words don't know "Tab."
    }

    [Fact]
    public void References_use_the_configured_words_and_cues()
    {
        using var ws = new TempWorkspace();
        using var doc = Load(ws, Pad("values from Tab. 2.1 and Tables 4.4 apply as stated in 6.2 not see 6.3"));
        var map = new Dictionary<string, int> { ["Table 2.1"] = 3, ["Table 4.4"] = 4, ["6.2"] = 5, ["6.3"] = 6 };
        var terms = new PdfLinkTerms { TableWords = ["Table", "Tab."], ClauseCues = ["as stated in"] };

        IReadOnlyList<PdfCrossRef> refs = PdfCrossReferences.Scan(doc, 0, map, terms);

        Assert.Equal(
            ["Table 2.1>3", "Table 4.4>4", "Clause 6.2>5"],
            refs.OrderBy(r => r.Rect.Left).Select(r => $"{r.Label}>{r.TargetPageIndex}"));
        // With the defaults "see 6.3" links and "as stated in 6.2" doesn't; "Tab." isn't a table word.
        IReadOnlyList<PdfCrossRef> defaults = PdfCrossReferences.Scan(doc, 0, map);
        Assert.Equal(["Table 4.4", "Clause 6.3"], defaults.OrderBy(r => r.Rect.Left).Select(r => r.Label));
    }

    [Fact]
    public void A_table_number_must_end_where_the_reference_does()
    {
        using var ws = new TempWorkspace();
        using var doc = Load(ws, Pad("see Table 3.10 for the factors"));
        var map = new Dictionary<string, int> { ["Table 3.1"] = 2, ["Table 3.10"] = 7 };

        PdfCrossRef r = Assert.Single(PdfCrossReferences.Scan(doc, 0, map));
        Assert.Equal(7, r.TargetPageIndex);
    }

    [Fact]
    public void Blank_terms_fall_back_sensibly()
    {
        PdfLinkTerms t = new PdfLinkTerms { ClauseCues = ["  see ", "", "SEE", "in  accordance with"], TableWords = [" "] }.Normalised();
        Assert.Equal(["see", "in accordance with"], t.ClauseCues);
        Assert.Equal(PdfLinkTerms.DefaultTableWords, t.TableWords);
    }

    [Fact]
    public void With_no_clause_cues_only_tables_figures_and_annexes_link()
    {
        using var ws = new TempWorkspace();
        using var doc = Load(ws, Pad("see 6.2 and Table 4.4 and Annex B"));
        var map = new Dictionary<string, int> { ["6.2"] = 5, ["Table 4.4"] = 4, ["B"] = 6 };

        IReadOnlyList<PdfCrossRef> refs = PdfCrossReferences.Scan(doc, 0, map, new PdfLinkTerms { ClauseCues = [] });
        Assert.Equal(["Annex B", "Table 4.4"], refs.Select(r => r.Label).Order());
    }

    [Fact]
    public void Caption_titles_survive_the_clause_cache()
    {
        using var ws = new TempWorkspace();
        string path = TestPdfBuilder.WritePdf(ws.Path("s.pdf"), ["6 Analysis", "two"]);
        var structure = new PdfCodeStructure(
            [new PdfClause { Number = "6", Title = "Analysis", Level = 1, PageIndex = 0 }],
            new Dictionary<string, int> { ["Table 6.1"] = 1 })
        {
            CaptionList = [new PdfCaption("Table", "6.1", "Partial factors", 1)],
        };

        byte[] saved;
        using (var doc = PdfDocument.Load(path))
        {
            doc.SetClauseStructure(structure);
            saved = doc.SaveToBytes();
        }

        File.WriteAllBytes(path, saved);
        using var reopened = PdfDocument.Load(path);
        PdfCaption c = Assert.Single(reopened.CachedClauseStructure!.AllCaptions);
        Assert.Equal(("Table 6.1", "Partial factors", 1), (c.Key, c.Title, c.PageIndex));
    }

    [Fact]
    public void An_older_cache_without_titles_still_lists_its_captions()
    {
        var old = new PdfCodeStructure([], new Dictionary<string, int> { ["Table 6.1"] = 4, ["Figure 2.3"] = 1 });
        Assert.Equal(["Figure 2.3", "Table 6.1"], old.AllCaptions.Select(c => c.Key));
        Assert.All(old.AllCaptions, c => Assert.Equal(string.Empty, c.Title));
    }
}
