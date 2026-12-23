using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Lyrics;

public sealed partial class LyricsParser
{
    [Flags]
    private enum Script { None = 0, Han = 1, Kana = 2, Hangul = 4, Latin = 8, Cyrillic = 16, Other = 32 }

    private sealed record MixedRow(int Index, string Text, double? Start, bool Enhanced)
    {
        public bool Timed => Start.HasValue;
    }
    private sealed record MixedPair(MixedRow Anchor, MixedRow? Remove, string Original, string Translation, bool Explicit, bool Strong);

    /// <summary>仅供播放投影。保留原始文档，避免猜测结果写回用户文件或覆盖独立译轨。</summary>
    public LyricsDocument SeparateMixedTranslation(LyricsDocument document, string? preferredLanguage = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (document.Original.Format is not (LyricsFormat.Lrc or LyricsFormat.EnhancedLrc)
            || !string.IsNullOrWhiteSpace(document.TranslationLrc)) return document;

        string content = document.Original.Content;
        CheckSize(content);
        var target = LanguageFamily(preferredLanguage) switch
        {
            "" or "cmn" or "yue" => Script.Han,
            "ja" => Script.Kana,
            "ko" => Script.Hangul,
            "en" or "de" or "fr" or "es" or "it" or "pt" or "tr" => Script.Latin,
            "ru" => Script.Cyrillic,
            _ => Script.None
        };
        // 单语文件无需建行索引。明确标出的译文也可能与原文使用相同文字。
        Script scripts = ScriptsOf(content);
        bool mayHaveLabels = content.AsSpan().ContainsAny('译', '譯')
            || content.Contains("translation", StringComparison.OrdinalIgnoreCase);
        if (!mayHaveLabels && ((scripts & target) == 0 || (scripts & ~target) == 0)) return document;

        var lines = ParseSource(content, document.Original.Format, token);
        if (lines.Count == 0) return document;
        var rows = ReadMixedRows(content, lines, token);
        var partners = FindPartners(lines, rows.Count, token);
        if (mayHaveLabels)
        {
            Script marked = CollectPairs(rows, partners, null, token, out _).Marked;
            if (marked is Script.Han or Script.Latin or Script.Kana or Script.Hangul or Script.Cyrillic)
                target = marked;
        }
        var pairs = CollectPairs(rows, partners, target, token, out int timedCount).Pairs;
        if (pairs is null) return document;
        // 一处偶合可能是和声，多处稀疏偶合也不足以改变整首混唱的显示。
        bool single = pairs.Count == 1 && pairs[0].Strong && timedCount == (pairs[0].Remove is null ? 1 : 2);
        if (!single && (pairs.Count < 2 || pairs.Count * 4 < timedCount))
            pairs.RemoveAll(static pair => !pair.Explicit);
        if (pairs.Count == 0) return document;
        // 原发音轨若与原来的多行一一对应，合并行会使播放器放弃该组发音。
        if (!string.IsNullOrWhiteSpace(document.PronunciationLrc) && pairs.Exists(static p => p.Remove is { Timed: true }))
        {
            var pronunciation = ParseSource(document.PronunciationLrc, LyricsFormat.Lrc, token);
            var times = new double[pronunciation.Count];
            for (int i = 0; i < times.Length; i++) times[i] = pronunciation[i].Start;
            Array.Sort(times);
            for (int i = 1; i < times.Length; i++)
                if (times[i] - times[i - 1] <= 200) return document;
        }
        return ProjectMixedRows(document, pairs, token);
    }

    // 预判标签和最终投影使用同一套配对优先级，避免把完整行旁的“翻译：姓名”等署名当作译文。
    private static PairCollector CollectPairs(List<MixedRow?> rows, int[] partners, Script? target,
        CancellationToken token, out int timedCount)
    {
        PairCollector pairs = new(target), following = new(target), preceding = new(target);
        timedCount = 0;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row is not { Timed: true }) continue;
            timedCount++;
            int partner = partners[row.Index];
            if (partner != NoPartner)
            {
                if (partner > row.Index && partners[partner] == row.Index)
                    pairs.TryAdd(row, rows[partner]!);
                continue;
            }

            if (!row.Enhanced && pairs.TryAddInline(row)) continue;
            if (row.Index + 1 < rows.Count && rows[row.Index + 1] is { Timed: false } next)
                following.TryAdd(row, next);
            if (row.Index > 0 && rows[row.Index - 1] is { Timed: false } previous)
                preceding.TryAdd(row, previous);
        }

        // 无时标的续行可能在句首或句尾。两种方向覆盖量相同时无法排除整轨错一行。
        if (following.Count != preceding.Count)
            pairs.Merge(following.Count > preceding.Count ? following : preceding);
        return pairs;
    }

    private static List<MixedRow?> ReadMixedRows(string content, List<SourceLine> lines, CancellationToken token)
    {
        var rows = new List<MixedRow?>(lines.Count);
        int cursor = 0;
        foreach (var raw in content.AsSpan().EnumerateLines())
        {
            token.ThrowIfCancellationRequested();
            int index = rows.Count;
            if (cursor < lines.Count && lines[cursor].LrcRow == index)
            {
                var line = lines[cursor++];
                rows.Add(new(index, line.Text, line.Start, !line.Words.IsEmpty));
                while (cursor < lines.Count && lines[cursor].LrcRow == index) cursor++;
                continue;
            }

            var text = raw.Trim();
            // 原解析器会忽略无时标行，其中的时间样文本不能进入新轨道重新解析。
            rows.Add(text.IsEmpty || text is "//" || TimeTag.IsMatch(text)
                || text[0] is '[' or '<' && !HasTranslationLabel(text, out _)
                ? null : new(index, text.ToString(), null, false));
        }
        return rows;
    }

    private const int NoPartner = -1;
    private const int Ambiguous = -2;

    // 与独立译轨一样容许 100ms 误差。排除三声部、连锁近邻及多时间标签中仅部分匹配的行。
    private static int[] FindPartners(List<SourceLine> lines, int rowCount, CancellationToken token)
    {
        var partners = new int[rowCount];
        const int unseen = -3;
        Array.Fill(partners, unseen);
        List<SourceLine> ordered = lines;
        for (int i = 1; i < lines.Count; i++)
        {
            if (lines[i].Start >= lines[i - 1].Start) continue;
            ordered = new(lines); // 缓存按原文件顺序共享，不可原地排序。
            ordered.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            break;
        }
        for (int i = 0; i < ordered.Count;)
        {
            token.ThrowIfCancellationRequested();
            int start = i++;
            while (i < ordered.Count && Math.Round(ordered[i].Start) - Math.Round(ordered[i - 1].Start) <= 100) i++;
            for (int j = start; j < i; j++)
            {
                int index = ordered[j].LrcRow;
                int match = (i - start) switch
                {
                    1 => NoPartner,
                    2 => ordered[j == start ? start + 1 : start].LrcRow,
                    _ => Ambiguous
                };
                if (partners[index] != unseen && partners[index] != match)
                    partners[index] = Ambiguous;
                else partners[index] = match;
            }
        }
        return partners;
    }

    // target 为空时只统计覆盖量和明确标出的文字种类，避免预判时分配行副本和配对集合。
    private struct PairCollector(Script? target)
    {
        public int Count { get; private set; }
        public Script Marked { get; private set; }
        public List<MixedPair>? Pairs { get; private set; }

        public void TryAdd(MixedRow first, MixedRow second)
        {
            if (!TryOrient(first.Text, second.Text, target, out bool reverse, out int prefix)) return;
            if (reverse) (first, second) = (second, first);
            if (second.Enhanced) return; // 不将逐字行降级成纯文本。
            Count++;
            if (target is null)
            {
                if (prefix != 0) Marked |= SingleScript(second.Text.AsSpan(prefix));
                return;
            }

            string translation = second.Text[prefix..].Trim();
            var anchor = first.Timed ? first : second;
            bool exact = first.Start == second.Start && first.Text[0] is not ('(' or '（') && translation[0] is not ('(' or '（');
            (Pairs ??= []).Add(new(anchor, first.Timed ? second : first, first.Text, translation, prefix != 0, exact));
        }

        public bool TryAddInline(MixedRow row)
        {
            if (!TrySplitInline(row.Text, out var left, out var right, out bool strong, out bool bracketed)
                || !TryOrient(left, right, target, out bool reverse, out int prefix)) return false;
            // 目标语言正文后面的外语括号通常是和声，不能仅凭括号倒置主唱和和声。
            if (bracketed && reverse && prefix == 0) return false;
            Count++;
            var translation = (reverse ? left : right)[prefix..].Trim();
            if (target is null)
            {
                if (prefix != 0) Marked |= SingleScript(translation);
                return true;
            }

            var original = reverse ? right : left;
            (Pairs ??= []).Add(new(row, null, original.ToString(), translation.ToString(), prefix != 0, strong));
            return true;
        }

        public void Merge(PairCollector other)
        {
            Count += other.Count;
            Marked |= other.Marked;
            if (Pairs is null) Pairs = other.Pairs;
            else if (other.Pairs is not null) Pairs.AddRange(other.Pairs);
        }
    }

    private static bool TrySplitInline(ReadOnlySpan<char> text, out ReadOnlySpan<char> left,
        out ReadOnlySpan<char> right, out bool strong, out bool bracketed)
    {
        left = right = default;
        int split = text.IndexOfAny("/／|｜\t");
        strong = split > 0;
        if (split < 0) split = text.IndexOf("  ");
        if (split < 0) split = text.IndexOf('　');
        bracketed = split <= 0;
        if (!bracketed)
        {
            right = text[(split + 1)..].TrimStart("/／|｜\t").Trim();
            if (right.IndexOfAny("/／|｜\t") >= 0) return false;
        }
        else
        {
            char open = text[^1] switch { ')' => '(', '）' => '（', '】' => '【', ']' => '[', _ => '\0' };
            if (open == '\0') return false;
            split = text.LastIndexOf(open);
            if (split <= 0) return false;
            right = text[(split + 1)..^1].Trim();
        }

        left = text[..split].Trim();
        return true;
    }

    private static bool HasTranslationLabel(ReadOnlySpan<char> text, out int prefix)
    {
        prefix = 0;
        int end = text.IndexOfAny(":：]】");
        if (end < 1) return false;
        var label = text[..end].TrimStart("[【").Trim();
        if (label is not ("译" or "譯" or "译文" or "譯文" or "翻译" or "翻譯")
            && !label.Equals("translation", StringComparison.OrdinalIgnoreCase)) return false;
        prefix = end + 1;
        return true;
    }

    private static bool TryOrient(ReadOnlySpan<char> left, ReadOnlySpan<char> right,
        Script? target, out bool reverse, out int prefix)
    {
        reverse = HasTranslationLabel(left, out int leftPrefix);
        bool rightMarked = HasTranslationLabel(right, out int rightPrefix);
        prefix = leftPrefix + rightPrefix;
        if (left.IsEmpty || right.IsEmpty || left is "//" || right is "//" || reverse && rightMarked) return false;
        if (prefix != 0)
        {
            var original = reverse ? right : left;
            var translation = (reverse ? left : right)[prefix..].Trim();
            return original.IndexOfAny(":：") < 0 && !translation.IsEmpty && translation is not "//"
                && !translation.SequenceEqual(original);
        }

        if (target == Script.None || left.IndexOfAny(":：") >= 0 || right.IndexOfAny(":：") >= 0)
            return false; // 保留制作人员、角色名和网址。
        var a = SingleScript(left);
        var b = SingleScript(right);
        if (a == b || a == Script.None || b == Script.None) return false;
        if (target is null) return true; // 预判续行覆盖量时尚未选定译文方向。
        reverse = a == target;
        return reverse || b == target;
    }

    private static Script SingleScript(ReadOnlySpan<char> text)
    {
        return ScriptsOf(text) switch
        {
            Script.Han => Script.Han,
            Script.Kana or (Script.Han | Script.Kana) => Script.Kana,
            Script.Hangul => Script.Hangul,
            Script.Latin => Script.Latin,
            Script.Cyrillic => Script.Cyrillic,
            _ => Script.None
        };
    }

    private static Script ScriptsOf(ReadOnlySpan<char> text)
    {
        var result = Script.None;
        foreach (char c in text)
        {
            if (!char.IsLetter(c)) continue;
            result |= c switch
            {
                >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff' or >= '\uf900' and <= '\ufaff' => Script.Han,
                >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '\u00c0' and <= '\u024f' => Script.Latin,
                >= '\u0400' and <= '\u04ff' => Script.Cyrillic,
                _ when IsHiraganaOrKatakana(c) => Script.Kana,
                _ when IsHangul(c) => Script.Hangul,
                _ => Script.Other
            };
        }
        return result;
    }

    private static LyricsDocument ProjectMixedRows(LyricsDocument document, List<MixedPair> pairs, CancellationToken token)
    {
        string content = document.Original.Content;
        var original = new StringBuilder(content.Length);
        var translation = new StringBuilder();
        // 两轨使用同一原始行头及 offset，避免负偏移被钳到 0、重复标签展开或毫秒被重新舍入。
        var offset = Offset.Match(content);
        if (offset.Success) translation.Append(offset.ValueSpan.Trim()).Append('\n');
        var edits = new Dictionary<int, MixedPair?>();
        foreach (var pair in pairs)
        {
            edits.Add(pair.Anchor.Index, pair);
            if (pair.Remove is not null) edits.Add(pair.Remove.Index, null);
        }

        int index = 0;
        foreach (var raw in content.AsSpan().EnumerateLines())
        {
            token.ThrowIfCancellationRequested();
            if (!edits.TryGetValue(index++, out var pair))
            {
                original.Append(raw).Append('\n');
                continue;
            }
            if (pair is null) continue;
            var trimmed = raw.Trim();
            var prefix = pair.Anchor.Enhanced
                ? trimmed[..(trimmed.IndexOfAny(']', '>') + 1)]
                : trimmed[..^pair.Anchor.Text.Length];
            if (pair.Anchor.Enhanced || pair.Original == pair.Anchor.Text)
                original.Append(raw).Append('\n');
            else original.Append(prefix).Append(pair.Original).Append('\n');
            translation.Append(prefix).Append(pair.Translation).Append('\n');
        }
        if (original.Length > MaxContentLength || translation.Length > MaxContentLength) return document;
        return document with
        {
            Original = document.Original with { Content = original.ToString() },
            TranslationLrc = translation.ToString()
        };
    }
}
