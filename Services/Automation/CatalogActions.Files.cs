using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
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

        private const string LocalFiles = """
            FROM Music WHERE COALESCE(SourceId,0)=0 AND COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0
            """;

        // 不依赖旧库可能缺失的 LocalLocatorKey。SQLite NOCASE 不能复现非 ASCII 路径的大小写匹配。
        private sealed class FileGroup(string path, int first)
        {
            internal string Path => path;
            internal int First => first;
            internal List<int>? Others;
            internal bool Marked;
            internal bool Truncated;

            internal void Add(int id, bool marked)
            {
                if (id != First)
                {
                    Others ??= [];
                    if (Others.Count < MaxMembers - 1) Others.Add(id);
                    else
                    {
                        Truncated = true;
                        // 超出展示上限的首个缺失标记仍要在续页时复核。
                        if (marked && !Marked) Others.Add(id);
                    }
                }
                Marked |= marked;
            }
        }

        private List<FileGroup> IndexLocalFiles(sqlite3 db)
        {
            var byPath = new Dictionary<string, FileGroup>(StringComparer.OrdinalIgnoreCase);
            var ordered = new List<FileGroup>();
            using var rows = new BatchSql(db, $"SELECT Id,Path,IsMissing {LocalFiles} ORDER BY Id");
            while (rows.Next(Token))
            {
                var path = rows.Text(1) ?? "";
                if (!byPath.TryGetValue(path, out var group))
                {
                    group = new FileGroup(path, rows.Int(0));
                    byPath.Add(path, group);
                    ordered.Add(group);
                }
                group.Add(rows.Int(0), rows.Int(2) != 0);
            }
            if (!command.VerifyLocal) ordered.RemoveAll(static group => !group.Marked);
            return ordered;
        }

        // 按查询的页长分块，块中只有 ID、状态和路径摘要。续读时只访问相应的主键。
        private byte[] EncodeFiles(List<FileGroup> files, int start)
        {
            using var data = new MemoryStream();
            using var writer = new BinaryWriter(data);
            for (int i = start; i < Math.Min(files.Count, start + limit); i++)
            {
                Token.ThrowIfCancellationRequested();
                var group = files[i];
                writer.Write(SHA256.HashData(Encoding.UTF8.GetBytes(group.Path)));
                writer.Write(group.Marked);
                writer.Write(group.Truncated);
                writer.Write((byte)(1 + (group.Others?.Count ?? 0)));
                writer.Write(group.First);
                if (group.Others != null)
                    foreach (int id in group.Others) writer.Write(id);
            }
            return data.ToArray();
        }

        private sealed record FileEntry(byte[] Digest, bool Marked, bool Truncated, int[] Ids);
        private sealed record FileRow(string Path, bool Marked, int Cue);

        private List<(string Path, MissingFile Item)> ResolveFiles(sqlite3 db, byte[] block)
        {
            using var reader = new BinaryReader(new MemoryStream(block));
            var entries = new List<FileEntry>(limit);
            while (reader.BaseStream.Position < block.Length)
            {
                byte[] digest = reader.ReadBytes(32);
                bool marked = reader.ReadBoolean();
                bool truncated = reader.ReadBoolean();
                int[] ids = new int[reader.ReadByte()];
                for (int i = 0; i < ids.Length; i++) ids[i] = reader.ReadInt32();
                entries.Add(new(digest, marked, truncated, ids));
            }

            var rows = new Dictionary<int, FileRow>();
            foreach (int[] ids in entries.SelectMany(e => e.Ids).Chunk(512))
            {
                var keys = string.Join(',', Enumerable.Repeat("?", ids.Length));
                using var query = new BatchSql(db, $"SELECT Id,Path,IsMissing,CueTrackNo {LocalFiles} AND Id IN ({keys})",
                    ids.Cast<object?>().ToArray());
                while (query.Next(Token))
                    rows.Add(query.Int(0), new(query.Text(1) ?? "", query.Int(2) != 0, query.Int(3)));
            }
            var page = new List<(string, MissingFile)>(entries.Count);
            foreach (var entry in entries)
            {
                Token.ThrowIfCancellationRequested();
                if (!rows.TryGetValue(entry.Ids[0], out var first) ||
                    !SHA256.HashData(Encoding.UTF8.GetBytes(first.Path)).AsSpan().SequenceEqual(entry.Digest))
                    throw InvalidCursor();
                bool marked = false;
                var cues = new List<int>();
                for (int i = 0; i < entry.Ids.Length; i++)
                {
                    if (!rows.TryGetValue(entry.Ids[i], out var row) ||
                        !StringComparer.OrdinalIgnoreCase.Equals(first.Path, row.Path)) throw InvalidCursor();
                    marked |= row.Marked;
                    if (i < MaxMembers && row.Cue > 0) cues.Add(row.Cue);
                }
                if (marked != entry.Marked) throw InvalidCursor();
                var ids = entry.Ids.Length > MaxMembers ? entry.Ids[..MaxMembers] : entry.Ids;
                page.Add((first.Path, new("marked_missing", marked, ids, cues.ToArray(), entry.Truncated)));
            }
            return page;
        }

        private async Task<CatalogResult> MissingAsync()
        {
            string scope = "missing-files-v1|" + cursorScope;
            string? cursor = null;
            byte[] block;
            if (command.Cursor == null)
            {
                var files = await context.ReadAsync(IndexLocalFiles).ConfigureAwait(false);
                block = EncodeFiles(files, 0);
                if (files.Count > limit)
                {
                    var session = context.BeginDiagnostic(scope, null);
                    for (int start = limit; start < files.Count; start += limit)
                        session.Append(EncodeFiles(files, start));
                    cursor = session.Continue("0");
                }
            }
            else
            {
                var session = context.BeginDiagnostic(scope, command.Cursor);
                if (!long.TryParse(session.State, NumberStyles.None, CultureInfo.InvariantCulture, out long offset))
                    throw InvalidCursor();
                block = session.Read(offset).FirstOrDefault() ?? throw InvalidCursor();
                if (session.Position < session.Length)
                    cursor = session.Continue(session.Position.ToString(CultureInfo.InvariantCulture));
            }
            var page = await context.ReadAsync(db => ResolveFiles(db, block)).ConfigureAwait(false);
            var missing = new List<MissingFile>();
            foreach (var (path, item) in page)
            {
                Token.ThrowIfCancellationRequested();
                string state = command.VerifyLocal ? Probe(path, out _) : "marked_missing";
                if (state == "present" && !item.MarkedMissing) continue;
                missing.Add(item with { Status = state });
            }
            var report = Report("files", missing.Count, missing.Select(f => Id(f.MusicIds[0]) + ":" + f.Status), null, cursor);
            return report with { MissingFiles = missing };
        }
    }
}
