using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Controls;

namespace WinUIMusicPlayer.View.SubView.Settings
{
    public sealed partial class GeneralSettingsControl : UserControl
    {
        public SettingsViewModel ViewModel { get; }
        public LibraryAccessViewModel LibraryAccess { get; }
        public PlaybackTransitionsViewModel PlaybackTransitions { get; }

        private async void ReviewSelected_Click(object sender, RoutedEventArgs args) =>
            await LibraryAccess.ReviewSelectedAsync(ShowReviewAsync);

        private async void ReviewRefresh_Click(object sender, RoutedEventArgs args) =>
            await LibraryAccess.RefreshReviewableBatchesAsync();

        private async Task<bool?> ShowReviewAsync(LibraryReviewViewModel viewModel)
        {
            var dialog = new LibraryReviewDialog(viewModel) { XamlRoot = XamlRoot };
            return (await dialog.ShowAsync()) switch
            {
                ContentDialogResult.Primary => true,
                ContentDialogResult.Secondary => false,
                _ => null
            };
        }

        public GeneralSettingsControl()
        {
            LibraryAccess = App.Services.GetRequiredService<LibraryAccessViewModel>();
            InitializeComponent();
            WinUIMusicPlayer.Services.UiLayoutDiagnostics.Track(this);
            ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
            PlaybackTransitions = App.Services.GetRequiredService<PlaybackTransitionsViewModel>();
            DataContext = this;
        }
    }
}
