using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services.Llm;

internal sealed record LyricsTranslationUniqueLine(int Number, string Text, List<int> LineIndices);

internal sealed record PreparedLyricTranslation(
    string OriginalHash,
    bool SkippedSameLanguage,
    ImmutableArray<ParsedLyricLine> ParsedLines,
    IReadOnlyList<LyricsTranslationUniqueLine> UniqueLines,
    bool ExceedsLineLimit = false);

internal static partial class LyricsTranslationPipeline
{
    internal const int MaxUniqueLinesPerSong = 1000;

    internal static string TranslationHash(string? translation) =>
        string.IsNullOrWhiteSpace(translation) ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(translation)));

    internal static bool MatchesSource(bool manual, string? overrideSourceHash, string? translation) =>
        !manual || overrideSourceHash is null || overrideSourceHash == TranslationHash(translation);

    internal static string ComputeOriginalHash(ImmutableArray<ParsedLyricLine> parsedLines, CancellationToken token = default)
    {
        return HashOriginalLines(Originals(), token, requireTranslatable: false)!;

        IEnumerable<(double StartMs, string Text)> Originals()
        {
            foreach (var line in parsedLines) yield return (line.StartMs, line.Text);
        }
    }

    internal static string? ComputeCacheLookupHash(LyricsParser parser, LyricsDocument document, CancellationToken token)
        => HashOriginalLines(parser.GetOriginalLines(document, token), token, requireTranslatable: true);

    // 沿用旧缓存的 UTF-8 “毫秒|原文\n” 序列。多时间戳共享长原词时，不拼接整首展开文本。
    private static string? HashOriginalLines(IEnumerable<(double StartMs, string Text)> lines, CancellationToken token,
        bool requireTranslatable)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var encoder = Encoding.UTF8.GetEncoder();
        Span<byte> buffer = stackalloc byte[4096];
        bool valid = !requireTranslatable;
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            long ms = Math.Max(0, (long)Math.Round(line.StartMs));
            ms.TryFormat(buffer, out int written);
            buffer[written++] = (byte)'|';
            ReadOnlySpan<char> text = line.Text.AsSpan().Trim();
            valid = valid || HasTranslatableContent(text);
            do
            {
                encoder.Convert(text, buffer[written..^1], flush: true, out int consumed, out int bytes, out bool completed);
                written += bytes;
                if (completed) buffer[written++] = (byte)'\n';
                hash.AppendData(buffer[..written]);
                text = text[consumed..];
                written = 0;
                if (completed) break;
                token.ThrowIfCancellationRequested();
            } while (true);
        }
        return valid ? Convert.ToHexString(hash.GetHashAndReset()) : null;
    }

    internal static PreparedLyricTranslation? Prepare(
        LyricsParser parser,
        LyricsDocument document,
        double durationMs,
        string targetLanguage,
        bool skipSameLanguage,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(document.Original.Content)) return null;
        ImmutableArray<ParsedLyricLine> parsed = parser.Parse(document, durationMs, token);
        if (parsed.IsDefaultOrEmpty) return null;

        string originalHash = ComputeOriginalHash(parsed, token);
        var validLines = new List<(int Index, string Text)>(parsed.Length);
        for (int i = 0; i < parsed.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            string trimmed = parsed[i].Text.Trim();
            if (!HasTranslatableContent(trimmed)) continue;
            validLines.Add((i, trimmed));
        }
        if (validLines.Count == 0) return null;

        if (skipSameLanguage)
        {
            var rawTexts = new List<string>(validLines.Count);
            foreach (var item in validLines) rawTexts.Add(item.Text);
            if (LyricsLanguagePolicy.IsAlreadyTargetLanguage(rawTexts, targetLanguage, document))
                return new(originalHash, true, parsed, []);
        }

        var map = new Dictionary<string, LyricsTranslationUniqueLine>(StringComparer.Ordinal);
        var unique = new List<LyricsTranslationUniqueLine>(validLines.Count);
        foreach (var (index, text) in validLines)
        {
            if (!map.TryGetValue(text, out var entry))
            {
                entry = new(unique.Count + 1, text, []);
                map[text] = entry;
                unique.Add(entry);
            }
            entry.LineIndices.Add(index);
        }

        return new(originalHash, false, parsed, unique, unique.Count > MaxUniqueLinesPerSong);
    }

    private static bool HasTranslatableContent(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c)) return true;
        }
        return false;
    }

    internal static string ValidateTranslation(PreparedLyricTranslation prepared, Dictionary<int, string> translations,
        CancellationToken token)
    {
        var output = new TranslationOutput(prepared.ParsedLines);
        output.Merge(prepared.UniqueLines, translations);
        return output.Build(token);
    }

    // 在每个分块合并时按实际时间戳数计费。避免先展开重复行或保留所有分块后才发现超限。
    private sealed class TranslationOutput(ImmutableArray<ParsedLyricLine> lines)
    {
        private readonly Lock _gate = new();
        private readonly string?[] _texts = new string?[lines.Length];
        private int _length;

        public void Merge(IReadOnlyList<LyricsTranslationUniqueLine> chunk, Dictionary<int, string> translations)
        {
            lock (_gate)
            {
                foreach (var item in chunk)
                {
                    if (!translations.TryGetValue(item.Number, out string? text)) continue;
                    foreach (int index in item.LineIndices)
                    {
                        int length = LineLength(index, text);
                        if (length > LyricsParser.MaxContentLength - _length)
                            throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, "Translated lyrics exceed the size limit.")
                            {
                                ErrorCode = LlmErrorCode.TranslationTooLong
                            };
                        _length += length;
                        _texts[index] = text;
                    }
                }
            }
        }

        // 仅在所有并行任务结束后调用。
        public void Discard(IReadOnlyList<LyricsTranslationUniqueLine> chunk)
        {
            foreach (var item in chunk)
            {
                foreach (int index in item.LineIndices)
                {
                    if (_texts[index] is not { } previous) continue;
                    _length -= LineLength(index, previous);
                    _texts[index] = null;
                }
            }
        }

        private int LineLength(int index, string text)
        {
            long minutes = StartMs(index) / 60000;
            if (minutes > 99999)
                throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, "LRC timestamps allow up to five minute digits.");
            // [mm:ss.fff] 和行尾换行符，分钟数最少两位。
            int overhead = minutes switch { < 100 => 12, < 1000 => 13, < 10000 => 14, _ => 15 };
            return overhead + text.Length;
        }

        private long StartMs(int index) => Math.Max(0, (long)Math.Round(lines[index].StartMs));

        public string Build(CancellationToken token)
        {
            if (_length == 0)
                throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, "Model returned no usable translations.");
            var result = new StringBuilder(_length);
            for (int i = 0; i < _texts.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (_texts[i] is not { } text) continue;
                long ms = StartMs(i);
                result.Append(CultureInfo.InvariantCulture, $"[{ms / 60000:00}:{ms / 1000 % 60:00}.{ms % 1000:000}]");
                // TryParseChunk 按行读取，每个译文片段均不含换行符。
                result.Append(text).Append('\n');
            }
            string lrc = result.ToString();
            if (!LyricsParser.IsReadableTranslationLrc(lrc, token))
                throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, "Model returned invalid LRC translation text.");
            return lrc;
        }
    }
}
