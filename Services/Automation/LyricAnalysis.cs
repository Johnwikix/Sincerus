using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed partial class LyricTasks
{
    internal LyricResult Inspect(ResolvedLyric resolved, LyricCommand command, CancellationToken token)
    {
        var result = resolved.Result;
        if (command.Command == "lyrics get")
        {
            var lines = command.View == "original" && resolved.Composed != null
                ? _parser.Parse(resolved.Composed with { TranslationLrc = null, PronunciationLrc = null }, resolved.DurationMs, token)
                : resolved.Lines;
            LimitExpansion(lines);
            return result with { Lines = lines.ToArray() };
        }
        if (command.Command == "lyrics export-lrc") return Export(resolved, command, token);
        if (command.Command != "lyrics validate") return result;

        List<LyricIssue> issues = [];
        if (resolved.Unreadable || result.State == "unreadable") issues.Add(new("parse_failed", "error"));
        if (resolved.Composed is not { } doc) return result with { Issues = issues.ToArray() };
        try
        {
            InspectTrack(doc.Original.Content, "original");
            if (doc.TranslationLrc != null) InspectTrack(doc.TranslationLrc, "translation");
            if (doc.PronunciationLrc != null) InspectTrack(doc.PronunciationLrc, "pronunciation");
        }
        catch (Exception ex) when (BadSource(ex)) { issues.Add(new("parse_failed", "error")); }
        for (int i = 0; i < resolved.Lines.Length; i++)
        {
            var line = resolved.Lines[i];
            if ((command.Target != null || doc.TranslationLrc != null) && string.IsNullOrWhiteSpace(line.Translation))
                issues.Add(new("missing_translation", "warning", i + 1, line.StartMs, line.EndMs, "translation"));
            double last = line.StartMs;
            foreach (var word in line.Words)
            {
                if (word.StartMs < last || word.EndMs < word.StartMs || word.EndMs > line.EndMs ||
                    resolved.DurationMs > 0 && word.EndMs > resolved.DurationMs)
                    issues.Add(new("invalid_word_interval", "error", i + 1, word.StartMs, word.EndMs, "original"));
                last = word.StartMs;
            }
        }
        if (resolved.Translations.Any(t => !t.Valid)) issues.Add(new("stale_binding", "warning"));
        return result with { Issues = issues.ToArray() };

        void InspectTrack(string text, string track)
        {
            if (_parser.Detect(text) is LyricsFormat.Lrc or LyricsFormat.EnhancedLrc)
                foreach (int row in _parser.InvalidLrcRows(text, token))
                    issues.Add(new("parse_failed", "error", row, Track: track));
            double? last = null, previousEnd = null;
            foreach (var (row, start, end) in _parser.SourceTimeline(text, token))
            {
                if (start < last) issues.Add(new("out_of_order", "error", row, start, end, track));
                else if (start == last || start < previousEnd) issues.Add(new("overlap", "info", row, start, end, track));
                if (start < 0 || end < start || resolved.DurationMs > 0 && (start > resolved.DurationMs || end > resolved.DurationMs))
                    issues.Add(new("out_of_bounds", "error", row, start, end, track));
                last = start;
                previousEnd = end;
            }
            if (track != "original" && !_parser.CanAlignTranslation(doc, text, token))
                issues.Add(new("misaligned", "error", Track: track));
        }
    }

    internal LyricMismatch? Mismatch(ResolvedLyric resolved, CancellationToken token)
    {
        List<string> evidence = [];
        var track = resolved.Track.Track;
        if (resolved.Original is { } doc)
        {
            double duration = resolved.DurationMs;
            if (duration > 0 && (_parser.SourceTimeline(doc.Original.Content, token).Any(x => x.Start > duration || x.End > duration)
                || resolved.Lines.Any(line => line.Words.Any(word => word.EndMs > duration))))
                evidence.Add("timeline_exceeds_duration");
            foreach (var raw in doc.Original.Content.AsSpan().EnumerateLines())
            {
                token.ThrowIfCancellationRequested();
                var value = raw.Trim();
                if (value.Length < 6 || value[0] != '[' || value[^1] != ']') continue;
                int separator = value.IndexOf(':');
                if (separator <= 1 || char.IsDigit(value[1])) continue;
                var tag = value[1..separator];
                string text = value[(separator + 1)..^1].Trim().ToString();
                if (text.Length == 0) continue;
                if (tag.Equals("ti", StringComparison.OrdinalIgnoreCase) && track.Title.Length > 0 &&
                    !text.Equals(track.Title.Trim(), StringComparison.OrdinalIgnoreCase)) evidence.Add("title_conflict");
                if (tag.Equals("ar", StringComparison.OrdinalIgnoreCase) && track.Artist.Length > 0 &&
                    !text.Equals(track.Artist.Trim(), StringComparison.OrdinalIgnoreCase)) evidence.Add("artist_conflict");
                if (duration > 0 && tag.Equals("length", StringComparison.OrdinalIgnoreCase) &&
                    TimeSpan.TryParseExact(text, [@"m\:ss", @"mm\:ss", @"h\:mm\:ss"], CultureInfo.InvariantCulture, out var length)
                    && Math.Abs(duration - length.TotalMilliseconds) > Math.Max(10000, duration * 0.1))
                    evidence.Add("declared_duration_conflict");
            }
        }
        var active = resolved.Translations.Where(t => t.Valid).Select(t => t.Language).ToHashSet();
        if (resolved.Translations.Any(t => !t.Valid && !t.Suppressed && !active.Contains(t.Language)))
            evidence.Add("stale_binding");
        return evidence.Count == 0 ? null : new(track.MusicId,
            evidence.Contains("timeline_exceeds_duration") || evidence.Contains("declared_duration_conflict") ? "high" : "review",
            evidence.Distinct().ToArray());
    }

    private static void Append(StringBuilder builder, double start, string text)
    {
        long ms = Math.Max(0, (long)Math.Round(start));
        builder.Append(CultureInfo.InvariantCulture, $"[{ms / 60000:00}:{ms / 1000 % 60:00}.{ms % 1000:000}]")
            .Append(text.ReplaceLineEndings(" ")).Append('\n');
        if (builder.Length > Wire.MaxBytes) throw new InvalidDataException("too_large");
    }

    private LyricResult Export(ResolvedLyric resolved, LyricCommand command, CancellationToken token)
    {
        if (resolved.Lines.IsEmpty) return resolved.Result;
        bool bilingual = command.Layout == "bilingual";
        bool separate = command.Layout == "separate";
        List<LyricOutput> outputs = [];
        List<string> missing = [];
        var main = new StringBuilder();

        bool translated = false;
        foreach (var line in resolved.Lines)
        {
            Append(main, line.StartMs, line.Text);
            if (bilingual && line.Translation.Length > 0)
            {
                translated = true;
                Append(main, line.StartMs, line.Translation);
            }

        }
        outputs.Add(new(bilingual ? "bilingual" : "original", main.ToString()));
        if (bilingual && !translated) missing.Add("translation");
        if (separate)
        {
            // 独立轨保留自己的时间戳，包括播放器在容差内对齐的偏差。
            void Add(string name, string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) missing.Add(name);
                else outputs.Add(new(name, _parser.NormalizeTranslation(value, token)));
            }
            Add("translation", resolved.Composed?.TranslationLrc);
            Add("pronunciation", resolved.Composed?.PronunciationLrc);
        }
        return resolved.Result with { Outputs = outputs.ToArray(), MissingTracks = missing.ToArray(),
            WordTimingLost = resolved.Lines.Any(l => l.Words.Length > 0) };
    }

    internal async Task<(string State, string? Text, string? Language)> RomanizeAsync(ResolvedLyric resolved,
        LyricCommand command, CancellationToken token)
    {
        if (resolved.Composed == null) return (resolved.Result.State, null, null);
        if (!string.IsNullOrWhiteSpace(resolved.Composed.PronunciationLrc)) return ("pronunciation_present", null, null);
        var language = LyricActions.Language(command.Language) ?? LyricsLanguagePolicy.Detect(resolved.Composed);
        if (language == null || language == LyricsLanguage.Other) return ("not_needed", null, null);
        var enabled = LyricsLanguagePolicy.ParseEnabledLanguages(_policy.PronunciationLanguages);
        if (language == LyricsLanguage.Mandarin && command.Language == null && !enabled.Contains("mandarin") &&
            enabled.Contains("cantonese")) language = LyricsLanguage.Cantonese;
        string name = language.Value.ToString().ToLowerInvariant();
        if (!_policy.PronunciationEnabled || !enabled.Contains(name)) return ("language_disabled", null, name);
        try
        {
            using var romanizer = new LyricsRomanizer();
            if (language == LyricsLanguage.Japanese && !File.Exists(Path.Combine(AppContext.BaseDirectory, "IpaDic", "sys.dic")))
                return ("dictionary_missing", null, name);
            await romanizer.WarmupAsync(language.Value, token).ConfigureAwait(false);
            var texts = resolved.Lines.Select(l => l.Text).ToArray();
            var result = await romanizer.RomanizeLinesAsync(texts, language, token).ConfigureAwait(false);
            var output = new StringBuilder();
            for (int i = 0; i < texts.Length; i++)
            {
                var script = LyricsRomanizer.DetectLineLanguage(texts[i], language.Value);
                if (script == null || !enabled.Contains(script.Value.ToString().ToLowerInvariant())) continue;
                if (result.Fallbacks[i]) return ("engine_unavailable", null, name);
                if (!string.IsNullOrWhiteSpace(result.Lines[i])) Append(output, resolved.Lines[i].StartMs, result.Lines[i]);
            }
            return output.Length == 0 ? ("not_needed", null, name) : ("ready", output.ToString(), name);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return ("dictionary_missing", null, name);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or AccessViolationException or InvalidDataException))
        {
            return ("engine_unavailable", null, name);
        }
    }
}
