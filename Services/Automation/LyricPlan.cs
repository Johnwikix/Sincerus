using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;
using static WinUIMusicPlayer.Services.Lyrics.LyricsDocumentPolicy;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record LyricPreviewPlan(LyricResult Result, PlanItem? Plan = null, string? Digest = null);

internal sealed partial class LyricTasks
{
    internal async Task<LyricPreviewPlan> PlanAsync(ResolvedLyric resolved, LyricCommand command, CancellationToken token)
    {
        var snapshot = resolved.Track;
        int id = snapshot.Track.MusicId;
        bool disk = command.WriteFile;
        bool import = command.Command == "lyrics import";
        bool offset = command.Command == "lyrics offset";
        string track = import ? command.Track ?? "original" : offset ? command.Scope ?? "all" : "pronunciation";
        bool correct = !import || command.Intent == "correct";
        var result = resolved.Result with { Storage = disk ? "file" : "database" };
        LyricPreviewPlan Block(string reason) => new(result with { State = reason });
        if (snapshot.CueTrackNo > 0 || snapshot.SourceId > 0 || snapshot.SharedSource) return Block("unsupported_track");
        if (snapshot.Pending) return Block("pending_file_write");
        if (snapshot.HasUnmaterializedLegacyLyrics || resolved.Unreadable) return Block("unreadable");
        if (resolved.Original == null && !(import && track == "original")) return Block(result.State);
        if (resolved.Original != null && resolved.Basis == null && track != "original") return Block("unverified_source");
        bool shadowed = !disk && resolved.Result.OwnerKind == OwnerFile && track != "translation";

        string path = snapshot.Path;
        using var audio = AutomationIdentity.HoldAudio(path, local, out string audioKey);
        string language = Canonical(target);
        var doc = resolved.Composed;
        string text = doc?.Original.Content ?? "";
        // 部分导入及旧数据库用空串保存缺失的伴随轨，不能对其执行移轴或产生空文件。
        static string? Present(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
        string? native = Present(doc?.TranslationLrc);
        string? pron = Present(doc?.PronunciationLrc);
        string? inputIdentity = null;
        var bound = resolved.Bound;
        var currentTranslation = bound.FirstOrDefault(row => row.LanguageKey == language);
        // 语言译文单独保存，不能将当前展示的缓存或某一语言的译轨固化为所有语言的原生译轨。
        if (currentTranslation != null || resolved.Translations.Any(t => t.Source == "cache"))
            native = Present(resolved.Original?.TranslationLrc);
        string? translation = Present(doc?.TranslationLrc);
        List<string> affected = [];
        int outside = 0;
        bool moveOriginal = track is "all" or "original";
        bool movePronunciation = track == "pronunciation" || track == "all" && pron != null;
        bool moveTranslation = track == "translation" || track == "all" && (translation != null || bound.Length != 0);
        if (moveOriginal) affected.Add("original");
        if (moveTranslation) affected.Add("translation");
        if (movePronunciation) affected.Add("pronunciation");
        result = result with { AffectedTracks = affected.ToArray() };

        try
        {
            if (offset && moveOriginal && resolved.Translations.Any(t => t.Source == "cache" && t.Valid) &&
                string.IsNullOrWhiteSpace(native) && currentTranslation == null)
                return Block("translation_dependency");
            if (import)
            {
                string input = command.Input!;
                if (!LocalFile(input)) return Block("not_found");
                if (disk && new[] { SidecarLrcPath(path), SidecarTranslatedLrcPath(path), SidecarPronunciationLrcPath(path) }
                    .Contains(input, StringComparer.OrdinalIgnoreCase)) return Block("source_conflict");
                using var held = AutomationIdentity.HoldAudio(input, local, out string stamp);
                byte[] bytes = await ReadAsync(input, LyricsParser.MaxContentLength, token).ConfigureAwait(false);
                inputIdentity = stamp + DigestBytes(bytes);
                string content = LyricsFilePolicy.ReadText(bytes);
                if (content.Contains('\uFFFD') || !Query.ValidLyricText(content)) return Block("invalid_input");
                var imported = _parser.Import(content, token: token, preferredLanguage: _policy.Language);
                var lines = _parser.Parse(imported, resolved.DurationMs, token);
                LimitExpansion(lines);
                result = result with { Format = imported.Original.Format.ToString(), Lines = lines.ToArray() };
                if (lines.Length == 0) return Block("parse_failed");
                if (imported.Original.Format != LyricsFormat.Lrc) return Block("lossless_format_required");
                if (!correct && (track == "original" && (result.State != "no_match" || snapshot.Version) ||
                    track == "translation" && (!string.IsNullOrWhiteSpace(translation) || currentTranslation != null) ||
                    track == "pronunciation" && !string.IsNullOrWhiteSpace(pron))) return Block("already_present");
                if (_parser.InvalidLrcRows(content, token).Any()) return Block("parse_failed");
                if (track == "original")
                {
                    if (bound.Length > 0 && resolved.Original?.Original.Content != content) return Block("translation_dependency");
                    text = content;
                }
                else if (track == "translation") translation = content;
                else pron = content;
            }
            else if (offset)
            {
                if (resolved.DurationMs <= 0) return Block("unknown_timebase");
                if (track == "translation" && string.IsNullOrWhiteSpace(translation) ||
                    track == "pronunciation" && string.IsNullOrWhiteSpace(pron)) return Block("missing_track");
                string Shift(string content)
                {
                    int delta = command.Ms!.Value;
                    var source = _parser.Import(content, token: token, extractEmbeddedTranslation: false);
                    foreach (var (row, start, end) in _parser.SourceTimeline(content, token))
                    {
                        if (start + delta < 0 || start + delta > resolved.DurationMs || end + delta > resolved.DurationMs) outside++;
                    }
                    foreach (var line in _parser.Parse(source, resolved.DurationMs, token))
                        foreach (var word in line.Words)
                            if (word.StartMs + delta < 0 || word.EndMs + delta > resolved.DurationMs) outside++;
                    result = result with { OutOfBounds = outside };
                    return outside == 0 ? _parser.ShiftLrc(content, delta, token) : content;
                }
                if (moveOriginal && _parser.Detect(text) is LyricsFormat.Lrc or LyricsFormat.EnhancedLrc &&
                    _parser.InvalidLrcRows(text, token).Any()) return Block("parse_failed");
                if (moveOriginal) text = Shift(text);
                if (movePronunciation && pron != null) pron = Shift(pron);
                if (moveTranslation && native != null && track == "all") native = Shift(native);
                if (track == "translation" && translation != null) translation = Shift(translation);
                if (track == "all" && currentTranslation?.TranslationLrc != null)
                    translation = Shift(currentTranslation.TranslationLrc);
                if (outside > 0) return Block("out_of_bounds");
            }
            else
            {
                var generated = await RomanizeAsync(resolved, command, token).ConfigureAwait(false);
                result = result with { Language = generated.Language };
                if (generated.Text == null) return Block(generated.State);
                pron = generated.Text;
            }
            var next = _parser.Import(text, token: token, extractEmbeddedTranslation: false);
            if (next.Original.Format is not (LyricsFormat.Lrc or LyricsFormat.EnhancedLrc) && track != "translation")
                return Block("lossless_format_required");
            if (track == "translation") next = doc! with { TranslationLrc = null, PronunciationLrc = null };
            if (track == "pronunciation" && import && !LyricsLanguagePolicy.IsEnabledForDocument(next, _policy.PronunciationEnabled,
                _policy.PronunciationLanguages)) return Block("language_disabled");
            string? companion = track == "translation" || track == "all" && currentTranslation?.TranslationLrc != null
                ? translation : native;
            foreach (var value in new[] { companion, pron })
                if (!string.IsNullOrWhiteSpace(value) && (!Query.ValidLyricText(value) || !_parser.CanAlignTranslation(next, value, token)))
                    return Block("misaligned");
            var preview = _parser.Parse(next with { TranslationLrc = companion, PronunciationLrc = pron }, resolved.DurationMs, token);
            LimitExpansion(preview);
            if (preview.IsEmpty) return Block("parse_failed");
            if (preview.Any(l => l.StartMs < 0 || resolved.DurationMs > 0 && l.StartMs > resolved.DurationMs ||
                l.Words.Any(w => w.StartMs < l.StartMs || w.EndMs > l.EndMs || w.EndMs < w.StartMs)))
                return Block("out_of_bounds");
            result = result with { Lines = preview.ToArray() };
            // 仍返回解析、越界及生成结果。高优先级文件会遮蔽数据库，禁止给出不能生效的提交令牌。
            if (shadowed) return Block("higher_priority_sidecar");
            if (disk && track == "pronunciation" && resolved.Result.OwnerKind != OwnerFile)
                return Block("file_original_required");

            string order = LyricsSourcePriority.NormalizeOrder(_policy.Sources);
            string pathHash = Digest(path);
            string stem = Path.ChangeExtension(path, null)!;
            var existing = snapshot.VersionOverrideRow ?? new(false, "", 0, null, null, "", "", "", 0);
            var proposal = new Proposal(id, TaskId: resolved.Result.OriginalHash ?? Digest("missing"),
                Intent: correct ? "correct" : "fill", WriteFile: disk, Evidence: command.Command);
            PlanItem plan;
            if (track == "translation")
            {
                if (resolved.Basis == null || resolved.Binding == null || string.IsNullOrWhiteSpace(translation))
                    return Block("unverified_source");
                string binding = resolved.Binding;
                string targetPath = SidecarTranslatedLrcPath(path);
                string translationHash = CanonicalPathHash(targetPath);
                string key = disk ? PhysicalFileKey(translationHash) : DbTranslationKey(id, language, binding);
                var state = snapshot.StateFor(key);
                var baseline = disk ? await ReadFileBaselineAsync("translated_lrc", targetPath, token).ConfigureAwait(false) : null;
                if (!correct && baseline?.Existed == true) return Block("already_present");
                if (disk && snapshot.TranslationRows!.Any(row => row.TranslationPathHash == translationHash && row != currentTranslation))
                    return Block("translation_dependency");
                var source = resolved.Basis with { Override = correct, Storage = disk ? "file" : "database" };
                var translationPlan = new TranslationPlan(pathHash, baseline, currentTranslation?.TranslationLrc,
                    null, state.CurrentChangeId, currentTranslation, OriginalBindingKey: binding,
                    PhysicalFileKeys: disk ? [key] : null, ExpectedGeneration: state.Generation,
                    TranslationFileHashAfter: disk ? Digest(translation) : null, TranslationPathHash: disk ? translationHash : null);
                plan = new(proposal with { Lines = [], Evidence = null }, snapshot.Track.SongId, audioKey, source, null,
                    Translation: translationPlan, LyricEdit: new(track, RawTranslation: translation));
            }
            else
            {
                if (disk && moveOriginal && HasHigherPriorityNonLrcOriginal(stem)) return Block("higher_priority_sidecar");
                if (disk && moveOriginal && resolved.Result.Source == "database" &&
                    order.IndexOf("database", StringComparison.Ordinal) < order.IndexOf("file", StringComparison.Ordinal))
                    return Block("higher_priority_database");
                if (disk && moveOriginal && (LocalFile(SidecarTranslatedLrcPath(path)) && native == null ||
                    LocalFile(SidecarPronunciationLrcPath(path)) && pron == null)) return Block("companion_dependency");
                if (disk && moveOriginal && (native != null && !moveTranslation || pron != null && !movePronunciation))
                    return Block("companion_dependency");
                List<LyricsFileBaseline> files = [];
                List<string> keys = [];
                async Task Include(string kind, string destination)
                {
                    files.Add(await ReadFileBaselineAsync(kind, destination, token).ConfigureAwait(false));
                    keys.Add(PhysicalFileKey(CanonicalPathHash(destination)));
                }
                if (disk)
                {
                    if (moveOriginal) await Include("lrc", SidecarLrcPath(path)).ConfigureAwait(false);
                    if (moveTranslation && native != null) await Include("translated_lrc", SidecarTranslatedLrcPath(path)).ConfigureAwait(false);
                    if (movePronunciation) await Include("pronunciation_lrc", SidecarPronunciationLrcPath(path)).ConfigureAwait(false);
                    if (!correct && files.Any(f => f.Existed)) return Block("already_present");
                }
                string newHash = LyricsTranslationPipeline.ComputeOriginalHash(preview, token);
                string sourceHash = Digest(text);
                string newOwner = disk ? OwnerFile : OwnerVersion;
                string newSource = disk ? SourceFile : SourceDatabase;
                string newLocator = disk ? FileLocatorHash(text) : DatabaseLocatorHash(AutomationKind, "");
                string key = ComputeOriginalBindingKey(newSource, newOwner, id, sourceHash, newLocator, newHash);
                List<TranslationRowSnapshot> rebound = [];
                if (key != resolved.Binding)
                {
                    if (snapshot.TranslationRows!.Any(row => row.OriginalBindingKey == key)) return Block("translation_dependency");
                    foreach (var row in bound)
                    {
                        if (row.StorageKind == StorageFile) return Block("translation_dependency");
                        string? value = row.TranslationLrc;
                        if (value != null && moveTranslation && offset)
                        {
                            value = _parser.ShiftLrc(value, command.Ms!.Value, token);
                            if (_parser.SourceTimeline(value, token).Any(l => l.Start < 0 || l.Start > resolved.DurationMs))
                                return Block("out_of_bounds");
                        }
                        if (value != null && !_parser.CanAlignTranslation(next, value, token)) return Block("translation_dependency");
                        rebound.Add(row with
                        {
                            OriginalBindingKey = key, OriginalSource = newSource, OriginalOwnerKind = newOwner, OriginalOwnerId = id,
                            OriginalRevision = disk ? 0 : existing.Revision + 1, OriginalHash = newHash, SourceHash = sourceHash,
                            LocatorHash = newLocator, TranslationLrc = value, Revision = 1
                        });
                    }
                }
                var state = snapshot.StateFor(disk ? keys[0] : DbOriginalVersionKey(id));
                var source = new AutomationLyricsSource(disk ? "file" : "database", resolved.Result.Source ?? "none",
                    resolved.Result.SourceHash, order, pathHash, Override: true);
                var lp = new LyricsPlan(pathHash, source, text, (int)next.Original.Format,
                    null, null, disk ? files.ToArray() : null, existing.Existed ? existing.Lyrics : null,
                    null, state.CurrentChangeId, PreviousRow: existing, PhysicalFileKeys: disk ? keys.ToArray() : null,
                    ExpectedOriginalGeneration: state.Generation, NormalizedPronunciation: pron);
                var edit = new LyricEdit(track, native, key != resolved.Binding ? key : null, rebound.ToArray());
                plan = new(proposal with { Lyrics = text, Pronunciation = pron }, snapshot.Track.SongId, audioKey, null, null,
                    Lyrics: lp, LyricEdit: edit);
            }

            if (disk)
            {
                int others = snapshot.SidecarUsers!.Others(plan.Lyrics?.Files, plan.Translation?.File);
                result = result with { SharedVersions = 1 + others };
                if (others != 0) return Block("shared_source");
            }
            string payload = BatchJson.Serialize(plan);
            if (Encoding.UTF8.GetByteCount(payload) > Wire.MaxBytes / 2) return Block("too_large");
            var fingerprint = new StringBuilder("lyric.3|").Append(Digest(payload)).Append('|').Append(inputIdentity)
                .Append('|').Append(JsonSerializer.Serialize(command.Normalize() with { Apply = false, PlanHash = null, PlanToken = null },
                    AutomationJson.Default.LyricCommand))
                .Append('|').Append(JsonSerializer.Serialize(resolved.Result, AutomationJson.Default.LyricResult))
                .Append(CultureInfo.InvariantCulture, $"|{snapshot.Duration}|{snapshot.Track.MetadataRevision}|{snapshot.OriginalGeneration}");
            foreach (var row in snapshot.TranslationRows!)
                fingerprint.Append(Digest(JsonSerializer.Serialize(row, AutomationJson.Default.TranslationRowSnapshot)));
            foreach (var handle in sources ?? [])
                fingerprint.Append(AutomationIdentity.Stamp(handle, handle.Name));
            return new(result with { State = "ready" }, plan, Digest(fingerprint.ToString()));
        }
        catch (Exception ex) when (BadSource(ex))
        {
            return Block(ex is FormatException && offset ? "lossless_format_required" : "invalid_input");
        }
    }
}
