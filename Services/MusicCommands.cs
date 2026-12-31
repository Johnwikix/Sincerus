using AnimatedWin2dControls.Messages;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services
{
    public static class MusicCommands
    {
        // 协调器用选曲代次取消旧请求；不能让共享命令在网络探活期间禁用所有歌曲行。
        public static IAsyncRelayCommand<Music> PlayCommand { get; } = new AsyncRelayCommand<Music>(PlayAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        public static IAsyncRelayCommand<Music> UpdateFavouriteCommand { get; } = new AsyncRelayCommand<Music>(
            ToggleFavoriteAsync, CanEditFavorite, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        public static IAsyncRelayCommand<Music> AddToFavouriteCommand { get; } = new AsyncRelayCommand<Music>(
            music => CanEditFavorite(music) ? SetFavoritesAsync(new[] { music! }) : Task.CompletedTask,
            CanEditFavorite, AsyncRelayCommandOptions.AllowConcurrentExecutions);

        public static IAsyncRelayCommand<Music> DownloadCommand { get; } = new AsyncRelayCommand<Music>(
            DownloadAsync, MusicDownloadService.IsCandidate);

        internal static Task DownloadAsync(Music? music) =>
            music is not null && MusicDownloadService.IsCandidate(music)
                ? App.Services.GetService<MusicDownloadService>()?.ShowAsync(music) ?? Task.CompletedTask
                : Task.CompletedTask;

        // Kept for queue bindings. Persisting a playlist always goes through SaveToPlaylistAsync.
        public static IRelayCommand<Music> AddToPlayListCommand { get; } = new RelayCommand<Music>(AddToCurrentPlayList);
        /// <summary>按歌单关系身份播放，区分同曲多个位置。</summary>
        public static IAsyncRelayCommand<PlayListMusicItem> PlayPlaylistEntryCommand { get; } = new AsyncRelayCommand<PlayListMusicItem>(
            item => item is null ? Task.CompletedTask : PlayPlaylistEntryAsync(item),
            item => item is { IsUnavailable: false }, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        // 本地曲目的资源管理器定位入口；远程曲目由行按钮 IsEnabled=CanEditFile 与右键菜单置灰拦截。
        public static IRelayCommand<Music> OpenSourceCommand { get; } = new RelayCommand<Music>(OpenSource);

        public static IAsyncRelayCommand<MusicDetailsRequest> DetailsPlayCommand { get; } = new AsyncRelayCommand<MusicDetailsRequest>(
            PlayDetailsAsync,
            _ => App.Services.GetRequiredService<AppViewModel>().CanStartPlayback,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);

        private static Task PlayAsync(Music? music)
            => music is null ? Task.CompletedTask : PlayFromPageAsync(music, AppData.CurrentPage);

        private static Task PlayDetailsAsync(MusicDetailsRequest? request)
        {
            if (request is null) return Task.CompletedTask;
            if (request.IsFileDetails && request.PlaybackPage == typeof(FolderBrowsePage))
                return PlayFolderFileDetailsAsync(request.Music);
            return PlayFromPageAsync(request.Music, request.PlaybackPage, request.QueueEntryId, request.ExactVersion, request.PlaylistEntryId);
        }

        private static async Task PlayFromPageAsync(Music music, System.Type? page, long entryId = 0, bool exactVersion = false, int playlistEntryId = 0)
        {
            // 手动播放由 PlaybackCoordinator 重新探活，不能被缓存的离线状态拦截。
            if (music is null) return;
            var app = App.Services.GetRequiredService<AppViewModel>();
            if (page == typeof(PlayListPage))
            {
                foreach (var item in app.PlayListSongs)
                    if (playlistEntryId > 0 ? item.EntryId == playlistEntryId : item.Music.Id == music.Id)
                    {
                        await PlayPlaylistEntryAsync(item, music, exactVersion);
                        return;
                    }
                return;
            }
            if (page == typeof(FavouritePlayListPage))
                app.SetBrowseQueue(new(app.FavoriteSongs));
            else if (page == typeof(SongListPage))
                app.SetBrowseQueue(new(app.ListSongs));
            else if (page == typeof(AlbumPage))
                app.SetBrowseQueue(new(app.AlbumSongs));
            else if (page == typeof(ArtistPage))
                app.SetBrowseQueue(new(app.ArtistSongs));
            else if (page == typeof(FolderBrowsePage))
                app.SetBrowseQueue(new(app.FolderSongs), exactFiles: true, sourceScope: music.SourceId);

            await App.Services.GetRequiredService<PlaybackCoordinator>().PlayAsync(music, entryId,
                exactVersion: exactVersion || page == typeof(FolderBrowsePage));
        }

        private static Task PlayFolderFileDetailsAsync(Music music)
        {
            var app = App.Services.GetRequiredService<AppViewModel>();
            if (!app.CanStartPlayback) return Task.CompletedTask;
            var files = app.FolderSongs;
            int selectedIndex = 0;
            while (selectedIndex < files.Count && !ReferenceEquals(files[selectedIndex], music) &&
                !CurrentTrackLookup.Matches(files[selectedIndex], music)) selectedIndex++;
            if (selectedIndex == files.Count)
            {
                // 独立属性窗口可以晚于来源目录关闭；仍为所选文件建立精确出现项。
                app.SetBrowseQueue(new([music]), exactFiles: true, sourceScope: music.SourceId);
                selectedIndex = 0;
            }
            else app.SetBrowseQueue(new(files), exactFiles: true, sourceScope: music.SourceId);

            long entryId = app.State.Queue.SequentialEntryIdAt(selectedIndex);
            return App.Services.GetRequiredService<PlaybackCoordinator>().PlayAsync(music, entryId, exactVersion: true);
        }

        /// <summary>从当前歌单建立队列并选择对应出现项。</summary>
        public static Task PlayPlaylistEntryAsync(PlayListMusicItem selected, Music? exactMusic = null, bool exact = false,
            System.Collections.Generic.IReadOnlyList<PlayListMusicItem>? playlistItems = null, int? sourceScope = null)
            => TryPlayPlaylistEntryAsync(selected, playlistItems, sourceScope, default, exactMusic, exact);

        internal static async Task<bool> TryPlayPlaylistEntryAsync(PlayListMusicItem selected,
            System.Collections.Generic.IReadOnlyList<PlayListMusicItem>? playlistItems, int? sourceScope,
            System.Threading.CancellationToken request, Music? exactMusic = null, bool exact = false)
        {
            request.ThrowIfCancellationRequested();
            var app = App.Services.GetRequiredService<AppViewModel>();
            if (!app.CanStartPlayback || selected.IsUnavailable) return false;
            var items = playlistItems ?? app.PlayListSongs;
            int targetIndex = -1;
            int nextIndex = 0;
            for (int i = 0; i < items.Count; i++)
            {
                var entry = items[i];
                if (entry.IsUnavailable) continue;
                if (ReferenceEquals(entry, selected) || selected.EntryId > 0 && selected.EntryId == entry.EntryId)
                {
                    targetIndex = nextIndex;
                    break;
                }
                nextIndex++;
            }
            if (targetIndex < 0) return false;
            request.ThrowIfCancellationRequested();
            AddPlaylistItems(app, items, replace: true, sourceScope: sourceScope);
            long entryId = app.State.Queue.SequentialEntryIdAt(targetIndex);
            return await App.Services.GetRequiredService<PlaybackCoordinator>().TryPlayAsync(exactMusic ?? selected.Music,
                entryId, exact || selected.RequestedMusicId is not null, request);
        }

        internal static void AddPlaylistItems(AppViewModel app, System.Collections.Generic.IReadOnlyList<PlayListMusicItem> items, bool replace = false, int? sourceScope = null)
        {
            int count = 0;
            foreach (var item in items) if (!item.IsUnavailable) count++;
            if (count == 0) return;
            var music = new Music[count];
            var entries = new int[count];
            var requested = new int[count];
            int index = 0;
            foreach (var item in items)
            {
                if (item.IsUnavailable) continue;
                music[index] = item.Music;
                entries[index] = item.EntryId;
                requested[index] = item.RequestedMusicId ?? 0;
                index++;
            }
            int scope = sourceScope ?? app.State.Browse.SourceFilterId;
            if (replace) app.State.Queue.Replace(new(music), scope, playlistEntries: entries, requestedVersions: requested);
            else app.State.Queue.InsertNext(app.CurrentPlayingMusic, music, scope, playlistEntries: entries, requestedVersions: requested);
        }

        private static MusicActionUiService Actions => App.Services.GetRequiredService<MusicActionUiService>();

        internal static bool CanEditFavorite(Music? music) => music is not null && Actions.CanEdit(music);

        internal static bool CanSaveToPlaylist(Music? music) => music is not null && Actions.CanAddToPlaylist(music);

        internal static Task ToggleFavoriteAsync(Music? music)
            => CanEditFavorite(music) ? Actions.ToggleAsync(music!) : Task.CompletedTask;

        internal static Task SetFavoritesAsync(IReadOnlyList<Music> selection, bool desired = true)
            => selection.Count == 0 ? Task.CompletedTask : Actions.SetFavoritesAsync(selection, desired);

        internal static Task SaveToPlaylistAsync(IReadOnlyList<Music> selection, bool pinCue = false,
            CancellationToken token = default)
            => selection.Count == 0 ? Task.CompletedTask : Actions.AddToPlaylistAsync(selection, pinCue, token);

        internal static Music[] Snapshot(IReadOnlyList<Music> selection, Music? fallback)
            => selection.Count > 0 ? selection.ToArray() : fallback is null ? [] : [fallback];

        internal static Task ChangeSelectionFavoritesAsync(IReadOnlyList<Music> selection, Music? fallback, bool removeOnly = false)
        {
            var songs = Snapshot(selection, fallback);
            return !removeOnly && songs.Length == 1
                ? ToggleFavoriteAsync(songs[0])
                : SetFavoritesAsync(songs, desired: !removeOnly);
        }

        internal static void UpdateSaveOptions(IList<MenuModel> options, IReadOnlyList<Music> selection,
            Music? fallback, bool removeOnly = false, bool allLoaded = false)
        {
            var actions = Actions;
            bool canFavorite = false, canSave = false;
            if (selection.Count == 0 && fallback is not null)
            {
                canFavorite = actions.CanEdit(fallback);
                canSave = actions.CanAddToPlaylist(fallback);
            }
            foreach (var song in selection)
            {
                canFavorite |= actions.CanEdit(song);
                canSave |= actions.CanAddToPlaylist(song);
                if (canFavorite && canSave) break;
            }
            MenuModel? download = null;
            int playlistIndex = -1;
            for (int i = 0; i < options.Count; i++)
            {
                var option = options[i];
                if (option.Command == DownloadCommand) download = option;
                if (option.Tag is "AddToPlayList")
                {
                    option.IsEnabled = canSave;
                    playlistIndex = i;
                }
                if (option.Tag is not "AddToFavour") continue;
                option.IsEnabled = canFavorite;
                if (!removeOnly && !allLoaded)
                    option.Title = ToolUtils.GetString(selection.Count > 1 ? "AddToFavourite" : "FlyoutFavoriteItem");
            }

            // MenuFlyoutExtensions passes Tag as the command parameter. Capture the single
            // occurrence at opening, even when another list subsequently changes selection.
            var target = selection.Count switch { 0 => fallback, 1 => selection[0], _ => null };
            if (allLoaded || target is null || !MusicDownloadService.IsCandidate(target))
            {
                if (download is not null) options.Remove(download);
            }
            else if (download is not null) download.Tag = target;
            else options.Insert(playlistIndex + 1, new MenuModel
            {
                Title = ToolUtils.GetString("DownloadMusic"),
                Tag = target,
                Command = DownloadCommand
            });
        }

        private static void AddToCurrentPlayList(Music? music)
        {
            if (music is null) return;
            App.Services.GetRequiredService<AppViewModel>().AddMusicToCurrentPlayList(music, AppData.CurrentPage == typeof(FolderBrowsePage));
        }

        private static void OpenSource(Music? music)
        {
            if (music is null) return;
            // 失败细节（文件缺失或资源管理器启动失败）由 ToolUtils 记录，这里只做界面提示。
            if (!ToolUtils.OpenFileInExplorer(music.Path))
                ShowShellError("OpenLocationFileMissing");
        }

        private static void ShowShellError(string messageKey)
        {
            var shell = App.Services.GetRequiredService<AppViewModel>().State.Shell;
            shell.InfoBarTitle = ToolUtils.GetString("Error");
            shell.InfoBarMessage = ToolUtils.GetString(messageKey);
            shell.InfoBarIsOpen = true;
        }

        public static void OnLyricsOffsetChanged(Music music, int value)
        {
            // SQLite 在线程池物化对象时也调用 setter。非 UI 读取不能解析视图模型、发布偏移或写回。
            var window = App.MainWindow;
            if (window is null || !window.DispatcherQueue.HasThreadAccess) return;
            var app = App.Services.GetRequiredService<AppViewModel>();
            if (!app.IsInitialized || !app.CanStartPlayback) return;
            Music? displayed = app.DisplayedPlaybackMusic;
            if (ReferenceEquals(displayed, music) || (music.Id > 0 && displayed?.Id == music.Id))
                OffsetMsBus.Publish(value);
            _ = App.Services.GetRequiredService<MusicDatabaseService>().UpdateLyricsOffsetAsync(music.Id, value);
        }

        public static Task RemoveMusicAsync(Music music)
            => App.Services.GetRequiredService<MusicDatabaseService>().RemoveMusic(music.Id);
    }
}
