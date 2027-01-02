using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.Recommendations
{
    // The real recommendation and library-write partial is outside this read-only service fixture.
    public interface ICommunityRecommendationSource { }
}

namespace WinUIMusicPlayer.Utils
{
    internal static class WebDavText
    {
        public static string Error(string code) => code;
    }
}

namespace WinUIMusicPlayer.Services
{
    // Replacing a configuration returns an independent object, as a fresh SQLite query would.
    public sealed class MusicDatabaseService
    {
        public event Action? PinnedRadioStationsChanged { add { } remove { } }
        internal readonly Dictionary<int, WebDavSource> Sources = [];
        internal int Reads;
        internal Action<int>? AfterRead;

        public Task<WebDavSource?> GetRemoteSourceAsync(int id)
        {
            var snapshot = Sources.GetValueOrDefault(id);
            int count = Interlocked.Increment(ref Reads);
            AfterRead?.Invoke(count);
            return Task.FromResult(snapshot);
        }
    }

    public sealed class WebDavLibraryService(MusicDatabaseService database, MusicSourceProviderRegistry registry)
    {
        public event Action? SourcesChanged;
        internal void NotifyChanged() => SourcesChanged?.Invoke();
        internal int Reconnected;
        internal Action<CatalogSession>? Connected;

        internal Task<List<WebDavSource>> GetEnabledSourcesByModeAsync(SourceCatalogMode mode, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(database.Sources.Values.Where(s => TryGetOnDemandProvider(s)?.Descriptor.CatalogMode == mode).ToList());
        }

        internal MusicSourceProviderDescriptor? GetProviderDescriptor(WebDavSource source) =>
            registry.TryGetDescriptor(source.EffectiveProviderId);

        internal IOnDemandSourceProvider? TryGetOnDemandProvider(WebDavSource source) =>
            source.Enabled && source.Kind == RemoteSourceKind.Plugin && registry.GetSourceHealth(source) == SourcePluginHealthState.Ready
                ? registry.TryGetPluginProvider(source.EffectiveProviderId) as IOnDemandSourceProvider
                : null;

        internal async Task<CatalogSession> ConnectPluginSessionAsync(WebDavSource source, IMusicSourceProvider provider, CancellationToken token)
        {
            var session = await provider.AuthenticateAsync(new SourceConnectionContext(source, new Dictionary<string, string>(),
                new Dictionary<string, string>(), "", "en"), token);
            Connected?.Invoke(session);
            return session;
        }

        internal void ForgetPluginSession(WebDavSource source) => Reconnected++;
    }
}

namespace SourcePluginRegression
{
    internal sealed record Request(int Source, string Method, string? Value, string Kind, string? Cursor, int Size);

    internal sealed class DiscoveryProvider(MusicSourceProviderDescriptor descriptor) : IOnDemandSourceProvider
    {
        public MusicSourceProviderDescriptor Descriptor => descriptor;
        internal readonly System.Collections.Concurrent.ConcurrentQueue<Request> Calls = new();
        internal Func<Request, CancellationToken, Task<OnDemandPage>> Reply = (request, _) =>
            Task.FromResult(new OnDemandPage([new("accepted", request.Kind, "fixture", "", "", true)]));
        internal Func<int, CancellationToken, Task<IReadOnlyList<string>>> Suggestions = (source, _) =>
            Task.FromResult<IReadOnlyList<string>>(["common", "s" + source]);
        private static int Id(CatalogSession session) => int.Parse(session.AccountId);

        public Task<CatalogSession> AuthenticateAsync(SourceConnectionContext context, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new CatalogSession(new Uri("https://unit.invalid"), "", "", context.Source.Id.ToString()));
        }

        public Task<IReadOnlyList<string>> SuggestAsync(CatalogSession session, string query, string kind, int limit, CancellationToken token)
        {
            Calls.Enqueue(new(Id(session), "suggest", query, kind, null, limit));
            return Suggestions(Id(session), token);
        }

        public Task<OnDemandPage> SearchAsync(CatalogSession session, string query, string kind, string? cursor, int pageSize, CancellationToken token)
            => SendAsync(new(Id(session), "search", query, kind, cursor, pageSize), token);

        public Task<OnDemandPage> BrowseAsync(CatalogSession session, string? nodeId, string? cursor, int pageSize, CancellationToken token)
            => SendAsync(new(Id(session), "browse", nodeId, "", cursor, pageSize), token);

        public async Task<OnDemandCollectionResult> GetCollectionAsync(CatalogSession session, string kind, string collectionId,
            string? cursor, int pageSize, CancellationToken token)
        {
            var page = await SendAsync(new(Id(session), "collection", collectionId, kind, cursor, pageSize), token);
            return new(new OnDemandItem(collectionId, kind, "entity", "", "", false), page.Items, page.NextCursor);
        }

        private Task<OnDemandPage> SendAsync(Request request, CancellationToken token)
        {
            Calls.Enqueue(request);
            return Reply(request, token);
        }

        public Task ProbeAsync(CatalogSession session, CancellationToken token) => throw new NotSupportedException();
        public Task<OnDemandItem?> GetTrackAsync(CatalogSession session, string trackId, CancellationToken token) => throw new NotSupportedException();
        public Task<ResolvedMediaStream> ResolveStreamAsync(CatalogSession session, string trackId, string? preferredQuality,
            string? extraMetaJson, string reason, CancellationToken token) => throw new NotSupportedException();
        public Task<WebDavResponse> OpenAudioAsync(CatalogSession session, string trackId, long? start, long? end,
            bool foreground, CancellationToken token) => throw new NotSupportedException();
        public Task<WebDavResponse> OpenResolvedMediaAsync(CatalogSession session, ResolvedMediaStream media, long? start,
            long? end, bool foreground, CancellationToken token) => throw new NotSupportedException();
    }
}
