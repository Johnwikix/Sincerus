using SQLite;
using System;
using System.Collections.Generic;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

/// <summary>在调用方的 SQLite 事务内，以拖动开始时的完整 ID 序列校验并提交手排。</summary>
internal static class PlaylistOrderStore
{
    internal static bool TryUpdate(SQLiteConnection db, int[] expectedIds, int[] targetIds)
    {
        if (expectedIds.Length != targetIds.Length) return false;
        var rows = db.Query<PlayList>("SELECT Id,SortOrder FROM PlayList ORDER BY SortOrder,Id");
        if (rows.Count != expectedIds.Length) return false;

        var positions = new Dictionary<int, int>(targetIds.Length);
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Id != expectedIds[i] || !positions.TryAdd(targetIds[i], i + 1)) return false;
        }
        foreach (var row in rows)
            if (!positions.ContainsKey(row.Id)) return false;
        if (expectedIds.AsSpan().SequenceEqual(targetIds)) return true;

        foreach (var row in rows)
        {
            int order = positions[row.Id];
            if (order != row.SortOrder)
                db.Execute("UPDATE PlayList SET SortOrder=? WHERE Id=?", order, row.Id);
        }
        return true;
    }
}
