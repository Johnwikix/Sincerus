using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class CatalogActions
{
    internal static readonly CommandDescription[] Descriptions =
    [
        new("tracks get", Execution.Extension),
        new("albums list", Execution.Extension),
        new("albums get", Execution.Extension),
        new("albums tracks", Execution.Extension),
        new("artists list", Execution.Extension),
        new("artists get", Execution.Extension),
        new("artists albums", Execution.Extension),
        new("artists tracks", Execution.Extension),
        new("folders list", Execution.Extension),
        new("folders tracks", Execution.Extension),
        new("duplicates list", Execution.Extension),
        new("tracks missing-files", Execution.Extension),
        new("playlists broken", Execution.Extension),
        new("library doctor", Execution.Extension)
    ];

    internal static CommandDescription Describe(Query query, CommandDescription description)
    {
        var command = query.Catalog!;
        command.Validate();
        if (command.Command != description.Command || command.AsJob != (query.RequestId != null) ||
            query.RequestId != null && !BatchCommand.ValidId(query.RequestId))
            throw new InvalidDataException("invalid_arguments");
        if (command.AsJob) return description with { Access = 3, Mutates = true };
        return command.IncludePath ? description with { Access = 2 } : description;
    }

    internal static async Task<Reply> ExecuteAsync(AutomationContext context)
    {
        var page = new ReadPage(context);
        var result = await page.ExecuteAsync().ConfigureAwait(false);
        context.Token.ThrowIfCancellationRequested();
        return new("ok", Catalog: result);
    }

    // 键只存作用域和摘要，目录路径、服务器地址和文件名都不写入键或游标。
    private static string EntityKey(AutomationContext context, string kind, string name, int? sourceId)
    {
        string scope = (sourceId ?? -1).ToString(CultureInfo.InvariantCulture);
        string symbols = kind == "artist" ? context.Grant.Policy.ArtistSplitSymbols : "";
        return scope + "." + Wire.Digest($"{context.Grant.InstanceId}\0{kind}\0{scope}\0{symbols}\0{name}");
    }

    private static int? KeyScope(string key)
    {
        int dot = key.IndexOf('.');
        if (dot <= 0 || !int.TryParse(key.AsSpan(0, dot), NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out int sourceId) || sourceId < -1) throw NotFound();
        return sourceId < 0 ? null : sourceId;
    }

    private static InvalidDataException NotFound() => new("not_found");
    private static InvalidDataException InvalidCursor() => new("invalid_cursor");
    private static int? Positive(int n) => n > 0 ? n : null;
    private static string Id(int n) => n.ToString(CultureInfo.InvariantCulture);
    private static long Duration(long ticks) => Math.Max(0, ticks / TimeSpan.TicksPerMillisecond);

    internal static string ArtistKey(AutomationContext context, string artist, int? sourceId) =>
        EntityKey(context, "artist", artist, sourceId);

    internal static bool CanCustomize(string name) => name.Length <= 256 && SongVersionPolicy.IsKnownTag(name.AsSpan().Trim()) &&
        !name.Equals("Various Artists", StringComparison.OrdinalIgnoreCase);

    private const string VisibleFrom = "FROM Music m JOIN Song s ON s.Id=m.SongId AND s.MergedIntoSongId IS NULL";
    private const string Visible = VisibleFrom + " " + VisibleWhere;
    private const string VisibleWhere = """
        WHERE COALESCE(m.IsDetached,0)=0 AND COALESCE(m.IsCueContainer,0)=0
          AND (COALESCE(m.SourceId,0)<>0 OR COALESCE(m.IsMissing,0)=0)
          AND (COALESCE(m.SourceId,0)=0 OR EXISTS (SELECT 1 FROM WebDavSource w WHERE w.Id=m.SourceId))
          AND (?1 IS NULL OR COALESCE(m.SourceId,0)=?1)
        """;

    internal static IEnumerable<string> ArtistNames(sqlite3 db, AutomationContext context) =>
        ArtistNames(db, context, null);

    private static IEnumerable<string> ArtistNames(sqlite3 db, AutomationContext context, int? sourceId)
    {
        var splitters = ArtistNameParser.ParseArtistSplitSymbols(context.Grant.Policy.ArtistSplitSymbols);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var song in Projection(db, context, sourceId))
            foreach (string artist in ArtistNameParser.SplitCore(song.Artist, splitters))
                if (seen.Add(artist)) yield return artist;
    }

    internal static string ResolveArtist(sqlite3 db, AutomationContext context, string key)
    {
        var sourceId = KeyScope(key);
        foreach (var name in ArtistNames(db, context, sourceId))
            if (ArtistKey(context, name, sourceId) == key) return name;
        throw NotFound();
    }

    private sealed partial class ReadPage
    {
        private readonly AutomationContext context;
        private readonly CatalogCommand command;
        private readonly int? sourceId;
        private readonly int limit;
        private readonly string cursorScope;
        private readonly string? after;
        private CancellationToken Token => context.Token;
        private string CacheRoot => AutomationAudioCache.ResolveCacheRoot(context.Local, context.Grant.Policy);

        internal ReadPage(AutomationContext context)
        {
            this.context = context;
            command = context.Query.Catalog!;
            limit = command.Limit ?? 50;
            sourceId = command.SourceId;
            string? key = command.ArtistKey ?? command.AlbumKey ?? command.Parent ?? command.FolderKey;
            if (key != null)
            {
                int? scope = KeyScope(key);
                if (sourceId.HasValue && sourceId != scope) throw NotFound();
                sourceId = scope;
            }
            cursorScope = JsonSerializer.Serialize(command with { Cursor = null }, AutomationJson.Default.CatalogCommand);
            if (command.Cursor != null && command.Method != "bytes" && command.Command != "tracks missing-files")
                after = AutomationCursor.Decode(context.Grant, cursorScope, command.Cursor);
        }

        private string Next(string value) => AutomationCursor.Encode(context.Grant, cursorScope, value);

        // 各列表按稳定复合顺序排序，续页必须仍能找到末项身份。删除末项时要求重新读取。
        private List<T> Page<T>(List<T> rows, Func<T, string> key, out string? cursor)
        {
            int start = after == null ? 0 : rows.FindIndex(x => key(x) == after) + 1;
            if (after != null && start == 0) throw InvalidCursor();
            int count = Math.Min(limit, rows.Count - start);
            cursor = start + count < rows.Count ? Next(key(rows[start + count - 1])) : null;
            return rows.GetRange(start, count);
        }

        internal Task<CatalogResult> ExecuteAsync() => command.Command switch
        {
            "tracks get" => TrackAsync(),
            "albums list" or "artists albums" => AlbumsAsync(),
            "artists list" or "artists get" => ArtistsAsync(),
            "albums get" or "albums tracks" or "artists tracks" => AlbumTracksAsync(),
            "folders list" or "folders tracks" => context.ReadAsync(Folders),
            "tracks missing-files" => MissingAsync(),
            "duplicates list" => command.Method == "bytes" ? BytesAsync() : context.ReadAsync(Tags),
            "playlists broken" => context.ReadAsync(Broken),
            "library doctor" => DoctorAsync(),
            _ => throw new InvalidDataException("invalid_arguments")
        };

        private sealed record Cover(int Id, string Path, string? Override, string? Hash);
        private (string Status, string? Source) Status(Cover cover) =>
            ArtActions.SongStatus(context.Local, CacheRoot, context.DatabaseDirectory, cover.Id, cover.Path, cover.Override, cover.Hash);

        private static string Availability(BatchSql row, int start)
        {
            if (row.Int(start) != 0) return "detached";
            if (row.Int(start + 1) != 0) return "container";
            if (row.Int(start + 2) > 0 && row.Int(start + 3) == 0) return "cue_inactive";
            if (row.Int(start + 4) != 0) return row.Int(start + 5) != 0 ? "remote_missing" : "remote_unverified";
            return row.Int(start + 5) != 0 ? "missing" : "indexed";
        }

        private async Task<CatalogResult> TrackAsync()
        {
            var (track, cover) = await context.ReadAsync(db =>
            {
                using var row = new BatchSql(db, """
                    SELECT m.Id,m.SongId,m.SourceId,m.Title,m.Author,m.Album,m.DiskNumber,m.TrackNumber,m.Duration,
                           m.CueTrackNo,s.PreferredMusicId,m.MetadataRevision,m.AdditionalMetadataRead,m.Year,
                           m.AlbumArtist,m.Genre,m.Composer,m.Lyricist,m.Conductor,m.CatalogNumber,m.Extension,
                           m.SampleRate,m.BitDepth,m.Channel,m.BitRate,s.IsFavorite,m.StartSample,m.EndSample,
                           CASE WHEN EXISTS(SELECT 1 FROM VersionLyricsOverride WHERE MusicId=m.Id) THEN 'version'
                                WHEN EXISTS(SELECT 1 FROM SongLyrics WHERE SongId=m.SongId) THEN 'song'
                                WHEN EXISTS(SELECT 1 FROM MusicLyricsV2 v WHERE v.MusicId=s.LyricsSourceMusicId
                                    AND (COALESCE(v.Lyrics,'')<>'' OR COALESCE(v.Diagnostic,'')<>''))
                                  OR EXISTS(SELECT 1 FROM MusicLyrics l WHERE l.MusicId=s.LyricsSourceMusicId
                                    AND (COALESCE(l.Lyrics,'')<>'' OR COALESCE(l.Krc,'')<>'' OR
                                        COALESCE(l.TranslatedLyrics,'')<>'' OR COALESCE(l.TKrc,'')<>'')) THEN 'legacy'
                                ELSE 'not_indexed' END,
                           m.Path,m.CoverOverridePath,m.ImageHash,
                           m.IsDetached,m.IsCueContainer,m.CueTrackNo,m.CueMappingActive,m.SourceId,m.IsMissing
                    FROM Music m LEFT JOIN Song s ON s.Id=m.SongId
                    WHERE m.Id=?1 AND (?2 IS NULL OR COALESCE(m.SourceId,0)=?2)
                    """, command.MusicId, sourceId);
                if (!row.Next(Token)) throw NotFound();
                bool cue = row.Int(9) > 0;
                var item = new CatalogTrack(row.Int(0), row.Int(1), row.Int(2), row.Text(3) ?? "", row.Text(4) ?? "",
                    row.Text(5) ?? "", Positive(row.Int(6)), Positive(row.Int(7)), Duration(row.Number(8)), Positive(row.Int(9)),
                    row.Int(10) == row.Int(0), Availability(row, 32), row.Number(11), row.Int(12) == 0 ? "not_loaded" : "loaded",
                    Positive(row.Int(13)), row.Text(14), row.Text(15), row.Text(16), row.Text(17), row.Text(18), row.Text(19),
                    row.Text(20)?.TrimStart('.').ToLowerInvariant(), Positive(row.Int(21)), Positive(row.Int(22)),
                    Positive(row.Int(23)), Positive(row.Int(24)), row.Int(25) != 0, cue ? row.Number(26) : null,
                    cue ? row.Number(27) : null, LyricsStatus: row.Text(28));
                return (item, new Cover(row.Int(0), row.Text(29) ?? "", row.Text(30), row.Text(31)));
            }).ConfigureAwait(false);

            string? path = null;
            if (command.IncludePath && track.SourceId == 0)
            {
                LibraryCompact.RequireWriteGrant(context.Grant);
                using var file = AutomationIdentity.HoldAudio(cover.Path, context.Local, out _);
                path = Path.GetFullPath(cover.Path);
            }
            var (state, source) = Status(cover);
            return new(command.Command, Track: track with { CoverStatus = state, CoverSource = source, Path = path });
        }
    }
}
