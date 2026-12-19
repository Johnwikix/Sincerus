using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.SubView.Settings;

public sealed partial class LibraryReviewDialog : ContentDialog
{
    public LibraryReviewViewModel ViewModel { get; }

    internal LibraryReviewDialog(LibraryReviewViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    private void Page_Click(object sender, RoutedEventArgs args) => ReviewScroll.ChangeView(null, 0, null, true);
}
