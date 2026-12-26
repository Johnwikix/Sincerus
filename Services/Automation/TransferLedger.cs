using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;
using WinUIMusicPlayer.Helper;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class TransferActions
{
    private static Dictionary<string, (string Source, string Hash)> Ledger(sqlite3 db, TransferStorage device,
        CancellationToken token)
    {
        var known = new Dictionary<string, (string Source, string Hash)>(StringComparer.OrdinalIgnoreCase);
        using var rows = new BatchSql(db, "SELECT RelativePath,SourceDigest,OutputDigest FROM AutomationTransferLedger WHERE Device=?",
            device.Info.DeviceId);
        while (rows.Next(token)) known[rows.Text(0)!] = (rows.Text(1)!, rows.Text(2)!);
        return known;
    }

    private static void Record(sqlite3 db, TransferStorage device, Source source, string digest, TransferFile file)
    {
        string destination = device.Resolve(file.Relative);
        string id = device.LibraryKey;
        var track = source.Track;
        Execute(db, """
            INSERT INTO AutomationTransferLedger(Device,RelativePath,SourceDigest,OutputDigest) VALUES(?,?,?,?)
            ON CONFLICT(Device,RelativePath) DO UPDATE SET SourceDigest=excluded.SourceDigest,OutputDigest=excluded.OutputDigest
            """, device.Info.DeviceId, file.Relative.ToUpperInvariant(), digest, file.Hash);
        Execute(db, "DELETE FROM UsbDeviceMusic WHERE UniqueDeviceId=? AND Path=? COLLATE NOCASE", id, destination);
        RequireOne(db, """
            INSERT INTO UsbDeviceMusic(Path,Title,Author,Album,Extension,UniqueDeviceId,ScanFileSize,ScanModifiedTicks,
                ScanMetadataRead,ExportSourceIdentity) VALUES(?,?,?,?,?,?,?,?,1,?)
            """, destination, track.Title, track.Artist, track.Album, Path.GetExtension(file.Relative)[1..].ToUpperInvariant(),
            id, file.Size, file.Modified, FormattableString.Invariant($"music:{track.MusicId}"));
    }

    private static async Task<JobOutcome> ScanAsync(AutomationContext context, JobLease lease, TransferStorage device)
    {
        if (lease.Stage == "recorded" && lease.Proof != null)
            return new("recorded", JsonElement.Parse(lease.Proof));
        var token = context.Token;
        await lease.UpdateAsync("prepared").ConfigureAwait(false);
        var previous = await context.ReadAsync(db =>
        {
            var map = new Dictionary<string, (int Id, long Size, long Ticks, string Path)>(StringComparer.OrdinalIgnoreCase);
            using var rows = new BatchSql(db, """
                SELECT Id,Path,ScanFileSize,ScanModifiedTicks FROM UsbDeviceMusic WHERE UniqueDeviceId=? ORDER BY Id
                """, device.LibraryKey);
            while (rows.Next(token))
            {
                string path = rows.Text(1)!;
                string key = UsbExportPaths.GetStoragePathKey(path);
                if (UsbExportPaths.IsMusicPathKey(key)) map[key] = (rows.Int(0), rows.Number(2), rows.Number(3), path);
            }
            return map;
        }).ConfigureAwait(false);
        var media = await device.ScanAsync(token).ConfigureAwait(false);
        var changed = new List<(int? Id, TransferFile File)>();
        int added = 0;
        foreach (var item in media)
        {
            token.ThrowIfCancellationRequested();
            if (previous.Remove(item.Relative, out var old))
            {
                if (old.Size == item.Size && old.Ticks == item.Modified && device.Resolve(item.Relative) == old.Path) continue;
                changed.Add((old.Id, item));
            }
            else
            {
                added++;
                changed.Add((null, item));
            }
        }
        var data = JsonSerializer.SerializeToElement(new TransferOutcome(Found: media.Count, Added: added,
            Changed: changed.Count - added, Removed: previous.Count, Ledger: "recorded"), AutomationJson.Default.TransferOutcome);
        await lease.UpdateAsync("publishing").ConfigureAwait(false);
        device.Check();
        // 完整枚举和最后一次设备复核均成功，才在同一事务内安装差量。拔出或取消不会留下半轮扫描。
        await lease.UpdateAsync("recorded", data.GetRawText(), db =>
        {
            foreach (var old in previous.Values)
            {
                token.ThrowIfCancellationRequested();
                RequireOne(db, "DELETE FROM UsbDeviceMusic WHERE Id=? AND UniqueDeviceId=?", old.Id, device.LibraryKey);
            }
            foreach (var (id, file) in changed)
            {
                token.ThrowIfCancellationRequested();
                string target = device.Resolve(file.Relative);
                string title = Path.GetFileNameWithoutExtension(file.Relative);
                if (id.HasValue)
                    RequireOne(db, """
                        UPDATE UsbDeviceMusic SET Path=?,Title=?,Author='',Album='',ScanFileSize=?,ScanModifiedTicks=?,
                            ScanMetadataRead=0,ExportSourceIdentity=NULL WHERE Id=? AND UniqueDeviceId=?
                        """, target, title, file.Size, file.Modified, id, device.LibraryKey);
                else
                    RequireOne(db, """
                        INSERT INTO UsbDeviceMusic(Path,Title,Author,Album,Extension,UniqueDeviceId,ScanFileSize,ScanModifiedTicks,
                            ScanMetadataRead) VALUES(?,?,'','',?,?,?,?,0)
                        """, target, title, Path.GetExtension(file.Relative)[1..].ToUpperInvariant(), device.LibraryKey, file.Size, file.Modified);
            }
            device.Check();
        }).ConfigureAwait(false);
        return new("recorded", data);
    }
}
