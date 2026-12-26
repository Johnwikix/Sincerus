using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    private sealed record VersionAtScan(int Id, string Path, long Revision, long Modified, bool Refresh);
    private sealed record ScannedFile(Music? Track, LyricsDocument? Lyrics, string? Stamp, VersionAtScan? Prior);

    // 同一根的所有路径都枚举成功后再考虑退役 CUE 和缺失标记。只保留路径与版本，不复制整库 Music。
    internal async Task<ScanSummary> RunScanRootAsync(ScanRoot root, AutomationContext context,
        Func<Action<SQLiteConnection>, Task> write)
    {
        var token = context.Token;
        var prior = new Dictionary<string, VersionAtScan>(StringComparer.OrdinalIgnoreCase);
        var cueRows = new List<VersionAtScan>();
        var cueDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await context.ReadAsync(db =>
        {
            var (sql, args, _) = new LocalFolderQuery(root.Path, recursive: true).Select(
                "Id,Path,MetadataRevision,UpdateTime,IsMissing,IsDetached,IsCueContainer,CueTrackNo,CuePath,CueMappingActive");
            using var rows = new BatchSql(db, sql, args);
            while (rows.Next(token))
            {
                string path = rows.Text(1) ?? "";
                if (!LibraryPath.IsWithin(path, root.Path)) continue;
                bool refresh = rows.Int(4) != 0 || rows.Int(5) != 0 || rows.Int(6) != 0;
                var row = new VersionAtScan(rows.Int(0), path, rows.Number(2), rows.Number(3), refresh);
                if (rows.Int(7) > 0)
                {
                    if (rows.Int(9) == 0) continue;
                    if (!refresh) cueRows.Add(row);
                    if (Path.GetDirectoryName(rows.Text(8)) is { } directory && LibraryPath.IsWithin(directory, root.Path))
                        cueDirectories.Add(directory);
                }
                else if (!prior.TryGetValue(path, out var other) || other.Refresh && !refresh) prior[path] = row;
            }
            return true;
        }).ConfigureAwait(false);

        int checkedFiles = 0, added = 0, updated = 0, cues = 0, missing = 0, skipped = 0, failed = 0;
        var sheets = new List<ScanDirectory>();
        var covers = new List<(string Path, string Revision)>();
        var paths = new List<(string Path, VersionAtScan? Prior)>();
        foreach (var directory in AddFolderService.EnumerateScanDirectories(root.Path, recursive: true))
        {
            token.ThrowIfCancellationRequested();
            if (!Allowed(directory.Path)) throw new UnauthorizedAccessException();
            if (directory.Cues.Count > 0 || cueDirectories.Contains(directory.Path))
            {
                sheets.Add(directory with { Audio = [], Covers = [] });
                checkedFiles += directory.Cues.Count;
            }
            if (directory.Audio.Count == 0 && directory.Cues.Count == 0) continue;
            covers.Add((directory.Path, LocalCoverSource.GetRevision(directory.Path, true, token, directory.Covers)));
            foreach (var path in directory.Audio)
            {
                token.ThrowIfCancellationRequested();
                checkedFiles++;
                prior.Remove(path, out var old);
                if (old is { Refresh: false } && old.Path == path && old.Modified == File.GetLastWriteTime(path).Ticks)
                {
                    skipped++;
                    continue;
                }
                paths.Add((path, old));
            }
        }
        token.ThrowIfCancellationRequested();

        // 不写回用户尚未提交的标签。复用播放器的映射裁决、手工覆盖及整轨恢复逻辑。
        var session = new CueTransactions(read => context.ReadAsync(_ => { read(context.Connection); return true; }), write, Allowed);
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in sheets)
        {
            if (!Allowed(directory.Path)) throw new UnauthorizedAccessException();
            var result = await ReconcileCueDirectoryAsync(directory, token, session: session).ConfigureAwait(false);
            covered.UnionWith(result.CoveredPaths);
            cues += result.Changes;
        }
        await ScanPipeline.RunAsync(paths.Where(item => !covered.Contains(item.Path)), ReadAsync, ConsumeAsync,
            TimeSpan.Zero, token).ConfigureAwait(false);

        // 同一批次内再核验一次版本与文件身份，跳过扫描期间已由用户更新的行。
        foreach (var group in covers.Chunk(ScanPipeline.BatchSize))
        {
            await write(db =>
            {
                foreach (var (folder, revision) in group)
                {
                    token.ThrowIfCancellationRequested();
                    db.Execute(UpdateLocalCoverStampSql, revision, folder, revision);
                }
            }).ConfigureAwait(false);
        }
        if (failed == 0)
        {
            var absent = new List<VersionAtScan>();
            foreach (var item in prior.Values.Concat(cueRows))
            {
                token.ThrowIfCancellationRequested();
                if (!item.Refresh && Allowed(item.Path) && LibraryPath.IsConfirmedMissing(item.Path, root.Path))
                    absent.Add(item);
            }
            foreach (var group in absent.Chunk(ScanPipeline.BatchSize))
            {
                await write(db =>
                {
                    foreach (var item in group)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Allowed(item.Path) || !LibraryPath.IsConfirmedMissing(item.Path, root.Path)) continue;
                        missing += db.Execute("""
                            UPDATE Music SET IsMissing=1 WHERE Id=? AND SourceId=0 AND Path=? COLLATE BINARY
                            AND MetadataRevision=? AND IsMissing=0 AND IsDetached=0
                            """, item.Id, item.Path, item.Revision);
                    }
                }).ConfigureAwait(false);
            }
        }
        return new(root.FolderId, checkedFiles, added, updated, cues, missing, skipped, failed);

        bool Allowed(string path) => AutomationPlaylistEdits.IsSafeAutomationLocalPath(path) &&
            LibraryPath.IsWithin(Path.GetFullPath(path), root.Path);

        async ValueTask<ScannedFile> ReadAsync((string Path, VersionAtScan? Prior) item, CancellationToken ct)
        {
            try
            {
                if (!Allowed(item.Path)) return new(null, null, null, item.Prior);
                using var hold = File.Open(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                string stamp = AutomationIdentity.Stamp(hold, item.Path);
                var (music, text) = await AddFolderService.ReadMusicAsync(item.Path, ct).ConfigureAwait(false);
                if (music == null || music.Path != item.Path) return new(null, null, null, item.Prior);
                return new(music, ParseScanLyrics(new LyricsParser(), music, text), stamp, item.Prior);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return new(null, null, null, item.Prior);
            }
        }

        async Task ConsumeAsync(IReadOnlyList<ScannedFile> files)
        {
#if LIBRARY_MSIX_TEST
            string waiting = Path.Combine(context.Local, "scan.wait");
            if (File.Exists(waiting))
            {
                File.WriteAllText(Path.Combine(context.Local, "scan.prepared"), "ready");
                for (int i = 0; i < 400 && File.Exists(waiting); i++)
                    await Task.Delay(50, token).ConfigureAwait(false);
            }
#endif
            using var gate = await EnterAutomationMetadataAsync(token).ConfigureAwait(false);
            await write(db =>
            {
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    if (file.Track is not { } music || !Allowed(music.Path)) { failed++; continue; }
                    using var held = Reopen(music.Path, file.Stamp!);
                    if (held == null) { failed++; continue; }
                    if (file.Prior is { } old)
                    {
                        if (db.ExecuteScalar<int>("""
                            SELECT EXISTS(SELECT 1 FROM Music WHERE Id=? AND SourceId=0 AND Path=? COLLATE BINARY
                            AND MetadataRevision=? AND COALESCE(CueTrackNo,0)=0)
                            """, old.Id, old.Path, old.Revision) == 0)
                        {
                            skipped++;
                            continue;
                        }
                        music.Id = old.Id;
                    }
                    var change = CommitScanMusic(db, music, file.Lyrics);
                    if (change.Added != null) added++;
                    else if (change.Updated != 0) updated++;
                    else skipped++;
                }
            }).ConfigureAwait(false);
        }

        static FileStream? Reopen(string path, string stamp)
        {
            FileStream? stream = null;
            try
            {
                stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (AutomationIdentity.Stamp(stream, path) == stamp) return stream;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
            stream?.Dispose();
            return null;
        }
    }

    internal async Task PublishScanAsync(CancellationToken token)
    {
        try { await Versions.ApplyAutomaticLinksAsync(Lyrics, token).ConfigureAwait(false); }
        finally
        {
            try { NotifyRemoteSyncDataChanged(); }
            finally
            {
                if (CanConfirmAutomationPublication)
                    await PublishLibraryChangesAsync(CancellationToken.None, refreshAllViews: true).ConfigureAwait(false);
            }
        }
    }
}
