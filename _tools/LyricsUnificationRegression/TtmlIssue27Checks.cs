using System.Text;
using WinUIMusicPlayer.Services.Lyrics;

internal static class TtmlIssue27Checks
{
    internal static async Task<int> RunAsync(LyricsParser parser, Action<bool, string> check)
    {
        int skipped = 0;
        string samples = Path.Combine(Path.GetTempPath(), "music-player-lyrics-issue27");
        foreach (var (name, words) in new[] { ("32505618.ttml", 0), ("32552336.ttml", 450) })
        {
            Verify(CreateSample(words), $"generated {words}-word", words, generated: true);
            string file = Path.Combine(samples, name);
            if (File.Exists(file))
                Verify(await File.ReadAllTextAsync(file), name, words, generated: false);
            else
            {
                skipped++;
                Console.WriteLine($"SKIP optional external TTML sample {name} missing from {samples}");
            }
        }
        return skipped;

        void Verify(string content, string label, int words, bool generated)
        {
            var imported = parser.Import(content, preferredLanguage: "de-DE");
            var lines = parser.Parse(imported, 300000);
            check(lines.Length == 27 && lines.All(line => line.Translation.Length > 0)
                && lines.Sum(line => line.Words.Length) == words,
                $"issue #27 {label} has 27 translated lines and {words} timed words in a non-Chinese locale");
            if (generated)
                check(lines.Select(line => line.Translation).SequenceEqual(Enumerable.Range(0, 27).Select(i => $"译文{i}")),
                    $"issue #27 {label} maps translations by key");
            var reimported = parser.Parse(parser.Import(imported.Original.Content, imported.TranslationLrc), 300000);
            check(reimported.Select(line => (line.StartMs, line.Translation, line.Words.Length))
                .SequenceEqual(lines.Select(line => (line.StartMs, line.Translation, line.Words.Length))),
                $"issue #27 {label} retains timing and translation on reimport");
        }
    }

    // Reversed keys force an ID-based join even when the preferred locale has no matching track.
    private static string CreateSample(int words)
    {
        var xml = new StringBuilder("""
            <tt xmlns="http://www.w3.org/ns/ttml" xmlns:i="http://music.apple.com/lyric-ttml-internal">
            <head><metadata><i:translations><i:translation type="subtitle" xml:lang="zh-CN">
            """);
        for (int i = 26; i >= 0; i--)
            xml.Append($"<i:text for=\"L{i}\">译文{i}</i:text>");
        xml.Append("</i:translation></i:translations></metadata></head><body><div>");
        for (int i = 0; i < 27; i++)
        {
            int start = i * 2000 + 1000;
            xml.Append($"<p begin=\"{start}ms\" end=\"{start + 1800}ms\" i:key=\"L{i}\">");
            if (words == 0) xml.Append($"Line {i}");
            int count = words / 27 + (i < words % 27 ? 1 : 0);
            for (int j = 0; j < count; j++)
            {
                int time = start + j * 100;
                xml.Append($"<span begin=\"{time}ms\" end=\"{time + 100}ms\">w{j}</span>");
            }
            xml.Append("</p>");
        }
        return xml.Append("</div></body></tt>").ToString();
    }
}
