using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SQLite;
using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Xml.Linq;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.State;

namespace WinUIMusicPlayer.View.Controls
{
    public sealed class DownloadBadge : Microsoft.UI.Xaml.Controls.UserControl { public Music? Music { get; set; } }
}

namespace AnimatedWin2dControls.Messages { }
namespace Microsoft.Xaml.Interactivity { }
namespace WinUIMusicPlayer.Behaviors { }
namespace WinUIMusicPlayer
{
    public static class App
    {
        public static IServiceProvider Services { get; set; } = null!;
        public static CoverFixtureMainWindow MainWindow { get; set; } = null!;
        public static ILogger<T> GetLogger<T>() => FixtureLogger<T>.Instance;
    }
}
internal sealed class FixtureLogger<T> : ILogger<T>
{
    internal static FixtureLogger<T> Instance { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(level)) File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "native-diagnostics.log"), formatter(state, error) + Environment.NewLine + error + Environment.NewLine);
    }
}
namespace WinUIMusicPlayer.Model
{
    public enum PlaylistCreationOrigin { Local, FeiNiu, Jellyfin, Navidrome, M3u8, RemotePlugin }
    public sealed class PlayList
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public PlaylistCreationOrigin CreationOrigin { get; set; }
    }

    public static class AppSettings
    {
        public static string LyricsSourceOrder => "file,database,online,feiniu";
        public static string LocalLyricsFormatOrder => "krc,qrc,lrc,ttml";
        public static bool AutoSeparateLyricTranslation => false;
        public static bool IsLyricsPronunciationEnabled => false;
        public static bool IsMandarinPronunciationEnabled => true;
        public static bool IsCantonesePronunciationEnabled => true;
        public static bool IsJapanesePronunciationEnabled => true;
        public static bool IsKoreanPronunciationEnabled => true;
        public static string[] ArtistSplitters { get; } = [";", "/"];
        private static long _cacheRevision;
        internal static long CacheRevision => System.Threading.Interlocked.Read(ref _cacheRevision);
        public static string MusicCoverCache
        {
            get => field;
            set
            {
                if (string.Equals(field, value, StringComparison.OrdinalIgnoreCase)) return;
                field = value;
                System.Threading.Interlocked.Increment(ref _cacheRevision);
            }
        } = Path.Combine(AppContext.BaseDirectory, "covers");
    }
}
namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils
    {
        internal static string FindRawCachePath(string imageHash) => Services.WebDav.WebDavCachePaths.FindCover(AppSettings.MusicCoverCache, imageHash);
        internal static string GetDisplayCoverCachePath(string rawPath) =>
            WinUIMusicPlayer.Helper.PlaybackCoverImage.GetCachePath(rawPath);
        private static readonly Dictionary<string, string> Text = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "home-resources.resw"))
            .Root!.Elements("data").ToDictionary(x => x.Attribute("name")!.Value, x => x.Element("value")!.Value);
        public static string GetString(string key) => Text.TryGetValue(key, out var value) ? value : throw new Exception("Missing resource " + key);
        public static async Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?> ConvertByteArrayToBitmapImage(byte[] bytes, int maxSize = 0)
        {
            if (bytes.Length == 0) return null;
            try
            {
                using var stream = new MemoryStream(bytes, false);
                var image = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = maxSize };
                await image.SetSourceAsync(System.IO.WindowsRuntimeStreamExtensions.AsRandomAccessStream(stream));
                return image;
            }
            catch (Exception) { return null; }
        }
        public static void OpenFileInExplorer(string path) { }
        internal static Music? EditorCoverTarget;
        internal static Func<CancellationToken, Task<byte[]?>>? EditorCoverRead;
        public static Task<(Music, string)> GetMusicInfo(Windows.Storage.StorageFile file)
            => Task.FromResult((new Music { Path = file.Path }, "[00:01.000]Embedded fixture"));
        public static int RawActive;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte[]> Artwork = new();
        public static void PrepareArtwork(int id, int width = 256, int height = 256)
        {
            var bytes = new byte[54 + width * height * 4];
            bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), 54);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), width);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), -height);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(26), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(28), 32);
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int p = 54 + (y * width + x) * 4;
                    double wave = Math.Sin(x * .018 + y * .025 + id) * .5 + .5;
                    bytes[p] = (byte)(40 + (id * 51 % 130) + wave * 50);
                    bytes[p + 1] = (byte)(30 + (id * 23 % 120) + y * .15);
                    bytes[p + 2] = (byte)(45 + (id * 71 % 135) + wave * 45);
                    bytes[p + 3] = 255;
                }
            Artwork[id] = bytes;
        }
        public static void PrepareCenteredArtwork(int id)
        {
            PrepareArtwork(id);
            var bytes = Artwork[id];
            for (int y = 0; y < 256; y++)
                for (int x = 0; x < 256; x++)
                {
                    int p = 54 + (y * 256 + x) * 4;
                    bytes[p] = (byte)(x > 170 ? 220 : 20);
                    bytes[p + 1] = (byte)(x >= 85 && x <= 170 ? 220 : 20);
                    bytes[p + 2] = (byte)(x < 85 ? 220 : 20);
                }
        }
        public static async Task<byte[]?> GetRawImage(Music music, bool isManual = false, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref RawActive);
            try
            {
                if (ReferenceEquals(music, EditorCoverTarget) && EditorCoverRead is { } read) return await read(cancellationToken);
                await Task.Delay(60, cancellationToken);
                return Artwork.GetValueOrDefault(music.Id) ?? [];
            }
            finally { Interlocked.Decrement(ref RawActive); }
        }

        internal static Task<byte[]> ReadCachedOnlineCoverAsync(CoverRequest request, CancellationToken token) =>
            Task.FromResult(Array.Empty<byte>());

        internal static Task<string?> ValidateOnlineCoverKeyAsync(CoverRequest request, CancellationToken token) =>
            Task.FromResult<string?>(null);

        internal static Task<CoverData?> ReadOnlineCoverAsync(CoverRequest request, int decodeSize, string cacheRoot, long cacheRevision, CancellationToken token) =>
            ReadCoverAsync(request, token);

        internal static async Task<CoverData?> ReadCoverAsync(CoverRequest request, CancellationToken token)
        {
            var bytes = await GetRawImage(request.Music, cancellationToken: token);
            return request.IsCurrent() ? new CoverData(bytes ?? [], request) : null;
        }
    }
    public static class BindUtils
    {
        public static double MusicRowOpacity(bool playable) => playable ? 1 : .5;
        public static Visibility GetHrMusicVisibility(int rate, int depth) => Visibility.Collapsed;
        public static string TimeSpanToTextConverter(TimeSpan time) => time.ToString();
        public static string IsExistOnDeviceGlyphConverter(int exists) => "\uE8FB";
        public static string MusicSourceGlyph(bool remote, bool offline, bool cached) => "\uE753";
        public static string MusicSourceLabel(bool remote, bool cached) => remote ? "Remote" : "Local";
        public static double BoolToOpacityReConverter(bool value) => value ? 0 : 1;
        public static double BoolToOpacityConverter(bool value) => value ? 1 : 0;
        public static bool BoolToBoolReConverter(bool value) => !value;
        public static Visibility BoolToVisibilityConverter(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        public static string FavoriteActionName(Music? music, bool active) => music?.Title ?? "";
        public static string FavoriteStateGlyph(Music? music, bool active) => FavouriteGlyphConverter(active);
        public static string FavouriteGlyphConverter(bool value) => value ? "\uEB52" : "\uEB51";
        public static Visibility CanFavoriteMusicVisibility(Music? music)
            => music is null || (music.IsEphemeralOnline && music.OnlineTrack?.RequiresMetadataResolution == true)
                ? Visibility.Collapsed
                : Visibility.Visible;
    }
}
namespace WinUIMusicPlayer.Services.RemoteSources
{
    public sealed record OnDemandCapabilities(bool Browse = false, bool LiveStreams = false);
    public sealed record MusicSourceProviderCapabilities(OnDemandCapabilities? OnDemand = null)
    {
        public OnDemandCapabilities EffectiveOnDemand => OnDemand ?? new();
    }
    public sealed record MusicSourceProviderDescriptor(string Id, MusicSourceProviderCapabilities Capabilities)
    {
        public string ResolveLocalizedName(string? culture) => Id;
    }
    public sealed class MusicSourceProviderRegistry
    {
        public static MusicSourceProviderRegistry Default { get; } = new();
        public MusicSourceProviderDescriptor? TryGetDescriptor(string? providerId) => null;
    }
    public sealed record OnDemandItem(string Id, string Kind, string Title, string Subtitle, string CoverId, bool IsPlayable, bool IsLiveStream = false);
    public sealed record OnDemandBrowseSection(string Id, string Title, string Style, IReadOnlyList<OnDemandItem> Items);
    public sealed record OnDemandPage(IReadOnlyList<OnDemandItem> Items, string? NextCursor = null, string? Title = null, IReadOnlyList<OnDemandBrowseSection>? Sections = null);
}
namespace WinUIMusicPlayer.Model
{
    public enum RemoteSourceKind { Plugin = 100 }
    public sealed class WebDavSource
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public bool ShowInHome { get; set; } = true;
    }
    public sealed class PinnedRadioStation
    {
        public int SourceId { get; set; }
        public string StationId { get; set; } = "";
    }
}
namespace WinUIMusicPlayer.Services.Online
{
    using WinUIMusicPlayer.Services.RemoteSources;
    public sealed record OnlineSourceEntry(WebDavSource Source, MusicSourceProviderDescriptor Descriptor);
    public sealed record OnlineOutOfLibraryDiscoveryItem(Music Music, string Reason, float Score);
    public static class OnlineTrackProjection
    {
        public static Music ToEphemeralMusic(WebDavSource source, OnDemandItem item) => new() { Title = item.Title };
        internal static bool CanProjectStation(PinnedRadioStation station, WebDavSource source, bool liveStreams) =>
            station.SourceId == source.Id && liveStreams;
        public static Music ToEphemeralMusic(PinnedRadioStation station, WebDavSource source) => new()
        {
            SourceId = source.Id, Title = station.StationId,
            OnlineTrack = new(source.Id, "fixture", station.StationId, IsLiveStream: true)
        };
    }
    public sealed class OnlineDiscoveryService
    {
        internal long CatalogRevision { get; private set; }
        internal List<OnlineSourceEntry> Entries { get; } = [];
        internal List<PinnedRadioStation> Stations { get; } = [];
        internal void DisableAll()
        {
            Entries.Clear();
            ++CatalogRevision;
            SourcesChanged?.Invoke();
        }
        public bool HasAnyOnlinePlaybackCapability => false;
        public event Action? SourcesChanged;
        public event Action? PinnedRadioStationsChanged;
        public Task<List<PinnedRadioStation>> GetPinnedRadioStationsAsync(CancellationToken token = default) => Task.FromResult(Stations.ToList());
        public Task<List<OnlineSourceEntry>> GetEnabledOnDemandSourcesAsync(CancellationToken token = default) => Task.FromResult(Entries.ToList());
        public Task<OnDemandPage> BrowseAsync(int sourceId, string? nodeId = null, string? cursor = null, int pageSize = 12, bool bypassCache = false, CancellationToken token = default)
            => Task.FromResult(new OnDemandPage([]));
        public Task<List<OnlineOutOfLibraryDiscoveryItem>> BuildOutOfLibraryDiscoveryAsync(IReadOnlySet<string> inLibraryKeys, int limit = 12, CancellationToken token = default)
            => Task.FromResult(new List<OnlineOutOfLibraryDiscoveryItem>());
        public Task<Music> MaterializeAndAddToPlaylistAsync(WebDavSource source, Music ephemeral, int playlistId, CancellationToken token = default)
            => Task.FromResult(ephemeral);
    }
}
namespace WinUIMusicPlayer.Services
{
    // The real picker runs under DiscoverUiRegression. This boundary controls confirmation and storage delays.
    public sealed class MusicActionUiService(MusicDatabaseService database)
    {
        public MusicActionProjection Projection { get; } = new();
        public TaskCompletionSource<int?>? Choice { get; set; }
        public int Destination { get; set; }
        public bool SaveFailed { get; private set; }
        public bool CanAddToPlaylist(Music? music) => music is { Id: > 0 };
        public async Task AddToPlaylistAsync(IReadOnlyList<Music> selection, bool pinCue = false, CancellationToken token = default)
        {
            var id = selection.Single().Id;
            int? destination = Choice is null ? Destination : await Choice.Task.WaitAsync(token);
            if (destination is not > 0) return;
            try
            {
                await database.AddMusicToPlayList(destination.Value, id);
                SaveFailed = false;
            }
            catch (IOException) { SaveFailed = true; }
        }
    }

    public sealed class MusicActionProjection
    {
        public void Detach(object owner) { }
        public Task AttachAsync(object owner, IReadOnlyList<Music> songs) => Task.CompletedTask;
        public void Remember(Music music, WebDavSource source) { }
    }

    public static class MusicCommands
    {
        public static int DetailsPlaylistId;
        public static bool CanSaveToPlaylist(Music? music) => music?.Id > 0;
        public static Task SaveToPlaylistAsync(IReadOnlyList<Music> selection, bool pinCue = false, CancellationToken token = default)
        {
            var database = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<MusicDatabaseService>(App.Services);
            return database.AddMusicToPlayList(DetailsPlaylistId, selection.Single().Id);
        }
        public static MusicDetailsRequest? LastDetailsPlay;
        public static IAsyncRelayCommand<MusicDetailsRequest> DetailsPlayCommand { get; } = new AsyncRelayCommand<MusicDetailsRequest>(request => { LastDetailsPlay = request; return Task.CompletedTask; });
        public static Music? LastRowMusic;
        public static PlayListMusicItem? LastPlaylistEntry;
        public static ICommand PlayCommand { get; } = new RelayCommand<Music>(music => LastRowMusic = music);
        public static IAsyncRelayCommand<PlayListMusicItem> PlayPlaylistEntryCommand { get; } = new AsyncRelayCommand<PlayListMusicItem>(entry =>
        {
            LastPlaylistEntry = entry;
            return Task.CompletedTask;
        }, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        public static ICommand UpdateFavouriteCommand { get; } = new RelayCommand<Music>(m =>
        {
            if (m is null) return;
            m.IsFavorite = !m.IsFavorite;
        });
        public static ICommand AddToPlayListCommand { get; } = new RelayCommand(() => { });
        public static Music? LastOpenedSource { get; private set; }
        public static ICommand OpenSourceCommand { get; } = new RelayCommand<Music>(music => LastOpenedSource = music);
        public static void OnLyricsOffsetChanged(Music music, int value) { }
    }
    public partial class MusicDatabaseService
    {
        public SongVersionStore Versions { get; private set; } = null!;
        public async Task PublishVersionStateAsync(int musicId)
        {
            var app = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ViewModel.AppViewModel>(App.Services);
            await app.RefreshSongsSourceAsync();
        }
        public async Task InitializeVersionsAsync()
        {
            Versions = new(_dbConnection);
            await Versions.InitializeAsync();
            await Lyrics.InitializeAsync();
        }
        public Task GetPlayListMusic() => Task.CompletedTask;
        private readonly SQLiteAsyncConnection _dbConnection;
        private Task _initialized = Task.CompletedTask;
        public Task PlaylistGate { get; set; } = Task.CompletedTask;
        public bool FailPlaylistAdd { get; set; }
        public int PlaylistAddsStarted;
        public async Task AddMusicToPlayList(int playlistId, int musicId)
        {
            PlaylistAddsStarted++;
            await PlaylistGate;
            if (FailPlaylistAdd) throw new IOException("fixture playlist failure");
            if (await _dbConnection.Table<PlayListMusic>().Where(item => item.PlayListId == playlistId && item.MusicId == musicId).FirstOrDefaultAsync() is not null) return;
            var last = await _dbConnection.Table<PlayListMusic>().Where(item => item.PlayListId == playlistId).OrderByDescending(item => item.Order).FirstOrDefaultAsync();
            await _dbConnection.InsertAsync(new PlayListMusic { PlayListId = playlistId, MusicId = musicId, Order = (last?.Order ?? 0) + 1 });
            NotifyRecommendationPreferencesChanged();
        }
        public void NotifyRecommendationPreferencesChanged() => RecommendationPreferencesChanged?.Invoke();
        public int QueriesStarted;
        public Task WhenInitialized { get { QueriesStarted++; return _initialized; } set => _initialized = value; }
        public MusicDatabaseService(SQLiteAsyncConnection database)
        {
            _dbConnection = database;
            Lyrics = new(database, new());
        }
        public WinUIMusicPlayer.Services.Lyrics.LyricsRepository Lyrics { get; }
        public SQLiteAsyncConnection GetDbConnection() => _dbConnection;
        public Task<WebDavSource?> GetRemoteSourceAsync(int sourceId) => Task.FromResult<WebDavSource?>(null);
    }
    public sealed class PlaybackStatsService
    {
        public const double QualifiedRatio = .5;
        public event Action? StatsUpdated;
        public void Notify() => StatsUpdated?.Invoke();
    }
    public sealed class PlaybackCoordinator(WinUIMusicPlayer.ViewModel.AppViewModel app, PlaybackStatsService statistics)
    {
        public int LastId;
        public bool LastExactVersion;
        public async Task PlayAsync(Music music, long entryId = 0, bool exactVersion = false)
        {
            LastId = music.Id;
            LastExactVersion = exactVersion;
            app.CurrentPlayingMusic = music;
            statistics.Notify();
            await Task.Yield();
        }
    }
    public sealed partial class WebDavLibraryService
    {
        public event Action<int, bool>? SourceAvailabilityChanged;
        public void Notify(int id, bool offline) => SourceAvailabilityChanged?.Invoke(id, offline);
    }
}
namespace WinUIMusicPlayer.ViewModel
{
    public sealed class FixturePreferences : ObservableObject
    {
        public void Notify() => OnPropertyChanged("ArtistSplitSymbols");
    }
    public sealed class FixtureQueue
    {
        public int IndexOf(Music music) => -1;
        public long EntryIdAt(int index) => 0;
    }
    public sealed class FixtureState
    {
        public LibraryState Library { get; } = new();
        public Services.AppLifecycle Lifecycle { get; } = new();
        public FixturePreferences Preferences { get; } = new();
        public FixtureQueue Queue { get; } = new();
    }
    public sealed class AppViewModel : ObservableObject
    {
        public FixtureState State { get; } = new();
        public ObservableCollection<BassOutputDevice> BassOutputDevices { get; } = [];
        public BassOutputDevice? SelectedDevice { get; set => SetProperty(ref field, value); }
        public Utils.ActualOutputPresentation ActualOutput { get; set => SetProperty(ref field, value); } = Utils.OutputDeviceText.Waiting;
        public Task RefreshOutputDevicesAsync() => Task.CompletedTask;
        public List<Music> SongsSource => State.Library.Songs;
        public BulkObservableCollection<Music> FavoriteSongs { get; } = [];
        public BulkObservableCollection<PlayList> AllPlayList { get; } = [];
        public (Music Music, bool ExactFiles, int? SourceScope)? LastQueuedMusic { get; private set; }
        public void AddMusicToCurrentPlayList(Music music, bool exactFiles = false, int? sourceScope = null)
            => LastQueuedMusic = (music, exactFiles, sourceScope);
        public BulkObservableCollection<Music> SequentialPlayingList { get; set; } = [];
        public bool IsBackBtnEnable { get; set => SetProperty(ref field, value); }
        public bool IsPlaybackEngineReady { get; set => SetProperty(ref field, value); }
        public bool IsInitialized => State.Lifecycle.IsReady;
        public bool CanPublishState => State.Lifecycle.Phase != Services.AppPhase.Stopping;
        public bool CanStartPlayback => IsInitialized && IsPlaybackEngineReady;
        public Music? CurrentPlayingMusic
        {
            get => field;
            set
            {
                var previous = DisplayedPlaybackMusic;
                if (SetProperty(ref field, value) && !ReferenceEquals(previous, DisplayedPlaybackMusic))
                    OnPropertyChanged(nameof(DisplayedPlaybackMusic));
            }
        }
        public Music? PreviewPlaybackMusic
        {
            get => field;
            set
            {
                var previous = DisplayedPlaybackMusic;
                if (SetProperty(ref field, value) && !ReferenceEquals(previous, DisplayedPlaybackMusic))
                    OnPropertyChanged(nameof(DisplayedPlaybackMusic));
            }
        }
        public Music? DisplayedPlaybackMusic => PreviewPlaybackMusic ?? CurrentPlayingMusic;
        public bool IsPlaying { get; set => SetProperty(ref field, value); }
        public TimeSpan CurrentPlayingTime { get; set => SetProperty(ref field, value); }
        public Visibility LibraryEmptyVisibility { get; set; } = Visibility.Collapsed;
        public void NotifySongsSourceChanged() => SongsSourceChanged?.Invoke();
        public event Action? SongsSourceChanged;
        internal event Action? VersionAvailabilityChanged;
        internal void NotifyVersionAvailabilityChanged() => VersionAvailabilityChanged?.Invoke();
        public event Action? SharedFavoriteChanged;
        public IReadOnlyList<Music>? FindMultipleVersions(int songId)
        {
            var versions = FindVersions(songId);
            return versions.Count > 1 ? versions : null;
        }
        public IReadOnlyList<Music> FindVersions(int songId) => SongsSource.Where(m => m.SongId == songId).ToArray();
        public Music? FindDisplayVersion(int songId, int source = -1) => Services.SongVersionPolicy.Order(FindVersions(songId), FindVersions(songId).FirstOrDefault()?.SongPreferredMusicId).FirstOrDefault();
        public Task RefreshSongsSourceAsync(CancellationToken token = default) => RefreshVersionsCoreAsync(token);
        internal Task RefreshLibraryChangesAsync(CancellationToken token = default) => RefreshVersionsCoreAsync(token);
        private async Task RefreshVersionsCoreAsync(CancellationToken token)
        {
            var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Services.MusicDatabaseService>(App.Services);
            var songs = (await db.Versions.ReadLibraryAsync(false)).Music;
            token.ThrowIfCancellationRequested();
            Replace(songs);
        }
        public void RefreshAllViews() { }
        public void LoadLyricsToUI(Music music) { }
        public Music? FindById(int id) => SongsSource.Find(m => m.Id == id);
        public void Replace(List<Music> songs)
        {
            State.Library.Replace(songs);
            SongsSourceChanged?.Invoke();
            State.Library.NotifyChanged();
            LibraryEmptyVisibility = songs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
    public sealed class AddFolderViewModel : ObservableObject
    {
        public bool IsScanning { get; set => SetProperty(ref field, value); }
        public IAsyncRelayCommand AddFolderCommand { get; } = new AsyncRelayCommand(() => Task.CompletedTask);
        public Task DropFoldersAsync(IReadOnlyList<Windows.Storage.IStorageItem> items) => Task.CompletedTask;
    }
}
