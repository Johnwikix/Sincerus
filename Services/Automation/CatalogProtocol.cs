using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record CatalogCommand(string Command, int? SourceId = null, int? Limit = null, string? Cursor = null,
    int? MusicId = null, bool IncludePath = false, string? Search = null, string? Name = null,
    string? AlbumKey = null, string? ArtistKey = null, string? Parent = null, string? FolderKey = null,
    bool AllVersions = false, bool Recursive = false, string? Method = null, bool IncludeGrouped = false,
    bool VerifyLocal = false, int? PlaylistId = null, string? Scope = null, string[]? Checks = null, bool AsJob = false)
{
    internal static readonly string[] QuickChecks = ["version", "pending", "orphans", "preferred", "metadata", "playlists", "expired"];
    internal static readonly string[] FullChecks = [.. QuickChecks, "integrity", "files", "cache"];

    internal void Validate()
    {
        static bool Bad(string? value, int max) => value != null &&
            (string.IsNullOrWhiteSpace(value) || value.Length > max || value.Any(char.IsControl));
        if (Limit is < 1 or > 200 || SourceId < 0 || MusicId <= 0 || PlaylistId <= 0 ||
            Bad(Search, 128) || Bad(Cursor, 4096) || Bad(Name, 512) || Bad(AlbumKey, 96) ||
            Bad(ArtistKey, 96) || Bad(FolderKey, 96) || Bad(Parent, 96) ||
            Method is not (null or "bytes" or "tags") || Scope is not (null or "quick" or "full") ||
            AsJob && Cursor != null || Checks != null && (Checks.Length is 0 or > 10 ||
                Checks.Distinct(StringComparer.Ordinal).Count() != Checks.Length ||
                Checks.Except(Scope == "full" ? FullChecks : QuickChecks).Any()))
            throw new InvalidDataException("invalid_arguments");

        // 双端由同一份白名单重建命令，防止其它动作的选项混入或悄悄失效。
        var single = new CatalogCommand(Command, SourceId);
        var page = single with { Limit = Limit, Cursor = Cursor };
        var report = page with { SourceId = null };
        CatalogCommand? accepted = Command switch
        {
            "tracks get" when MusicId.HasValue => single with { MusicId = MusicId, IncludePath = IncludePath },
            "albums list" => page with { Search = Search, ArtistKey = ArtistKey },
            "albums get" when (Name == null) != (AlbumKey == null) => single with { Name = Name, AlbumKey = AlbumKey },
            "albums tracks" when (Name == null) != (AlbumKey == null) =>
                page with { Name = Name, AlbumKey = AlbumKey, AllVersions = AllVersions },
            "artists list" => page with { Search = Search },
            "artists get" when (Name == null) != (ArtistKey == null) => single with { Name = Name, ArtistKey = ArtistKey },
            "artists albums" or "artists tracks" when (Name == null) != (ArtistKey == null) =>
                page with { Name = Name, ArtistKey = ArtistKey },
            "folders list" => page with { Parent = Parent },
            "folders tracks" when (Name == null) != (FolderKey == null) =>
                page with { Name = Name, FolderKey = FolderKey, Recursive = Recursive },
            "duplicates list" => report with { Method = Method, IncludeGrouped = IncludeGrouped },
            "tracks missing-files" => report with { VerifyLocal = VerifyLocal },
            "playlists broken" => report with { PlaylistId = PlaylistId },
            "library doctor" => report with { Scope = Scope, Checks = Checks, AsJob = AsJob },
            _ => null
        };
        if (this != accepted) throw new InvalidDataException("invalid_arguments");
    }
}

internal sealed record CatalogResult(string Command, string? Cursor = null, int? Total = null,
    CatalogTrack? Track = null, List<CatalogTrack>? Tracks = null, CatalogAlbum? Album = null,
    List<CatalogAlbum>? Albums = null, CatalogArtist? Artist = null, List<CatalogArtist>? Artists = null,
    List<CatalogFolder>? Folders = null, List<string>? CandidateKeys = null,
    List<DuplicateSet>? Duplicates = null, List<MissingFile>? MissingFiles = null,
    List<BrokenEntry>? Broken = null, string? Health = null, List<HealthCheck>? Checks = null);

internal sealed record CatalogTrack(int MusicId, int SongId, int SourceId, string Title, string Artist, string Album,
    int? DiskNumber, int? TrackNumber, long DurationMs, int? CueTrackNo, bool IsPreferred, string Availability,
    long? MetadataRevision = null, string? TagState = null, int? Year = null, string? AlbumArtist = null,
    string? Genre = null, string? Composer = null, string? Lyricist = null, string? Conductor = null,
    string? CatalogNumber = null, string? Format = null, int? SampleRate = null, int? BitDepth = null,
    int? Channels = null, int? BitRate = null, bool? IsFavorite = null, long? StartSample = null, long? EndSample = null,
    string? CoverStatus = null, string? CoverSource = null, string? LyricsStatus = null, string? Path = null);

internal sealed record CatalogAlbum(string AlbumKey, string Name, int[] SourceIds, int SongCount, int VersionCount,
    bool MultipleArtists, string CoverStatus, int? MatchedCount = null, long? DurationMs = null,
    List<CatalogDisc>? Discs = null, string[]? ConflictingTags = null);
internal sealed record CatalogDisc(int? DiskNumber, int TrackCount, int UnknownTrackCount,
    int[] MissingNumbers, int[] DuplicateNumbers, bool Truncated);
internal sealed record CatalogArtist(string ArtistKey, string Name, int SongCount, int AlbumCount,
    int? FirstYear, int? LastYear, string ImageStatus, string? ImageSource, bool CanCustomize);
internal sealed record CatalogFolder(string FolderKey, int SourceId, string Name, bool HasChildren, int DirectCount,
    int RecursiveCount, bool IsExternal);
internal sealed record DuplicateMember(int MusicId, int SongId, long DurationMs);
internal sealed record DuplicateSet(string Evidence, string Confidence, int MemberCount, List<DuplicateMember> Members,
    long DurationSpreadMs, bool Truncated);
internal sealed record MissingFile(string Status, bool MarkedMissing, int[] MusicIds, int[] CueTrackNumbers, bool Truncated);
internal sealed record BrokenEntry(int EntryId, int PlaylistId, int MusicId, int SongId, int? RequestedMusicId,
    string Reason, int? AlternativeMusicId);
internal sealed record HealthCheck(string Name, string Severity, int AffectedCount, List<string> Samples,
    bool Truncated, string? SuggestedCommand);
