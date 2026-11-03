using System.Text.RegularExpressions;

namespace DocDr.Pdf;

/// <summary>A detected clause / section heading in a design code or standard.</summary>
public sealed class PdfClause
{
    public required string Number { get; init; }

    public required string Title { get; init; }

    /// <summary>Nesting depth, 1 for a top-level clause.</summary>
    public int Level { get; init; }

    /// <summary>Zero-based page the heading is on.</summary>
    public int PageIndex { get; init; }

    public IReadOnlyList<PdfClause> Children { get; init; } = [];

    /// <summary>True for a bare annex letter ("B", "NA") — displayed as "Annex B".</summary>
    private bool IsAnnexRoot =>
        Number.Length is 1 or 2 && Number.All(char.IsAsciiLetterUpper);

    /// <summary>"6.4.3  Design of connections" — number + title.</summary>
    public string Display
    {
        get
        {
            string number = IsAnnexRoot ? (Number == "NA" ? "National Annex" : $"Annex {Number}") : Number;
            return string.IsNullOrEmpty(Title) ? number : $"{number}  {Title}";
        }
    }
}

/// <summary>
/// The navigable structure of a design code: the clause tree plus a <c>"Figure 8.5"</c> /
/// <c>"Table 4.3"</c> → page map built from caption lines, for resolving figure / table references.
/// </summary>
public sealed record PdfCodeStructure(
    IReadOnlyList<PdfClause> Clauses,
    IReadOnlyDictionary<string, int> Captions)
{
    public static readonly PdfCodeStructure Empty =
        new([], new Dictionary<string, int>());

    /// <summary>Every table and figure caption found, in page order, with its title. Empty in a
    /// structure cached by an older DocDr (only <see cref="Captions"/> was kept) — see
    /// <see cref="AllCaptions"/>.</summary>
    public IReadOnlyList<PdfCaption> CaptionList { get; init; } = [];

    /// <summary><see cref="CaptionList"/>, or, for an older cache, one title-less entry per
    /// <see cref="Captions"/> key.</summary>
    public IReadOnlyList<PdfCaption> AllCaptions =>
        CaptionList.Count > 0 || Captions.Count == 0 ? CaptionList
        : [.. Captions.Select(kv => PdfCaption.FromKey(kv.Key, kv.Value)).OfType<PdfCaption>().OrderBy(c => c.PageIndex)];
}

/// <summary>A table or figure caption: "Table 3.1 — Strength and deformation characteristics".</summary>
/// <param name="Kind">"Table" or "Figure" (whatever word the document used for it).</param>
/// <param name="Number">"3.1", "A.2", "7.1N".</param>
public sealed record PdfCaption(string Kind, string Number, string Title, int PageIndex)
{
    /// <summary>"Table 3.1" — the key references resolve against.</summary>
    public string Key => $"{Kind} {Number}";

    internal static PdfCaption? FromKey(string key, int page)
    {
        int space = key.IndexOf(' ', StringComparison.Ordinal);
        return space > 0 ? new PdfCaption(key[..space], key[(space + 1)..], string.Empty, page) : null;
    }
}

/// <summary>
/// Best-effort clause-heading detection for standards / design codes, tuned for the dotted-decimal
/// numbering used by the Eurocodes and BS EN / ISO (e.g. <c>6.4.3</c>, <c>A.2.1</c>). Works off
/// PDFium's reading-order page text (<see cref="PdfTextExtractor.GetPageText"/>), which is reliable
/// even on files whose per-character extraction is noisy. Heuristic — see the Stage 8 spec notes;
/// letter-section schemes (AISC <c>D1.2a</c>) are not covered. The same page pass also collects
/// figure / table caption lines (<see cref="ReadStructure"/>).
/// </summary>
public static partial class PdfClauses
{
    /// <summary>More heading matches than this on one page means it's a contents / index page.</summary>
    private const int MaxHeadingsPerPage = 12;

    // "6", "6.4", "6.4.3.2" then whitespace then a capital-led title.
    [GeneratedRegex(@"^(\d{1,2}(?:\.\d{1,3}){0,5})\s+(\p{Lu}[^\n]{1,120}?)\s*$")]
    private static partial Regex NumericHeading();

    // Annex clauses: "Annex A", "Annex NA", "A.1", "B.2.3", "NA.2.5", "ZA.1".
    [GeneratedRegex(@"^(?:(?<a>Annex\s+(?<al>N\.?A\.?|Z?[A-Z]))\s*$|(?<b>(?:N\.?A\.?|Z?[A-Z])(?:\.\d{1,3}){1,4})\s+(?<t>\p{Lu}[^\n]{1,120}?))\s*$")]
    private static partial Regex AnnexHeading();

    // Obvious running header / footer / boilerplate lines.
    [GeneratedRegex(@"^(?:EN\s|BS\s|ISO\s|prEN\s|Sect\.|Page\s|©|Copyright|Provided by|Licensee|No reproduction|Not for Resale|American Institute)")]
    private static partial Regex NoiseLine();

    // A table-of-contents / list-of-figures entry: "... dotted leader ... 123".
    [GeneratedRegex(@"\.\s?\.\s?\.\s?\.|\.{2,}\s*\d{1,4}\s*$")]
    private static partial Regex TocLeader();

    // A "title" that is really running body text that merely starts with a number.
    [GeneratedRegex(@"(?::| according to | in accordance with | as given in | as defined in | as specified in | shall | should | may be | is the | are the | of the )")]
    private static partial Regex SentenceLike();

    public static IReadOnlyList<PdfClause> Read(PdfDocument document, CancellationToken cancellationToken = default) =>
        ReadStructure(document, cancellationToken).Clauses;

    /// <summary>The clause tree and the figure / table caption map, from one pass over the page text.</summary>
    public static PdfCodeStructure ReadStructure(PdfDocument document, CancellationToken cancellationToken = default) =>
        ReadStructure(document, PdfLinkTerms.Default, cancellationToken);

    /// <summary>As <see cref="ReadStructure(PdfDocument, CancellationToken)"/>, recognising captions by
    /// <paramref name="terms"/>' table and figure words.</summary>
    public static PdfCodeStructure ReadStructure(PdfDocument document, PdfLinkTerms terms, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(terms);
        PdfLinkTerms.Patterns patterns = terms.Compiled;

        var flat = new List<PdfClause>();
        var captions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var captionList = new List<PdfCaption>();
        for (int page = 0; page < document.PageCount; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text;
            try
            {
                text = PdfTextExtractor.GetPageText(document, page);
            }
            catch (PdfException)
            {
                continue;
            }

            string[] lines = text.ReplaceLineEndings("\n").Split('\n');

            // A contents / list-of-tables page: entries wrap, so leaders don't always sit on the
            // heading's own line — skip the whole page rather than trust individual lines.
            if (lines.Count(l => TocLeader().IsMatch(l)) >= 5)
            {
                continue;
            }

            // NoiseLine + TocLeader + the structural checks carry the filtering — no positional skip
            // (a heading can be the first or last line on its page).
            var onThisPage = new List<PdfClause>();
            for (int li = 0; li < lines.Length; li++)
            {
                string line = lines[li].Trim();
                if (line.Length < 3 || line.Length > 150 || NoiseLine().IsMatch(line) || TocLeader().IsMatch(line))
                {
                    continue;
                }

                if (TryCaption(patterns, line, lines, li, page) is { } caption)
                {
                    // First sighting wins — the caption comes before any later "see Figure 8.5"
                    // (and before a "Table 3.1 (continued)" over the page).
                    if (captions.TryAdd(caption.Key, page))
                    {
                        captionList.Add(caption);
                    }

                    continue;
                }

                if (TryHeading(line, page) is { } clause)
                {
                    onThisPage.Add(clause);
                }
            }

            // A real body page carries a handful of headings; a contents / index / list-of-tables
            // page that dodged the leader check carries dozens — drop the whole page so its entries
            // don't win the first-sighting race against the actual clause bodies later on.
            if (onThisPage.Count <= MaxHeadingsPerPage)
            {
                flat.AddRange(onThisPage);
            }
        }

        return new PdfCodeStructure(BuildTree(Deduplicate(flat)), captions) { CaptionList = captionList };
    }

    /// <summary>
    /// A caption line: "Table 3.1 — Strength classes", "Figure 8.5: Anchorage", "Table 7.1N Recommended
    /// values" (no dash, but a capital-led title, not a sentence), or a bare "Table 3.1" whose title is
    /// the next line.
    /// </summary>
    private static PdfCaption? TryCaption(PdfLinkTerms.Patterns patterns, string line, string[] lines, int index, int page)
    {
        if (patterns.CaptionLine.Match(line) is not { Success: true } m)
        {
            return null;
        }

        string title = CollapseWhitespace(m.Groups["t"].Value);
        ReadOnlySpan<char> afterNumber = line.AsSpan(m.Groups["n"].Index + m.Groups["n"].Length).TrimStart();
        bool dashed = afterNumber.Length > 0 && "-‐‒–—:".Contains(afterNumber[0]);

        // "Table 3.1 gives …" is already out (the title must start with a capital); a capital-led
        // title that still reads like a sentence ("Table 3.1 The values shall be …") is prose,
        // unless the document set it off with a dash.
        if (!dashed && title.Length > 0 && SentenceLike().IsMatch($" {title} "))
        {
            return null;
        }

        if (title.Length == 0)
        {
            // The title may follow on its own line ("Table 3.1" / "Strength classes for concrete").
            for (int k = index + 1; k < lines.Length && k <= index + 2; k++)
            {
                string next = CollapseWhitespace(lines[k]);
                if (next.Length == 0)
                {
                    continue;
                }

                if (next.Length <= 120 && char.IsUpper(next[0]) && !patterns.CaptionLine.IsMatch(next)
                    && NumericHeading().Match(next) is not { Success: true } && !next.EndsWith('.'))
                {
                    title = next;
                }

                break;
            }
        }

        if (title.StartsWith("(continued", StringComparison.OrdinalIgnoreCase))
        {
            title = string.Empty;
        }

        return new PdfCaption(patterns.KindOf(m.Groups["w"].Value), m.Groups["n"].Value, title, page);
    }

    private static PdfClause? TryHeading(string line, int page)
    {
        Match m = NumericHeading().Match(line);
        string number, title;

        if (m.Success)
        {
            number = m.Groups[1].Value;
            title = CollapseWhitespace(m.Groups[2].Value);
            if (int.TryParse(number.Split('.')[0], out int top) && top > 30)
            {
                return null; // "318 Section 21.9.6" and the like
            }

            // A no-dot number ("13 Precast concrete elements") is only a chapter heading if the
            // title reads like one — several Title-Case words, not a fragment of a sentence.
            if (!number.Contains('.') && !LooksLikeChapterTitle(title))
            {
                return null;
            }
        }
        else
        {
            m = AnnexHeading().Match(line);
            if (!m.Success)
            {
                return null;
            }

            if (m.Groups["a"].Success)
            {
                number = NormaliseAnnexLetter(m.Groups["al"].Value);
                title = string.Empty;
            }
            else
            {
                string[] seg = m.Groups["b"].Value.Split('.');
                number = string.Join('.', new[] { NormaliseAnnexLetter(seg[0]) }.Concat(seg[1..]));
                title = CollapseWhitespace(m.Groups["t"].Value);
            }
        }

        if (title.Length > 0 && (SentenceLike().IsMatch($" {title} ") || (title.EndsWith('.') && title.Length > 25)))
        {
            return null;
        }

        return new PdfClause
        {
            Number = number,
            Title = title,
            Level = number.Count(c => c == '.') + 1,
            PageIndex = page,
        };
    }

    private static readonly string[] DanglingWords =
        ["or", "and", "to", "the", "of", "a", "an", "in", "with", "for", "as", "by", "on"];

    private static readonly string[] SentenceStarters = ["For", "Where", "When", "If", "This", "The", "These", "It"];

    private static bool LooksLikeChapterTitle(string title)
    {
        if (title.Length < 4 || title.EndsWith('.') || title.Any(char.IsDigit))
        {
            return false;
        }

        if (title.Count(c => c == '(') != title.Count(c => c == ')'))
        {
            return false; // truncated table cell: "... (including uneven blin"
        }

        string[] words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is < 1 or > 12)
        {
            return false;
        }

        if (DanglingWords.Contains(words[^1], StringComparer.OrdinalIgnoreCase) ||
            SentenceStarters.Contains(words[0]))
        {
            return false; // a fragment of running text, not a heading
        }

        return true;
    }

    private static string NormaliseAnnexLetter(string s) => s.Replace(".", string.Empty).ToUpperInvariant();

    /// <summary>First sighting of each clause number wins (headings recur in running headers).</summary>
    private static List<PdfClause> Deduplicate(List<PdfClause> flat)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<PdfClause>();
        foreach (PdfClause c in flat)
        {
            if (seen.Add(c.Number))
            {
                result.Add(c);
            }
        }

        return result;
    }

    private static IReadOnlyList<PdfClause> BuildTree(List<PdfClause> detected)
    {
        // Synthesise any missing prefix ancestors so the tree is well formed
        // (e.g. we saw 9.1 but never a bare "9").
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var nodes = new List<PdfClause>();

        void Upsert(PdfClause c)
        {
            if (index.TryGetValue(c.Number, out int at))
            {
                // Fill a synthesised (title-less) node from a real sighting — but only one at or
                // near its first subclause's page, so a stray caption further in doesn't hijack it.
                if (nodes[at].Title.Length == 0 && c.Title.Length > 0 && c.PageIndex <= nodes[at].PageIndex + 1)
                {
                    nodes[at] = c;
                }
            }
            else
            {
                index[c.Number] = nodes.Count;
                nodes.Add(c);
            }
        }

        foreach (PdfClause c in detected)
        {
            if (c.Number.Contains('.'))
            {
                string[] parts = c.Number.Split('.');
                for (int n = 1; n < parts.Length; n++)
                {
                    string prefix = string.Join('.', parts[..n]);
                    if (!index.ContainsKey(prefix))
                    {
                        Upsert(new PdfClause { Number = prefix, Title = string.Empty, Level = n, PageIndex = c.PageIndex });
                    }
                }
            }

            Upsert(c);
        }

        var kids = nodes.ToDictionary(c => c.Number, _ => new List<PdfClause>(), StringComparer.OrdinalIgnoreCase);
        var roots = new List<PdfClause>();

        foreach (PdfClause c in nodes)
        {
            string? parent = ParentNumber(c.Number);
            if (parent is not null && kids.ContainsKey(parent))
            {
                kids[parent].Add(c);
            }
            else
            {
                roots.Add(c);
            }
        }

        PdfClause Attach(PdfClause c) => new()
        {
            Number = c.Number, Title = c.Title, Level = c.Level, PageIndex = c.PageIndex,
            Children = kids[c.Number].OrderBy(k => k, ClauseOrder.Instance).Select(Attach).ToArray(),
        };

        return roots.OrderBy(r => r, RootOrder.Instance).Select(Attach).ToArray();
    }

    private static string? ParentNumber(string number)
    {
        int dot = number.LastIndexOf('.');
        return dot > 0 ? number[..dot] : null;
    }

    private static string CollapseWhitespace(string s) => WhitespaceRun().Replace(s, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();

    /// <summary>Orders siblings by their last numeric/alpha segment (1.2 before 1.10, A before B).</summary>
    private sealed class ClauseOrder : IComparer<PdfClause>
    {
        public static readonly ClauseOrder Instance = new();

        public int Compare(PdfClause? x, PdfClause? y)
        {
            string sx = LastSegment(x!.Number);
            string sy = LastSegment(y!.Number);
            if (int.TryParse(sx, out int nx) && int.TryParse(sy, out int ny))
            {
                return nx.CompareTo(ny);
            }

            return string.CompareOrdinal(sx, sy);
        }

        private static string LastSegment(string number)
        {
            int dot = number.LastIndexOf('.');
            return dot >= 0 ? number[(dot + 1)..] : number;
        }
    }

    /// <summary>Numeric chapters (0, 1, 2 …) first, in order; then annex letters (A, B, NA …).</summary>
    private sealed class RootOrder : IComparer<PdfClause>
    {
        public static readonly RootOrder Instance = new();

        public int Compare(PdfClause? x, PdfClause? y)
        {
            (int rank, int num, string txt) Key(PdfClause c) =>
                int.TryParse(c.Number, out int n) ? (0, n, string.Empty) : (1, 0, c.Number);

            (int rank, int num, string txt) kx = Key(x!), ky = Key(y!);
            int r = kx.rank.CompareTo(ky.rank);
            if (r != 0)
            {
                return r;
            }

            return kx.rank == 0 ? kx.num.CompareTo(ky.num) : string.CompareOrdinal(kx.txt, ky.txt);
        }
    }
}
