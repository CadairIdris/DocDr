using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DocDr.Pdf;

namespace DocDr.App.ViewModels;

/// <summary>The "Link terms" dialog: one word or phrase per line for each list.</summary>
public sealed partial class LinkTermsViewModel : ObservableObject
{
    public LinkTermsViewModel(PdfLinkTerms current)
    {
        Show(current);
    }

    /// <summary>Set when the user saves; the dialog closes.</summary>
    public PdfLinkTerms? Result { get; private set; }

    public event Action? CloseRequested;

    [ObservableProperty]
    private string _clauseCues = string.Empty;

    [ObservableProperty]
    private string _tableWords = string.Empty;

    [ObservableProperty]
    private string _figureWords = string.Empty;

    [RelayCommand]
    private void RestoreDefaults() => Show(PdfLinkTerms.Default);

    [RelayCommand]
    private void Save()
    {
        Result = new PdfLinkTerms
        {
            ClauseCues = Lines(ClauseCues),
            TableWords = Lines(TableWords),
            FigureWords = Lines(FigureWords),
        }.Normalised();
        CloseRequested?.Invoke();
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke();

    private void Show(PdfLinkTerms terms)
    {
        ClauseCues = string.Join(Environment.NewLine, terms.ClauseCues);
        TableWords = string.Join(Environment.NewLine, terms.TableWords);
        FigureWords = string.Join(Environment.NewLine, terms.FigureWords);
    }

    internal static List<string> Lines(string text) =>
        [.. text.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)];
}
