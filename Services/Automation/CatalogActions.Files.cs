using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SQLitePCL;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class CatalogActions
{
    private sealed partial class ReadPage
    {
        private const int MaxMembers = 100;

        private sealed class Cluster
        {
            internal List<DuplicateMember> Members { get; } = [];
            internal int Count;
            internal bool DifferentSongs;
            internal long Shortest = long.MaxValue;
            internal long Longest;

            internal void Add(DuplicateMember item, int maximum = MaxMembers)
            {
                Count++;
                if (Members.Count > 0 && Members[0].SongId != item.SongId) DifferentSongs = true;
                if (Members.Count < maximum) Members.Add(item);
                Shortest = Math.Min(Shortest, item.DurationMs);
                Longest = Math.Max(Longest, item.DurationMs);
            }

            internal DuplicateSet Describe(bool bytes) =>
                new(bytes ? "same_size_and_sha256_blocks" : "title_album_credit_set", bytes ? "byte_identical" : "possible",
                    Count, Members, Longest - Shortest, Count > Members.Count);
        }

        private CatalogResult Tags(sqlite3 db)
        {
            var buckets = new Dictionary<(string TitleAlbum, string Artists), Cluster>();
            using var rows = new BatchSql(db, $"SELECT m.Id,m.SongId,m.Duration,m.Title,m.Album,m.Author {Visible} ORDER BY m.Id", null as object);
            while (rows.Next(Token))
            {
                string? bucket = SongVersionPolicy.GetBucketKey(rows.Text(3) ?? "", rows.Text(4) ?? "");
                if (bucket == null) continue;
                var credits = SongVersionPolicy.ArtistCredits(rows.Text(5) ?? "");
                if (credits.Count == 0) continue;
                // 定长前缀避免含分隔符的标签相撞。按集合分桶，不枚举同名曲目的两两组合。
                var key = (bucket, string.Concat(credits.Order(StringComparer.Ordinal).Select(s => Id(s.Length) + ":" + s)));
                if (!buckets.TryGetValue(key, out var cluster)) buckets.Add(key, cluster = new());
                cluster.Add(new(rows.Int(0), rows.Int(1), Duration(rows.Number(2))));
            }
            var groups = buckets.Values.Where(g => g.Count > 1 && (g.DifferentSongs || command.IncludeGrouped))
                .OrderBy(g => g.Members[0].MusicId).ToList();
            var page = Page(groups, g => Id(g.Members[0].MusicId), out var cursor);
            return Report("duplicates", groups.Count, page.Select(g => Id(g.Members[0].MusicId)), "versions get", cursor)
                with { Total = groups.Count, Duplicates = page.ConvertAll(g => g.Describe(false)) };
        }

        private static bool FileError(Exception error) => error is IOException or UnauthorizedAccessException
            or InvalidDataException or NotSupportedException or ArgumentException;

        private string Probe(string path, out long length) => Probe(path, out length, out _);

        private string Probe(string path, out long length, out string? identity)
        {
            identity = null;
            length = 0;
            try
            {
                if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                    path.AsSpan(2).Contains(':') || !MusicFileTypes.Contains(Path.GetExtension(path)) ||
                    !Path.GetFullPath(path).Equals(path, StringComparison.OrdinalIgnoreCase)) return "unsupported";
                var drive = new DriveInfo(path[..3]);
                var type = drive.DriveType;
                if (type is DriveType.Network or DriveType.CDRom or DriveType.Ram) return "unsupported";
                if (type is DriveType.NoRootDirectory or DriveType.Unknown || !drive.IsReady) return "disk_offline";
                if (type != DriveType.Fixed) return "unsupported";
                if (!LibraryLocation.IsLocalFile(path, context.Local))
                    return drive.IsReady ? "confirmed_missing" : "disk_offline";
                using var file = AutomationIdentity.HoldAudio(path, context.Local, out string stamp);
                length = file.Length;
                identity = stamp;
                return stamp == AutomationIdentity.Stamp(file, path) ? "present" : "changed";
            }
            catch (UnauthorizedAccessException) { return "access_denied"; }
            catch (InvalidDataException) { return "unsupported"; }
            catch (IOException e) when ((e.HResult & 0xffff) is 15 or 21 or 1167) { return "disk_offline"; }
            catch (Exception e) when (FileError(e)) { return "changed"; }
        }

        private sealed class FileGroup(string path, int first)
        {
            internal string Path => path;
            internal int First => first;
            internal List<int> Ids { get; } = [];
            internal List<int> Cues { get; } = [];
            internal bool Marked;
            internal bool Truncated;
        }

        private async Task<CatalogResult> MissingAsync()
        {
            var groups = await context.ReadAsync(db =>
            {
                var files = new Dictionary<string, FileGroup>(StringComparer.OrdinalIgnoreCase);
                using var rows = new BatchSql(db, """
                    SELECT Id,Path,IsMissing,CueTrackNo FROM Music
                    WHERE COALESCE(SourceId,0)=0 AND COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0
                    ORDER BY Id
                    """);
                while (rows.Next(Token))
                {
                    string path = rows.Text(1) ?? "";
                    if (!files.TryGetValue(path, out var file)) files.Add(path, file = new(path, rows.Int(0)));
                    file.Marked |= rows.Int(2) != 0;
                    if (file.Ids.Count < MaxMembers)
                    {
                        file.Ids.Add(rows.Int(0));
                        if (rows.Int(3) > 0) file.Cues.Add(rows.Int(3));
                    }
                    else file.Truncated = true;
                }
                return files.Values.Where(g => command.VerifyLocal || g.Marked).OrderBy(g => g.First).ToList();
            }).ConfigureAwait(false);
            var page = Page(groups, g => Id(g.First), out var cursor);
            var missing = new List<MissingFile>();
            foreach (var file in page)
            {
                Token.ThrowIfCancellationRequested();
                string state = command.VerifyLocal ? Probe(file.Path, out _) : "marked_missing";
                if (state == "present" && !file.Marked) continue;
                missing.Add(new(state, file.Marked, file.Ids.ToArray(), file.Cues.ToArray(), file.Truncated));
            }
            var report = Report("files", missing.Count, missing.Select(f => Id(f.MusicIds[0]) + ":" + f.Status), null, cursor);
            return report with { MissingFiles = missing };
        }

    }
}
