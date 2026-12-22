using System.Collections.Generic;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Lyrics;

/// <summary>Shared SQLitePCL helper to rebind LyricsTranslation ownership across group merges/splits.</summary>
public static class LyricsTranslationRebind
{
    public static void RebindOwner(sqlite3 db, int musicId,
        string fromOwnerKind, int fromOwnerId, string toOwnerKind, int toOwnerId, long newRevision)
    {
        if (!HasTable(db, "LyricsTranslation")) return;

        var pending = new List<(string Lang, string OldKey, string NewKey, string OrigSource, string OrigHash,
            string SrcHash, string LocHash, string? Lrc, string Storage, string? TPathHash, string? TFileHash,
            string Prov, long Ov, long Sup, long Rev)>();

        if (raw.sqlite3_prepare_v2(db, """
            SELECT LanguageKey,OriginalBindingKey,OriginalSource,OriginalHash,SourceHash,LocatorHash,
                TranslationLrc,StorageKind,TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision
            FROM LyricsTranslation
            WHERE MusicId=? AND OriginalSource='database' AND OriginalOwnerKind=? AND OriginalOwnerId=?
            """, out var select) == raw.SQLITE_OK)
        {
            try
            {
                raw.sqlite3_bind_int(select, 1, musicId);
                raw.sqlite3_bind_text(select, 2, fromOwnerKind);
                raw.sqlite3_bind_int(select, 3, fromOwnerId);
                while (raw.sqlite3_step(select) == raw.SQLITE_ROW)
                {
                    string lang = ReadText(select, 0)!;
                    string oldKey = ReadText(select, 1)!;
                    string origSource = ReadText(select, 2)!;
                    string origHash = ReadText(select, 3)!;
                    string srcHash = ReadText(select, 4)!;
                    string locHash = ReadText(select, 5)!;
                    string newKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                        origSource, toOwnerKind, toOwnerId, srcHash, locHash, origHash);
                    if (newKey == oldKey) continue;
                    pending.Add((lang, oldKey, newKey, origSource, origHash, srcHash, locHash,
                        ReadText(select, 6), ReadText(select, 7)!, ReadText(select, 8), ReadText(select, 9),
                        ReadText(select, 10)!, raw.sqlite3_column_int64(select, 11),
                        raw.sqlite3_column_int64(select, 12), raw.sqlite3_column_int64(select, 13)));
                }
            }
            finally { raw.sqlite3_finalize(select); }
        }

        foreach (var p in pending)
        {
            if (raw.sqlite3_prepare_v2(db,
                "DELETE FROM LyricsTranslation WHERE MusicId=? AND LanguageKey=? AND OriginalBindingKey=?",
                out var del) == raw.SQLITE_OK)
            {
                try
                {
                    raw.sqlite3_bind_int(del, 1, musicId);
                    raw.sqlite3_bind_text(del, 2, p.Lang);
                    raw.sqlite3_bind_text(del, 3, p.OldKey);
                    raw.sqlite3_step(del);
                }
                finally { raw.sqlite3_finalize(del); }
            }

            if (raw.sqlite3_prepare_v2(db, """
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
                ON CONFLICT(MusicId,LanguageKey,OriginalBindingKey) DO UPDATE SET
                    OriginalRevision=excluded.OriginalRevision,TranslationLrc=excluded.TranslationLrc,
                    StorageKind=excluded.StorageKind,TranslationPathHash=excluded.TranslationPathHash,
                    TranslationFileHash=excluded.TranslationFileHash,Provenance=excluded.Provenance,
                    Override=excluded.Override,Suppressed=excluded.Suppressed,Revision=LyricsTranslation.Revision+1
                """, out var ins) == raw.SQLITE_OK)
            {
                try
                {
                    raw.sqlite3_bind_int(ins, 1, musicId);
                    raw.sqlite3_bind_text(ins, 2, p.Lang);
                    raw.sqlite3_bind_text(ins, 3, p.NewKey);
                    raw.sqlite3_bind_text(ins, 4, p.OrigSource);
                    raw.sqlite3_bind_text(ins, 5, toOwnerKind);
                    raw.sqlite3_bind_int(ins, 6, toOwnerId);
                    raw.sqlite3_bind_int64(ins, 7, newRevision);
                    raw.sqlite3_bind_text(ins, 8, p.OrigHash);
                    raw.sqlite3_bind_text(ins, 9, p.SrcHash);
                    raw.sqlite3_bind_text(ins, 10, p.LocHash);
                    BindNullableText(ins, 11, p.Lrc);
                    raw.sqlite3_bind_text(ins, 12, p.Storage);
                    BindNullableText(ins, 13, p.TPathHash);
                    BindNullableText(ins, 14, p.TFileHash);
                    raw.sqlite3_bind_text(ins, 15, p.Prov);
                    raw.sqlite3_bind_int64(ins, 16, p.Ov);
                    raw.sqlite3_bind_int64(ins, 17, p.Sup);
                    raw.sqlite3_bind_int64(ins, 18, p.Rev + 1);
                    raw.sqlite3_step(ins);
                }
                finally { raw.sqlite3_finalize(ins); }
            }
        }
    }

    private static bool HasTable(sqlite3 db, string name)
    {
        if (raw.sqlite3_prepare_v2(db, "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=?)", out var stmt) != raw.SQLITE_OK)
            return false;
        try
        {
            raw.sqlite3_bind_text(stmt, 1, name);
            return raw.sqlite3_step(stmt) == raw.SQLITE_ROW && raw.sqlite3_column_int(stmt, 0) != 0;
        }
        finally { raw.sqlite3_finalize(stmt); }
    }

    private static string? ReadText(sqlite3_stmt stmt, int col) =>
        raw.sqlite3_column_type(stmt, col) == raw.SQLITE_NULL ? null : raw.sqlite3_column_text(stmt, col).utf8_to_string();

    private static void BindNullableText(sqlite3_stmt stmt, int index, string? value)
    {
        if (value is null) raw.sqlite3_bind_null(stmt, index);
        else raw.sqlite3_bind_text(stmt, index, value);
    }
}
