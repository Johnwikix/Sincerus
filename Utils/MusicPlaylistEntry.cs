using System;
using System.Globalization;

namespace WinUIMusicPlayer.Utils;

// 解析导入条目时只使用持久化的文本和采样位置，不探测目标文件。
internal static class MusicPlaylistEntry
{
    internal static string? ExtInfoTitle(string? extInfo)
    {
        if (extInfo is { } info)
        {
            int separator = info.IndexOf(',');
            if (separator >= 0 && separator + 1 < info.Length) return info[(separator + 1)..].Trim();
        }
        return null;
    }

    internal static string FileName(string path) => path[(Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\')) + 1)..];

    internal static bool MatchesCueRange(string? start, string? stop, long startSample, long endSample, int rate) =>
        MatchesSampleTime(start, startSample, rate) && MatchesSampleTime(stop, endSample, rate);

    private static bool MatchesSampleTime(string? time, long sample, int rate) =>
        time is null || rate > 0 && double.TryParse(time, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
        Math.Abs(seconds * rate - sample) <= 0.51;
}
