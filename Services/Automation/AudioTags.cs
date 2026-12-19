using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using ATL;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

// ATL 只接收受控句柄，绝不以文件名打开原件写入。文件级操作仅开放已验证音频区间的格式。
internal static class AudioTags
{
    internal const long Limit = 512L * 1024 * 1024;

    private static Track Open(FileStream stream, string path, bool writing)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (writing ? extension is not (".flac" or ".mp3") : !MusicFileTypes.Contains(extension))
            throw new InvalidDataException("unsupported_format");
        if (stream.Length <= 0 || writing && stream.Length > Limit) throw new InvalidDataException("media_size_limit");
        stream.Position = 0;
        var track = new Track(stream, extension);
        if (track.SampleRate <= 0 || !double.IsFinite(track.DurationMs) || track.DurationMs <= 0)
            throw new InvalidDataException("unsupported_format");
        return track;
    }

    internal static void ValidateWritable(FileStream stream)
    {
        const FileAttributes unsupported = FileAttributes.Encrypted | FileAttributes.Offline | FileAttributes.ReadOnly |
            FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.SparseFile;
        if ((File.GetAttributes(stream.SafeFileHandle) & unsupported) != 0)
            throw new InvalidDataException("unsupported_attributes");
    }

    internal static Dictionary<string, string> Read(FileStream stream, string path,
        Dictionary<string, string>? proposed, CancellationToken token)
    {
        try
        {
            if (proposed != null) ValidateWritable(stream);
            var track = Open(stream, path, proposed != null);
            if (proposed != null)
            {
                ValidateAudioRegion(stream, track);
                ProcessFields(stream, path, track, proposed, token, validateOnly: true);
            }
            return Values(track);
        }
        catch (Exception ex) when (ex is not (InvalidDataException or OperationCanceledException or OutOfMemoryException))
        {
            throw new InvalidDataException("needs_tag_read", ex);
        }
    }

    private static Dictionary<string, string> Values(Track track)
    {
        static string Number(int? number) => number is > 0 ? number.Value.ToString(CultureInfo.InvariantCulture) : "";
        var values = new Dictionary<string, string>
        {
            ["year"] = Number(track.Year), ["trackNumber"] = Number(track.TrackNumber), ["diskNumber"] = Number(track.DiscNumber),
            ["title"] = track.Title ?? "", ["artist"] = track.Artist ?? "", ["album"] = track.Album ?? "",
            ["albumArtist"] = track.AlbumArtist?.Trim() ?? "", ["genre"] = track.Genre?.Trim() ?? "",
            ["composer"] = track.Composer?.Trim() ?? "", ["lyricist"] = track.Lyricist?.Trim() ?? "",
            ["conductor"] = track.Conductor?.Trim() ?? "", ["catalogNumber"] = track.CatalogNumber?.Trim() ?? ""
        };
        if (values.Values.Any(v => v.Length > 4096)) throw new InvalidDataException("too_large");
        return values;
    }

    internal static void Copy(FileStream input, FileStream output, CancellationToken token)
    {
        input.Position = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = input.Read(buffer);
                if (count == 0) return;
                output.Write(buffer, 0, count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    // 同目录临时文件就地移动尾部，按移动方向分块复制，避免装入整首音频。
    internal static void Shift(FileStream copy, long start, long delta, CancellationToken token)
    {
        if (delta == 0) return;
        long end = copy.Length;
        if (start > end || start + delta < 0 || end + delta > Limit) throw new InvalidDataException("media_size_limit");
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            if (delta > 0) copy.SetLength(end + delta);
            while (end > start)
            {
                token.ThrowIfCancellationRequested();
                int size = (int)Math.Min(buffer.Length, end - start);
                long offset = delta > 0 ? end - size : start;
                copy.Position = offset;
                copy.ReadExactly(buffer.AsSpan(0, size));
                copy.Position = offset + delta;
                copy.Write(buffer, 0, size);
                if (delta > 0) end -= size;
                else start += size;
            }
            if (delta < 0) copy.SetLength(end + delta);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    // 预演和暂存使用同一解析器在只读句柄上计算补丁，格式不支持时不产生待审批任务。
    private static void ProcessFields(FileStream stream, string path, Track track,
        Dictionary<string, string> fields, CancellationToken token, bool validateOnly)
    {
        token.ThrowIfCancellationRequested();
        if (track.Chapters.Count != 0) throw new InvalidDataException("unsupported_chapters");
        if (fields.ContainsKey("year") && track.Date is DateTime date &&
            (date.Month != 1 || date.Day != 1 || date.TimeOfDay != TimeSpan.Zero))
            throw new InvalidDataException("date_precision");
        if (Path.GetExtension(path).Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            Id3Fields.Write(stream, track, fields, token, validateOnly);
        else FlacFields.Write(stream, fields, token, validateOnly);
    }

    internal static void Edit(FileStream copy, string path, Dictionary<string, string> fields, CancellationToken token)
    {
        try
        {
            var track = Open(copy, path, true);
            var expected = Values(track);
            var guard = Guard(copy, track, token);
            foreach (var pair in fields) expected[pair.Key] = pair.Value;
            ProcessFields(copy, path, track, fields, token, validateOnly: false);
            copy.Flush(true);
            var saved = Open(copy, path, true);
            if (Values(saved).Any(pair => pair.Value != expected[pair.Key]) || Guard(copy, saved, token) != guard)
                throw new InvalidDataException("tag_verification_failed");
        }
        catch (Exception ex) when (ex is not (InvalidDataException or OperationCanceledException or OutOfMemoryException))
        {
            throw new InvalidDataException("tag_write_failed", ex);
        }
    }

    private static void ValidateAudioRegion(FileStream stream, Track track)
    {
        var info = track.TechnicalInformation;
        if (info == null || info.AudioDataOffset < 0 || info.AudioDataSize <= 0 ||
            info.AudioDataOffset > stream.Length - info.AudioDataSize)
            throw new InvalidDataException("unsupported_format");
    }

    private static string Guard(FileStream stream, Track track, CancellationToken token)
    {
        ValidateAudioRegion(stream, track);
        var info = track.TechnicalInformation;
        string hash = Hash(stream, token, info.AudioDataOffset, info.AudioDataSize);
        var tags = new StringBuilder(hash);
        void Add(string? value) => tags.Append('|').Append(value?.Length ?? 0).Append(':').Append(value);
        Add(FormattableString.Invariant($"{track.SampleRate}|{track.BitDepth}|{track.TrackTotal}|{track.DiscTotal}|{track.BPM}|{track.OriginalReleaseDate:O}|{track.PublishingDate:O}|{track.Popularity}"));
        foreach (var value in new[] { track.Comment, track.OriginalAlbum, track.OriginalArtist, track.Copyright,
            track.Description, track.Publisher, track.InvolvedPeople, track.ProductId, track.ISRC, track.AudioSourceUrl,
            track.SortAlbum, track.SortAlbumArtist, track.SortArtist, track.SortTitle, track.Group, track.SeriesTitle,
            track.SeriesPart, track.LongDescription, track.Language, track.EncodedBy, track.Encoder })
            Add(value);
        foreach (var field in track.AdditionalFields.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            Add(field.Key);
            Add(field.Value);
        }
        foreach (var cover in track.EmbeddedPictures)
        {
            Add(cover.Description);
            Add(cover.PicType.ToString());
            Add(Convert.ToHexString(SHA256.HashData(cover.PictureData)));
        }
        foreach (var lyric in track.Lyrics)
        {
            Add(lyric.Description);
            Add(lyric.LanguageCode);
            Add(lyric.UnsynchronizedLyrics);
            foreach (var line in lyric.SynchronizedLyrics)
            {
                Add(FormattableString.Invariant($"{line.TimestampStart}|{line.TimestampEnd}"));
                Add(line.Text);
            }
        }
        return Wire.Digest(tags.ToString());
    }

    internal static string Hash(FileStream stream, CancellationToken token, long start = 0, long? count = null)
    {
        if (stream.Length > Limit) throw new InvalidDataException("media_size_limit");
        stream.Position = start;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            long left = count ?? stream.Length;
            while (left != 0)
            {
                token.ThrowIfCancellationRequested();
                int size = (int)Math.Min(left, buffer.Length);
                stream.ReadExactly(buffer.AsSpan(0, size));
                hash.AppendData(buffer, 0, size);
                left -= size;
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
