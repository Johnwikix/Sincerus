using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SQLitePCL;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class CatalogActions
{
    private sealed partial class ReadPage
    {
        private sealed class Credits(string[] splitters)
        {
            private readonly Dictionary<string, string[]> saved = new(StringComparer.Ordinal);

            internal string[] Names(string author)
            {
                if (saved.TryGetValue(author, out var names)) return names;
                if (saved.Count >= 4096) saved.Clear();
                return saved[author] = ArtistNameParser.SplitCore(author, splitters);
            }
        }

        private Credits CreateCredits() => new(ArtistNameParser.ParseArtistSplitSymbols(context.Grant.Policy.ArtistSplitSymbols));
        private bool MatchesSearch(string text) => command.Search == null || text.Contains(command.Search, StringComparison.OrdinalIgnoreCase);

        private sealed class ArtistCounts(string name)
        {
            internal string Name => name;
            internal HashSet<string> Albums { get; } = new(StringComparer.Ordinal);
            internal HashSet<int> Songs { get; } = [];
            internal int? FirstYear;
            internal int? LastYear;

            internal void Add(int song, string album, int year)
            {
                Songs.Add(song);
                Albums.Add(album);
                if (year <= 0) return;
                if (FirstYear == null || year < FirstYear) FirstYear = year;
                if (LastYear == null || year > LastYear) LastYear = year;
            }
        }

        private async Task<CatalogResult> ArtistsAsync()
        {
            var artists = await context.ReadAsync(db =>
            {
                var credits = CreateCredits();
                var groups = new Dictionary<string, ArtistCounts>(StringComparer.Ordinal);
                foreach (var song in Projection(db, context, sourceId))
                {
                    foreach (string artist in credits.Names(song.Artist))
                    {
                        if (!MatchesSearch(artist) || command.Name != null && artist != command.Name) continue;
                        if (!groups.TryGetValue(artist, out var counts)) groups.Add(artist, counts = new(artist));
                        counts.Add(song.SongId, song.Album, song.Year);
                    }
                }
                return groups.Values.ToList();
            }).ConfigureAwait(false);

            string Key(ArtistCounts counts) => ArtistKey(context, counts.Name, sourceId);
            CatalogArtist Convert(ArtistCounts counts)
            {
                Token.ThrowIfCancellationRequested();
                bool canCustomize = CanCustomize(counts.Name);
                var (status, source) = ArtActions.ArtistStatus(context.Local, CacheRoot, counts.Name, context.Grant.Policy.AutoArtistImage, canCustomize);
                return new(Key(counts), counts.Name, counts.Songs.Count, counts.Albums.Count, counts.FirstYear,
                    counts.LastYear, status, source, canCustomize);
            }
            if (command.Command == "artists get")
            {
                var hit = artists.Find(row => command.ArtistKey == null || command.ArtistKey == Key(row)) ?? throw NotFound();
                return new(command.Command, Artist: Convert(hit));
            }
            artists.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name));
            var page = Page(artists, Key, out var cursor);
            return new(command.Command, cursor, artists.Count, Artists: page.ConvertAll(Convert));
        }

        private sealed class AlbumCounts(string name)
        {
            internal string Name => name;
            internal HashSet<int> Sources { get; } = [];
            internal HashSet<int> Songs { get; } = [];
            internal HashSet<int>? Matched;
            internal int Versions;
            internal int CoverId;
            internal bool Local;
            internal string? Credit;
            internal bool Multiple;

            internal void Add(DisplaySong song, string[] names, string? artist)
            {
                int musicId = song.MusicId;
                int songId = song.SongId;
                int source = song.Source;
                Versions += song.Versions;
                if (song.Sources != null) Sources.UnionWith(song.Sources);
                else Sources.Add(source);
                Songs.Add(songId);
                if (artist != null && names.Contains(artist)) (Matched ??= []).Add(songId);
                Credit ??= names[0];
                Multiple |= names.Length > 1 || Credit != names[0];
                if (CoverId == 0 || !Local && source == 0 || Local == (source == 0) && musicId < CoverId)
                {
                    CoverId = musicId;
                    Local = source == 0;
                }
            }

            internal CatalogAlbum ToAlbum(string key, string status) =>
                new(key, name, Sources.Order().ToArray(), Songs.Count, Versions, Multiple, status, Matched?.Count);
        }

        private string AlbumKey(string name) => EntityKey(context, "album", name, sourceId);

        private async Task<CatalogResult> AlbumsAsync()
        {
            var (albums, covers, cursor, total) = await context.ReadAsync(db =>
            {
                string? artist = command.ArtistKey == null ? command.Name : ResolveArtist(db, context, command.ArtistKey);
                var credits = CreateCredits();
                var counts = new Dictionary<string, AlbumCounts>(StringComparer.Ordinal);
                foreach (var song in Projection(db, context, sourceId))
                {
                    string album = song.Album;
                    if (!MatchesSearch(album)) continue;
                    if (!counts.TryGetValue(album, out var group)) counts.Add(album, group = new(album));
                    group.Add(song, credits.Names(song.Artist), artist);
                }

                var list = counts.Values.Where(g => artist == null || g.Matched != null).ToList();
                if (command.Command == "artists albums" && list.Count == 0) throw NotFound();
                list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                var page = Page(list, g => AlbumKey(g.Name), out var next);
                var images = new Dictionary<int, Cover>();
                if (page.Count > 0)
                {
                    string marks = string.Join(',', Enumerable.Repeat("?", page.Count));
                    using var image = new BatchSql(db, $"SELECT Id,Path,CoverOverridePath,ImageHash FROM Music WHERE Id IN ({marks})",
                        page.Select(g => (object?)g.CoverId).ToArray());
                    while (image.Next(Token)) images.Add(image.Int(0), new(image.Int(0), image.Text(1) ?? "", image.Text(2), image.Text(3)));
                }
                return (page, images, next, list.Count);
            }).ConfigureAwait(false);
            var cards = new List<CatalogAlbum>(albums.Count);
            foreach (var album in albums)
            {
                Token.ThrowIfCancellationRequested();
                cards.Add(album.ToAlbum(AlbumKey(album.Name), Status(covers[album.CoverId]).Status));
            }
            return new(command.Command, cursor, total, Albums: cards);
        }

        private const string TrackColumns = """
            m.Id,m.SongId,m.SourceId,m.Title,m.Author,m.Album,m.DiskNumber,m.TrackNumber,m.Duration,
            m.CueTrackNo,s.PreferredMusicId,m.IsDetached,m.IsCueContainer,m.CueTrackNo,m.CueMappingActive,m.SourceId,m.IsMissing
            """;
        private static CatalogTrack ReadTrack(BatchSql row) => new(row.Int(0), row.Int(1), row.Int(2),
            row.Text(3) ?? "", row.Text(4) ?? "", row.Text(5) ?? "", Positive(row.Int(6)), Positive(row.Int(7)),
            Duration(row.Number(8)), Positive(row.Int(9)), row.Int(10) == row.Int(0), Availability(row, 11));

        private string ResolveAlbum(sqlite3 db)
        {
            if (command.Name != null) return command.Name;
            using var rows = new BatchSql(db, $"SELECT DISTINCT COALESCE(m.Album,'') {Visible}", sourceId);
            while (rows.Next(Token))
            {
                string name = rows.Text(0)!;
                if (AlbumKey(name) == command.AlbumKey) return name;
            }
            throw NotFound();
        }

        private async Task<CatalogResult> AlbumTracksAsync()
        {
            bool byArtist = command.Command == "artists tracks";
            bool details = command.Command == "albums get";
            var (versions, counts, cover) = await context.ReadAsync(db =>
            {
                string? artist = byArtist ? command.Name ?? ResolveArtist(db, context, command.ArtistKey!) : null;
                string? album = byArtist ? null : ResolveAlbum(db);
                var credits = CreateCredits();
                AlbumCounts? group = details ? new(album!) : null;
                var selected = new Dictionary<int, DisplaySong>();
                foreach (var song in Projection(db, context, sourceId))
                {
                    if (album != null && song.Album != album ||
                        artist != null && !credits.Names(song.Artist).Contains(artist)) continue;
                    selected.Add(song.SongId, song);
                    group?.Add(song, credits.Names(song.Artist), null);
                }
                if (selected.Count == 0) throw NotFound();
                var items = new List<CatalogTrack>(selected.Count);
                string fields = details ? ",m.Year,m.AlbumArtist,m.Genre,m.CatalogNumber" : "";
                using var rows = new BatchSql(db, $"SELECT {TrackColumns}{fields} {Visible}", sourceId);
                while (rows.Next(Token))
                {
                    if (!selected.TryGetValue(rows.Int(1), out var song) ||
                        !command.AllVersions && rows.Int(0) != song.MusicId) continue;
                    var track = ReadTrack(rows);
                    if (track.MusicId == song.MusicId && song.Cached)
                        track = track with { Availability = "remote_cached" };
                    if (details)
                        track = track with { Year = Positive(rows.Int(17)), AlbumArtist = rows.Text(18),
                            Genre = rows.Text(19), CatalogNumber = rows.Text(20) };
                    items.Add(track);
                }
                if (items.Count == 0) throw NotFound();
                Cover? image = null;
                if (group != null)
                {
                    using var row = new BatchSql(db, "SELECT Path,CoverOverridePath,ImageHash FROM Music WHERE Id=?", group.CoverId);
                    if (!row.Next(Token)) throw NotFound();
                    image = new(group.CoverId, row.Text(0) ?? "", row.Text(1), row.Text(2));
                }
                return (items, group, image);
            }).ConfigureAwait(false);

            var tracks = versions;
            if (details)
            {
                var conflicts = new List<string>();
                void Compare<T>(string tag, Func<CatalogTrack, T> value)
                {
                    if (versions.Select(value).Distinct().Skip(1).Any()) conflicts.Add(tag);
                }
                Compare("year", x => x.Year);
                Compare("albumArtist", x => x.AlbumArtist ?? "");
                Compare("genre", x => x.Genre ?? "");
                Compare("catalogNumber", x => x.CatalogNumber ?? "");
                var discs = tracks.GroupBy(t => t.DiskNumber).OrderBy(g => g.Key ?? int.MaxValue).Select(Disc).ToList();
                var card = counts!.ToAlbum(AlbumKey(counts.Name), Status(cover!).Status);
                return new(command.Command, Album: card with { DurationMs = tracks.Sum(x => x.DurationMs),
                    Discs = discs, ConflictingTags = conflicts.ToArray() });
            }
            tracks = tracks.OrderBy(t => t.DiskNumber ?? int.MaxValue).ThenBy(t => t.TrackNumber ?? int.MaxValue)
                .ThenBy(t => t.Title, StringComparer.Ordinal).ThenBy(t => t.MusicId).ToList();
            var page = Page(tracks, t => Id(t.MusicId), out var cursor);
            return new(command.Command, cursor, tracks.Count, Tracks: page);
        }

        private static CatalogDisc Disc(IGrouping<int?, CatalogTrack> disc)
        {
            var known = disc.Where(t => t.TrackNumber.HasValue).GroupBy(t => t.TrackNumber!.Value).OrderBy(g => g.Key);
            List<int> gaps = [], repeats = [];
            int? previous = null;
            bool truncated = false;
            foreach (var group in known)
            {
                if (group.Count() > 1)
                {
                    if (repeats.Count < 200) repeats.Add(group.Key);
                    else truncated = true;
                }
                // 损坏标签可能接近 int.MaxValue，限制每盘样本，绝不按最大轨号分配。
                if (previous.HasValue)
                    for (long n = (long)previous + 1; n < group.Key; n++)
                    {
                        if (gaps.Count == 200) { truncated = true; break; }
                        gaps.Add((int)n);
                    }
                previous = group.Key;
            }
            return new(disc.Key, disc.Count(), disc.Count(t => !t.TrackNumber.HasValue),
                gaps.ToArray(), repeats.ToArray(), truncated);
        }
    }
}
