using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;
using WinUIMusicPlayer.Services.AudioAnalysis;
using static WinUIMusicPlayer.Services.AudioAnalysis.AnalysisSourceSql;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class DiscoveryActions
{
    private sealed record Source(int MusicId, int SongId, int SourceId, string Path, string? Key,
        long CueLength, long CueTicks)
    {
        internal FeatureStatus? Status;
        internal UInt128 VectorHash;
    }

    private const string SourceColumns = "m.Id,m.SongId,m.SourceId,m.Path,CASE WHEN " + VisibleSources +
        " THEN " + SourceKeySql + " END,cs.Length,cs.LastWriteUtcTicks";

    private static Source ReadSource(BatchSql row) => new(row.Int(0), row.Int(1), row.Int(2), row.Text(3) ?? "",
        row.Text(4), row.Number(5), row.Number(6));

    private static bool HasTable(sqlite3 db, string table) =>
        BatchSql.Scalar(db, "SELECT 1 FROM main.sqlite_master WHERE type='table' AND name=?", table) != null;

    private readonly record struct Settings(bool Enabled, bool Legacy);
    private static Settings ReadSettings(sqlite3 db) => new(!HasTable(db, "AnalysisSettings") ||
        BatchSql.Scalar(db, "SELECT Enabled FROM main.AnalysisSettings WHERE Id=1") != "0",
        HasTable(db, "AnalysisRecord"));

    private static async Task<DiscoveryResult> StatusAsync(AutomationContext context, DiscoveryCommand command)
    {
        int limit = command.Limit ?? 50;
        string scope = JsonSerializer.Serialize(command with { Cursor = null }, AutomationJson.Default.DiscoveryCommand);
        int after = 0;
        if (command.Cursor != null && !int.TryParse(AutomationCursor.Decode(context.Grant, scope, command.Cursor),
            NumberStyles.None, CultureInfo.InvariantCulture, out after)) throw new InvalidDataException("invalid_cursor");
        var sources = new List<Source>(limit + 1);
        var settings = await context.ReadAsync(db =>
        {
            using var row = new BatchSql(db, "SELECT " + SourceColumns + " FROM Music m " + SourceJoins +
                (command.MusicId.HasValue ? "WHERE m.Id=?1" :
                    "WHERE m.Id>?2 AND COALESCE(m.IsCueContainer,0)=0 AND COALESCE(m.IsDetached,0)=0 " +
                    "AND (?3 IS NULL OR m.SourceId=?3) ORDER BY m.Id LIMIT ?4"),
                command.MusicId.HasValue ? [command.MusicId] : [null, after, command.SourceId, limit + 1]);
            while (row.Next(context.Token)) sources.Add(ReadSource(row));
            return ReadSettings(db);
        }).ConfigureAwait(false);
        if (command.MusicId.HasValue && sources.Count == 0) throw NotFound();
        string? cursor = null;
        if (sources.Count > limit)
        {
            sources.RemoveAt(limit);
            cursor = AutomationCursor.Encode(context.Grant, scope, sources[^1].MusicId.ToString(CultureInfo.InvariantCulture));
        }
        var reader = new FeatureReader(context, settings, sources);
        try
        {
            await reader.ScanAsync(null).ConfigureAwait(false);
        }
        catch (CacheUnavailable)
        {
            FeatureStatus? item = command.MusicId.HasValue ? new(sources[0].MusicId, sources[0].SongId, "cache_unavailable") : null;
            return new(command.Command, settings.Enabled, "cache_unavailable", item);
        }
        if (command.MusicId.HasValue) return new(command.Command, settings.Enabled, Track: sources[0].Status);
        int missing = 0, stale = 0, failed = 0;
        var items = new List<FeatureStatus>();
        foreach (var source in sources)
        {
            var status = source.Status!;
            switch (status.State)
            {
                case "missing": missing++; break;
                case "failed": failed++; break;
                case "stale": stale++; break;
                case "ready": continue;
            }
            if (command.State == null || command.State == status.State) items.Add(status);
        }
        return new(command.Command, settings.Enabled, Tracks: items, Cursor: cursor, CheckedCount: sources.Count,
            MissingCount: missing, StaleCount: stale, FailedCount: failed);
    }

    private sealed class CacheUnavailable : Exception;

    // 每次独立读取只打开已存在的缓存。旧表尚未迁入时用主库事务，绝不调用初始化或 ATTACH。
    private sealed class FeatureReader(AutomationContext context, Settings settings, List<Source> sources) : IAnalysisVectors
    {
        private const int PageSize = 512;
        private const int Bytes = 384 * sizeof(float);
        private const string Select = """
            SELECT MusicId,Version,SourceKey,Fingerprint,RetryAfterTicks,length(Data),
                   CASE WHEN typeof(Data)='blob' AND length(Data)=1536 THEN Data END
            FROM main.AnalysisRecord WHERE MusicId BETWEEN ? AND ? ORDER BY MusicId
            """;
        private readonly record struct Record(int Version, string? Key, string? Fingerprint, long RetryTicks, int Length);
        private readonly string path = Path.Combine(AutomationAudioCache.ResolveCacheRoot(context.Local, context.Grant.Policy),
            "Analysis", "Features.db");
        private string? identity;
        private int position;
        private bool replay;

        internal async Task ScanAsync(VisitAnalysisVector? visitor)
        {
            int after = 0;
            do
            {
                int next = await VisitVectorsAsync(after, visitor ?? Ignore, context.Token).ConfigureAwait(false);
                if (next == after) return;
                after = next;
            } while (true);

            static void Ignore(int id, ReadOnlySpan<float> vector) { }
        }

        public async Task<int> VisitVectorsAsync(int after, VisitAnalysisVector visitor, CancellationToken token)
        {
            context.VerifyCacheRoot();
            if (after == 0) position = 0;
            int count = Math.Min(sources.Count - position, PageSize);
            if (count == 0)
            {
                replay = true;
                return after;
            }
            byte[] page = ArrayPool<byte>.Shared.Rent(count * Bytes);
            try
            {
                var records = new Record?[count];
                if (settings.Legacy)
                {
                    await context.ReadAsync(db =>
                    {
                        Copy(db, count, records, page);
                        return true;
                    }).ConfigureAwait(false);
                }
                else ReadCache(count, records, page);
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var source = sources[position + i];
                    var vector = page.AsSpan(i * Bytes, Bytes);
                    FeatureStatus status = Check(source, records[i], vector);
                    UInt128 hash = status.State == "ready" ? XxHash128.HashToUInt128(vector) : 0;
                    if (replay && (source.Status != status || source.VectorHash != hash)) throw Changed();
                    source.Status = status;
                    source.VectorHash = hash;
                    if (status.State == "ready") visitor(source.MusicId, MemoryMarshal.Cast<byte, float>(vector));
                }
                position += count;
                return sources[position - 1].MusicId;
            }
            finally { ArrayPool<byte>.Shared.Return(page); }
        }

        private void ReadCache(int count, Record?[] records, byte[] page)
        {
            try
            {
                if (!LibraryLocation.IsLocalFile(path, context.Local) || LibraryLocation.HasJournal(path))
                    throw new CacheUnavailable();
                using var hold = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                string key = AutomationIdentity.Key(hold, path);
                identity ??= key;
                if (identity != key) throw Changed();
                int code = raw.sqlite3_open_v2(path, out var db, raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_PRIVATECACHE, null);
                using (db)
                {
                    BatchSql.Check(code);
                    LibraryCompact.WithProgressHandler(db, context.Token, () =>
                    {
                        if (BatchSql.Scalar(db, "PRAGMA user_version") != "0" || !HasTable(db, "AnalysisRecord"))
                            throw new CacheUnavailable();
                        Copy(db, count, records, page);
                    });
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException ||
                ex is InvalidDataException { Message: not "context_changed" })
            {
                throw new CacheUnavailable();
            }
        }

        private void Copy(sqlite3 db, int count, Record?[] records, byte[] page)
        {
            int index = 0;
            using var rows = new BatchSql(db, Select, sources[position].MusicId, sources[position + count - 1].MusicId);
            while (rows.Next(context.Token))
            {
                int id = rows.Int(0);
                while (index < count && sources[position + index].MusicId < id) index++;
                if (index >= count || sources[position + index].MusicId != id) continue;
                var data = rows.Blob(6);
                if (data.Length == Bytes) data.CopyTo(page.AsSpan(index * Bytes, Bytes));
                records[index] = new(rows.Int(1), rows.Text(2), rows.Text(3), rows.Number(4),
                    data.Length == Bytes ? Bytes : rows.NullableInt(5) == 0 ? 0 : -1);
            }
        }

        private FeatureStatus Check(Source source, Record? record, ReadOnlySpan<byte> bytes)
        {
            if (source.Key == null) return new(source.MusicId, source.SongId, "unsupported");
            if (record is not { } saved) return new(source.MusicId, source.SongId, "missing");
            bool match = source.Key == saved.Key && FingerprintMatches(source, saved.Fingerprint);
            string state = "stale";
            DateTime? until = null;
            if (match && saved.Version == 2)
            {
                if (saved.Length == Bytes && saved.RetryTicks == 0)
                {
                    state = "ready";
                    foreach (float value in MemoryMarshal.Cast<byte, float>(bytes))
                        if (!float.IsFinite(value)) { state = "stale"; break; }
                }
                else if (saved.Length == 0 && saved.RetryTicks > 0 && saved.RetryTicks <= DateTime.MaxValue.Ticks)
                {
                    state = "failed";
                    until = new(saved.RetryTicks, DateTimeKind.Utc);
                }
            }
            return new(source.MusicId, source.SongId, state, saved.Version, match, until);
        }

        private bool FingerprintMatches(Source source, string? fingerprint)
        {
            if (source.SourceId != 0) return source.Key == fingerprint;
            try
            {
                if (!LibraryLocation.IsLocalFile(source.Path, context.Local)) return false;
                var file = new FileInfo(source.Path);
                long length = file.Length, ticks = file.LastWriteTimeUtc.Ticks;
                if (source.CueLength != 0 && (source.CueLength != length || source.CueTicks != ticks)) return false;
                return string.Concat(source.Key, "\u001f", length, "\u001f", ticks) == fingerprint;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
