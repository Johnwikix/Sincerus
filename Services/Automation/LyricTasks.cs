using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Llm;
using WinUIMusicPlayer.Services.Lyrics;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed class LyricTasks(string local, Registration grant, string target,
    Action<TranslationSource, string>? capture = null, bool undo = false,
    List<FileStream>? sources = null, HashSet<string>? absent = null)
{
    private readonly LyricsParser _parser = new();
    private readonly ReadPolicy _policy = grant.Policy;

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
        LyricsDocument? document = null;
        bool file = false;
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
                    if (snapshot.Document is null || LyricsSnapshot.IsAutomaticSource(snapshot.Kind, snapshot.SourceKey))
                        return new(track, "source_unknown");
                    document = snapshot.Document;
                    locator = Wire.Digest(snapshot.Kind + "\n" + snapshot.SourceKey);
                    hash = Wire.Digest(document.Original.Content);
                    extension = LyricsFilePolicy.Extension(document.Original.Format);
                    break;
                case LyricsSource.Online:
                    return new(track, "source_unknown");
            }
        }
        if (document is null) return new(track, "source_unknown");
        if (string.IsNullOrWhiteSpace(document.Original.Content)) return new(track, "cleared");
        if (_policy.Separate) document = _parser.SeparateMixedTranslation(document, _policy.Language, token);
        if (!string.IsNullOrWhiteSpace(document.TranslationLrc)) return new(track, "translation_present");
        if (!file && !LocalFile(snapshot.Path)) return new(track, "source_unknown");
        foreach (string path in LyricsFilePolicy.TranslationNames(stem, extension, _policy.Formats))
            if (LocalFile(path)) return new(track, "translation_present");

        string language = Canonical(target);
        var prepared = LyricsTranslationPipeline.Prepare(_parser, document, TimeSpan.FromTicks(snapshot.Duration).TotalMilliseconds,
            language, true, token);
        if (prepared == null) return new(track, "no_translatable_lines");
        if (prepared.SkippedSameLanguage) return new(track, "same_language");
        if (prepared.ExceedsLineLimit) return new(track, "too_large");
        if (await HasCacheAsync(prepared.OriginalHash, language, token).ConfigureAwait(false))
            return new(track, "translation_present");


        string source = file ? "file" : "database";
        string owner = file || snapshot.Version ? "version" : "song";
        int id = owner == "version" ? track.MusicId : track.SongId;
        long revision = file ? 0 : snapshot.Revision;
        var basis = new TranslationSource(language, source, owner, id, revision, prepared.OriginalHash, hash, order, locator);
        if (undo)
        {
            capture?.Invoke(basis, "");
            return new(track, "undo_check");
        }
        if (snapshot.TranslationSource != null)
            return new(track, snapshot.TranslationSource == BatchJson.Serialize(basis) ? "translation_present" : "translation_source_changed");
        if (!export && proposal is null) return new(track, "missing");
        var lines = prepared.UniqueLines.Select(line => new Line(line.Number, line.Text)).ToArray();
        var task = new TranslationTask("", prepared.OriginalHash, hash, language, source, owner, id, revision, lines,
            SourceOrder: order);
        var baseline = JsonSerializer.Serialize(task, AutomationJson.Default.TranslationTask)
            + JsonSerializer.Serialize(grant, AutomationJson.Default.Registration)
            + FormattableString.Invariant($"{track.MusicId}|{track.SongId}|{snapshot.TranslationGeneration}|")
            + Wire.Digest(snapshot.Path) + locator;
        if (grant.Policy.WriteUntil > 0)
        {
            using var audio = AutomationIdentity.HoldAudio(snapshot.Path, out string stamp);
            baseline += stamp;
        }
        task = task with { TaskId = Wire.Digest(baseline) };
        if (proposal is null) return new(track, "missing", task);
        if (task.TaskId != proposal.TaskId) return new(track, "source_changed");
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
            capture?.Invoke(basis, translation);
        }
        catch (LlmTranslationException ex)
        {
            return new(track, ex.ErrorCode == LlmErrorCode.TranslationTooLong ? "too_large" : "invalid_proposal");
        }
        return new(track, "would_translate");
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
            return true;
        }
        return false;
    }

    private bool LocalFile(string path)
    {
        bool exists = IsLocalFile(path, local);
        if (!exists) absent?.Add(path);
        return exists;
    }

    internal static bool IsLocalFile(string path, string local)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathRooted(path) || path.Length < 3 || path[1] != ':' ||
            new DriveInfo(path[..3]).DriveType != DriveType.Fixed) throw new InvalidDataException();
        string full = Path.GetFullPath(path);
        // MSIX 的 LocalState 本身可以是系统重解析点。只信任系统给当前包返回的根，
        // 根下的每个路径分量仍须通过检查。
        int start = full.StartsWith(local + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? local.Length + 1 : 3;
        for (int i = start; i <= full.Length; i++)
        {
            if (i < full.Length && full[i] != Path.DirectorySeparatorChar) continue;
            try
            {
                if ((File.GetAttributes(full[..i]) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                    throw new InvalidDataException();
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
        return true;
    }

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
