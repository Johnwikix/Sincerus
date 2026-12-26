using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;
using static WinUIMusicPlayer.Services.Lyrics.LyricsDocumentPolicy;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record ResolvedLyric(TrackSnapshot Track, LyricResult Result, LyricsDocument? Original,
    LyricsDocument? Composed, TranslationSource? Basis, string? Binding,
    LyricTranslationInfo[] Translations, ImmutableArray<ParsedLyricLine> Lines, bool Unreadable)
{
    internal double DurationMs => TimeSpan.FromTicks(Track.Duration).TotalMilliseconds;
    internal TranslationRowSnapshot[] Bound => Track.TranslationRows!.Where(r => r.OriginalBindingKey == Binding).ToArray();
}

internal sealed partial class LyricTasks
{
    private static bool BadSource(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException
        or JsonException or FormatException or OverflowException or ArgumentException or System.Xml.XmlException
        or System.Text.RegularExpressions.RegexMatchTimeoutException or NotSupportedException;

    private sealed record LocalDocument(LyricsDocument Document, string Hash, string Locator, string Extension);

    private async Task<LocalDocument?> LocalDocumentAsync(string path, CancellationToken token)
    {
        foreach (string extension in LyricsFilePolicy.Extensions(_policy.Formats))
        {
            string file = Path.ChangeExtension(path, extension);
            if (!LocalFile(file)) continue;
            var data = await ReadAsync(file, LyricsParser.MaxContentLength, token).ConfigureAwait(false);
            string content = LyricsFilePolicy.ReadText(data);
            var doc = _parser.Import(content, token: token, preferredLanguage: _policy.Language);
            if (!_parser.HasLyrics(doc, token)) throw new FormatException();
            return new(doc, DigestBytes(data), FileLocatorHash(content), extension);
        }
        return null;
    }

    internal async Task<ResolvedLyric> ResolveDocumentAsync(TrackSnapshot snapshot, LyricCommand command, CancellationToken token)
    {
        var context = snapshot.LyricContext!;
        int id = snapshot.Track.MusicId;
        var state = Classify(snapshot.Document?.Original.Content, snapshot.Kind, snapshot.SourceKey, snapshot.Diagnostic);
        bool suppressed = SuppressesAutomaticLyrics(state);
        string order = LyricsSourcePriority.NormalizeOrder(_policy.Sources);
        List<LyricSourceInfo> details = [];
        List<string> missing = [];
        bool unreadable = false;
        string? selected = null;
        string? sourceHash = null;
        string? locator = null;
        string owner = snapshot.Version ? OwnerVersion : OwnerSong;
        long revision = snapshot.Revision;
        LyricsDocument? original = null;
        LocalDocument? file = null;
        string language = Canonical(target);
        foreach (string source in order.Split(','))
        {
            token.ThrowIfCancellationRequested();
            string reason = "missing";
            LyricsDocument? candidate = null;
            bool changed = false;
            bool manual = false;
            LyricCache? cache = null;
            try
            {
                switch (source)
                {
                    case "file" when snapshot.SourceId == 0:
                        file = await LocalDocumentAsync(context.SidecarBase, token).ConfigureAwait(false);
                        candidate = file?.Document;
                        break;
                    case "file":
                        reason = context.RemoteKind == 0 ? "not_cached" : "not_applicable";
                        if (snapshot.Kind == "RemoteSidecar" && snapshot.SourceKey == snapshot.Path)
                            candidate = snapshot.Document;
                        break;
                    case "database":
                        manual = snapshot.Kind is UserKind or InstrumentalKind or VersionOverrideKind;
                        if (state == LyricsSemanticState.Present) candidate = snapshot.Document;
                        else if (suppressed) reason = state == LyricsSemanticState.Cleared ? "cleared" : "instrumental";
                        else if (snapshot.HasUnmaterializedLegacyLyrics || state == LyricsSemanticState.Unsupported) reason = "unreadable";
                        break;
                    case "online" when !suppressed:
                    case "feiniu" when !suppressed && snapshot.SourceId > 0 && context.RemoteKind == 3:
                        cache = source == "online" ? context.Online : context.Server;
                        changed = cache?.Changed == true;
                        candidate = cache?.Document;
                        if (cache == null && (source == "online" && snapshot.Kind == LyricsSnapshot.AutomaticOnlineKind ||
                            source == "feiniu" && snapshot.Kind == LyricsSnapshot.FeiNiuKind && snapshot.SourceKey == snapshot.Path))
                            candidate = snapshot.Document;
                        reason = source == "online" && _policy.AutoLyrics == false ? "disabled" : "not_cached";
                        break;
                    default:
                        reason = suppressed ? "suppressed" : "not_applicable";
                        break;
                }
                if (candidate != null)
                {
                    if (!_parser.HasLyrics(candidate, token)) throw new FormatException();
                    reason = "available";
                }
            }
            catch (Exception ex) when (BadSource(ex))
            {
                reason = "unreadable";
                candidate = null;
            }
            if (selected == null && reason is "not_cached" or "unreadable")
            {
                missing.Add(source);
                unreadable |= reason == "unreadable";
            }
            bool chosen = selected == null && (candidate != null || source == "database" && suppressed);
            details.Add(new(source, reason, chosen, chosen ? "first_available" : candidate != null ? "lower_priority" : reason,
                manual, changed, source == "database" && !snapshot.Version ? context.SharedVersions : 1,
                candidate?.Original.Format.ToString()));
            if (chosen)
            {
                selected = source;
                original = candidate;
                if (file != null && source == "file")
                {
                    owner = OwnerFile;
                    sourceHash = file.Hash;
                    locator = file.Locator;
                    revision = 0;
                }
                else if (source != "database")
                {
                    owner = "cache";
                    revision = cache?.Revision ?? snapshot.Revision;
                }
                else locator = DatabaseLocatorHash(snapshot.Kind, snapshot.SourceKey);
            }
            if (selected != null && command.Command != "lyrics sources") break;
        }

        string status = original != null ? "present" : suppressed ?
            state == LyricsSemanticState.Cleared ? "cleared" : "instrumental" : unreadable ? "unreadable" : "no_match";
        int ownerId = owner == OwnerSong ? snapshot.Track.SongId : id;
        string? binding = null;
        TranslationSource? basis = null;
        string? originalHash = null;
        LyricsDocument? doc = original;
        var rows = snapshot.TranslationRows!;
        List<LyricTranslationInfo> translations = [];
        double duration = TimeSpan.FromTicks(snapshot.Duration).TotalMilliseconds;
        if (original != null)
        {
            sourceHash ??= Digest(original.Original.Content);
            if (_policy.Separate && selected is "file" or "database")
                doc = _parser.SeparateMixedTranslation(original, _policy.Language, token);
            var baseLines = _parser.Parse(doc! with { TranslationLrc = null, PronunciationLrc = null }, duration, token);
            LimitExpansion(baseLines);
            originalHash = LyricsTranslationPipeline.ComputeOriginalHash(baseLines, token);
            if (locator != null)
            {
                string source = owner == OwnerFile ? SourceFile : SourceDatabase;
                binding = ComputeOriginalBindingKey(source, owner, ownerId, sourceHash, locator, originalHash);
                basis = new(language, owner == OwnerFile ? "file" : snapshot.Kind == AutomationKind ? "automation" : "database",
                    owner == OwnerFile ? OwnerVersion : owner, ownerId, revision, originalHash, sourceHash, order, locator);
            }
        }

        string? companion = null;
        string? companionHash = null;
        string? companionPath = null;
        if (doc != null && snapshot.SourceId == 0 && (owner == OwnerFile || rows.Any(r => r.StorageKind == StorageFile)))
        {
            string stem = Path.ChangeExtension(context.SidecarBase, null)!;
            async Task<string?> Companion(IEnumerable<string> paths, bool translation)
            {
                foreach (string path in paths)
                {
                    try
                    {
                        if (!LocalFile(path)) continue;
                        byte[] bytes = await ReadAsync(path, LyricsParser.MaxContentLength, token).ConfigureAwait(false);
                        string content = LyricsFilePolicy.ReadText(bytes);
                        string text = _parser.NormalizeTranslation(content, token);
                        if (string.IsNullOrWhiteSpace(text)) continue;
                        if (translation)
                        {
                            companionHash = DigestBytes(bytes);
                            companionPath = CanonicalPathHash(path);
                        }
                        if (_parser.Detect(content) != LyricsFormat.Lrc) unreadable = true;
                        return text;
                    }
                    catch (Exception ex) when (BadSource(ex)) { unreadable = true; }
                }
                return null;
            }
            string ext = file?.Extension ?? "lrc";
            companion = await Companion(LyricsFilePolicy.TranslationNames(stem, ext, _policy.Formats), true).ConfigureAwait(false);
            if (owner == OwnerFile)
            {
                if (companion != null && !rows.Any(r => r.TranslationPathHash == companionPath))
                    doc = doc with { TranslationLrc = companion };
                var pron = await Companion(LyricsFilePolicy.PronunciationNames(stem, ext, _policy.Formats), false).ConfigureAwait(false);
                if (pron != null) doc = doc with { PronunciationLrc = pron };
            }
        }
        if (!string.IsNullOrWhiteSpace(doc?.TranslationLrc))
            translations.Add(new("und", owner == OwnerFile ? "file" : "native", true, snapshot.Kind == UserKind, false));
        bool blocked = false;
        foreach (var row in rows)
        {
            bool disk = row.StorageKind == StorageFile;
            string? text = disk ? companion : row.TranslationLrc;
            bool valid = row.OriginalBindingKey == binding && (row.Suppressed != 0 ||
                (!disk || row.TranslationPathHash == companionPath && row.TranslationFileHash == companionHash) &&
                LyricsParser.IsReadableTranslationLrc(text, token) && _parser.CanAlignTranslation(doc!, text!, token));
            translations.Add(new(SafeLanguage(row.LanguageKey), disk ? "file" : "database", valid,
                row.Override != 0 || row.Provenance == UserKind, row.Suppressed != 0));
            if (!valid || row.LanguageKey != language) continue;
            blocked = row.Suppressed != 0;
            if (blocked || row.Override != 0 || string.IsNullOrWhiteSpace(doc!.TranslationLrc))
                doc = doc! with { TranslationLrc = blocked ? null : text };
        }
        if (doc != null && originalHash != null && !blocked)
        {
            try
            {
                if (await CachedTranslationAsync(originalHash, language, doc.TranslationLrc, token).ConfigureAwait(false) is { } cached)
                {
                    bool valid = _parser.CanAlignTranslation(doc, cached.Text, token);
                    translations.Add(new(SafeLanguage(language), "cache", valid, cached.Manual, false));
                    if (valid && (cached.Manual || string.IsNullOrWhiteSpace(doc.TranslationLrc)))
                        doc = doc with { TranslationLrc = cached.Text };
                }
            }
            catch (Exception ex) when (BadSource(ex)) { unreadable = true; }
        }
        ImmutableArray<ParsedLyricLine> lines = [];
        try
        {
            if (doc != null) lines = _parser.Parse(doc, duration, token);
        }
        catch (Exception ex) when (BadSource(ex))
        {
            unreadable = true;
            status = "unreadable";
        }
        var result = new LyricResult(status, id, missing.Count == 0 ? "complete" : "partial", missing.ToArray(),
            selected, owner, ownerId, revision, original?.Original.Format.ToString(),
            SharedVersions: owner == OwnerSong ? context.SharedVersions : 1, DurationMs: duration);
        if (command.Edit || command.Command == "lyrics get")
            result = result with { OriginalHash = originalHash, SourceHash = sourceHash,
                Languages = translations.Where(t => t.Valid).Select(t => t.Language).Distinct().ToArray() };
        if (command.Command == "lyrics sources")
        {
            int index = details.FindIndex(s => s.Selected);
            if (index >= 0 && rows.Any(row => row.OriginalBindingKey != binding))
                details[index] = details[index] with { Changed = true };
            result = result with { Sources = details.ToArray() };
        }
        if (command.Command == "lyrics translations") result = result with { Translations = translations.ToArray() };
        return new(snapshot, result, original, doc, basis, binding, translations.ToArray(), lines, unreadable);
    }

    private static string SafeLanguage(string value) =>
        value.Length <= 64 && value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ') ? value : "und";

    internal static void LimitExpansion(ImmutableArray<ParsedLyricLine> lines)
    {
        // LRC 多时间戳可将 512 KiB 源文本放大数千倍，先限定展开后的工作量。
        long chars = 0;
        foreach (var line in lines)
        {
            chars += line.Text.Length + 32 + 24 * line.Words.Length;
            if (chars > Wire.MaxBytes) throw new InvalidDataException("too_large");
        }
    }
}
