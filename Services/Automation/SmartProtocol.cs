using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record SmartCommand(string Command, int? PlaylistId = null, string? Name = null, string? Input = null,
    string? Genre = null, int? MinBitDepth = null, int? NotPlayedDays = null, int? Limit = null,
    int? SourceId = null, bool? Favorite = null, bool Dynamic = false, string? Schedule = null,
    bool Apply = false, string? PlanHash = null, string? PlanToken = null)
{
    internal bool Generate => Command == "playlists generate";
    internal bool Set => Command == "playlists rule-set";
    internal bool Detach => Command == "playlists rule-detach";
    internal bool Get => Command == "playlists rule-get";

    internal void Validate()
    {
        bool filters = Genre != null || MinBitDepth != null || NotPlayedDays != null || SourceId != null || Favorite != null;
        if (!SmartActions.Descriptions.Any(d => d.Command == Command) ||
            Generate != (PlaylistId == null) || PlaylistId <= 0 || Generate != (Name != null) ||
            Name != null && (string.IsNullOrWhiteSpace(Name) || Name.Trim().Length > 256 || Name.Any(char.IsControl)) ||
            !Generate && (filters || Limit != null || Dynamic) ||
            Set && Input == null || Input != null && (!Generate && !Set || filters ||
                Input.Length is 0 or > 32767 || Input.Any(char.IsControl) || !Path.IsPathFullyQualified(Input) ||
                Input.Split('/', '\\').Contains("..") || !Path.GetExtension(Input).Equals(".json", StringComparison.OrdinalIgnoreCase)) ||
            Schedule != null && (!Dynamic && !Set || Schedule is not ("manual" or "on-library-change" or "daily")) ||
            Genre != null && !SmartRule.ValidText(Genre) || MinBitDepth is < 1 or > 64 ||
            NotPlayedDays is < 0 or > 36500 || SourceId < 0 || Limit is < 1 or > 500 ||
            (Apply ? Get || PlanHash is not { Length: 64 } || PlanHash.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0 ||
                PlanToken is not { Length: > 0 and <= 2048 } : PlanHash != null || PlanToken != null))
            throw new InvalidDataException("invalid_arguments");
    }
}

internal sealed record SmartCondition(string Field, string Op, JsonElement Value);
internal sealed record SmartSort(string Field, string Direction);
internal sealed record SmartRule(int Version, SmartCondition[]? All = null, SmartCondition[]? Any = null,
    SmartSort[]? OrderBy = null, int? Limit = null)
{
    internal static bool ValidText(string value) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= 128 && !value.Any(char.IsControl);

    internal SmartRule Normalize(int? limit = null)
    {
        if (Version != 1 || (All == null) == (Any == null) || (All ?? Any) is not { Length: <= 16 } conditions ||
            Any is { Length: 0 } || OrderBy is { Length: 0 or > 3 } || Limit != null && limit != null ||
            (Limit ?? limit) is < 1 or > 500)
            throw new InvalidDataException("invalid_arguments");

        foreach (var c in conditions)
        {
            if (c == null || !Valid(c)) throw new InvalidDataException("invalid_arguments");
        }
        if (OrderBy != null && (OrderBy.Any(o => o == null ||
            o.Field is not ("lastPlayed" or "title" or "artist" or "year") ||
            o.Direction is not ("asc" or "desc")) || OrderBy.DistinctBy(o => o.Field).Count() != OrderBy.Length))
            throw new InvalidDataException("invalid_arguments");
        return this with { Limit = Limit ?? limit ?? 50, OrderBy = OrderBy ?? [new("lastPlayed", "asc")] };
    }

    private static bool Valid(SmartCondition c)
    {
        if (c.Field is "genre" or "format")
            return c.Op is "eq" or "contains" && c.Value.ValueKind == JsonValueKind.String && ValidText(c.Value.GetString()!);
        if (c.Field is "hasHistory" or "favorite")
            return c.Op == "eq" && c.Value.ValueKind is JsonValueKind.True or JsonValueKind.False;
        if (c.Op is not ("eq" or "gte" or "lte" or "gt" or "lt") || c.Value.ValueKind != JsonValueKind.Number ||
            !c.Value.TryGetInt32(out int n)) return false;
        return c.Field switch
        {
            "bitDepth" => n is >= 1 and <= 64,
            "notPlayedDays" => n is >= 0 and <= 36500,
            "year" => n is >= 1 and <= 9999,
            "sourceId" => c.Op == "eq" && n >= 0,
            _ => false
        };
    }
}

internal sealed record SmartTrack(int MusicId, int SongId, int SourceId);
internal sealed record SmartResult(SmartRule Rule, string Schedule, bool Dynamic, int? PlaylistId = null,
    int? RuleVersion = null, string? MaterializedHash = null, long? LastRun = null,
    string? PauseReason = null, string? NextTrigger = null, long? AsOf = null,
    int? MatchedCount = null, int? SelectedCount = null, int? TruncatedCount = null, SmartTrack[]? Sample = null,
    int? AddedCount = null, int? RemovedCount = null, int? RetainedCount = null, int? MovedCount = null,
    int? ReplacedCount = null, bool? Changed = null, string? PlanHash = null, string? PlanToken = null, long? ExpiresAt = null);

internal static partial class SmartActions
{
    internal static readonly CommandDescription[] Descriptions =
    [
        new("playlists generate", Execution.Extension),
        new("playlists rule-get", Execution.Extension),
        new("playlists rule-set", Execution.Extension, Access: 3, Mutates: true),
        new("playlists refresh", Execution.Extension, Access: 3, Mutates: true),
        new("playlists rule-detach", Execution.Extension, Access: 3, Mutates: true)
    ];

    internal static CommandDescription Describe(Query query, CommandDescription description)
    {
        if (query.Smart!.Apply != (query.RequestId != null) || query.RequestId != null && !BatchCommand.ValidId(query.RequestId))
            throw new InvalidDataException("invalid_arguments");
        return description with { Mutates = query.Smart.Apply, Access = query.Smart.Apply ? 3 : description.Access };
    }
}
