using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;

namespace WinUIMusicPlayer.Services.Automation;

public sealed class VersionsAutomationService(MusicDatabaseService database)
{
    private SQLiteAsyncConnection Db => database.GetDbConnection();

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(VersionGroupRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(VersionMemberRow))]
    internal async Task<Reply> ExecuteAsync(VersionsCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return command.Action switch
            {
                "list" => await ListAsync(command, token).ConfigureAwait(false),
                "get" => await GetAsync(command, token).ConfigureAwait(false),
                "set-preferred" => await SetPreferredAsync(command, token).ConfigureAwait(false),
                _ => throw new InvalidDataException("invalid_arguments")
            };
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException("state_conflict", ex);
        }
    }

    private async Task<Reply> ListAsync(VersionsCommand command, CancellationToken token)
    {
        int minVersions = command.MinVersions ?? 2;
        int offset = command.Offset ?? 0;
        int limit = command.Limit ?? 50;
        int total = 0;
        var groups = new List<SongVersionGroupInfo>();

        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            var args = new List<object>();
            string searchWhere = "";
            if (command.Search != null)
            {
                string pattern = "%" + EscapeLike(command.Search) + "%";
                searchWhere = " AND (s.Title LIKE ? ESCAPE '\\' OR s.Artist LIKE ? ESCAPE '\\' OR s.Album LIKE ? ESCAPE '\\')";
                args.Add(pattern);
                args.Add(pattern);
                args.Add(pattern);
            }
            args.Add(minVersions);

            string baseSql = $"""
                SELECT s.Id, s.Title, s.Artist, s.Album, s.PreferredMusicId, s.IsFavorite, COUNT(m.Id) AS VersionCount
                FROM Song s
                JOIN Music m ON m.SongId=s.Id
                WHERE s.MergedIntoSongId IS NULL
                  AND COALESCE(m.IsDetached,0)=0
                  AND COALESCE(m.IsCueContainer,0)=0{searchWhere}
                GROUP BY s.Id
                HAVING COUNT(m.Id) >= ?
                """;

            total = db.ExecuteScalar<int>($"SELECT COUNT(*) FROM ({baseSql})", args.ToArray());
            var pageArgs = new List<object>(args) { limit, offset };
            var rows = db.Query<VersionGroupRow>(
                $"{baseSql} ORDER BY VersionCount DESC, s.Id ASC LIMIT ? OFFSET ?",
                pageArgs.ToArray());

            foreach (var r in rows)
            {
                groups.Add(new(
                    SongId: r.Id,
                    Title: r.Title ?? "",
                    Artist: r.Artist ?? "",
                    Album: r.Album ?? "",
                    VersionCount: r.VersionCount,
                    PreferredMusicId: r.PreferredMusicId,
                    IsFavorite: r.IsFavorite));
            }
        }).ConfigureAwait(false);

        return new("ok", Versions: new(
            "list",
            Groups: groups,
            Total: total,
            Offset: offset,
            Limit: limit,
            HasMore: offset + groups.Count < total));
    }

    private async Task<Reply> GetAsync(VersionsCommand command, CancellationToken token)
    {
        SongVersionGroupInfo? group = null;
        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            int songId = ResolveSongId(db, command.SongId, command.MusicId);
            group = ReadGroup(db, songId) ?? throw new InvalidDataException("not_found");
        }).ConfigureAwait(false);

        return new("ok", Versions: new("get", Group: group));
    }

    private async Task<Reply> SetPreferredAsync(VersionsCommand command, CancellationToken token)
    {
        int anchorMusicId = 0;
        int songId = 0;
        int? preferred = command.Clear == true ? null : command.PreferredMusicId;

        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            songId = ResolveSongId(db, command.SongId, command.MusicId);
            var exists = db.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM Song WHERE Id=? AND MergedIntoSongId IS NULL", songId);
            if (exists == 0) throw new InvalidDataException("not_found");

            anchorMusicId = db.ExecuteScalar<int>(
                "SELECT Id FROM Music WHERE SongId=? AND COALESCE(IsDetached,0)=0 ORDER BY Id LIMIT 1", songId);
            if (anchorMusicId <= 0) throw new InvalidDataException("not_found");

            if (preferred is int prefId)
            {
                int valid = db.ExecuteScalar<int>(
                    "SELECT COUNT(*) FROM Music WHERE Id=? AND SongId=? AND COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0",
                    prefId, songId);
                if (valid != 1) throw new InvalidDataException("not_found");
            }
        }).ConfigureAwait(false);

        await database.Versions.SetPreferredAsync(anchorMusicId, preferred, token).ConfigureAwait(false);
        await database.PublishLibraryChangesAsync(CancellationToken.None, refreshAllViews: true).ConfigureAwait(false);

        SongVersionGroupInfo? group = null;
        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            group = ReadGroup(db, songId) ?? throw new InvalidDataException("not_found");
        }).ConfigureAwait(false);

        return new("ok", Versions: new("set-preferred", Group: group));
    }

    private static int ResolveSongId(SQLiteConnection db, int? explicitSongId, int? musicId)
    {
        if (explicitSongId is int sid) return sid;
        if (musicId is int mid)
        {
            int found = db.ExecuteScalar<int>("SELECT COALESCE(SongId,0) FROM Music WHERE Id=?", mid);
            if (found <= 0) throw new InvalidDataException("not_found");
            return found;
        }
        throw new InvalidDataException("invalid_arguments");
    }

    private static SongVersionGroupInfo? ReadGroup(SQLiteConnection db, int songId)
    {
        var song = db.FindWithQuery<VersionGroupRow>(
            "SELECT Id, Title, Artist, Album, PreferredMusicId, IsFavorite, 0 AS VersionCount FROM Song WHERE Id=? AND MergedIntoSongId IS NULL",
            songId);
        if (song is null) return null;

        var rows = db.Query<VersionMemberRow>("""
            SELECT Id, SongId, Title, Author, Album, Duration, IsMissing,
                   COALESCE(SourceId,0) AS SourceId, COALESCE(CueTrackNo,0) AS CueTrackNo,
                   Extension, SampleRate, BitDepth, BitRate, Channel
            FROM Music
            WHERE SongId=? AND COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0
            ORDER BY IsMissing ASC, Id ASC
            """, songId);

        var members = new List<SongVersionMemberInfo>(rows.Count);
        foreach (var m in rows)
        {
            members.Add(new(
                MusicId: m.Id,
                SongId: m.SongId,
                Title: m.Title ?? "",
                Artist: m.Author ?? "",
                Album: m.Album ?? "",
                DurationMs: Math.Max(0, m.Duration / TimeSpan.TicksPerMillisecond),
                IsPreferred: song.PreferredMusicId.HasValue && song.PreferredMusicId.Value == m.Id,
                IsMissing: m.IsMissing,
                SourceId: m.SourceId != 0 ? m.SourceId : null,
                CueTrackNo: m.CueTrackNo != 0 ? m.CueTrackNo : null,
                Format: string.IsNullOrEmpty(m.Extension) ? null : m.Extension.TrimStart('.').ToLowerInvariant(),
                SampleRate: m.SampleRate > 0 ? m.SampleRate : null,
                BitDepth: m.BitDepth > 0 ? m.BitDepth : null,
                BitRate: m.BitRate > 0 ? m.BitRate : null,
                Channels: m.Channel > 0 ? m.Channel : null));
        }

        return new(
            SongId: song.Id,
            Title: song.Title ?? "",
            Artist: song.Artist ?? "",
            Album: song.Album ?? "",
            VersionCount: members.Count,
            PreferredMusicId: song.PreferredMusicId,
            IsFavorite: song.IsFavorite,
            Members: members);
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private sealed class VersionGroupRow
    {
        public int Id { get; set; }
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public int? PreferredMusicId { get; set; }
        public bool IsFavorite { get; set; }
        public int VersionCount { get; set; }
    }

    private sealed class VersionMemberRow
    {
        public int Id { get; set; }
        public int SongId { get; set; }
        public string? Title { get; set; }
        public string? Author { get; set; }
        public string? Album { get; set; }
        public long Duration { get; set; }
        public bool IsMissing { get; set; }
        public int SourceId { get; set; }
        public int CueTrackNo { get; set; }
        public string? Extension { get; set; }
        public int SampleRate { get; set; }
        public int BitDepth { get; set; }
        public int BitRate { get; set; }
        public int Channel { get; set; }
    }
}
