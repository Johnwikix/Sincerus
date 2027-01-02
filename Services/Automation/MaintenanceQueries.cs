using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using SQLitePCL;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.Automation;

internal interface IMaintenanceRuntime
{
    RemoteSourceBriefInfo WithProgress(RemoteSourceBriefInfo source);
    (bool Enabled, long? Limit) Policy { get; }
    string CacheRoot { get; }
    long CacheRevision { get; }
    void ClearRemote(string root);
    void Refresh();
    Recommendations.CommunitySignals Community => Recommendations.CommunitySignals.Empty;
    (string State, Action<bool>? Finish) ReserveAnalysisRetry(DateTime cutoff) => ("not_ready", null);
}

internal static class MaintenanceQueries
{
    internal static async Task<Reply> ExecuteAsync(AutomationContext context, IMaintenanceRuntime? runtime)
    {
        var command = context.Query.Maintenance!;
        var token = context.Token;
        if (command.Action == "sources")
        {
            var sources = await context.ReadAsync(db => Sources(db, token)).ConfigureAwait(false);
            if (runtime != null)
                for (int i = 0; i < sources.RemoteSources!.Count; i++)
                    sources.RemoteSources[i] = runtime.WithProgress(sources.RemoteSources[i]);
            return new("ok", Maintenance: sources with { Snapshot = command.Details ? !context.Online : null });
        }
        string scope = command.Scope ?? "all";
        bool remote = scope != "cli-audio";
        if (command.Action == "cache-trim" && remote && runtime == null)
            throw new InvalidDataException(context.Online ? "not_ready" : "online_required");
        string root = AutomationAudioCache.ResolveCacheRoot(context.Local, context.Grant.Policy);
        LibraryLocation.IsLocalFile(root, context.Local);
        var before = Measure(root, runtime, token);
        if (command.Action == "cache-stats")
        {
            if (!command.Details) before = before with { RemoteAudioIncludedInWebDav = null, Uncounted = null, LivePolicyKnown = null };
            return new("ok", Maintenance: new("cache-stats", CacheStats: before, Snapshot: command.Details ? !context.Online : null));
        }

        bool cli = scope != "audio";
        string directory = AutomationAudioCache.GetDirectory(root);
        if (cli) LibraryLocation.IsLocalFile(directory, context.Local);
        if (remote) LibraryLocation.IsLocalFile(WebDavCachePaths.Audio(root), context.Local);
        int candidates = 0, skipped = 0, deleted = 0;
        long estimated = 0;
        if (remote)
        {
            using var owner = context.HoldFiles();
            runtime!.ClearRemote(root);
        }
        if (cli && Directory.Exists(directory))
        {
            // 每次只持有一小组文件的所有权，遍历和删除都不占用 SQLite 连接。
            List<FileInfo> group = new(32);
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                token.ThrowIfCancellationRequested();
                if (!AutomationAudioCache.IsOwnedMp3Name(file.Name) &&
                    !(AutomationAudioCache.IsOwnedPartName(file.Name) && DateTime.UtcNow - file.LastWriteTimeUtc > AutomationAudioCache.StalePartAge))
                    continue;
                group.Add(file);
                if (group.Count == 32) await ProcessAsync(group).ConfigureAwait(false);
            }
            if (group.Count != 0) await ProcessAsync(group).ConfigureAwait(false);
        }

        async Task ProcessAsync(List<FileInfo> group)
        {
            await context.ReadAsync(_ => true).ConfigureAwait(false);
            using var owner = context.HoldFiles();
            foreach (var file in group)
            {
                context.VerifyCacheRoot();
                AutomationCommands.Authorize(AutomationCommands.Describe(context.Query), context.Grant);
                try
                {
                    // DELETE 权限和独占句柄同时检查占用。对同一个已验证的单链接句柄标记删除，避免按路径重开。
                    LibraryLocation.IsLocalFile(file.FullName, context.Local);
                    using var handle = CreateFileW(file.FullName, 0x80010000, 0, 0, 3, 0x00200000, 0);
                    if (handle.IsInvalid) { skipped++; continue; }
                    _ = AutomationIdentity.Key(handle, file.FullName);
                    LibraryLocation.IsLocalFile(file.FullName, context.Local);
                    long bytes = RandomAccess.GetLength(handle);
                    if (bytes != file.Length || File.GetLastWriteTimeUtc(handle) != file.LastWriteTimeUtc)
                    {
                        skipped++;
                        continue;
                    }
                    candidates++;
                    estimated += bytes;
                    if (command.DryRun) continue;
                    context.VerifyCacheRoot();
                    int disposition = 1;
                    if (SetFileInformationByHandle(handle, 4, ref disposition, sizeof(int))) deleted++;
                    else skipped++;
                }
                catch (InvalidDataException ex) when (ex.Message == "unsupported_location") { skipped++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
            }
            group.Clear();
        }
        if (!command.DryRun) runtime?.Refresh();
        long after = command.DryRun ? before.TotalBytes : Measure(root, runtime, token).TotalBytes;
        var trim = new CacheTrimInfo(scope, before.TotalBytes, after, Math.Max(0, before.TotalBytes - after),
            remote, cli && !command.DryRun);
        if (command.Details) trim = trim with { DryRun = command.DryRun, Candidates = candidates, EstimatedBytes = estimated,
            Skipped = skipped, Deleted = deleted };
        return new("ok", Maintenance: new("cache-trim", CacheTrim: trim));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, int share, IntPtr security,
        int mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref int data, int length);

    private static CacheStatsInfo Measure(string root, IMaintenanceRuntime? runtime, CancellationToken token)
    {
        long audio = 0;
        List<string> excluded = [];
        string audioRoot = WebDavCachePaths.Audio(root);
        long Sum(string category, string directory, bool legacy = false)
        {
            long sum = 0;
            bool incomplete = false;
            try
            {
                if (!LibraryLocation.Exists(directory)) return 0;
                Stack<DirectoryInfo> pending = new();
                pending.Push(new(directory));
                while (pending.TryPop(out var folder))
                {
                    if (Unsafe(folder)) { incomplete = true; continue; }
                    foreach (var file in folder.EnumerateFileSystemInfos(legacy ? "*.bin" : "*"))
                    {
                        token.ThrowIfCancellationRequested();
                        if (Unsafe(file)) { incomplete = true; continue; }
                        if (file is DirectoryInfo child)
                        {
                            if (!legacy) pending.Push(child);
                            continue;
                        }
                        long bytes = ((FileInfo)file).Length;
                        sum += bytes;
                        if (category == "webdav" && string.Equals(folder.FullName, audioRoot, StringComparison.OrdinalIgnoreCase) &&
                            (file.Name.EndsWith(".audio", StringComparison.OrdinalIgnoreCase) ||
                            file.Name.Contains(".audio.", StringComparison.OrdinalIgnoreCase) && file.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)))
                            audio += bytes;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { incomplete = true; }
            if (incomplete) excluded.Add(category);
            return sum;
        }
        long legacy = Sum("legacy", root, true);
        long cache = Sum("cache", Path.Combine(root, "Cache"));
        long web = Sum("webdav", WebDavCachePaths.Root(root));
        long analysis = Sum("analysis", Path.Combine(root, "Analysis"));
        long cli = Sum("cli-audio", AutomationAudioCache.GetDirectory(root));
        var policy = runtime?.Policy;
        return new(legacy + cache + web + analysis + cli, legacy, cache, web, audio, analysis, cli,
            policy?.Enabled ?? false, policy?.Limit, true, excluded, runtime != null);

        static bool Unsafe(FileSystemInfo file) => (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0;
    }

    private static MaintenanceResult Sources(sqlite3 db, CancellationToken token)
    {
        List<LocalFolderSummaryInfo> folders = [];
        List<string> roots = [];
        int external = -1;
        using (var row = new BatchSql(db, "SELECT Id,Name,Type,Path FROM Folder ORDER BY Id"))
        {
            while (row.Next(token))
            {
                string type = row.Text(2) ?? "";
                bool imported = type == "external";
                if (imported) external = folders.Count;
                folders.Add(new(row.Int(0), Safe(row.Text(1)), Safe(type), imported, 0));
                roots.Add(row.Text(3) ?? "");
            }
        }
        int[] counts = new int[roots.Count];
        using (var row = new BatchSql(db, """
            SELECT FolderPath,COUNT(*) FROM Music
            WHERE SourceId=0 AND IsDetached=0 AND IsMissing=0 AND COALESCE(IsCueContainer,0)=0
            GROUP BY FolderPath COLLATE NOCASE
            """))
        {
            while (row.Next(token))
            {
                bool matched = false;
                string path = row.Text(0) ?? "";
                for (int i = 0; i < roots.Count; i++)
                {
                    if (i == external || roots[i].Length == 0 || !LibraryPath.IsWithin(path, roots[i])) continue;
                    counts[i] += row.Int(1);
                    matched = true;
                }
                if (!matched && external >= 0) counts[external] += row.Int(1);
            }
        }
        for (int i = 0; i < folders.Count; i++) folders[i] = folders[i] with { SongCount = counts[i] };
        List<RemoteSourceBriefInfo> remotes = [];
        using var sources = new BatchSql(db, "SELECT Id,Name,Kind,Enabled,ScanOnStartup,LastScanUtc FROM WebDavSource ORDER BY Id");
        while (sources.Next(token))
        {
            long ticks = sources.Number(5);
            string? time = ticks > 0 && ticks <= DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture) : null;
            string kind = sources.Int(2) switch { 0 => "WebDav", 1 => "Jellyfin", 2 => "Navidrome", 3 => "FeiNiu", _ => "Unknown" };
            remotes.Add(new(sources.Int(0), Safe(sources.Text(1)), kind, sources.Int(3) != 0, sources.Int(4) != 0, time));
        }
        return new("sources", LocalFolders: folders, RemoteSources: remotes);

        static string Safe(string? text) => text == null || text.AsSpan().IndexOfAny("\\\\/@?") >= 0 ? "" : text;
    }
}
