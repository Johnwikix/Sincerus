using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed partial class LyricTasks(string local, Registration grant, string target,
    Action<TranslationSource, string>? capture = null, bool undo = false,
    List<FileStream>? sources = null, HashSet<string>? absent = null,
    Action<LyricsPlan>? captureLyrics = null, Action<TranslationPlan>? captureTranslationPlan = null)
{
    private readonly LyricsParser _parser = new();
    private readonly ReadPolicy _policy = grant.Policy;

    internal static string SidecarLrcPath(string audioPath) => LyricsDocumentPolicy.SidecarLrcPath(audioPath);
    internal static string SidecarTranslatedLrcPath(string audioPath) => LyricsDocumentPolicy.SidecarTranslatedLrcPath(audioPath);
    internal static string SidecarPronunciationLrcPath(string audioPath) => LyricsDocumentPolicy.SidecarPronunciationLrcPath(audioPath);

    private sealed record OriginalInspection(string Source, string? FilePath, string? FileHash,
        bool Cleared, bool SourceUnknown, bool NeedsLyricsRead, string Locator);

    private async Task<OriginalInspection> InspectOriginalAsync(TrackSnapshot snapshot, CancellationToken token)
    {
        LyricsDocument? document = null;
        string source = "none";
        string? filePath = null;
        string? fileHash = null;
        bool cleared = false;
        bool sourceUnknown = false;
        bool needsLyricsRead = false;
        string locator = "";
        string stem = Path.ChangeExtension(snapshot.Path, null)!;
        string order = LyricsSourcePriority.NormalizeOrder(_policy.Sources);
        string[] formats = LyricsFilePolicy.Extensions(_policy.Formats);

        for (int i = 0; i < LyricsSourcePriority.Count && document is null && !cleared && source != "instrumental"; i++)
        {
            token.ThrowIfCancellationRequested();
            switch (LyricsSourcePriority.GetSource(order, i))
            {
                case LyricsSource.File:
                    if (!LocalFile(snapshot.Path)) { sourceUnknown = true; break; }
                    for (int f = 0; f < formats.Length; f++)
                    {
                        string ext = formats[f];
                        string path = stem + "." + ext;
                        if (!LocalFile(path)) continue;
                        var bytes = await ReadAsync(path, LyricsParser.MaxContentLength, token).ConfigureAwait(false);
                        string content = LyricsFilePolicy.ReadText(bytes);
                        locator = LyricsDocumentPolicy.FileLocatorHash(content);
                        document = _parser.Import(content, token: token, preferredLanguage: _policy.Language);
                        if (string.IsNullOrWhiteSpace(document.Original.Content))
                        {
                            document = null;
                            sourceUnknown = true;
                            break;
                        }
                        source = "file";
                        filePath = path;
                        fileHash = Convert.ToHexString(SHA256.HashData(bytes));
                        break;
                    }
                    break;
                case LyricsSource.Database:
                    if (snapshot.Document is null && snapshot.HasUnmaterializedLegacyLyrics)
                    {
                        needsLyricsRead = true;
                        break;
                    }
                    var state = LyricsDocumentPolicy.Classify(
                        snapshot.Document?.Original.Content, snapshot.Kind, snapshot.SourceKey, snapshot.Diagnostic);
                    switch (state)
                    {
                        case LyricsSemanticState.Cleared:
                            cleared = true;
                            break;
                        case LyricsSemanticState.Instrumental:
                            source = "instrumental";
                            locator = LyricsDocumentPolicy.DatabaseLocatorHash(LyricsDocumentPolicy.InstrumentalKind, snapshot.SourceKey);
                            break;
                        case LyricsSemanticState.Present:
                            document = snapshot.Document;
                            source = snapshot.Kind == LyricsDocumentPolicy.AutomationKind ? "automation" : "database";
                            locator = LyricsDocumentPolicy.DatabaseLocatorHash(snapshot.Kind, snapshot.SourceKey);
                            fileHash = Wire.Digest(document!.Original.Content);
                            break;
                        case LyricsSemanticState.Unsupported:
                        case LyricsSemanticState.Unavailable:
                            sourceUnknown = true;
                            break;
                        case LyricsSemanticState.Missing:
                            break;
                    }
                    break;
                case LyricsSource.Online:
                    break;
            }
        }
        return new(source, filePath, fileHash, cleared, sourceUnknown, needsLyricsRead, locator);
    }

    private bool HasHigherPriorityNonLrcOriginal(string stem)
    {
        string[] formats = LyricsFilePolicy.Extensions(_policy.Formats);
        int lrcIndex = Array.IndexOf(formats, "lrc");
        for (int f = 0; f < formats.Length && (lrcIndex < 0 || f < lrcIndex); f++)
            if (LocalFile(stem + "." + formats[f])) return true;
        return false;
    }

    private bool HasHigherPriorityNonLrcTranslation(string stem, string extension)
    {
        foreach (string path in LyricsFilePolicy.TranslationNames(stem, extension, _policy.Formats))
        {
            if (path.EndsWith("_Translated.lrc", StringComparison.OrdinalIgnoreCase)) return false;
            if (LocalFile(path)) return true;
        }
        return false;
    }

    private bool HasHigherPriorityNonLrcPronunciation(string stem, string extension)
    {
        foreach (string path in LyricsFilePolicy.PronunciationNames(stem, extension, _policy.Formats))
        {
            if (path.EndsWith("_Pronunciation.lrc", StringComparison.OrdinalIgnoreCase)) return false;
            if (LocalFile(path)) return true;
        }
        return false;
    }

    internal async Task<ReadItem> ResolveOriginalMissingAsync(TrackSnapshot snapshot, CancellationToken token)
    {
        try
        {
            if (!LocalFile(snapshot.Path)) return new(snapshot.Track, "source_unknown");
            var info = await InspectOriginalAsync(snapshot, token).ConfigureAwait(false);
            if (info.Cleared) return new(snapshot.Track, "cleared");
            if (info.Source == "instrumental") return new(snapshot.Track, "instrumental");
            if (info.Source != "none") return new(snapshot.Track, "original_present");
            if (info.NeedsLyricsRead) return new(snapshot.Track, "needs_lyrics_read");
            if (info.SourceUnknown) return new(snapshot.Track, "source_unknown");
            return new(snapshot.Track, "missing");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            FormatException or InvalidDataException or ArgumentException or System.Xml.XmlException or NotSupportedException)
        {
            return new(snapshot.Track, "source_unknown");
        }
    }

    internal async Task<ReadItem> ResolveAudioExportAsync(TrackSnapshot snapshot, string prepareMode, CancellationToken token)
    {
        try
        {
            var (audioTask, _, audioStamp) = await BuildAudioTaskAsync(snapshot, token).ConfigureAwait(false);
            using var held = AutomationIdentity.HoldAudio(snapshot.Path, local, out string currentStamp);
            if (audioStamp != currentStamp) return new(snapshot.Track, "source_changed");
            PreparedAudio prepared;
            try
            {
                prepared = await AutomationAudioCache.PrepareAsync(
                    snapshot.Path, audioStamp, audioTask.Format, audioTask.SizeBytes,
                    local, _policy, prepareMode, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or NotSupportedException ||
                ex is TypeInitializationException tie && tie.InnerException is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or NotSupportedException)
            {
                return new(snapshot.Track, "transcode_failed");
            }
            audioTask = audioTask with
            {
                PreparedAudioPath = prepared.AudioPath,
                PreparedFormat = prepared.Format,
                PreparedSizeBytes = prepared.SizeBytes,
                Transcoded = prepared.Transcoded
            };
            string state = audioTask.ExistingSource switch
            {
                "none" => "missing",
                "instrumental" => "instrumental",
                "cleared" => "cleared",
                "needs_lyrics_read" => "needs_lyrics_read",
                "source_unknown" => "source_unknown",
                _ => "original_present"
            };
            return new(snapshot.Track, state, Audio: audioTask);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            FormatException or InvalidDataException or ArgumentException or System.Xml.XmlException or NotSupportedException)
        {
            return new(snapshot.Track, Wire.Failure(ex).Code);
        }
    }

    private async Task<(AudioTask Task, OriginalInspection Info, string AudioStamp)> BuildAudioTaskAsync(TrackSnapshot snapshot, CancellationToken token)
    {
        long sizeBytes;
        string audioStamp;
        using (var audio = AutomationIdentity.HoldAudio(snapshot.Path, local, out audioStamp))
            sizeBytes = audio.Length;
        var info = await InspectOriginalAsync(snapshot, token).ConfigureAwait(false);
        string order = LyricsSourcePriority.NormalizeOrder(_policy.Sources);
        string lrcPath = SidecarLrcPath(snapshot.Path);
        string translatedPath = SidecarTranslatedLrcPath(snapshot.Path);
        string pronunciationPath = SidecarPronunciationLrcPath(snapshot.Path);
        string lrcStamp = LocalFile(lrcPath) ? ReadFileStamp(lrcPath) : "";
        string translatedStamp = LocalFile(translatedPath) ? ReadFileStamp(translatedPath) : "";
        string pronunciationStamp = LocalFile(pronunciationPath) ? ReadFileStamp(pronunciationPath) : "";
        string format = Path.GetExtension(snapshot.Path).TrimStart('.').ToLowerInvariant();
        long durationMs = Math.Max(0, (long)TimeSpan.FromTicks(snapshot.Duration).TotalMilliseconds);
        string existingSource = info.Cleared ? "cleared"
            : info.NeedsLyricsRead ? "needs_lyrics_read"
            : info.SourceUnknown ? "source_unknown"
            : info.Source;
        string baseline = FormattableString.Invariant($"audio|{snapshot.Track.MusicId}|{snapshot.Track.SongId}|")
            + audioStamp + "|" + Wire.Digest(snapshot.Path) + "|" + existingSource + "|" + (info.FileHash ?? "") + "|"
            + info.Locator + "|" + lrcStamp + "|" + translatedStamp + "|" + pronunciationStamp + "|"
            + FormattableString.Invariant($"{snapshot.Revision}|{snapshot.OriginalGeneration}|")
            + order + "|" + JsonSerializer.Serialize(grant, AutomationJson.Default.Registration);
        string[] pronunciationLanguages = _policy.PronunciationEnabled
            ? LyricsLanguagePolicy.ParseEnabledLanguages(_policy.PronunciationLanguages)
            : [];
        return (new AudioTask(Wire.Digest(baseline), snapshot.Path, format, durationMs, sizeBytes,
            existingSource, info.FilePath, order,
            PronunciationEnabled: _policy.PronunciationEnabled,
            PronunciationLanguages: pronunciationLanguages), info, audioStamp);
    }

    internal async Task<ReadItem> ResolveLyricsProposalAsync(TrackSnapshot snapshot, Proposal proposal, CancellationToken token)
    {
        var track = snapshot.Track;
        try
        {
            if (proposal.WriteFile == true && !_policy.AllowFileWrites)
                return new(track, "file_write_disabled");
            if (!Query.ValidEvidence(proposal.Evidence))
                return new(track, "invalid_proposal");
            if (snapshot.SharedSource)
                return new(track, "shared_source");
            var (audioTask, info, _) = await BuildAudioTaskAsync(snapshot, token).ConfigureAwait(false);
            if (proposal.TaskId != audioTask.TaskId)
                return new(track, "source_changed");
            if (info.NeedsLyricsRead) return new(track, "needs_lyrics_read");
            if (info.SourceUnknown) return new(track, "source_unknown");
            if (snapshot.HasDependentTranslation) return new(track, "translation_dependency");
            bool writeFile = proposal.WriteFile == true;
            bool overwrite = proposal.Intent == "correct";
            bool instrumental = proposal.Instrumental == true;
            string order = LyricsSourcePriority.NormalizeOrder(_policy.Sources);
            string pathHash = Wire.Digest(snapshot.Path);
            string lrcPath = SidecarLrcPath(snapshot.Path);
            string translatedPath = SidecarTranslatedLrcPath(snapshot.Path);
            string pronunciationPath = SidecarPronunciationLrcPath(snapshot.Path);
            string lrcCanonicalKey = LyricsDocumentPolicy.PhysicalFileKey(LyricsDocumentPolicy.CanonicalPathHash(lrcPath));
            string transCanonicalKey = LyricsDocumentPolicy.PhysicalFileKey(LyricsDocumentPolicy.CanonicalPathHash(translatedPath));
            string pronCanonicalKey = LyricsDocumentPolicy.PhysicalFileKey(LyricsDocumentPolicy.CanonicalPathHash(pronunciationPath));
            string transPathHash = LyricsDocumentPolicy.CanonicalPathHash(translatedPath);
            LyricsRowSnapshot prevRow = snapshot.VersionOverrideRow ?? new(false, "", 0, null, null, "", "", "", 0);
            var (origGen, origChangeId) = writeFile
                ? snapshot.StateFor(lrcCanonicalKey)
                : snapshot.StateFor(LyricsDocumentPolicy.DbOriginalVersionKey(track.MusicId));

            if (instrumental)
            {
                if (writeFile || proposal.Translation != null || proposal.Pronunciation != null)
                    return new(track, "invalid_proposal");
                if (!overwrite)
                {
                    if (info.Cleared) return new(track, "cleared");
                    if (info.Source == "instrumental") return new(track, "instrumental");
                    if (info.Source != "none") return new(track, "original_present");
                }
                var instSource = new AutomationLyricsSource("database", info.Source, info.FileHash, order, pathHash,
                    Override: overwrite, Instrumental: true);
                bool overwritesExistingInst = overwrite && info.Source != "none";
                var instPreview = new LyricsPreview("database", null, overwritesExistingInst, null, false, null, Instrumental: true);
                var instPlan = new LyricsPlan(pathHash, instSource, null, 0, null, null, null,
                    prevRow.Existed && prevRow.SourceKind != LyricsDocumentPolicy.InstrumentalKind ? prevRow.Lyrics : null,
                    null, origChangeId,
                    null, null, null,
                    PreviousRow: prevRow,
                    ExpectedOriginalGeneration: origGen);
                captureLyrics?.Invoke(instPlan);
                return new(track, "would_mark_instrumental", LyricsEdit: instPreview);
            }

            string stem = Path.ChangeExtension(snapshot.Path, null)!;
            bool lrcExists = LocalFile(lrcPath);
            bool translatedExists = LocalFile(translatedPath);
            bool pronunciationExists = LocalFile(pronunciationPath);
            string language = Canonical(target);
            var existingFileBinding = snapshot.TranslationRows?.FirstOrDefault(r =>
                r.StorageKind == LyricsDocumentPolicy.StorageFile &&
                string.Equals(r.TranslationPathHash, transPathHash, StringComparison.Ordinal));
            bool hasExistingTranslation = translatedExists ||
                (snapshot.TranslationRows?.Any(r =>
                    string.Equals(r.LanguageKey, language, StringComparison.Ordinal) &&
                    r.Suppressed == 0 &&
                    ((r.OriginalSource == LyricsDocumentPolicy.SourceDatabase && r.OriginalOwnerKind == LyricsDocumentPolicy.OwnerVersion && r.OriginalOwnerId == track.MusicId) ||
                     (writeFile && r.OriginalSource == LyricsDocumentPolicy.SourceFile))) == true);

            if (!overwrite)
            {
                if (info.Cleared) return new(track, "cleared");
                if (info.Source == "instrumental") return new(track, "instrumental");
                if (info.Source != "none") return new(track, "original_present");
                if (writeFile && lrcExists) return new(track, "original_present");
                if (proposal.Translation != null && hasExistingTranslation) return new(track, "translation_present");
                if (writeFile && proposal.Pronunciation != null && pronunciationExists) return new(track, "pronunciation_present");
            }
            if (writeFile && HasHigherPriorityNonLrcOriginal(stem))
                return new(track, "higher_priority_sidecar");

            string normalizedLyrics = proposal.Lyrics!.ReplaceLineEndings("\n").TrimStart('\uFEFF');
            if (Encoding.UTF8.GetByteCount(normalizedLyrics) > LyricsParser.MaxContentLength)
                return new(track, "too_large");
            LyricsDocument parsedDoc;
            try
            {
                parsedDoc = _parser.Import(normalizedLyrics, token: token, preferredLanguage: _policy.Language, extractEmbeddedTranslation: false);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException or System.Xml.XmlException)
            {
                return new(track, "invalid_proposal");
            }
            if (parsedDoc.Original.Format is not (LyricsFormat.Lrc or LyricsFormat.EnhancedLrc) ||
                !_parser.HasLyrics(parsedDoc, token))
                return new(track, "invalid_proposal");

            string? normalizedTranslation = null;
            TranslationSource? translationSource = null;
            string? bindingKey = null;
            TranslationRowSnapshot? prevTransRow = null;
            TranslationRowSnapshot? retiredFileBinding = null;
            string? transFileHashAfter = null;
            long prevTransGen = 0;
            long? prevTransChangeId = null;

            if (proposal.Translation != null)
            {
                string rawTranslation = proposal.Translation.ReplaceLineEndings("\n").TrimStart('\uFEFF');
                if (Encoding.UTF8.GetByteCount(rawTranslation) > LyricsParser.MaxContentLength)
                    return new(track, "too_large");
                try
                {
                    normalizedTranslation = _parser.NormalizeTranslation(rawTranslation, token);
                    if (!_parser.CanAlignTranslation(parsedDoc, normalizedTranslation, token))
                        return new(track, "translation_misaligned");
                }
                catch (Exception ex) when (ex is FormatException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException or System.Xml.XmlException)
                {
                    return new(track, "invalid_proposal");
                }
                if (!LyricsParser.IsReadableTranslationLrc(normalizedTranslation, token))
                    return new(track, "invalid_proposal");
                if (writeFile && HasHigherPriorityNonLrcTranslation(stem, "lrc"))
                    return new(track, "higher_priority_sidecar");
                var prepared = LyricsTranslationPipeline.Prepare(_parser, parsedDoc,
                    TimeSpan.FromTicks(snapshot.Duration).TotalMilliseconds, language, false, token);
                string originalHash = prepared?.OriginalHash ?? Wire.Digest(normalizedLyrics);
                string origSource = writeFile ? LyricsDocumentPolicy.SourceFile : LyricsDocumentPolicy.SourceDatabase;
                string origOwnerKind = writeFile ? LyricsDocumentPolicy.OwnerFile : LyricsDocumentPolicy.OwnerVersion;
                string sourceHash = writeFile
                    ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedLyrics)))
                    : Wire.Digest(normalizedLyrics);
                string locatorHash = writeFile
                    ? LyricsDocumentPolicy.FileLocatorHash(normalizedLyrics)
                    : LyricsDocumentPolicy.DatabaseLocatorHash(LyricsDocumentPolicy.AutomationKind, "");
                bindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
                    origSource, origOwnerKind, track.MusicId, sourceHash, locatorHash, originalHash);
                long tRevision = writeFile ? 0 : prevRow.Revision + 1;
                string tSource = writeFile ? "file" : "automation";
                translationSource = new(language, tSource, writeFile ? "file" : "version", track.MusicId, tRevision,
                    originalHash, sourceHash, order, locatorHash,
                    Storage: writeFile ? "file" : "database", Override: overwrite);
                prevTransRow = snapshot.TranslationRows?.FirstOrDefault(r =>
                    r.LanguageKey == language && r.OriginalBindingKey == bindingKey);
                if (writeFile)
                {
                    transFileHashAfter = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedTranslation)));
                    if (existingFileBinding != null && existingFileBinding.OriginalBindingKey != bindingKey)
                        retiredFileBinding = existingFileBinding;
                    (prevTransGen, prevTransChangeId) = snapshot.StateFor(transCanonicalKey);
                }
                else
                {
                    (prevTransGen, prevTransChangeId) = snapshot.StateFor(
                        LyricsDocumentPolicy.DbTranslationKey(track.MusicId, language, bindingKey));
                }
            }

            if (writeFile && translatedExists && normalizedTranslation == null)
            {
                var bytes = await ReadAsync(translatedPath, LyricsParser.MaxContentLength, token).ConfigureAwait(false);
                if (!_parser.CanAlignTranslation(parsedDoc, LyricsFilePolicy.ReadText(bytes), token))
                    return new(track, "translation_misaligned");
            }

            string? normalizedPronunciation = null;
            if (proposal.Pronunciation != null)
            {
                if (!LyricsLanguagePolicy.IsEnabledForDocument(parsedDoc, _policy.PronunciationEnabled, _policy.PronunciationLanguages))
                    return new(track, "pronunciation_not_needed");
                string rawPronunciation = proposal.Pronunciation.ReplaceLineEndings("\n").TrimStart('\uFEFF');
                if (Encoding.UTF8.GetByteCount(rawPronunciation) > LyricsParser.MaxContentLength)
                    return new(track, "too_large");
                try
                {
                    normalizedPronunciation = _parser.NormalizeTranslation(rawPronunciation, token);
                    if (!_parser.CanAlignTranslation(parsedDoc, normalizedPronunciation, token))
                        return new(track, "pronunciation_misaligned");
                }
                catch (Exception ex) when (ex is FormatException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException or System.Xml.XmlException)
                {
                    return new(track, "invalid_proposal");
                }
                if (!LyricsParser.IsReadableTranslationLrc(normalizedPronunciation, token))
                    return new(track, "pronunciation_misaligned");
                if (writeFile && HasHigherPriorityNonLrcPronunciation(stem, "lrc"))
                    return new(track, "higher_priority_sidecar");
            }

            if (writeFile && pronunciationExists && normalizedPronunciation == null)
            {
                var bytes = await ReadAsync(pronunciationPath, LyricsParser.MaxContentLength, token).ConfigureAwait(false);
                if (!_parser.CanAlignTranslation(parsedDoc, LyricsFilePolicy.ReadText(bytes), token))
                    return new(track, "pronunciation_misaligned");
            }

            LyricsFileBaseline[]? files = null;
            string[]? physicalFileKeys = null;
            long? backupBytes = null;
            if (writeFile)
            {
                var list = new List<LyricsFileBaseline>(3) { await ReadFileBaselineAsync("lrc", lrcPath, token).ConfigureAwait(false) };
                var keys = new List<string>(3) { lrcCanonicalKey };
                if (normalizedTranslation != null)
                {
                    list.Add(await ReadFileBaselineAsync("translated_lrc", translatedPath, token).ConfigureAwait(false));
                    keys.Add(transCanonicalKey);
                }
                if (normalizedPronunciation != null)
                {
                    list.Add(await ReadFileBaselineAsync("pronunciation_lrc", pronunciationPath, token).ConfigureAwait(false));
                    keys.Add(pronCanonicalKey);
                }
                files = list.ToArray();
                physicalFileKeys = keys.ToArray();
                backupBytes = files.Sum(f => f.BackupBytes);
            }

            string storage = writeFile ? "file" : "database";
            var lyricsSource = new AutomationLyricsSource(storage, info.Source, info.FileHash, order, pathHash, Override: overwrite);
            bool overwritesExisting = overwrite && (info.Source != "none" || writeFile && lrcExists ||
                normalizedTranslation != null && hasExistingTranslation ||
                writeFile && normalizedPronunciation != null && LocalFile(pronunciationPath));
            var preview = new LyricsPreview(storage, writeFile ? lrcPath : null, overwritesExisting, backupBytes,
                normalizedTranslation != null, writeFile && normalizedTranslation != null ? translatedPath : null,
                IncludesPronunciation: normalizedPronunciation != null ? true : null,
                PronunciationFile: writeFile && normalizedPronunciation != null ? pronunciationPath : null);
            var plan = new LyricsPlan(pathHash, lyricsSource, normalizedLyrics, (int)parsedDoc.Original.Format,
                normalizedTranslation, translationSource, files,
                prevRow.Existed ? prevRow.Lyrics : null, null, origChangeId,
                prevTransRow?.TranslationLrc, null, prevTransChangeId,
                PreviousRow: prevRow,
                PreviousTranslationRow: prevTransRow,
                RetiredFileBinding: retiredFileBinding,
                OriginalBindingKey: bindingKey,
                PhysicalFileKeys: physicalFileKeys,
                DependencyFileKeys: null,
                ExpectedOriginalGeneration: origGen,
                ExpectedTranslationGeneration: prevTransGen,
                TranslationFileHashAfter: transFileHashAfter,
                TranslationPathHash: writeFile && normalizedTranslation != null ? transPathHash : null,
                NormalizedPronunciation: normalizedPronunciation);
            if (snapshot.SidecarUsers?.Others(files) > 0) return new(track, "shared_source");
            captureLyrics?.Invoke(plan);
            return new(track, "would_write_lyrics", LyricsEdit: preview);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            FormatException or InvalidDataException or ArgumentException or System.Xml.XmlException or NotSupportedException)
        {
            return new(track, Wire.Failure(ex).Code);
        }
    }

    private async Task<LyricsFileBaseline> ReadFileBaselineAsync(string kind, string path, CancellationToken token)
    {
        if (!LocalFile(path)) return new(kind, false, null, null, 0);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
        sources?.Add(stream);
        await using var transient = sources == null ? stream : null;
        if (stream.Length > LyricsParser.MaxContentLength) throw new InvalidDataException("too_large");
        string key = AutomationIdentity.Stamp(stream, path);
        string hash = AudioTags.Hash(stream, token);
        return new(kind, true, key, hash, stream.Length);
    }

    private string ReadFileStamp(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, false);
        return AutomationIdentity.Stamp(stream, path);
    }

    internal async Task<ReadItem> ResolveAsync(TrackSnapshot snapshot, bool export, Proposal? proposal, CancellationToken token)
    {
        try
        {
            return await ResolveCoreAsync(snapshot, export, proposal, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            FormatException or InvalidDataException or ArgumentException or System.Xml.XmlException or NotSupportedException)
        {
            return new(snapshot.Track, "source_unknown");
        }
    }

    private async Task<ReadItem> ResolveCoreAsync(TrackSnapshot snapshot, bool export, Proposal? proposal, CancellationToken token)
    {
        var track = snapshot.Track;
        if (proposal?.WriteFile == true && !_policy.AllowFileWrites)
            return new(track, "file_write_disabled");
        LyricsDocument? document = null;
        bool file = false;
        bool automationOriginal = false;
        string hash = "";
        string stem = Path.ChangeExtension(snapshot.Path, null)!;
        string extension = "";
        string locator = "";
        string? selectedFilePath = null;
        string order = LyricsSourcePriority.NormalizeOrder(_policy.Sources);
        for (int i = 0; i < LyricsSourcePriority.Count && document is null; i++)
        {
            token.ThrowIfCancellationRequested();
            switch (LyricsSourcePriority.GetSource(order, i))
            {
                case LyricsSource.File:
                    if (!LocalFile(snapshot.Path)) return new(track, "source_unknown");
                    foreach (string ext in LyricsFilePolicy.Extensions(_policy.Formats))
                    {
                        string path = stem + "." + ext;
                        if (!LocalFile(path)) continue;
                        var bytes = await ReadAsync(path, LyricsParser.MaxContentLength, token).ConfigureAwait(false);
                        string content = LyricsFilePolicy.ReadText(bytes);
                        locator = LyricsDocumentPolicy.FileLocatorHash(content);
                        document = _parser.Import(content, token: token, preferredLanguage: _policy.Language);
                        if (string.IsNullOrWhiteSpace(document.Original.Content)) return new(track, "source_unknown");
                        file = true;
                        selectedFilePath = path;
                        hash = Convert.ToHexString(SHA256.HashData(bytes));
                        extension = ext;
                        break;
                    }
                    break;
                case LyricsSource.Database:
                    if (snapshot.Document is null && snapshot.HasUnmaterializedLegacyLyrics)
                        return new(track, "needs_lyrics_read");
                    var state = LyricsDocumentPolicy.Classify(
                        snapshot.Document?.Original.Content, snapshot.Kind, snapshot.SourceKey, snapshot.Diagnostic);
                    switch (state)
                    {
                        case LyricsSemanticState.Cleared:
                            return new(track, "cleared");
                        case LyricsSemanticState.Instrumental:
                            return new(track, "instrumental");
                        case LyricsSemanticState.Present:
                            document = snapshot.Document;
                            automationOriginal = snapshot.Kind == LyricsDocumentPolicy.AutomationKind;
                            locator = LyricsDocumentPolicy.DatabaseLocatorHash(snapshot.Kind, snapshot.SourceKey);
                            hash = Wire.Digest(document!.Original.Content);
                            extension = LyricsFilePolicy.Extension(document.Original.Format);
                            break;
                        case LyricsSemanticState.Unsupported:
                        case LyricsSemanticState.Unavailable:
                            return new(track, "source_unknown");
                        case LyricsSemanticState.Missing:
                            break;
                    }
                    break;
                case LyricsSource.Online:
                    return new(track, "source_unknown");
            }
        }
        if (document is null) return new(track, "source_unknown");
        if (_policy.Separate) document = _parser.SeparateMixedTranslation(document, _policy.Language, token);
        bool hasDocTranslation = !string.IsNullOrWhiteSpace(document.TranslationLrc);
        if (!file && !LocalFile(snapshot.Path)) return new(track, "source_unknown");
        bool hasFileTranslation = false;
        foreach (string path in LyricsFilePolicy.TranslationNames(stem, extension, _policy.Formats))
            if (LocalFile(path)) { hasFileTranslation = true; break; }
        string translatedLrcPath = SidecarTranslatedLrcPath(snapshot.Path);
        string translatedFileStamp = LocalFile(translatedLrcPath) ? ReadFileStamp(translatedLrcPath) : "";
        string transPathHash = LyricsDocumentPolicy.CanonicalPathHash(translatedLrcPath);
        string transCanonicalKey = LyricsDocumentPolicy.PhysicalFileKey(transPathHash);

        string language = Canonical(target);
        var prepared = LyricsTranslationPipeline.Prepare(_parser, document, TimeSpan.FromTicks(snapshot.Duration).TotalMilliseconds,
            language, true, token);
        if (prepared == null) return new(track, hasDocTranslation || hasFileTranslation ? "translation_present" : "no_translatable_lines");
        if (prepared.SkippedSameLanguage) return new(track, hasDocTranslation || hasFileTranslation ? "translation_present" : "same_language");
        if (prepared.ExceedsLineLimit) return new(track, hasDocTranslation || hasFileTranslation ? "translation_present" : "too_large");

        string source = file ? "file" : automationOriginal ? "automation" : "database";
        string owner = file ? "file" : snapshot.Version ? "version" : "song";
        int id = owner == "song" ? track.SongId : track.MusicId;
        long revision = file ? 0 : snapshot.Revision;
        string origSource = file ? LyricsDocumentPolicy.SourceFile : LyricsDocumentPolicy.SourceDatabase;
        string origOwnerKind = file ? LyricsDocumentPolicy.OwnerFile : snapshot.Version ? LyricsDocumentPolicy.OwnerVersion : LyricsDocumentPolicy.OwnerSong;
        string bindingKey = LyricsDocumentPolicy.ComputeOriginalBindingKey(
            origSource, origOwnerKind, id, hash, locator, prepared.OriginalHash);
        bool writeFile = proposal?.WriteFile == true;
        bool overwrite = proposal?.Intent == "correct";
        string storage = writeFile ? "file" : "database";
        var basis = new TranslationSource(language, source, file ? "version" : owner, file ? track.MusicId : id, revision,
            prepared.OriginalHash, hash, order, locator, Storage: storage, Override: overwrite);
        if (undo)
        {
            capture?.Invoke(basis, "");
            return new(track, "undo_check");
        }

        var existingRow = snapshot.TranslationRows?.FirstOrDefault(r =>
            r.LanguageKey == language && r.OriginalBindingKey == bindingKey);
        var existingFileBinding = snapshot.TranslationRows?.FirstOrDefault(r =>
            r.StorageKind == LyricsDocumentPolicy.StorageFile &&
            string.Equals(r.TranslationPathHash, transPathHash, StringComparison.Ordinal));
        bool hasDbAccepted = existingRow is { Suppressed: 0, StorageKind: "database" } && !string.IsNullOrWhiteSpace(existingRow.TranslationLrc);
        bool hasVerifiedFileAccepted = false;
        if (existingRow is { Suppressed: 0, StorageKind: "file" } && !string.IsNullOrWhiteSpace(existingRow.TranslationFileHash) &&
            LocalFile(translatedLrcPath))
        {
            var tBytes = await ReadAsync(translatedLrcPath, LyricsParser.MaxContentLength, token).ConfigureAwait(false);
            hasVerifiedFileAccepted = string.Equals(LyricsDocumentPolicy.DigestBytes(tBytes), existingRow.TranslationFileHash, StringComparison.Ordinal);
        }

        string existingState = "missing";
        if (hasDocTranslation || hasFileTranslation || hasDbAccepted || hasVerifiedFileAccepted)
            existingState = "translation_present";
        else if (existingRow is { Suppressed: 1 })
            existingState = "cleared";
        else if (await HasCacheAsync(prepared.OriginalHash, language, token).ConfigureAwait(false))
            existingState = "translation_present";

        if (!export && proposal is null) return new(track, existingState);

        string dbTransKey = LyricsDocumentPolicy.DbTranslationKey(track.MusicId, language, bindingKey);
        var (dbTransGen, dbTransChangeId) = snapshot.StateFor(dbTransKey);
        var (fileTransGen, fileTransChangeId) = snapshot.StateFor(transCanonicalKey);
        long transGen = writeFile ? fileTransGen : dbTransGen;
        long? transChangeId = writeFile ? fileTransChangeId : dbTransChangeId;

        var lines = prepared.UniqueLines.Select(line => new Line(line.Number, line.Text)).ToArray();
        var task = new TranslationTask("", prepared.OriginalHash, hash, language, source, file ? "version" : owner,
            file ? track.MusicId : id, revision, lines, SourceOrder: order);
        // 基线同时纳入数据库与物理文件两份代次，确保 export 与后续 writeFile=true 二次纠正生成同一 TaskId。
        var baseline = JsonSerializer.Serialize(task, AutomationJson.Default.TranslationTask)
            + JsonSerializer.Serialize(grant, AutomationJson.Default.Registration)
            + FormattableString.Invariant($"{track.MusicId}|{track.SongId}|{dbTransGen}|{fileTransGen}|")
            + Wire.Digest(snapshot.Path) + locator
            + (translatedFileStamp.Length > 0 ? "|" + translatedFileStamp : "");
        if (grant.Policy.WriteUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            using var audio = AutomationIdentity.HoldAudio(snapshot.Path, local, out string stamp);
            baseline += stamp;
        }
        task = task with { TaskId = Wire.Digest(baseline) };
        if (proposal is null) return new(track, existingState, task);
        if (task.TaskId != proposal.TaskId) return new(track, "source_changed");
        if (!overwrite && existingState != "missing") return new(track, existingState);
        if (writeFile && HasHigherPriorityNonLrcTranslation(stem, extension))
            return new(track, "higher_priority_sidecar");

        var translations = new Dictionary<int, string>();
        if (proposal.Lines!.Length != lines.Length) return new(track, "invalid_proposal");
        foreach (var line in proposal.Lines)
        {
            if (line is null || line.Id < 1 || line.Id > lines.Length || !translations.TryAdd(line.Id, line.Text) ||
                string.IsNullOrWhiteSpace(line.Text) || line.Text.Length > 4096 ||
                line.Text.Any(char.IsControl) || line.Text.Contains('[')) return new(track, "invalid_proposal");
        }
        try
        {
            string translation = LyricsTranslationPipeline.ValidateTranslation(prepared, translations, token);
            LyricsFileBaseline? fileBaseline = null;
            string[]? physicalKeys = null;
            string[]? dependencyKeys = selectedFilePath != null
                ? [LyricsDocumentPolicy.PhysicalFileKey(LyricsDocumentPolicy.CanonicalPathHash(selectedFilePath))]
                : null;
            string? transFileHashAfter = null;
            TranslationRowSnapshot? retiredBinding = null;
            if (writeFile)
            {
                fileBaseline = await ReadFileBaselineAsync("translated_lrc", translatedLrcPath, token).ConfigureAwait(false);
                physicalKeys = [transCanonicalKey];
                transFileHashAfter = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(translation)));
                if (existingFileBinding != null && existingFileBinding.OriginalBindingKey != bindingKey)
                    retiredBinding = existingFileBinding;
            }
            var tPlan = new TranslationPlan(Wire.Digest(snapshot.Path), fileBaseline,
                existingRow?.TranslationLrc, null, transChangeId,
                PreviousRow: existingRow,
                RetiredFileBinding: retiredBinding,
                OriginalBindingKey: bindingKey,
                PhysicalFileKeys: physicalKeys,
                DependencyFileKeys: dependencyKeys,
                ExpectedGeneration: transGen,
                TranslationFileHashAfter: transFileHashAfter,
                TranslationPathHash: writeFile ? transPathHash : null);
            if (snapshot.SidecarUsers?.Others(null, fileBaseline) > 0) return new(track, "shared_source");
            capture?.Invoke(basis, translation);
            captureTranslationPlan?.Invoke(tPlan);
            bool overwritesExisting = overwrite && (existingState != "missing" || fileBaseline?.Existed == true);
            var preview = new LyricsPreview(storage, writeFile ? translatedLrcPath : null, overwritesExisting,
                fileBaseline?.BackupBytes, true, writeFile ? translatedLrcPath : null);
            return new(track, writeFile || overwrite ? "would_edit" : "would_translate", LyricsEdit: preview);
        }
        catch (LlmTranslationException ex)
        {
            return new(track, ex.ErrorCode == LlmErrorCode.TranslationTooLong ? "too_large" : "invalid_proposal");
        }
    }

    internal static string Canonical(string name) => LyricsDocumentPolicy.CanonicalLanguage(name);

    // 不调用播放器带清理副作用的 TryGet。只验证请求语言及既有同义键。
    private async Task<bool> HasCacheAsync(string hash, string language, CancellationToken token) =>
        await CachedTranslationAsync(hash, language, null, token).ConfigureAwait(false) != null;

    private async Task<(string Text, bool Manual)?> CachedTranslationAsync(string hash, string language,
        string? native, CancellationToken token)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { language };
        if (language == "简体中文") names.Add("zh-CN");
        if (Canonical(_policy.CacheLanguage).Equals(language, StringComparison.OrdinalIgnoreCase))
            names.Add(_policy.CacheLanguage);
        foreach (string name in names)
        {
            string key = Wire.Digest(hash + "|" + name.Trim().ToLowerInvariant());
            string path = Path.Combine(local, "LlmTranslationCache", key + ".json");
            if (!LocalFile(path)) continue;
            using var json = JsonDocument.Parse(await ReadAsync(path, 4 * LyricsParser.MaxContentLength, token).ConfigureAwait(false));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("SchemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
                !schema.TryGetInt32(out int version) || version != 1 ||
                !root.TryGetProperty("OriginalHash", out var original) || original.ValueKind != JsonValueKind.String || !original.ValueEquals(hash) ||
                !root.TryGetProperty("TargetLanguage", out var lang) || lang.ValueKind != JsonValueKind.String ||
                !name.Equals(lang.GetString(), StringComparison.OrdinalIgnoreCase) ||
                !root.TryGetProperty("TranslationLrc", out var translation) || translation.ValueKind != JsonValueKind.String ||
                !LyricsParser.IsReadableTranslationLrc(translation.GetString(), token)) throw new InvalidDataException();
            if (root.TryGetProperty("IsManualOverride", out var manual) &&
                manual.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidDataException();
            if (root.TryGetProperty("OverrideSourceHash", out var basis) &&
                basis.ValueKind is not (JsonValueKind.Null or JsonValueKind.String)) throw new InvalidDataException();
            if (LyricsTranslationPipeline.MatchesSource(manual.ValueKind == JsonValueKind.True,
                basis.ValueKind == JsonValueKind.String ? basis.GetString() : null, native))
                return (translation.GetString()!, manual.ValueKind == JsonValueKind.True);
        }
        return null;
    }

    private bool LocalFile(string path)
    {
        bool exists = IsLocalFile(path, local);
        if (!exists) absent?.Add(path);
        return exists;
    }

    internal static bool IsLocalFile(string path, string local) => LibraryLocation.IsLocalFile(path, local);

    private async Task<byte[]> ReadAsync(string path, int max, CancellationToken token)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
        sources?.Add(stream);
        await using var transient = sources == null ? stream : null;
        _ = AutomationIdentity.Key(stream.SafeFileHandle, path);
        if (stream.Length > max) throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }
}
