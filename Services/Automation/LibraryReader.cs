using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record TrackSnapshot(TrackInfo Track, string Path, long Duration, bool Pending, bool Version,
    LyricsDocument? Document, string Kind, string SourceKey, long Revision,
    Dictionary<string, string?> RawFields,
    int? TitleFallback, bool SharedSource,
    string Diagnostic = "",
    bool HasUnmaterializedLegacyLyrics = false,
    LyricsRowSnapshot? VersionOverrideRow = null,
    List<TranslationRowSnapshot>? TranslationRows = null,
    long OriginalGeneration = 0,
    long? OriginalChangeId = null,
    Dictionary<string, (long Generation, long? CurrentChangeId)>? MutationStates = null,
    bool HasDependentTranslation = false,
    int SourceId = 0,
    int CueTrackNo = 0)
{
    internal Dictionary<string, FieldOrigin> Origins { get; } = [];
    internal GroupPlan? Group { get; set; }
    internal string? Error { get; set; }
    internal LyricContext? LyricContext { get; set; }
    internal LyricSidecarUsers? SidecarUsers { get; set; }

    internal (long Generation, long? CurrentChangeId) StateFor(string resourceKey) =>
        MutationStates != null && MutationStates.TryGetValue(resourceKey, out var state) ? state : (0, null);
}

internal sealed class LibraryReader(Query query, Registration grant, string? pendingTicket = null)
{
    internal static readonly string[] Fields =
        ["year", "trackNumber", "diskNumber", "albumArtist", "genre", "composer", "lyricist", "conductor", "catalogNumber",
            "title", "artist", "album"];

    private readonly List<TrackSnapshot> _tracks = [];
    private string? _next;
    internal IReadOnlyList<TrackSnapshot> Tracks => _tracks;
    internal string? NextCursor => _next;

    internal static Registration RegistrationFrom(sqlite3 db)
    {
        using var row = Prepare(db, """
            SELECT LibraryId,InstanceId,GrantRevision,PolicyRevision,Access,PackageFamily,PhysicalKey,Policy
            FROM AutomationLibrary WHERE Id=1
            """);
        if (!Next(row)) throw new InvalidDataException("schema_mismatch");
        var policy = Text(row, 7);
        return new(Text(row, 0), Text(row, 1), Long(row, 2), Long(row, 3), Int(row, 4), Text(row, 5),
            Text(row, 6), policy.Length == 0 ? new("", "", false, "", "") :
            JsonSerializer.Deserialize(policy, AutomationJson.Default.ReadPolicy) ?? throw new InvalidDataException("invalid_policy"),
            Wire.SupportedMain, Wire.SupportedSong, 1);
    }

    internal void CheckAccess(sqlite3 db)
    {
        if (grant.Access is < 1 or > 2 || grant != RegistrationFrom(db)) throw new UnauthorizedAccessException();
        // 只有持有本次替换票据的事务能在日志未收尾时读取。外部查询和其他批次均须等待恢复。
        if (query.Batch?.Action != "request" &&
            BatchSql.Scalar(db, "SELECT 1 FROM AutomationFileOperation WHERE InstanceId=? AND Cleaned=0 AND Ticket IS NOT ?",
            grant.InstanceId, pendingTicket) != null)
            throw new InvalidDataException("recovery_required");
        if (query.Items?.Any(p => p.Advanced || p.Fields != null && p.TaskId != null) == true &&
            (grant.Access != 2 || grant.Policy.WriteUntil <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            throw new UnauthorizedAccessException();
        if (grant.Access < 2 && (query.Command is "export" or "audio_export" ||
            query.Items?.Any(p => p.Lines != null || p.IsLyricsProposal) == true))
            throw new UnauthorizedAccessException();
    }

    // 在 SQLite 快照中只复制有界数据。文件、缓存、解析和管道 I/O 均在事务外。
    internal void Capture(sqlite3 db) => Capture(db, true);

    internal void Capture(sqlite3 db, bool planGroups, int[]? transferIds = null)
    {
        CheckAccess(db);
        if (query.Command == "status") return;
        bool lyrics = transferIds != null || query.Lyric != null || query.Command is "missing" or "export" or "original_missing" or "audio_export" ||
            query.Items?.Any(p => p.Lines != null || p.IsLyricsProposal) == true;
        int after = 0;
        int upper;
        string filter;
        if (transferIds != null)
        {
            upper = int.MaxValue;
            filter = "m.Id IN (" + string.Join(",", transferIds.Select(id => id.ToString(CultureInfo.InvariantCulture))) + ")";
        }
        else if (query.Items != null)
        {
            upper = int.MaxValue;
            filter = "m.Id IN (" + string.Join(",", query.Items.Select(p => p.MusicId.ToString(CultureInfo.InvariantCulture))) + ")";
        }
        else if (query.Lyric is { Scan: false } lyric)
        {
            upper = after = lyric.MusicId!.Value;
            filter = "m.Id=?";
        }
        else if (query.Command is "export" or "audio_export")
        {
            upper = query.MusicId;
            filter = "m.Id=?";
            after = query.MusicId;
        }
        else
        {
            if (query.Cursor is null)
            {
                using var max = Prepare(db, "SELECT MAX(Id) FROM Music");
                if (!Next(max)) throw new InvalidDataException("schema_mismatch");
                upper = Int(max, 0);
            }
            else if (query.Cursor.Split('.') is not [var a, var b, _] ||
                !int.TryParse(a, out after) || !int.TryParse(b, out upper) || after <= 0 || after >= upper ||
                query.Cursor != Cursor(after, upper)) throw new InvalidDataException("invalid_cursor");
            filter = "m.Id>? AND m.Id<=?";
        }

        var columns = lyrics ? """
            ,v.MusicId, CASE WHEN v.MusicId IS NULL THEN l.Lyrics ELSE v.Lyrics END,
            CASE WHEN v.MusicId IS NULL THEN l.LyricsFormat ELSE v.LyricsFormat END,
            CASE WHEN v.MusicId IS NULL THEN l.TranslatedLyrics ELSE v.TranslatedLyrics END,
            CASE WHEN v.MusicId IS NULL THEN l.SourceKind ELSE v.SourceKind END,
            CASE WHEN v.MusicId IS NULL THEN l.SourceKey ELSE v.SourceKey END,
            CASE WHEN v.MusicId IS NULL THEN l.Revision ELSE v.Revision END,
            CASE WHEN v.MusicId IS NULL THEN l.Diagnostic ELSE v.Diagnostic END,
            CASE WHEN v.MusicId IS NULL THEN l.PronunciationLyrics ELSE v.PronunciationLyrics END,
            CASE WHEN v.MusicId IS NULL AND l.SongId IS NULL THEN (
                EXISTS(SELECT 1 FROM MusicLyricsV2 mv WHERE mv.MusicId=s.LyricsSourceMusicId AND (COALESCE(mv.Lyrics,'')<>'' OR COALESCE(mv.Diagnostic,'')<>''))
                OR EXISTS(SELECT 1 FROM MusicLyrics ml WHERE ml.MusicId=s.LyricsSourceMusicId AND (COALESCE(ml.Lyrics,'')<>'' OR COALESCE(ml.Krc,'')<>'' OR COALESCE(ml.TranslatedLyrics,'')<>'' OR COALESCE(ml.TKrc,'')<>''))
            ) ELSE 0 END
            """ : "";
        var joins = lyrics ? """
            LEFT JOIN VersionLyricsOverride v ON v.MusicId=m.Id
            LEFT JOIN SongLyrics l ON l.SongId=m.SongId
            """ : "";
        string shared = query.Items is null && query.Lyric is not { Edit: true } ? "0" :
            "EXISTS(SELECT 1 FROM Music x WHERE x.Path=m.Path COLLATE NOCASE AND x.Id<>m.Id AND COALESCE(x.SourceId,0)=0)";
        static string LikePattern(string value) =>
            "%" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
        string? searchPattern = query.Command == "tracks" && !string.IsNullOrWhiteSpace(query.Search)
            ? LikePattern(query.Search)
            : null;
        string searchClause = searchPattern != null
            ? " AND (m.Title LIKE ? ESCAPE '\\' OR m.Author LIKE ? ESCAPE '\\' OR m.Album LIKE ? ESCAPE '\\' OR m.Path LIKE ? ESCAPE '\\')"
            : "";
        int limit = transferIds?.Length ?? query.Items?.Length ?? query.Lyric?.Limit ?? (query.Lyric != null ? 50 : lyrics ? Math.Min(32, query.Limit) : query.Limit);
        bool includeRemote = transferIds != null || query.Lyric != null && query.Items == null || query.Command == "tracks" && (query.IncludeRemote == true || query.SourceId is > 0);
        string sourceFilter = includeRemote ? "" : " AND COALESCE(m.SourceId,0)=0 AND COALESCE(m.CueTrackNo,0)=0";
        var extraWhere = new StringBuilder();
        var extraBinds = new List<object>();
        if (query.Lyric != null || transferIds != null)
        {
            extraWhere.Append(" AND (COALESCE(m.CueTrackNo,0)=0 OR (m.CueMappingActive=1 AND m.StartSample>=0 AND m.EndSample>m.StartSample AND m.SampleRate>0))");
            if (query.Lyric?.SourceId is int selected)
            {
                extraWhere.Append(" AND COALESCE(m.SourceId,0)=?");
                extraBinds.Add(selected);
            }
        }
        if (query.Command == "tracks")
        {
            if (query.SourceId is int sid)
            {
                extraWhere.Append(" AND COALESCE(m.SourceId,0)=?");
                extraBinds.Add(sid);
            }
            if (query.Genre != null)
            {
                extraWhere.Append(" AND m.Genre LIKE ? ESCAPE '\\'");
                extraBinds.Add(LikePattern(query.Genre));
            }
            if (query.Artist != null)
            {
                extraWhere.Append(" AND m.Author LIKE ? ESCAPE '\\'");
                extraBinds.Add(LikePattern(query.Artist));
            }
            if (query.Album != null)
            {
                extraWhere.Append(" AND m.Album LIKE ? ESCAPE '\\'");
                extraBinds.Add(LikePattern(query.Album));
            }
            if (query.YearMin is int yMin)
            {
                extraWhere.Append(" AND m.Year>=?");
                extraBinds.Add(yMin);
            }
            if (query.YearMax is int yMax)
            {
                extraWhere.Append(" AND m.Year<=?");
                extraBinds.Add(yMax);
            }
            if (query.Favorite is bool fav)
            {
                extraWhere.Append(" AND COALESCE(m.IsFavorite,0)=?");
                extraBinds.Add(fav ? 1 : 0);
            }
            if (query.Format != null)
            {
                extraWhere.Append(" AND LOWER(LTRIM(COALESCE(m.Extension,''),'.'))=?");
                extraBinds.Add(query.Format.ToLowerInvariant());
            }
            if (query.MinSampleRate is int sr)
            {
                extraWhere.Append(" AND m.SampleRate>=?");
                extraBinds.Add(sr);
            }
            if (query.MinBitDepth is int bd)
            {
                extraWhere.Append(" AND m.BitDepth>=?");
                extraBinds.Add(bd);
            }
        }
        using var row = Prepare(db, $"""
            SELECT m.Id,m.SongId,m.MetadataRevision,m.Title,m.Author,m.Album,m.AdditionalMetadataRead,
                m.Year,m.TrackNumber,m.DiskNumber,m.AlbumArtist,m.Genre,m.Composer,m.Lyricist,m.Conductor,m.CatalogNumber,
                m.Path,m.Duration,EXISTS(SELECT 1 FROM PendingMetadataWrite p WHERE p.Path=m.Path OR p.MusicId=m.Id)
                {columns},m.TitleFromFileName,{shared},COALESCE(m.SourceId,0),COALESCE(m.CueTrackNo,0)
            FROM Music m JOIN Song s ON s.Id=m.SongId
            {joins}
            WHERE {filter}{searchClause}{sourceFilter}{extraWhere}
                AND COALESCE(m.IsDetached,0)=0 AND COALESCE(m.IsMissing,0)=0 AND COALESCE(m.IsCueContainer,0)=0
            ORDER BY m.Id LIMIT {limit + 1}
            """);
        if (query.Items is null && transferIds == null)
        {
            raw.sqlite3_bind_int(row, 1, after);
            int bind = 2;
            if (query.Lyric is not { Scan: false } && query.Command is not ("export" or "audio_export")) raw.sqlite3_bind_int(row, bind++, upper);
            if (searchPattern != null)
            {
                for (int k = 0; k < 4; k++)
                    raw.sqlite3_bind_text(row, bind++, searchPattern);
            }
            foreach (var value in extraBinds)
            {
                if (value is int n) raw.sqlite3_bind_int(row, bind++, n);
                else raw.sqlite3_bind_text(row, bind++, (string)value);
            }
        }
        int size = 0;
        while (Next(row))
        {
            if (_tracks.Count >= limit || (query.Items is null && size >= Wire.MaxBytes))
            {
                _next = Cursor(_tracks[^1].Track.MusicId, upper);
                break;
            }
            var fields = new Dictionary<string, string>();
            var rawFields = new Dictionary<string, string?>();
            for (int i = 0; i < Fields.Length; i++)
            {
                int column = i < 9 ? i + 7 : i - 6;
                string? value = raw.sqlite3_column_type(row, column) == raw.SQLITE_NULL ? null : Text(row, column);
                rawFields.Add(Fields[i], value);
                fields.Add(Fields[i], i < 3 && Int(row, i + 7) == 0 ? "" : value ?? "");
            }
            int extra = lyrics ? 29 : 19;
            int sourceId = Int(row, extra + 2);
            int cueTrackNo = Int(row, extra + 3);
            bool isLocalStandard = sourceId == 0 && cueTrackNo == 0;
            var track = new TrackInfo(Int(row, 0), Int(row, 1), Long(row, 2), Text(row, 3), Text(row, 4), Text(row, 5),
                Int(row, 6) != 0, fields,
                SourceId: sourceId != 0 ? sourceId : null,
                CueTrackNo: cueTrackNo != 0 ? cueTrackNo : null);
            LyricsDocument? document = lyrics && raw.sqlite3_column_type(row, 25) != raw.SQLITE_NULL
                ? new(new(Text(row, 20), (LyricsFormat)Int(row, 21)),
                    raw.sqlite3_column_type(row, 22) == raw.SQLITE_NULL ? null : Text(row, 22),
                    raw.sqlite3_column_type(row, 27) == raw.SQLITE_NULL ? null : Text(row, 27))
                : null;
            size += (document?.Original.Content.Length ?? 0) + (document?.TranslationLrc?.Length ?? 0) +
                    (document?.PronunciationLrc?.Length ?? 0);
            if (size > Wire.MaxBytes * 2) throw new InvalidDataException("too_large");
            string path = Text(row, 16);
            // 批次的两次事务都要核对内部快照，包括纯译文。查询输出只提供可用的标签任务摘要。
            if (isLocalStandard && (query.Batch != null || query.Command == "tracks" && grant.Access == 2 && grant.Policy.WriteUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
                query.Items?.Any(p => p.MusicId == track.MusicId && p.Fields != null && p.TaskId != null) == true))
                track = track with { TaskId = Wire.Digest(JsonSerializer.Serialize(track, AutomationJson.Default.TrackInfo)
                    + JsonSerializer.Serialize(grant, AutomationJson.Default.Registration) + Wire.Digest(path)) };
            bool isVersion = lyrics && Int(row, 19) > 0;
            string docKind = lyrics ? Text(row, 23) : "";
            string docSourceKey = lyrics ? Text(row, 24) : "";
            long docRevision = lyrics ? Long(row, 25) : 0;
            string docDiagnostic = lyrics ? Text(row, 26) : "";
            bool hasUnmaterializedLegacy = lyrics && Int(row, 28) != 0;
            LyricsRowSnapshot? overrideRow = isVersion
                ? new(true, Text(row, 20), Int(row, 21),
                    raw.sqlite3_column_type(row, 22) == raw.SQLITE_NULL ? null : Text(row, 22),
                    raw.sqlite3_column_type(row, 27) == raw.SQLITE_NULL ? null : Text(row, 27),
                    docKind, docSourceKey, docDiagnostic, docRevision)
                : null;
            List<TranslationRowSnapshot>? translations = lyrics ? [] : null;
            Dictionary<string, (long Generation, long? CurrentChangeId)>? states = lyrics ? new(StringComparer.Ordinal) : null;
            var snapshot = new TrackSnapshot(track, path, Long(row, 17), Int(row, 18) != 0, isVersion,
                document, docKind, docSourceKey, docRevision, rawFields,
                raw.sqlite3_column_type(row, extra) == raw.SQLITE_NULL ? null : Int(row, extra), Int(row, extra + 1) != 0,
                docDiagnostic, hasUnmaterializedLegacy, overrideRow, translations, 0, null, states, false,
                sourceId, cueTrackNo);
            if (query.Items?.FirstOrDefault(p => p.MusicId == track.MusicId && p.Fields != null) is { } proposal)
                MetadataEdits.Capture(db, snapshot, proposal, planGroups);
            _tracks.Add(snapshot);
        }

        if (lyrics && _tracks.Count > 0)
        {
            string idList = string.Join(",", _tracks.Select(t => t.Track.MusicId.ToString(CultureInfo.InvariantCulture)));
            var byId = _tracks.ToDictionary(t => t.Track.MusicId);
            if (query.Lyric?.WriteFile == true || query.Items?.Any(p => p.WriteFile == true && p.Fields == null) == true)
                LyricSidecarUsers.Capture(db, query, byId);
            if (query.Lyric != null || transferIds != null) LyricContext.Capture(db, idList, byId, ref size);
            if (query.Command != "original_missing")
            {
                using var tRow = new BatchSql(db, $"""
                    SELECT MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                        OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                        TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision
                    FROM LyricsTranslation WHERE MusicId IN ({idList}) ORDER BY MusicId,LanguageKey,OriginalBindingKey
                    """);
                while (tRow.Next())
                {
                    int musicId = (int)tRow.Number(0);
                    string? tLrc = tRow.Text(10);
                    size += tLrc?.Length ?? 0;
                    if (query.Items is null && size > Wire.MaxBytes * 2) throw new InvalidDataException("too_large");
                    byId[musicId].TranslationRows!.Add(new(
                        musicId, tRow.Text(1)!, tRow.Text(2)!,
                        tRow.Text(3)!, tRow.Text(4)!, (int)tRow.Number(5),
                        tRow.Number(6), tRow.Text(7)!, tRow.Text(8)!, tRow.Text(9)!,
                        tLrc, tRow.Text(11)!, tRow.Text(12), tRow.Text(13),
                        tRow.Text(14)!, (int)tRow.Number(15), (int)tRow.Number(16), tRow.Number(17)));
                }
            }
            using (var sRow = new BatchSql(db, $"""
                SELECT MusicId,ResourceKey,Generation,CurrentChangeId FROM LyricsMutationState WHERE MusicId IN ({idList})
                """))
            {
                while (sRow.Next())
                {
                    int musicId = (int)sRow.Number(0);
                    byId[musicId].MutationStates![sRow.Text(1)!] = (sRow.Number(2), sRow.Text(3) == null ? null : sRow.Number(3));
                }
            }
            string targetLang = LyricTasks.Canonical(query.Target);
            for (int i = 0; i < _tracks.Count; i++)
            {
                var snap = _tracks[i];
                int musicId = snap.Track.MusicId;
                var stMap = snap.MutationStates!;
                long origGen = 0;
                long? origChangeId = null;
                if (stMap.TryGetValue(LyricsDocumentPolicy.DbOriginalVersionKey(musicId), out var origState))
                {
                    origGen = origState.Generation;
                    origChangeId = origState.CurrentChangeId;
                }
                bool dependent = false;
                if (query.Items?.FirstOrDefault(p => p.MusicId == musicId && p.IsLyricsProposal) is { } original)
                {
                    dependent = snap.TranslationRows!.Any(t =>
                        t.OriginalSource == LyricsDocumentPolicy.SourceDatabase &&
                        t.OriginalOwnerKind == LyricsDocumentPolicy.OwnerVersion &&
                        t.OriginalOwnerId == musicId &&
                        t.Suppressed == 0 &&
                        !(original.Translation != null && string.Equals(t.LanguageKey, targetLang, StringComparison.Ordinal)) &&
                        stMap.TryGetValue(LyricsDocumentPolicy.DbTranslationKey(musicId, t.LanguageKey, t.OriginalBindingKey), out var st) &&
                        st.CurrentChangeId != null);
                }
                if (origGen != 0 || origChangeId != null || dependent)
                {
                    var updated = snap with
                    {
                        OriginalGeneration = origGen,
                        OriginalChangeId = origChangeId,
                        HasDependentTranslation = dependent
                    };
                    foreach (var pair in snap.Origins) updated.Origins[pair.Key] = pair.Value;
                    updated.Group = snap.Group;
                    updated.Error = snap.Error;
                    _tracks[i] = updated;
                }
            }
        }
    }

    private string Cursor(int after, int upper)
    {
        string prefix = FormattableString.Invariant($"{after}.{upper}.");
        return prefix + Wire.Digest(prefix + JsonSerializer.Serialize(grant, AutomationJson.Default.Registration) +
            JsonSerializer.Serialize(query with { Cursor = null }, AutomationJson.Default.Query));
    }

    internal async Task<Reply> EvaluateAsync(string local, CancellationToken token)
    {
        var result = new List<ReadItem>();
        bool writable = grant.Access == 2 && grant.Policy.WriteUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var page = new Page(grant.LibraryId, grant.InstanceId, grant.GrantRevision, grant.PolicyRevision, writable ? 3 : grant.Access,
            grant.Policy.Location, grant.Schema, grant.SongSchema, result, _next, writable ? grant.Policy.WriteUntil : null,
            writable ? grant.Policy.AllowFileWrites : null);
        var resolver = new LyricTasks(local, grant, query.Target);
        if (query.Items != null)
        {
            foreach (var proposal in query.Items)
            {
                token.ThrowIfCancellationRequested();
                var snapshot = _tracks.Find(t => t.Track.MusicId == proposal.MusicId);
                if (snapshot is null)
                {
                    result.Add(new(null, "unsupported_track", MusicId: proposal.MusicId));
                    continue;
                }
                var item = snapshot.Pending ? new ReadItem(snapshot.Track, "pending_file_write") :
                    proposal.Fields != null ? MetadataEdits.Preview(snapshot, proposal, grant.Policy.AllowFileWrites, token) :
                    proposal.IsLyricsProposal ? await resolver.ResolveLyricsProposalAsync(snapshot, proposal, token).ConfigureAwait(false) :
                    await resolver.ResolveAsync(snapshot, false, proposal, token).ConfigureAwait(false);
                // 同一版本可同时预演译文与标签。共享快照中的内部摘要没有绑定文件，不能当作任务返回。
                if (item.Track is { TaskId: not null } track &&
                    (proposal.Fields == null || proposal.TaskId == null || item.State is not ("would_edit" or "would_fill")))
                    item = item with { Track = track with { TaskId = null } };
                result.Add(item);
            }
        }
        else
        {
            string[]? missing = query.Missing?.Split(',');
            foreach (var snapshot in _tracks)
            {
                token.ThrowIfCancellationRequested();
                var track = snapshot.Track;
                if (query.Command == "tracks")
                {
                    if (missing != null && !missing.Any(name => string.IsNullOrWhiteSpace(track.Fields![name]))) continue;
                    if (snapshot.SourceId != 0 || snapshot.CueTrackNo != 0)
                    {
                        result.Add(new(track with { TaskId = null }, snapshot.SourceId != 0 ? "remote_track" : "cue_track"));
                        continue;
                    }
                    if (grant.Access == 2 && grant.Policy.WriteUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    {
                        try
                        {
                            using var audio = AutomationIdentity.HoldAudio(snapshot.Path, out string stamp);
                            track = track with { TaskId = Wire.Digest(track.TaskId + stamp) };
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                        {
                            result.Add(new(track with { TaskId = null }, "target_changed"));
                            continue;
                        }
                    }
                    else track = track with { TaskId = null };
                    result.Add(new(track, snapshot.Pending ? "pending_file_write" :
                        !track.AdditionalMetadataRead ? "needs_tag_read" : "ok"));
                }
                else if (query.Command == "original_missing")
                {
                    var item = snapshot.Pending ? new(track, "pending_file_write") :
                        await resolver.ResolveOriginalMissingAsync(snapshot, token).ConfigureAwait(false);
                    if (item.State == "missing") result.Add(item);
                }
                else if (query.Command == "audio_export")
                {
                    var item = snapshot.Pending ? new(track, "pending_file_write") :
                        await resolver.ResolveAudioExportAsync(snapshot, query.Prepare ?? "auto", token).ConfigureAwait(false);
                    result.Add(item);
                }
                else
                {
                    var item = snapshot.Pending ? new(track, "pending_file_write") :
                        await resolver.ResolveAsync(snapshot, query.Command == "export", null, token).ConfigureAwait(false);
                    if (query.Command == "export" || item.State == "missing") result.Add(item);
                }
            }
            if (query.Command is "export" or "audio_export" && result.Count == 0) result.Add(new(null, "unsupported_track", MusicId: query.MusicId));
        }
        return new("ok", page);
    }

    internal static ReadItem PreviewFields(TrackInfo track, Proposal proposal)
    {
        if (proposal.MetadataRevision != track.MetadataRevision) return new(track, "revision_conflict");
        if (!track.AdditionalMetadataRead && proposal.ReadTags != true) return new(track, "needs_tag_read");
        if (track.AdditionalMetadataRead && proposal.ReadTags == true) return new(track, "baseline_changed");
        if (proposal.Fields!.Keys.Any(MetadataEdits.IsGroup) != (proposal.Intent == "regroup"))
            return new(track, "regroup_required");
        // 证据会随计划和历史一起保留。要求提交者先去掉链接中的身份、查询与片段。
        string? evidence = proposal.Evidence;
        if (string.IsNullOrWhiteSpace(evidence) || evidence.Length > 512 || evidence.Any(char.IsControl) ||
            evidence.Contains("://", StringComparison.Ordinal) && evidence.AsSpan().IndexOfAny('@', '?', '#') >= 0 ||
            proposal.Fields!.Count == 0)
            return new(track, "invalid_proposal");
        foreach (var (key, value) in proposal.Fields)
        {
            if (!track.Fields!.TryGetValue(key, out string? current) || string.IsNullOrWhiteSpace(value) ||
                value.Length > 256 || value.Any(char.IsControl)) return new(track, "invalid_proposal");
            if (!string.IsNullOrWhiteSpace(current) && proposal.Intent is null or "fill") return new(track, "already_present");
            if (current == value && proposal.WriteFile != true || value.Trim() != value) return new(track, "invalid_proposal");
            if (key is "year" or "trackNumber" or "diskNumber" &&
                (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                 number > 9999 || number.ToString(CultureInfo.InvariantCulture) != value || number < (key == "year" ? 1000 : 1))) return new(track, "invalid_proposal");
        }
        return new(track, proposal.Advanced ? "would_edit" : "would_fill", Proposed: proposal.Fields);
    }

    private static sqlite3_stmt Prepare(sqlite3 db, string sql)
    {
        if (raw.sqlite3_prepare_v2(db, sql, out var row) == raw.SQLITE_OK) return row;
        row?.Dispose();
        throw new InvalidDataException("schema_mismatch");
    }

    private static bool Next(sqlite3_stmt row) => raw.sqlite3_step(row) switch
    {
        raw.SQLITE_ROW => true,
        raw.SQLITE_DONE => false,
        raw.SQLITE_BUSY or raw.SQLITE_LOCKED => throw new InvalidDataException("owner_busy"),
        _ => throw new InvalidDataException("storage_error")
    };

    private static int Int(sqlite3_stmt row, int index) => raw.sqlite3_column_int(row, index);
    private static long Long(sqlite3_stmt row, int index) => raw.sqlite3_column_int64(row, index);
    private static string Text(sqlite3_stmt row, int index)
    {
        if (raw.sqlite3_column_bytes(row, index) > (index is 20 or 22 or 27 ? 4 * LyricsParser.MaxContentLength : 16384))
            throw new InvalidDataException("too_large");
        return raw.sqlite3_column_text(row, index).utf8_to_string() ?? "";
    }
}
