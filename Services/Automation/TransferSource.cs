using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BassPlayerIpc.Shared;
using SQLitePCL;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class ArtActions
{
    internal static async Task<byte[]?> TransferCoverAsync(AutomationContext context, int id, string? path, string? key)
    {
        var asset = SongAsset(context.Local, CacheRoot(context), context.DatabaseDirectory, id, path, key);
        if (asset.Status != "cached" || asset.Path == null) return null;
        try
        {
            using var file = Open(context.Local, asset.Path);
            var bytes = await ReadBytesAsync(file, context.Token).ConfigureAwait(false);
            if (!Matches(asset.Expected, Convert.ToHexString(SHA256.HashData(bytes)), bytes)) return null;
            return bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 }) ||
                bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? bytes : null;
        }
        catch (Exception error) when (Unreadable(error)) { return null; }
    }
}

// 每次预演和提交各自持有。路径计数只决定是否值得保留句柄，命中仍须校验本次新开句柄的物理身份。
internal sealed class TransferInputs : IDisposable
{
    private readonly Dictionary<string, int> _remaining = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (FileStream Guard, string Stamp, string Hash, TransferAudio Audio)> _held =
        new(StringComparer.OrdinalIgnoreCase);

    private TransferInputs() { }

    internal static TransferInputs Create(sqlite3 db, int[] ids, CancellationToken token)
    {
        var inputs = new TransferInputs();
        if (ids.Length < 2) return inputs;
        // 保留重复歌单项，额外查询只取共享路径，不延长歌词/元数据快照的生命周期。
        string values = string.Join(',', Enumerable.Repeat("(?)", ids.Length));
        using var rows = new BatchSql(db, $"""
            WITH selected(Id) AS (VALUES {values})
            SELECT m.Path FROM selected s JOIN Music m ON m.Id=s.Id WHERE COALESCE(m.SourceId,0)=0
            """, ids.Cast<object?>().ToArray());
        while (rows.Next(token))
        {
            if (rows.Text(0) is not { Length: > 0 } path) continue;
            inputs._remaining[path] = inputs._remaining.GetValueOrDefault(path) + 1;
        }
        return inputs;
    }

    internal static async ValueTask<(string Hash, TransferAudio Audio)> InspectAsync(FileStream file, string stamp,
        string local, CancellationToken token, TransferInputs? inputs = null)
    {
        token.ThrowIfCancellationRequested();
        string path = file.Name;
        int left = inputs?._remaining.GetValueOrDefault(path) ?? 0;
        if (left > 0)
        {
            inputs!._remaining[path] = --left;
            if (inputs._held.TryGetValue(path, out var entry))
            {
                if (stamp != entry.Stamp || AutomationIdentity.Stamp(entry.Guard, path) != stamp)
                    throw new InvalidDataException("source_changed");
                if (left == 0)
                {
                    inputs._held.Remove(path);
                    entry.Guard.Dispose();
                }
                return (entry.Hash, entry.Audio);
            }
        }

        string hash = await TransferStorage.HashAsync(file, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var audio = TransferAudio.Probe(path);
        token.ThrowIfCancellationRequested();
        if (AutomationIdentity.Stamp(file, path) != stamp) throw new InvalidDataException("source_changed");
        if (left > 0)
        {
            // 第二个只读句柄在当前句柄释放前取得，跨 32 项分页连续禁止写入和替换。
            var guard = AutomationIdentity.HoldAudio(path, local, out string current);
            if (current != stamp)
            {
                guard.Dispose();
                throw new InvalidDataException("source_changed");
            }
            inputs!._held.Add(path, (guard, stamp, hash, audio));
        }
        return (hash, audio);
    }

    public void Dispose()
    {
        foreach (var entry in _held.Values) entry.Guard.Dispose();
        _held.Clear();
    }
}

internal static partial class TransferActions
{
    private sealed record Entry(int Id, int? EntryId, bool Missing);
    private sealed record Source(TrackSnapshot Row, string CuePath, long Start, long End, int Rate,
        string? Cover, string? Hash, string Revision)
    {
        internal TrackInfo Track => Row.Track;
        internal bool Cue => Row.CueTrackNo > 0;
        internal string Extension => Path.GetExtension(Row.Path).TrimStart('.').ToLowerInvariant();
        internal string Stem => Cue ? UsbExportPaths.GetCueTrackFileStem(CuePath, Row.CueTrackNo, Track.Title)
            : Path.GetFileNameWithoutExtension(UsbExportPaths.GetFileName(Path.GetFileName(Row.Path)));
        internal AudioInput Input => new(Row.Path, Cue ? new AudioSampleRange(Start, End, Rate) : null);

        internal string Target(TransferCommand command, bool fallback = false)
        {
            if (command.Output != null) return command.Output;
            string stem = command.Convert ? Path.Combine(command.OutputDir!, Stem) :
                UsbExportPaths.GetRelativeFileStem(Track.Artist, Track.Album, Stem);
            return stem + "." + (fallback || command.Codec == "original" ? Extension : command.Extension);
        }
    }

    private static List<Entry> Entries(sqlite3 db, TransferCommand command, CancellationToken token)
    {
        if (command.PlaylistId is not int id)
            return (command.MusicIds ?? [command.MusicId!.Value]).Select(music => new Entry(music, null, false)).ToList();
        if (BatchSql.Scalar(db, "SELECT 1 FROM PlayList WHERE Id=?", id) == null)
            throw new InvalidDataException("playlist_not_found");
        var result = AutomationCollectionQueries.ReadEntryDetails(db, id, token, TransferCommand.Maximum + 1)
            .Select(row => new Entry(row.ResolvedMusicId ?? row.MusicId, row.EntryId, row.IsUnavailable)).ToList();
        if (result.Count > TransferCommand.Maximum) throw new InvalidDataException("too_large");
        return result;
    }

    // 按页复用歌词快照和版本规则。原文、封面及本地源路径不进入任务明细。
    private static Dictionary<int, Source> Sources(sqlite3 db, AutomationContext context, int[] ids)
    {
        var reader = new LibraryReader(new Query("transfer"), context.Grant);
        reader.Capture(db, false, ids);
        if (reader.NextCursor != null) throw new InvalidDataException("too_large");
        var tracks = reader.Tracks.ToDictionary(t => t.Track.MusicId);
        var result = new Dictionary<int, Source>();
        string marks = string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)));
        using var extra = new BatchSql(db, $"""
            SELECT Id,CuePath,StartSample,EndSample,SampleRate,CoverOverridePath,ImageHash FROM Music WHERE Id IN ({marks})
            """);
        while (extra.Next(context.Token))
        {
            int id = extra.Int(0);
            if (!tracks.TryGetValue(id, out var row)) continue;
            var revision = Wire.Digest(string.Join('\0', JsonSerializer.Serialize(row.Track, AutomationJson.Default.TrackInfo),
                row.Path, row.Kind, row.Revision.ToString(CultureInfo.InvariantCulture), row.Pending.ToString(),
                extra.Text(1), extra.Text(2), extra.Text(3), extra.Text(4), extra.Text(5), extra.Text(6),
                row.Document?.Original.Content, row.Document?.TranslationLrc, row.Document?.PronunciationLrc,
                row.LyricContext?.Online?.Revision.ToString(CultureInfo.InvariantCulture),
                string.Join('|', row.TranslationRows!.Select(t => t.Revision.ToString(CultureInfo.InvariantCulture)))));
            result[id] = new(row, extra.Text(1) ?? "", extra.Number(2), extra.Number(3), extra.Int(4),
                extra.Text(5), extra.Text(6), revision);
        }
        return result;
    }

    private sealed record Material(TransferAudio Audio, ConversionMetadata? Metadata, LyricOutput[] Sidecars,
        string Digest, long Estimate, int Frequency, int Gain, string[] Warnings, string Cover, string Lyrics);

    private static async Task<Material> ReadMaterialAsync(AutomationContext context, TransferCommand command, Source source,
        FileStream file, string stamp, TransferInputs? inputs = null)
    {
        var token = context.Token;
        if (!MusicFileTypes.Contains(Path.GetExtension(source.Row.Path))) throw new InvalidDataException("unsupported_format");
        source.Input.Validate();
        var (hash, audio) = await TransferInputs.InspectAsync(file, stamp, context.Local, token, inputs).ConfigureAwait(false);
        if (source.Cue && (source.Rate != audio.Rate || source.End > audio.Samples))
            throw new InvalidDataException("invalid_cue");
        long duration = source.Cue ? (source.End - source.Start) * 1000 / source.Rate : audio.DurationMs;
        bool ds = source.Extension is "dsf" or "dff";
        int frequency = 0;
        int gain = 0;
        if (ds && command.Codec != "original")
        {
            var settings = SavedSettings.Execute(new("get", Keys: ["audio.dsdPcmFreq", "audio.dsdGain"]),
                context.Local, null, token).Settings!.Items!;
            frequency = settings[0].Value.ValueKind == JsonValueKind.Number ? settings[0].Value.GetInt32() : 88200;
            gain = settings[1].Value.ValueKind == JsonValueKind.Number ? settings[1].Value.GetInt32() : 6;
        }

        bool basic = command.Tags != "none" && command.Codec is not ("wav" or "original");
        bool preserve = basic && command.Tags == "preserve";
        bool sidecars = command.Lyrics is "original" or "all";
        var warnings = new List<string>();
        if (command.Tags != "none" && command.Codec == "wav") warnings.Add("wav_tags_omitted");
        if (preserve && command.Codec == "mp3") warnings.Add("mp3_lyrics_omitted");
        if (basic)
        {
            foreach (var (field, value) in source.Track.Fields!)
                if (!string.IsNullOrWhiteSpace(value) && field is "albumArtist" or "genre" or "composer" or "lyricist" or "conductor" or "catalogNumber")
                    warnings.Add("omitted_" + field);
        }
        LyricOutput[] outputs = [];
        string? lyrics = null;
        if (preserve && command.Codec != "mp3" || sidecars)
        {
            string language = LyricTasks.Canonical(context.Grant.Policy.CacheLanguage);
            var tasks = new LyricTasks(context.Local, context.Grant, language.Length == 0 ? "简体中文" : language);
            var request = new LyricCommand("lyrics export-lrc", source.Track.MusicId,
                Layout: command.Lyrics == "all" ? "separate" : "original");
            var resolved = await tasks.ResolveDocumentAsync(source.Row, request, token).ConfigureAwait(false);
            if (sidecars) outputs = tasks.Inspect(resolved, request, token).Outputs ?? [];
            if (preserve && command.Codec != "mp3" && resolved.Composed != null)
                lyrics = new LyricsParser().ExportLrc(resolved.Composed);
            if (resolved.Unreadable) warnings.Add("lyrics_unreadable");
        }
        byte[]? cover = preserve ? await ArtActions.TransferCoverAsync(context, source.Track.MusicId, source.Cover, source.Hash)
            .ConfigureAwait(false) : null;
        if (preserve && cover == null && (!string.IsNullOrEmpty(source.Cover) || !string.IsNullOrEmpty(source.Hash)))
            warnings.Add("cover_unavailable");
        int Field(string key) => int.TryParse(source.Track.Fields![key], CultureInfo.InvariantCulture, out int n) ? n : 0;
        var metadata = !basic ? null : new ConversionMetadata
        {
            Title = source.Track.Title, Artist = source.Track.Artist, Album = source.Track.Album,
            DiscNumber = Field("diskNumber"), TrackNumber = Field("trackNumber") is > 0 and var track ? track : source.Row.CueTrackNo,
            Year = Field("year"), CoverBytes = cover, Lyrics = lyrics
        };
        long estimate = command.Codec == "original" ? file.Length :
            (command.Lossy ? duration * command.Rate / 8 : duration * Math.Max(48000, ds ? frequency : audio.Rate) * audio.Channels * 4 / 1000)
                + 65536 + 2 * (cover?.Length ?? 0) + (lyrics == null ? 0 : Encoding.UTF8.GetByteCount(lyrics));
        if (command.Fallback == "original") estimate = Math.Max(file.Length, estimate);
        string digest = Wire.Digest(string.Join('\0', source.Revision, stamp, hash, command.Codec, command.Tags,
            command.Rate.ToString(CultureInfo.InvariantCulture), frequency.ToString(CultureInfo.InvariantCulture),
            gain.ToString(CultureInfo.InvariantCulture), lyrics, cover == null ? null : Convert.ToHexString(SHA256.HashData(cover))));
        return new(audio, metadata, outputs, digest, estimate, frequency, gain, warnings.ToArray(),
            cover != null ? "embedded" : preserve ? "unavailable" : "omitted",
            lyrics != null ? "embedded" : preserve && command.Codec != "mp3" ? "unavailable" : "omitted");
    }
}
