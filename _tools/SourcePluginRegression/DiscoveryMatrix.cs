using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;

namespace SourcePluginRegression;

// The scanner and Jint execute the same local packages for the service and SQLite/IPC gates.
// Only the host supplies a loopback origin, after reopening the saved playlist.
internal sealed class DiscoveryMatrix : IDisposable
{
    internal static readonly string[] Cases = ["legacy", "aggregate", "flat", "active", "bad", "no-ui", "off"];
    internal const string Id = "fixture.gallery";
    internal readonly JintMusicSourceProvider Provider;
    internal readonly string Scenario;
    internal string Metadata => $"{{\"take\":\"{Scenario}\"}}";
    internal int Hertz => 330 + 30 * Array.IndexOf(Cases, Scenario);

    private readonly CompiledSourcePluginPayload _payload;
    private readonly HostHttpProxy _http;
    private readonly JintPluginRuntimePool _pool;
    internal JintPluginRuntimePool Pool => _pool;

    private const string Script = """
        const meta = JSON.stringify({take:'@case@'});
        const song = { id:"same", title:"雨落松林", artist:"山林电台", kind:"track",
          isPlayable:true, durationMs:8000, codec:"wav", extraMeta:meta };
        function safe(input) {
          for (const field of ["playlistId","targetId","favorite","isFavorite","songId","musicId","memberships"])
            if (field in input) throw Error("personal information in plugin envelope");
        }
        export function probe() { return true; }
        export function search(ctx,input) {
          safe(input);
          if (input.query === "invalid") return {items:[
            {...song,id:""}, {...song,id:"x".repeat(513)}, {...song,isPlayable:false},
            {...song,kind:"album"}, {...song,kind:"artist"}, {...song,kind:"playlist"},
            {...song,kind:"alien"}, {...song,kind:undefined}, {...song,isLiveStream:true},
            {...song,albumId:"x".repeat(513)}]};
          if (input.query !== "声景") throw Error("query");
          return {items:[song,{id:"station",title:"溪水",kind:"radio",artist:"artist",subtitle:"live subtitle",
            tags:["field","water"],isPlayable:true,isLiveStream:true},
            {id:"artist2",title:"林间",kind:"artist",isPlayable:false},song]};
        }
        export function browse(ctx,input) {
          safe(input);
          if (input.nodeId !== null || input.pageSize !== 20) throw Error("synthetic node");
          if (input.cursor === null) return {items:[song], nextCursor:"opaque/00A"};
          if (input.cursor === "opaque/00A") return {items:[{...song,id:"second"}]};
          throw Error("cursor");
        }
        export function getCollection(ctx,input) {
          safe(input);
          return {meta:{id:input.collectionId === "wrong" ? "another" : input.collectionId,
            kind:input.kind, title:"Test", isPlayable:false},
            tracks:[song, {id:"not-a-song",kind:"album",isPlayable:false}, song]};
        }
        export function resolveStream(ctx,input) {
          safe(input);
          if (input.trackId !== "same" || input.extraMeta !== meta || input.reason !== "play" ||
              input.preferredQuality !== "auto") throw Error("stored identity");
          return {url:input.config.origin, length:1536044, canSeek:true, extension:".wav"};
        }
        """;

    private const string Layout = """
        {"pages":[
          {"id":"home","data":"browse","blocks":[{"id":"s","type":"sections","bind":"sections","view":"shelf","onItem":"primary","onMore":"openNode"}]},
          {"id":"search","data":"search","blocks":[{"id":"hits","type":"items","bind":"items","view":"list","onItem":"primary"}]}
        ]}
        """;

    internal DiscoveryMatrix(string root, string scenario, bool reopen = false)
    {
        Scenario = scenario;
        string parent = Path.Combine(root, "matrix-" + scenario);
        string dir = Directory.CreateDirectory(Path.Combine(parent, Id)).FullName;
        bool hasUi = scenario is not ("legacy" or "no-ui");
        string declaration = hasUi ? ""","ui":{"version":1,"entry":"ui.json"}""" : "";
        string manifest = $$$"""
            {"id":"fixture.gallery","schemaVersion":{{{(scenario == "legacy" ? 2 : 3)}}},"minHostVersion":"1.5.0",
             "name":{"default":"Discovery fixture"},"entry":"source.js","catalogMode":"ondemand",
             "permissions":{"hosts":["127.0.0.1"],"allowPrivateNetwork":true},
             "capabilities":{"onDemand":{"searchTracks":true,"searchArtists":true,"liveStreams":true,"browse":true}}{{{declaration}}}}
            """;
        if (!reopen)
        {
            File.WriteAllText(Path.Combine(dir, "manifest.json"), manifest);
            File.WriteAllText(Path.Combine(dir, "source.js"), Script.Replace("@case@", scenario));
            if (hasUi) File.WriteAllText(Path.Combine(dir, "ui.json"),
                scenario == "bad" ? Layout.Replace("\"bind\":\"items\"", "\"bind\":\"invalid\"") : Layout);
        }
        var result = new SourcePluginScanner(new(1, 5, 0, 0)).Scan(parent);
        if (!result.Payloads.TryGetValue(Id, out var payload)) throw new InvalidOperationException(result.Descriptors.Single().ErrorMessage);
        _payload = payload;
        _http = new HostHttpProxy(new WebProxy());
        _pool = new JintPluginRuntimePool(_http, NullLogger.Instance);
        Provider = new(payload, _pool, _http);
    }

    internal WebDavSource CreateSource(int id = 0) => new()
    {
        Id = id, Kind = RemoteSourceKind.Plugin, Name = "matrix-" + Scenario, ProviderId = Id,
        IncludeInGlobalSearch = true, Enabled = true, ApprovedPermissionsHash = Provider.Descriptor.PermissionsHash
    };

    internal void Install(MusicSourceProviderRegistry registry) => registry.ReplacePlugins(
        [Provider.Descriptor], new Dictionary<string, IMusicSourceProvider> { [Id] = Provider }, new HashSet<string> { Id });

    internal Task<CatalogSession> ConnectAsync(WebDavSource source, Uri? origin = null) =>
        Provider.AuthenticateAsync(new SourceConnectionContext(source,
            new Dictionary<string, string> { ["origin"] = origin?.AbsoluteUri ?? "" },
            new Dictionary<string, string>(), "", "en"), default);

    public void Dispose()
    {
        _payload.Retire();
        _pool.Dispose();
        _http.Dispose();
    }
}
