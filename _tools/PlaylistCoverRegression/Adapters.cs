using System;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;

// Only unrelated navigation, file I/O and application services are substituted.
// The card XAML, observable playlist, projection, index and image behavior are production files.
namespace WinUIMusicPlayer.Model
{
    public sealed class Music : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
    {
        public int SongId { get; set; }
        public int? SongPreferredMusicId { get; set; }
        public bool IsCueContainer { get; set; }
        public bool IsCueTrack { get; set; }
        public bool CueMappingActive { get; set; }
        public bool IsMissing { get; set; }
        public bool IsDetached { get; set; }
        public bool IsRemoteCached { get; set; }
        public string Title { get; set; } = "";
        public string CodecId { get; set; } = "";
        public string Extension { get; set; } = "";
        public int BitDepth { get; set; }
        public string Path { get; set => SetProperty(ref field, value); } = "";
        public bool? TitleFromFileName { get; set; }
        public int EncodingKind { get; set; }
        public string CuePath { get; set; } = "";
        public int CueTrackNo { get; set; }
        public long StartSample { get; set; }
        public long EndSample { get; set; }
        public TimeSpan Duration { get; set; }
        public int SampleRate { get; set; }
        public int Channel { get; set; }
        public int BitRate { get; set; }
        public int Id { get; set; }
        public string Album { get; set; } = "";
        public string Author { get; set; } = "";
        public string LastLevelFolderPath { get; set; } = "";
        public int SourceId { get; set; }
        public bool IsRemote => SourceId != 0;
        public bool IsPlayable => !IsDetached && (IsRemoteCached || !IsMissing);
        public string CoverSourceStamp { get; set; } = "";
        public string CoverOverridePath { get; set; } = "";
        public long CoverAudioWriteTicks { get; set; }
        public string ImageHash { get; set; } = "";
    }
    public static class AppData
    {
        public static string SystemLanguage => "en-US";
        public static Type? CurrentPage { get; set; }
    }
}
namespace WinUIMusicPlayer.Services
{
    internal static class MusicCommands
    {
        public static System.Windows.Input.ICommand PlayPlaylistEntryCommand => throw new NotSupportedException();
        internal static PlayListMusicItem? Played;
        internal static Task PlayPlaylistEntryAsync(PlayListMusicItem entry, IReadOnlyList<PlayListMusicItem> playlistItems)
        {
            Played = entry;
            return Task.CompletedTask;
        }
    }

    public sealed class MusicDatabaseService
    {
        internal int Writes;
        internal Func<int[], int[], Task<bool>> SaveOrder = (_, _) => Task.FromResult(true);
        internal int[] Deleted = [];
        internal List<PlayListMusicItem> Tracks = [];
        internal int TrackReads;
        internal (int Id, string Query, int? Source) LastFilter;

        internal Task<bool> UpdatePlayListOrderBatch(int[] expectedIds, int[] targetIds)
        {
            Writes++;
            return SaveOrder(expectedIds, targetIds);
        }
        internal Task RemovePlayLists(IEnumerable<int> ids)
        {
            Deleted = ids.ToArray();
            return Task.CompletedTask;
        }
        internal Task InsertPlayList(PlayList item) => throw new NotSupportedException();
        internal List<PlayListMusicItem> GetMusicByPlayListIdFromMem(int id, string query, int? source)
        {
            LastFilter = (id, query, source);
            TrackReads++;
            return Tracks;
        }
        internal Task<List<M3u8ImportResult>> ImportM3u8FilesAsync(string[] paths,
            Func<M3u8ImportConflict, CancellationToken, Task<bool>> confirm, CancellationToken token) =>
            Task.FromResult(new List<M3u8ImportResult> { new(paths[0], "Fixture", M3u8ImportStatus.Imported) });
    }
}
namespace WinUIMusicPlayer.State
{
    public sealed class AppState
    {
        public AppLifecycle Lifecycle { get; } = new();
        public PreferencesState Preferences { get; } = new();
        public BrowseState Browse { get; } = new();
    }
    public sealed class PreferencesState : ObservableObject
    {
        public string PlaylistViewMode { get; set => SetProperty(ref field, value); } = "Grid";
        public string PlaylistSortMode { get; set => SetProperty(ref field, value); } = "Custom";
    }
    public sealed class BrowseState
    {
        public int? SourceFilterId { get; set; }
    }
}
namespace WinUIMusicPlayer.ViewModel
{
    public sealed class AppViewModel : ObservableObject
    {
        private readonly PlaylistCollectionChanges _changes;
        internal int SummaryRequests;
        internal int MenuRefreshes;
        public State.AppState State { get; } = new();
        public BulkObservableCollection<PlayList> AllPlayList { get; } = [];

        public AppViewModel()
        {
            State.Lifecycle.TransitionTo(AppPhase.Initializing);
            State.Lifecycle.TransitionTo(AppPhase.Ready);
            _changes = new(() => SummaryRequests++, () => MenuRefreshes++);
            AllPlayList.CollectionChanged += (_, args) => _changes.Changed(args);
        }
        internal void BeginPlayListReorder() => _changes.BeginReorder();
        internal void EndPlayListReorder() => _changes.EndReorder();
        internal void RestorePlayListOrder() => _changes.RestoreOrder(AllPlayList);
        public string PageType { get; set; } = "";
        public bool IsBackBtnEnable { get; set; }
        public bool IsInitialized => State.Lifecycle.IsReady;
        public bool CanPublishState => !State.Lifecycle.StoppingToken.IsCancellationRequested;
        public PlayList? CurrentPlayList { get; set => SetProperty(ref field, value); }
        public int CurrentPlayListId { get; set; }
        public bool IsPlaybackEngineReady => true;
        public bool CanStartPlayback => true;
        public Music? SelectedPlaybackMusic => null;
        public string SearchText { get; set; } = "";
        public string InfoBarTitle { get; set; } = "";
        public string InfoBarMessage { get; set; } = "";
        public bool InfoBarIsOpen { get; set; }
        public ProgressFixture Progress { get; } = new();
        public Task EditPlayListName(PlayList item, Func<Task<string?>> input) => throw new NotSupportedException();
    }
    public sealed class ProgressFixture
    {
        public void Begin(string key, string label) { }
        public void Complete(string key) { }
    }
}
namespace WinUIMusicPlayer.Utils
{
    public static class AppSettings
    {
        private static long _cacheRevision;
        internal static long CacheRevision => Interlocked.Read(ref _cacheRevision);
        public static string MusicCoverCache
        {
            get => field;
            set
            {
                if (string.Equals(field, value, StringComparison.OrdinalIgnoreCase)) return;
                field = value;
                Interlocked.Increment(ref _cacheRevision);
            }
        } = "";
    }

    public static class ToolUtils
    {
        internal static Task<byte[]> ReadCachedOnlineCoverAsync(CoverRequest request, CancellationToken token) =>
            Task.FromResult(Array.Empty<byte>());

        internal static Task<string?> ValidateOnlineCoverKeyAsync(CoverRequest request, CancellationToken token) =>
            Task.FromResult<string?>(null);

        internal static Task<CoverData?> ReadOnlineCoverAsync(CoverRequest request, int decodeSize, string cacheRoot, long cacheRevision, CancellationToken token) =>
            ReadCoverAsync(request, token);

        internal static async Task<CoverData?> ReadCoverAsync(CoverRequest request, CancellationToken token)
        {
            if (!File.Exists(request.Path)) return null;
            var bytes = await File.ReadAllBytesAsync(request.Path, token);
            return request.IsCurrent() ? new CoverData(bytes, request) : null;
        }

        private static readonly Microsoft.Windows.ApplicationModel.Resources.ResourceLoader Loader = new();
        public static string GetString(string key) => Loader.GetString(key);
        public static Task<string[]> PickM3u8FilesAsync(CancellationToken token) => Task.FromResult(new[] { "fixture.m3u8" });
        public static Task ExportPlayListAsync(PlayList playlist, MusicDatabaseService database, CancellationToken token) =>
            throw new NotSupportedException();
        public static T? FindVisualChild<T>(DependencyObject root, Func<T, bool>? match = null) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T target && (match == null || match(target))) return target;
                if (FindVisualChild(child, match) is T result) return result;
            }
            return null;
        }
    }

    public static class BindUtils
    {
        public static bool IsPlayButtonEnabled(bool engineReady, Music? music) => engineReady && music is not null;
        public static Visibility BoolToVisibilityConverter(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        public static Visibility BoolToVisibilityReConverter(bool value) => BoolToVisibilityConverter(!value);
        public static bool BoolToBoolReConverter(bool value) => !value;
        public static double BoolToOpacityReConverter(bool value) => value ? 0 : 1;
        public static double BoolToOpacityConverter(bool value) => value ? 1 : 0;
    }
    public static class ArtistHelper
    {
        public static string[] GetArtistNames(string name) => [name];
        public static Music CreateArtistTile(Music music, string name) => music;
    }
}
namespace WinUIMusicPlayer.View
{
    public sealed partial class PlayListPage
    {
        internal GridView TestGrid => PlayListGridView;
        internal ListView TestList => PlayListListView;
    }

    public sealed class MainPage
    {
        public SubView.AddPlayListDialog AddPlayListDialog => throw new NotSupportedException();
    }
}
namespace WinUIMusicPlayer.View.SubView
{
    public sealed class AddPlayListDialog
    {
        public Task<(string?, bool)> ShowForActionAsync(XamlRoot root) => throw new NotSupportedException();
        public static Task<bool> ConfirmM3u8UpdateAsync(XamlRoot root, M3u8ImportConflict conflict, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
namespace WinUIMusicPlayer.Helper
{
    internal static class DialogHelper
    {
        internal static TaskCompletionSource<bool>? Confirmation;
        internal static int Confirmations;
        internal static Task<bool> ShowConfirmAsync(XamlRoot root, string key)
        {
            Confirmations++;
            return Confirmation?.Task ?? throw new InvalidOperationException("Unexpected confirmation.");
        }
        internal static Task<string?> ShowInputAsync(XamlRoot root, string key, string name) => throw new NotSupportedException();
    }
}
namespace WinUIMusicPlayer.Converters { }
