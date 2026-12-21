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

internal sealed class LyricTasks(string local, Registration grant, string target,
    Action<TranslationSource, string>? capture = null, bool undo = false,
    List<FileStream>? sources = null, HashSet<string>? absent = null,
    Action<LyricsPlan>? captureLyrics = null, Action<TranslationPlan>? captureTranslationPlan = null)
{
    private readonly LyricsParser _parser = new();
    private readonly ReadPolicy _policy = grant.Policy;

    internal static bool IsDatabaseBackedAutomationLyrics(TrackSnapshot snapshot)
    {
        if (snapshot.AutomationDocument == null || snapshot.AutomationLyricsChangeId == null ||
            string.IsNullOrWhiteSpace(snapshot.AutomationLyricsSource)) return false;
        try
        {
            var source = JsonSerializer.Deserialize(snapshot.AutomationLyricsSource, AutomationJson.Default.AutomationLyricsSource);
            return source != null && !source.Instrumental && source.Storage != "file" && source.PathHash == Wire.Digest(snapshot.Path);
        }
        catch (JsonException) { return false; }
    }

    internal static bool IsDatabaseBackedInstrumental(TrackSnapshot snapshot)
    {
        if (snapshot.AutomationDocument != null || snapshot.AutomationLyricsChangeId == null ||
            string.IsNullOrWhiteSpace(snapshot.AutomationLyricsSource)) return false;
        try
        {
            var source = JsonSerializer.Deserialize(snapshot.AutomationLyricsSource, AutomationJson.Default.AutomationLyricsSource);
            return source is { Instrumental: true, Storage: not "file" } && source.PathHash == Wire.Digest(snapshot.Path);
        }
        catch (JsonException) { return false; }
    }

    internal static string SidecarLrcPath(string audioPath) => Path.ChangeExtension(audioPath, ".lrc");
    internal static string SidecarTranslatedLrcPath(string audioPath) =>
        Path.Combine(Path.GetDirectoryName(audioPath)!, Path.GetFileNameWithoutExtension(audioPath) + "_Translated.lrc");

    private sealed record OriginalInspection(string Source, string? FilePath, string? FileHash,
        bool Cleared, bool SourceUnknown, string Locator);

    private async Task<OriginalInspection> InspectOriginalAsync(TrackSnapshot snapshot, CancellationToken token)
    {
        LyricsDocument? document = null;
        string source = "none";
        string? filePath = null;
        string? fileHash = null;
        bool cleared = false;
        bool sourceUnknown = false;
        string locator = "";
        string stem = Path.ChangeExtension(snapshot.Path, null)!;
        string order = LyricsSourcePriority.NormalizeOrder(_policy.Sources);
        string[] formats = LyricsFilePolicy.Extensions(_policy.Formats);

        for (int i = 0; i < LyricsSourcePriority.Count && document is null && !cleared; i++)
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
                        locator = Convert.ToHexString(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(content.AsSpan())));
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
                    if (snapshot.Document is not null && !LyricsSnapshot.IsAutomaticSource(snapshot.Kind, snapshot.SourceKey))
                    {
                        if (string.IsNullOrWhiteSpace(snapshot.Document.Original.Content))
                        {
                            cleared = snapshot.Kind == "User";
                            if (!cleared) sourceUnknown = true;
                            break;
                        }
                        document = snapshot.Document;
                        source = "database";
                        locator = Wire.Digest(snapshot.Kind + "\n" + snapshot.SourceKey);
                        fileHash = Wire.Digest(document.Original.Content);
                        break;
                    }
                    if (snapshot.Kind == "User" && snapshot.Document is not null && string.IsNullOrWhiteSpace(snapshot.Document.Original.Content))
                    {
                        cleared = true;
                        break;
                    }
                    if (IsDatabaseBackedAutomationLyrics(snapshot))
                    {
                        document = snapshot.AutomationDocument;
                        source = "automation";
                        locator = Wire.Digest("automation\n" + snapshot.Track.MusicId);
                        fileHash = Wire.Digest(document!.Original.Content);
                    }
                    break;
                case LyricsSource.Online:
                    break;
            }
        }
        if (document is null && !cleared && !sourceUnknown && IsDatabaseBackedInstrumental(snapshot))
        {
            source = "instrumental";
            locator = Wire.Digest("instrumental\n" + snapshot.Track.MusicId);
        }
        return new(source, filePath, fileHash, cleared, sourceUnknown, locator);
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

    internal async Task<ReadItem> ResolveOriginalMissingAsync(TrackSnapshot snapshot, CancellationToken token)
    {
        try
        {
            if (!LocalFile(snapshot.Path)) return new(snapshot.Track, "source_unknown");
            var info = await InspectOriginalAsync(snapshot, token).ConfigureAwait(false);
            if (info.Cleared) return new(snapshot.Track, "cleared");
            if (info.Source == "instrumental") return new(snapshot.Track, "instrumental");
            if (info.Source != "none") return new(snapshot.Track, "original_present");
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
            // FFmpeg 按路径重新打开文件，转码期间禁止源被替换，避免将新内容缓存到旧基线。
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
        string lrcStamp = LocalFile(lrcPath) ? ReadFileStamp(lrcPath) : "";
        string translatedStamp = LocalFile(translatedPath) ? ReadFileStamp(translatedPath) : "";
        string format = Path.GetExtension(snapshot.Path).TrimStart('.').ToLowerInvariant();
        long durationMs = Math.Max(0, (long)TimeSpan.FromTicks(snapshot.Duration).TotalMilliseconds);
        string existingSource = info.Cleared ? "cleared" : info.SourceUnknown ? "source_unknown" : info.Source;
        string baseline = FormattableString.Invariant($"audio|{snapshot.Track.MusicId}|{snapshot.Track.SongId}|")
            + audioStamp + "|" + Wire.Digest(snapshot.Path) + "|" + existingSource + "|" + (info.FileHash ?? "") + "|"
            + info.Locator + "|" + lrcStamp + "|" + translatedStamp + "|"
            + FormattableString.Invariant($"{snapshot.AutomationLyricsGeneration}|{snapshot.TranslationGeneration}|")
            + order + "|" + JsonSerializer.Serialize(grant, AutomationJson.Default.Registration);
        return (new AudioTask(Wire.Digest(baseline), snapshot.Path, format, durationMs, sizeBytes,
            existingSource, info.FilePath, order), info, audioStamp);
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
            if (info.SourceUnknown) return new(track, "source_unknown");
            if (snapshot.HasDependentTranslation) return new(track, "translation_dependency");
            bool writeFile = proposal.WriteFile == true;
            bool overwrite = proposal.Intent == "correct";
            bool instrumental = proposal.Instrumental == true;
            string order = LyricsSourcePriority.NormalizeOrder(_policy.Sources);
            string pathHash = Wire.Digest(snapshot.Path);
            if (instrumental)
            {
                if (writeFile || proposal.Translation != null)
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
                    snapshot.AutomationDocument?.Original.Content, snapshot.AutomationLyricsSource, snapshot.AutomationLyricsChangeId,
                    snapshot.TranslationLrc, snapshot.TranslationSource, snapshot.TranslationChangeId);
                captureLyrics?.Invoke(instPlan);
                return new(track, "would_mark_instrumental", LyricsEdit: instPreview);
            }
            string stem = Path.ChangeExtension(snapshot.Path, null)!;
            string lrcPath = SidecarLrcPath(snapshot.Path);
            string translatedPath = SidecarTranslatedLrcPath(snapshot.Path);
            bool lrcExists = LocalFile(lrcPath);
            bool translatedExists = LocalFile(translatedPath);
            bool hasExistingTranslation = translatedExists || snapshot.TranslationChangeId != null && snapshot.TranslationSource != null;
            if (!overwrite)
            {
                if (info.Cleared) return new(track, "cleared");
                if (info.Source == "instrumental") return new(track, "instrumental");
                if (info.Source != "none") return new(track, "original_present");
                if (writeFile && lrcExists) return new(track, "original_present");
                if (proposal.Translation != null && hasExistingTranslation) return new(track, "translation_present");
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
            string language = Canonical(target);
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
                string lrcBytesHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedLyrics)));
                string locatorHash = writeFile
                    ? Convert.ToHexString(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(normalizedLyrics.AsSpan())))
                    : Wire.Digest("automation\n" + track.MusicId);
                string tSource = writeFile ? "file" : "automation";
                long tRevision = writeFile ? 0 : snapshot.AutomationLyricsGeneration + 1;
                translationSource = new(language, tSource, "version", track.MusicId, tRevision,
                    originalHash, writeFile ? lrcBytesHash : Wire.Digest(normalizedLyrics), order, locatorHash,
                    Storage: writeFile ? "file" : "database", Override: overwrite);
            }

            if (writeFile && translatedExists && normalizedTranslation == null)
            {
                var bytes = await ReadAsync(translatedPath, LyricsParser.MaxContentLength, token).ConfigureAwait(false);
                if (!_parser.CanAlignTranslation(parsedDoc, LyricsFilePolicy.ReadText(bytes), token))
                    return new(track, "translation_misaligned");
            }

            LyricsFileBaseline[]? files = null;
            long? backupBytes = null;
            if (writeFile)
            {
                var list = new List<LyricsFileBaseline>(2);
                list.Add(await ReadFileBaselineAsync("lrc", lrcPath, token).ConfigureAwait(false));
                if (normalizedTranslation != null)
                    list.Add(await ReadFileBaselineAsync("translated_lrc", translatedPath, token).ConfigureAwait(false));
                files = list.ToArray();
                backupBytes = files.Sum(f => f.BackupBytes);
            }

            string storage = writeFile ? "file" : "database";
            var lyricsSource = new AutomationLyricsSource(storage, info.Source, info.FileHash, order, pathHash, Override: overwrite);
            bool overwritesExisting = overwrite && (info.Source != "none" || writeFile && lrcExists || normalizedTranslation != null && hasExistingTranslation);
            var preview = new LyricsPreview(storage, writeFile ? lrcPath : null, overwritesExisting, backupBytes,
                normalizedTranslation != null, writeFile && normalizedTranslation != null ? translatedPath : null);
            var plan = new LyricsPlan(pathHash, lyricsSource, normalizedLyrics, (int)parsedDoc.Original.Format,
                normalizedTranslation, translationSource, files,
                snapshot.AutomationDocument?.Original.Content, snapshot.AutomationLyricsSource, snapshot.AutomationLyricsChangeId,
                snapshot.TranslationLrc, snapshot.TranslationSource, snapshot.TranslationChangeId);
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
                        locator = Convert.ToHexString(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(content.AsSpan())));
                        document = _parser.Import(content, token: token, preferredLanguage: _policy.Language);
                        if (string.IsNullOrWhiteSpace(document.Original.Content)) return new(track, "source_unknown");
                        file = true;
                        hash = Convert.ToHexString(SHA256.HashData(bytes));
                        extension = ext;
                        break;
                    }
                    break;
                case LyricsSource.Database:
                    if (snapshot.Document is not null && !LyricsSnapshot.IsAutomaticSource(snapshot.Kind, snapshot.SourceKey))
                    {
                        document = snapshot.Document;
                        locator = Wire.Digest(snapshot.Kind + "\n" + snapshot.SourceKey);
                        hash = Wire.Digest(document.Original.Content);
                        extension = LyricsFilePolicy.Extension(document.Original.Format);
                        break;
                    }
                    if (snapshot.Kind != "User" && IsDatabaseBackedAutomationLyrics(snapshot))
                    {
                        document = snapshot.AutomationDocument;
                        automationOriginal = true;
                        locator = Wire.Digest("automation\n" + track.MusicId);
                        hash = Wire.Digest(document!.Original.Content);
                        extension = LyricsFilePolicy.Extension(document.Original.Format);
                        break;
                    }
                    return new(track, "source_unknown");
                case LyricsSource.Online:
                    return new(track, "source_unknown");
            }
        }
        if (document is null) return new(track, "source_unknown");
        if (string.IsNullOrWhiteSpace(document.Original.Content)) return new(track, "cleared");
        if (_policy.Separate) document = _parser.SeparateMixedTranslation(document, _policy.Language, token);
        bool hasDocTranslation = !string.IsNullOrWhiteSpace(document.TranslationLrc);
        if (!file && !LocalFile(snapshot.Path)) return new(track, "source_unknown");
        bool hasFileTranslation = false;
        foreach (string path in LyricsFilePolicy.TranslationNames(stem, extension, _policy.Formats))
            if (LocalFile(path)) { hasFileTranslation = true; break; }
        string translatedLrcPath = SidecarTranslatedLrcPath(snapshot.Path);
        string translatedFileStamp = LocalFile(translatedLrcPath) ? ReadFileStamp(translatedLrcPath) : "";

        string language = Canonical(target);
        var prepared = LyricsTranslationPipeline.Prepare(_parser, document, TimeSpan.FromTicks(snapshot.Duration).TotalMilliseconds,
            language, true, token);
        if (prepared == null) return new(track, hasDocTranslation || hasFileTranslation ? "translation_present" : "no_translatable_lines");
        if (prepared.SkippedSameLanguage) return new(track, hasDocTranslation || hasFileTranslation ? "translation_present" : "same_language");
        if (prepared.ExceedsLineLimit) return new(track, hasDocTranslation || hasFileTranslation ? "translation_present" : "too_large");

        string source = file ? "file" : automationOriginal ? "automation" : "database";
        string owner = file || automationOriginal || snapshot.Version ? "version" : "song";
        int id = owner == "version" ? track.MusicId : track.SongId;
        long revision = file ? 0 : automationOriginal ? snapshot.AutomationLyricsGeneration : snapshot.Revision;
        bool writeFile = proposal?.WriteFile == true;
        bool overwrite = proposal?.Intent == "correct";
        string storage = writeFile ? "file" : "database";
        var basis = new TranslationSource(language, source, owner, id, revision, prepared.OriginalHash, hash, order, locator,
            Storage: storage, Override: overwrite);
        if (undo)
        {
            capture?.Invoke(basis, "");
            return new(track, "undo_check");
        }

        string existingState = "missing";
        if (hasDocTranslation || hasFileTranslation) existingState = "translation_present";
        else if (await HasCacheAsync(prepared.OriginalHash, language, token).ConfigureAwait(false)) existingState = "translation_present";
        else if (snapshot.TranslationSource != null)
        {
            // Comparison ignores the newly proposed storage/override flags when checking existing ownership.
            var existingBasis = JsonSerializer.Deserialize(snapshot.TranslationSource, AutomationJson.Default.TranslationSource);
            existingState = existingBasis != null && existingBasis.Language == language &&
                existingBasis.Source == source && existingBasis.OwnerKind == owner && existingBasis.OwnerId == id &&
                existingBasis.MatchesRevision(revision) && existingBasis.OriginalHash == prepared.OriginalHash &&
                existingBasis.SourceHash == hash && existingBasis.SourceOrder == order && existingBasis.LocatorHash == locator
                ? "translation_present" : "translation_source_changed";
        }
        if (!export && proposal is null) return new(track, existingState);

        var lines = prepared.UniqueLines.Select(line => new Line(line.Number, line.Text)).ToArray();
        var task = new TranslationTask("", prepared.OriginalHash, hash, language, source, owner, id, revision, lines,
            SourceOrder: order);
        var baseline = JsonSerializer.Serialize(task, AutomationJson.Default.TranslationTask)
            + JsonSerializer.Serialize(grant, AutomationJson.Default.Registration)
            + FormattableString.Invariant($"{track.MusicId}|{track.SongId}|{snapshot.TranslationGeneration}|")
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
            if (writeFile)
                fileBaseline = await ReadFileBaselineAsync("translated_lrc", translatedLrcPath, token).ConfigureAwait(false);
            var tPlan = new TranslationPlan(Wire.Digest(snapshot.Path), fileBaseline,
                snapshot.TranslationLrc, snapshot.TranslationSource, snapshot.TranslationChangeId);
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

    internal static string Canonical(string name) => name.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ||
        name == "简体中文" ? "简体中文" : name;

    // 不调用播放器带清理副作用的 TryGet。只验证请求语言及既有同义键。
    private async Task<bool> HasCacheAsync(string hash, string language, CancellationToken token)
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
                basis.ValueKind == JsonValueKind.String ? basis.GetString() : null, null)) return true;
        }
        return false;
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
        if (stream.Length > max) throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }
}
