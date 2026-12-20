using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services;

public sealed partial class LyricsRefreshService
{
    partial void FindLibraryTranslation(MusicDatabaseService store, LyricsParser lyricsParser, ILlmTranslationService? service,
        Music music, ResolvedLyricsSource source, LyricsDocument display, CancellationToken token,
        ref Task<(string Text, string Target)?>? lookup)
    {
        var target = (service as LlmTranslationService)?.CurrentTargetLanguage ?? "简体中文";
        lookup = ReadTranslationAsync(store.GetDbConnection(), lyricsParser, music, source, display, target, AppSettings.LyricsSourceOrder, token);
    }

    internal static async Task<(string Text, string Target)?> ReadTranslationAsync(SQLiteAsyncConnection db,
        LyricsParser parser, Music music, ResolvedLyricsSource source, LyricsDocument display, string target, string sourceOrder, CancellationToken token)
    {
        if (source.SelectedSource is not (LyricsSource.File or LyricsSource.Database)) return null;
        string language = LyricTasks.Canonical(target);
        string? payload = null, lrc = null;
        await db.RunInTransactionAsync(connection =>
        {
            using var row = new BatchSql(connection.Handle, """
                SELECT Source,TranslationLrc FROM AutomationTranslation
                WHERE MusicId=? AND LanguageKey=? AND CurrentChangeId IS NOT NULL
                """, music.Id, language);
            if (!row.Next()) return;
            payload = row.Text(0);
            lrc = row.Text(1);
        }).ConfigureAwait(false);
        if (payload == null || string.IsNullOrWhiteSpace(lrc)) return null;
        token.ThrowIfCancellationRequested();
        var basis = JsonSerializer.Deserialize(payload, AutomationJson.Default.TranslationSource);
        if (basis == null || basis.Language != language ||
            basis.SourceOrder != LyricsSourcePriority.NormalizeOrder(sourceOrder)) return null;
        if (source.SelectedSource == LyricsSource.File)
        {
            if (basis.Source != "file" || basis.OwnerId != music.Id || source.LocalSource is not { } local ||
                local.ByteHash != basis.SourceHash || Convert.ToHexString(local.ContentHash) != basis.LocatorHash) return null;
        }
        else
        {
            if (basis.Source != "database" || source.Stored is not { } stored ||
                stored.OwnerId != (basis.OwnerKind == "version" ? -basis.OwnerId : basis.OwnerId) ||
                stored.Revision != basis.Revision || Wire.Digest(stored.Document.Original.Content) != basis.SourceHash ||
                Wire.Digest(stored.SourceKind + "\n" + stored.SourceKey) != basis.LocatorHash) return null;
        }
        var prepared = LyricsTranslationPipeline.Prepare(parser, display, music.Duration.TotalMilliseconds, language, false, token);
        return prepared?.OriginalHash == basis.OriginalHash ? (lrc, target) : null;
    }

    internal static async Task<(int FieldCount, string[] TranslationLanguages)> ReadCliEnrichmentSummaryAsync(
        SQLiteAsyncConnection db, int musicId, CancellationToken token)
    {
        if (musicId <= 0) return (0, []);
        token.ThrowIfCancellationRequested();
        int fieldCount = 0;
        var languages = new System.Collections.Generic.List<string>();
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
            if (BatchSql.Scalar(handle, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='AutomationTranslation'") != null)
            {
                using var rows = new BatchSql(handle,
                    "SELECT LanguageKey FROM AutomationTranslation WHERE MusicId=? AND CurrentChangeId IS NOT NULL ORDER BY LanguageKey",
                    musicId);
                while (rows.Next())
                {
                    if (rows.Text(0) is { Length: > 0 } lang) languages.Add(lang);
                }
            }
        }).ConfigureAwait(false);
        return (fieldCount, languages.ToArray());
    }
}
