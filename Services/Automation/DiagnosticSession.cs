using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinUIMusicPlayer.Services.Automation;

// 文件检查续页专用临时文件，与主库、设置及播放缓存分离。仅保留检查所需 ID、状态、长度和摘要。
// 授权绑定在客户端游标中。文件只接受按位置认证的块，不解释为 SQL、路径或命令。
internal sealed class DiagnosticSession : IDisposable
{
    private const long MaxBytes = 64 * 1024 * 1024;
    private const int MaxSessions = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int HeaderBytes = sizeof(int) + NonceBytes + TagBytes;
    private readonly AutomationContext context;
    private readonly string scope;
    private readonly string id;
    private readonly long expiry;
    private readonly FileStream file;
    private readonly byte[] key;
    private readonly AesGcm cipher;
    private readonly long start;
    private readonly long initialLength;
    private bool continued;
    private bool keep;
    private bool disposed;
    internal bool IsNew { get; }
    internal string State { get; }
    internal long Length => file.Length - start;
    internal long Position { get; private set; }

    private DiagnosticSession(AutomationContext context, string scope, string id, FileStream file,
        byte[] key, long expiry, string? state)
    {
        this.context = context;
        this.scope = scope;
        this.id = id;
        this.file = file;
        this.key = key;
        this.expiry = expiry;
        cipher = new(key, TagBytes);
        start = file.Position;
        initialLength = file.Length;
        IsNew = state == null;
        State = state ?? "";
    }

    private static InvalidDataException Invalid() => new("invalid_cursor");
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal static DiagnosticSession Open(AutomationContext context, string scope, string? cursor)
    {
        context.Token.ThrowIfCancellationRequested();
        AutomationCommands.Authorize(AutomationCommands.Describe(context.Query), context.Grant);
        string directory = Path.Combine(context.Local, "LibraryAutomation", "Checks");
        string id;
        long expiry, expectedLength = 0;
        byte[] key;
        string? state = null;
        if (cursor == null)
        {
            id = Guid.NewGuid().ToString("N");
            key = RandomNumberGenerator.GetBytes(32);
            expiry = Now + 6 * 3600;
        }
        else
        {
            string token = AutomationCursor.Decode(context.Grant, "check.1|" + scope, cursor);
            if (token.Split('|', 5) is not [var name, var expiration, var size, var secret, var position] ||
                !Guid.TryParseExact(name, "N", out _) || name.Length != 32 ||
                !long.TryParse(expiration, NumberStyles.None, CultureInfo.InvariantCulture, out expiry) || expiry <= Now ||
                !long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out expectedLength) || expectedLength > MaxBytes ||
                secret.Length != 64 || secret.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0) throw Invalid();
            id = name;
            state = position;
            key = Convert.FromHexString(secret);
        }

        if (!LibraryLocation.IsLocalFile(directory, context.Local))
        {
            if (cursor != null) throw Invalid();
            Directory.CreateDirectory(directory);
            if (!LibraryLocation.IsLocalFile(directory, context.Local)) throw new InvalidDataException("unsupported_location");
        }

        string path = Path.Combine(directory, id + ".check");
        // 只有回收凭证独立于库和授权代次，不能用于解密或续作其它会话。
        var owner = context.Grant with { InstanceId = "", PhysicalKey = "", GrantRevision = 0, PolicyRevision = 0 };
        using var gate = cursor == null ? Reserve(directory, context, owner) : null;
        var stream = OpenFile(path, cursor == null);
        try
        {
            if (!LibraryLocation.IsLocalFile(path, context.Local)) throw Invalid();
            string identity = AutomationIdentity.Key(stream.SafeFileHandle, path);
            if (cursor == null)
            {
                // 新建文件独占到提交，写入期间即使进程退出也由系统删除。
                if (!MarkDeletion(stream)) throw new InvalidDataException("storage_error");
                var proof = AutomationCursor.Encode(owner, "check.owner|" + identity, expiry.ToString(CultureInfo.InvariantCulture));
                using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                writer.Write(proof);
            }
            else if (stream.Length != expectedLength || OwnerExpiry(stream, owner, identity) != expiry) throw Invalid();
            return new(context, scope, id, stream, key, expiry, state);
        }
        catch
        {
            if (cursor == null) MarkDeletion(stream);
            stream.Dispose();
            throw;
        }
    }

    private static FileStream Reserve(string directory, AutomationContext context, Registration owner)
    {
        FileStream gate;
        try
        {
            gate = new(Path.Combine(directory, ".reserve"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException) { throw new InvalidDataException("owner_busy"); }
        try
        {
            int count = 0;
            foreach (var path in Directory.EnumerateFiles(directory, "*.check"))
            {
                context.Token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) continue;
                try
                {
                    if (!LibraryLocation.IsLocalFile(path, context.Local)) continue;
                    using var file = OpenFile(path, false);
                    string identity = AutomationIdentity.Key(file.SafeFileHandle, path);
                    long expiry;
                    try { expiry = OwnerExpiry(file, owner, identity); }
                    catch (InvalidDataException)
                    {
                        // 缺少有效回收凭证的残片无法认领，不删除也不占用会话名额。
                        continue;
                    }
                    if (expiry <= Now && MarkDeletion(file)) continue;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    // 其它进程正在使用的会话仍计入配额。
                }
                if (++count >= MaxSessions) throw new InvalidDataException("owner_busy");
            }
            return gate;
        }
        catch
        {
            gate.Dispose();
            throw;
        }
    }

    private static long OwnerExpiry(FileStream stream, Registration owner, string identity)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int length;
        try { length = reader.Read7BitEncodedInt(); }
        catch (Exception error) when (error is FormatException or EndOfStreamException) { throw Invalid(); }
        if (length is < 1 or > 4096) throw Invalid();
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw Invalid();
        var value = AutomationCursor.Decode(owner, "check.owner|" + identity, Encoding.ASCII.GetString(bytes));
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long expiry) ? expiry : throw Invalid();
    }

    internal void Append(ReadOnlySpan<byte> payload)
    {
        context.Token.ThrowIfCancellationRequested();
        if (payload.Length is 0 or > Wire.MaxBytes || file.Length + HeaderBytes + payload.Length > MaxBytes)
            throw new InvalidDataException("too_large");
        Span<byte> header = stackalloc byte[HeaderBytes];
        Span<byte> offset = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(offset, Length);
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        var nonce = header.Slice(sizeof(int), NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        byte[] encrypted = GC.AllocateUninitializedArray<byte>(payload.Length);
        cipher.Encrypt(nonce, payload, encrypted, header[^TagBytes..], offset);
        file.Position = file.Length;
        file.Write(header);
        file.Write(encrypted);
    }

    internal IEnumerable<byte[]> Read(long offset = 0)
    {
        long end = Length;
        if (offset < 0 || offset > end) throw Invalid();
        Position = offset;
        byte[] header = new byte[HeaderBytes];
        byte[] associated = new byte[sizeof(long)];
        while (offset < end)
        {
            context.Token.ThrowIfCancellationRequested();
            if (offset + HeaderBytes > end) throw Invalid();
            file.Position = start + offset;
            file.ReadExactly(header);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 1 or > Wire.MaxBytes || offset + HeaderBytes + length > end) throw Invalid();
            byte[] bytes = GC.AllocateUninitializedArray<byte>(length);
            file.ReadExactly(bytes);
            BinaryPrimitives.WriteInt64LittleEndian(associated, offset);
            try
            {
                cipher.Decrypt(header.AsSpan(sizeof(int), NonceBytes), bytes, header.AsSpan(HeaderBytes - TagBytes),
                    bytes, associated);
            }
            catch (CryptographicException) { throw Invalid(); }
            offset += HeaderBytes + length;
            Position = offset;
            yield return bytes;
        }
    }

    internal string Continue(string state)
    {
        context.Token.ThrowIfCancellationRequested();
        if (Now >= expiry) throw Invalid();
        file.Flush();
        string value = FormattableString.Invariant($"{id}|{expiry}|{file.Length}|{Convert.ToHexString(key)}|{state}");
        string cursor = AutomationCursor.Encode(context.Grant, "check.1|" + scope, value);
        if (cursor.Length > 4096) throw new InvalidDataException("too_large");
        continued = true;
        return cursor;
    }

    internal void Commit()
    {
        if (!continued) return;
        if (IsNew && !MarkDeletion(file, false)) throw new InvalidDataException("storage_error");
        keep = true;
    }

    // 续页仅追加块。移交执行端前回退到上次交付给客户端的长度，保留原游标。
    internal void Rollback()
    {
        if (IsNew) return;
        if (file.Length > initialLength)
        {
            file.SetLength(initialLength);
            file.Flush();
        }
        keep = true;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            cipher.Dispose();
            CryptographicOperations.ZeroMemory(key);
            if (!keep) MarkDeletion(file);
        }
        finally { file.Dispose(); }
    }

    private static FileStream OpenFile(string path, bool create)
    {
        var handle = CreateFileW(path, 0xC0010000, 0, 0, create ? 1 : 3, 0x00200000, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error == 32) throw new InvalidDataException("owner_busy");
            throw create ? new InvalidDataException("storage_error") : Invalid();
        }
        try { return new FileStream(handle, FileAccess.ReadWrite); }
        catch { handle.Dispose(); throw; }
    }

    private static bool MarkDeletion(FileStream stream, bool delete = true)
    {
        int disposition = delete ? 1 : 0;
        return SetFileInformationByHandle(stream.SafeFileHandle, 4, ref disposition, sizeof(int));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, int share, IntPtr security,
        int mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref int data, int length);
}
