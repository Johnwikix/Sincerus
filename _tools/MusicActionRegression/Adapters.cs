using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services
{
    internal static class MusicCommands
    {
        public static System.Windows.Input.ICommand PlayCommand => throw new NotSupportedException();
        public static System.Windows.Input.ICommand PlayPlaylistEntryCommand => throw new NotSupportedException();
        public static System.Windows.Input.ICommand UpdateFavouriteCommand => throw new NotSupportedException();
        public static System.Windows.Input.ICommand AddToPlayListCommand => throw new NotSupportedException();
        public static System.Windows.Input.ICommand OpenSourceCommand => throw new NotSupportedException();
        public static void OnLyricsOffsetChanged(Music music, int value) { }
    }

    public partial class MusicDatabaseService(SQLiteAsyncConnection db)
    {
        private readonly Microsoft.Extensions.Logging.ILogger _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        private readonly SQLiteAsyncConnection _dbConnection = db;
        internal Task WhenInitialized => Task.CompletedTask;
        internal SongVersionStore Versions { get; } = new(db);
        internal LyricsRepository Lyrics { get; } = new(db, new LyricsParser());
        internal event Action? RemoteSyncDataChanged;
        internal int Publications;
        internal int PreferenceChanges;
        partial void RemoveOnDemandSourceArtifacts(SQLiteConnection db, int sourceId);
        partial void NotifyRemoteSyncSongGroupingChanged() => RemoteSyncDataChanged?.Invoke();
        private void NotifyRemoteSyncDataChanged() => RemoteSyncDataChanged?.Invoke();
        private void NotifyRecommendationPreferencesChanged() => PublishRecommendationPreferencesChanged();
        private void PublishRecommendationPreferencesChanged() => Interlocked.Increment(ref PreferenceChanges);
        internal void ObserveFavoriteTransferEdit(int songId) { }
        public SQLiteAsyncConnection GetDbConnection() => _dbConnection;

        private Task GetPlayListMusic() => PublishLibraryChangesAsync();
        private Task PublishLibraryChangesAsync(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Publications);
            return Task.CompletedTask;
        }
    }

}

namespace AnimatedWin2dControls.Messages { }
namespace WinUIMusicPlayer.Extensions { }
namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils
    {
        public enum PlayMode { SingleLoop, ListLoop, RandomLoop, RepeatOff, NoRepeat }
    }
}

namespace Microsoft.UI.Dispatching
{
    internal sealed class DispatcherQueue
    {
        public static DispatcherQueue? GetForCurrentThread() => null;
        public bool HasThreadAccess => throw new NotSupportedException();
        public bool TryEnqueue(Action callback) => throw new NotSupportedException();
    }
}
