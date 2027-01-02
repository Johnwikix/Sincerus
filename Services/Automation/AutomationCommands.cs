using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record CapabilityQuery(string? Command = null, bool Available = false, int Access = 3);
internal sealed record CapabilityResult(int? EffectiveTier, List<CommandCapability> Commands);
internal sealed record CommandCapability(string Command, string[] Routes, int MinTier, string McpAccess,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? AvailableNow,
    string? Reason, bool NeedsNetwork, bool NeedsEngine, bool Mutates, bool SupportsPreview,
    string? ReceiptKind, int Timeout, int? WriteTier = null, string? WriteMcpAccess = null, string[]? OnlineRequiredFor = null);

internal enum Execution { Library, Snapshot, Collection, Extension, Saved, Live }

internal sealed record CommandDescription(string Command, Execution Kind, int Access = 1, bool Mutates = false,
    bool Idempotent = true, bool OpenWorld = false, int Timeout = 30, bool NeedsNetwork = false, int? RequiredTier = null)
{
    internal int MinTier => RequiredTier ?? (Access == 1 ? 1 : 2);
    internal bool OnlineOnly => Kind == Execution.Live;
    internal bool OptionalWrite => Command is "convert" or "lyrics export-lrc" or "lyrics romanize" or "playlists generate" or "library doctor" or "library compact" or "playlists export-m3u8" or "favorites export-m3u8";
    internal int WriteTier => Command is "convert" or "lyrics export-lrc" ? 3 : 2;
    internal bool NeedsEngine => Command.StartsWith("playback ", StringComparison.Ordinal) ||
        Command.StartsWith("output ", StringComparison.Ordinal) || Command is "dsp preset-apply" or "dsp correction-apply" or "dsp bypass";
    internal bool SupportsPreview => Command is "convert" or "devices sync" or "devices sync-preview" or "playlists remote-delete" || Kind == Execution.Collection ||
        Command is "lyrics import" or "lyrics offset" or "lyrics romanize" or "output select" or
        "dsp preset-apply" or "dsp correction-apply" or "dsp bypass" or "playlists generate" or "playlists rule-set" or "playlists refresh" or "playlists rule-detach" or
        "covers set" or "covers reset" or "artists image-set" or "artists image-reset" or "maintenance cache-trim" || Command is "library compact" or "batch preview" or "batch undo-plan" or
        "settings set" or "settings reset" or "favorites import-m3u8";
    internal string? ReceiptKind => Command == "playlists remote-delete" ? "plan" : Command is "lyrics import" or "lyrics offset" or "lyrics romanize" ? "batch" :
        Command is "analysis retry" or "convert" or "devices sync" or "devices scan" or "maintenance scan-trigger" ? "job" :
        Kind == Execution.Extension && (Mutates || OptionalWrite) && Command != "maintenance cache-trim" ? (SupportsPreview ? "plan" : "job") :
        Kind == Execution.Collection ? "collection" : Mutates && Command.StartsWith("batch ", StringComparison.Ordinal) ? "batch" : null;
    internal string[]? OnlineRequiredFor => Command.StartsWith("devices ", StringComparison.Ordinal) ? ["mtp"] : Command is "settings set" or "settings reset" ? ["outside_startup_preferences"] :
        Command == "shaders diagnostics" ? ["runtime_status"] : Command == "settings get" ? ["live"] :
        Command == "maintenance cache-trim" ? ["audio", "all"] : Command == "maintenance sync-status" ? ["live"] : null;
    internal string Help => $"[{(OnlineOnly ? "live" : Kind == Execution.Snapshot ? "dual snapshot" : "dual")}, tier {MinTier}+, " +
        (OptionalWrite ? $"optional write at tier {WriteTier}+" : Mutates ? "changes state" : "read") + "]";
}

internal static class AutomationCommands
{
    // 每个可调用动作都需显式登记。MCP 的 playback_control 映射到五个独立动作。
    internal static readonly CommandDescription[] Catalog =
    [
        .. CatalogActions.Descriptions,
        .. ArtActions.Descriptions,
        .. DiscoveryActions.Descriptions,
        .. SmartActions.Descriptions,
        .. LyricActions.Descriptions,
        .. ControlActions.Descriptions,
        .. TransferActions.Descriptions,
        .. JobActions.Descriptions,
        new("capabilities", Execution.Snapshot),
        new("library status", Execution.Library),
        new("library compact", Execution.Library),
        new("tracks list", Execution.Library),
        new("lyrics missing", Execution.Library),
        new("lyrics export", Execution.Library, Access: 2),
        new("lyrics original-missing", Execution.Library),
        new("lyrics audio-export", Execution.Library, Access: 2, Timeout: 65),
        new("batch preview", Execution.Library),
        new("batch stage", Execution.Library, Access: 3, Mutates: true),
        new("batch seal", Execution.Library, Access: 3, Mutates: true),
        new("batch list", Execution.Library, Access: 3),
        new("batch show", Execution.Library, Access: 3),
        new("batch status", Execution.Library, Access: 3),
        new("batch apply", Execution.Library, Access: 3, Mutates: true, Idempotent: false),
        new("batch resume", Execution.Library, Access: 3, Mutates: true, Idempotent: false),
        new("batch pause", Execution.Library, Access: 3, Mutates: true),
        new("batch cancel", Execution.Library, Access: 3, Mutates: true),
        new("batch undo-plan", Execution.Library, Access: 3),
        new("batch undo", Execution.Library, Access: 3, Mutates: true, Idempotent: false),
        new("request status", Execution.Library, Access: 3),
        new("settings list", Execution.Saved),
        new("settings get", Execution.Saved),
        new("settings set", Execution.Saved, Access: 3, Mutates: true),
        new("settings reset", Execution.Saved, Access: 3, Mutates: true),
        new("playlists list", Execution.Snapshot),
        new("playlists get", Execution.Snapshot),
        new("playlists create", Execution.Collection, Access: 3, Mutates: true, Idempotent: false),
        new("playlists rename", Execution.Collection, Access: 3, Mutates: true),
        new("playlists delete", Execution.Collection, Access: 3, Mutates: true),
        new("playlists reorder", Execution.Collection, Access: 3, Mutates: true),
        new("playlists add-tracks", Execution.Collection, Access: 3, Mutates: true, Idempotent: false),
        new("playlists remove-tracks", Execution.Collection, Access: 3, Mutates: true),
        new("playlists reorder-tracks", Execution.Collection, Access: 3, Mutates: true),
        new("playlists export-m3u8", Execution.Collection, Access: 2),
        new("playlists import-m3u8", Execution.Collection, Access: 3, Mutates: true, Idempotent: false, Timeout: 65),
        new("playlists remote-list", Execution.Saved, OpenWorld: true, Timeout: 65, NeedsNetwork: true),
        new("playlists remote-pull", Execution.Saved, Access: 3, Mutates: true, Idempotent: false, OpenWorld: true, Timeout: 65, NeedsNetwork: true),
        new("playlists remote-publish", Execution.Saved, Access: 3, Mutates: true, OpenWorld: true, Timeout: 65),
        new("playlists remote-bind", Execution.Saved, Access: 3, Mutates: true, OpenWorld: true, Timeout: 65, NeedsNetwork: true),
        new("playlists remote-detach", Execution.Saved, Access: 3, Mutates: true, OpenWorld: true, Timeout: 65),
        new("playlists remote-delete", Execution.Saved, Access: 3, Mutates: true, OpenWorld: true, Timeout: 65, NeedsNetwork: true),
        new("playlists remote-sync", Execution.Saved, Access: 3, Mutates: true, Idempotent: false, OpenWorld: true, Timeout: 65, NeedsNetwork: true),
        new("playback status", Execution.Live),
        new("playback queue-list", Execution.Live),
        new("playback play", Execution.Live, Access: 3, Mutates: true, Idempotent: false),
        new("playback pause", Execution.Live, Access: 3, Mutates: true, Idempotent: false),
        new("playback toggle", Execution.Live, Access: 3, Mutates: true, Idempotent: false),
        new("playback next", Execution.Live, Access: 3, Mutates: true, Idempotent: false),
        new("playback previous", Execution.Live, Access: 3, Mutates: true, Idempotent: false),
        new("playback seek", Execution.Live, Access: 3, Mutates: true),
        new("playback volume", Execution.Live, Access: 3, Mutates: true),
        new("playback mode", Execution.Live, Access: 3, Mutates: true),
        new("playback start", Execution.Live, Access: 3, Mutates: true),
        new("playback queue-add", Execution.Live, Access: 3, Mutates: true, Idempotent: false),
        new("playback queue-remove", Execution.Live, Access: 3, Mutates: true),
        new("playback queue-reorder", Execution.Live, Access: 3, Mutates: true),
        new("playback queue-clear", Execution.Live, Access: 3, Mutates: true, Idempotent: false),
        new("stats summary", Execution.Snapshot),
        new("stats report", Execution.Snapshot),
        new("stats history", Execution.Snapshot),
        new("stats unplayed", Execution.Snapshot),
        new("stats audio-profile", Execution.Snapshot),
        new("favorites list", Execution.Snapshot),
        new("favorites add", Execution.Collection, Access: 3, Mutates: true),
        new("favorites remove", Execution.Collection, Access: 3, Mutates: true),
        new("favorites reorder", Execution.Collection, Access: 3, Mutates: true),
        new("favorites export-m3u8", Execution.Collection, Access: 2, Timeout: 65),
        new("favorites import-m3u8", Execution.Collection, Access: 3, Mutates: true, Timeout: 65),
        new("versions list", Execution.Snapshot),
        new("versions get", Execution.Snapshot),
        new("versions set-preferred", Execution.Collection, Access: 3, Mutates: true),
        new("shaders list", Execution.Saved),
        new("shaders get", Execution.Saved),
        new("shaders diagnostics", Execution.Saved),
        new("shaders reload", Execution.Live, Access: 3, Mutates: true, Timeout: 65),
        new("shaders select", Execution.Live, Access: 3, Mutates: true),
        new("shaders set-params", Execution.Live, Access: 3, Mutates: true),
        new("shaders reset-params", Execution.Live, Access: 3, Mutates: true),
        new("maintenance sources", Execution.Extension),
        new("maintenance scan-status", Execution.Saved),
        new("maintenance scan-trigger", Execution.Saved, Access: 3, Mutates: true, Idempotent: false, OpenWorld: true, NeedsNetwork: true),
        new("maintenance sync-status", Execution.Saved, OpenWorld: true),
        new("maintenance sync-issues", Execution.Saved, OpenWorld: true),
        new("maintenance sync-resolve", Execution.Saved, Access: 3, Mutates: true, OpenWorld: true, Timeout: 65),
        new("maintenance analysis-status", Execution.Live),
        new("maintenance cache-stats", Execution.Extension),
        new("maintenance cache-trim", Execution.Extension, Access: 3, Mutates: true, Timeout: 65),
    ];

    private static readonly Dictionary<string, CommandDescription> Index = Catalog.ToDictionary(c => c.Command, StringComparer.Ordinal);

    internal static bool IsKnown(string command) => command.Length <= 64 && Index.ContainsKey(command);

    internal static CommandDescription ForTool(string name)
    {
        if (name == "playback_control") return Index["playback play"];
        int split = name.IndexOf('_');
        return Index[split < 0 ? name : name[..split] + " " + name[(split + 1)..].Replace('_', '-')];
    }

    internal static CommandDescription Describe(Query query)
    {
        query.Validate();
        if (query.Jobs?.Worker == true) return JobActions.WorkerDescription;
        string command = query.Command switch
        {
            "catalog" => query.Catalog!.Command,
            "art" => query.Art!.Command,
            "smart" => query.Smart!.Command,
            "lyric" => query.Lyric!.Command,
            "control" => query.Control!.Command,
            "transfer" => query.Transfer!.Command,
            "discovery" => query.Discovery!.Command,
            "jobs" => query.Jobs!.Command,
            "capabilities" => "capabilities",
            "status" => "library status",
            "compact" => "library compact",
            "tracks" => "tracks list",
            "missing" or "original_missing" or "export" or "audio_export" => "lyrics " + query.Command.Replace('_', '-'),
            "preview" => "batch preview",
            "batch" when query.Batch!.Action == "request" => "request status",
            _ => query.Command + " " + (query.Batch?.Action ?? query.Settings?.Action ?? query.Playlist?.Action ??
                query.Playback?.Action ?? query.Stats?.Action ?? query.Favorites?.Action ?? query.Versions?.Action ??
                query.Shaders?.Action ?? query.Maintenance?.Action)
        };
        if (!Index.TryGetValue(command, out var description)) throw new InvalidDataException("invalid_arguments");
        if (query.Catalog != null && CatalogActions.Descriptions.Contains(description))
            return CatalogActions.Describe(query, description);
        if (query.Art != null && ArtActions.Descriptions.Contains(description))
            return ArtActions.Describe(query, description);
        if (query.Lyric != null && LyricActions.Descriptions.Contains(description))
            return LyricActions.Describe(query, description);
        if (query.Control != null && ControlActions.Descriptions.Contains(description))
            return ControlActions.Describe(query, description);
        if (query.Transfer != null && TransferActions.Descriptions.Contains(description))
            return TransferActions.Describe(query, description);
        if (query.Smart != null && SmartActions.Descriptions.Contains(description))
            return SmartActions.Describe(query, description);
        if (query.Discovery != null && DiscoveryActions.Descriptions.Contains(description))
            return DiscoveryActions.Describe(query, description);
        if (query.Jobs != null && JobActions.Descriptions.Contains(description)) return description;
        if (query.Command is "catalog" or "art" or "jobs" or "discovery" or "smart" or "lyric" or "control" or "transfer") throw new InvalidDataException("invalid_arguments");
        if (query.Maintenance?.Action == "scan-trigger" || query.Playlist?.Action == "remote-delete")
        {
            if (query.IfRevision != null || query.DryRun || query.RequestId != null && !BatchCommand.ValidId(query.RequestId) ||
                query.RequestId != null && query.Maintenance is { FolderId: null, Scope: not "local", Network: not "allow" } ||
                query.Playlist is {} remote && (remote.Apply == true) != (query.RequestId != null))
                throw new InvalidDataException("invalid_arguments");
            if (query.Playlist is { SnapshotToken: not null, Apply: not true }) return description with { Mutates = false };
            if (query.Maintenance is { Scope: "local" } or { FolderId: not null })
                return description with { NeedsNetwork = false };
            return description;
        }
        if (query.RequestId != null || query.IfRevision != null || query.DryRun)
        {
            if (description.Kind != Execution.Collection ||
                query.RequestId != null && !BatchCommand.ValidId(query.RequestId) ||
                query.IfRevision is { } revision && (revision.Length != 64 || revision.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0) ||
                query.DryRun && query.Favorites?.Apply == true ||
                query.RequestId != null && description.OptionalWrite && query.Playlist?.OutputPath == null && query.Favorites?.OutputPath == null)
                throw new InvalidDataException("invalid_arguments");
            if (query.DryRun)
                return description with { Mutates = false, Access = 3 };
        }
        if (query.Maintenance?.DryRun == true) return description with { Mutates = false };
        if (query.Playlist is { Action: "remote-list", SourceId: null } ||
            query.Maintenance is { Action: "scan-trigger", Scope: "local" } or { Action: "scan-trigger", FolderId: not null })
            return description with { NeedsNetwork = false };
        if (description.OptionalWrite && (query.Compact?.Mutates == true || query.Playlist?.OutputPath != null ||
            query.Favorites?.OutputPath != null))
            return description with { Access = 3, Mutates = true };
        if (query.Maintenance is { Action: "sync-status", View: not "saved" } || query.Shaders is { Action: "diagnostics", Static: not true } || query.Settings?.View == "live")
            return description with { Kind = Execution.Live };
        if (query.Settings?.DryRun == true || query.Favorites is { Action: "import-m3u8", Apply: not true })
            return description with { Mutates = false };
        if (query.Command == "preview" && query.Items!.Any(item => item.Advanced))
            return description with { Access = 3 };
        if (query.Command == "preview" && query.Items!.Any(item => item.IsLyricsProposal || item.Lines != null))
            return description with { Access = 2 };
        if (query.Command == "preview" && query.Items!.Any(item => item.TaskId != null))
            return description with { RequiredTier = 2 };
        return description;
    }

    internal static int EffectiveTier(Registration grant) => grant.Access switch
    {
        1 => 1,
        2 when grant.Policy.WriteUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds() => grant.Policy.AllowFileWrites ? 3 : 2,
        2 => 1,
        _ => 0
    };

    internal static void Authorize(CommandDescription description, Registration grant)
    {
        if (description.MinTier > EffectiveTier(grant)) throw new UnauthorizedAccessException();
    }

    // 只读请求可能在转码或读取大页时跨过旧授权的截止时间。低档查询在高档时也可能带有路径。
    internal static void RecheckRead(CommandDescription description, Registration grant, int initialTier)
    {
        if (description.Mutates) return;
        Authorize(description, grant);
        if (EffectiveTier(grant) != initialTier) throw new UnauthorizedAccessException();
    }

    internal static Reply Discover(CapabilityQuery options, int? tier, bool online)
    {
        List<CommandCapability> commands = [];
        foreach (var action in Catalog)
        {
            if (options.Command != null && options.Command != action.Command ||
                options.Access < action.Access || tier < action.MinTier)
                continue;
            bool? available = tier == null ? null : online || !action.OnlineOnly;
            if (options.Available && available != true) continue;
            bool canWrite = action.OptionalWrite && options.Access >= 3 && (tier == null || tier >= action.WriteTier);
            commands.Add(new(action.Command, action.OnlineOnly ? ["online"] : ["online", "offline"], action.MinTier,
                action.Access switch { 1 => "read", 2 => "export", _ => "write" },
                available, available == false ? "online_required" : null, action.NeedsNetwork, action.NeedsEngine,
                action.Mutates, action.SupportsPreview, action.ReceiptKind, action.Timeout,
                canWrite ? action.WriteTier : null, canWrite ? "write" : null, action.OnlineRequiredFor));
        }
        return new("ok", Capabilities: new(tier, commands));
    }

    // 调用者拥有事务与句柄。只允许已校验的快照动作进入，语句及取消回调均在归还连接前释放。
    internal static Reply ReadSnapshot(sqlite3 db, Query query, Registration grant, bool online, CancellationToken token)
    {
        int tier = EffectiveTier(grant);
        Reply? result = null;
        LibraryCompact.WithProgressHandler(db, token, () =>
        {
            new LibraryReader(query, grant).CheckAccess(db);
            result = query.Command switch
            {
                "capabilities" => Discover(query.Capabilities!, tier, online),
                "stats" => StatsQueries.Execute(db, query, grant, token),
                "playlists" or "favorites" or "versions" => AutomationCollectionQueries.Execute(db, query, grant, token),
                _ => throw new InvalidDataException("invalid_arguments")
            };
            if (query.CollectionMetadata && (query.Favorites?.Action == "list" || query.Versions?.Action == "get"))
                result = result with { Revision = AutomationFavoriteEdits.Revision(db, query, token) };
        });
        token.ThrowIfCancellationRequested();
        if (tier != EffectiveTier(grant)) throw new UnauthorizedAccessException();
        return result!;
    }
}
