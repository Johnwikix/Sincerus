using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;

internal static class MixedTranslationChecks
{
    public static void Run(LyricsParser parser, Action<bool, string> check)
    {
        const string mixed = "[00:01]Hello\n[00:01]你好\n[00:03]再见\n[00:03]Goodbye";
        foreach (var (name, content) in new[]
        {
            ("alternating order", mixed),
            ("two out-of-order blocks", "[00:03]再见\n[00:01]你好\n[00:03]Goodbye\n[00:01]Hello"),
            ("isolated close timestamps", "[00:00.90]你好\r[00:03.04]再见\r\n[00:01]Hello\n[00:03]Goodbye"),
            ("untimed translations below", "[00:01]Hello\r你好\r[00:03]Goodbye\r再见"),
            ("untimed translations above", "你好\n[00:01]Hello\n再见\n[00:03]Goodbye"),
            ("untimed originals", "[00:01]你好\nHello\n[00:03]再见\nGoodbye"),
            ("double and full-width spaces", "[00:01]Hello  你好\n[00:03]再见　Goodbye"),
            ("inline explicit markers", "[00:01]译文：你好 / Hello\n[00:03]Goodbye | [翻译]再见"),
            ("inline bars and slash", "[00:01]你好 | Hello\n[00:03]Goodbye／再见"),
            ("inline parentheses", "[00:01]Hello（你好）\n[00:03]Goodbye (再见)"),
            ("tab and double slash", "[00:01]Hello\t你好\n[00:03]再见 // Goodbye"),
            ("mixed layouts", "[00:01]Hello\n[00:01]你好\n[00:03]再见 / Goodbye")
        })
        {
            var source = parser.Import(content);
            var split = parser.SeparateMixedTranslation(source, "zh-CN");
            var lines = parser.Parse(split, 5000);
            check(lines is [{ Text: "Hello", Translation: "你好", StartMs: 1000, EndMs: 3000 },
                    { Text: "Goodbye", Translation: "再见", StartMs: 3000 }]
                && source.Original.Content == content && source.TranslationLrc is null
                && ReferenceEquals(split, parser.SeparateMixedTranslation(split)), "mixed LRC: " + name);
        }

        var credits = parser.Import("[00:00]翻译：Alice\n" + mixed);
        check(parser.Parse(parser.SeparateMixedTranslation(credits), 5000)
                is [{ Text: "翻译：Alice" }, { Text: "Hello", Translation: "你好" }, { Text: "Goodbye", Translation: "再见" }],
            "an isolated translation credit stays in place without overriding the language preference");
        var unusualTag = parser.Import("[00:01>Hel[00:02]lo\n[00:01]你好\n[00:03><00:03>Good<00:03.5>bye\n[00:03]再见");
        check(parser.Parse(parser.SeparateMixedTranslation(unusualTag), 5000)
                is [{ Text: "Hello", Translation: "你好" }, { Text: "Goodbye", Translation: "再见" }],
            "enhanced time prefixes follow the original parser's accepted closing delimiters");

        foreach (var (name, content) in new[]
        {
            ("paired timestamps", "[00:01]Hello\n[00:01]译文：你好\n[00:03]再见\n[00:03]Goodbye"),
            ("inline", "[00:01]Hello / 译文：你好\n[00:03]Goodbye / 再见"),
            ("untimed below", "[00:01]Hello\n译文：你好\n[00:03]Goodbye\n再见"),
            ("untimed above", "你好\n[00:01]Hello\n【譯文】再见\n[00:03]Goodbye"),
            ("timed translation with untimed original", "[00:01]Translation: 你好\nHello\n[00:03]再见\nGoodbye"),
            ("inline before paired timestamps", "[00:01]譯文：你好 | Hello\n[00:03]再见\n[00:03]Goodbye"),
            ("bracketed after untimed", "[00:01]Hello\n你好\n[00:03]Goodbye（译文：再见）"),
            ("untimed after inline", "[00:01]你好 / Hello\n[00:03]Goodbye\n[Translation]再见")
        })
        {
            var source = parser.Import(content);
            check(parser.Parse(parser.SeparateMixedTranslation(source, "en-US"), 5000)
                    is [{ Text: "Hello", Translation: "你好" }, { Text: "Goodbye", Translation: "再见" }],
                "an explicit translation sets the direction for unlabeled rows: " + name);
        }

        var russian = parser.Import("[00:01]Hello / Привет\n[00:03]Goodbye\nTranslation: Пока");
        check(parser.Parse(parser.SeparateMixedTranslation(russian, "zh-CN"), 5000)
                is [{ Text: "Hello", Translation: "Привет" }, { Text: "Goodbye", Translation: "Пока" }],
            "a labeled continuation establishes a script absent from the preferred language");
        var conflict = parser.Import("[00:01]Hello\n[00:01]译文：你好\n[00:02]再见 / Translation: Goodbye\n[00:03]世界 / World");
        check(parser.Parse(parser.SeparateMixedTranslation(conflict, "en-US"), 5000)
                is [{ Text: "Hello", Translation: "你好" }, { Text: "再见", Translation: "Goodbye" },
                    { Text: "世界", Translation: "World" }],
            "conflicting labels across layouts preserve explicit pairs and fall back to preference for the rest");
        var strayCredit = parser.Import("翻译：Alice\n[00:01]Hello / 你好\n[00:03]Goodbye / 再见");
        check(parser.Parse(parser.SeparateMixedTranslation(strayCredit, "zh-CN"), 5000)
                is [{ Text: "Hello", Translation: "你好" }, { Text: "Goodbye", Translation: "再见" }],
            "a credit beside a complete inline pair cannot give a direction to the track");
        var ambiguousLabel = parser.Import("[00:01]Hello\n译文：你好\n[00:02]Goodbye\n[00:03]World / 世界\n[00:04]Night / 夜晚");
        check(parser.Parse(parser.SeparateMixedTranslation(ambiguousLabel, "en-US"), 5000)
                is [{ Text: "Hello", Translation: "" }, { Text: "Goodbye", Translation: "" },
                    { Text: "世界", Translation: "World" }, { Text: "夜晚", Translation: "Night" }],
            "an equally plausible preceding or following label cannot reorient unrelated pairs");
        foreach (var shortLyrics in new[] { "[00:01]Hello / 你好", "[00:01]你好\n[00:01]Hello", "[00:01]Hello\n译文：你好" })
            check(parser.Parse(parser.SeparateMixedTranslation(parser.Import(shortLyrics)), 5000)
                    is [{ Text: "Hello", Translation: "你好" }], "unambiguous single pair: " + shortLyrics.ReplaceLineEndings("|"));

        var preferred = parser.SeparateMixedTranslation(parser.Import(mixed), "en-US");
        check(parser.Parse(preferred, 5000) is [{ Text: "你好", Translation: "Hello" }, { Text: "再见", Translation: "Goodbye" }],
            "preferred translation script determines direction independently of row order");
        var japanese = parser.Import("[00:01]君が好き\n[00:01]我喜欢你\n[00:02]再见\n[00:02]さようなら");
        check(parser.Parse(parser.SeparateMixedTranslation(japanese, "zh-HK"), 5000)
                is [{ Text: "君が好き", Translation: "我喜欢你" }, { Text: "さようなら", Translation: "再见" }],
            "kana with kanji is distinct from a Han translation");
        var labeled = parser.Import("[00:01][Translation] Bonjour\n[00:01]Hello\n[00:03]Goodbye\n译文：Au revoir");
        check(parser.Parse(parser.SeparateMixedTranslation(labeled), 5000)
                is [{ Text: "Hello", Translation: "Bonjour" }, { Text: "Goodbye", Translation: "Au revoir" }],
            "explicit translation labels allow same-script translations");
        var enhanced = parser.Import("[ti:Test]\r[offset:-1250]\r[00:01]<00:01>Hel<00:01.2>lo<00:01.7>\r[00:01]你好\r" +
            "[00:03]再见\r[00:03]<00:03>Good<00:03.5>bye<00:04>", pronunciation: "[00:01.750]bye");
        var timed = parser.SeparateMixedTranslation(enhanced);
        check(timed.Original.Content.StartsWith("[ti:Test]\n[offset:-1250]\n[00:01]<00:01>Hel", StringComparison.Ordinal)
            && timed.PronunciationLrc == enhanced.PronunciationLrc
            && parser.Parse(timed, 5000) is [{ Text: "Hello", StartMs: -250, Translation: "你好",
                Words: [{ Text: "Hel", StartMs: -250 }, { Text: "lo", StartMs: -50, EndMs: 450 }] },
                { Text: "Goodbye", Translation: "再见", Pronunciation: "bye", Words.Length: 2 }],
            "enhanced LRC preserves metadata, negative starts, word timing and existing pronunciation");
        var repeated = parser.Import("[00:01][00:05]Hello\n[00:01][00:05]你好\n[00:03]Goodbye / 再见");
        check(parser.Parse(parser.SeparateMixedTranslation(repeated), 7000)
                is [{ Text: "Hello", Translation: "你好" }, { Translation: "再见" }, { Translation: "你好", StartMs: 5000 }],
            "repeated timestamps retain all starts without duplicate text expansion");

        foreach (var (name, source) in new[]
        {
            ("ambiguous time group", parser.Import("[00:01]Hi\n[00:01]译文：你好\n[00:01]Duet")),
            ("one missing repeated timestamp", parser.Import("[00:01][00:03]Hello\n[00:03]译文：你好")),
            ("equal-direction untimed lines", parser.Import("[00:01]Hello\n你好\n[00:02]Goodbye\n再见\n[00:03]End")),
            ("ordinary code switching", parser.Import("[00:01]Hello\n[00:02]你好\n[00:03]Hello\n[00:04]再见")),
            ("same-language voices", parser.Import("[00:01]Hello\n[00:01]Hey\n[00:03]Sing\n[00:03]Sing")),
            ("one backing vocal", parser.Import("[00:01]Hello (你好)\n[00:03]Goodbye")),
            ("credit lines", parser.Import("[00:01]作曲：小李 / Michael\n[00:02]作词：小明 / James")),
            ("invalid embedded timestamps in untimed lines",
                parser.Import("[00:01]Hello\n译文：你好 [00:99]\n[00:03]Goodbye\n译文：再见 [00:88]")),
            ("empty translations", parser.Import("[00:01]Hello\n译文：//\n[00:03]Goodbye\n译文：")),
            ("single spaces", parser.Import("[00:01]Hello 你好\n[00:03]再见 Goodbye")),
            ("two marked sides", parser.Import("[00:01]译文：你好 / Translation: Hello")),
            ("paired credits", parser.Import("[00:01]翻译：小明\n[00:01]作词：小王")),
            ("foreign backing vocals", parser.Import("[00:01]你好 (Yeah)\n[00:03]再见 (Oh)")),
            ("lone bracketed harmony", parser.Import("[00:01]Hello (你好)")),
            ("lone adjacent near matches", parser.Import("[00:01]Hello\n[00:01.01]你好")),
            ("simultaneous pronunciation", parser.Import(mixed, pronunciation: "[00:01]one\n[00:01]two")),
            ("neighboring pronunciation", parser.Import(mixed, pronunciation: "[00:01]one\n[00:01.07]two")),
            ("independent translation", parser.Import(mixed, "[00:01]manual\n[00:03]second")),
            ("untimed document", parser.Import("Hello\n你好\nGoodbye\n再见")),
            ("QRC", parser.Import("[1000,500]Hello(1000,500)\n[1000,500]你好(1000,500)")),
            ("KRC", parser.Import("[1000,500]<0,500,0>Hello\n[1000,500]<0,500,0>你好")),
            ("TTML", parser.Import("<tt xmlns=\"http://www.w3.org/ns/ttml\"><body><p begin=\"1s\">Hello</p></body></tt>")),
            ("empty document", LyricsDocument.Empty)
        })
            check(ReferenceEquals(source, parser.SeparateMixedTranslation(source)), "preserve " + name);

        var canceled = new CancellationToken(canceled: true);
        try
        {
            parser.SeparateMixedTranslation(parser.Import(mixed), token: canceled);
            throw new InvalidOperationException("mixed translation cancellation ignored");
        }
        catch (OperationCanceledException ex)
        {
            check(ex.CancellationToken == canceled, "mixed translation observes caller cancellation");
        }
    }
}
