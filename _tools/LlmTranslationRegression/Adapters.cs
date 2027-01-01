using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using CommunityToolkit.Mvvm.ComponentModel;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;

namespace Microsoft.UI.Xaml
{
    public enum Visibility { Visible, Collapsed }
}

namespace Microsoft.UI.Xaml.Controls
{
    public enum InfoBarSeverity { Informational, Warning, Error, Success }
}

namespace Microsoft.UI.Dispatching
{
    public delegate void DispatcherQueueHandler();

    public sealed class DispatcherQueue(SynchronizationContext? context = null)
    {
        public bool HasThreadAccess => context is null || ReferenceEquals(SynchronizationContext.Current, context);

        public bool TryEnqueue(DispatcherQueueHandler callback)
        {
            if (context is not null) context.Post(_ => callback(), null);
            else callback();
            return true;
        }
    }
}

namespace WinUIMusicPlayer
{
    public static class AppData
    {
        public static string SystemLanguage = "zh-CN";
    }

    public static class App
    {
        public static IServiceProvider Services => throw new NotSupportedException();
        public static TestWindow MainWindow { get; set; } = new(new());
    }

    public sealed class TestWindow(Microsoft.UI.Dispatching.DispatcherQueue dispatcher)
    {
        public Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue { get; set; } = dispatcher;
    }
}

namespace WinUIMusicPlayer.Model
{
    public sealed record OnlineTrackPayload(string ExternalId, bool IsLiveStream = false);
    public class Music
    {
        [Ignore] public OnlineTrackPayload? OnlineTrack { get; init; }
        [Ignore] public bool IsLiveStream => OnlineTrack?.IsLiveStream == true;
        [PrimaryKey] public int Id { get; set; }
        public int SongId { get; set; }
        [Ignore] public bool HasVersionLyrics { get; set; }
        public int SourceId { get; set; }
        [Ignore] public bool IsRemote => SourceId != 0;
        [Ignore] public bool IsRemoteOffline { get; set; }
        [Ignore] public string? FolderPath => System.IO.Path.GetDirectoryName(Path);
        public string Path { get; set; } = "";
        public string Title { get; set; } = "Test";
        public string Author { get; set; } = "Author";
        public string Album { get; set; } = "Album";
        public TimeSpan Duration { get; set; } = TimeSpan.FromSeconds(180);
        public string? EmbeddedLyrics { get; set; }
        public bool IsLrcSearched { get; set; }
        public bool IsKrcSearched { get; set; }
        public int CueTrackNo { get; set; }
        public string CuePath { get; set; } = "";
        [Ignore] public bool IsCueTrack => CueTrackNo > 0;
        [Ignore] public string LocalTrackKey => OnlineTrack?.ExternalId ?? (IsCueTrack ? $"{CuePath}|{CueTrackNo}" : Path);
    }

    public static class AppSettings
    {
        public static string LocalLyricsFormatOrder = "krc,qrc,lrc,ttml";
        public static string LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
        public static bool IsAutoLyricsEnabled = true;
        public static bool AutoSeparateLyricTranslation = true;
        public static bool IsLyricsPronunciationEnabled = true;
        public static bool IsMandarinPronunciationEnabled = true;
        public static bool IsCantonesePronunciationEnabled = true;
        public static bool IsJapanesePronunciationEnabled = true;
        public static bool IsKoreanPronunciationEnabled = true;
    }
}

namespace WinUIMusicPlayer.State
{
    public sealed class PreferencesState : ObservableObject
    {
        public bool IsLyricsTranslationEnabled { get; set => SetProperty(ref field, value); } = true;
        public bool IsDesktopLyricsTranslationEnabled { get; set => SetProperty(ref field, value); } = true;
    }

    public sealed class PlaybackPresentationState : ObservableObject
    {
        public List<LyricLine> UILyrics { get; set => SetProperty(ref field, value); } = [];
        public int LastLyricIndex { get; set; } = -1;
    }

    public sealed class TestShell
    {
        public string InfoBarTitle { get; set; } = "";
        public string InfoBarMessage { get; set; } = "";
        public bool InfoBarIsOpen { get; set; }
    }

    public sealed class AppState(AppLifecycle lifecycle)
    {
        public AppLifecycle Lifecycle { get; } = lifecycle;
        public TestShell Shell { get; } = new();
        public ViewModel.ProgressCenter Operations { get; } = new();
        public DesktopLyricsState DesktopLyrics { get; } = new();
        public PlaybackState Playback { get; } = new();
        public PreferencesState Preferences { get; } = new();
        public PlaybackPresentationState Presentation { get; } = new();
    }
}

namespace WinUIMusicPlayer.Services
{
    public class MusicDatabaseService(SQLiteAsyncConnection db, LyricsParser parser)
    {
        public void RescanFolderByPath(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public LyricsRepository Lyrics { get; } = new(db, parser);
        public Dictionary<int, WebDavSource> RemoteSources { get; } = [];
        public SQLiteAsyncConnection GetDbConnection() => db;
        public Task<WebDavSource?> GetRemoteSourceAsync(int id) => Task.FromResult(RemoteSources.GetValueOrDefault(id));
    }

    public class WebDavLibraryService
    {
        public bool HasPluginSidecarLyrics(WebDavSource source) => false;
        public Func<Music, LyricsDocument?>? ReadPluginLyrics;
        public bool HasPluginServerLyrics(WebDavSource source) => source.Kind == RemoteSourceKind.Plugin && ReadPluginLyrics != null;
        public Task<(WebDavSource, bool)> ResolveAsync(Music music) => throw new NotSupportedException();
        public Task ScanAsync(WebDavSource source) => throw new NotSupportedException();
        public Task<(LyricsDocument? Document, bool SourceAvailable, bool RequestFailed, int SourceRevision)> ReadLyricsDocumentAsync(
            Music music, RemoteSourceKind expectedKind, string order, bool preferSidecar, CancellationToken token)
        {
            var found = music.OnlineTrack is null ? null : ReadPluginLyrics?.Invoke(music);
            return Task.FromResult<(LyricsDocument?, bool, bool, int)>((found, found != null, false, 0));
        }
    }

    public static class OneShotLyricsCache
    {
        private static readonly LyricsCacheStore Store = new(
            Path.Combine(Path.GetTempPath(), "llm-oneshot-cache-" + Guid.NewGuid().ToString("N")), new());
        public static LyricsCacheEntry? Load(string path) => Store.Load(path);
        public static void Save(string path, LyricsDocument document) => Store.Save(path, document);
        public static bool SaveEdited(string path, LyricsDocument document, long revision) => Store.Save(path, document, revision, sourceKind: "User");
        public static bool TrySave(string path, LyricsDocument document, long revision, string sourceKind = "Online") => Store.Save(path, document, revision, sourceKind);
    }
}

namespace WinUIMusicPlayer.Services.Lyrics
{
    public class LyricsOnlineSearch
    {
        public Func<Music, bool, CancellationToken, Task<LyricsDocument?>> Handler = (_, _, _) => Task.FromResult<LyricsDocument?>(null);
        public Task<LyricsDocument?> SearchAsync(Music music, bool force, CancellationToken token) => Handler(music, force, token);
    }
}

namespace WinUIMusicPlayer.Utils
{
    internal static class ToolUtils
    {
        internal static string GetString(string key) => key switch
        {
            "LlmBatchCacheFailuresFormat" => "CacheFailures={0}",
            "LlmBatchFilesFormat" => "Created={0} Preserved={1} Failed={2}",
            "LlmBatchFilesSkippedFormat" => "Skipped={0}",
            "LlmBatchPartialFormat" => "Translated={0} Failed={1} Error={2}",
            _ => key
        };
    }
}

namespace WinUIMusicPlayer.ViewModel
{
    public sealed class ProgressCenter
    {
        public static class Keys { public const string LlmTranslating = nameof(LlmTranslating); }
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _active = new();
        private int _begun;
        public int Begun => Volatile.Read(ref _begun);
        public int Active => _active.Count;
        public void Begin(string key, string label, double progress)
        {
            if (!_active.TryAdd(key, 0)) throw new InvalidOperationException("Duplicate progress operation.");
            Interlocked.Increment(ref _begun);
        }
        public void Report(string key, double progress) { }
        public void Complete(string key)
        {
            if (!_active.TryRemove(key, out _)) throw new InvalidOperationException("Unexpected progress completion.");
        }
    }
}

namespace WinUIMusicPlayer.Helper
{
    public static class CurrentTrackLookup
    {
        public static bool Matches(Music first, Music second) => ReferenceEquals(first, second);
    }
}
