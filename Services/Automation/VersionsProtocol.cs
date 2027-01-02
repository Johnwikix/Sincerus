using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record VersionsCommand(
    string Action,
    int? SongId = null,
    int? MusicId = null,
    int? PreferredMusicId = null,
    bool? Clear = null,
    int? MinVersions = null,
    string? Search = null,
    int? Offset = null,
    int? Limit = null)
{
    internal const int MaxPageLimit = 200;
    internal const int MaxSearchLength = 128;

    [JsonIgnore]
    internal bool Writes => Action == "set-preferred";

    [JsonIgnore]
    internal bool Mutates => Writes;

    internal void Validate()
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        void RequireOnly(bool valid) { if (!valid) throw Invalid(); }

        switch (Action)
        {
            case "list":
                RequireOnly(SongId == null && MusicId == null && PreferredMusicId == null && Clear == null);
                if (MinVersions is < 1 or > 100) throw Invalid();
                if (Search != null && (string.IsNullOrWhiteSpace(Search) || Search.Length > MaxSearchLength || Search.Any(char.IsControl)))
                    throw Invalid();
                if (Offset is < 0) throw Invalid();
                if (Limit is < 1 or > MaxPageLimit) throw Invalid();
                break;

            case "get":
                RequireOnly((SongId != null) != (MusicId != null) &&
                    PreferredMusicId == null && Clear == null && MinVersions == null &&
                    Search == null && Offset == null && Limit == null);
                if (SongId is <= 0 || MusicId is <= 0) throw Invalid();
                break;

            case "set-preferred":
                RequireOnly((SongId != null) != (MusicId != null) &&
                    MinVersions == null && Search == null && Offset == null && Limit == null);
                if (SongId is <= 0 || MusicId is <= 0) throw Invalid();
                bool hasPreferred = PreferredMusicId != null;
                bool hasClear = Clear == true;
                RequireOnly(hasPreferred != hasClear);
                if (PreferredMusicId is <= 0) throw Invalid();
                break;

            default:
                throw Invalid();
        }
    }
}

internal sealed record SongVersionMemberInfo(
    int MusicId,
    int SongId,
    string Title,
    string Artist,
    string Album,
    long DurationMs,
    bool IsPreferred,
    bool IsMissing,
    int? SourceId = null,
    int? CueTrackNo = null,
    string? Format = null,
    int? SampleRate = null,
    int? BitDepth = null,
    int? BitRate = null,
    int? Channels = null);

internal sealed record SongVersionGroupInfo(
    int SongId,
    string Title,
    string Artist,
    string Album,
    int VersionCount,
    int? PreferredMusicId,
    bool IsFavorite,
    List<SongVersionMemberInfo>? Members = null);

internal sealed record VersionsResult(
    string Action,
    SongVersionGroupInfo? Group = null,
    List<SongVersionGroupInfo>? Groups = null,
    int? Total = null,
    int? Offset = null,
    int? Limit = null,
    bool? HasMore = null);
