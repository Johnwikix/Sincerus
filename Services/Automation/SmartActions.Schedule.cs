using System;
using System.Collections.Generic;
using System.Threading;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class SmartActions
{
    internal static (List<int> Due, int Delay) Pending(sqlite3 db, long now, int after, CancellationToken token)
    {
        // 没有自动规则时由宿主等待显式唤醒，日更以 UTC 零点为界。按页读取以限制调度内存。
        long midnight = now - now % 86400;
        List<int> due = [];
        using var row = new BatchSql(db, """
            SELECT PlaylistId FROM SmartPlaylistRule WHERE PlaylistId>? AND
                ((Schedule='on-library-change' AND Dirty=1) OR
                 (Schedule='daily' AND LastRun<? AND PauseReason IS NULL)) ORDER BY PlaylistId LIMIT 32
            """, after, midnight);
        while (row.Next(token)) due.Add(row.Int(0));
        int delay = BatchSql.Scalar(db, "SELECT 1 FROM SmartPlaylistRule WHERE Schedule='on-library-change' LIMIT 1") != null
            ? 3000 : BatchSql.Scalar(db, "SELECT 1 FROM SmartPlaylistRule WHERE Schedule='daily' AND PauseReason IS NULL LIMIT 1") != null
            ? (int)(midnight + 86400 - now) * 1000 : Timeout.Infinite;
        return (due, delay);
    }

    internal static bool RunDue(sqlite3 db, int id, Registration grant, long now, CancellationToken token)
    {
        LibraryCompact.RequireWriteGrant(grant);
        var previous = Load(db, id, grant, token);
        if (previous == null || previous.Schedule switch
            {
                "on-library-change" => !previous.Dirty,
                "daily" => previous.LastRun >= now - now % 86400,
                _ => true
            }) return false;
        string? pause = previous.PauseReason;
        if (pause == null && SourceUnavailable(db, previous.Rule)) pause = "source_unavailable";
        if (pause != null)
        {
            BatchSql.RequireOne(db, "UPDATE SmartPlaylistRule SET PauseReason=?,Dirty=0 WHERE PlaylistId=?", pause, id);
            return false;
        }
        var selection = Select(db, previous.Rule, now, token);
        var result = Diff(previous, previous.Rule, previous.Schedule, true, selection, now);
        Materialize(db, grant, result, selection, null, token);
        return result.Changed == true;
    }
}
