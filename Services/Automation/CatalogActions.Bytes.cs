using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class CatalogActions
{
    private sealed partial class ReadPage
    {
        private const int BlockSize = 1024 * 1024;
        private const int CandidateSize = 56; // 版本、歌曲、时长、长度、身份摘要
        private const int FingerprintSize = 48; // 版本、歌曲、时长、内容摘要
        private const int ProbePage = 2048;
        private const int HashPage = 128;

        private sealed record Media(string Path, DuplicateMember Member);
        private sealed class ByteScan
        {
            internal int LastId;
            internal int Skipped;
            internal long CandidateOffset;
            internal long Fingerprints;
            internal int CandidateIndex;
            internal long Position;
            internal byte[] Digest = new byte[32];
            internal long Results;

            internal string Save() => FormattableString.Invariant(
                $"{LastId},{Skipped},{CandidateOffset},{Fingerprints},{CandidateIndex},{Position},{Convert.ToHexString(Digest)},{Results}");

            internal static ByteScan Load(string value)
            {
                if (value == "") return new();
                if (value.Split(',') is not [var id, var skipped, var offset, var fingerprints, var index, var position,
                        var hash, var results] || hash.Length != 64 || hash.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0)
                    throw InvalidCursor();
                var state = new ByteScan { Digest = Convert.FromHexString(hash) };
                const NumberStyles style = NumberStyles.None;
                var format = CultureInfo.InvariantCulture;
                if (!int.TryParse(id, style, format, out state.LastId) ||
                    !int.TryParse(skipped, style, format, out state.Skipped) ||
                    !long.TryParse(offset, style, format, out state.CandidateOffset) ||
                    !long.TryParse(fingerprints, style, format, out state.Fingerprints) ||
                    !int.TryParse(index, style, format, out state.CandidateIndex) ||
                    !long.TryParse(position, style, format, out state.Position) ||
                    !long.TryParse(results, style, format, out state.Results) || state.Position % BlockSize != 0)
                    throw InvalidCursor();
                return state;
            }
        }

        // 先按 ID 读取一页普通本地音源。哈希阶段按已登记的候选 ID 批量复核，绝不从游标打开路径。
        private List<Media> MediaPage(sqlite3 db, int start, int[]? ids = null)
        {
            var files = new List<Media>();
            string filter = ids == null ? "m.Id>?2 ORDER BY m.Id LIMIT ?3" :
                $"m.Id IN ({string.Join(',', Enumerable.Repeat("?", ids.Length))}) ORDER BY m.Id";
            using var rows = new BatchSql(db, $"""
                SELECT m.Id,m.SongId,m.Duration,m.Path {Visible}
                AND COALESCE(m.CueTrackNo,0)=0 AND {filter}
                """, ids == null ? [0, start, ProbePage + 1] : [0, .. ids.Cast<object?>()]);
            while (rows.Next(Token))
                files.Add(new(rows.Text(3) ?? "", new(rows.Int(0), rows.Int(1), Duration(rows.Number(2)))));
            return files;
        }

        private static DuplicateMember Member(ReadOnlySpan<byte> entry) => new(
            BinaryPrimitives.ReadInt32LittleEndian(entry), BinaryPrimitives.ReadInt32LittleEndian(entry[4..]),
            BinaryPrimitives.ReadInt64LittleEndian(entry[8..]));

        private static long FileLength(ReadOnlySpan<byte> entry) => BinaryPrimitives.ReadInt64LittleEndian(entry[16..]);

        private async Task<bool> CollectLengthsAsync(DiagnosticSession session, ByteScan scan, long started)
        {
            var files = await context.ReadAsync(db => MediaPage(db, scan.LastId)).ConfigureAwait(false);
            using var entries = new MemoryStream();
            using var writer = new BinaryWriter(entries);
            int inspected = 0;
            foreach (var file in files.Take(ProbePage))
            {
                Token.ThrowIfCancellationRequested();
                if (inspected > 0 && Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(6)) break;
                inspected++;
                scan.LastId = file.Member.MusicId;
                if (Probe(file.Path, out long size, out var stamp) != "present" || size <= 0)
                {
                    scan.Skipped++;
                    continue;
                }
                writer.Write(file.Member.MusicId);
                writer.Write(file.Member.SongId);
                writer.Write(file.Member.DurationMs);
                writer.Write(size);
                writer.Write(SHA256.HashData(Encoding.UTF8.GetBytes(stamp!)));
            }
            if (entries.Length > 0) session.Append(entries.GetBuffer().AsSpan(0, (int)entries.Length));
            return inspected == files.Count;
        }

        // 尺寸只采集一次。两遍线性读取紧凑的会话记录，剔除唯一尺寸和仅同组的文件。
        private void SelectCandidates(DiagnosticSession session, ByteScan scan)
        {
            var lengths = new Dictionary<long, int>();
            foreach (var block in session.Read())
            {
                if (block.Length % CandidateSize != 0) throw InvalidCursor();
                for (int i = 0; i < block.Length; i += CandidateSize)
                {
                    var item = block.AsSpan(i, CandidateSize);
                    long length = FileLength(item);
                    int song = Member(item).SongId;
                    if (!lengths.TryAdd(length, song) && (command.IncludeGrouped || lengths[length] != song))
                        lengths[length] = 0;
                }
            }

            scan.CandidateOffset = session.Length;
            var candidates = new byte[HashPage * CandidateSize];
            int count = 0;
            foreach (var block in session.Read())
                for (int i = 0; i < block.Length; i += CandidateSize)
                {
                    var item = block.AsSpan(i, CandidateSize);
                    if (lengths[FileLength(item)] != 0) continue;
                    item.CopyTo(candidates.AsSpan(count));
                    count += CandidateSize;
                    if (count != candidates.Length) continue;
                    session.Append(candidates);
                    count = 0;
                }
            if (count > 0) session.Append(candidates.AsSpan(0, count));
            scan.Fingerprints = session.Length;
        }

        private async Task<bool> HashCandidatesAsync(DiagnosticSession session, ByteScan scan, long started)
        {
            byte[] candidates = session.Read(scan.CandidateOffset).FirstOrDefault() ?? throw InvalidCursor();
            long next = session.Position;
            int count = candidates.Length / CandidateSize;
            if (count > HashPage || scan.CandidateIndex >= count || candidates.Length % CandidateSize != 0)
                throw InvalidCursor();
            int[] ids = new int[count - scan.CandidateIndex];
            for (int i = 0; i < ids.Length; i++)
                ids[i] = Member(candidates.AsSpan((scan.CandidateIndex + i) * CandidateSize)).MusicId;
            var media = await context.ReadAsync(db => MediaPage(db, 0, ids)).ConfigureAwait(false);
            if (media.Count != ids.Length) throw InvalidCursor();

            using var completed = new MemoryStream();
            int budget = Math.Min(128, 8 * limit);
            int processed = 0;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(BlockSize + 32);
            try
            {
                foreach (var file in media)
                {
                    Token.ThrowIfCancellationRequested();
                    var candidate = candidates.AsMemory(scan.CandidateIndex * CandidateSize, CandidateSize);
                    if (file.Member != Member(candidate.Span)) throw InvalidCursor();
                    long size = FileLength(candidate.Span);
                    using var stream = AutomationIdentity.HoldAudio(file.Path, context.Local, out var stamp);
                    if (scan.Position >= size || size != stream.Length ||
                        !candidate.Span[24..].SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(stamp))))
                        throw InvalidCursor();

                    // 固定边界串联每个块的 SHA-256。文件过大时只保存位置和摘要，
                    // 下页先核对同一文件的身份、长度和写入时间，再从上一个完整块续读。
                    stream.Position = scan.Position;
                    while (scan.Position < size)
                    {
                        Token.ThrowIfCancellationRequested();
                        int length = (int)Math.Min(BlockSize, size - scan.Position);
                        scan.Digest.CopyTo(buffer, 0);
                        await stream.ReadExactlyAsync(buffer.AsMemory(32, length), Token).ConfigureAwait(false);
                        SHA256.HashData(buffer.AsSpan(0, length + 32), scan.Digest);
                        scan.Position += length;
                        processed++;
                        if (processed == budget || Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(8)) break;
                    }
                    if (stamp != AutomationIdentity.Stamp(stream, file.Path)) throw InvalidCursor();
                    if (scan.Position < size) break;
                    completed.Write(candidate.Span[..16]);
                    completed.Write(scan.Digest);
                    scan.Position = 0;
                    scan.Digest.AsSpan().Clear();
                    scan.CandidateIndex++;
                    if (processed == budget || Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(8)) break;
                }
            }
            catch (Exception error) when (FileError(error)) { throw InvalidCursor(); }
            finally { ArrayPool<byte>.Shared.Return(buffer); }

            if (completed.Length != 0) session.Append(completed.GetBuffer().AsSpan(0, (int)completed.Length));
            if (scan.CandidateIndex < count) return false;
            scan.CandidateIndex = 0;
            scan.CandidateOffset = next;
            return next == scan.Fingerprints;
        }

        private void GroupFingerprints(DiagnosticSession session, ByteScan scan)
        {
            var groups = new Dictionary<string, Cluster>(StringComparer.Ordinal);
            foreach (var block in session.Read(scan.Fingerprints))
            {
                if (block.Length % FingerprintSize != 0) throw InvalidCursor();
                for (int i = 0; i < block.Length; i += FingerprintSize)
                {
                    string key = Convert.ToHexString(block.AsSpan(i + 16, 32));
                    if (!groups.TryGetValue(key, out var group)) groups.Add(key, group = new());
                    group.Add(Member(block.AsSpan(i)));
                }
            }
            scan.Results = session.Length;
            var matches = groups.Values.Where(g => g.Count > 1 && (command.IncludeGrouped || g.DifferentSongs))
                .OrderBy(g => g.Members[0].MusicId);
            var page = new List<DuplicateSet>(limit);
            foreach (var group in matches)
            {
                page.Add(group.Describe(true));
                if (page.Count != limit) continue;
                session.Append(JsonSerializer.SerializeToUtf8Bytes(page, AutomationJson.Default.ListDuplicateSet));
                page.Clear();
            }
            if (page.Count != 0) session.Append(JsonSerializer.SerializeToUtf8Bytes(page, AutomationJson.Default.ListDuplicateSet));
        }

        private async Task<CatalogResult> BytesAsync()
        {
            long started = Stopwatch.GetTimestamp();
            var session = context.BeginDiagnostic(cursorScope, command.Cursor);
            var scan = ByteScan.Load(session.State);
            if (scan.Results == 0)
            {
                if (scan.Fingerprints == 0)
                {
                    if (!await CollectLengthsAsync(session, scan, started).ConfigureAwait(false)) return Result([], true);
                    SelectCandidates(session, scan);
                    if (scan.CandidateOffset == scan.Fingerprints) return Result([], false);
                }
                if (!await HashCandidatesAsync(session, scan, started).ConfigureAwait(false)) return Result([], true);
                GroupFingerprints(session, scan);
            }
            if (scan.Results == session.Length) return Result([], false);
            byte[] payload = session.Read(scan.Results).FirstOrDefault() ?? throw InvalidCursor();
            scan.Results = session.Position;
            var groups = JsonSerializer.Deserialize(payload, AutomationJson.Default.ListDuplicateSet) ?? throw InvalidCursor();
            return Result(groups, scan.Results < session.Length);

            CatalogResult Result(List<DuplicateSet> groups, bool more)
            {
                var report = Report("duplicates", groups.Count, groups.Select(g => Id(g.Members[0].MusicId)),
                    "versions get", more ? session.Continue(scan.Save()) : null) with { Duplicates = groups };
                if (scan.Skipped == 0) return report;
                report.Checks!.Add(new("files", "unknown", scan.Skipped, [], true, "tracks missing-files --verify-local"));
                return report with { Health = Health(report.Checks) };
            }
        }
    }
}
