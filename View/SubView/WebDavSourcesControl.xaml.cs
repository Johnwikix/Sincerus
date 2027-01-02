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
        var library = App.Services.GetRequiredService<WebDavLibraryService>();
        _editing = true;
        try
        {
            var savedKeys = source is { IsPlugin: true } ? await library.GetSavedPluginSecretKeysAsync(source) : null;
            var linked = source is { IsPlugin: true } && library.GetProviderDescriptor(source)?.CatalogMode ==
                WinUIMusicPlayer.Services.RemoteSources.SourceCatalogMode.OnDemand &&
                await App.Services.GetRequiredService<MusicDatabaseService>().HasOnlineItemsAsync(source.Id);
            if (!IsLoaded || library.StoppingToken.IsCancellationRequested) return;
            using var form = new WebDavConnectionViewModel(App.Services.GetRequiredService<WebDavTransport>(),
                library, source, kind, providerId, savedKeys, linked);
            await new WebDavConnectionDialog(form, ViewModel.TryQueueSourceSave, ViewModel.TryQueuePluginSourceSave)
                .ShowThemedAsync(XamlRoot);
        }
        catch (OperationCanceledException) when (!IsLoaded || library.StoppingToken.IsCancellationRequested) { }
        finally { _editing = false; }
    }
}
