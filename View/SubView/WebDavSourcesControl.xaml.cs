using Microsoft.Extensions.DependencyInjection;
using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View.SubView;

public sealed partial class WebDavSourcesControl : UserControl
{
    private bool _editing;
    public WebDavSourcesViewModel ViewModel { get; }
    public WebDavSourcesControl()
    {
        ViewModel = App.Services.GetRequiredService<WebDavSourcesViewModel>();
        InitializeComponent();
        Loaded += async (_, _) => await ViewModel.LoadAsync();
    }
    public Task ShowAddAsync(RemoteSourceKind kind) => EditAsync(null, kind, null);
    public Task ShowAddPluginAsync(string providerId) => EditAsync(null, RemoteSourceKind.Plugin, providerId);
    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is WebDavSourceItem item)
            await EditAsync(item.Source, item.Source.Kind, item.Source.EffectiveProviderId);
    }
    private async void OpenSourcePluginsFolder_Click(object sender, RoutedEventArgs e)
    {
        await App.Services.GetRequiredService<MusicSourcePluginService>().OpenPluginsFolderAsync();
    }
    private async Task EditAsync(WebDavSource? source, RemoteSourceKind kind, string? providerId)
    {
        if (_editing) return;
        _editing = true;
        try
        {
            using var form = new WebDavConnectionViewModel(App.Services.GetRequiredService<WebDavTransport>(),
                App.Services.GetRequiredService<WebDavLibraryService>(), source, kind, providerId);
            await new WebDavConnectionDialog(form, ViewModel.TryQueueSourceSave, ViewModel.TryQueuePluginSourceSave)
                .ShowThemedAsync(XamlRoot);
        }
        finally { _editing = false; }
    }
}
