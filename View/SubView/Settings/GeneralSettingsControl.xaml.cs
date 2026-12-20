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

        private async void OpenAliases_Click(object sender, RoutedEventArgs args) =>
            await LibraryAccess.OpenExecutionAliasesSettingsAsync();

        private async void OpenSkillFolder_Click(object sender, RoutedEventArgs args) =>
            await LibraryAccess.OpenBundledSkillFolderAsync();

        private void CopyInstallPrompt_Click(object sender, RoutedEventArgs args) =>
            LibraryAccess.CopyInstallSkillPrompt();

        private void CopyMcp_Click(object sender, RoutedEventArgs args) =>
            LibraryAccess.CopyMcpConfig();

        private void CopyPrompt_Click(object sender, RoutedEventArgs args)
        {
            if (sender is FrameworkElement { Tag: string key })
                LibraryAccess.CopyPrompt(key);
        }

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

        private Window? _observedWindow;

        private void OnLoaded(object sender, RoutedEventArgs args)
        {
            LibraryAccess.RefreshOnboardingStatus();
            if (LibraryAccess.Access >= 2) _ = LibraryAccess.RefreshReviewableBatchesAsync();
            if (_observedWindow is null && App.MainWindow is { } window)
            {
                _observedWindow = window;
                _observedWindow.Activated += OnWindowActivated;
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs args)
        {
            if (_observedWindow is not null)
            {
                _observedWindow.Activated -= OnWindowActivated;
                _observedWindow = null;
            }
        }

        private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
                LibraryAccess.RefreshOnboardingStatus();
        }

        public GeneralSettingsControl()
        {
            LibraryAccess = App.Services.GetRequiredService<LibraryAccessViewModel>();
            LibraryAccess.InitializeOnboarding();
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            WinUIMusicPlayer.Services.UiLayoutDiagnostics.Track(this);
            ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
            PlaybackTransitions = App.Services.GetRequiredService<PlaybackTransitionsViewModel>();
            DataContext = this;
        }
    }
}
