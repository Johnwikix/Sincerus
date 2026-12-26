using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record ReadPolicy(string Sources, string Formats, bool Separate, string Language, string CacheLanguage,
    string Location = "", long WriteUntil = 0, bool? RequireFileApproval = null, bool AllowFileWrites = false,
    string CacheRoot = "", bool PronunciationEnabled = false, string PronunciationLanguages = "",
    string ArtistSplitSymbols = ", ; / 、 & feat. :", bool AutoArtistImage = true, bool? AutoLyrics = null);
internal sealed record Registration(string LibraryId, string InstanceId, long GrantRevision, long PolicyRevision,
    int Access, string PackageFamily, string PhysicalKey, ReadPolicy Policy, int Schema, int SongSchema, int Protocol);
internal sealed record Line(int Id, string Text);
internal sealed record Proposal(int MusicId, long? MetadataRevision = null, Dictionary<string, string>? Fields = null,
    string? TaskId = null, Line[]? Lines = null, string? Evidence = null, string? Intent = null,
    bool? WriteFile = null, bool? ReadTags = null, int? TargetSongId = null,
    string? Lyrics = null, string? Translation = null, bool? Instrumental = null, string? Pronunciation = null)
{
    [JsonIgnore] internal bool Advanced => Intent is "correct" or "regroup" || WriteFile == true || ReadTags == true;
    [JsonIgnore] internal bool IsLyricsProposal => Lyrics != null || Instrumental == true;
}
internal sealed record Query(string Command, int Limit = 20, string? Cursor = null, string? Missing = null,
    int MusicId = 0, string Target = "zh-CN", Proposal[]? Items = null, int Protocol = 1, BatchCommand? Batch = null,
    string? Search = null, CompactOptions? Compact = null, string? Prepare = null, SettingsCommand? Settings = null,
    bool? IncludeRemote = null, PlaylistCommand? Playlist = null,
    PlaybackCommand? Playback = null, StatsCommand? Stats = null,
    FavoritesCommand? Favorites = null, VersionsCommand? Versions = null,
    ShadersCommand? Shaders = null, MaintenanceCommand? Maintenance = null,
    string? Genre = null, string? Artist = null, string? Album = null,
    int? YearMin = null, int? YearMax = null, bool? Favorite = null,
    int? SourceId = null, string? Format = null, int? MinSampleRate = null, int? MinBitDepth = null,
    CapabilityQuery? Capabilities = null, string? RequestId = null, string? IfRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DryRun = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CollectionMetadata = false, string? PlaylistInputStamp = null,
    CatalogCommand? Catalog = null, ArtCommand? Art = null, JobCommand? Jobs = null,
    DiscoveryCommand? Discovery = null, SmartCommand? Smart = null, LyricCommand? Lyric = null, ControlCommand? Control = null, TransferCommand? Transfer = null)
{
    internal void Validate()
    {
        if (PlaylistInputStamp != null && (Playlist?.Content == null || PlaylistInputStamp.Length != 64 ||
            PlaylistInputStamp.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0))
            throw new InvalidDataException("invalid_arguments");
        if (Command == "capabilities" && (Capabilities is not { Access: >= 1 and <= 3 } ||
            Capabilities.Command != null && !AutomationCommands.IsKnown(Capabilities.Command) ||
            Limit != 20 || Target != "zh-CN"))
            throw new InvalidDataException("invalid_arguments");
        if ((Command == "catalog") != (Catalog != null) || (Command == "art") != (Art != null) ||
            (Command == "jobs") != (Jobs != null) || (Command == "discovery") != (Discovery != null) ||
            (Command == "smart") != (Smart != null) || (Command == "lyric") != (Lyric != null) ||
            (Command == "control") != (Control != null) || (Command == "transfer") != (Transfer != null) ||
            Command is "catalog" or "art" or "jobs" or "discovery" or "smart" or "lyric" or "control" or "transfer" && (Limit != 20 || Target != "zh-CN" || CollectionMetadata || DryRun || IfRevision != null))
            throw new InvalidDataException("invalid_arguments");
        Catalog?.Validate();
        Art?.Validate();
        Jobs?.Validate(RequestId);
        Discovery?.Validate(RequestId);
        Smart?.Validate();
        Lyric?.Validate(RequestId);
        Control?.Validate(RequestId);
        Transfer?.Validate(RequestId);
        if (Command == "batch" && Batch != null) Batch.Validate(this);
        if (Command == "settings" && Settings != null) Settings.Validate();
        if (Command == "playlists" && Playlist != null) Playlist.Validate();
        if (Command == "playback" && Playback != null) Playback.Validate();
        if (Command == "stats" && Stats != null) Stats.Validate();
        if (Command == "favorites" && Favorites != null) Favorites.Validate();
        if (Command == "versions" && Versions != null) Versions.Validate();
        if (Command == "shaders" && Shaders != null) Shaders.Validate();
        if (Command == "maintenance" && Maintenance != null) Maintenance.Validate();
        bool hasTrackFilters = Genre != null || Artist != null || Album != null || YearMin != null ||
            YearMax != null || Favorite != null || SourceId != null || Format != null ||
            MinSampleRate != null || MinBitDepth != null;
        if (Protocol != 1 || (Command == "capabilities") != (Capabilities != null) || (Command == "batch") != (Batch != null) || (Command == "settings") != (Settings != null) ||
            (Command == "playlists") != (Playlist != null) ||
            (Command == "playback") != (Playback != null) ||
            (Command == "stats") != (Stats != null) ||
            (Command == "favorites") != (Favorites != null) ||
            (Command == "versions") != (Versions != null) ||
            (Command == "shaders") != (Shaders != null) ||
            (Command == "maintenance") != (Maintenance != null) ||
            Command is not ("catalog" or "art" or "jobs" or "discovery" or "smart" or "lyric" or "control" or "transfer" or "capabilities" or "status" or "tracks" or "missing" or "export" or "original_missing" or "audio_export" or "preview" or "batch" or "compact" or "settings" or "playlists" or "playback" or "stats" or "favorites" or "versions" or "shaders" or "maintenance")
            || Limit is < 1 or > 100 || Cursor?.Length > 256 || Missing?.Length > 256
            || string.IsNullOrWhiteSpace(Target) || Target.Length > 64 || Target.Trim() != Target || Target.Any(char.IsControl)
            || (Command is "export" or "audio_export" ? MusicId <= 0 : MusicId != 0)
            || (Command == "preview" || Batch?.Action == "stage" ? Items is not { Length: > 0 and <= 16 } : Items is not null)
            || (Missing is not null && Command != "tracks") || (Cursor is not null && Command is not ("tracks" or "missing" or "original_missing"))
            || (IncludeRemote is not null && Command != "tracks")
            || (hasTrackFilters && Command != "tracks")
            || (Genre is not null && (string.IsNullOrWhiteSpace(Genre) || Genre.Length > 128 || Genre.Any(char.IsControl)))
            || (Artist is not null && (string.IsNullOrWhiteSpace(Artist) || Artist.Length > 128 || Artist.Any(char.IsControl)))
            || (Album is not null && (string.IsNullOrWhiteSpace(Album) || Album.Length > 128 || Album.Any(char.IsControl)))
            || (YearMin is < 1000 or > 9999) || (YearMax is < 1000 or > 9999)
            || (YearMin.HasValue && YearMax.HasValue && YearMin.Value > YearMax.Value)
            || (SourceId is < 0)
            || (Format is not null && (Format.Length is < 1 or > 16 || !Format.All(char.IsAsciiLetterOrDigit)))
            || (MinSampleRate is <= 0) || (MinBitDepth is <= 0)
            || (Search is not null && (Command != "tracks" || string.IsNullOrWhiteSpace(Search) || Search.Length > 128 || Search.Any(char.IsControl)))
            || (Compact is not null && Command != "compact")
            || (Prepare is not null && (Command != "audio_export" || Prepare is not ("auto" or "always" or "none"))))
            throw new InvalidDataException("invalid_arguments");
        if (Missing is not null)
            foreach (string name in Missing.Split(','))
                if (!Array.Exists(LibraryReader.Fields, n => n == name)) throw new InvalidDataException("invalid_arguments");
        if (Items is not null)
            foreach (var item in Items)
            {
                if (item is null || item.MusicId <= 0) throw new InvalidDataException("invalid_arguments");
                int kinds = (item.Fields is not null ? 1 : 0) + (item.Lines is not null ? 1 : 0) +
                    (item.Lyrics is not null ? 1 : 0) + (item.Instrumental == true ? 1 : 0);
                if (kinds != 1
                    || item.Instrumental == false
                    || item.Lines?.Length > 1000 || item.Fields?.Count > LibraryReader.Fields.Length
                    || item.Translation is not null && item.Lyrics is null
                    || item.Pronunciation is not null && item.Lyrics is null
                    || item.Intent is not (null or "fill" or "correct" or "regroup")
                    || item.TargetSongId is < 0 || item.TargetSongId != null && item.Intent != "regroup"
                    || item.Lines != null && (item.MetadataRevision != null || item.Evidence != null ||
                        item.ReadTags != null || item.TargetSongId != null ||
                        item.Intent is not (null or "fill" or "correct") || item.TaskId?.Length != 64)
                    || item.Lyrics != null && (item.MetadataRevision != null || item.ReadTags != null ||
                        item.TargetSongId != null || item.Intent is not (null or "fill" or "correct") ||
                        item.TaskId?.Length != 64 || !ValidEvidence(item.Evidence) ||
                        !ValidLyricText(item.Lyrics) || item.Translation != null && !ValidLyricText(item.Translation) ||
                        item.Pronunciation != null && !ValidLyricText(item.Pronunciation))
                    || item.Instrumental == true && (item.MetadataRevision != null || item.ReadTags != null ||
                        item.TargetSongId != null || item.Translation != null || item.Pronunciation != null || item.WriteFile == true ||
                        item.Intent is not (null or "fill" or "correct") ||
                        item.TaskId?.Length != 64 || !ValidEvidence(item.Evidence))
                    || item.Advanced && item.TaskId?.Length != 64)
                    throw new InvalidDataException("invalid_arguments");
            }
        // 改组预演绑定唯一的成员快照，不能把同一版本的另一份标签提案误配给它。
        if (Items is { Length: > 1 })
            foreach (var item in Items)
                if (item.Intent == "regroup" && Items.Any(other => !ReferenceEquals(item, other) &&
                    other.MusicId == item.MusicId && other.Fields != null))
                    throw new InvalidDataException("duplicate_target");
    }

    internal static bool ValidEvidence(string? evidence) =>
        !string.IsNullOrWhiteSpace(evidence) && evidence.Length <= 512 && !evidence.Any(char.IsControl) &&
        !(evidence.Contains("://", StringComparison.Ordinal) && evidence.AsSpan().IndexOfAny('@', '?', '#') >= 0);

    internal static bool ValidLyricText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > WinUIMusicPlayer.Services.Lyrics.LyricsParser.MaxContentLength)
            return false;
        if (Encoding.UTF8.GetByteCount(text) > WinUIMusicPlayer.Services.Lyrics.LyricsParser.MaxContentLength)
            return false;
        foreach (char c in text)
            if (char.IsControl(c) && c is not ('\r' or '\n' or '\t')) return false;
        return true;
    }
}

internal sealed record TrackInfo(int MusicId, int SongId, long MetadataRevision, string Title, string Artist, string Album,
    bool AdditionalMetadataRead, Dictionary<string, string>? Fields, string? TaskId = null,
    int? SourceId = null, int? CueTrackNo = null);
internal sealed record TranslationTask(string TaskId, string OriginalHash, string SourceHash, string Target,
    string Source, string OwnerKind, int OwnerId, long Revision, Line[] Lines, int ParserVersion = 1, string? SourceOrder = null);
internal sealed record AudioTask(string TaskId, string AudioPath, string Format, long DurationMs, long SizeBytes,
    string ExistingSource, string? ExistingFile, string SourceOrder,
    string? PreparedAudioPath = null, string? PreparedFormat = null, long? PreparedSizeBytes = null, bool? Transcoded = null,
    bool? PronunciationEnabled = null, string[]? PronunciationLanguages = null);
internal sealed record LyricsPreview(string Storage, string? TargetFile, bool OverwritesExisting, long? BackupBytes,
    bool IncludesTranslation, string? TranslationFile, bool? Instrumental = null,
    bool? IncludesPronunciation = null, string? PronunciationFile = null);
internal sealed record ReadItem(TrackInfo? Track, string State, TranslationTask? Task = null,
    Dictionary<string, string>? Proposed = null, int? MusicId = null, EditPreview? Edit = null,
    AudioTask? Audio = null, LyricsPreview? LyricsEdit = null);
internal sealed record Page(string LibraryId, string InstanceId, long GrantRevision, long PolicyRevision,
    int Access, string Location, int Schema, int SongSchema, List<ReadItem> Items, string? Cursor = null, long? WriteUntil = null,
    bool? AllowFileWrites = null, int? EffectiveTier = null);
internal sealed record Reply(string Code, Page? Data = null, string? Route = null, int Protocol = 1, BatchResult? Batch = null,
    CompactReport? Compact = null, SettingsResult? Settings = null, PlaylistResult? Playlist = null,
    PlaybackResult? Playback = null, StatsResult? Stats = null,
    FavoritesResult? Favorites = null, VersionsResult? Versions = null,
    ShadersResult? Shaders = null, MaintenanceResult? Maintenance = null,
    CapabilityResult? Capabilities = null, string? Revision = null, string? Publication = null,
    string? RequestId = null, bool? DryRun = null, string? ReceiptState = null, long? ExpiresAt = null,
    CatalogResult? Catalog = null, ArtResult? Art = null, JobResult? Jobs = null,
    DiscoveryResult? Discovery = null, SmartResult? Smart = null, LyricResult? Lyric = null,
    AppControlResult? App = null, OutputControlResult? Output = null, DspControlResult? Dsp = null, TransferResult? Transfer = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JobItem))]
[JsonSerializable(typeof(JobPlan))]
[JsonSerializable(typeof(BackupManifest))]
[JsonSerializable(typeof(Registration))]
[JsonSerializable(typeof(ReadPolicy))]
[JsonSerializable(typeof(Proposal[]))]
[JsonSerializable(typeof(Query))]
[JsonSerializable(typeof(Reply))]
[JsonSerializable(typeof(BatchHeader))]
[JsonSerializable(typeof(BatchResult))]
[JsonSerializable(typeof(PlanItem))]
[JsonSerializable(typeof(GroupSnapshot))]
[JsonSerializable(typeof(FileIntent))]
[JsonSerializable(typeof(FileEntry))]
[JsonSerializable(typeof(FileEntry[]))]
[JsonSerializable(typeof(FieldOrigin))]
[JsonSerializable(typeof(TagBaseline))]
[JsonSerializable(typeof(TranslationSource))]
[JsonSerializable(typeof(TranslationTask))]
[JsonSerializable(typeof(AudioTask))]
[JsonSerializable(typeof(LyricsPreview))]
[JsonSerializable(typeof(AutomationLyricsSource))]
[JsonSerializable(typeof(LyricsFileBaseline))]
[JsonSerializable(typeof(LyricsFileBaseline[]))]
[JsonSerializable(typeof(LyricsRowSnapshot))]
[JsonSerializable(typeof(TranslationRowSnapshot))]
[JsonSerializable(typeof(LyricsPlan))]
[JsonSerializable(typeof(TranslationPlan))]
[JsonSerializable(typeof(TrackInfo))]
[JsonSerializable(typeof(CompactOptions))]
[JsonSerializable(typeof(CompactReport))]
[JsonSerializable(typeof(SettingsCommand))]
[JsonSerializable(typeof(SettingsResult))]
[JsonSerializable(typeof(SettingItem))]
[JsonSerializable(typeof(SettingChange))]
[JsonSerializable(typeof(PlaylistCommand))]
[JsonSerializable(typeof(PlaylistResult))]
[JsonSerializable(typeof(PlaylistSummaryInfo))]
[JsonSerializable(typeof(List<PlaylistSummaryInfo>))]
[JsonSerializable(typeof(PlaylistRemoteBindingInfo))]
[JsonSerializable(typeof(List<PlaylistRemoteBindingInfo>))]
[JsonSerializable(typeof(PlaylistTrackItemInfo))]
[JsonSerializable(typeof(List<PlaylistTrackItemInfo>))]
[JsonSerializable(typeof(PlaylistExportInfo))]
[JsonSerializable(typeof(PlaylistImportInfo))]
[JsonSerializable(typeof(RemoteSyncSourceSummary))]
[JsonSerializable(typeof(List<RemoteSyncSourceSummary>))]
[JsonSerializable(typeof(RemoteLocalPlaylistInfo))]
[JsonSerializable(typeof(List<RemoteLocalPlaylistInfo>))]
[JsonSerializable(typeof(RemotePlaylistItemInfo))]
[JsonSerializable(typeof(List<RemotePlaylistItemInfo>))]
[JsonSerializable(typeof(RemoteSyncRunInfo))]
[JsonSerializable(typeof(PlaybackCommand))]
[JsonSerializable(typeof(PlaybackTrackBrief))]
[JsonSerializable(typeof(PlaybackStatusInfo))]
[JsonSerializable(typeof(PlaybackQueueItemInfo))]
[JsonSerializable(typeof(List<PlaybackQueueItemInfo>))]
[JsonSerializable(typeof(PlaybackResult))]
[JsonSerializable(typeof(StatsCommand))]
[JsonSerializable(typeof(StatsTopSongInfo))]
[JsonSerializable(typeof(List<StatsTopSongInfo>))]
[JsonSerializable(typeof(StatsTopNameInfo))]
[JsonSerializable(typeof(List<StatsTopNameInfo>))]
[JsonSerializable(typeof(StatsDailyCountInfo))]
[JsonSerializable(typeof(List<StatsDailyCountInfo>))]
[JsonSerializable(typeof(StatsSummaryInfo))]
[JsonSerializable(typeof(StatsReportSongInfo))]
[JsonSerializable(typeof(List<StatsReportSongInfo>))]
[JsonSerializable(typeof(StatsReportRankInfo))]
[JsonSerializable(typeof(List<StatsReportRankInfo>))]
[JsonSerializable(typeof(StatsReportMonthlyArtistInfo))]
[JsonSerializable(typeof(List<StatsReportMonthlyArtistInfo>))]
[JsonSerializable(typeof(StatsReportInfo))]
[JsonSerializable(typeof(StatsHistoryItemInfo))]
[JsonSerializable(typeof(List<StatsHistoryItemInfo>))]
[JsonSerializable(typeof(StatsUnplayedTrackInfo))]
[JsonSerializable(typeof(List<StatsUnplayedTrackInfo>))]
[JsonSerializable(typeof(StatsBucketInfo))]
[JsonSerializable(typeof(List<StatsBucketInfo>))]
[JsonSerializable(typeof(StatsAudioProfileInfo))]
[JsonSerializable(typeof(StatsResult))]
[JsonSerializable(typeof(FavoritesCommand))]
[JsonSerializable(typeof(FavoriteItemInfo))]
[JsonSerializable(typeof(List<FavoriteItemInfo>))]
[JsonSerializable(typeof(FavoriteM3u8ExportInfo))]
[JsonSerializable(typeof(FavoriteM3u8ImportInfo))]
[JsonSerializable(typeof(FavoritesResult))]
[JsonSerializable(typeof(VersionsCommand))]
[JsonSerializable(typeof(SongVersionMemberInfo))]
[JsonSerializable(typeof(List<SongVersionMemberInfo>))]
[JsonSerializable(typeof(SongVersionGroupInfo))]
[JsonSerializable(typeof(List<SongVersionGroupInfo>))]
[JsonSerializable(typeof(VersionsResult))]
[JsonSerializable(typeof(ShadersCommand))]
[JsonSerializable(typeof(ShaderParameterOptionInfo))]
[JsonSerializable(typeof(List<ShaderParameterOptionInfo>))]
[JsonSerializable(typeof(ShaderParameterInfo))]
[JsonSerializable(typeof(List<ShaderParameterInfo>))]
[JsonSerializable(typeof(ShaderSummaryInfo))]
[JsonSerializable(typeof(List<ShaderSummaryInfo>))]
[JsonSerializable(typeof(ShaderDetailInfo))]
[JsonSerializable(typeof(ShaderDiagnosticInfo))]
[JsonSerializable(typeof(List<ShaderDiagnosticInfo>))]
[JsonSerializable(typeof(ShadersResult))]
[JsonSerializable(typeof(Dictionary<string, double>))]
[JsonSerializable(typeof(MaintenanceCommand))]
[JsonSerializable(typeof(LocalFolderSummaryInfo))]
[JsonSerializable(typeof(List<LocalFolderSummaryInfo>))]
[JsonSerializable(typeof(RemoteSourceBriefInfo))]
[JsonSerializable(typeof(List<RemoteSourceBriefInfo>))]
[JsonSerializable(typeof(ScanStatusInfo))]
[JsonSerializable(typeof(ScanTriggerInfo))]
[JsonSerializable(typeof(SyncSourceStatusInfo))]
[JsonSerializable(typeof(List<SyncSourceStatusInfo>))]
[JsonSerializable(typeof(SyncIssueInfo))]
[JsonSerializable(typeof(List<SyncIssueInfo>))]
[JsonSerializable(typeof(AnalysisStatusInfo))]
[JsonSerializable(typeof(CacheStatsInfo))]
[JsonSerializable(typeof(CacheTrimInfo))]
[JsonSerializable(typeof(MaintenanceResult))]
[JsonSerializable(typeof(List<int>))]
[JsonSerializable(typeof(List<long>))]
[JsonSerializable(typeof(long[]))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(double[]))]
[JsonSerializable(typeof(string[]))]
internal partial class AutomationJson : JsonSerializerContext;

internal static class Wire
{
    // 只在新的发布夹具通过后更新支持的数据库代次。
    internal const int SupportedMain = 32;
    internal const int SupportedSong = 7;
    internal const int MaxBytes = 4 * 1024 * 1024;

    internal static string Digest(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    internal static Reply Failure(Exception error) => new(error switch
    {
        InvalidDataException invalid when invalid.Message.Length <= 64 &&
            System.Text.RegularExpressions.Regex.IsMatch(invalid.Message, @"\A[a-z0-9_]+\z") => invalid.Message,
        UnauthorizedAccessException => "access_denied",
        JsonException or FormatException or DecoderFallbackException => "invalid_arguments",
        OperationCanceledException or TimeoutException => "timeout",
        IOException io when (io.HResult & 0xffff) == 32 => "owner_busy",
        _ => "storage_error"
    });
}
