using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace WinUIMusicPlayer.Services;

/// <summary>后台串行访问。重启只复用徽标判断，播放和展开始终独立校验控制包。</summary>
internal sealed class MqaBadgeCache(Func<string>? directory)
{
    // 检测规则或定长记录布局变化时递增。
    private const int Version = 1;
    private const int Capacity = 4096;
    private const int RecordBytes = 16 + 3 * sizeof(long) + 1;
    private const int DigestBytes = 32;
    private const int MinBytes = sizeof(int) + DigestBytes;
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly Queue<Guid> _order = new();
    private string? _file;
    private bool _loaded;
    internal bool Dirty { get; private set; }

    internal readonly record struct Stamp(long Length, long Written, long Created);
    private readonly record struct Entry(Stamp Stamp, bool Detected);

    internal static Guid Key(string path)
    {
        // 只保留路径 SHA-256 前 128 位，避免缓存暴露文件名。
        Span<byte> hash = stackalloc byte[DigestBytes];
        SHA256.HashData(MemoryMarshal.AsBytes(path.AsSpan()), hash);
        return new Guid(hash[..16]);
    }

    internal bool? Find(Guid key, Stamp stamp)
    {
        if (!_loaded)
        {
            _loaded = true;
            if (directory != null)
            {
                try
                {
                    _file = Path.Combine(directory(), "MqaBadges.bin");
                    Load(_file);
                }
                catch (Exception)
                {
                    _entries.Clear();
                    _order.Clear();
                }
            }
        }
        return _entries.TryGetValue(key, out var entry) && entry.Stamp == stamp ? entry.Detected : null;
    }

    internal void Store(Guid key, Stamp stamp, bool detected)
    {
        if (!_entries.ContainsKey(key))
        {
            if (_order.Count >= Capacity) _entries.Remove(_order.Dequeue());
            _order.Enqueue(key);
        }
        _entries[key] = new(stamp, detected);
        Dirty = _file != null;
    }

    private void Load(string path)
    {
        using var input = File.OpenRead(path);
        long size = input.Length;
        if (size is < MinBytes or > MinBytes + Capacity * RecordBytes || (size - MinBytes) % RecordBytes != 0) return;
        var bytes = new byte[(int)size];
        input.ReadExactly(bytes);
        int end = bytes.Length - DigestBytes;
        if (!SHA256.HashData(bytes.AsSpan(0, end)).AsSpan().SequenceEqual(bytes.AsSpan(end))) return;
        using var reader = new BinaryReader(new MemoryStream(bytes, writable: false));
        if (reader.ReadInt32() != Version) return;
        Span<byte> key = stackalloc byte[16];
        while (reader.BaseStream.Position < end)
        {
            reader.BaseStream.ReadExactly(key);
            var id = new Guid(key);
            var stamp = new Stamp(reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64());
            _entries.Add(id, new(stamp, reader.ReadBoolean()));
            _order.Enqueue(id);
        }
    }

    internal void Flush()
    {
        if (_file == null || !Dirty) return;
        Dirty = false;
        string temp = _file + ".tmp";
        try
        {
            using var data = new MemoryStream(MinBytes + _order.Count * RecordBytes);
            using var writer = new BinaryWriter(data);
            writer.Write(Version);
            Span<byte> key = stackalloc byte[16];
            foreach (var id in _order)
            {
                var entry = _entries[id];
                id.TryWriteBytes(key);
                writer.Write(key);
                writer.Write(entry.Stamp.Length);
                writer.Write(entry.Stamp.Written);
                writer.Write(entry.Stamp.Created);
                writer.Write(entry.Detected);
            }
            writer.Write(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
            File.WriteAllBytes(temp, data.GetBuffer().AsSpan(0, (int)data.Length));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception)
        {
            // 缓存可重建，磁盘不可写时保留内存结果。
            try { File.Delete(temp); } catch (Exception) { }
        }
    }
}
