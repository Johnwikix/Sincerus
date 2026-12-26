using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SQLitePCL;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

internal sealed class FavoriteM3u8Catalog
{
    internal enum Match { New, Unmatched, Ambiguous, UnverifiedRemote }
    private const string RemoteScheme = "osp-remote";
    private readonly record struct RemoteTrack(int SourceId, string Href, string? SeenRun);
    private readonly record struct SourceIdentity(string Scope, bool IsDav, int ConfigurationRevision);

    internal sealed record Track(int Id, int SongId, string Title, string Author, string Path, int SourceId,
        string CuePath, int CueTrackNo, bool CueMappingActive, long StartSample, long EndSample, int SampleRate,
        bool IsCueContainer, bool IsMissing, long MetadataRevision, bool IsFavorite, long SongRevision,
        bool IsDetached = false, long Duration = 0, int EncodingKind = 0, string? Extension = null, string? CodecId = null,
        int BitDepth = 0, int BitRate = 0, int Channel = 0)
    {
        internal bool IsCueTrack => CueTrackNo > 0;
        internal bool IsRemote => SourceId != 0;
    }

    private const string TrackColumns = """
        m.Id,m.SongId,m.Title,m.Author,m.Path,m.SourceId,m.CuePath,m.CueTrackNo,m.CueMappingActive,
        m.StartSample,m.EndSample,m.SampleRate,m.IsCueContainer,m.IsMissing,m.MetadataRevision,s.IsFavorite,s.Revision
        """;

    private static string Placeholders(int count) => string.Join(',', Enumerable.Repeat("?", count));

    private static IEnumerable<Track> ReadTracks<TKey>(sqlite3 db, IEnumerable<TKey> keys, CancellationToken token, string filter)
    {
        foreach (var batch in keys.Chunk(128))
        {
            token.ThrowIfCancellationRequested();
            using var row = new BatchSql(db, $"""
                SELECT {TrackColumns} FROM Music m JOIN Song s ON s.Id=m.SongId
                WHERE m.IsDetached=0 AND COALESCE(m.IsCueContainer,0)=0 AND s.MergedIntoSongId IS NULL
                {filter}({Placeholders(batch.Length)})
                """, Array.ConvertAll(batch, static key => (object)key!));
            while (row.Next(token)) yield return ReadTrack(row, false);
        }
    }

    private static Track ReadTrack(BatchSql row, bool export) =>
        new(row.Int(0), row.Int(1), row.Text(2) ?? "", row.Text(3) ?? "", row.Text(4) ?? "", row.Int(5),
            row.Text(6) ?? "", row.Int(7), row.Int(8) != 0, row.Number(9), row.Number(10), row.Int(11),
            row.Int(12) != 0, row.Int(13) != 0, row.Number(14), row.Int(15) != 0, row.Number(16),
            export && row.Int(17) != 0, export ? row.Number(18) : 0, export ? row.Int(19) : 0,
            export ? row.Text(20) : null, export ? row.Text(21) : null, export ? row.Int(22) : 0,
            export ? row.Int(23) : 0, export ? row.Int(24) : 0);

    private readonly Dictionary<MusicPlaylistFile.TrackKey, List<Track>> Local = [];
    internal readonly Dictionary<string, SortedDictionary<int, List<Track>>> Cues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Track>> Remote = new(StringComparer.Ordinal);
    private readonly HashSet<string> RemoteSources = new(StringComparer.Ordinal);
    private readonly HashSet<string> UnverifiedRemoteTracks = new(StringComparer.Ordinal);

    // Hash the catalog rows as they are read, then the resolved sequence (including skips).
    // All fields have fixed widths or a length prefix. UTF-16 spans avoid copying large exports.
    internal sealed class Revision(IncrementalHash hash)
    {
        internal void Numbers(params ReadOnlySpan<long> values)
        {
            Span<byte> buffer = stackalloc byte[8];
            foreach (long value in values)
            {
                BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
                hash.AppendData(buffer);
            }
        }

        internal void Text(string? value)
        {
            Numbers(value?.Length ?? -1);
            hash.AppendData(MemoryMarshal.AsBytes(value.AsSpan()));
        }

        internal void Remote(int musicId, int sourceId, string href, string? seenRun)
        {
            Numbers(1, musicId, sourceId);
            Text(href);
            Text(seenRun);
        }

        internal void Target(int songId, Track? music, Match status, int cueTrack = 0) =>
            Numbers(2, songId, music?.Id ?? 0, music?.SourceId ?? 0, (int)status, cueTrack,
                music?.MetadataRevision ?? 0, music?.SongRevision ?? 0, music?.IsFavorite == true ? 1 : 0,
                music?.IsDetached == true ? 1 : 0);
    }

    internal FavoriteM3u8Catalog(sqlite3 db, IEnumerable<MusicPlaylistFile.Entry> entries, CancellationToken token,
        Revision? revision = null)
    {
        HashSet<string> paths = new(StringComparer.Ordinal);
        HashSet<string> sheets = new(StringComparer.Ordinal);
        HashSet<string> requestedLocators = new(StringComparer.Ordinal);
        HashSet<string> digests = new(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (MusicPlaylistFile.IsRemote(entry.Path))
            {
                if (TryReadRemoteLocator(entry.Path, out _, out string locator))
                {
                    requestedLocators.Add(locator);
                    digests.Add(locator[^64..]);
                }
                continue;
            }

            if (MusicPlaylistFile.TrackKey.From(entry) is not { } key) continue;
            paths.Add(key.Path);
            if (entry.IsCueSheet) sheets.Add(key.Path);
        }

        HashSet<int> addedMusic = [];
        foreach (var music in ReadTracks(db, paths, token,
            " AND m.SourceId=0 AND m.LocalLocatorKey IN "))
            AddLocal(music);
        foreach (var music in ReadTracks(db, sheets, token,
            " AND m.SourceId=0 AND m.CueTrackNo>0 AND m.CueLocatorKey IN "))
            AddLocal(music);

        if (digests.Count > 0)
        {
            // The portable locator contains a digest, so resolve its track candidates before opening source scopes.
            var tracks = new Dictionary<int, RemoteTrack>();
            foreach (var batch in digests.Order(StringComparer.Ordinal).Chunk(128))
            {
                using var row = new BatchSql(db, $"""
                    SELECT MusicId,SourceId,Href,SeenRun FROM RemoteTrack WHERE LocatorHrefHash IN ({Placeholders(batch.Length)}) ORDER BY MusicId
                    """, batch);
                while (row.Next(token))
                {
                    var remote = new RemoteTrack(row.Int(1), row.Text(2) ?? "", row.Text(3));
                    tracks.Add(row.Int(0), remote);
                    revision?.Remote(row.Int(0), remote.SourceId, remote.Href, remote.SeenRun);
                }
            }
            var scopes = ReadRemoteScopes(db, token, revision);
            RemoteSources.UnionWith(scopes.Values.Select(source => source.Scope));
            foreach (var music in ReadTracks(db, tracks.Keys, token,
                " AND m.SourceId<>0 AND m.Id IN "))
            {
                if (RemoteLocator(music, scopes, tracks, out bool verified) is not { } locator ||
                    !requestedLocators.Contains(locator)) continue;
                if (verified)
                {
                    Add(Remote, locator, music);
                }
                else UnverifiedRemoteTracks.Add(locator);
            }
        }

        else if (revision != null)
        {
            // A local version may share its song and sync intent with remote versions.
            ReadRemoteScopes(db, token, revision);
        }

        void AddLocal(Track music)
        {
            if (!addedMusic.Add(music.Id) || MusicPlaylistFile.TrackKey.From(music.Path, music.CuePath, music.CueTrackNo, music.CueMappingActive) is not { } key) return;
            Add(Local, key, music);
            if (key.CueTrack > 0)
            {
                if (!Cues.TryGetValue(key.CuePath, out var tracks)) Cues.Add(key.CuePath, tracks = []);
                Add(tracks, key.CueTrack, music);
            }
        }
    }

    internal (Track? Music, Match Status) Resolve(MusicPlaylistFile.Entry entry, int directCueTrack = 0)
    {
        if (MusicPlaylistFile.IsRemote(entry.Path))
        {
            if (!TryReadRemoteLocator(entry.Path, out string scope, out string locator) || !RemoteSources.Contains(scope))
                return (null, Match.UnverifiedRemote);
            if (!Remote.TryGetValue(locator, out var remote) && UnverifiedRemoteTracks.Contains(locator))
                return (null, Match.UnverifiedRemote);
            return UniqueSong(remote, entry, checkCueRange: false);
        }
        if (directCueTrack > 0 && Cues.TryGetValue(entry.Path, out var group))
        {
            group.TryGetValue(directCueTrack, out var tracks);
            return UniqueSong(tracks, entry, checkCueRange: false);
        }
        if (MusicPlaylistFile.TrackKey.From(entry) is not { } key) return (null, Match.Unmatched);
        Local.TryGetValue(key, out var local);
        return UniqueSong(local, entry, checkCueRange: key.CueTrack > 0);
    }

    private static (Track? Music, Match Status) UniqueSong(List<Track>? candidates,
        MusicPlaylistFile.Entry entry, bool checkCueRange)
    {
        Track? match = null;
        if (candidates is not null)
            foreach (var candidate in candidates)
            {
                if (checkCueRange && !MusicPlaylistFile.MatchesCueRange(entry, candidate.StartSample, candidate.EndSample, candidate.SampleRate)) continue;
                if (match is not null && match.SongId != candidate.SongId) return (null, Match.Ambiguous);
                if (match is null || match.IsMissing && !candidate.IsMissing ||
                    match.IsMissing == candidate.IsMissing && candidate.Id < match.Id) match = candidate;
            }
        return (match, match is null ? Match.Unmatched : Match.New);
    }

    private static void Add<TKey>(IDictionary<TKey, List<Track>> index, TKey key, Track music) where TKey : notnull
    {
        if (!index.TryGetValue(key, out var rows)) index.Add(key, rows = []);
        rows.Add(music);
    }

    internal sealed record ExportResult(int Total, int Written, List<string> Skipped, string Content);

    internal static ExportResult Export(sqlite3 db, CancellationToken token, Revision? revision = null)
    {
        var scopes = ReadRemoteScopes(db, token, revision);
        var remotes = new Dictionary<int, RemoteTrack>();
        var songs = new List<(int Id, string Title, int? PreferredMusicId, int FavoriteOrder)>();
        using (var row = new BatchSql(db, """
            SELECT Id,Title,PreferredMusicId,FavoriteOrder FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL
            """))
        {
            while (row.Next(token)) songs.Add((row.Int(0), row.Text(1) ?? "", row.NullableInt(2), row.Int(3)));
        }
        var bySong = new Dictionary<int, List<Track>>();
        using (var row = new BatchSql(db, $"""
            SELECT {TrackColumns},m.IsDetached,m.Duration,m.EncodingKind,m.Extension,m.CodecId,m.BitDepth,m.BitRate,m.Channel,
                   r.SourceId,r.Href,r.SeenRun
            FROM Music m JOIN Song s ON s.Id=m.SongId LEFT JOIN RemoteTrack r ON r.MusicId=m.Id
            WHERE s.IsFavorite=1 AND s.MergedIntoSongId IS NULL ORDER BY m.Id
            """))
        {
            while (row.Next(token))
            {
                var music = ReadTrack(row, true);
                Add(bySong, music.SongId, music);
                if (row.NullableInt(25) is int source)
                {
                    var remote = new RemoteTrack(source, row.Text(26) ?? "", row.Text(27));
                    remotes.Add(music.Id, remote);
                    revision?.Remote(music.Id, source, remote.Href, remote.SeenRun);
                }
            }
        }
        var export = new List<((int Id, string Title, int? PreferredMusicId, int FavoriteOrder) Song, Track? Music, string? Path)>(songs.Count);
        foreach (var song in songs)
        {
            token.ThrowIfCancellationRequested();
            var group = bySong.GetValueOrDefault(song.Id) ?? [];
            // Pick the normal representative with a usable locator. A missing/detached saved path is still a reference.
            var ordered = SongVersionPolicy.Order(group.Where(IsActiveLocator).ToArray(), song.PreferredMusicId,
                static m => new(m.Id, m.IsDetached, m.IsRemote, false, m.IsMissing, m.EncodingKind, m.CodecId,
                    m.Extension, m.SampleRate, m.Channel, m.BitDepth, m.BitRate));
            (Track Music, string Path)? selected = FindExportVersion(ordered, scopes, remotes)
                ?? FindExportVersion(group.Where(music => !IsActiveLocator(music)), scopes, remotes);
            export.Add((song, selected?.Music, selected?.Path));
        }
        export.Sort(static (a, b) =>
        {
            int order = b.Song.FavoriteOrder.CompareTo(a.Song.FavoriteOrder);
            if (order != 0) return order;
            int version = (a.Music?.Id ?? int.MaxValue).CompareTo(b.Music?.Id ?? int.MaxValue);
            return version != 0 ? version : a.Song.Id.CompareTo(b.Song.Id);
        });
        StringBuilder content = new StringBuilder().AppendLine("#EXTM3U");
        List<string> skipped = [];
        foreach (var (song, music, path) in export)
        {
            token.ThrowIfCancellationRequested();
            revision?.Target(song.Id, music, music == null ? Match.Unmatched : Match.New);
            if (music is not null && path is not null) MusicPlaylistFile.WriteEntry(content,
                music.Title, music.Author, TimeSpan.FromTicks(music.Duration), music.CueTrackNo, music.CuePath,
                music.StartSample, music.EndSample, music.SampleRate, music.Path, path);
            else skipped.Add(song.Title);
        }
        string text = content.ToString();
        revision?.Text(text);
        return new(songs.Count, songs.Count - skipped.Count, skipped, text);
    }

    private static bool IsActiveLocator(Track music) => !music.IsDetached && !music.IsCueContainer &&
        (!music.IsCueTrack || music.CueMappingActive);

    private static (Track, string)? FindExportVersion(IEnumerable<Track> versions, Dictionary<int, SourceIdentity> remoteScopes,
        Dictionary<int, RemoteTrack> remotes)
    {
        foreach (var music in versions)
        {
            string? path;
            if (music.IsRemote)
            {
                path = RemoteLocator(music, remoteScopes, remotes, out bool verified);
                if (!verified) continue;
            }
            else path = MusicPlaylistFile.NormalizeLocalPath(music.Path);
            if (path is null || path.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0 || path.StartsWith('#')) continue;
            if (music.IsCueTrack && (music.SampleRate <= 0 || music.EndSample <= music.StartSample ||
                MusicPlaylistFile.NormalizeLocalPath(music.CuePath) is null || music.CuePath.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)) continue;
            return (music, path);
        }
        return null;
    }

    private const string RemoteScopeSql = """
        SELECT s.Id,s.Kind,s.BaseUri,s.UserName,s.ConfigurationRevision,COALESCE(r.AccountKey,'') AS AccountKey,
               s.Enabled,r.FavoritesEnabled,r.Revision
        FROM WebDavSource s LEFT JOIN RemoteSyncSource r ON r.SourceId=s.Id ORDER BY s.Id
        """;

    private static Dictionary<int, SourceIdentity> ReadRemoteScopes(sqlite3 db, CancellationToken token, Revision? revision)
    {
        Dictionary<int, SourceIdentity> scopes = [];
        using var row = new BatchSql(db, RemoteScopeSql);
        while (row.Next(token))
        {
            if (revision != null)
            {
                revision.Numbers(3, row.Int(0), row.Int(1), row.Int(4), row.Int(6), row.Int(7), row.Number(8));
                revision.Text(row.Text(2));
                revision.Text(row.Text(3));
                revision.Text(row.Text(5));
            }
            int kind = row.Int(1);
            string? login = row.Text(kind == 0 ? 3 : 5);
            if (string.IsNullOrWhiteSpace(login) || !Uri.TryCreate(row.Text(2), UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                continue;
            string endpoint = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            string scope = Digest(FormattableString.Invariant($"{kind}\n{endpoint}\n{login}"));
            scopes.Add(row.Int(0), new(scope, kind == 0, row.Int(4)));
        }
        return scopes;
    }

    private static string? RemoteLocator(Track music, Dictionary<int, SourceIdentity> scopes, Dictionary<int, RemoteTrack> tracks,
        out bool verified)
    {
        verified = false;
        if (!scopes.TryGetValue(music.SourceId, out var scope) || !tracks.TryGetValue(music.Id, out var track) ||
            track.SourceId != music.SourceId || string.IsNullOrWhiteSpace(track.Href)) return null;

        if (!scope.IsDav) verified = true;
        else
        {
            // Older rows have no account stamp. Only the original unedited configuration is safe to infer.
            string run = track.SeenRun ?? "";
            int marker = run.IndexOf('/');
            verified = marker >= 0 ? run.AsSpan(marker + 1).SequenceEqual(scope.Scope) : scope.ConfigurationRevision == 0;
        }
        return $"{RemoteScheme}://{scope.Scope}/{Digest(track.Href)}";
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool TryReadRemoteLocator(string path, out string scope, out string locator)
    {
        scope = locator = "";
        if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) || uri.Scheme != RemoteScheme || uri.Port != -1 ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
        if (uri.AbsolutePath.Length != 65 || uri.AbsolutePath[0] != '/') return false;
        string hash = uri.AbsolutePath[1..];
        if (uri.Host.Length != 64 || hash.Length != 64 || !uri.Host.All(char.IsAsciiHexDigit) || !hash.All(char.IsAsciiHexDigit)) return false;
        scope = uri.Host.ToLowerInvariant();
        locator = $"{RemoteScheme}://{scope}/{hash.ToLowerInvariant()}";
        return true;
    }
}
