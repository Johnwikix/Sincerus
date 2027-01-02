using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record FavoritesCommand(
    string Action,
    string? Search = null,
    bool? IncludeRemote = null,
    int? Offset = null,
    int? Limit = null,
    int[]? MusicIds = null,
    string? OutputPath = null,
    bool? Overwrite = null,
    string? Path = null,
    bool? Apply = null)
{
    internal const int MaxIds = 500;
    internal const int MaxPageLimit = 500;
    internal const int MaxPathLength = 1024;
    internal const int MaxSearchLength = 128;

    [JsonIgnore]
    internal bool Writes => Action != "list";

    [JsonIgnore]
    internal bool Mutates => Action is "add" or "remove" or "reorder" ||
        (Action == "export-m3u8" && OutputPath != null) ||
        (Action == "import-m3u8" && Apply == true);

    [JsonIgnore]
    internal bool UsesExtendedTimeout => Action is "import-m3u8" or "export-m3u8";

    internal void Validate()
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        void RequireOnly(bool valid) { if (!valid) throw Invalid(); }

        switch (Action)
        {
            case "list":
                RequireOnly(MusicIds == null && OutputPath == null && Overwrite == null &&
                    Path == null && Apply == null);
                if (Search != null && (string.IsNullOrWhiteSpace(Search) || Search.Length > MaxSearchLength || Search.Any(char.IsControl)))
                    throw Invalid();
                if (Offset is < 0) throw Invalid();
                if (Limit is < 1 or > MaxPageLimit) throw Invalid();
                break;

            case "add":
            case "remove":
            case "reorder":
                RequireOnly(MusicIds != null && Search == null && IncludeRemote == null &&
                    Offset == null && Limit == null && OutputPath == null && Overwrite == null &&
                    Path == null && Apply == null);
                ValidateIds(MusicIds!, unique: Action is "remove" or "reorder");
                break;

            case "export-m3u8":
                RequireOnly(Search == null && IncludeRemote == null && Offset == null &&
                    Limit == null && MusicIds == null && Path == null && Apply == null);
                if (OutputPath != null && (string.IsNullOrWhiteSpace(OutputPath) || OutputPath.Length > MaxPathLength || OutputPath.Any(char.IsControl)))
                    throw Invalid();
                if (Overwrite == true && OutputPath == null) throw Invalid();
                break;

            case "import-m3u8":
                RequireOnly(Path != null && Search == null && IncludeRemote == null && Offset == null &&
                    Limit == null && MusicIds == null && OutputPath == null && Overwrite == null);
                if (string.IsNullOrWhiteSpace(Path) || Path!.Length > MaxPathLength || Path.Any(char.IsControl))
                    throw Invalid();
                break;

            default:
                throw Invalid();
        }
    }

    private static void ValidateIds(int[] ids, bool unique)
    {
        if (ids.Length is < 1 or > MaxIds) throw new InvalidDataException("invalid_arguments");
        HashSet<int>? seen = unique ? new HashSet<int>(ids.Length) : null;
        foreach (int id in ids)
        {
            if (id <= 0 || (seen != null && !seen.Add(id)))
                throw new InvalidDataException("invalid_arguments");
        }
    }
}

internal sealed record FavoriteItemInfo(
    int Position,
    int Order,
    int MusicId,
    int SongId,
    string Title,
    string Artist,
    string Album,
    long DurationMs,
    int? SourceId = null,
    int? CueTrackNo = null,
    string? Format = null,
    int? SampleRate = null,
    int? BitDepth = null);

internal sealed record FavoriteM3u8ExportInfo(
    int TotalCount,
    int WrittenCount,
    int SkippedCount,
    string? Content = null,
    string? OutputPath = null,
    long? WrittenBytes = null);

internal sealed record FavoriteM3u8ImportInfo(
    bool Applied,
    string SourcePath,
    int NewCount,
    int AlreadyFavoriteCount,
    int DuplicateCount,
    int UnmatchedCount,
    int AmbiguousCount,
    int UnverifiedRemoteCount,
    int? AddedCount = null,
    int? RejectedCount = null);

internal sealed record FavoritesResult(
    string Action,
    List<FavoriteItemInfo>? Items = null,
    int? Total = null,
    int? Offset = null,
    int? Limit = null,
    bool? HasMore = null,
    List<int>? ChangedMusicIds = null,
    List<int>? SkippedMusicIds = null,
    List<int>? InvalidMusicIds = null,
    int? UpdatedCount = null,
    FavoriteM3u8ExportInfo? Export = null,
    FavoriteM3u8ImportInfo? Import = null,
    string? SyncState = null);
