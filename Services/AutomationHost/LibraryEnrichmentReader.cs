using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services;

/// <summary>按版本读取 CLI 补全摘要（字段、原词/纯音乐及多语言译文），不参与播放选源。</summary>
internal static class LibraryEnrichmentReader
{
    internal static async Task<(int FieldCount, bool HasOriginalLyrics, string[] TranslationLanguages)> ReadSummaryAsync(
        SQLiteAsyncConnection db, int musicId, CancellationToken token)
    {
        if (musicId <= 0) return (0, false, []);
        token.ThrowIfCancellationRequested();
        int fieldCount = 0;
        bool hasOriginalLyrics = false;
        var languages = new List<string>();
        await db.RunInTransactionAsync(connection =>
        {
            var handle = connection.Handle;
            if (BatchSql.Scalar(handle, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='AutomationFieldState'") != null)
            {
                string? countText = BatchSql.Scalar(handle,
                    "SELECT COUNT(*) FROM AutomationFieldState WHERE MusicId=? AND CurrentChangeId IS NOT NULL",
                    musicId);
                if (int.TryParse(countText, out int parsed)) fieldCount = parsed;
            }
            if (BatchSql.Scalar(handle, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='VersionLyricsOverride'") != null)
            {
                hasOriginalLyrics = BatchSql.Scalar(handle,
                    "SELECT 1 FROM VersionLyricsOverride WHERE MusicId=? AND SourceKind IN ('Automation','Instrumental')",
                    musicId) != null;
            }
            if (!hasOriginalLyrics && BatchSql.Scalar(handle, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='LyricsMutationState'") != null)
            {
                hasOriginalLyrics = BatchSql.Scalar(handle,
                    "SELECT 1 FROM LyricsMutationState WHERE MusicId=? AND Kind='file_orig' AND CurrentChangeId IS NOT NULL",
                    musicId) != null;
            }
            if (BatchSql.Scalar(handle, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='LyricsTranslation'") != null)
            {
                using var rows = new BatchSql(handle, """
                    SELECT DISTINCT LanguageKey FROM LyricsTranslation
                    WHERE MusicId=? AND Provenance='Automation' AND Suppressed=0
                    ORDER BY LanguageKey
                    """, musicId);
                while (rows.Next())
                {
                    if (rows.Text(0) is { Length: > 0 } lang) languages.Add(lang);
                }
            }
        }).ConfigureAwait(false);
        return (fieldCount, hasOriginalLyrics, languages.ToArray());
    }
}
