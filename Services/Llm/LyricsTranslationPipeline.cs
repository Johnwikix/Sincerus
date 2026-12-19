using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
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
    internal const int SingleRequestLineLimit = 90;
    internal const int ChunkLineLimit = 50;
    private const int MaxChunkConcurrency = 3;
    private const int MaxBisectionDepth = 3;
    private const int ContextLineCount = 2;
    internal const int MaxUniqueLinesPerSong = 1000;

    private static readonly Regex ThinkBlockRegex = CreateThinkBlockRegex();
    private static readonly Regex NumberedLineRegex = CreateNumberedLineRegex();
    private static readonly Regex LeadingTimeTagRegex = CreateLeadingTimeTagRegex();

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CreateThinkBlockRegex();

    [GeneratedRegex(@"^\s*\[?(\d+)\]?\s*(?:\||｜|\.(?=\s)|:|：|\))\s*(.*?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex CreateNumberedLineRegex();

    [GeneratedRegex(@"^(?:\[\d{1,5}:\d{2}(?:[.:]\d{1,3})?\]\s*)+", RegexOptions.CultureInvariant)]
    private static partial Regex CreateLeadingTimeTagRegex();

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

    internal static async Task<string> TranslatePreparedAsync(
        LlmProtocolClient client,
        LlmProviderProfile profile,
        string? apiKey,
        Music music,
        PreparedLyricTranslation prepared,
        CancellationToken token)
    {
        if (prepared.ExceedsLineLimit)
        {
            throw new LlmTranslationException(
                LlmFailureKind.ContentOrFormatFailure,
                $"Song exceeds maximum translatable line limit ({MaxUniqueLinesPerSong}).")
            {
                ErrorCode = LlmErrorCode.LyricsTooLong,
                ErrorArgs = [MaxUniqueLinesPerSong.ToString(CultureInfo.InvariantCulture)]
            };
        }

        IReadOnlyList<LyricsTranslationUniqueLine> unique = prepared.UniqueLines;
        if (unique.Count == 0)
        {
            throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, "No translatable lyric lines.")
            {
                ErrorCode = LlmErrorCode.NoTranslatableLyrics
            };
        }

        var output = new TranslationOutput(prepared.ParsedLines);
        string systemPrompt = BuildSystemPrompt(profile.TargetLanguage);

        if (unique.Count <= SingleRequestLineLimit)
        {
            await TranslateChunkWithAdaptiveSplitAsync(
                client, profile, apiKey, music, systemPrompt, unique, context: [], output, depth: 0, token)
                .ConfigureAwait(false);
        }
        else
        {
            List<(List<LyricsTranslationUniqueLine> Chunk, List<string> Context)> chunks = BuildBalancedChunks(unique);
            bool[] completed = new bool[chunks.Count];
            Exception? firstError = null;

            using var gate = new SemaphoreSlim(Math.Min(MaxChunkConcurrency, chunks.Count));
            using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var workers = new Task[chunks.Count];
            for (int i = 0; i < chunks.Count; i++)
            {
                int index = i;
                workers[i] = Task.Run(async () =>
                {
                    bool acquired = false;
                    try
                    {
                        await gate.WaitAsync(batchCts.Token).ConfigureAwait(false);
                        acquired = true;
                        await TranslateChunkWithAdaptiveSplitAsync(
                            client,
                            profile,
                            apiKey,
                            music,
                            systemPrompt,
                            chunks[index].Chunk,
                            chunks[index].Context,
                            output,
                            depth: 0,
                            batchCts.Token).ConfigureAwait(false);
                        completed[index] = true;
                    }
                    catch (OperationCanceledException) when (batchCts.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Interlocked.CompareExchange(ref firstError, ex, null);
                        try { batchCts.Cancel(); }
                        catch (ObjectDisposedException) { }
                    }
                    finally
                    {
                        if (acquired) gate.Release();
                    }
                }, CancellationToken.None);
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            if (firstError is LlmTranslationException { Kind: LlmFailureKind.RateLimited } rateEx &&
                (rateEx.RetryAfter is null || rateEx.RetryAfter.Value <= TimeSpan.FromSeconds(2)))
            {
                // 二分后的前半块可能已合并。所有未完成块都会整块重试，旧译文不能占用重试的长度额度。
                for (int i = 0; i < chunks.Count; i++)
                    if (!completed[i]) output.Discard(chunks[i].Chunk);

                TimeSpan wait = rateEx.RetryAfter ?? client.ParallelFallbackDelay;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, token).ConfigureAwait(false);

                for (int i = 0; i < chunks.Count; i++)
                {
                    if (completed[i]) continue;
                    token.ThrowIfCancellationRequested();
                    await TranslateChunkWithAdaptiveSplitAsync(
                        client,
                        profile,
                        apiKey,
                        music,
                        systemPrompt,
                        chunks[i].Chunk,
                        chunks[i].Context,
                        output,
                        depth: 0,
                        token).ConfigureAwait(false);
                    completed[i] = true;
                }
            }
            else if (firstError is not null)
            {
                ExceptionDispatchInfo.Capture(firstError).Throw();
            }
        }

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

    internal static string CleanModelOutput(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string cleaned = ThinkBlockRegex.Replace(raw, string.Empty);
        int openThink = cleaned.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (openThink >= 0)
        {
            int closeThink = cleaned.IndexOf("</think>", openThink, StringComparison.OrdinalIgnoreCase);
            cleaned = closeThink >= 0
                ? cleaned.Remove(openThink, closeThink + "</think>".Length - openThink)
                : cleaned[..openThink];
        }
        cleaned = cleaned.Trim();
        if (cleaned.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNewline = cleaned.IndexOf('\n');
            int lastFence = cleaned.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewline >= 0 && lastFence > firstNewline)
                cleaned = cleaned[(firstNewline + 1)..lastFence];
        }
        return cleaned.Trim();
    }

    private static List<(List<LyricsTranslationUniqueLine> Chunk, List<string> Context)> BuildBalancedChunks(
        IReadOnlyList<LyricsTranslationUniqueLine> unique)
    {
        int chunkCount = (unique.Count + ChunkLineLimit - 1) / ChunkLineLimit;
        int baseSize = unique.Count / chunkCount;
        int remainder = unique.Count % chunkCount;
        var result = new List<(List<LyricsTranslationUniqueLine> Chunk, List<string> Context)>(chunkCount);
        int offset = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            int size = baseSize + (i < remainder ? 1 : 0);
            var chunk = new List<LyricsTranslationUniqueLine>(size);
            for (int j = 0; j < size; j++)
                chunk.Add(unique[offset + j]);

            var context = new List<string>(ContextLineCount);
            for (int c = Math.Max(0, offset - ContextLineCount); c < offset; c++)
                context.Add(unique[c].Text);

            result.Add((chunk, context));
            offset += size;
        }
        return result;
    }

    private static async Task TranslateChunkWithAdaptiveSplitAsync(
        LlmProtocolClient client,
        LlmProviderProfile profile,
        string? apiKey,
        Music music,
        string systemPrompt,
        IReadOnlyList<LyricsTranslationUniqueLine> chunk,
        IReadOnlyList<string> context,
        TranslationOutput destination,
        int depth,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string prompt = BuildUserPrompt(profile.TargetLanguage, music, chunk, context);
        LlmCompletionResult response = await client.CompleteAsync(profile, apiKey, systemPrompt, prompt, token).ConfigureAwait(false);
        if (TryParseChunk(response, chunk, out Dictionary<int, string>? parsedMap, out bool exhaustedLength, out string failureMessage))
        {
            destination.Merge(chunk, parsedMap);
            return;
        }

        if (exhaustedLength && chunk.Count >= 12 && depth < MaxBisectionDepth)
        {
            int mid = chunk.Count / 2;
            var left = new List<LyricsTranslationUniqueLine>(mid);
            for (int i = 0; i < mid; i++) left.Add(chunk[i]);

            var right = new List<LyricsTranslationUniqueLine>(chunk.Count - mid);
            for (int i = mid; i < chunk.Count; i++) right.Add(chunk[i]);

            await TranslateChunkWithAdaptiveSplitAsync(
                client, profile, apiKey, music, systemPrompt, left, context, destination, depth + 1, token)
                .ConfigureAwait(false);

            var rightContext = new List<string>(ContextLineCount);
            for (int c = Math.Max(0, left.Count - ContextLineCount); c < left.Count; c++)
                rightContext.Add(left[c].Text);

            await TranslateChunkWithAdaptiveSplitAsync(
                client, profile, apiKey, music, systemPrompt, right, rightContext, destination, depth + 1, token)
                .ConfigureAwait(false);
            return;
        }

        throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, failureMessage);
    }

    private static bool TryParseChunk(
        LlmCompletionResult response,
        IReadOnlyList<LyricsTranslationUniqueLine> chunk,
        out Dictionary<int, string> parsedMap,
        out bool exhaustedLength,
        out string failureMessage)
    {
        parsedMap = [];
        exhaustedLength = false;

        if (IsBlockedFinishReason(response.FinishReason))
        {
            failureMessage = $"LLM blocked translation output ({response.FinishReason}).";
            return false;
        }

        string cleaned = CleanModelOutput(response.Text);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            if (IsLengthFinishReason(response.FinishReason))
            {
                exhaustedLength = true;
                failureMessage = "LLM exhausted max output tokens before producing translation text (possibly spent on reasoning/thinking).";
                return false;
            }

            failureMessage = string.IsNullOrWhiteSpace(response.FinishReason)
                ? "LLM returned an empty translation."
                : $"LLM returned an empty translation (finish_reason={response.FinishReason}).";
            return false;
        }

        var expected = new HashSet<int>(chunk.Count);
        foreach (var line in chunk) expected.Add(line.Number);

        parsedMap = new Dictionary<int, string>(chunk.Count);
        var unexpectedNumbered = new List<(int Number, string Text)>(chunk.Count);
        var plainLines = new List<string>(chunk.Count);

        foreach (var rawSpan in cleaned.AsSpan().EnumerateLines())
        {
            string line = rawSpan.Trim().ToString();
            if (line.Length == 0) continue;

            Match match = NumberedLineRegex.Match(line);
            if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int num))
            {
                string text = LeadingTimeTagRegex.Replace(match.Groups[2].Value, string.Empty).Trim();
                if (expected.Contains(num))
                {
                    if (!string.IsNullOrWhiteSpace(text))
                        parsedMap[num] = text;
                }
                else
                {
                    unexpectedNumbered.Add((num, text));
                }
            }
            else
            {
                string stripped = LeadingTimeTagRegex.Replace(line, string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(stripped))
                    plainLines.Add(stripped);
            }
        }

        if (parsedMap.Count == 0 && plainLines.Count == 0 && unexpectedNumbered.Count == chunk.Count)
        {
            bool isSequentialOneBased = true;
            for (int i = 0; i < chunk.Count; i++)
            {
                if (unexpectedNumbered[i].Number != i + 1 || string.IsNullOrWhiteSpace(unexpectedNumbered[i].Text))
                {
                    isSequentialOneBased = false;
                    break;
                }
            }
            if (isSequentialOneBased)
            {
                var remappedTexts = new List<string>(chunk.Count);
                foreach (var item in unexpectedNumbered) remappedTexts.Add(item.Text);
                if (!LooksLikeRefusal(remappedTexts))
                {
                    for (int i = 0; i < chunk.Count; i++)
                        parsedMap[chunk[i].Number] = unexpectedNumbered[i].Text;
                }
            }
        }
        else if (parsedMap.Count == 0 && unexpectedNumbered.Count == 0 && plainLines.Count == chunk.Count && !LooksLikeRefusal(plainLines))
        {
            for (int i = 0; i < chunk.Count; i++)
                parsedMap[chunk[i].Number] = plainLines[i];
        }

        if (IsLengthFinishReason(response.FinishReason) && parsedMap.Count < chunk.Count)
        {
            double ratio = (double)parsedMap.Count / chunk.Count;
            if (ratio < 0.95)
            {
                exhaustedLength = true;
                failureMessage = $"LLM output was truncated ({parsedMap.Count}/{chunk.Count}).";
                return false;
            }
        }

        int minRequired = chunk.Count <= 5
            ? Math.Max(1, chunk.Count - 1)
            : (int)Math.Ceiling(chunk.Count * 0.85);
        if (parsedMap.Count < minRequired)
        {
            exhaustedLength = IsLengthFinishReason(response.FinishReason);
            failureMessage = $"Translated line coverage too low ({parsedMap.Count}/{chunk.Count}).";
            return false;
        }

        failureMessage = string.Empty;
        return true;
    }

    private static string BuildSystemPrompt(string targetLanguage)
        => $"You are a professional song lyric translator. Translate lyrics naturally into {targetLanguage}. " +
           "Reply ONLY with lines in the exact format '<number>|<translation>'. " +
           "Keep every line number identical and in order. Do not add timestamps, notes, transliteration, or markdown.";

    private static string BuildUserPrompt(
        string targetLanguage,
        Music music,
        IReadOnlyList<LyricsTranslationUniqueLine> lines,
        IReadOnlyList<string> context)
    {
        var sb = new StringBuilder(lines.Count * 40 + 160);
        sb.Append("Target language: ").Append(targetLanguage).Append('\n');
        if (!string.IsNullOrWhiteSpace(music.Title))
            sb.Append("Title: ").Append(music.Title.Trim()).Append('\n');
        if (!string.IsNullOrWhiteSpace(music.Author))
            sb.Append("Artist: ").Append(music.Author.Trim()).Append('\n');
        if (context.Count > 0)
        {
            sb.Append("Previous context (do not output):\n");
            foreach (string ctx in context)
                sb.Append("- ").Append(ctx).Append('\n');
        }
        sb.Append("Lines:\n");
        foreach (var item in lines)
            sb.Append(item.Number).Append('|').Append(item.Text).Append('\n');
        return sb.ToString();
    }

    private static bool HasTranslatableContent(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c)) return true;
        }
        return false;
    }

    private static bool IsBlockedFinishReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return false;
        return reason.Contains("filter", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("safety", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("recitation", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("prohibited", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("block", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("refusal", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("spii", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsLengthFinishReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return false;
        return reason.Equals("length", StringComparison.OrdinalIgnoreCase)
            || reason.Equals("max_tokens", StringComparison.OrdinalIgnoreCase)
            || reason.Equals("max_output_tokens", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeRefusal(List<string> lines)
    {
        if (lines.Count == 0) return false;
        string first = lines[0];
        return first.StartsWith("I cannot", StringComparison.OrdinalIgnoreCase)
            || first.StartsWith("I'm sorry", StringComparison.OrdinalIgnoreCase)
            || first.StartsWith("Sorry,", StringComparison.OrdinalIgnoreCase)
            || first.StartsWith("As an AI", StringComparison.OrdinalIgnoreCase);
    }
}
