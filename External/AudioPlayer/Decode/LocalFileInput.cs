using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Microsoft.Win32.SafeHandles;

namespace AudioPlayer.Decode;

/// <summary>本地播放专用 FFmpeg AVIO。探测和封面定位直接读取，选定音轨后才按码率启用预读。
/// 回调只在解码线程执行，文件句柄一直保留到所有后台读取结束。</summary>
internal sealed unsafe class LocalFileInput : IDisposable
{
    private readonly SafeFileHandle _file;
    private readonly long _length;
    private readonly CancellationToken _token;
    private GCHandle _handle;
    private AVIOContext* _io;
    private long _position;
    private LocalReadAhead? _ahead;
    private CancellationTokenRegistration _registration;
    internal LocalReadAhead? ReadAhead => _ahead;
    private volatile bool _cancelled;

    private LocalFileInput(SafeFileHandle file, long length, CancellationToken token)
    {
        _file = file;
        _length = length;
        _token = token;
    }

    internal static bool IsLocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//")) return false;
        try
        {
            return new DriveInfo(path).DriveType is DriveType.Fixed or DriveType.Removable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal static LocalFileInput? TryOpen(string path, CancellationToken token)
    {
        if (!IsLocalPath(path)) return null;
        SafeFileHandle? file = null;
        try
        {
            file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                FileOptions.Asynchronous);
            long length = RandomAccess.GetLength(file);
            if (length < 2 * LocalReadAhead.BlockBytes) return null;
            var input = new LocalFileInput(file, length, token);
            file = null;
            return input;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
        finally { file?.Dispose(); }
    }

    internal AVFormatContext* AllocateContext()
    {
        const int size = 32768;
        _handle = GCHandle.Alloc(this);
        byte* buffer = (byte*)ffmpeg.av_malloc(size);
        if (buffer == null) throw new OutOfMemoryException();
        _io = ffmpeg.avio_alloc_context(buffer, size, 0, (void*)GCHandle.ToIntPtr(_handle),
            new avio_alloc_context_read_packet_func { Pointer = (nint)(delegate* unmanaged[Cdecl]<void*, byte*, int, int>)&Read },
            default, new avio_alloc_context_seek_func { Pointer = (nint)(delegate* unmanaged[Cdecl]<void*, long, int, long>)&Seek });
        if (_io == null)
        {
            ffmpeg.av_free(buffer);
            throw new OutOfMemoryException();
        }
        var fmt = ffmpeg.avformat_alloc_context();
        if (fmt == null) throw new OutOfMemoryException();
        fmt->pb = _io;
        fmt->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
        return fmt;
    }

    internal void EnableReadAhead(AVFormatContext* format, int stream)
    {
        if (_ahead != null) return;
        long rate = format->streams[stream]->codecpar->bit_rate;
        _ahead = LocalReadAhead.TryCreate(_length, _position, rate > 0 ? rate : format->bit_rate, ReadAsync);
        if (_ahead == null) return;
        if (_token.CanBeCanceled)
            _registration = _token.UnsafeRegister(static state => ((LocalReadAhead)state!).Cancel(), _ahead);
        _ahead.Start();
    }

    private ValueTask<int> ReadAsync(Memory<byte> buffer, long offset, CancellationToken token)
        => RandomAccess.ReadAsync(_file, buffer, offset, token);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Read(void* opaque, byte* buffer, int size)
    {
        try
        {
            var input = (LocalFileInput)GCHandle.FromIntPtr((nint)opaque).Target!;
            if (input._cancelled || input._token.IsCancellationRequested) return ffmpeg.AVERROR_EXIT;
            var destination = new Span<byte>(buffer, size);
            int count = input._ahead != null ? input._ahead.Read(destination)
                : RandomAccess.Read(input._file, destination, input._position);
            if (count == 0) return ffmpeg.AVERROR_EOF;
            input._position += count;
            return count;
        }
        catch (OperationCanceledException) { return ffmpeg.AVERROR_EXIT; }
        catch { return ffmpeg.AVERROR(5); } // EIO
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long Seek(void* opaque, long offset, int origin)
    {
        try
        {
            var input = (LocalFileInput)GCHandle.FromIntPtr((nint)opaque).Target!;
            origin &= ~ffmpeg.AVSEEK_FORCE;
            if (origin == ffmpeg.AVSEEK_SIZE) return input._length;
            long position = origin switch
            {
                0 => offset,
                1 => checked(input._position + offset),
                2 => checked(input._length + offset),
                _ => -1
            };
            if (position < 0) return ffmpeg.AVERROR(22);
            input._ahead?.Seek(position);
            input._position = position;
            return position;
        }
        catch { return ffmpeg.AVERROR(22); } // EINVAL
    }

    internal void Cancel()
    {
        _cancelled = true;
        _ahead?.Cancel();
    }

    public void Dispose()
    {
        if (_io != null)
        {
            var io = _io;
            _io = null;
            ffmpeg.av_free(io->buffer);
            ffmpeg.avio_context_free(&io);
        }
        if (_handle.IsAllocated) _handle.Free();
        _registration.Dispose();
        try { _ahead?.Dispose(); }
        finally { _file.Dispose(); }
    }
}
