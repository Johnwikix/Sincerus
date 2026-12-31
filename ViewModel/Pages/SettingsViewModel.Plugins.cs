using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Windows.System;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public partial class SettingsViewModel
{
    [RelayCommand]
    private async Task OpenPluginsFolderAsync()
    {
        try
        {
            await Task.Run(PluginDirectories.EnsureCreated);
            await Launcher.LaunchFolderPathAsync(PluginDirectories.Root);
        }
        catch (Exception ex)
        {
            App.Services.GetRequiredService<ILogger<SettingsViewModel>>().LogWarning(ex, "Could not open plugin directory");
        }
    }

    internal Task LoadLyricsProvidersAsync()
    {
        if (OnlineLyricsProviders.Count != 0) return Task.CompletedTask;
        return App.Services.GetRequiredService<ApplicationTasks>().RunAsync(async token =>
        {
            var choices = await App.Services.GetRequiredService<LyricsProviderCatalog>().GetOrderedAsync();
            if (token.IsCancellationRequested || OnlineLyricsProviders.Count != 0) return;
            foreach (var (provider, enabled) in choices)
            {
                var name = provider.Id switch
                {
                    "qq-word" => ToolUtils.GetString("OnlineLyricsQQ"),
                    "kugou-word" => ToolUtils.GetString("OnlineLyricsKugou"),
                    "netease-line" => ToolUtils.GetString("OnlineLyricsNetEase"),
                    _ => provider.Name,
                };
                AddLyricsProvider(new(provider.Id, enabled, provider.ManifestHash), name, provider.Host);
            }
        });
    }
}
