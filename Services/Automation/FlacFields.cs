using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace WinUIMusicPlayer.Services.Automation;

// 仅重建 Vorbis comment 块。未选中的注释保持字节、大小写和顺序，封面等其他块及帧数据不经标签库重编码。
internal static class FlacFields
{
    private const int Maximum = 0xFFFFFF;

    internal static void Write(FileStream stream, Dictionary<string, string> fields, CancellationToken token, bool validateOnly)
    {
        Span<byte> header = stackalloc byte[4];
        stream.Position = 0;
        stream.ReadExactly(header);
        if (!header.SequenceEqual("fLaC"u8)) throw new InvalidDataException("unsupported_format");
        long start = 0, last = 0;
        int oldLength = 0;
        bool isLast = false;
        for (int block = 0; block < 4096; block++)
        {
            token.ThrowIfCancellationRequested();
            last = stream.Position;
            stream.ReadExactly(header);
            int type = header[0] & 127;
            int length = BinaryPrimitives.ReadInt32BigEndian(header) & Maximum;
            if (stream.Position + length > stream.Length || type == 127 || block == 0 && (type != 0 || length != 34))
                throw new InvalidDataException("unsupported_format");
            if (type == 4)
            {
                if (start != 0) throw new InvalidDataException("unsupported_tag");
                start = last;
                oldLength = length;
                isLast = header[0] >= 128;
            }
            stream.Position += length;
            if (header[0] >= 128) break;
            if (block == 4095) throw new InvalidDataException("unsupported_format");
        }
        byte[] old = new byte[oldLength];
        long end = stream.Position;
        bool append = start == 0;
        if (append)
        {
            start = end;
            isLast = true;
        }
        else
        {
            stream.Position = start + 4;
            stream.ReadExactly(old);
            end = stream.Position;
        }

        using var updated = Comments(old, fields);
        int size = checked((int)updated.Length);
        if (size > Maximum) throw new InvalidDataException("too_large");
        long delta = start + 4 + size - end;
        if (stream.Length + delta > AudioTags.Limit) throw new InvalidDataException("media_size_limit");
        if (validateOnly) return;
        if (append)
        {
            stream.Position = last;
            stream.WriteByte((byte)(header[0] & 127));
        }
        AudioTags.Shift(stream, end, delta, token);
        stream.Position = start;
        BinaryPrimitives.WriteInt32BigEndian(header, size);
        header[0] = (byte)(isLast ? 132 : 4);
        stream.Write(header);
        stream.Write(updated.GetBuffer(), 0, size);
    }

    private static MemoryStream Comments(ReadOnlySpan<byte> input, Dictionary<string, string> fields)
    {
        var output = new MemoryStream(input.Length + 1024);
        if (input.IsEmpty) WriteString(output, "Sincerus"u8);
        else WriteString(output, ReadString(ref input));
        int count = input.IsEmpty ? 0 : ReadNumber(ref input);
        if (count > input.Length / 4) throw new InvalidDataException("invalid_comments");
        long offset = output.Position;
        WriteNumber(output, 0);
        var written = new HashSet<string>();
        for (int i = 0; i < count; i++)
        {
            var raw = ReadString(ref input);
            int equals = raw.IndexOf((byte)'=');
            if (equals <= 0 || equals > 256) throw new InvalidDataException("invalid_comments");
            string key = Encoding.ASCII.GetString(raw[..equals]);
            string field = key.ToUpperInvariant() switch
            {
                "TITLE" => "title", "ALBUM" => "album", "ARTIST" => "artist", "GENRE" => "genre",
                "ALBUMARTIST" or "ALBUM ARTIST" => "albumArtist", "DATE" or "YEAR" => "year",
                "TRACKNUMBER" => "trackNumber", "DISCNUMBER" => "diskNumber", "COMPOSER" => "composer",
                "LYRICIST" => "lyricist", "CONDUCTOR" => "conductor", "CATALOGNUMBER" => "catalogNumber",
                _ => ""
            };
            if (!fields.TryGetValue(field, out var replacement))
            {
                WriteString(output, raw);
                continue;
            }
            if (!written.Add(field)) throw new InvalidDataException("unsupported_tag");
            var value = raw[(equals + 1)..];
            if (field == "year" && value.Length > 4) throw new InvalidDataException("date_precision");
            int slash = value.IndexOf((byte)'/');
            if (field is "trackNumber" or "diskNumber" && slash >= 0)
                replacement += Encoding.UTF8.GetString(value[slash..]);
            WriteString(output, Encoding.UTF8.GetBytes(key + "=" + replacement));
        }
        if (!input.IsEmpty) throw new InvalidDataException("invalid_comments");
        foreach (var (field, value) in fields)
        {
            if (written.Contains(field)) continue;
            string key = field switch { "year" => "DATE", "diskNumber" => "DISCNUMBER", _ => field.ToUpperInvariant() };
            WriteString(output, Encoding.UTF8.GetBytes(key + "=" + value));
            count++;
        }
        output.Position = offset;
        WriteNumber(output, count);
        return output;
    }

    private static int ReadNumber(ref ReadOnlySpan<byte> input)
    {
        if (input.Length < 4) throw new InvalidDataException("invalid_comments");
        int size = BinaryPrimitives.ReadInt32LittleEndian(input);
        if (size < 0) throw new InvalidDataException("invalid_comments");
        input = input[4..];
        return size;
    }

    private static ReadOnlySpan<byte> ReadString(ref ReadOnlySpan<byte> input)
    {
        int length = ReadNumber(ref input);
        if (length > input.Length) throw new InvalidDataException("invalid_comments");
        var result = input[..length];
        input = input[length..];
        return result;
    }

    private static void WriteNumber(Stream output, int number)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, number);
        output.Write(buffer);
    }

    private static void WriteString(Stream output, ReadOnlySpan<byte> content)
    {
        WriteNumber(output, content.Length);
        output.Write(content);
    }
}
