using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Llm;

namespace WinUIMusicPlayer.Services.Lyrics;

/// <summary>内部来源分类（无 ViewModel 依赖），由编辑器视图模型映射为本地化展示类型。</summary>
internal enum EditorOriginalOrigin
{
    None,
    LocalFile,
    Database,
    Embedded,
    OnlineCache,
    FeiNiuCache,
    Cli,
    Cleared,
    Instrumental
}

internal enum EditorTranslationOrigin
{
    None,
    LocalFile,
    Database,
    Embedded,
    OnlineCache,
    FeiNiuCache,
    Cli,
    LlmCache
}

internal enum EditorPronunciationOrigin
{
    None,
    LocalFile,
    Database,
    Embedded,
    OnlineCache,
    FeiNiuCache,
    Cli,
    LocalGenerated
}

internal sealed record ResolvedTranslationBinding(
    string LanguageKey, string OriginalBindingKey, string OriginalSource,
    string OriginalOwnerKind, int OriginalOwnerId, long OriginalRevision,
    string OriginalHash, string SourceHash, string LocatorHash,
    string? TranslationLrc, bool Suppressed, bool Override, string Provenance,
    bool OriginalFromSidecar = false, LyricsDocument? SidecarDocument = null,
    long ExpectedTranslationRevision = 0);

internal sealed record LyricsEditorLoadResult(
    long Revision,
    int OwnerId,
    LyricsDocument PersistedDocument,
    LyricsDocument BaselineDocument,
    EditorOriginalOrigin OriginalOrigin,
    EditorTranslationOrigin TranslationOrigin,
    EditorPronunciationOrigin PronunciationOrigin,
    string? TranslationLanguage,
    string? OriginalFileName,
    string? TranslationFileName,
    string? PronunciationFileName,
    bool HasPerVersionOverlay,
    string? UnmatchedCliLanguage,
    ResolvedTranslationBinding? Binding,
    bool HasLegacy,
    string Diagnostic);

internal sealed record DraftChangePlan(
    LyricsFieldChanges Changes,
    bool ClearLanguageTranslation,
    string? NormalizedLanguageTranslation,
    ResolvedTranslationBinding? EffectiveBinding,
    long? ExpectedTranslationRevision);

/// <summary>共享的歌词编辑来源解析、译文绑定校验、变更分类与文档构建协调器（全部 I/O 与解析在后台执行）。</summary>
internal static class LyricsEditorCoordinator
{
    internal static async Task<LyricsEditorLoadResult> ResolveLoadAsync(
        Music music,
        MusicDatabaseService database,
        LyricsParser parser,
        string sourceOrder,
        string localFormatOrder,
        string systemLanguage,
        string preferredTargetLanguage,
        bool autoSeparateMixed,
        bool pronunciationEnabled,
        Func<LyricsDocument, CancellationToken, Task<(string? TranslationLrc, string? TargetLanguage, bool IsManualOverride)>>? lookupLlmCache,
        Func<LyricsDocument, double, CancellationToken, Task<string?>>? generatePronunciation,
        CancellationToken token)
    {
        return await Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (music.Id <= 0)
            {
                var cached = OneShotLyricsCache.Load(music.LocalTrackKey);
                var persisted = cached?.Document ?? parser.Import(music.EmbeddedLyrics, token: token);
                var baseOrig = string.IsNullOrWhiteSpace(persisted.Original.Content)
                    ? EditorOriginalOrigin.None
                    : cached?.SourceKind == LyricsSnapshot.AutomaticOnlineKind
                        ? EditorOriginalOrigin.OnlineCache
                        : cached?.SourceKind == LyricsDocumentPolicy.UserKind
                            ? EditorOriginalOrigin.Database
                            : EditorOriginalOrigin.Embedded;
                var baseTrans = string.IsNullOrWhiteSpace(persisted.TranslationLrc)
                    ? EditorTranslationOrigin.None
                    : cached?.SourceKind == LyricsSnapshot.AutomaticOnlineKind
                        ? EditorTranslationOrigin.OnlineCache
                        : cached?.SourceKind == LyricsDocumentPolicy.UserKind
                            ? EditorTranslationOrigin.Database
                            : EditorTranslationOrigin.Embedded;
                var basePron = string.IsNullOrWhiteSpace(persisted.PronunciationLrc)
                    ? EditorPronunciationOrigin.None
                    : cached?.SourceKind == LyricsSnapshot.AutomaticOnlineKind
                        ? EditorPronunciationOrigin.OnlineCache
                        : cached?.SourceKind == LyricsDocumentPolicy.UserKind
                            ? EditorPronunciationOrigin.Database
                            : EditorPronunciationOrigin.Embedded;
                var (baseline, finalTrans, finalLanguage) = await ApplyLlmCacheOverlayAsync(
                    parser, persisted, persisted, baseTrans, null, lookupLlmCache, token).ConfigureAwait(false);
                (baseline, basePron) = await ApplyLocalPronunciationPreviewAsync(
                    parser, baseline, basePron, music.Duration.TotalMilliseconds, pronunciationEnabled, generatePronunciation, token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return new LyricsEditorLoadResult(
                    cached?.Revision ?? 0, 0, persisted, baseline,
                    baseOrig, finalTrans, basePron, finalLanguage,
                    null, null, null,
                    HasPerVersionOverlay: false, UnmatchedCliLanguage: null,
                    Binding: null, HasLegacy: false, Diagnostic: "");
            }

            bool preferOnline = sourceOrder.IndexOf("online", StringComparison.Ordinal) <
                                sourceOrder.IndexOf("feiniu", StringComparison.Ordinal);
            var snapshot = await database.Lyrics.GetForEditingAsync(music.Id, music.Path, music.SourceId, preferOnline, token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var dbState = LyricsDocumentPolicy.Classify(snapshot);
            bool hasAuthoritativeDb = !snapshot.IsAutomaticCache && dbState == LyricsSemanticState.Present;
            bool hasDbDecision = !snapshot.IsAutomaticCache && LyricsDocumentPolicy.SuppressesAutomaticLyrics(dbState);

            LyricsDocument mergedBaseline = snapshot.Document;
            LyricsDocument llmLookupDoc = snapshot.Document;
            EditorOriginalOrigin origSource = EditorOriginalOrigin.None;
            EditorTranslationOrigin transSource = EditorTranslationOrigin.None;
            EditorPronunciationOrigin pronSource = EditorPronunciationOrigin.None;
            string? mergedLanguage = null;
            string? origFileName = null;
            string? transFileName = null;
            string? pronFileName = null;
            bool hasPerVersionOverlay = false;
            string? unmatchedCliLanguage = null;
            ResolvedTranslationBinding? binding = null;
            bool resolved = false;

            if (!music.IsRemote)
            {
                for (int priority = 0; priority < LyricsSourcePriority.Count && !resolved; priority++)
                {
                    token.ThrowIfCancellationRequested();
                    switch (LyricsSourcePriority.GetSource(sourceOrder, priority))
                    {
                        case LyricsSource.File:
                        {
                            var sidecar = await LyricsSidecarReader.ReadAsync(
                                LyricsFilePolicy.SidecarBase(music), parser, token,
                                localFormatOrder, systemLanguage).ConfigureAwait(false);
                            if (sidecar is null) break;
                            resolved = true;
                            hasPerVersionOverlay = true;
                            mergedBaseline = sidecar.Document;
                            llmLookupDoc = sidecar.Document;
                            origFileName = Path.GetFileName(sidecar.OriginalFilePath);
                            origSource = EditorOriginalOrigin.LocalFile;
                            if (!string.IsNullOrWhiteSpace(sidecar.Document.TranslationLrc))
                            {
                                transSource = EditorTranslationOrigin.LocalFile;
                                transFileName = sidecar.TranslationFilePath is not null
                                    ? Path.GetFileName(sidecar.TranslationFilePath) : origFileName;
                            }
                            if (!string.IsNullOrWhiteSpace(sidecar.Document.PronunciationLrc))
                            {
                                pronSource = EditorPronunciationOrigin.LocalFile;
                                pronFileName = sidecar.PronunciationFilePath is not null
                                    ? Path.GetFileName(sidecar.PronunciationFilePath) : origFileName;
                            }
                            var sidecarOverlay = await ApplySidecarTranslationAsync(
                                music, database, parser, sidecar, preferredTargetLanguage, autoSeparateMixed, systemLanguage, token)
                                .ConfigureAwait(false);
                            if (sidecarOverlay.Matched)
                            {
                                mergedBaseline = sidecarOverlay.Baseline;
                                transSource = sidecarOverlay.BaseSource;
                                mergedLanguage = sidecarOverlay.BaseLanguage;
                                binding = sidecarOverlay.Binding;
                                if (transSource != EditorTranslationOrigin.LocalFile) transFileName = null;
                            }
                            else
                            {
                                unmatchedCliLanguage = sidecarOverlay.UnmatchedCliLanguage;
                                binding = sidecarOverlay.Binding;
                            }
                            break;
                        }
                        case LyricsSource.Database:
                        {
                            if (!hasAuthoritativeDb && !hasDbDecision) break;
                            resolved = true;
                            (mergedBaseline, llmLookupDoc, origSource, transSource, pronSource, mergedLanguage,
                                hasPerVersionOverlay, unmatchedCliLanguage, binding) =
                                await ApplyAcceptedTranslationAsync(
                                    music, database, parser, snapshot, preferredTargetLanguage, localFormatOrder,
                                    autoSeparateMixed, systemLanguage, token).ConfigureAwait(false);
                            break;
                        }
                        case LyricsSource.Online:
                        {
                            if (snapshot.SourceKind == LyricsSnapshot.AutomaticOnlineKind && parser.HasLyrics(snapshot.Document, token))
                            {
                                resolved = true;
                                origSource = EditorOriginalOrigin.OnlineCache;
                                transSource = string.IsNullOrWhiteSpace(snapshot.Document.TranslationLrc)
                                    ? EditorTranslationOrigin.None : EditorTranslationOrigin.OnlineCache;
                                pronSource = string.IsNullOrWhiteSpace(snapshot.Document.PronunciationLrc)
                                    ? EditorPronunciationOrigin.None : EditorPronunciationOrigin.OnlineCache;
                            }
                            break;
                        }
                        case LyricsSource.FeiNiu:
                        {
                            if (snapshot.SourceKind == LyricsSnapshot.FeiNiuKind && parser.HasLyrics(snapshot.Document, token))
                            {
                                resolved = true;
                                origSource = EditorOriginalOrigin.FeiNiuCache;
                                transSource = string.IsNullOrWhiteSpace(snapshot.Document.TranslationLrc)
                                    ? EditorTranslationOrigin.None : EditorTranslationOrigin.FeiNiuCache;
                                pronSource = string.IsNullOrWhiteSpace(snapshot.Document.PronunciationLrc)
                                    ? EditorPronunciationOrigin.None : EditorPronunciationOrigin.FeiNiuCache;
                            }
                            break;
                        }
                    }
                }
            }

            if (!resolved)
            {
                (mergedBaseline, llmLookupDoc, origSource, transSource, pronSource, mergedLanguage,
                    hasPerVersionOverlay, unmatchedCliLanguage, binding) =
                    await ApplyAcceptedTranslationAsync(
                        music, database, parser, snapshot, preferredTargetLanguage, localFormatOrder,
                        autoSeparateMixed, systemLanguage, token).ConfigureAwait(false);
                if (binding is { OriginalFromSidecar: true, SidecarDocument: { } matchedSidecar })
                {
                    origSource = EditorOriginalOrigin.LocalFile;
                    hasPerVersionOverlay = true;
                    if (!string.IsNullOrWhiteSpace(matchedSidecar.PronunciationLrc))
                        pronSource = EditorPronunciationOrigin.LocalFile;
                }
            }

            token.ThrowIfCancellationRequested();
            bool suppressed = binding?.Suppressed == true;
            (mergedBaseline, transSource, mergedLanguage) = await ApplyLlmCacheOverlayAsync(
                parser, mergedBaseline, llmLookupDoc, transSource, mergedLanguage, lookupLlmCache, token, suppressed)
                .ConfigureAwait(false);
            if (transSource == EditorTranslationOrigin.LlmCache) transFileName = null;
            (mergedBaseline, pronSource) = await ApplyLocalPronunciationPreviewAsync(
                parser, mergedBaseline, pronSource, music.Duration.TotalMilliseconds, pronunciationEnabled, generatePronunciation, token)
                .ConfigureAwait(false);
            if (pronSource != EditorPronunciationOrigin.LocalFile) pronFileName = null;
            token.ThrowIfCancellationRequested();
            var legacy = await database.GetDbConnection().FindAsync<MusicLyrics>(music.Id).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new LyricsEditorLoadResult(
                snapshot.Revision, snapshot.OwnerId, snapshot.Document, mergedBaseline,
                origSource, transSource, pronSource, mergedLanguage,
                origFileName, transFileName, pronFileName,
                hasPerVersionOverlay, unmatchedCliLanguage, binding, legacy is not null, snapshot.Diagnostic);
        }, token).ConfigureAwait(false);
    }

    internal static DraftChangePlan ClassifyDraftChanges(
        LyricsParser parser,
        LyricsDocument persisted,
        LyricsDocument baseline,
        string original,
        string translation,
        string pronunciation,
        EditorTranslationOrigin baseSource,
        ResolvedTranslationBinding? binding,
        int ownerId,
        double durationMs,
        bool autoSeparateMixed,
        string systemLanguage,
        CancellationToken token)
    {
        bool origChanged = !TextEquals(original, baseline.Original.Content);
        bool transChanged = !TextEquals(translation, baseline.TranslationLrc ?? "");
        bool pronChanged = !TextEquals(pronunciation, baseline.PronunciationLrc ?? "");
        if (!origChanged && !transChanged && !pronChanged)
            return new(default, false, null, binding, null);

        bool explicitClear = origChanged && string.IsNullOrWhiteSpace(original);
        bool isLanguageScoped = binding is not null &&
            (binding.TranslationLrc is not null || binding.Suppressed ||
             binding.OriginalSource == LyricsDocumentPolicy.SourceFile ||
             (baseSource is EditorTranslationOrigin.Cli or EditorTranslationOrigin.LlmCache &&
              string.IsNullOrWhiteSpace(persisted.TranslationLrc)));

        if (!origChanged && !pronChanged && transChanged && isLanguageScoped)
        {
            bool clear = string.IsNullOrWhiteSpace(translation);
            string? normalized = clear ? null : parser.NormalizeTranslation(translation, token);
            return new(new LyricsFieldChanges(false, false, true, false), clear, normalized, binding, binding!.ExpectedTranslationRevision);
        }

        bool nativeTransChanged = transChanged && !isLanguageScoped;
        bool retainLanguageOnOriginalEdit = origChanged && !explicitClear && isLanguageScoped &&
            (!string.IsNullOrWhiteSpace(translation) || transChanged);
        bool langTransChanged = (transChanged && isLanguageScoped) || retainLanguageOnOriginalEdit;
        bool clearLang = langTransChanged && string.IsNullOrWhiteSpace(translation);
        string? normLang = langTransChanged && !clearLang
            ? parser.NormalizeTranslation(translation, token) : null;
        var effectiveBinding = binding;
        long? expectedTransRev = langTransChanged ? binding?.ExpectedTranslationRevision : null;
        if (origChanged && !explicitClear && langTransChanged && binding is not null)
        {
            var newDoc = parser.Import(original, null, token: token);
            var displayDoc = PrepareDisplay(parser, newDoc, autoSeparateMixed, systemLanguage, token);
            string newSourceHash = LyricsDocumentPolicy.Digest(newDoc.Original.Content);
            string newLocatorHash = LyricsDocumentPolicy.DatabaseLocatorHash(LyricsDocumentPolicy.UserKind, "");
            var prepared = LyricsTranslationPipeline.Prepare(parser, displayDoc, durationMs, binding.LanguageKey, false, token);
            string newOriginalHash = prepared?.OriginalHash ?? newSourceHash;
            string newOwnerKind = ownerId != 0
                ? (ownerId < 0 ? LyricsDocumentPolicy.OwnerVersion : LyricsDocumentPolicy.OwnerSong)
                : binding.OriginalOwnerKind;
            int newOwnerId = ownerId != 0 ? Math.Abs(ownerId) : binding.OriginalOwnerId;
            string newBindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                LyricsDocumentPolicy.SourceDatabase, newOwnerKind, newOwnerId, newSourceHash, newLocatorHash, newOriginalHash);
            effectiveBinding = binding with
            {
                OriginalBindingKey = newBindingKey,
                OriginalSource = LyricsDocumentPolicy.SourceDatabase,
                OriginalOwnerKind = newOwnerKind,
                OriginalOwnerId = newOwnerId,
                OriginalRevision = binding.OriginalRevision + 1,
                OriginalHash = newOriginalHash,
                SourceHash = newSourceHash,
                LocatorHash = newLocatorHash,
                ExpectedTranslationRevision = 0
            };
            // 原词改写重绑时，若新绑定键与旧行相同则不阻断，否则允许新建或更新目标绑定。
            expectedTransRev = null;
        }
        return new(new LyricsFieldChanges(origChanged, nativeTransChanged, langTransChanged, pronChanged, explicitClear),
            clearLang, normLang, effectiveBinding, expectedTransRev);
    }

    internal static LyricsDocument BuildSaveDocument(
        LyricsParser parser,
        LyricsDocument persisted,
        DraftChangePlan plan,
        string original,
        string translation,
        string pronunciation,
        EditorPronunciationOrigin basePronunciationSource,
        CancellationToken token = default)
    {
        if (!plan.Changes.MutatesOriginalDocument) return persisted;
        // 仅当原生译文确实被编辑时才写入原生译文列，避免修改发音时将 CLI/侧车/缓存译文污染进共享文档。
        string? nativeTrans = plan.Changes.NativeTranslationChanged
            ? translation
            : persisted.TranslationLrc;
        string? pronToSave = basePronunciationSource == EditorPronunciationOrigin.LocalGenerated && !plan.Changes.PronunciationChanged
            ? persisted.PronunciationLrc
            : plan.Changes.PronunciationChanged
                ? pronunciation
                : persisted.PronunciationLrc;
        return parser.Import(original, nativeTrans, token: token, pronunciation: pronToSave);
    }

    internal static LyricsDocument PrepareDisplay(
        LyricsParser parser, LyricsDocument document, bool autoSeparateMixed, string systemLanguage, CancellationToken token) =>
        autoSeparateMixed
            ? parser.SeparateMixedTranslation(document, systemLanguage, token)
            : document;

    private static List<LyricsTranslationRecord> PrioritizePreferredLanguage(List<LyricsTranslationRecord> rows, string preferred)
    {
        if (rows.Count <= 1) return rows;
        var ordered = new List<LyricsTranslationRecord>(rows.Count);
        foreach (var row in rows)
            if (string.Equals(row.LanguageKey, preferred, StringComparison.Ordinal)) ordered.Add(row);
        foreach (var row in rows)
            if (!string.Equals(row.LanguageKey, preferred, StringComparison.Ordinal)) ordered.Add(row);
        return ordered;
    }

    private static async Task<(bool Matched, LyricsDocument Baseline, EditorTranslationOrigin BaseSource,
        string? BaseLanguage, string? UnmatchedCliLanguage, ResolvedTranslationBinding? Binding)>
        ApplySidecarTranslationAsync(
            Music music, MusicDatabaseService database, LyricsParser parser, LocalSidecarReadResult sidecar,
            string preferredTargetLanguage, bool autoSeparateMixed, string systemLanguage, CancellationToken token)
    {
        LyricsDocument baseline = sidecar.Document;
        EditorTranslationOrigin baseSource = string.IsNullOrWhiteSpace(baseline.TranslationLrc)
            ? EditorTranslationOrigin.None : EditorTranslationOrigin.LocalFile;
        string? baseLanguage = null;
        string? unmatchedCliLanguage = null;
        ResolvedTranslationBinding? resolvedBinding = null;

        string preferred = LyricsDocumentPolicy.CanonicalLanguage(preferredTargetLanguage);
        string sourceHash = sidecar.OriginalByteHash;
        // 与播放端（LyricsRefreshService）和 CLI（LyricTasks）统一使用导入前原文哈希。
        string locatorHash = Convert.ToHexString(sidecar.OriginalContentHash);
        var display = PrepareDisplay(parser, sidecar.Document, autoSeparateMixed, systemLanguage, token);
        double durationMs = music.Duration.TotalMilliseconds;

        var rows = PrioritizePreferredLanguage(
            await database.Lyrics.GetTranslationsAsync(music.Id, token).ConfigureAwait(false), preferred);

        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.OriginalSource != LyricsDocumentPolicy.SourceFile) continue;
            if (!string.Equals(sourceHash, row.SourceHash, StringComparison.Ordinal) ||
                !string.Equals(locatorHash, row.LocatorHash, StringComparison.Ordinal))
            {
                if (row.Suppressed == 0) unmatchedCliLanguage ??= row.LanguageKey;
                continue;
            }
            var prepared = LyricsTranslationPipeline.Prepare(parser, display, durationMs, row.LanguageKey, false, token);
            if (prepared?.OriginalHash != row.OriginalHash)
            {
                if (row.Suppressed == 0) unmatchedCliLanguage ??= row.LanguageKey;
                continue;
            }
            string? text = row.Suppressed != 0 ? null : row.TranslationLrc;
            if (row.Suppressed == 0 && row.StorageKind == LyricsDocumentPolicy.StorageFile)
                text = await TryReadVerifiedTranslatedFileAsync(music, parser, row, display, token).ConfigureAwait(false);
            if (row.Suppressed != 0)
            {
                baseline = sidecar.Document with { TranslationLrc = null };
                resolvedBinding = new(row.LanguageKey, row.OriginalBindingKey, row.OriginalSource, row.OriginalOwnerKind,
                    row.OriginalOwnerId, 0, row.OriginalHash, row.SourceHash, row.LocatorHash, null, true, true, row.Provenance,
                    true, sidecar.Document, row.Revision);
                return (true, baseline, EditorTranslationOrigin.None, row.LanguageKey, null, resolvedBinding);
            }
            if (!string.IsNullOrWhiteSpace(text) && (string.IsNullOrWhiteSpace(baseline.TranslationLrc) || row.Override != 0))
            {
                baseline = sidecar.Document with { TranslationLrc = text };
                baseSource = row.Provenance == LyricsDocumentPolicy.AutomationKind
                    ? EditorTranslationOrigin.Cli
                    : EditorTranslationOrigin.Database;
                resolvedBinding = new(row.LanguageKey, row.OriginalBindingKey, row.OriginalSource, row.OriginalOwnerKind,
                    row.OriginalOwnerId, 0, row.OriginalHash, row.SourceHash, row.LocatorHash, text, false, row.Override != 0, row.Provenance,
                    true, sidecar.Document, row.Revision);
                return (true, baseline, baseSource, row.LanguageKey, null, resolvedBinding);
            }
        }

        var defaultPrepared = LyricsTranslationPipeline.Prepare(parser, display, durationMs, preferred, false, token);
        if (defaultPrepared is not null)
        {
            string bindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                LyricsDocumentPolicy.SourceFile, LyricsDocumentPolicy.OwnerFile, music.Id,
                sourceHash, locatorHash, defaultPrepared.OriginalHash);
            resolvedBinding = new(preferred, bindingKey, LyricsDocumentPolicy.SourceFile, LyricsDocumentPolicy.OwnerFile,
                music.Id, 0, defaultPrepared.OriginalHash, sourceHash, locatorHash, null, false, false, LyricsDocumentPolicy.UserKind,
                true, sidecar.Document, 0);
        }
        return (false, baseline, baseSource, baseLanguage, unmatchedCliLanguage, resolvedBinding);
    }

    private static EditorOriginalOrigin MapOriginalSource(LyricsSnapshot snapshot, LyricsSemanticState state) => state switch
    {
        LyricsSemanticState.Instrumental => EditorOriginalOrigin.Instrumental,
        LyricsSemanticState.Cleared => EditorOriginalOrigin.Cleared,
        LyricsSemanticState.Present => snapshot.SourceKind == LyricsSnapshot.AutomaticOnlineKind
            ? EditorOriginalOrigin.OnlineCache
            : snapshot.SourceKind == LyricsSnapshot.FeiNiuKind
                ? EditorOriginalOrigin.FeiNiuCache
                : snapshot.SourceKind == LyricsDocumentPolicy.AutomationKind
                    ? EditorOriginalOrigin.Cli
                    : snapshot.SourceKind == "Embedded"
                        ? EditorOriginalOrigin.Embedded
                        : EditorOriginalOrigin.Database,
        _ => EditorOriginalOrigin.None
    };

    private static EditorPronunciationOrigin MapPronunciationSource(LyricsSnapshot snapshot, string? pronunciationLrc)
    {
        if (string.IsNullOrWhiteSpace(pronunciationLrc)) return EditorPronunciationOrigin.None;
        return snapshot.SourceKind == LyricsSnapshot.AutomaticOnlineKind
            ? EditorPronunciationOrigin.OnlineCache
            : snapshot.SourceKind == LyricsSnapshot.FeiNiuKind
                ? EditorPronunciationOrigin.FeiNiuCache
                : snapshot.SourceKind == LyricsDocumentPolicy.AutomationKind
                    ? EditorPronunciationOrigin.Cli
                    : snapshot.SourceKind == "Embedded"
                        ? EditorPronunciationOrigin.Embedded
                        : EditorPronunciationOrigin.Database;
    }

    private static async Task<(LyricsDocument Baseline, LyricsDocument LlmLookupDoc, EditorOriginalOrigin OrigSource,
        EditorTranslationOrigin BaseSource, EditorPronunciationOrigin PronSource,
        string? BaseLanguage, bool HasVersionTranslation, string? UnmatchedCliLanguage, ResolvedTranslationBinding? Binding)>
        ApplyAcceptedTranslationAsync(
            Music music, MusicDatabaseService database, LyricsParser parser, LyricsSnapshot snapshot,
            string preferredTargetLanguage, string localFormatOrder, bool autoSeparateMixed, string systemLanguage,
            CancellationToken token)
    {
        LyricsDocument persisted = snapshot.Document;
        LyricsDocument baseline = persisted;
        LyricsDocument llmLookupDoc = persisted;
        var state = LyricsDocumentPolicy.Classify(snapshot);
        EditorOriginalOrigin origSource = MapOriginalSource(snapshot, state);
        EditorPronunciationOrigin pronSource = MapPronunciationSource(snapshot, persisted.PronunciationLrc);
        EditorTranslationOrigin baseSource = string.IsNullOrWhiteSpace(persisted.TranslationLrc)
            ? EditorTranslationOrigin.None
            : snapshot.SourceKind == LyricsSnapshot.FeiNiuKind
                ? EditorTranslationOrigin.FeiNiuCache
                : snapshot.IsAutomaticCache
                    ? EditorTranslationOrigin.OnlineCache
                    : snapshot.SourceKind == LyricsDocumentPolicy.AutomationKind
                        ? EditorTranslationOrigin.Cli
                        : snapshot.SourceKind == "Embedded"
                            ? EditorTranslationOrigin.Embedded
                            : EditorTranslationOrigin.Database;
        string? baseLanguage = null;
        bool hasVersionTranslation = false;
        string? unmatchedCliLanguage = null;
        ResolvedTranslationBinding? resolvedBinding = null;

        if (music.IsRemote || music.Id <= 0)
            return (baseline, llmLookupDoc, origSource, baseSource, pronSource, baseLanguage, hasVersionTranslation, unmatchedCliLanguage, resolvedBinding);

        string preferred = LyricsDocumentPolicy.CanonicalLanguage(preferredTargetLanguage);
        bool hasDbOriginal = state == LyricsSemanticState.Present && parser.HasLyrics(snapshot.Document, token);
        double durationMs = music.Duration.TotalMilliseconds;
        LyricsDocument? cachedDbDisplayDoc = null;

        var rows = PrioritizePreferredLanguage(
            await database.Lyrics.GetTranslationsAsync(music.Id, token).ConfigureAwait(false), preferred);

        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.OriginalSource == LyricsDocumentPolicy.SourceDatabase && hasDbOriginal)
            {
                int expectedOwnerId = row.OriginalOwnerKind == LyricsDocumentPolicy.OwnerVersion ? -row.OriginalOwnerId : row.OriginalOwnerId;
                if (snapshot.OwnerId != expectedOwnerId) continue;
                string sourceHash = LyricsDocumentPolicy.Digest(snapshot.Document.Original.Content);
                string locatorHash = LyricsDocumentPolicy.DatabaseLocatorHash(snapshot.SourceKind, snapshot.SourceKey);
                if (sourceHash != row.SourceHash || locatorHash != row.LocatorHash) continue;
                cachedDbDisplayDoc ??= PrepareDisplay(parser, snapshot.Document, autoSeparateMixed, systemLanguage, token);
                var prepared = LyricsTranslationPipeline.Prepare(parser, cachedDbDisplayDoc, durationMs, row.LanguageKey, false, token);
                if (prepared?.OriginalHash != row.OriginalHash) continue;
                string bindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                    row.OriginalSource, row.OriginalOwnerKind, row.OriginalOwnerId, sourceHash, locatorHash, prepared.OriginalHash);
                if (bindingKey != row.OriginalBindingKey) continue;

                string? text = row.Suppressed != 0 ? null : row.TranslationLrc;
                if (row.Suppressed == 0 && row.StorageKind == LyricsDocumentPolicy.StorageFile)
                    text = await TryReadVerifiedTranslatedFileAsync(music, parser, row, cachedDbDisplayDoc, token).ConfigureAwait(false);
                if (row.Suppressed != 0)
                {
                    baseline = baseline with { TranslationLrc = null };
                    baseSource = EditorTranslationOrigin.None;
                    baseLanguage = row.LanguageKey;
                    hasVersionTranslation = true;
                    resolvedBinding = new(row.LanguageKey, bindingKey, row.OriginalSource, row.OriginalOwnerKind, row.OriginalOwnerId,
                        snapshot.Revision, prepared.OriginalHash, sourceHash, locatorHash, null, true, true, row.Provenance,
                        ExpectedTranslationRevision: row.Revision);
                    break;
                }
                if (!string.IsNullOrWhiteSpace(text) && (string.IsNullOrWhiteSpace(baseline.TranslationLrc) || row.Override != 0))
                {
                    baseline = baseline with { TranslationLrc = text };
                    baseSource = row.Provenance == LyricsDocumentPolicy.AutomationKind
                        ? EditorTranslationOrigin.Cli
                        : EditorTranslationOrigin.Database;
                    baseLanguage = row.LanguageKey;
                    hasVersionTranslation = true;
                    resolvedBinding = new(row.LanguageKey, bindingKey, row.OriginalSource, row.OriginalOwnerKind, row.OriginalOwnerId,
                        snapshot.Revision, prepared.OriginalHash, sourceHash, locatorHash, text, false, row.Override != 0, row.Provenance,
                        ExpectedTranslationRevision: row.Revision);
                    break;
                }
            }
            else if (row.OriginalSource == LyricsDocumentPolicy.SourceFile && !hasDbOriginal)
            {
                var sidecarDoc = await TryReadMatchingSidecarOriginalAsync(
                    music, parser, row, localFormatOrder, autoSeparateMixed, systemLanguage, token).ConfigureAwait(false);
                if (sidecarDoc is null)
                {
                    if (row.Suppressed == 0) unmatchedCliLanguage ??= row.LanguageKey;
                    continue;
                }
                var display = PrepareDisplay(parser, sidecarDoc, autoSeparateMixed, systemLanguage, token);
                string? text = row.Suppressed != 0 ? null : row.TranslationLrc;
                if (row.Suppressed == 0 && row.StorageKind == LyricsDocumentPolicy.StorageFile)
                    text = await TryReadVerifiedTranslatedFileAsync(music, parser, row, display, token).ConfigureAwait(false);
                if (row.Suppressed != 0)
                {
                    baseline = sidecarDoc with { TranslationLrc = null };
                    llmLookupDoc = sidecarDoc;
                    baseSource = EditorTranslationOrigin.None;
                    baseLanguage = row.LanguageKey;
                    hasVersionTranslation = true;
                    resolvedBinding = new(row.LanguageKey, row.OriginalBindingKey, row.OriginalSource, row.OriginalOwnerKind, row.OriginalOwnerId,
                        0, row.OriginalHash, row.SourceHash, row.LocatorHash, null, true, true, row.Provenance, true, sidecarDoc, row.Revision);
                    break;
                }
                if (!string.IsNullOrWhiteSpace(text))
                {
                    baseline = sidecarDoc with { TranslationLrc = text };
                    llmLookupDoc = sidecarDoc;
                    baseSource = row.Provenance == LyricsDocumentPolicy.AutomationKind
                        ? EditorTranslationOrigin.Cli
                        : EditorTranslationOrigin.Database;
                    baseLanguage = row.LanguageKey;
                    hasVersionTranslation = true;
                    resolvedBinding = new(row.LanguageKey, row.OriginalBindingKey, row.OriginalSource, row.OriginalOwnerKind, row.OriginalOwnerId,
                        0, row.OriginalHash, row.SourceHash, row.LocatorHash, text, false, row.Override != 0, row.Provenance, true, sidecarDoc, row.Revision);
                    break;
                }
            }
        }
        // 即使尚无任何 LyricsTranslation 行，仍须为数据库原词构造默认绑定，避免编辑 LLM 缓存译文时误写 SongLyrics。
        if (resolvedBinding is null && hasDbOriginal)
        {
            string sourceHash = LyricsDocumentPolicy.Digest(snapshot.Document.Original.Content);
            string locatorHash = LyricsDocumentPolicy.DatabaseLocatorHash(snapshot.SourceKind, snapshot.SourceKey);
            cachedDbDisplayDoc ??= PrepareDisplay(parser, snapshot.Document, autoSeparateMixed, systemLanguage, token);
            var prepared = LyricsTranslationPipeline.Prepare(parser, cachedDbDisplayDoc, durationMs, preferred, false, token);
            if (prepared is not null)
            {
                string origOwnerKind = snapshot.OwnerId < 0 ? LyricsDocumentPolicy.OwnerVersion : LyricsDocumentPolicy.OwnerSong;
                int origOwnerId = Math.Abs(snapshot.OwnerId);
                string bindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                    LyricsDocumentPolicy.SourceDatabase, origOwnerKind, origOwnerId, sourceHash, locatorHash, prepared.OriginalHash);
                resolvedBinding = new(preferred, bindingKey, LyricsDocumentPolicy.SourceDatabase, origOwnerKind, origOwnerId,
                    snapshot.Revision, prepared.OriginalHash, sourceHash, locatorHash, null, false, false, LyricsDocumentPolicy.UserKind,
                    ExpectedTranslationRevision: 0);
            }
        }
        return (baseline, llmLookupDoc, origSource, baseSource, pronSource, baseLanguage, hasVersionTranslation, unmatchedCliLanguage, resolvedBinding);
    }

    private static async Task<string?> TryReadVerifiedTranslatedFileAsync(
        Music music, LyricsParser parser, LyricsTranslationRecord row, LyricsDocument display, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(row.TranslationPathHash) || string.IsNullOrWhiteSpace(row.TranslationFileHash) ||
            string.IsNullOrWhiteSpace(music.Path)) return null;
        string path = LyricsDocumentPolicy.SidecarTranslatedLrcPath(music.Path);
        if (!string.Equals(LyricsDocumentPolicy.CanonicalPathHash(path), row.TranslationPathHash, StringComparison.Ordinal) ||
            !File.Exists(path)) return null;
        try
        {
            var (content, byteHash) = await LyricsFilePolicy.ReadSourceAsync(path, token).ConfigureAwait(false);
            if (!string.Equals(byteHash, row.TranslationFileHash, StringComparison.Ordinal)) return null;
            string normalized = parser.NormalizeTranslation(content, token);
            return LyricsParser.IsReadableTranslationLrc(normalized, token) && parser.CanAlignTranslation(display, normalized, token)
                ? normalized : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or
            OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private static async Task<LyricsDocument?> TryReadMatchingSidecarOriginalAsync(
        Music music, LyricsParser parser, LyricsTranslationRecord row,
        string localFormatOrder, bool autoSeparateMixed, string systemLanguage, CancellationToken token)
    {
        string basePath = LyricsFilePolicy.SidecarBase(music);
        if (string.IsNullOrWhiteSpace(basePath)) return null;
        double durationMs = music.Duration.TotalMilliseconds;
        foreach (string ext in LyricsFilePolicy.Extensions(localFormatOrder))
        {
            token.ThrowIfCancellationRequested();
            string file = Path.ChangeExtension(basePath, ext);
            if (!File.Exists(file)) continue;
            try
            {
                var (content, byteHash) = await LyricsFilePolicy.ReadSourceAsync(file, token).ConfigureAwait(false);
                if (!string.Equals(byteHash, row.SourceHash, StringComparison.Ordinal)) continue;
                if (!string.Equals(LyricsDocumentPolicy.FileLocatorHash(content), row.LocatorHash, StringComparison.Ordinal)) continue;
                var document = parser.Import(content, token: token, preferredLanguage: systemLanguage);
                if (!parser.HasLyrics(document, token)) continue;
                var display = PrepareDisplay(parser, document, autoSeparateMixed, systemLanguage, token);
                var prepared = LyricsTranslationPipeline.Prepare(parser, display, durationMs, row.LanguageKey, false, token);
                if (prepared?.OriginalHash == row.OriginalHash) return document;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or
                OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException or System.Xml.XmlException) { }
        }
        return null;
    }

    private static async Task<(LyricsDocument Baseline, EditorTranslationOrigin BaseSource, string? BaseLanguage)>
        ApplyLlmCacheOverlayAsync(
            LyricsParser parser, LyricsDocument baseline, LyricsDocument llmLookupDoc,
            EditorTranslationOrigin baseSource, string? baseLanguage,
            Func<LyricsDocument, CancellationToken, Task<(string? TranslationLrc, string? TargetLanguage, bool IsManualOverride)>>? lookupLlmCache,
            CancellationToken token, bool suppressed = false)
    {
        if (lookupLlmCache is null || !parser.HasLyrics(llmLookupDoc, token))
            return (baseline, baseSource, baseLanguage);
        (string? cachedLrc, string? cachedLang, bool isManualOverride) =
            await lookupLlmCache(llmLookupDoc, token).ConfigureAwait(false);
        bool hasAuthoritative = !string.IsNullOrWhiteSpace(baseline.TranslationLrc);
        if (!string.IsNullOrWhiteSpace(cachedLrc) && (isManualOverride || (!hasAuthoritative && !suppressed)))
        {
            baseline = baseline with { TranslationLrc = cachedLrc };
            baseSource = EditorTranslationOrigin.LlmCache;
            baseLanguage = cachedLang;
        }
        return (baseline, baseSource, baseLanguage);
    }

    private static async Task<(LyricsDocument Baseline, EditorPronunciationOrigin Source)> ApplyLocalPronunciationPreviewAsync(
        LyricsParser parser, LyricsDocument baseline, EditorPronunciationOrigin source,
        double durationMs, bool pronunciationEnabled,
        Func<LyricsDocument, double, CancellationToken, Task<string?>>? generatePronunciation,
        CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(baseline.PronunciationLrc) || generatePronunciation is null ||
            !pronunciationEnabled || !parser.HasLyrics(baseline, token))
            return (baseline, source);
        if (!LyricsLanguagePolicy.IsEnabledForDocument(baseline))
            return (baseline, source);
        try
        {
            string? generated = await generatePronunciation(baseline, durationMs, token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(generated))
                return (baseline with { PronunciationLrc = generated }, EditorPronunciationOrigin.LocalGenerated);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { }
        return (baseline, source);
    }

    // WinUI TextBox can write back a different CR/LF encoding for the same lyric lines.
    internal static bool TextEquals(string left, string right)
    {
        if (left == right) return true;
        var leftText = left.AsSpan();
        var rightText = right.AsSpan();
        while (true)
        {
            int lineEnd = leftText.IndexOfAny('\r', '\n');
            if (lineEnd != rightText.IndexOfAny('\r', '\n')) return false;
            if (lineEnd < 0) return leftText.SequenceEqual(rightText);
            if (!leftText[..lineEnd].SequenceEqual(rightText[..lineEnd])) return false;
            leftText = leftText[(leftText.Length > lineEnd + 1 && leftText[lineEnd] == '\r' && leftText[lineEnd + 1] == '\n' ? lineEnd + 2 : lineEnd + 1)..];
            rightText = rightText[(rightText.Length > lineEnd + 1 && rightText[lineEnd] == '\r' && rightText[lineEnd + 1] == '\n' ? lineEnd + 2 : lineEnd + 1)..];
        }
    }
}
