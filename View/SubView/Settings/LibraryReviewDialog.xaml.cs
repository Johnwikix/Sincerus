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
        // ContentDialog.Opened 可能早于 Loading。显示前即绑定完整内容和按钮守卫，避免短暂沿用系统默认值。
        Bindings.Initialize();
        PrimaryButtonClick += (_, args) => args.Cancel = !ViewModel.CanApprove;
        SecondaryButtonClick += (_, args) => args.Cancel = !ViewModel.CanRevoke;
        Closed += (_, _) => Bindings.StopTracking();
    }

    private void Page_Click(object sender, RoutedEventArgs args) => ReviewScroll.ChangeView(null, 0, null, true);
}
