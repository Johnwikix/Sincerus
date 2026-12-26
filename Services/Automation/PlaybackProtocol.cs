using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record PlaybackCommand(
    string Action,
    int? Offset = null,
    int? Limit = null,
    long? PositionMs = null,
    double? Volume = null,
    string? PlayMode = null,
    int? MusicId = null,
    int? PlaylistId = null,
    int? StartEntryId = null,
    string? Album = null,
    string? Artist = null,
    int[]? MusicIds = null,
    long[]? QueueEntryIds = null,
    string? InsertMode = null,
    int? Position = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Launch = false,
    long? ExpectedStart = null)
{
    internal const int MaxIds = 500;
    internal const int MaxPageLimit = 500;
    internal const int MaxTextLength = 256;

    [JsonIgnore]
    internal bool Writes => Action is not ("status" or "queue-list");

    [JsonIgnore]
    internal bool Mutates => Writes;

    internal void Validate()
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        void RequireOnly(bool valid) { if (!valid) throw Invalid(); }

        if (Launch && Action is not ("play" or "start") || ExpectedStart != null && (!Launch || ExpectedStart <= 0)) throw Invalid();
        switch (Action)
        {
            case "status":
            case "play":
            case "pause":
            case "toggle":
            case "next":
            case "previous":
            case "queue-clear":
                RequireOnly(Offset == null && Limit == null && PositionMs == null && Volume == null &&
                    PlayMode == null && MusicId == null && PlaylistId == null && StartEntryId == null &&
                    Album == null && Artist == null && MusicIds == null && QueueEntryIds == null &&
                    InsertMode == null && Position == null);
                break;

            case "queue-list":
                RequireOnly(PositionMs == null && Volume == null && PlayMode == null && MusicId == null &&
                    PlaylistId == null && StartEntryId == null && Album == null && Artist == null &&
                    MusicIds == null && QueueEntryIds == null && InsertMode == null && Position == null);
                if (Offset is < 0) throw Invalid();
                if (Limit is < 1 or > MaxPageLimit) throw Invalid();
                break;

            case "seek":
                RequireOnly(PositionMs is >= 0 && Offset == null && Limit == null && Volume == null &&
                    PlayMode == null && MusicId == null && PlaylistId == null && StartEntryId == null &&
                    Album == null && Artist == null && MusicIds == null && QueueEntryIds == null &&
                    InsertMode == null && Position == null);
                break;

            case "volume":
                RequireOnly(Volume is double v && double.IsFinite(v) && v >= 0 && v <= 100 &&
                    Offset == null && Limit == null && PositionMs == null && PlayMode == null &&
                    MusicId == null && PlaylistId == null && StartEntryId == null && Album == null &&
                    Artist == null && MusicIds == null && QueueEntryIds == null && InsertMode == null &&
                    Position == null);
                break;

            case "mode":
                RequireOnly(PlayMode is "single" or "list" or "random" or "repeat-off" or "no-repeat" &&
                    Offset == null && Limit == null && PositionMs == null && Volume == null &&
                    MusicId == null && PlaylistId == null && StartEntryId == null && Album == null &&
                    Artist == null && MusicIds == null && QueueEntryIds == null && InsertMode == null &&
                    Position == null);
                break;

            case "start":
                RequireOnly(Offset == null && Limit == null && PositionMs == null && Volume == null &&
                    PlayMode == null && MusicIds == null && QueueEntryIds == null && InsertMode == null &&
                    Position == null);
                int targets = (MusicId != null ? 1 : 0) + (PlaylistId != null ? 1 : 0) +
                    (Album != null ? 1 : 0) + (Artist != null ? 1 : 0);
                RequireOnly(targets == 1);
                if (MusicId is <= 0) throw Invalid();
                if (PlaylistId is <= 0) throw Invalid();
                if (StartEntryId != null && (PlaylistId == null || StartEntryId <= 0)) throw Invalid();
                if (Album != null && !IsValidText(Album)) throw Invalid();
                if (Artist != null && !IsValidText(Artist)) throw Invalid();
                break;

            case "queue-add":
                RequireOnly(MusicIds != null && Offset == null && Limit == null && PositionMs == null &&
                    Volume == null && PlayMode == null && MusicId == null && PlaylistId == null &&
                    StartEntryId == null && Album == null && Artist == null && QueueEntryIds == null);
                ValidateMusicIds(MusicIds!);
                if (InsertMode != null && Position != null) throw Invalid();
                if (InsertMode is not (null or "next" or "end")) throw Invalid();
                if (Position is < 0) throw Invalid();
                break;

            case "queue-remove":
            case "queue-reorder":
                RequireOnly(QueueEntryIds != null && Offset == null && Limit == null && PositionMs == null &&
                    Volume == null && PlayMode == null && MusicId == null && PlaylistId == null &&
                    StartEntryId == null && Album == null && Artist == null && MusicIds == null &&
                    InsertMode == null && Position == null);
                ValidateUniqueEntryIds(QueueEntryIds!);
                break;

            default:
                throw Invalid();
        }
    }

    private static bool IsValidText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().Length is >= 1 and <= MaxTextLength && !value.Any(char.IsControl);

    private static void ValidateMusicIds(int[] ids)
    {
        if (ids.Length is < 1 or > MaxIds) throw new InvalidDataException("invalid_arguments");
        foreach (int id in ids)
            if (id <= 0) throw new InvalidDataException("invalid_arguments");
    }

    private static void ValidateUniqueEntryIds(long[] ids)
    {
        if (ids.Length is < 1 or > MaxIds) throw new InvalidDataException("invalid_arguments");
        var seen = new HashSet<long>(ids.Length);
        foreach (long id in ids)
            if (id <= 0 || !seen.Add(id)) throw new InvalidDataException("invalid_arguments");
    }
}

internal sealed record PlaybackTrackBrief(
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
    int? BitDepth = null,
    int? BitRate = null,
    int? Channels = null);

internal sealed record PlaybackStatusInfo(
    bool EngineReady,
    bool IsPlaying,
    long PositionMs,
    long DurationMs,
    double Volume,
    string PlayMode,
    int QueueCount,
    int QueueIndex,
    long CurrentQueueEntryId,
    bool CanSeek,
    bool CanSwitch,
    PlaybackTrackBrief? CurrentTrack = null);

internal sealed record PlaybackQueueItemInfo(
    long QueueEntryId,
    int Position,
    int MusicId,
    int SongId,
    string Title,
    string Artist,
    string Album,
    long DurationMs,
    bool IsCurrent,
    int? SourceId = null,
    int? CueTrackNo = null,
    int? PlaylistEntryId = null);

internal sealed record PlaybackResult(
    string Action,
    PlaybackStatusInfo? Status = null,
    List<PlaybackQueueItemInfo>? Queue = null,
    int? TotalQueue = null,
    int? Offset = null,
    int? Limit = null,
    bool? HasMore = null,
    List<long>? AddedQueueEntryIds = null,
    List<int>? InvalidMusicIds = null,
    int? RemovedCount = null,
    int? UpdatedCount = null);
