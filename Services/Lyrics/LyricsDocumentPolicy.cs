using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Lyrics;

/// <summary>歌词原始文档的统一语义状态（播放器、编辑器与 CLI 共用）。</summary>
public enum LyricsSemanticState
{
    Missing,
    Cleared,
    Instrumental,
    Present,
    Unsupported,
    Unavailable
}

/// <summary>编辑器提交的字段级变更意图，避免仅修改译文时重写原文文档。</summary>
public readonly record struct LyricsFieldChanges(
    bool OriginalChanged,
    bool NativeTranslationChanged,
    bool LanguageTranslationChanged,
    bool PronunciationChanged,
    bool ExplicitClear = false,
    bool ExplicitInstrumental = false)
{
    public bool AnyChanged => OriginalChanged || NativeTranslationChanged || LanguageTranslationChanged ||
        PronunciationChanged || ExplicitClear || ExplicitInstrumental;

    public bool MutatesOriginalDocument => OriginalChanged || NativeTranslationChanged ||
        PronunciationChanged || ExplicitClear || ExplicitInstrumental;
}

/// <summary>无 WinUI/SQLite 依赖的歌词语义判定、语言规范化与绑定键策略。</summary>
public static class LyricsDocumentPolicy
{
    public const string UserKind = "User";
    public const string AutomationKind = "Automation";
    public const string InstrumentalKind = "Instrumental";
    public const string LegacyUnknownKind = "LegacyUnknown";
    public const string VersionOverrideKind = "VersionOverride";

    public const string SourceDatabase = "database";
    public const string SourceFile = "file";
    public const string OwnerSong = "song";
    public const string OwnerVersion = "version";
    public const string OwnerFile = "file";
    public const string StorageDatabase = "database";
    public const string StorageFile = "file";

    public const string KindDbOriginal = "db_orig";
    public const string KindDbTranslation = "db_trans";
    public const string KindFileOriginal = "file_orig";
    public const string KindFileTranslation = "file_trans";

    /// <summary>将持久化行分类为统一的语义状态。</summary>
    public static LyricsSemanticState Classify(string? lyrics, string? sourceKind, string? sourceKey, string? diagnostic = null)
    {
        if (LyricsSnapshot.IsAutomaticSource(sourceKind, sourceKey))
            return LyricsSemanticState.Missing;
        bool empty = string.IsNullOrWhiteSpace(lyrics);
        if (string.Equals(sourceKind, InstrumentalKind, StringComparison.Ordinal) && empty)
            return LyricsSemanticState.Instrumental;
        if (string.Equals(sourceKind, UserKind, StringComparison.Ordinal) && empty)
            return LyricsSemanticState.Cleared;
        if (!empty)
            return LyricsSemanticState.Present;
        if (!string.IsNullOrWhiteSpace(diagnostic))
            return LyricsSemanticState.Unsupported;
        return LyricsSemanticState.Missing;
    }

    public static LyricsSemanticState Classify(LyricsSnapshot? snapshot) =>
        snapshot is null
            ? LyricsSemanticState.Missing
            : Classify(snapshot.Document.Original.Content, snapshot.SourceKind, snapshot.SourceKey, snapshot.Diagnostic);

    /// <summary>判断是否为显式禁止自动联网与覆盖的权威决策（手动清空或纯音乐）。</summary>
    public static bool SuppressesAutomaticLyrics(LyricsSemanticState state) =>
        state is LyricsSemanticState.Cleared or LyricsSemanticState.Instrumental;

    /// <summary>判断是否为对版本合并/保留有意义的原始文档状态。</summary>
    public static bool IsMeaningfulForGrouping(string? lyrics, string? translated, string? pronunciation, string? sourceKind, string? sourceKey) =>
        string.Equals(sourceKind, UserKind, StringComparison.Ordinal) ||
        string.Equals(sourceKind, InstrumentalKind, StringComparison.Ordinal) ||
        !string.IsNullOrWhiteSpace(lyrics) ||
        !string.IsNullOrWhiteSpace(translated) ||
        !string.IsNullOrWhiteSpace(pronunciation);

    /// <summary>统一的目标语言规范键（与既有 CLI/播放行为保持一致）。</summary>
    public static string CanonicalLanguage(string? targetLanguage)
    {
        string trimmed = (targetLanguage ?? string.Empty).Trim();
        if (trimmed.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) || trimmed == "简体中文")
            return "简体中文";
        return trimmed;
    }

    /// <summary>用于大小写不敏感缓存比对的语言键。</summary>
    public static string CacheLanguageKey(string? targetLanguage) =>
        (targetLanguage ?? string.Empty).Trim().ToLowerInvariant();

    public static string Digest(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public static string DigestBytes(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes));

    public static string CanonicalPathHash(string fullPath) =>
        Digest(Path.GetFullPath(fullPath).ToUpperInvariant());

    /// <summary>计算与可变文档 Revision 解耦的译文原词绑定键。</summary>
    public static string ComputeOriginalBindingKey(
        string originalSource,
        string originalOwnerKind,
        int originalOwnerId,
        string sourceHash,
        string locatorHash,
        string originalHash) =>
        Digest($"{originalSource}|{originalOwnerKind}|{originalOwnerId}|{sourceHash}|{locatorHash}|{originalHash}");

    public static string DatabaseLocatorHash(string sourceKind, string sourceKey) =>
        Digest(sourceKind + "\n" + sourceKey);

    public static string FileLocatorHash(string content) =>
        Convert.ToHexString(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(content.AsSpan())));

    public static string DbOriginalSongKey(int songId) => FormattableString.Invariant($"{KindDbOriginal}:s:{songId}");
    public static string DbOriginalVersionKey(int musicId) => FormattableString.Invariant($"{KindDbOriginal}:v:{musicId}");
    public static string DbTranslationKey(int musicId, string canonicalLanguage, string originalBindingKey) =>
        FormattableString.Invariant($"{KindDbTranslation}:{musicId}:{canonicalLanguage}:{originalBindingKey}");
    public static string PhysicalFileKey(string canonicalPathHash) => FormattableString.Invariant($"file:{canonicalPathHash}");

    public static string SidecarLrcPath(string audioPath) => Path.ChangeExtension(audioPath, ".lrc");
    public static string SidecarTranslatedLrcPath(string audioPath) =>
        Path.Combine(Path.GetDirectoryName(audioPath)!, Path.GetFileNameWithoutExtension(audioPath) + "_Translated.lrc");
    public static string SidecarPronunciationLrcPath(string audioPath) =>
        Path.Combine(Path.GetDirectoryName(audioPath)!, Path.GetFileNameWithoutExtension(audioPath) + "_Pronunciation.lrc");
}
