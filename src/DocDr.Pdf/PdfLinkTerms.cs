using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace DocDr.Pdf;

/// <summary>
/// The words design-code navigation looks for. <see cref="ClauseCues"/> are what turn a bare clause
/// number into a link ("see 6.2.5", "in accordance with 8.3.1"); <see cref="TableWords"/> and
/// <see cref="FigureWords"/> name tables and figures, both in their captions ("Table 3.1 — …") and in
/// references to them ("given in Tab. 3.1"). Matching ignores case. A figure reference written
/// "Fig. 8.5" resolves to the caption printed "Figure 8.5": every word in a list means the same kind.
/// </summary>
public sealed record PdfLinkTerms
{
    public static readonly IReadOnlyList<string> DefaultClauseCues =
        ["see", "according to", "in accordance with", "given in", "specified in", "defined in", "as per", "refer to", "clause"];

    public static readonly IReadOnlyList<string> DefaultTableWords = ["Table"];

    public static readonly IReadOnlyList<string> DefaultFigureWords = ["Figure", "Fig."];

    public static readonly PdfLinkTerms Default = new();

    public IReadOnlyList<string> ClauseCues { get; init; } = DefaultClauseCues;

    public IReadOnlyList<string> TableWords { get; init; } = DefaultTableWords;

    public IReadOnlyList<string> FigureWords { get; init; } = DefaultFigureWords;

    /// <summary>Blank entries trimmed out; an emptied table / figure list falls back to its default
    /// (with no word for them, tables and figures could never be found at all).</summary>
    public PdfLinkTerms Normalised() => new()
    {
        ClauseCues = Clean(ClauseCues),
        TableWords = Clean(TableWords) is { Count: > 0 } t ? t : DefaultTableWords,
        FigureWords = Clean(FigureWords) is { Count: > 0 } f ? f : DefaultFigureWords,
    };

    private static List<string> Clean(IEnumerable<string>? words) =>
        [.. (words ?? []).Select(w => Regex.Replace(w ?? string.Empty, @"\s+", " ").Trim()).Where(w => w.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Same lists, ignoring order and case — used as the regex cache key.</summary>
    internal string Signature => string.Join("\u0001", new[] { ClauseCues, TableWords, FigureWords }
        .Select(l => string.Join("\u0002", l.Select(w => w.ToLowerInvariant()).Order(StringComparer.Ordinal))));

    // --- Compiled patterns ----------------------------------------------------------------------

    /// <summary>A table / figure number: "3.1", "A.3", "NA.2", "8.3a", EN 1992's "7.1N".</summary>
    internal const string CaptionNumber = @"[A-Z]{0,2}\.?\d{1,2}(?:\.\d{1,3})?[a-z]?N?";

    private static readonly ConcurrentDictionary<string, Patterns> Cache = new(StringComparer.Ordinal);

    internal Patterns Compiled => Cache.GetOrAdd(Signature, _ => new Patterns(Normalised()));

    internal sealed class Patterns
    {
        public Patterns(PdfLinkTerms terms)
        {
            Terms = terms;
            string cues = Alternation(terms.ClauseCues);
            // A cue, then a dotted clause number and an optional paragraph "(3)". With no cues at all,
            // clause references are off (a pattern that never matches).
            ClauseRef = cues.Length == 0
                ? new Regex("(?!)")
                : new Regex(
                    $@"(?<![\p{{L}}\d])(?i:{cues})\s+(\d{{1,2}}(?:\.\d{{1,3}}){{1,4}})(?:\s*\(\d{{1,3}}\))?",
                    RegexOptions.CultureInvariant);

            string words = Alternation([.. terms.TableWords, .. terms.FigureWords]);
            // "Table 3.1", "Tables 3.1", "Fig. 8.5" — the number must end there ("Table 3.10" isn't 3.1).
            CaptionRef = new Regex(
                $@"(?<![\p{{L}}\d])(?<w>(?i:{words}))(?:s)?\s*(?<n>{CaptionNumber})(?![\d.]\d)(?![A-Za-z])",
                RegexOptions.CultureInvariant);

            // A caption line: the word and number, then a dash / colon and a title, or straight into
            // a capital-led title ("Table 3.1 Strength classes" — but not "Table 3.1 gives …").
            CaptionLine = new Regex(
                $@"^(?<w>(?i:{words}))\s*(?<n>{CaptionNumber})(?!\.?\d)(?:\s*[-‐‒–—:]\s*(?<t>.*)|\s+(?<t>[\p{{Lu}}(].*)|\s*)$",
                RegexOptions.CultureInvariant);
        }

        public PdfLinkTerms Terms { get; }

        public Regex ClauseRef { get; }

        public Regex CaptionRef { get; }

        public Regex CaptionLine { get; }

        /// <summary>"Tab." → "Table", "fig" → "Figure": the kind a matched word names.</summary>
        public string KindOf(string word)
        {
            string w = word.Trim();
            return Terms.TableWords.Any(t => string.Equals(t, w, StringComparison.OrdinalIgnoreCase)) ? "Table"
                : Terms.FigureWords.Any(f => string.Equals(f, w, StringComparison.OrdinalIgnoreCase)) ? "Figure"
                : Terms.TableWords.Any(t => w.StartsWith(t.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)) ? "Table"
                : "Figure";
        }

        /// <summary>Longest first, so "in accordance with" wins over "in"; each escaped, with inner
        /// spaces matching any whitespace (a line break inside "according to").</summary>
        private static string Alternation(IEnumerable<string> words) =>
            string.Join("|", words.OrderByDescending(w => w.Length)
                .Select(w => Regex.Escape(w).Replace(@"\ ", @"\s+", StringComparison.Ordinal)));
    }
}
