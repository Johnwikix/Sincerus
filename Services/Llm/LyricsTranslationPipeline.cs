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

    internal static string ComputeOriginalHash(ImmutableArray<ParsedLyricLine> parsedLines)
    {
        var sb = new StringBuilder(parsedLines.Length * 32);
        foreach (var line in parsedLines)
        {
            long ms = Math.Max(0, (long)Math.Round(line.StartMs));
            sb.Append(ms).Append('|').Append(line.Text.Trim()).Append('\n');
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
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

        string originalHash = ComputeOriginalHash(parsed);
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

        var translatedByNumber = new Dictionary<int, string>(unique.Count);
        string systemPrompt = BuildSystemPrompt(profile.TargetLanguage);

        if (unique.Count <= SingleRequestLineLimit)
        {
            await TranslateChunkWithAdaptiveSplitAsync(
                client, profile, apiKey, music, systemPrompt, unique, context: [], translatedByNumber, depth: 0, token)
                .ConfigureAwait(false);
        }
        else
        {
            List<(List<LyricsTranslationUniqueLine> Chunk, List<string> Context)> chunks = BuildBalancedChunks(unique);
            bool[] completed = new bool[chunks.Count];
            var mergeGate = new Lock();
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
                        var localMap = new Dictionary<int, string>(chunks[index].Chunk.Count);
                        await TranslateChunkWithAdaptiveSplitAsync(
                            client,
                            profile,
                            apiKey,
                            music,
                            systemPrompt,
                            chunks[index].Chunk,
                            chunks[index].Context,
                            localMap,
                            depth: 0,
                            batchCts.Token).ConfigureAwait(false);
                        lock (mergeGate)
                        {
                            foreach (var pair in localMap)
                                translatedByNumber[pair.Key] = pair.Value;
                            completed[index] = true;
                        }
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
                        translatedByNumber,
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

        var output = new StringBuilder(prepared.ParsedLines.Length * 36);
        var lineTranslations = new string?[prepared.ParsedLines.Length];
        foreach (var item in unique)
        {
            if (!translatedByNumber.TryGetValue(item.Number, out string? translated) || string.IsNullOrWhiteSpace(translated))
                continue;
            foreach (int idx in item.LineIndices)
                lineTranslations[idx] = translated;
        }

        for (int i = 0; i < prepared.ParsedLines.Length; i++)
        {
            string? text = lineTranslations[i];
            if (string.IsNullOrWhiteSpace(text)) continue;
            long ms = Math.Max(0, (long)Math.Round(prepared.ParsedLines[i].StartMs));
            output.Append(CultureInfo.InvariantCulture, $"[{ms / 60000:00}:{ms / 1000 % 60:00}.{ms % 1000:000}]");
            output.Append(text.Replace("\r", "").Replace("\n", " ")).Append('\n');
        }

        string lrc = output.ToString();
        if (string.IsNullOrWhiteSpace(lrc))
            throw new LlmTranslationException(LlmFailureKind.ContentOrFormatFailure, "Model returned no usable translations.");
        return lrc;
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
        Dictionary<int, string> destination,
        int depth,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string prompt = BuildUserPrompt(profile.TargetLanguage, music, chunk, context);
        LlmCompletionResult response = await client.CompleteAsync(profile, apiKey, systemPrompt, prompt, token).ConfigureAwait(false);
        if (TryParseChunk(response, chunk, out Dictionary<int, string>? parsedMap, out bool exhaustedLength, out string failureMessage))
        {
            foreach (var pair in parsedMap)
                destination[pair.Key] = pair.Value;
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

    private static bool HasTranslatableContent(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text == "//") return false;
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
