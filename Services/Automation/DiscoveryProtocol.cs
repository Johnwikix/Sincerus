using System;
using System.Collections.Generic;
using System.IO;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record DiscoveryCommand(string Command, int? MusicId = null, int? SourceId = null, int? Limit = null,
    string? Cursor = null, string? State = null, bool? Favorite = null, int? ExcludePlayedDays = null,
    string? Fallback = null, int? Batch = null, int? OlderThanDays = null, int? SeedMusicId = null,
    string? ContextToken = null)
{
    internal const int MaxDays = 365000;

    internal void Validate(string? requestId)
    {
        if (MusicId <= 0 || SeedMusicId <= 0 || SourceId < 0 || Batch < 0 ||
            ExcludePlayedDays is < 0 or > MaxDays || OlderThanDays is < 0 or > MaxDays ||
            Limit is < 1 or > 200 || Command != "analysis missing" && Limit > 100 ||
            State is not (null or "missing" or "stale" or "failed" or "unsupported") ||
            Fallback is not (null or "tags") || Cursor?.Length is 0 or > 4096 || ContextToken?.Length is 0 or > 4096 ||
            (requestId != null) != (Command == "analysis retry") || requestId != null && !BatchCommand.ValidId(requestId))
            throw new InvalidDataException("invalid_arguments");

        var empty = new DiscoveryCommand(Command);
        var filters = empty with { SourceId = SourceId, Favorite = Favorite, Limit = Limit, ExcludePlayedDays = ExcludePlayedDays };
        DiscoveryCommand? accepted = Command switch
        {
            "analysis get" when MusicId.HasValue => empty with { MusicId = MusicId },
            "analysis missing" => empty with { SourceId = SourceId, State = State, Limit = Limit, Cursor = Cursor },
            "analysis retry" => empty,
            "recommend similar" when MusicId.HasValue => filters with { MusicId = MusicId, Fallback = Fallback },
            "recommend personal" => filters with { Batch = Batch },
            "recommend rediscover" => filters with { OlderThanDays = OlderThanDays },
            "recommend explain" when MusicId.HasValue => filters with
            {
                MusicId = MusicId, SeedMusicId = SeedMusicId, ContextToken = ContextToken, Fallback = Fallback, Batch = Batch
            },
            _ => null
        };
        if (accepted != this || Command == "recommend explain" && ContextToken == null &&
            (SeedMusicId == null ? Fallback != null : Batch != null))
            throw new InvalidDataException("invalid_arguments");
    }
}

internal sealed record DiscoveryResult(string Command, bool? Enabled = null, string? State = null,
    FeatureStatus? Track = null, List<FeatureStatus>? Tracks = null, string? Cursor = null,
    int? CheckedCount = null, int? MissingCount = null, int? StaleCount = null, int? FailedCount = null,
    DateTime? FailureCutoff = null, List<DiscoveryItem>? Items = null, DiscoveryItem? Explanation = null,
    string[]? SignalsUsed = null, string[]? SignalsUnavailable = null, bool? IsColdStart = null,
    DateTime? AsOf = null, int? AlgorithmVersion = null, string? ContextToken = null, string? ShortfallReason = null);

internal sealed record FeatureStatus(int MusicId, int SongId, string State, int? FeatureVersion = null,
    bool? FingerprintMatches = null, DateTime? RetryAfter = null);

internal sealed record DiscoveryItem(int MusicId, int SongId, int? Rank, string Reason, string[] Evidence,
    double? Score = null);
