using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record PlaylistCommand(
    string Action,
    int? PlaylistId = null,
    string? Name = null,
    string? Search = null,
    int? Offset = null,
    int? Limit = null,
    int[]? PlaylistIds = null,
    int[]? MusicIds = null,
    int[]? EntryIds = null,
    int? Position = null,
    bool? PinCueTracks = null,
    string? Path = null,
    string? Content = null,
    string? BaseDirectory = null,
    string? OnConflict = null,
    string? OutputPath = null,
    bool? Overwrite = null,
    int? SourceId = null,
    string? RemoteGuid = null,
    string[]? RemoteGuids = null,
    string? AccountKey = null,
    string? ChosenName = null,
    bool? Push = null, string? Network = null, string? SnapshotToken = null,
    bool? Apply = null, string? PlanHash = null, string? PlanToken = null)
{
    internal const int MaxIds = 500;
    internal const int MaxPageLimit = 500;
    internal const int MaxRemoteGuids = 32;
    internal const int MaxPathLength = 1024;
    internal const int MaxNameLength = 256;
    internal const int MaxIdentifierLength = 256;

    [JsonIgnore]
    internal bool Writes => Action is not ("list" or "get" or "remote-list");

    [JsonIgnore]
    internal bool Mutates => Writes && !(Action == "export-m3u8" && OutputPath is null);

    [JsonIgnore]
    internal bool UsesExtendedTimeout => Action is
        "import-m3u8" or "remote-list" or "remote-pull" or "remote-publish" or
        "remote-bind" or "remote-detach" or "remote-delete" or "remote-sync";

    internal void Validate()
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        if (Network != null && (Network != "allow" || !Action.StartsWith("remote-", StringComparison.Ordinal) || SourceId == null) ||
            SnapshotToken != null && (Action != "remote-delete" || AccountKey == null || SnapshotToken.Length is 0 or > 4096) ||
            (Apply != null || PlanHash != null || PlanToken != null) &&
                (Apply != true || SnapshotToken == null || PlanHash is not { Length: 64 } || PlanToken is not { Length: > 0 and <= 4096 }))
            throw Invalid();

        void RequireOnly(bool valid)
        {
            if (!valid) throw Invalid();
        }

        switch (Action)
        {
            case "list":
                RequireOnly(PlaylistId == null && Name == null && PlaylistIds == null && MusicIds == null &&
                    EntryIds == null && Position == null && PinCueTracks == null && Path == null &&
                    Content == null && BaseDirectory == null && OnConflict == null && OutputPath == null &&
                    Overwrite == null && SourceId == null && RemoteGuid == null && RemoteGuids == null &&
                    AccountKey == null && ChosenName == null && Push == null);
                if (Search != null && !IsValidSearch(Search)) throw Invalid();
                if (Offset is < 0) throw Invalid();
                if (Limit is < 1 or > MaxPageLimit) throw Invalid();
                break;

            case "get":
                RequireOnly(PlaylistId is > 0 && Name == null && Search == null && PlaylistIds == null &&
                    MusicIds == null && EntryIds == null && Position == null && PinCueTracks == null &&
                    Path == null && Content == null && BaseDirectory == null && OnConflict == null &&
                    OutputPath == null && Overwrite == null && SourceId == null && RemoteGuid == null &&
                    RemoteGuids == null && AccountKey == null && ChosenName == null && Push == null);
                if (Offset is < 0) throw Invalid();
                if (Limit is < 1 or > MaxPageLimit) throw Invalid();
                break;

            case "create":
                RequireOnly(PlaylistId == null && IsValidName(Name) && Search == null && Offset == null &&
                    Limit == null && PlaylistIds == null && EntryIds == null && Position == null &&
                    Path == null && Content == null && BaseDirectory == null && OnConflict == null &&
                    OutputPath == null && Overwrite == null && SourceId == null && RemoteGuid == null &&
                    RemoteGuids == null && AccountKey == null && ChosenName == null && Push == null);
                if (MusicIds != null) ValidateIds(MusicIds, unique: false);
                else if (PinCueTracks != null) throw Invalid();
                break;

            case "rename":
                RequireOnly(PlaylistId is > 0 && IsValidName(Name) && Search == null && Offset == null &&
                    Limit == null && PlaylistIds == null && MusicIds == null && EntryIds == null &&
                    Position == null && PinCueTracks == null && Path == null && Content == null &&
                    BaseDirectory == null && OnConflict == null && OutputPath == null && Overwrite == null &&
                    SourceId == null && RemoteGuid == null && RemoteGuids == null && AccountKey == null &&
                    ChosenName == null && Push == null);
                break;

            case "delete":
                RequireOnly(PlaylistId is > 0 && Name == null && Search == null && Offset == null &&
                    Limit == null && PlaylistIds == null && MusicIds == null && EntryIds == null &&
                    Position == null && PinCueTracks == null && Path == null && Content == null &&
                    BaseDirectory == null && OnConflict == null && OutputPath == null && Overwrite == null &&
                    SourceId == null && RemoteGuid == null && RemoteGuids == null && AccountKey == null &&
                    ChosenName == null && Push == null);
                break;

            case "reorder":
                RequireOnly(PlaylistId == null && Name == null && Search == null && Offset == null &&
                    Limit == null && PlaylistIds != null && MusicIds == null && EntryIds == null &&
                    Position == null && PinCueTracks == null && Path == null && Content == null &&
                    BaseDirectory == null && OnConflict == null && OutputPath == null && Overwrite == null &&
                    SourceId == null && RemoteGuid == null && RemoteGuids == null && AccountKey == null &&
                    ChosenName == null && Push == null);
                ValidateIds(PlaylistIds!, unique: true);
                break;

            case "add-tracks":
                RequireOnly(PlaylistId is > 0 && Name == null && Search == null && Offset == null &&
                    Limit == null && PlaylistIds == null && MusicIds != null && EntryIds == null &&
                    Path == null && Content == null && BaseDirectory == null && OnConflict == null &&
                    OutputPath == null && Overwrite == null && SourceId == null && RemoteGuid == null &&
                    RemoteGuids == null && AccountKey == null && ChosenName == null && Push == null);
                ValidateIds(MusicIds!, unique: false);
                if (Position is < 0) throw Invalid();
                break;

            case "remove-tracks":
                RequireOnly(PlaylistId is > 0 && Name == null && Search == null && Offset == null &&
                    Limit == null && PlaylistIds == null && (EntryIds != null || MusicIds != null) &&
                    Position == null && PinCueTracks == null && Path == null && Content == null &&
                    BaseDirectory == null && OnConflict == null && OutputPath == null && Overwrite == null &&
                    SourceId == null && RemoteGuid == null && RemoteGuids == null && AccountKey == null &&
                    ChosenName == null && Push == null);
                if (EntryIds != null) ValidateIds(EntryIds, unique: true);
                if (MusicIds != null) ValidateIds(MusicIds, unique: true);
                break;

            case "reorder-tracks":
                RequireOnly(PlaylistId is > 0 && Name == null && Search == null && Offset == null &&
                    Limit == null && PlaylistIds == null && MusicIds == null && EntryIds != null &&
                    Position == null && PinCueTracks == null && Path == null && Content == null &&
                    BaseDirectory == null && OnConflict == null && OutputPath == null && Overwrite == null &&
                    SourceId == null && RemoteGuid == null && RemoteGuids == null && AccountKey == null &&
                    ChosenName == null && Push == null);
                ValidateIds(EntryIds!, unique: true);
                break;

            case "export-m3u8":
                RequireOnly(PlaylistId is > 0 && Name == null && Search == null && Offset == null &&
                    Limit == null && PlaylistIds == null && MusicIds == null && EntryIds == null &&
                    Position == null && PinCueTracks == null && Path == null && Content == null &&
                    BaseDirectory == null && OnConflict == null && SourceId == null && RemoteGuid == null &&
                    RemoteGuids == null && AccountKey == null && ChosenName == null && Push == null);
                if (OutputPath != null && !IsValidPathText(OutputPath)) throw Invalid();
                if (Overwrite == true && OutputPath == null) throw Invalid();
                break;

            case "import-m3u8":
                RequireOnly(PlaylistId == null && Search == null && Offset == null && Limit == null &&
                    PlaylistIds == null && MusicIds == null && EntryIds == null && Position == null &&
                    PinCueTracks == null && OutputPath == null && Overwrite == null && SourceId == null &&
                    RemoteGuid == null && RemoteGuids == null && AccountKey == null && ChosenName == null &&
                    Push == null);
                bool fileMode = Path != null;
                bool textMode = Content != null;
                if (fileMode == textMode) throw Invalid();
                if (fileMode)
                {
                    RequireOnly(IsValidPathText(Path) && Name == null && BaseDirectory == null);
                    if (OnConflict is not (null or "skip" or "replace")) throw Invalid();
                }
                else
                {
                    RequireOnly(IsValidName(Name) && OnConflict == null);
                    if (string.IsNullOrWhiteSpace(Content) || Content.Length > Wire.MaxBytes ||
                        Encoding.UTF8.GetByteCount(Content) > Wire.MaxBytes) throw Invalid();
                    if (BaseDirectory != null && !IsValidPathText(BaseDirectory)) throw Invalid();
                }
                break;

            case "remote-list":
                RequireOnly(PlaylistId == null && Name == null && Search == null && Offset == null &&
                    Limit == null && PlaylistIds == null && MusicIds == null && EntryIds == null &&
                    Position == null && PinCueTracks == null && Path == null && Content == null &&
                    BaseDirectory == null && OnConflict == null && OutputPath == null && Overwrite == null &&
                    RemoteGuid == null && RemoteGuids == null && AccountKey == null && ChosenName == null &&
                    Push == null);
                if (SourceId is <= 0) throw Invalid();
                break;

            case "remote-pull":
                RequireOnly(SourceId is > 0 && RemoteGuids != null && PlaylistId == null && Name == null &&
                    Search == null && Offset == null && Limit == null && PlaylistIds == null &&
                    MusicIds == null && EntryIds == null && Position == null && PinCueTracks == null &&
                    Path == null && Content == null && BaseDirectory == null && OnConflict == null &&
                    OutputPath == null && Overwrite == null && RemoteGuid == null && ChosenName == null &&
                    Push == null);
                if (RemoteGuids!.Length is < 1 or > MaxRemoteGuids) throw Invalid();
                var seenGuids = new HashSet<string>(StringComparer.Ordinal);
                foreach (string guid in RemoteGuids)
                {
                    if (!IsValidIdentifier(guid) || !seenGuids.Add(guid)) throw Invalid();
                }
                if (AccountKey != null && !IsValidIdentifier(AccountKey)) throw Invalid();
                break;

            case "remote-publish":
                RequireOnly(SourceId is > 0 && PlaylistId is > 0 && Name == null && Search == null &&
                    Offset == null && Limit == null && PlaylistIds == null && MusicIds == null &&
                    EntryIds == null && Position == null && PinCueTracks == null && Path == null &&
                    Content == null && BaseDirectory == null && OnConflict == null && OutputPath == null &&
                    Overwrite == null && RemoteGuid == null && RemoteGuids == null && AccountKey == null &&
                    ChosenName == null && Push == null);
                break;

            case "remote-bind":
                RequireOnly(SourceId is > 0 && PlaylistId is > 0 && IsValidIdentifier(RemoteGuid) &&
                    Name == null && Search == null && Offset == null && Limit == null &&
                    PlaylistIds == null && MusicIds == null && EntryIds == null && Position == null &&
                    PinCueTracks == null && Path == null && Content == null && BaseDirectory == null &&
                    OnConflict == null && OutputPath == null && Overwrite == null && RemoteGuids == null &&
                    AccountKey == null && Push == null);
                if (ChosenName != null && !IsValidName(ChosenName)) throw Invalid();
                break;

            case "remote-detach":
                RequireOnly(SourceId is > 0 && PlaylistId is > 0 && Name == null && Search == null &&
                    Offset == null && Limit == null && PlaylistIds == null && MusicIds == null &&
                    EntryIds == null && Position == null && PinCueTracks == null && Path == null &&
                    Content == null && BaseDirectory == null && OnConflict == null && OutputPath == null &&
                    Overwrite == null && RemoteGuids == null && ChosenName == null && Push == null);
                if (RemoteGuid != null && !IsValidIdentifier(RemoteGuid)) throw Invalid();
                if (AccountKey != null && (RemoteGuid == null || !IsValidIdentifier(AccountKey))) throw Invalid();
                break;

            case "remote-delete":
                RequireOnly(SourceId is > 0 && PlaylistId is > 0 && IsValidIdentifier(RemoteGuid) &&
                    Name == null && Search == null && Offset == null && Limit == null &&
                    PlaylistIds == null && MusicIds == null && EntryIds == null && Position == null &&
                    PinCueTracks == null && Path == null && Content == null && BaseDirectory == null &&
                    OnConflict == null && OutputPath == null && Overwrite == null && RemoteGuids == null &&
                    ChosenName == null && Push == null);
                if (AccountKey != null && !IsValidIdentifier(AccountKey)) throw Invalid();
                break;

            case "remote-sync":
                RequireOnly(SourceId is > 0 && PlaylistId == null && Name == null && Search == null &&
                    Offset == null && Limit == null && PlaylistIds == null && MusicIds == null &&
                    EntryIds == null && Position == null && PinCueTracks == null && Path == null &&
                    Content == null && BaseDirectory == null && OnConflict == null && OutputPath == null &&
                    Overwrite == null && RemoteGuid == null && RemoteGuids == null && AccountKey == null &&
                    ChosenName == null);
                break;

            default:
                throw Invalid();
        }
    }

    private static bool IsValidName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        return trimmed.Length is >= 1 and <= MaxNameLength && !trimmed.Any(char.IsControl) && !value.Any(char.IsControl);
    }

    private static bool IsValidSearch(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl);

    private static bool IsValidPathText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxPathLength && !value.Any(char.IsControl);

    private static bool IsValidIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxIdentifierLength && !value.Any(char.IsControl);

    private static void ValidateIds(int[] ids, bool unique)
    {
        if (ids.Length is < 1 or > MaxIds) throw new InvalidDataException("invalid_arguments");
        HashSet<int>? seen = unique ? new HashSet<int>() : null;
        foreach (int id in ids)
        {
            if (id <= 0 || (seen != null && !seen.Add(id)))
                throw new InvalidDataException("invalid_arguments");
        }
    }
}

internal sealed record PlaylistRemoteBindingInfo(
    int SourceId,
    string SourceKind,
    string RemoteGuid,
    bool IsPendingCreate,
    bool VerificationPending,
    bool DeleteRequested);

internal sealed record PlaylistSummaryInfo(
    int Id,
    string Name,
    int SortOrder,
    int SongCount,
    string CreationOrigin,
    string? M3u8SourcePath = null,
    List<PlaylistRemoteBindingInfo>? RemoteBindings = null);

internal sealed record PlaylistTrackItemInfo(
    int EntryId,
    int Position,
    int Order,
    int MusicId,
    int SongId,
    int? RequestedMusicId,
    string Title,
    string Artist,
    string Album,
    long DurationMs,
    int? SourceId = null,
    int? CueTrackNo = null,
    bool IsUnavailable = false,
    string? RemoteTrackGuid = null,
    int? RemoteSourceId = null,
    string? M3u8Path = null,
    int? ResolvedMusicId = null);

internal sealed record PlaylistExportInfo(
    int PlaylistId,
    string PlaylistName,
    int EntryCount,
    int SkippedCount,
    string? Content = null,
    string? OutputPath = null,
    long? WrittenBytes = null);

internal sealed record PlaylistImportInfo(
    string Mode,
    string Status,
    int PlaylistId,
    string PlaylistName,
    int EntryCount,
    int UnavailableCount,
    string? SourcePath = null,
    string? ConflictReason = null);

internal sealed record RemoteSyncSourceSummary(
    int SourceId,
    string Name,
    string Kind,
    bool Enabled,
    bool PlaylistsEnabled,
    string SyncMode,
    bool HasAccount);

internal sealed record RemoteLocalPlaylistInfo(
    int Id,
    string Name,
    bool IsBound,
    string CreationOrigin,
    bool IsPendingCreate,
    string? RemoteGuid = null);

internal sealed record RemotePlaylistItemInfo(
    string Guid,
    string Name,
    bool IsBound,
    bool IsOwned,
    bool IsEditable,
    bool CanPair,
    bool CanDelete,
    bool CanImport);

internal sealed record RemoteSyncRunInfo(
    int SourceId,
    bool Push,
    string Outcome,
    string? Problem = null);

internal sealed record PlaylistResult(
    string Action,
    PlaylistSummaryInfo? Playlist = null,
    List<PlaylistSummaryInfo>? Playlists = null,
    List<PlaylistTrackItemInfo>? Tracks = null,
    int? TotalTracks = null,
    int? TotalPlaylists = null,
    int? Offset = null,
    int? Limit = null,
    bool? HasMore = null,
    List<int>? AddedEntryIds = null,
    List<int>? SkippedMusicIds = null,
    List<int>? InvalidMusicIds = null,
    int? RemovedCount = null,
    int? UpdatedCount = null,
    PlaylistExportInfo? Export = null,
    PlaylistImportInfo? Import = null,
    List<RemoteSyncSourceSummary>? RemoteSources = null,
    int? SourceId = null,
    string? AccountKey = null,
    List<RemoteLocalPlaylistInfo>? RemoteLocalPlaylists = null,
    List<RemotePlaylistItemInfo>? RemotePlaylists = null,
    int? PulledCount = null,
    RemoteSyncRunInfo? Sync = null, string? SnapshotToken = null, string? State = null,
    string? PlanHash = null, string? PlanToken = null, long? ExpiresAt = null,
    int? SkippedCount = null, int? ConflictCount = null, string[]? SyncScope = null);
