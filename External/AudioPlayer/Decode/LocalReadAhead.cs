using System.Buffers;
using System.Runtime.InteropServices;

namespace AudioPlayer.Decode;

/// <summary>按文件绝对偏移寻址的字节环。仅解码器消费，后台最多一个在途读取。
/// 满环时没有常驻工作线程。异步 I/O 与解码器复制使用互不重叠的区间。</summary>
internal sealed class LocalReadAhead : IDisposable
{
    internal const int BlockBytes = 256 * 1024;
    internal const int FileLimit = 8 * 1024 * 1024;
    internal const int ProcessLimit = 2 * FileLimit;
    private static int _reserved;
    internal static int ReservedBytes => Volatile.Read(ref _reserved);

    private readonly object _gate = new();
    private readonly Func<Memory<byte>, long, CancellationToken, ValueTask<int>> _read;
    private readonly CancellationTokenSource _stop = new();
    private readonly Storage _storage;
    private readonly long _length;
    private long _position, _end;
    private Task _worker = Task.CompletedTask;
    private bool _running, _disposed;
    private Exception? _failure;
    internal int Capacity { get; }
    internal int BufferedBytes { get { lock (_gate) return (int)(_end - _position); } }
    private volatile bool _low;
    internal bool NeedsData => _low;

    internal void Start()
    {
        lock (_gate) ScheduleRefill();
    }

    internal static LocalReadAhead? TryCreate(long length, long position, long bitsPerSecond,
        Func<Memory<byte>, long, CancellationToken, ValueTask<int>> read)
    {
        if (length < 2 * BlockBytes || position < 0 || position > length) return null;
        long target = bitsPerSecond > 0 ? Math.Min(bitsPerSecond, FileLimit * 8L) * 6 / 8 : 1024 * 1024;
        int bytes = (int)Math.Min(length, Math.Clamp((target + BlockBytes - 1) / BlockBytes * BlockBytes,
            2 * BlockBytes, FileLimit));
        int used;
        do
        {
            used = ReservedBytes;
            if (bytes > ProcessLimit - used) return null;
        } while (Interlocked.CompareExchange(ref _reserved, used + bytes, used) != used);

        try { return new(length, position, bytes, read); }
        catch (OutOfMemoryException)
        {
            Interlocked.Add(ref _reserved, -bytes);
            return null;
        }
    }

    private LocalReadAhead(long length, long position, int bytes,
        Func<Memory<byte>, long, CancellationToken, ValueTask<int>> read)
    {
        _length = length;
        _position = _end = position;
        Capacity = bytes;
        _read = read;
        _storage = new Storage(bytes);
    }

    internal void Seek(long position)
    {
        lock (_gate)
        {
            // 前向定位可复用尚未消费的部分。跨窗口定位只改游标，待下一次真实读取再补充。
            if (position < _position || position > _end) _end = position;
            _position = position;
            _failure = null;
            _low = false;
        }
    }

    internal int Read(Span<byte> destination)
    {
        lock (_gate)
        {
            while (_position == _end)
            {
                _stop.Token.ThrowIfCancellationRequested();
                if (_failure != null) throw new IOException("Local audio read failed.", _failure);
                if (_position >= _length) return 0;
                ScheduleRefill();
                Monitor.Wait(_gate);
            }
            _stop.Token.ThrowIfCancellationRequested();
            int start = (int)(_position % Capacity);
            int count = Math.Min(destination.Length, (int)(_end - _position));
            int first = Math.Min(count, Capacity - start);
            var data = _storage.GetSpan();
            data.Slice(start, first).CopyTo(destination);
            if (first < count) data[..(count - first)].CopyTo(destination[first..]);
            _position += count;
            ScheduleRefill();
            return count;
        }
    }

    // 按批次唤醒，避免每个 FFmpeg 小包都提交 I/O 或分配任务。
    private void ScheduleRefill()
    {
        if (_failure != null || _end >= _length || _stop.IsCancellationRequested) return;
        if (_end - _position < Capacity / 4) _low = true;
        if (_running || Capacity - (_end - _position) < BlockBytes) return;
        _running = true;
        _worker = FillAsync();
    }

    private async Task FillAsync()
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        while (true)
        {
            long offset;
            int index, count;
            lock (_gate)
            {
                offset = _end;
                int free = Capacity - (int)(_end - _position);
                if (_stop.IsCancellationRequested || offset >= _length || free < BlockBytes)
                {
                    _running = false;
                    return;
                }
                index = (int)(offset % Capacity);
                count = (int)Math.Min(Math.Min(BlockBytes, Capacity - index), _length - offset);
            }

            int received = 0;
            Exception? error = null;
            try
            {
                received = await _read(_storage.Memory.Slice(index, count), offset, _stop.Token).ConfigureAwait(false);
                if (received <= 0 || received > count) error = new EndOfStreamException("Local audio file changed.");
            }
            catch (Exception ex) { error = ex; }

            lock (_gate)
            {
                // seek 期间旧请求仍拥有写入区。直到它完成，不能向新窗口发布旧数据或旧错误。
                if (offset != _end) continue;
                if (error == null) _end += received;
                else _failure = error;
                if (error != null || _end == _length || _end - _position >= Capacity / 2) _low = false;
                Monitor.PulseAll(_gate);
                if (error != null)
                {
                    _running = false;
                    return;
                }
            }
        }
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_disposed || _stop.IsCancellationRequested) return;
            _low = false;
            _stop.Cancel();
            Monitor.PulseAll(_gate);
        }
    }

    public void Dispose()
    {
        // 由解码线程在 FFmpeg 关闭后调用。取消请求本身不代表系统已停止写入。
        lock (_gate)
        {
            if (_disposed) return;
            Cancel();
            _disposed = true;
        }
        try { _worker.GetAwaiter().GetResult(); }
        finally
        {
            ((IDisposable)_storage).Dispose();
            Interlocked.Add(ref _reserved, -Capacity);
            _stop.Dispose();
        }
    }

    // 同一块原生内存直接用于重叠文件读取，避免逐曲分配、固定大型托管数组或额外中转复制。
    private sealed unsafe class Storage(int size) : MemoryManager<byte>
    {
        private byte* _buffer = (byte*)NativeMemory.Alloc((nuint)size);
        public override Span<byte> GetSpan() => new(_buffer, size);
        public override MemoryHandle Pin(int elementIndex = 0)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)elementIndex, (uint)size);
            return new MemoryHandle(_buffer + elementIndex);
        }
        public override void Unpin() { }
        protected override void Dispose(bool disposing)
        {
            NativeMemory.Free(_buffer);
            _buffer = null;
        }
    }
}
