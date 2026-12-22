using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services;

public sealed partial class LyricsRefreshService
{
    partial void FindLibraryTranslation(MusicDatabaseService store, LyricsParser lyricsParser, ILlmTranslationService? service,
        Music music, ResolvedLyricsSource source, LyricsDocument display, CancellationToken token,
        ref Task<(string Text, string Target, bool Override)?>? lookup)
    {
        var target = (service as LlmTranslationService)?.CurrentTargetLanguage ?? "简体中文";
        lookup = ReadTranslationAsync(store.GetDbConnection(), lyricsParser, music, source, display, target, AppSettings.LyricsSourceOrder, token);
    }

    partial void FindLibraryOriginalLyrics(MusicDatabaseService store, LyricsParser lyricsParser, Music music,
        CancellationToken token, ref Task<(LyricsDocument Document, long Generation)?>? lookup)
    {
        lookup = ReadOriginalLyricsAsync(store.GetDbConnection(), lyricsParser, music, token);
    }

    internal static async Task<(LyricsDocument Document, long Generation)?> ReadOriginalLyricsAsync(
        SQLiteAsyncConnection db, LyricsParser parser, Music music, CancellationToken token)
    {
        if (music.IsRemote || music.Id <= 0 || string.IsNullOrWhiteSpace(music.Path)) return null;
        string? payload = null, text = null;
        int format = 0;
        long generation = 0;
        await db.RunInTransactionAsync(connection =>
        {
            var handle = connection.Handle;
            if (BatchSql.Scalar(handle, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='AutomationLyrics'") == null)
                return;
            using var row = new BatchSql(handle, """
                SELECT Source,Lyrics,LyricsFormat,Generation FROM AutomationLyrics
                WHERE MusicId=? AND CurrentChangeId IS NOT NULL AND Lyrics IS NOT NULL
                """, music.Id);
            if (!row.Next()) return;
            payload = row.Text(0);
            text = row.Text(1);
            format = (int)row.Number(2);
            generation = row.Number(3);
        }).ConfigureAwait(false);
        if (payload == null || string.IsNullOrWhiteSpace(text)) return null;
        token.ThrowIfCancellationRequested();
        var basis = JsonSerializer.Deserialize(payload, AutomationJson.Default.AutomationLyricsSource);
        if (basis == null || basis.Storage == "file" || basis.PathHash != Wire.Digest(music.Path)) return null;
        var doc = new LyricsDocument(new LyricsText(text, (LyricsFormat)format), null);
        return parser.HasLyrics(doc, token) ? (doc, generation) : null;
    }

    internal static async Task<(string Text, string Target, bool Override)?> ReadTranslationAsync(SQLiteAsyncConnection db,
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
        else if (source.AutomationLyricsGeneration > 0)
        {
            if (basis.Source != "automation" || basis.OwnerKind != "version" || basis.OwnerId != music.Id ||
                basis.Revision <= 0 || !basis.MatchesRevision(source.AutomationLyricsGeneration) ||
                source.Document is not { } autoDoc ||
                Wire.Digest(autoDoc.Original.Content) != basis.SourceHash ||
                Wire.Digest("automation\n" + music.Id) != basis.LocatorHash) return null;
        }
        else
        {
            if (basis.Source != "database" || source.Stored is not { } stored ||
                stored.OwnerId != (basis.OwnerKind == "version" ? -basis.OwnerId : basis.OwnerId) ||
                stored.Revision != basis.Revision || Wire.Digest(stored.Document.Original.Content) != basis.SourceHash ||
                Wire.Digest(stored.SourceKind + "\n" + stored.SourceKey) != basis.LocatorHash) return null;
        }
        var prepared = LyricsTranslationPipeline.Prepare(parser, display, music.Duration.TotalMilliseconds, language, false, token);
        return prepared?.OriginalHash == basis.OriginalHash ? (lrc, target, basis.Override) : null;
    }

    internal static async Task<(int FieldCount, bool HasOriginalLyrics, string[] TranslationLanguages)> ReadCliEnrichmentSummaryAsync(
        SQLiteAsyncConnection db, int musicId, CancellationToken token)
    {
        if (musicId <= 0) return (0, false, []);
        token.ThrowIfCancellationRequested();
        int fieldCount = 0;
        bool hasOriginalLyrics = false;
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
            if (BatchSql.Scalar(handle, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='AutomationLyrics'") != null)
            {
                hasOriginalLyrics = BatchSql.Scalar(handle,
                    "SELECT 1 FROM AutomationLyrics WHERE MusicId=? AND CurrentChangeId IS NOT NULL AND Lyrics IS NOT NULL",
                    musicId) != null;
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
        return (fieldCount, hasOriginalLyrics, languages.ToArray());
    }
}

/// <summary>按版本读取与编辑页基线匹配的 CLI 原词及译文（不写入主歌词表）。</summary>
internal sealed class LyricsAutomationReader(
    MusicDatabaseService database,
    LyricsParser parser,
    ILlmTranslationService? llm = null) : ILyricsAutomationReader
{
    public async Task<EditorAutomationLyrics?> ReadForEditorAsync(
        Music music,
        LyricsSnapshot storedSnapshot,
        CancellationToken token = default)
    {
        if (music.IsRemote || music.Id <= 0 || string.IsNullOrWhiteSpace(music.Path)) return null;
        if (storedSnapshot.SourceKind == "User" && string.IsNullOrWhiteSpace(storedSnapshot.Document.Original.Content))
            return null;

        bool hasAuthoritativeDbOriginal = !storedSnapshot.IsAutomaticCache &&
            parser.HasLyrics(storedSnapshot.Document, token);
        LyricsDocument? autoOriginalDoc = null;
        long autoOriginalGen = 0;
        if (!hasAuthoritativeDbOriginal)
        {
            if (await LyricsRefreshService.ReadOriginalLyricsAsync(
                    database.GetDbConnection(), parser, music, token).ConfigureAwait(false) is { } autoOriginal)
            {
                autoOriginalDoc = autoOriginal.Document;
                autoOriginalGen = autoOriginal.Generation;
            }
        }

        var candidates = new List<(string LanguageKey, string Payload, string Lrc)>();
        await database.GetDbConnection().RunInTransactionAsync(connection =>
        {
            var handle = connection.Handle;
            if (BatchSql.Scalar(handle,
                    "SELECT 1 FROM sqlite_master WHERE type='table' AND name='AutomationTranslation'") == null)
                return;
            using var rows = new BatchSql(handle, """
                SELECT LanguageKey,Source,TranslationLrc FROM AutomationTranslation
                WHERE MusicId=? AND CurrentChangeId IS NOT NULL AND TranslationLrc IS NOT NULL
                ORDER BY LanguageKey
                """, music.Id);
            while (rows.Next())
            {
                string? langKey = rows.Text(0);
                string? payload = rows.Text(1);
                string? lrc = rows.Text(2);
                if (!string.IsNullOrWhiteSpace(langKey) &&
                    !string.IsNullOrWhiteSpace(payload) &&
                    !string.IsNullOrWhiteSpace(lrc))
                {
                    candidates.Add((langKey, payload, lrc));
                }
            }
        }).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        if (candidates.Count == 0)
            return autoOriginalDoc != null ? new EditorAutomationLyrics(autoOriginalDoc, null, null, false) : null;

        string preferred = LyricTasks.Canonical((llm as LlmTranslationService)?.CurrentTargetLanguage ?? "简体中文");
        int preferredIndex = candidates.FindIndex(c => string.Equals(c.LanguageKey, preferred, StringComparison.Ordinal));
        if (preferredIndex > 0)
        {
            var first = candidates[preferredIndex];
            candidates.RemoveAt(preferredIndex);
            candidates.Insert(0, first);
        }

        string? unmatchedCliLanguage = null;
        double durationMs = music.Duration.TotalMilliseconds;
        LyricsDocument? cachedDbDisplayDoc = null;
        LyricsDocument? cachedAutoDisplayDoc = null;

        foreach (var (langKey, payload, lrc) in candidates)
        {
            token.ThrowIfCancellationRequested();
            TranslationSource? basis;
            try { basis = JsonSerializer.Deserialize(payload, AutomationJson.Default.TranslationSource); }
            catch (JsonException) { continue; }
            if (basis == null || basis.Language != langKey) continue;

            if (basis.Source == "database")
            {
                if (!hasAuthoritativeDbOriginal) continue;
                int expectedOwner = basis.OwnerKind == "version" ? -basis.OwnerId : basis.OwnerId;
                if (storedSnapshot.OwnerId != expectedOwner ||
                    storedSnapshot.Revision != basis.Revision ||
                    Wire.Digest(storedSnapshot.Document.Original.Content) != basis.SourceHash ||
                    Wire.Digest(storedSnapshot.SourceKind + "\n" + storedSnapshot.SourceKey) != basis.LocatorHash)
                    continue;
                cachedDbDisplayDoc ??= PrepareDisplay(storedSnapshot.Document, token);
                var prepared = LyricsTranslationPipeline.Prepare(parser, cachedDbDisplayDoc, durationMs, langKey, false, token);
                if (prepared?.OriginalHash == basis.OriginalHash)
                    return new EditorAutomationLyrics(null, lrc, langKey, basis.Override);
            }
            else if (basis.Source == "automation")
            {
                if (autoOriginalDoc == null || autoOriginalGen <= 0) continue;
                if (basis.OwnerKind != "version" || basis.OwnerId != music.Id ||
                    basis.Revision <= 0 || !basis.MatchesRevision(autoOriginalGen) ||
                    Wire.Digest(autoOriginalDoc.Original.Content) != basis.SourceHash ||
                    Wire.Digest("automation\n" + music.Id) != basis.LocatorHash)
                    continue;
                cachedAutoDisplayDoc ??= PrepareDisplay(autoOriginalDoc, token);
                var prepared = LyricsTranslationPipeline.Prepare(parser, cachedAutoDisplayDoc, durationMs, langKey, false, token);
                if (prepared?.OriginalHash == basis.OriginalHash)
                    return new EditorAutomationLyrics(autoOriginalDoc, lrc, langKey, basis.Override);
            }
            else if (basis.Source == "file")
            {
                if (basis.OwnerId != music.Id) continue;
                if (hasAuthoritativeDbOriginal)
                {
                    cachedDbDisplayDoc ??= PrepareDisplay(storedSnapshot.Document, token);
                    var prepared = LyricsTranslationPipeline.Prepare(parser, cachedDbDisplayDoc, durationMs, langKey, false, token);
                    if (prepared?.OriginalHash == basis.OriginalHash)
                        return new EditorAutomationLyrics(null, lrc, langKey, basis.Override);
                    unmatchedCliLanguage ??= langKey;
                }
                else if (autoOriginalDoc == null)
                {
                    var sidecarDoc = await TryReadMatchingSidecarOriginalAsync(music, basis, langKey, token).ConfigureAwait(false);
                    if (sidecarDoc != null)
                        return new EditorAutomationLyrics(sidecarDoc, lrc, langKey, basis.Override, OriginalFromSidecar: true);
                    unmatchedCliLanguage ??= langKey;
                }
            }
        }

        if (autoOriginalDoc != null)
            return new EditorAutomationLyrics(autoOriginalDoc, null, null, false, UnmatchedCliLanguage: unmatchedCliLanguage);
        if (unmatchedCliLanguage != null)
            return new EditorAutomationLyrics(null, null, null, false, UnmatchedCliLanguage: unmatchedCliLanguage);
        return null;
    }

    private LyricsDocument PrepareDisplay(LyricsDocument document, CancellationToken token) =>
        AppSettings.AutoSeparateLyricTranslation
            ? parser.SeparateMixedTranslation(document, AppData.SystemLanguage, token)
            : document;

    private async Task<LyricsDocument?> TryReadMatchingSidecarOriginalAsync(
        Music music,
        TranslationSource basis,
        string languageKey,
        CancellationToken token)
    {
        string basePath = LyricsFilePolicy.SidecarBase(music);
        if (string.IsNullOrWhiteSpace(basePath)) return null;
        double durationMs = music.Duration.TotalMilliseconds;
        foreach (string ext in LyricsFilePolicy.Extensions(AppSettings.LocalLyricsFormatOrder))
        {
            token.ThrowIfCancellationRequested();
            string file = Path.ChangeExtension(basePath, ext);
            if (!File.Exists(file)) continue;
            try
            {
                var (content, byteHash) = await LyricsFilePolicy.ReadSourceAsync(file, token).ConfigureAwait(false);
                if (byteHash != basis.SourceHash) continue;
                if (Convert.ToHexString(LocalLyricsSource.Hash(content)) != basis.LocatorHash) continue;
                var document = parser.Import(content, token: token, preferredLanguage: AppData.SystemLanguage);
                if (!parser.HasLyrics(document, token)) continue;
                var display = PrepareDisplay(document, token);
                var prepared = LyricsTranslationPipeline.Prepare(parser, display, durationMs, languageKey, false, token);
                if (prepared?.OriginalHash == basis.OriginalHash)
                    return document;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or
                OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException or System.Xml.XmlException)
            {
                // 侧车文件不可读或格式非法时忽略，继续尝试下一优先级或回退为未匹配提示。
            }
        }
        return null;
    }
}
