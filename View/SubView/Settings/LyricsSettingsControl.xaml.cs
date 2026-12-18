using System;
using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.SubView.Settings
{
    public sealed partial class LyricsSettingsControl : UserControl
    {
        public SettingsViewModel ViewModel { get; }

        public LyricsSettingsControl()
        {
            InitializeComponent();
            ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
            DataContext = this;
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
