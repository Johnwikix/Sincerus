using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Lyrics;

public enum LyricsLanguage
{
    Other,
    Mandarin,
    Cantonese,
    Japanese,
    Korean,
}

/// <summary>Detects the source language used to decide which pronunciation track is allowed.</summary>
public static class LyricsLanguagePolicy
{
    /// <summary>Returns a language only when the lyric format carries an explicit source tag.</summary>
    public static LyricsLanguage? DetectExplicit(LyricsDocument document)
    {
        if (document.Original.Format != LyricsFormat.Ttml) return null;
        try
        {
            var xml = XDocument.Parse(document.Original.Content, LoadOptions.PreserveWhitespace);
            XNamespace xmlNamespace = XNamespace.Xml;
            string? rootLanguage = (string?)xml.Root?.Attribute(xmlNamespace + "lang");
            if (!string.IsNullOrWhiteSpace(rootLanguage)) return Parse(rootLanguage);

            foreach (XElement node in xml.Descendants())
            {
                if (IsAuxiliaryNode(node)) continue;
                string? language = (string?)node.Attribute(xmlNamespace + "lang");
                if (!string.IsNullOrWhiteSpace(language)) return Parse(language);
            }
            return null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Uses an explicit source tag first, then the writing system in the lyric text.
    /// Han-only text defaults to Mandarin because script alone cannot prove Cantonese.
    /// </summary>
    public static LyricsLanguage? Detect(LyricsDocument document)
        => DetectExplicit(document) ?? DetectScript(document.Original.Content);

    public static LyricsLanguage? DetectLines(IEnumerable<string> lines)
        => DetectScript(string.Join(string.Empty, lines));

    public static LyricsLanguage? DetectScript(string text)
    {
        text = ExtractSourceText(text);
        bool hasHan = false;
        bool hasKana = false;
        bool hasHangul = false;
        foreach (char c in text)
        {
            if (IsKana(c)) hasKana = true;
            else if (IsHangul(c)) hasHangul = true;
            else if (IsHan(c)) hasHan = true;
        }

        // Kana is a reliable Japanese signal, including Japanese lines containing kanji.
        if (hasKana) return LyricsLanguage.Japanese;
        if (hasHangul) return LyricsLanguage.Korean;
        if (hasHan) return LyricsLanguage.Mandarin;
        return null;
    }

    private static string ExtractSourceText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains("<", StringComparison.Ordinal)) return text;
        try
        {
            var xml = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
            var source = xml.Descendants()
                .Where(node => !IsAuxiliaryNode(node))
                .Select(node => node.Name.LocalName.Equals("text", StringComparison.OrdinalIgnoreCase)
                    ? node.Value : node.Nodes().OfType<XText>().FirstOrDefault()?.Value ?? string.Empty);
            return string.Join(string.Empty, source);
        }
        catch (Exception) { return text; }
    }

    private static bool IsAuxiliaryNode(XElement node)
        => IsAuxiliaryMarker(node) || node.Ancestors().Any(IsAuxiliaryMarker);

    private static bool IsAuxiliaryMarker(XElement node)
        => node.Name.LocalName.Equals("transliteration", StringComparison.OrdinalIgnoreCase)
            || node.Name.LocalName.Equals("transliterations", StringComparison.OrdinalIgnoreCase)
            || node.Attributes().Any(attribute =>
                attribute.Name.LocalName.Equals("role", StringComparison.OrdinalIgnoreCase)
                && string.Equals(attribute.Value, "x-roman", StringComparison.OrdinalIgnoreCase));

    internal static bool IsKana(char c)
        => c is >= '\u3040' and <= '\u30ff' or >= '\u31f0' and <= '\u31ff';

    internal static bool IsHangul(char c)
        => c is >= '\u1100' and <= '\u11ff'
            or >= '\u3130' and <= '\u318f'
            or >= '\uac00' and <= '\ud7af';

    internal static bool IsHan(char c)
        => c is >= '\u3400' and <= '\u4dbf'
            or >= '\u4e00' and <= '\u9fff'
            or >= '\uf900' and <= '\ufaff';

    private static LyricsLanguage? Parse(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return null;
        string[] parts = language.Replace('_', '-').Split('-');
        string code = parts[0].ToLowerInvariant();
        if (code == "yue") return LyricsLanguage.Cantonese;
        return code switch
        {
            // Generic zh does not distinguish Mandarin from Cantonese. Script
            // fallback therefore treats Han-only lyrics as Mandarin.
            "cmn" => LyricsLanguage.Mandarin,
            "ja" => LyricsLanguage.Japanese,
            "ko" => LyricsLanguage.Korean,
            _ => null,
        };
    }

    public static string FormatEnabledLanguages(bool mandarin, bool cantonese, bool japanese, bool korean)
    {
        var list = new List<string>(4);
        if (cantonese) list.Add("cantonese");
        if (japanese) list.Add("japanese");
        if (korean) list.Add("korean");
        if (mandarin) list.Add("mandarin");
        return string.Join(',', list);
    }

    public static string[] ParseEnabledLanguages(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return [];
        var result = new List<string>(4);
        foreach (string item in csv.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string norm = item.ToLowerInvariant();
            if (norm is "mandarin" or "cantonese" or "japanese" or "korean" && !result.Contains(norm, StringComparer.Ordinal))
                result.Add(norm);
        }
        return result.ToArray();
    }

    /// <summary>CLI-safe pronunciation gate using explicit player settings instead of AppSettings.</summary>
    public static bool IsEnabledForDocument(LyricsDocument document, bool pronunciationEnabled, string? enabledLanguagesCsv)
    {
        if (!pronunciationEnabled || string.IsNullOrWhiteSpace(enabledLanguagesCsv)) return false;
        LyricsLanguage? language = Detect(document);
        if (language is null or LyricsLanguage.Other) return false;
        string[] enabled = ParseEnabledLanguages(enabledLanguagesCsv);
        return language.Value switch
        {
            LyricsLanguage.Japanese => Array.IndexOf(enabled, "japanese") >= 0,
            LyricsLanguage.Korean => Array.IndexOf(enabled, "korean") >= 0,
            LyricsLanguage.Cantonese => Array.IndexOf(enabled, "cantonese") >= 0,
            // LRC cannot carry xml:lang="yue", so Han-only Cantonese LRC detects as Mandarin.
            LyricsLanguage.Mandarin => Array.IndexOf(enabled, "mandarin") >= 0 || Array.IndexOf(enabled, "cantonese") >= 0,
            _ => false,
        };
    }

#if !SINCERUS_CLI
    public static bool IsEnabled(LyricsLanguage language)
        => language switch
        {
            LyricsLanguage.Mandarin => Model.AppSettings.IsMandarinPronunciationEnabled,
            LyricsLanguage.Cantonese => Model.AppSettings.IsCantonesePronunciationEnabled,
            LyricsLanguage.Japanese => Model.AppSettings.IsJapanesePronunciationEnabled,
            LyricsLanguage.Korean => Model.AppSettings.IsKoreanPronunciationEnabled,
            _ => false,
        };

    public static bool IsEnabledForDocument(LyricsDocument document)
        => Detect(document) is { } language && IsEnabled(language);
#endif

    /// <summary>判断歌词正文是否已经主要为目标语言，用于在自动翻译前零成本跳过同语种歌曲。</summary>
    public static bool IsAlreadyTargetLanguage(IReadOnlyList<string> lines, string targetLanguage, LyricsDocument? document = null)
    {
        if (lines.Count == 0 || string.IsNullOrWhiteSpace(targetLanguage)) return false;
        string? targetCode = NormalizeTargetLanguageCode(targetLanguage);
        if (targetCode is null) return false;

        if (document is not null && DetectExplicitLanguageCode(document) is { } explicitCode)
        {
            if (IsSameLanguageCode(explicitCode, targetCode)) return true;
        }

        int han = 0;
        int kana = 0;
        int hangul = 0;
        int cyrillic = 0;
        int asciiLatin = 0;
        int nonAsciiLatin = 0;
        int otherLetters = 0;

        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            foreach (char c in line)
            {
                if (IsKana(c)) kana++;
                else if (IsHangul(c)) hangul++;
                else if (IsHan(c)) han++;
                else if (c is >= '\u0400' and <= '\u04ff') cyrillic++;
                else if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')) asciiLatin++;
                else if (c is >= '\u00c0' and <= '\u024f') nonAsciiLatin++;
                else if (char.IsLetter(c)) otherLetters++;
            }
        }

        int totalLetters = han + kana + hangul + cyrillic + asciiLatin + nonAsciiLatin + otherLetters;
        if (totalLetters == 0) return false;

        return targetCode switch
        {
            "zh" => kana <= 1 && hangul <= 1 && (double)han / totalLetters >= 0.70,
            "ja" => kana >= 3 && (double)(kana + han) / totalLetters >= 0.65,
            "ko" => hangul >= 3 && (double)hangul / totalLetters >= 0.55,
            "ru" => cyrillic >= 3 && (double)cyrillic / totalLetters >= 0.70,
            "en" => nonAsciiLatin == 0 && (double)asciiLatin / totalLetters >= 0.90 && LooksLikeEnglish(lines),
            _ => false
        };
    }

    private static string? DetectExplicitLanguageCode(LyricsDocument document)
    {
        if (document.Original.Format != LyricsFormat.Ttml) return null;
        try
        {
            var xml = XDocument.Parse(document.Original.Content, LoadOptions.PreserveWhitespace);
            XNamespace xmlNamespace = XNamespace.Xml;
            string? lang = (string?)xml.Root?.Attribute(xmlNamespace + "lang");
            if (string.IsNullOrWhiteSpace(lang))
            {
                foreach (XElement node in xml.Descendants())
                {
                    if (IsAuxiliaryNode(node)) continue;
                    lang = (string?)node.Attribute(xmlNamespace + "lang");
                    if (!string.IsNullOrWhiteSpace(lang)) break;
                }
            }
            return NormalizeTargetLanguageCode(lang);
        }
        catch (Exception) { return null; }
    }

    private static bool IsSameLanguageCode(string sourceCode, string targetCode)
        => string.Equals(sourceCode, targetCode, StringComparison.OrdinalIgnoreCase);

    internal static string? NormalizeTargetLanguageCode(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return null;
        string normalized = language.Trim().ToLowerInvariant();
        if (normalized is "中文" or "简体中文" or "繁體中文" or "繁体中文" or "chinese" or "simplified chinese" or "traditional chinese"
            || normalized.StartsWith("zh", StringComparison.Ordinal)
            || normalized is "cmn" or "yue" or "粤语" or "广东话" or "廣東話" or "cantonese")
            return "zh";
        if (normalized is "日本語" or "日语" or "日文" or "japanese" or "jp" || normalized.StartsWith("ja", StringComparison.Ordinal))
            return "ja";
        if (normalized is "한국어" or "韩语" or "韩文" or "korean" or "kr" || normalized.StartsWith("ko", StringComparison.Ordinal))
            return "ko";
        if (normalized is "english" or "英语" or "英文" || normalized == "en" || normalized.StartsWith("en-", StringComparison.Ordinal) || normalized.StartsWith("en_", StringComparison.Ordinal))
            return "en";
        if (normalized is "русский" or "俄语" or "俄文" or "russian" || normalized.StartsWith("ru", StringComparison.Ordinal))
            return "ru";
        if (normalized is "español" or "西班牙语" or "spanish" || normalized.StartsWith("es", StringComparison.Ordinal))
            return "es";
        if (normalized is "deutsch" or "德语" or "german" || normalized.StartsWith("de", StringComparison.Ordinal))
            return "de";
        if (normalized is "türkçe" or "土耳其语" or "turkish" || normalized.StartsWith("tr", StringComparison.Ordinal))
            return "tr";
        return null;
    }

    private static readonly HashSet<string> EnglishStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "you", "i", "to", "a", "of", "in", "is", "it", "my", "me", "we",
        "for", "on", "that", "this", "with", "be", "have", "not", "but", "are", "was",
        "all", "your", "when", "what", "don't", "i'm", "you're", "it's", "can't"
    };

    private static bool LooksLikeEnglish(IReadOnlyList<string> lines)
    {
        int totalWords = 0;
        int hits = 0;
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            int start = -1;
            for (int i = 0; i <= line.Length; i++)
            {
                bool isWordChar = i < line.Length && (line[i] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '\'');
                if (isWordChar)
                {
                    if (start < 0) start = i;
                }
                else if (start >= 0)
                {
                    totalWords++;
                    string word = line[start..i].Trim('\'');
                    if (word.Length > 0 && EnglishStopWords.Contains(word)) hits++;
                    start = -1;
                }
            }
        }
        if (totalWords == 0) return false;
        if (totalWords < 4) return hits >= 1;
        return hits >= 2 && (double)hits / totalWords >= 0.08;
    }
}
