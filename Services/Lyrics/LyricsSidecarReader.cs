using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Lyrics;

/// <summary>Result of reading same-directory lyrics sidecar files for a local audio track.</summary>
public sealed record LocalSidecarReadResult(
    LyricsDocument Document,
    string OriginalFilePath,
    byte[] OriginalContentHash,
    string OriginalByteHash,
    string? TranslationFilePath,
    string? PronunciationFilePath);

/// <summary>Shared reader for same-directory lyrics, translation, and pronunciation sidecar files.</summary>
public static class LyricsSidecarReader
{
    internal static byte[] ComputeContentHash(string content)
        => SHA256.HashData(MemoryMarshal.AsBytes(content.AsSpan()));

    public static async Task<LocalSidecarReadResult?> ReadAsync(
        string? audioPath,
        LyricsParser parser,
        CancellationToken token,
        string? formatOrder = null,
        string? systemLanguage = null,
        ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(audioPath)) return null;
        string? folder = Path.GetDirectoryName(audioPath);
        if (folder is null) return null;
        string order = LyricsFilePolicy.NormalizeOrder(formatOrder ?? AppSettings.LocalLyricsFormatOrder);
        string stem = Path.GetFileNameWithoutExtension(audioPath);
        string language = systemLanguage ?? AppData.SystemLanguage;

        foreach (string ext in LyricsFilePolicy.Extensions(order))
        {
            token.ThrowIfCancellationRequested();
            string file = Path.ChangeExtension(audioPath, ext);
            if (!File.Exists(file)) continue;
            try
            {
                var (content, byteHash) = await LyricsFilePolicy.ReadSourceAsync(file, token).ConfigureAwait(false);
                var document = TryImport(parser, content, null, token, language, logger);
                if (document is null) continue;

                string? translationFilePath = null;
                foreach (string name in LyricsFilePolicy.TranslationNames(stem, ext, order))
                {
                    token.ThrowIfCancellationRequested();
                    string translationFile = Path.Combine(folder, name);
                    if (!File.Exists(translationFile)) continue;
                    try
                    {
                        string translation = await LyricsFilePolicy.ReadAsync(translationFile, token).ConfigureAwait(false);
                        string normalized = parser.NormalizeTranslation(translation, token);
                        if (string.IsNullOrWhiteSpace(normalized)) continue;
                        document = document with { TranslationLrc = normalized };
                        translationFilePath = translationFile;
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or XmlException or OverflowException or RegexMatchTimeoutException)
                    {
                        logger?.LogWarning(ex, "Could not read translation: {Path}", translationFile);
                    }
                }

                string? pronunciationFilePath = null;
                foreach (string name in LyricsFilePolicy.PronunciationNames(stem, ext, order))
                {
                    token.ThrowIfCancellationRequested();
                    string pronunciationFile = Path.Combine(folder, name);
                    if (!File.Exists(pronunciationFile)) continue;
                    try
                    {
                        string pronunciation = await LyricsFilePolicy.ReadAsync(pronunciationFile, token).ConfigureAwait(false);
                        string normalized = parser.NormalizeTranslation(pronunciation, token);
                        if (string.IsNullOrWhiteSpace(normalized)) continue;
                        document = document with { PronunciationLrc = normalized };
                        pronunciationFilePath = pronunciationFile;
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or XmlException or OverflowException or RegexMatchTimeoutException)
                    {
                        logger?.LogWarning(ex, "Could not read pronunciation: {Path}", pronunciationFile);
                    }
                }

                return new LocalSidecarReadResult(
                    document,
                    file,
                    ComputeContentHash(content),
                    byteHash,
                    translationFilePath,
                    pronunciationFilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or XmlException or OverflowException or RegexMatchTimeoutException)
            {
                logger?.LogWarning(ex, "Could not read lyrics: {Path}", file);
            }
        }
        return null;
    }

    internal static LyricsDocument? TryImport(
        LyricsParser parser,
        string original,
        string? translation,
        CancellationToken token,
        string? systemLanguage = null,
        ILogger? logger = null)
    {
        try
        {
            var document = parser.Import(original, translation, token, systemLanguage ?? AppData.SystemLanguage);
            return parser.HasLyrics(document, token) ? document : null;
        }
        catch (Exception ex) when (ex is FormatException or XmlException or OverflowException or RegexMatchTimeoutException)
        {
            logger?.LogWarning(ex, "Invalid lyrics input or embedded translation");
            var raw = new LyricsDocument(new(original, LyricsFormat.Unknown), null);
            return parser.HasLyrics(raw, token) ? parser.Import(original, token: token, extractEmbeddedTranslation: false) : null;
        }
    }
}
