using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services
{
    // Only persistence, credentials and source settings are adapted. Availability, cache, HTTP,
    // loopback, IPC monitoring, recovery and UI dispatch all run production implementations.
    public sealed class MusicDatabaseService
    {
        internal WebDavSource? DownloadSource;
        public Task<WebDavSource?> GetRemoteSourceAsync(int id) =>
            Task.FromResult(DownloadSource?.Id == id ? DownloadSource : null);
        public List<PlayListMusicItem> GetMusicByPlayListIdFromMem(int playlistId, int sourceScope) => throw new NotSupportedException();
        public Task<List<WebDavSource>> GetRemoteSourcesAsync() => Task.FromResult<List<WebDavSource>>([new() { Id = 10 }]);
    }
    public sealed partial class WebDavLibraryService(MusicDatabaseService database, WebDavTransport transport,
        RemoteAudioCache cache, ILogger<WebDavLibraryService> logger) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly object _gate = new();
        private readonly HashSet<int> _changingSources = [];
        private AppViewModel? _library;
        public WebDavEntry Entry = new("/dav/tone.flac", "tone.flac", false, 3 * 1024 * 1024 + 137, "\"v1\"", null);
        public string Root = "";
        public bool RejectCredentials;
        public int MissingTrack;
        public int MissingAtOrigin;
        public RemoteSourceKind SourceKind;
        public string Extension = "";
        public TaskCompletionSource? BlockAudioOpening;
        internal Func<CancellationToken, Task>? CatalogProbe;
        internal WebDavConnection? LiveConnection;
        internal readonly Dictionary<int, LiveTrack> LiveSources = [];
        internal TaskCompletionSource? StalledPreload;
        internal sealed record LiveTrack(RemoteSourceKind Kind, RemoteTrack Row, Func<CancellationToken, Task> Probe,
            Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> Open);
        public static RemoteTrack CreateTrack(int sourceId, WebDavEntry entry, bool missing, string extension, string path) => new()
        {
            SourceId = sourceId, Href = entry.Href, ETag = entry.ETag, Length = entry.Length,
            Modified = entry.Modified?.ToString("O") ?? "", Missing = missing, Extension = extension, ResourcePath = path
        };
        internal RemoteSources.SourcePluginHealthState Health = RemoteSources.SourcePluginHealthState.Ready;
        internal RemoteSources.SourcePluginHealthState GetSourceHealth(WebDavSource source) => Health;
        internal Task<bool> TryBindPluginAudioVersionAsync(WebDavSource source, WebDavEntry entry, string etag, CancellationToken token)
            => Task.FromResult(false);
        internal RemoteSources.MusicSourceProviderDescriptor? Descriptor;
        internal RemoteSources.MusicSourceProviderDescriptor? GetProviderDescriptor(WebDavSource source) =>
            GetProviderDescriptor(source.EffectiveProviderId);
        internal RemoteSources.MusicSourceProviderDescriptor? GetProviderDescriptor(string id) =>
            Descriptor?.Id == id ? Descriptor : null;
        public int Connects;
        public event Action<int, bool>? SourceAvailabilityChanged;
        internal event Action<int, bool>? PlaybackSourceChanged;
        internal CancellationToken StoppingToken => _stop.Token;
        public void Attach(AppViewModel state) => _library = state;
        public WebDavConnection Connect(WebDavSource source)
        {
            Interlocked.Increment(ref Connects);
            if (RejectCredentials) throw new InvalidOperationException("cached playback requested credentials");
            return LiveConnection ?? new(new Uri(Root), "", "");
        }
        public Task<(WebDavSource Source, RemoteTrack Track)> ResolveAsync(Music music)
        {
            if (music.Id == MissingTrack)
                return Task.FromException<(WebDavSource, RemoteTrack)>(new WebDavException("ResourceMissing"));
            if (LiveSources.TryGetValue(music.SourceId, out var configured))
                return Task.FromResult((database.DownloadSource ?? new WebDavSource { Id = music.SourceId, Kind = configured.Kind }, configured.Row));
            return Task.FromResult((new WebDavSource { Id = music.SourceId, Kind = SourceKind },
                CreateTrack(music.SourceId, Entry, music.Id == MissingAtOrigin, Extension, music.Path)));
        }
        public static string GetResourceIdentity(RemoteTrack track) => RemoteTrackResource.Identity(track);
        private Task<bool> IsCurrentSourceAsync(WebDavSource source) => Task.FromResult(true);
        private Task ProbeCatalogAsync(WebDavSource source, CancellationToken token) =>
            CatalogProbe?.Invoke(token) ?? (LiveSources.TryGetValue(source.Id, out var live) ? live.Probe(token) : transport.ProbeAsync(Connect(source), token));
        public Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> CreateAudioOpener(WebDavSource source, RemoteTrack track)
        {
            var connection = new Lazy<WebDavConnection>(() => Connect(source));
            return async (start, end, foreground, token) =>
            {
                if (BlockAudioOpening is { } gate)
                {
                    gate.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
                if (!foreground && StalledPreload is { } stalled)
                {
                    stalled.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
                if (LiveSources.TryGetValue(source.Id, out var live))
                    return await live.Open(start, end, foreground, token).ConfigureAwait(false);
                return await transport.OpenAsync(connection.Value, track.Href, start, end, foreground, token).ConfigureAwait(false);
            };
        }
        public static WebDavEntry ToEntry(RemoteTrack track) => RemoteTrackResource.Entry(track);
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            Task[] pending;
            lock (_gate) pending = [.. _probeWork];
            await Task.WhenAll(pending);
            _stop.Dispose();
        }
    }
}
namespace WinUIMusicPlayer.Utils
{
    public static class WebDavText { public static string Error(string code) => code; }
}
