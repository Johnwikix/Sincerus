using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.SubView.Settings
{
    public sealed partial class LyricsSettingsControl : UserControl
    {
        public SettingsViewModel ViewModel { get; }
        private readonly LlmTranslationService _llm;
        public LlmTranslationCardViewModel LlmCard { get; }
        private bool _dialogOpen;
        private long _viewSession;
        private ContentDialog? _activeDialog;

        public LyricsSettingsControl()
        {
            ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
            _llm = App.Services.GetRequiredService<LlmTranslationService>();
            LlmCard = new LlmTranslationCardViewModel(_llm);
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            _llm.SettingsChanged -= OnLlmSettingsChanged;
            _llm.SettingsChanged += OnLlmSettingsChanged;
            LlmCard.Activate();
            await ViewModel.LoadLyricsProvidersAsync();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _viewSession++;
            LlmCard.Deactivate();
            _llm.SettingsChanged -= OnLlmSettingsChanged;
            _activeDialog?.Hide();
        }

        private void OnLlmSettingsChanged(object? sender, EventArgs e)
        {
            long session = _viewSession;
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (IsLoaded && session == _viewSession)
                    _ = LlmCard.RefreshAsync();
            });
        }

        private async void ConfigureLlm_Click(object sender, RoutedEventArgs e)
        {
            if (_dialogOpen || !LlmCard.CanInteract || !IsLoaded || XamlRoot is not { } root) return;
            _dialogOpen = true;
            long session = _viewSession;
            try
            {
                using var vm = new LlmSettingsViewModel(_llm);
                var dialog = new LlmSettingsDialog(vm);
                dialog.UpdateResponsiveBounds(root);
                _activeDialog = dialog;
                await dialog.ShowThemedAsync(root);
            }
            finally
            {
                _activeDialog = null;
                _dialogOpen = false;
                if (IsLoaded && session == _viewSession)
                    await LlmCard.RefreshAsync();
            }
        }

        private void OnPriorityDropDownOpened(object sender, object args)
        {
            var comboBox = (ComboBox)sender;
            // WinUI clears the displayed selection before laying out the open dropdown.
            comboBox.Width = comboBox.ActualWidth;
        }

        private void OnPriorityDropDownClosed(object sender, object args)
        {
            ((ComboBox)sender).ClearValue(WidthProperty);
        }
    }
}
