using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services.Llm;

public readonly record struct LlmCacheStats(int EntryCount, long TotalBytes);

internal enum LlmCacheWriteResult { Stored, Rejected, Unavailable, TooLarge }

public sealed class LlmTranslationCache
{
    private const int SoftMaxEntries = 2000;
    private const int PruneTriggerEntries = 2200;
    private const int MaxFileBytes = 4 * LyricsParser.MaxContentLength;
    // 本地 JSON 文件不嵌入 HTML。保留普通非 ASCII 文本的 UTF-8 表示，避免每个汉字被转义为六个字节。
    private static readonly LlmCacheJsonContext FileJson = new(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    private readonly Func<string> _directoryProvider;
    private readonly Lock _gate = new();
    private long _manualRevision;
    internal long ManualRevision => Volatile.Read(ref _manualRevision);

    public LlmTranslationCache(Func<string>? directoryProvider = null)
    {
        _directoryProvider = directoryProvider ?? GetDefaultDirectory;
    }

    internal static string NormalizeTargetLanguageKey(string? targetLanguage)
        => (targetLanguage ?? string.Empty).Trim().ToLowerInvariant();

    internal LlmTranslationCacheEntry? TryGet(string originalHash, string targetLanguage, bool manualOnly = false)
    {
        if (string.IsNullOrWhiteSpace(originalHash) || string.IsNullOrWhiteSpace(targetLanguage))
            return null;

        lock (_gate)
        {
            string? file = null;
            try
            {
                file = GetFilePath(originalHash, targetLanguage);
                if (!File.Exists(file)) return null;
                using var stream = File.OpenRead(file);
                if (stream.Length <= 0 || stream.Length > MaxFileBytes) return null;
                LlmTranslationCacheEntry? entry;
                if (manualOnly)
                {
                    // 有独立译轨时只接受显式覆盖，避免反序列化整首不会展示的自动译文。
                    using var json = JsonDocument.Parse(stream);
                    var root = json.RootElement;
                    if (root.ValueKind != JsonValueKind.Object ||
                        !root.TryGetProperty(nameof(LlmTranslationCacheEntry.IsManualOverride), out var flag) ||
                        flag.ValueKind != JsonValueKind.True) return null;
                    entry = root.Deserialize(FileJson.LlmTranslationCacheEntry);
                }
                else
                    entry = JsonSerializer.Deserialize(stream, FileJson.LlmTranslationCacheEntry);
                if (entry is null || entry.SchemaVersion != 1 ||
                    !string.Equals(entry.OriginalHash, originalHash, StringComparison.Ordinal) ||
                    !string.Equals(NormalizeTargetLanguageKey(entry.TargetLanguage), NormalizeTargetLanguageKey(targetLanguage), StringComparison.Ordinal) ||
                    !LyricsParser.IsReadableTranslationLrc(entry.TranslationLrc))
                {
                    return null;
                }
                return entry;
            }
            catch (JsonException)
            {
                if (file is not null) TryDeleteFile(file);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }
    }

    private static string TranslationHash(string? translation) =>
        string.IsNullOrWhiteSpace(translation) ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(translation)));

    internal static bool MatchesSource(LlmTranslationCacheEntry entry, string? translation) =>
        !entry.IsManualOverride || entry.OverrideSourceHash is null ||
        entry.OverrideSourceHash == TranslationHash(translation);

    internal void RemoveLegacyOverride(string originalHash, string targetLanguage)
    {
        lock (_gate)
        {
            if (TryGet(originalHash, targetLanguage) is { IsManualOverride: true, OverrideSourceHash: null })
                Remove(originalHash, targetLanguage);
        }
    }

    internal bool Save(string originalHash, string targetLanguage, string model, string translationLrc,
        bool isManualOverride = false, string? sourceTranslation = null, CancellationToken token = default)
        => Write(originalHash, targetLanguage, model, translationLrc, isManualOverride, sourceTranslation, token) == LlmCacheWriteResult.Stored;

    // 自动任务需要区分被手动覆盖和暂时无法落盘，手动任务只在落盘后报告成功。
    internal LlmCacheWriteResult Write(string originalHash, string targetLanguage, string model, string translationLrc,
        bool isManualOverride = false, string? sourceTranslation = null, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(originalHash) ||
            string.IsNullOrWhiteSpace(targetLanguage) ||
            string.IsNullOrWhiteSpace(translationLrc) || translationLrc.Length > LyricsParser.MaxContentLength)
            return LlmCacheWriteResult.Rejected;

        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (!isManualOverride && TryGet(originalHash, targetLanguage) is { IsManualOverride: true } manual &&
                MatchesSource(manual, sourceTranslation)) return LlmCacheWriteResult.Rejected;
            string? temporary = null;
            try
            {
                string directory = _directoryProvider();
                Directory.CreateDirectory(directory);
                string target = GetFilePath(directory, originalHash, targetLanguage);
                temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var entry = new LlmTranslationCacheEntry
                {
                    SchemaVersion = 1,
                    OriginalHash = originalHash,
                    TargetLanguage = targetLanguage.Trim(),
                    Model = model?.Trim() ?? string.Empty,
                    TranslationLrc = translationLrc,
                    IsManualOverride = isManualOverride,
                    OverrideSourceHash = isManualOverride && sourceTranslation is not null ? TranslationHash(sourceTranslation) : null,
                    CachedAtUtc = DateTime.UtcNow
                };
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(entry, FileJson.LlmTranslationCacheEntry);
                if (json.Length > MaxFileBytes) return LlmCacheWriteResult.TooLarge;
                File.WriteAllBytes(temporary, json);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, target, overwrite: true);
                temporary = null;
                if (isManualOverride) Interlocked.Increment(ref _manualRevision);
                PruneIfNeededLocked(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            {
                return LlmCacheWriteResult.Unavailable;
            }
            finally
            {
                if (temporary is not null) TryDeleteFile(temporary);
            }
            return LlmCacheWriteResult.Stored;
        }
    }

    internal bool Remove(string originalHash, string targetLanguage)
    {
        if (string.IsNullOrWhiteSpace(originalHash) || string.IsNullOrWhiteSpace(targetLanguage))
            return false;
        lock (_gate)
        {
            try
            {
                string file = GetFilePath(originalHash, targetLanguage);
                if (!File.Exists(file)) return false;
                TryDeleteFile(file);
                return !File.Exists(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            try
            {
                string directory = _directoryProvider();
                if (!Directory.Exists(directory)) return;
                foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
                    TryDeleteFile(file);
                foreach (string temp in Directory.EnumerateFiles(directory, "*.tmp"))
                    TryDeleteFile(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException) { }
        }
    }

    public LlmCacheStats GetStats()
    {
        lock (_gate)
        {
            int count = 0;
            long bytes = 0;
            try
            {
                string directory = _directoryProvider();
                if (!Directory.Exists(directory)) return new(0, 0);
                foreach (var info in new DirectoryInfo(directory).EnumerateFiles("*.json"))
                {
                    count++;
                    bytes += info.Length;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathTooLongException) { }
            return new(count, bytes);
        }
    }

    private string GetFilePath(string originalHash, string targetLanguage)
        => GetFilePath(_directoryProvider(), originalHash, targetLanguage);

    private static string GetFilePath(string directory, string originalHash, string targetLanguage)
    {
        string key = $"{originalHash}|{NormalizeTargetLanguageKey(targetLanguage)}";
        string hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(directory, hex + ".json");
    }

    private static void PruneIfNeededLocked(string directory)
    {
        try
        {
            var files = new DirectoryInfo(directory).GetFiles("*.json");
            if (files.Length <= PruneTriggerEntries) return;
            Array.Sort(files, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            int removeCount = files.Length - SoftMaxEntries;
            for (int i = 0; i < removeCount; i++)
                TryDeleteFile(files[i].FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string GetDefaultDirectory()
    {
        try
        {
            return Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "LlmTranslationCache");
        }
        catch
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OriginalSoundPlayer", "LlmTranslationCache");
        }
    }
}
