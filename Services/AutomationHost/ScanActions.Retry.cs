using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using BassPlayerIpc.Shared;
using SQLite;
using WinUIMusicPlayer.Services.AudioAnalysis;
using WinUIMusicPlayer.Services.WebDav;
using static WinUIMusicPlayer.Services.AudioAnalysis.AnalysisSourceSql;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record RetryTarget(int MusicId, string Baseline);
internal sealed record RetryPage(string CacheKey, List<RetryTarget> Targets);
internal sealed record RetryProgress(int Position = 0, int Completed = 0, List<int>? Failed = null, List<int>? Skipped = null);

internal static partial class ScanActions
{
    private const string RetryKind = "analysis-retry";
    private const string Legacy = "main";

    private static bool Enabled(SQLiteConnection db) => db.ExecuteScalar<int>(
        "SELECT COALESCE((SELECT Enabled FROM main.AnalysisSettings WHERE Id=1),1)") != 0;

    private static bool HasLegacy(SQLiteConnection db) => db.ExecuteScalar<int>(
        "SELECT EXISTS(SELECT 1 FROM main.sqlite_master WHERE type='table' AND name='AnalysisRecord')") != 0;

    private static string FeaturePath(AutomationContext context) =>
        Path.Combine(AutomationAudioCache.ResolveCacheRoot(context.Local, context.Grant.Policy), "Analysis", "Features.db");

    private static string Baseline(AnalysisRecord row) =>
        Wire.Digest($"{row.MusicId}|{row.RetryAfterTicks}|{Wire.Digest(row.SourceKey)}|{Wire.Digest(row.Fingerprint)}");

    // 独立重试只使用现有表。禁止初始化、迁移旧缓存或下载缺失的远端输入。
    private static T WithRecords<T>(AutomationContext context, string key, bool write, Func<SQLiteConnection, T> action)
    {
        context.VerifyCacheRoot();
        var db = context.Connection;
        if (HasLegacy(db) != (key == Legacy)) throw new InvalidDataException("context_changed");
        if (key == Legacy) return action(db);
        string path = FeaturePath(context);
        if (!LibraryLocation.IsLocalFile(path, context.Local) || LibraryLocation.HasJournal(path))
            throw new InvalidDataException("cache_unavailable");
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (AutomationIdentity.Key(file, path) != key) throw new InvalidDataException("context_changed");
        using var cache = new SQLiteConnection(path, write ? SQLiteOpenFlags.ReadWrite : SQLiteOpenFlags.ReadOnly);
        if (cache.ExecuteScalar<int>("PRAGMA user_version") != 0 || !HasLegacy(cache))
            throw new InvalidDataException("cache_unavailable");
        return action(cache);
    }

    private static Dictionary<int, AnalysisSource> Sources(SQLiteConnection db, List<AnalysisRecord> rows)
    {
        if (rows.Count == 0) return [];
        string ids = string.Join(',', rows.Select(row => row.MusicId));
        var sources = db.Query<AnalysisSource>("""
            SELECT m.Id,m.SourceId,m.Path,m.CueTrackNo,m.StartSample,m.EndSample,m.SampleRate,
                r.Href,r.Length,r.ETag,r.Modified,cs.Length AS CueSourceLength,cs.LastWriteUtcTicks AS CueSourceModifiedTicks,
            """ + SourceKeySql + " AS SourceKey FROM Music m " + SourceJoins +
            " WHERE " + VisibleSources + $" AND m.Id IN ({ids})").ToDictionary(row => row.Id);
        Dictionary<int, AnalysisSource> valid = [];
        foreach (var row in rows)
        {
            if (!sources.TryGetValue(row.MusicId, out var source) || source.SourceKey != row.SourceKey) continue;
            source.StatusFingerprint = row.Fingerprint;
            source.StatusRetryTicks = row.RetryAfterTicks;
            valid.Add(row.MusicId, source);
        }
        return valid;
    }

    private static async Task<Reply> RetryAsync(AutomationContext context)
    {
        const string action = "analysis retry";
        Task<Reply> ImmediateAsync(string state) => context.WriteAsync(db =>
        {
            string request = context.Query.RequestId!;
            string digest = Wire.Digest(action);
            if (CollectionReceipts.Find(db, context.Grant, request, digest) is { } saved) return saved.Result;
            return CollectionReceipts.Save(db, context.Grant, request, action, digest,
                new Reply("ok", Discovery: new(action, State: state)), null);
        });

        var state = await context.ReadAsync(db =>
        {
            if (!Enabled(context.Connection)) return "disabled";
            if (BatchSql.Scalar(db, """
                SELECT 1 FROM AutomationJob WHERE InstanceId=? AND Kind=? AND LeaseUntil>unixepoch()
                AND State IN ('queued','running','canceling') LIMIT 1
                """, context.Grant.InstanceId, RetryKind) != null) return "already_queued";
            return HasLegacy(context.Connection) ? Legacy : "cache";
        }).ConfigureAwait(false);
        if (state is "disabled" or "already_queued") return await ImmediateAsync(state).ConfigureAwait(false);
        string key = Legacy;
        if (state != Legacy)
        {
            string path = FeaturePath(context);
            if (!LibraryLocation.IsLocalFile(path, context.Local))
                return await ImmediateAsync("no_failures").ConfigureAwait(false);
            key = AutomationIdentity.Key(path);
        }

        var cutoff = DateTime.UtcNow;
        long through = cutoff.Add(AudioAnalysisService.FailureBackoff).Ticks;
        List<JobPlan> plans = [];
        int after = 0;
        while (true)
        {
            var page = await context.ReadAsync(_ =>
            {
                var rows = WithRecords(context, key, false, db => db.Query<AnalysisRecord>(
                    "SELECT MusicId,SourceKey,Fingerprint,RetryAfterTicks FROM main.AnalysisRecord WHERE " +
                    AnalysisRepository.FailedRecord + " AND MusicId>? AND RetryAfterTicks<=? ORDER BY MusicId LIMIT 128", after, through));
                if (rows.Count == 0) return null;
                after = rows[^1].MusicId;
                var sources = Sources(context.Connection, rows);
                var targets = new List<RetryTarget>(sources.Count);
                foreach (var row in rows)
                    if (sources.ContainsKey(row.MusicId)) targets.Add(new(row.MusicId, Baseline(row)));
                return new RetryPage(key, targets);
            }).ConfigureAwait(false);
            if (page == null) break;
            if (page.Targets.Count == 0) continue;
            string payload = JsonSerializer.Serialize(page, ScanJson.Default.RetryPage);
            plans.Add(new(Wire.Digest(payload), payload));
        }

        if (plans.Count == 0) return await ImmediateAsync("no_failures").ConfigureAwait(false);
        try
        {
            return await JobActions.AcceptAsync(context, RetryKind, RetryKind, plans, (_, _) =>
            {
                if (!Enabled(context.Connection)) throw new InvalidDataException("state_conflict");
            }, reply => reply with { Discovery = new(action, State: "accepted", FailureCutoff: cutoff) }).ConfigureAwait(false);
        }
        catch (InvalidDataException ex) when (ex.Message == "owner_busy")
        {
            if (!await context.ReadAsync(db => BatchSql.Scalar(db, """
                SELECT 1 FROM AutomationJob WHERE InstanceId=? AND Kind=? AND LeaseUntil>unixepoch()
                AND State IN ('queued','running','canceling') LIMIT 1
                """, context.Grant.InstanceId, RetryKind) != null).ConfigureAwait(false)) throw;
            return await ImmediateAsync("already_queued").ConfigureAwait(false);
        }
    }

    private static async Task<JobOutcome> RetryStepAsync(AutomationContext context, JobLease work)
    {
        if (work.Plan.Fingerprint != Wire.Digest(work.Plan.Payload)) throw new InvalidDataException("state_conflict");
        var page = JsonSerializer.Deserialize(work.Plan.Payload, ScanJson.Default.RetryPage)!;
        var current = work.Proof == null ? new RetryProgress() :
            JsonSerializer.Deserialize(work.Proof, ScanJson.Default.RetryProgress)!;
        string Save() => JsonSerializer.Serialize(current, ScanJson.Default.RetryProgress);
        JobOutcome Finish() => new("recorded", JsonSerializer.SerializeToElement(current, ScanJson.Default.RetryProgress),
            current.Failed?.Count > 0 ? "analysis_failed" : null, Skipped: current.Skipped?.Count == page.Targets.Count);
        if (work.Stage is "verified" or "recorded") return Finish();
        var sources = await context.ReadAsync(_ =>
        {
            if (!Enabled(context.Connection)) return null;
            string ids = string.Join(',', page.Targets.Select(item => item.MusicId));
            var rows = WithRecords(context, page.CacheKey, false, db => db.Query<AnalysisRecord>(
                "SELECT MusicId,SourceKey,Fingerprint,RetryAfterTicks FROM main.AnalysisRecord WHERE " +
                AnalysisRepository.FailedRecord + $" AND MusicId IN ({ids})"));
            var expected = page.Targets.ToDictionary(row => row.MusicId);
            rows.RemoveAll(row => Baseline(row) != expected[row.MusicId].Baseline);
            return Sources(context.Connection, rows);
        }).ConfigureAwait(false);
        if (sources == null) return new(work.Stage, Error: "disabled", Pause: true);
        if (work.Stage == "planned") await work.UpdateAsync("prepared", Save()).ConfigureAwait(false);

        await using var worker = new AnalysisWorkerClient();
        while (current.Position < page.Targets.Count)
        {
            context.Token.ThrowIfCancellationRequested();
            int id = page.Targets[current.Position].MusicId;
            if (!sources.TryGetValue(id, out var source))
            {
                await AdvanceAsync("skipped").ConfigureAwait(false);
                continue;
            }
            string path = source.Path;
            if (source.SourceId != 0)
            {
                var root = AutomationAudioCache.ResolveCacheRoot(context.Local, context.Grant.Policy);
                var key = WebDavCachePaths.AudioKey(source.Path, source.ETag,
                    DateTimeOffset.TryParse(source.Modified, out var date) ? date : null, source.Length);
                path = Path.Combine(WebDavCachePaths.Audio(root), key + ".audio");
            }

            using var input = OpenSource(context, source, path);
            if (input == null)
            {
                await AdvanceAsync("skipped").ConfigureAwait(false);
                continue;
            }
            string fingerprint = AudioAnalysisService.Fingerprint(source, new FileInfo(path));
            if (fingerprint != source.StatusFingerprint && (source.SourceId != 0 || source.CueTrackNo > 0))
            {
                await AdvanceAsync("skipped").ConfigureAwait(false);
                continue;
            }
            var record = new AnalysisRecord { MusicId = id, SourceKey = source.SourceKey, Fingerprint = fingerprint };
            try
            {
                var features = await worker.AnalyzeAsync(new AudioInput(path, source.SampleRange), context.Token).ConfigureAwait(false);
                record.Data = MemoryMarshal.AsBytes(features.AsSpan()).ToArray();
            }
            catch (Exception ex) when (ex is AnalysisWorkerException { IsTrackFailure: true } or ArgumentException)
            {
                context.Token.ThrowIfCancellationRequested();
                record.RetryAfterTicks = DateTime.UtcNow.Add(AudioAnalysisService.FailureBackoff).Ticks;
            }

            var previous = current;
            try
            {
                await AdvanceAsync(record.Data.Length == 0 ? "failed" : "completed", _ =>
                {
                    var db = context.Connection;
                    if (!Enabled(db)) throw new InvalidDataException("disabled");
                    if (db.ExecuteScalar<int>("SELECT EXISTS(SELECT 1 FROM Music m " + SourceJoins +
                        " WHERE m.Id=? AND " + VisibleSources + " AND (" + SourceKeySql + ")=?)", id, source.SourceKey) == 0 ||
                        !source.MatchesFile(new FileInfo(path)) || AudioAnalysisService.Fingerprint(source, new FileInfo(path)) != fingerprint)
                        throw new InvalidDataException("version_changed");
                    // 失败行本身就是比较并交换的基线。独立缓存先提交后中断时，重领只会跳过已改变的记录。
                    var changed = WithRecords(context, page.CacheKey, true, cache => cache.Execute(
                        "UPDATE main.AnalysisRecord SET Fingerprint=?,Data=?,RetryAfterTicks=? WHERE " +
                        AnalysisRepository.FailedRecord + " AND MusicId=? AND SourceKey=? AND Fingerprint=? AND RetryAfterTicks=?",
                        fingerprint, record.Data, record.RetryAfterTicks, id, source.SourceKey,
                        source.StatusFingerprint, source.StatusRetryTicks));
                    if (changed != 1) throw new InvalidDataException("version_changed");
                }).ConfigureAwait(false);
            }
            catch (InvalidDataException ex) when (ex.Message == "version_changed")
            {
                current = previous;
                await AdvanceAsync("skipped").ConfigureAwait(false);
            }
        }
        await work.UpdateAsync("verified", Save()).ConfigureAwait(false);
        await work.UpdateAsync("recorded", Save()).ConfigureAwait(false);
        return Finish();

        Task AdvanceAsync(string result, Action<SQLitePCL.sqlite3>? commit = null)
        {
            int id = page.Targets[current.Position].MusicId;
            current = current with { Position = current.Position + 1 };
            current = result switch
            {
                "skipped" => current with { Skipped = [.. current.Skipped ?? [], id] },
                "failed" => current with { Failed = [.. current.Failed ?? [], id] },
                _ => current with { Completed = current.Completed + 1 }
            };
            return work.UpdateAsync("publishing", Save(), commit);
        }
    }

    private static FileStream? OpenSource(AutomationContext context, AnalysisSource source, string path)
    {
        FileStream? stream = null;
        try
        {
            if (!LibraryLocation.IsLocalFile(path, context.Local)) return null;
            stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            _ = AutomationIdentity.Key(stream.SafeFileHandle, path);
            if (source.MatchesFile(new FileInfo(path)) && (source.SourceId == 0 || stream.Length == source.Length))
                return stream;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { }
        stream?.Dispose();
        return null;
    }
}
