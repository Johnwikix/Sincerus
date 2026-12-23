using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Lyrics;

internal enum TranslationFileStatus { Created, Preserved, Skipped }

public static class LyricsExporter
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>仅新建翻译侧车，保留已有译文及翻译期间的用户编辑。</summary>
    public static async Task<string?> TryCreateTranslationFileIfAbsentAsync(
        string musicPath,
        string translationLrc,
        string? formatOrder,
        CancellationToken token)
    {
        var result = await TryCreateTranslationFileIfAbsentAsync(
            musicPath, translationLrc, formatOrder, token, static () => true).ConfigureAwait(false);
        return result.Path;
    }

    internal static async Task<(TranslationFileStatus Status, string? Path)> TryCreateTranslationFileIfAbsentAsync(
        string musicPath,
        string translationLrc,
        string? formatOrder,
        CancellationToken token,
        Func<bool> canCommit,
        Func<CancellationToken, Task<FileStream?>>? openMatchingSource = null)
    {
        if (string.IsNullOrWhiteSpace(musicPath)) throw new ArgumentException("Music path is required.", nameof(musicPath));
        if (string.IsNullOrWhiteSpace(translationLrc)) throw new ArgumentException("Translation is empty.", nameof(translationLrc));
        // 独立歌词文件的读取限制按字节计，缓存和解析器按字符计。
        if (Encoding.UTF8.GetByteCount(translationLrc) > LyricsParser.MaxContentLength)
            return (TranslationFileStatus.Skipped, null);
        string? folder = Path.GetDirectoryName(musicPath);
        if (folder is null) throw new IOException("The music file has no parent directory.");
        string stem = Path.GetFileNameWithoutExtension(musicPath);
        string target = Path.Combine(folder, stem + "_Translated.lrc");
        string? temporary = null;
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!canCommit()) return (TranslationFileStatus.Skipped, null);
            if (HasTranslation()) return (TranslationFileStatus.Preserved, null);
            temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temporary, translationLrc, new UTF8Encoding(false), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // 仅在最终提交窗口持有原词只读句柄，避免核对通过后被改写或替换。
            using var source = openMatchingSource is null ? null : await openMatchingSource(token).ConfigureAwait(false);
            if (openMatchingSource is not null && source is null) return (TranslationFileStatus.Skipped, null);
            if (!canCommit()) return (TranslationFileStatus.Skipped, null);
            if (HasTranslation()) return (TranslationFileStatus.Preserved, null);
            token.ThrowIfCancellationRequested();
            try
            {
                File.Move(temporary, target, overwrite: false);
            }
            // Windows 的 ERROR_FILE_EXISTS / ERROR_ALREADY_EXISTS。目录同名、无权限等仍报告写入失败。
            catch (IOException ex) when ((ex.HResult & 0xffff) is 80 or 183 && File.Exists(target))
            {
                return (TranslationFileStatus.Preserved, null);
            }
            temporary = null;
            return (TranslationFileStatus.Created, target);

            bool HasTranslation()
            {
                foreach (string name in LyricsFilePolicy.TranslationNames(stem, Path.GetExtension(musicPath), formatOrder ?? LyricsFilePolicy.DefaultOrder))
                    if (File.Exists(Path.Combine(folder, name))) return true;
                return false;
            }
        }
        finally
        {
            Gate.Release();
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public static async Task<string> SaveFilesAsync(string musicPath, LyricsDocument document, CancellationToken token)
    {
        if (document.Original.Format == LyricsFormat.Unknown) throw new FormatException("The original lyrics format cannot be exported.");
        string original = Path.ChangeExtension(musicPath, LyricsFilePolicy.Extension(document.Original.Format));
        string translation = Path.Combine(Path.GetDirectoryName(musicPath)!, Path.GetFileNameWithoutExtension(musicPath) + "_Translated.lrc");
        string pronunciation = Path.Combine(Path.GetDirectoryName(musicPath)!, Path.GetFileNameWithoutExtension(musicPath) + "_Pronunciation.lrc");
        await Gate.WaitAsync(token).ConfigureAwait(false);
        var staged = new List<(string Target, string Temp, string Backup, bool Existed, bool Delete)>();
        var committed = new List<(string Target, string Backup, bool Existed)>();
        try
        {
            foreach (var item in new[] { (Target: original, Content: document.Original.Content),
                (Target: translation, Content: document.TranslationLrc),
                (Target: pronunciation, Content: document.PronunciationLrc) })
            {
                token.ThrowIfCancellationRequested();
                string temporary = item.Item1 + "." + Guid.NewGuid().ToString("N") + ".tmp";
                bool existed = File.Exists(item.Item1);
                string backup = item.Item1 + ".lyrics.bak";
                var entry = (item.Item1, temporary, backup, existed, string.IsNullOrEmpty(item.Item2));
                staged.Add(entry);
                if (!entry.Item5) await File.WriteAllTextAsync(temporary, item.Item2, new UTF8Encoding(false), token).ConfigureAwait(false);
                if (existed) File.Copy(item.Item1, backup, true);
            }
            token.ThrowIfCancellationRequested();
            // Individual files replace atomically; rollback restores the pair if the second replacement fails.
            foreach (var item in staged)
            {
                if (item.Delete) { if (item.Existed) File.Delete(item.Target); }
                else File.Move(item.Temp, item.Target, true);
                committed.Add((item.Target, item.Backup, item.Existed));
            }
            return original;
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            for (int i = committed.Count - 1; i >= 0; i--)
            {
                var item = committed[i];
                try { if (item.Existed) File.Copy(item.Backup, item.Target, true); else File.Delete(item.Target); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { errors.Add(error); }
            }
            if (errors.Count > 1) throw new AggregateException("Lyrics export rollback failed; backups were preserved.", errors);
            throw;
        }
        finally
        {
            foreach (var item in staged)
                try { if (File.Exists(item.Temp)) File.Delete(item.Temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Gate.Release();
        }
    }
}
