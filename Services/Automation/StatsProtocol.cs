using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record StatsCommand(
    string Action,
    string? Range = null,
    string? From = null,
    string? To = null,
    int? TopN = null,
    int? Year = null,
    int? Month = null,
    int? MusicId = null,
    int? OlderThanDays = null,
    string? Genre = null,
    int? YearMin = null,
    int? YearMax = null,
    bool? IncludeRemote = null,
    int? Offset = null,
    int? Limit = null)
{
    internal const int MaxPageLimit = 200;
    internal const int MaxTopN = 50;
    internal const int MaxGenreLength = 128;
    internal const int MaxOlderThanDays = 36500;
    private static readonly DateOnly MinSupportedDate = new(1970, 1, 1);
    private static readonly DateOnly MaxSupportedDate = new(9999, 12, 30);

    [JsonIgnore]
    internal bool Writes => false;

    [JsonIgnore]
    internal bool Mutates => false;

    internal void Validate()
    {
        static InvalidDataException Invalid() => new("invalid_arguments");
        void RequireOnly(bool valid) { if (!valid) throw Invalid(); }

        switch (Action)
        {
            case "summary":
                RequireOnly(Year == null && Month == null && MusicId == null && OlderThanDays == null &&
                    Genre == null && YearMin == null && YearMax == null && IncludeRemote == null &&
                    Offset == null && Limit == null);
                bool hasRange = Range != null;
                bool hasDate = From != null || To != null;
                RequireOnly(!(hasRange && hasDate));
                if (Range is not (null or "7d" or "30d" or "90d" or "365d" or "all")) throw Invalid();
                ValidateDateRange(From, To);
                if (TopN is < 1 or > MaxTopN) throw Invalid();
                break;

            case "report":
                RequireOnly(Year is >= 2000 and <= 2100 && Range == null && From == null && To == null &&
                    TopN == null && MusicId == null && OlderThanDays == null && Genre == null &&
                    YearMin == null && YearMax == null && IncludeRemote == null && Offset == null && Limit == null);
                if (Month is < 1 or > 12) throw Invalid();
                break;

            case "history":
                RequireOnly(Range == null && TopN == null && Year == null && Month == null &&
                    OlderThanDays == null && Genre == null && YearMin == null && YearMax == null &&
                    IncludeRemote == null);
                ValidateDateRange(From, To);
                if (MusicId is <= 0) throw Invalid();
                if (Offset is < 0) throw Invalid();
                if (Limit is < 1 or > MaxPageLimit) throw Invalid();
                break;

            case "unplayed":
                RequireOnly(Range == null && From == null && To == null && TopN == null &&
                    Year == null && Month == null && MusicId == null);
                if (OlderThanDays is < 1 or > MaxOlderThanDays) throw Invalid();
                if (Genre != null && (string.IsNullOrWhiteSpace(Genre) || Genre.Length > MaxGenreLength || Genre.Any(char.IsControl)))
                    throw Invalid();
                if (YearMin is < 1000 or > 9999) throw Invalid();
                if (YearMax is < 1000 or > 9999) throw Invalid();
                if (YearMin.HasValue && YearMax.HasValue && YearMin.Value > YearMax.Value) throw Invalid();
                if (Offset is < 0) throw Invalid();
                if (Limit is < 1 or > MaxPageLimit) throw Invalid();
                break;

            case "audio-profile":
                RequireOnly(Range == null && From == null && To == null && TopN == null &&
                    Year == null && Month == null && MusicId == null && OlderThanDays == null &&
                    Genre == null && YearMin == null && YearMax == null && Offset == null && Limit == null);
                break;

            default:
                throw Invalid();
        }
    }

    internal static bool TryParseDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static void ValidateDateRange(string? from, string? to)
    {
        DateOnly? f = null;
        DateOnly? t = null;
        if (from != null)
        {
            if (!TryParseDate(from, out var parsed) || parsed < MinSupportedDate || parsed > MaxSupportedDate)
                throw new InvalidDataException("invalid_arguments");
            f = parsed;
        }
        if (to != null)
        {
            if (!TryParseDate(to, out var parsed) || parsed < MinSupportedDate || parsed > MaxSupportedDate)
                throw new InvalidDataException("invalid_arguments");
            t = parsed;
        }
        if (f.HasValue && t.HasValue && f.Value > t.Value)
            throw new InvalidDataException("invalid_arguments");
    }
}

internal sealed record StatsTopSongInfo(
    int MusicId,
    string Title,
    string Artist,
    string Album,
    int PlayCount,
    double TotalDurationSeconds);

internal sealed record StatsTopNameInfo(
    string Name,
    int PlayCount,
    double TotalDurationSeconds);

internal sealed record StatsDailyCountInfo(
    string Date,
    int PlayCount);

internal sealed record StatsSummaryInfo(
    string From,
    string To,
    double TotalListeningSeconds,
    int TracksPlayedCount,
    int ActiveDaysCount,
    int[] HourlyCounts,
    List<StatsDailyCountInfo> DailyCounts,
    List<StatsTopSongInfo> TopSongs,
    List<StatsTopNameInfo> TopArtists,
    List<StatsTopNameInfo> TopAlbums);

internal sealed record StatsReportSongInfo(
    string Title,
    long PlayCount);

internal sealed record StatsReportRankInfo(
    string Name,
    long PlayCount);

internal sealed record StatsReportMonthlyArtistInfo(
    int Month,
    string Name,
    double Milliseconds);

internal sealed record StatsReportInfo(
    int Year,
    int? Month,
    bool InProgress,
    long PlayCount,
    double TotalSeconds,
    int ActiveDays,
    long DistinctSongs,
    int LongestStreak,
    long[] PeriodCounts,
    long[] WeekdayCounts,
    long[] HourCounts,
    List<StatsReportSongInfo> TopSongs,
    List<StatsReportRankInfo> TopArtists,
    List<StatsReportRankInfo> TopAlbums,
    List<StatsReportMonthlyArtistInfo>? MonthlyArtists = null,
    string? FirstRecordDate = null,
    string? LatestRecordDate = null);

internal sealed record StatsHistoryItemInfo(
    int Id,
    int MusicId,
    int SongIdAtPlay,
    string Title,
    string Artist,
    string Album,
    long PlayedMs,
    long TotalDurationMs,
    string StartedAtUtc,
    string EndedAtUtc);

internal sealed record StatsUnplayedTrackInfo(
    int MusicId,
    int SongId,
    string Title,
    string Artist,
    string Album,
    string Genre,
    int Year,
    long DurationMs,
    int PlayCount,
    string? LastPlayedAtUtc = null,
    int? SourceId = null,
    int? CueTrackNo = null,
    string? Format = null,
    int? SampleRate = null,
    int? BitDepth = null);

internal sealed record StatsBucketInfo(
    string Key,
    int TrackCount,
    double TotalDurationSeconds);

internal sealed record StatsAudioProfileInfo(
    int TotalTracks,
    int LocalTracks,
    int RemoteTracks,
    int CueTracks,
    int FavoriteTracks,
    double TotalDurationSeconds,
    List<StatsBucketInfo> ByFormat,
    List<StatsBucketInfo> ByQualityTier,
    List<StatsBucketInfo> ByChannels,
    List<StatsBucketInfo> TopGenres,
    List<StatsBucketInfo> ByDecade);

internal sealed record StatsResult(
    string Action,
    StatsSummaryInfo? Summary = null,
    StatsReportInfo? Report = null,
    List<StatsHistoryItemInfo>? History = null,
    List<StatsUnplayedTrackInfo>? Unplayed = null,
    StatsAudioProfileInfo? AudioProfile = null,
    int? Total = null,
    int? Offset = null,
    int? Limit = null,
    bool? HasMore = null);
