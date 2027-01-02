using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Lyrics;

public sealed partial class LyricsParser
{
    // 验证要用原始行序和明确提供的结束时间，不能把播放时排序、推算的尾句时长当成文件错误。
    internal IEnumerable<(int Row, double Start, double? End)> SourceTimeline(string text, CancellationToken token)
    {
        int index = 0;
        foreach (var line in ParseSource(text, Detect(text), token))
        {
            token.ThrowIfCancellationRequested();
            index++;
            yield return (line.LrcRow >= 0 ? line.LrcRow + 1 : index, line.Start, line.End);
        }
    }

    internal IEnumerable<int> InvalidLrcRows(string text, CancellationToken token)
    {
        int number = 0;
        foreach (string raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            token.ThrowIfCancellationRequested();
            number++;
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2 && char.IsLetter(line[1]) && line.Contains(':'))
                continue;
            if (!PlainLrcTimestamp().IsMatch(line))
            {
                yield return number;
                continue;
            }
            double previous = -1;
            foreach (System.Text.RegularExpressions.Match tag in TimeTag.Matches(line))
            {
                double time = Time(tag.Groups[1].Value);
                if (time < previous)
                {
                    yield return number;
                    break;
                }
                previous = time;
            }
        }
    }

    internal string ShiftLrc(string text, int delta, CancellationToken token)
    {
        if (Detect(text) is not (LyricsFormat.Lrc or LyricsFormat.EnhancedLrc)) throw new FormatException();
        // 仅移动显式行、字时间戳，原样保留元数据、行尾、空行和已有 offset。
        return TimeTag.Replace(text, match =>
        {
            token.ThrowIfCancellationRequested();
            long ms = checked((long)Math.Round(Time(match.Groups[1].Value)) + delta);
            if (ms < 0 || ms >= 6000000000L) throw new FormatException();
            return string.Create(CultureInfo.InvariantCulture,
                $"{match.Value[0]}{ms / 60000:00}:{ms / 1000 % 60:00}.{ms % 1000:000}{match.Value[^1]}");
        });
    }
}
