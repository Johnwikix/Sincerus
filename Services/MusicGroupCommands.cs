using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services;

internal static class MusicGroupCommands
{
    internal static IAsyncRelayCommand<Music> PlayAlbumCommand { get; } = new AsyncRelayCommand<Music>(
        group => App.Services.GetRequiredService<AlbumViewModel>().PlayAsync(group),
        CanPlay, AsyncRelayCommandOptions.AllowConcurrentExecutions);

    internal static IAsyncRelayCommand<Music> PlayArtistCommand { get; } = new AsyncRelayCommand<Music>(
        group => App.Services.GetRequiredService<ArtistViewModel>().PlayAsync(group),
        CanPlay, AsyncRelayCommandOptions.AllowConcurrentExecutions);

    private static bool CanPlay(Music? group)
        => group is not null && App.Services.GetRequiredService<AppViewModel>().CanStartPlayback;

    internal static void NotifyPlaybackAvailabilityChanged()
    {
        PlayAlbumCommand.NotifyCanExecuteChanged();
        PlayArtistCommand.NotifyCanExecuteChanged();
    }

    internal static ObservableCollection<MenuModel> CreateMenu(Music group, bool isArtist) => isArtist
        ? App.Services.GetRequiredService<ArtistViewModel>().CreateMenu(group)
        : App.Services.GetRequiredService<AlbumViewModel>().CreateMenu(group);

    internal static ObservableCollection<MenuModel> BuildMenu(
        Music group, IEnumerable<Music> songs, Func<UsbSendTarget?, Task> sendToUsb, Action? showProperties = null)
    {
        var selection = songs.ToArray();
        ObservableCollection<MenuModel> options =
        [
            new() { Title = ToolUtils.GetString("MusicActionFavoriteLoaded"), Tag = "AddToFavour", Command = new AsyncRelayCommand(() => MusicCommands.SetFavoritesAsync(selection)) },
            new() { Title = ToolUtils.GetString("MusicActionSaveLoaded"), Tag = "AddToPlayList", Command = new AsyncRelayCommand(() => MusicCommands.SaveToPlaylistAsync(selection)) }
        ];
        if (showProperties is not null)
            options.Add(new() { Title = ToolUtils.GetString("FlyoutPropertiesItem"), Tag = "Property", Command = new RelayCommand(showProperties) });

        ToolUtils.UpdateUsbSendMenu(options, new AsyncRelayCommand<UsbSendTarget>(sendToUsb));
        ToolUtils.UpdateMusicMenuAvailability(options, selection, group);
        MusicCommands.UpdateSaveOptions(options, selection, null, allLoaded: true);
        return options;
    }
}
