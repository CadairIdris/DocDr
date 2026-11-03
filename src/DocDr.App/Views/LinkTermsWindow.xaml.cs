using System.Windows;
using DocDr.App.ViewModels;

namespace DocDr.App.Views;

public partial class LinkTermsWindow : Window
{
    public LinkTermsWindow(LinkTermsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.CloseRequested += Close;
    }
}
