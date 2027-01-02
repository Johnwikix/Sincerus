#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace WinUIMusicPlayer.Model;

/// <summary>
/// 全局在线播放音质偏好与完整回退策略（供设置持久化、发现页选择器、播放解析与下载默认音质共用）。
/// </summary>
public static class OnlineAudioQuality
{
    public const string Auto = "auto";
    public const string Flac24Bit = "flac24bit";
    public const string Flac = "flac";
    public const string Mp3320k = "320k";
    public const string Mp3128k = "128k";

    public static readonly IReadOnlyList<string> Options = [Auto, Flac24Bit, Flac, Mp3320k, Mp3128k];

    public static string NormalizePreference(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Auto;
        return value.Trim().ToLowerInvariant() switch
        {
            Flac24Bit => Flac24Bit,
            Flac => Flac,
            Mp3320k => Mp3320k,
            Mp3128k => Mp3128k,
            _ => Auto
        };
    }

    /// <summary>
    /// 已知音质档位排序值（越高越好）；未知自定义档位返回 -1 以保留插件声明顺序。
    /// </summary>
    public static int Rank(string? quality)
    {
        if (string.IsNullOrWhiteSpace(quality)) return -1;
        string normalized = quality.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "flac24bit":
            case "hires":
            case "hi-res":
            case "master":
            case "dsd":
                return 500;
            case "flac":
            case "lossless":
            case "sq":
            case "alac":
            case "wav":
                return 400;
            case "exhigh":
            case "hq":
            case "high":
                return 320;
            case "higher":
                return 192;
            case "standard":
                return 128;
            case "low":
                return 64;
        }

        ReadOnlySpan<char> span = normalized.AsSpan();
        if (span.EndsWith("kbps", StringComparison.Ordinal)) span = span[..^4];
        else if (span.EndsWith("k", StringComparison.Ordinal)) span = span[..^1];
        else return -1;

        return span.Length > 0 && int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out int bitrate) && bitrate > 0
            ? Math.Min(bitrate, 399)
            : -1;
    }

    /// <summary>
    /// 为在线播放构建完整的候选音质回退序列：
    /// 1) 偏好为 auto 时按插件声明音质从高到低依次尝试；
    /// 2) 指定偏好在插件支持列表中时先尝试该档，再按由高到低尝试更低档，最后尝试更高档以保底可播；
    /// 3) 指定偏好不在插件支持列表中时，优先尝试不高于偏好的最高可用档，再尝试其余可用档（从高到低）；
    /// 4) 插件未声明音质列表时，auto 返回 [null]，指定偏好返回 [preferred, null]。
    /// </summary>
    public static IReadOnlyList<string?> BuildPlaybackCandidates(string? requestedQuality, IReadOnlyList<string>? supportedQualities)
    {
        string normalized = string.IsNullOrWhiteSpace(requestedQuality) ? Auto : requestedQuality.Trim().ToLowerInvariant();
        if (supportedQualities is not { Count: > 0 })
        {
            return normalized == Auto ? [null] : [normalized, null];
        }

        var ordered = SortHighestFirst(supportedQualities);
        if (ordered.Count == 0)
        {
            return normalized == Auto ? [null] : [normalized, null];
        }

        if (normalized == Auto)
        {
            var all = new string?[ordered.Count];
            for (int i = 0; i < ordered.Count; i++) all[i] = ordered[i];
            return all;
        }

        int exactIndex = -1;
        for (int i = 0; i < ordered.Count; i++)
        {
            if (string.Equals(ordered[i], normalized, StringComparison.OrdinalIgnoreCase))
            {
                exactIndex = i;
                break;
            }
        }

        var candidates = new List<string?>(ordered.Count);
        if (exactIndex >= 0)
        {
            candidates.Add(ordered[exactIndex]);
            for (int i = exactIndex + 1; i < ordered.Count; i++) candidates.Add(ordered[i]);
            for (int i = 0; i < exactIndex; i++) candidates.Add(ordered[i]);
            return candidates;
        }

        int requestedRank = Rank(normalized);
        if (requestedRank >= 0)
        {
            for (int i = 0; i < ordered.Count; i++)
            {
                int rank = Rank(ordered[i]);
                if (rank >= 0 && rank <= requestedRank) candidates.Add(ordered[i]);
            }
            for (int i = 0; i < ordered.Count; i++)
            {
                int rank = Rank(ordered[i]);
                if (rank < 0 || rank > requestedRank) candidates.Add(ordered[i]);
            }
            return candidates;
        }

        for (int i = 0; i < ordered.Count; i++) candidates.Add(ordered[i]);
        return candidates;
    }

    /// <summary>
    /// 按当前在线播放音质在下载档位列表（从高到低）中挑选默认选中索引。
    /// </summary>
    public static int SelectDefaultDownloadIndex(IReadOnlyList<string> downloadQualities, string? preferredQuality)
    {
        if (downloadQualities.Count == 0) return -1;
        if (downloadQualities.Count == 1) return 0;

        string normalized = string.IsNullOrWhiteSpace(preferredQuality) ? Auto : preferredQuality.Trim().ToLowerInvariant();
        if (normalized == Auto) return 0;

        for (int i = 0; i < downloadQualities.Count; i++)
        {
            if (string.Equals(downloadQualities[i], normalized, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        int targetRank = Rank(normalized);
        if (targetRank < 0) return 0;

        int bestBelowIndex = -1;
        int bestBelowRank = -1;
        for (int i = 0; i < downloadQualities.Count; i++)
        {
            int rank = Rank(downloadQualities[i]);
            if (rank >= 0 && rank <= targetRank && rank > bestBelowRank)
            {
                bestBelowRank = rank;
                bestBelowIndex = i;
            }
        }
        return bestBelowIndex >= 0 ? bestBelowIndex : 0;
    }

    private static List<string> SortHighestFirst(IReadOnlyList<string> raw)
    {
        var list = new List<(string Value, int Rank, int Order)>(raw.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < raw.Count; i++)
        {
            string trimmed = (raw[i] ?? string.Empty).Trim();
            if (trimmed.Length == 0 || !seen.Add(trimmed)) continue;
            list.Add((trimmed, Rank(trimmed), i));
        }

        // Only reorder known tiers among their own slots. Unknown tiers keep the
        // positions chosen by the plugin, including a custom flagship before FLAC.
        var known = list.FindAll(static entry => entry.Rank >= 0);
        known.Sort(static (a, b) =>
        {
            int cmp = b.Rank.CompareTo(a.Rank);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });
        var result = new List<string>(list.Count);
        int next = 0;
        foreach (var entry in list)
            result.Add(entry.Rank < 0 ? entry.Value : known[next++].Value);
        return result;
    }
}
