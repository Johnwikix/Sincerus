using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

// 旧批次与关系写入共用主键。先查回执，再访问导入源或校验可能已经改变的集合。
internal static class CollectionReceipts
{
    internal sealed record Saved(Reply Result, string? OutputDigest, string Command);

    internal static Saved? Find(sqlite3 db, Registration grant, string id, string? digest)
    {
        using var row = new BatchSql(db, """
            SELECT Command,Digest,Result,OutputDigest,ExpiresAt FROM AutomationReceipt
            WHERE InstanceId=? AND RequestId=?
            """, grant.InstanceId, id);
        if (!row.Next()) return null;
        if (digest != null && (row.Text(0) == null || row.Text(1) != digest))
            throw new InvalidDataException("request_reused");
        if (row.Text(0) == null) return null;
        if (row.Number(4) <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw new InvalidDataException("history_expired");
        var result = JsonSerializer.Deserialize(row.Text(2)!, AutomationJson.Default.Reply)
            ?? throw new InvalidDataException("storage_error");
        // 管理命令的最低权限可能低于原任务。重放和状态查询均按被引用的任务重新授权。
        if (result.Jobs?.JobId is { } job && Scalar(db, """
            SELECT 1 FROM AutomationJob WHERE JobId=? AND InstanceId=? AND Tier<=?
            """, job, grant.InstanceId, AutomationCommands.EffectiveTier(grant)) == null)
            throw new UnauthorizedAccessException();
        return new(result, row.Text(3), row.Text(0)!);
    }

    internal static string Serialize(Reply result)
    {
        string json = JsonSerializer.Serialize(result, AutomationJson.Default.Reply);
        if (Encoding.UTF8.GetByteCount(json) > Wire.MaxBytes - 1024) throw new InvalidDataException("too_large");
        return json;
    }

    internal static Reply Save(sqlite3 db, Registration grant, string id, string action, string digest,
        Reply reply, string? outputDigest)
    {
        long expires = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds();
        reply = reply with { RequestId = id, ReceiptState = outputDigest == null ? "committed" : "pending", ExpiresAt = expires };
        RequireOne(db, """
            INSERT INTO AutomationReceipt(InstanceId,RequestId,Digest,Result,Command,OutputDigest,ExpiresAt)
            VALUES(?,?,?,?,?,?,?)
            """, grant.InstanceId, id, digest, Serialize(reply), action, outputDigest, expires);
        return reply;
    }

    internal static async Task<Reply?> StatusAsync(Func<bool, Action<sqlite3>, Task> transaction, Registration grant,
        string id, Action<sqlite3> verify, CancellationToken token)
    {
        Saved? saved = null;
        await transaction(false, db =>
        {
            verify(db);
            saved = Find(db, grant, id, null);
        }).ConfigureAwait(false);
        return saved == null ? null : await ResolveAsync(saved, transaction, grant, verify, token).ConfigureAwait(false);
    }

    // 进程可能在原子替换后退出。状态查询和同 ID 重试只能核实文件，绝不再次写入。
    internal static async Task<Reply> ResolveAsync(Saved saved, Func<bool, Action<sqlite3>, Task> transaction,
        Registration grant, Action<sqlite3> verify, CancellationToken token)
    {
        var reply = saved.Result;
        if (saved.Command is "convert" or "devices sync" or "lyrics export-lrc" && AutomationCommands.EffectiveTier(grant) < 3)
            throw new UnauthorizedAccessException();
        if (reply.ReceiptState != "pending") return reply;
        string path = (reply.Playlist?.Export?.OutputPath ?? reply.Favorites?.Export?.OutputPath)!;
        try
        {
            bool confirmed = saved.Command == "lyrics export-lrc"
                ? BatchEngine.ConfirmLyricOutput(reply, token)
                : saved.Command is "artists image-set" or "artists image-reset"
                ? ArtActions.ConfirmPortrait(saved, grant, AutomationIdentity.Local)
                : path != null && CollectionFiles.Inspect(path, token).Digest == saved.OutputDigest;
            if (!confirmed)
                return reply with { Code = "outcome_unknown" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return reply with { Code = "outcome_unknown" };
        }
        reply = reply with { ReceiptState = "committed" };
        await transaction(true, db =>
        {
            verify(db);
            RequireOne(db, """
                UPDATE AutomationReceipt SET Result=? WHERE InstanceId=? AND RequestId=? AND OutputDigest=?
                """, Serialize(reply), grant.InstanceId, reply.RequestId, saved.OutputDigest);
        }).ConfigureAwait(false);
        return reply;
    }
}
