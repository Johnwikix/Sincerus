using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using ATL;

namespace WinUIMusicPlayer.Services.Automation;

// 通用标签保存会把部分 TXXX 歌词转换为 USLT。MP3 仅替换选中的简单文字帧，其余帧原样保留。
// 对同步转义、扩展头、压缩、加密及重复目标帧不尝试重新编码。
internal static class Id3Fields
{
    private const int MaxTag = 16 * 1024 * 1024;

    internal static void Write(FileStream copy, Track track, Dictionary<string, string> fields, CancellationToken token, bool validateOnly)
    {
        copy.Position = 0;
        Span<byte> header = stackalloc byte[10];
        copy.ReadExactly(header);
        bool present = header[..3].SequenceEqual("ID3"u8);
        if (present && (header[3] is not (3 or 4) || header[4] != 0 || header[5] != 0))
            throw new InvalidDataException("unsupported_id3");
        int oldSize = present ? Size(header[6..], true) : 0;
        if (oldSize > MaxTag || oldSize + 10 > copy.Length) throw new InvalidDataException("unsupported_id3");
        if (!present) "ID3\x04\0\0"u8.CopyTo(header);
        bool v4 = header[3] == 4;
        var values = new Dictionary<string, string>();
        foreach (var (key, value) in fields)
        {
            string code = key switch
            {
                "year" => v4 ? "TDRC" : "TYER",
                "title" => "TIT2", "artist" => "TPE1", "album" => "TALB", "albumArtist" => "TPE2",
                "genre" => "TCON", "composer" => "TCOM", "lyricist" => "TEXT", "conductor" => "TPE3",
                "diskNumber" => "TPOS", "trackNumber" => "TRCK",
                _ => throw new InvalidDataException("unsupported_tag")
            };
            int? total = code == "TRCK" ? track.TrackTotal : code == "TPOS" ? track.DiscTotal : null;
            values.Add(code, total is > 0 ? value + "/" + total.Value.ToString(CultureInfo.InvariantCulture) : value);
        }

        byte[] old = new byte[oldSize];
        copy.ReadExactly(old);
        using var output = new MemoryStream(oldSize);
        int pos = 0;
        HashSet<string> replaced = [];
        while (pos < old.Length && old[pos] != 0)
        {
            if (old.Length - pos < 10) throw new InvalidDataException("unsupported_id3");
            var frame = old.AsSpan(pos, 10);
            string code = Encoding.ASCII.GetString(frame[..4]);
            int length = Size(frame[4..8], v4);
            if (length <= 0 || length > old.Length - pos - 10) throw new InvalidDataException("unsupported_id3");
            if (values.ContainsKey(code))
            {
                if (frame[8] != 0 || frame[9] != 0 || !replaced.Add(code))
                    throw new InvalidDataException("unsupported_id3");
                int dateLength = old[pos + 10] switch { 1 => 11, 2 => 9, _ => 5 };
                if (code == "TDRC" && length > dateLength && old.AsSpan(pos + 10 + dateLength, length - dateLength).ContainsAnyExcept((byte)0))
                    throw new InvalidDataException("date_precision");
            }
            else output.Write(old, pos, length + 10);
            pos += length + 10;
        }
        if (old.AsSpan(pos).ContainsAnyExcept((byte)0)) throw new InvalidDataException("unsupported_id3");
        Span<byte> prefix = stackalloc byte[10];
        foreach (var (code, value) in values)
        {
            prefix.Clear();
            Encoding.ASCII.GetBytes(code, prefix);
            byte[] body = v4 ? Encoding.UTF8.GetBytes(value) : Encoding.Unicode.GetBytes("\uFEFF" + value);
            WriteSize(prefix[4..8], body.Length + 1, v4);
            output.Write(prefix);
            output.WriteByte(v4 ? (byte)3 : (byte)1);
            output.Write(body);
        }
        int newSize = Math.Max(oldSize, checked((int)output.Length));
        if (newSize > MaxTag) throw new InvalidDataException("unsupported_id3");
        output.SetLength(newSize);
        int oldPrefix = present ? oldSize + 10 : 0;
        int delta = newSize + 10 - oldPrefix;
        if (copy.Length + delta > AudioTags.Limit) throw new InvalidDataException("media_size_limit");
        if (validateOnly) return;
        if (delta > 0) AudioTags.Shift(copy, oldPrefix, delta, token);
        WriteSize(header[6..], newSize, true);
        copy.Position = 0;
        copy.Write(header);
        copy.Write(output.GetBuffer(), 0, newSize);
    }

    private static int Size(ReadOnlySpan<byte> bytes, bool syncSafe)
    {
        if (!syncSafe) return BinaryPrimitives.ReadInt32BigEndian(bytes);
        int size = 0;
        foreach (byte b in bytes)
        {
            if (b >= 128) throw new InvalidDataException("unsupported_id3");
            size = (size << 7) | b;
        }
        return size;
    }

    private static void WriteSize(Span<byte> bytes, int size, bool syncSafe)
    {
        if (!syncSafe) BinaryPrimitives.WriteInt32BigEndian(bytes, size);
        else for (int i = 3; i >= 0; i--)
        {
            bytes[i] = (byte)(size & 127);
            size >>= 7;
        }
    }
}
