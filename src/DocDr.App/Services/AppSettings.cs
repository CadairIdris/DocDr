using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using DocDr.Pdf;

namespace DocDr.App.Services;

/// <summary>Small persisted user preferences at %APPDATA%\DocDr\settings.json.</summary>
public sealed class AppSettings
{
    /// <summary>How many recent files to keep.</summary>
    public const int MaxRecentFiles = 12;

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DocDr", "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>Last page size picked in the New-document dialog ("A4", "A3", … or "Custom").</summary>
    public string LastPageSize { get; set; } = "A4";

    /// <summary>Last custom page size (mm) entered in the New-document dialog.</summary>
    public double LastCustomWidthMm { get; set; } = 210;

    public double LastCustomHeightMm { get; set; } = 297;

    public bool LastPageLandscape { get; set; }

    /// <summary>The user's last-picked custom annotation colour (ARGB), for the "Custom" swatch.</summary>
    public uint LastCustomColor { get; set; } = 0xFF3F51B5;

    /// <summary>Absolute paths of recently opened documents, most recent first.</summary>
    public List<string> RecentFiles { get; set; } = [];

    /// <summary>Last folder picked in "Find in files".</summary>
    public string? LastFindInFilesFolder { get; set; }

    public bool LastFindInFilesMatchCase { get; set; }

    public bool LastFindInFilesSubfolders { get; set; } = true;

    /// <summary>Words that turn a clause number into a link ("see", "in accordance with" …); null = the defaults.</summary>
    public List<string>? LinkClauseCues { get; set; }

    /// <summary>Words that name a table, in captions and references ("Table", "Tab."); null = the defaults.</summary>
    public List<string>? LinkTableWords { get; set; }

    /// <summary>Words that name a figure ("Figure", "Fig."); null = the defaults.</summary>
    public List<string>? LinkFigureWords { get; set; }

    public PdfLinkTerms GetLinkTerms() => new PdfLinkTerms
    {
        ClauseCues = LinkClauseCues ?? [.. PdfLinkTerms.DefaultClauseCues],
        TableWords = LinkTableWords ?? [.. PdfLinkTerms.DefaultTableWords],
        FigureWords = LinkFigureWords ?? [.. PdfLinkTerms.DefaultFigureWords],
    }.Normalised();

    public void SetLinkTerms(PdfLinkTerms terms)
    {
        PdfLinkTerms t = terms.Normalised();
        LinkClauseCues = [.. t.ClauseCues];
        LinkTableWords = [.. t.TableWords];
        LinkFigureWords = [.. t.FigureWords];
    }

    /// <summary>How many documents' last view to remember.</summary>
    public const int MaxViewStates = 200;

    /// <summary>Where each document was left, keyed by its full path (case-insensitive).</summary>
    public Dictionary<string, DocumentViewState> ViewStates { get; set; } = [];

    public DocumentViewState? GetViewState(string path) =>
        ViewStates.TryGetValue(ViewKey(path), out DocumentViewState? state) ? state : null;

    /// <summary>Remember <paramref name="state"/> for <paramref name="path"/>, forgetting the
    /// longest-unseen documents beyond <see cref="MaxViewStates"/>.</summary>
    public void RememberView(string path, DocumentViewState state)
    {
        // Strictly increasing, so "longest unseen" is well defined even for saves in the same tick.
        DateTime now = DateTime.UtcNow;
        DateTime latest = ViewStates.Count == 0 ? DateTime.MinValue : ViewStates.Values.Max(v => v.SavedUtc);
        ViewStates[ViewKey(path)] = state with { SavedUtc = now > latest ? now : latest.AddTicks(1) };
        if (ViewStates.Count > MaxViewStates)
        {
            foreach (string stale in ViewStates.OrderByDescending(kv => kv.Value.SavedUtc).Skip(MaxViewStates).Select(kv => kv.Key).ToList())
            {
                ViewStates.Remove(stale);
            }
        }
    }

    private static string ViewKey(string path)
    {
        try
        {
            return Path.GetFullPath(path).ToUpperInvariant();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.ToUpperInvariant();
        }
    }

    /// <summary>Move <paramref name="path"/> to the front of the recent list (deduped, capped).</summary>
    public void PushRecentFile(string path)
    {
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > MaxRecentFiles)
        {
            RecentFiles.RemoveRange(MaxRecentFiles, RecentFiles.Count - MaxRecentFiles);
        }
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOptions) ?? new AppSettings();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // fall through to defaults
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }
}
