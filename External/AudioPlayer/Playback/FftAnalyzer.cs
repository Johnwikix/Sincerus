using BassPlayerIpc.Shared;

namespace AudioPlayer.Playback;

/// <summary>
/// 将渲染回调中的立体声 PCM 写入仅保留最新窗口的环形缓冲，
/// 并在音频线程之外计算分析窗口；渲染回调不等待此工作线程。
/// </summary>
internal sealed class FftAnalyzer : IDisposable
{
    internal const int FftSize = 1024;
    internal const int HopSize = 512;
    internal const int BinCount = FftSize / 2 + 1;

    private const int PlaybackHz = 120;
    private const int TaskbarHz = 30;
    private readonly object _publishGate = new();
    private readonly Action<FftSnapshot> _publish;
    // 仅在功能启用时分配 FFT 存储。分析器对象与播放器同生命周期，
    // 若提前分配缓冲区，会让每次播放会话都承担额外开销。
    private float[]? _leftQueue;
    private float[]? _rightQueue;
    private double[]? _leftWork;
    private double[]? _rightWork;
    private float[]? _window;
    private AutoResetEvent? _wake;
    private readonly object _lifecycleGate = new();
    // 仅 Capture 写入，偶数版本表示窗口完整。工作线程复制后复核版本。
    private int _capturing;
    private int _version;
    private int _refreshHz = PlaybackHz;
    private long _capturedGeneration;
    private long _frames;
    private long _nextFrame;
    private long _epoch;
    private long _generation;
    private long _sequence;
    private long _droppedSamples;
    private int _sampleRate;
    private int _enabled;
    private int _stopWorker;
    private int _disposed;
    private Thread? _worker;

    internal FftAnalyzer(Action<FftSnapshot> publish)
    {
        _publish = publish;
    }

    internal bool IsEnabled => Volatile.Read(ref _enabled) != 0;
    internal long DroppedSamples => Interlocked.Read(ref _droppedSamples);

    internal void SetEnabled(bool enabled, bool taskbarOnly = false)
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            Volatile.Write(ref _refreshHz, taskbarOnly ? TaskbarHz : PlaybackHz);
            if (IsEnabled == enabled) return;
            if (enabled)
            {
                EnsureBuffersLocked();
                Interlocked.Increment(ref _generation);
                Volatile.Write(ref _stopWorker, 0);
                _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "fft-analyzer" };
                _worker.Start();
                PublishUnavailable(discontinuity: true);
                Volatile.Write(ref _enabled, 1);
                return;
            }

            StopWorkerLocked();
            ReleaseBuffersLocked();
            PublishUnavailable(discontinuity: true);
        }
    }

    internal void Reset(long epoch, int sampleRate)
    {
        lock (_lifecycleGate)
        lock (_publishGate)
        {
            Interlocked.Increment(ref _generation);
            Volatile.Write(ref _epoch, Math.Max(0, epoch));
            Volatile.Write(ref _sampleRate, Math.Max(0, sampleRate));
            Interlocked.Increment(ref _generation);
            if (IsEnabled) PublishUnavailable(discontinuity: true);
        }
    }

    // 旧输出迟到的回调不允许写入新时间线。回调之间也不相互等待。
    internal void Capture(ReadOnlySpan<double> interleaved, int frames, int channels, uint channelMask,
        int sampleRate, long? epoch = null)
    {
        if (!IsEnabled || frames <= 0 || channels <= 0 || frames > interleaved.Length / channels) return;
        if (Interlocked.CompareExchange(ref _capturing, 1, 0) != 0)
        {
            // 同一时间线若确有并发写入，下一次从空窗开始，不能拼接缺失的音频。
            if (!epoch.HasValue || epoch.Value == Volatile.Read(ref _epoch))
                Interlocked.Increment(ref _generation);
            Interlocked.Add(ref _droppedSamples, frames);
            return;
        }

        try
        {
            long generation = Volatile.Read(ref _generation);
            if (!IsEnabled || (epoch.HasValue && epoch.Value != Volatile.Read(ref _epoch))
                || sampleRate != Volatile.Read(ref _sampleRate)) return;
            Interlocked.Increment(ref _version);
            if (_capturedGeneration != generation)
            {
                _capturedGeneration = generation;
                _frames = 0;
                _nextFrame = FftSize;
            }
            Append(interleaved, frames, channels);
            _frames += frames;
            bool ready = _frames >= _nextFrame;
            if (ready)
            {
                int period = Math.Max(HopSize, sampleRate / Volatile.Read(ref _refreshHz));
                // 保留不足一个周期的余数，非整倍数块不会逐次累积延迟。
                _nextFrame += ((_frames - _nextFrame) / period + 1) * period;
            }
            Volatile.Write(ref _version, _version + 1);
            if (ready) _wake!.Set();
        }
        finally
        {
            Volatile.Write(ref _capturing, 0);
        }
    }

    private void Append(ReadOnlySpan<double> interleaved, int frames, int channels)
    {
        int take = Math.Min(frames, FftSize);
        int sourceOffset = frames - take;
        long write = _frames + sourceOffset;
        float[] leftQueue = _leftQueue!;
        float[] rightQueue = _rightQueue!;
        for (int i = 0; i < take; i++)
        {
            int source = (sourceOffset + i) * channels;
            double left = interleaved[source];
            double right = channels > 1 ? interleaved[source + 1] : left;
            if (channels > 2)
            {
                double center = interleaved[source + 2] * 0.7071067811865476;
                left += center;
                right += center;
                if (channels > 3)
                {
                    double lfe = interleaved[source + 3] * 0.25;
                    left += lfe;
                    right += lfe;
                }
                for (int channel = 4; channel < channels; channel++)
                {
                    double surround = interleaved[source + channel] * 0.5;
                    if ((channel & 1) == 0) left += surround;
                    else right += surround;
                }
            }
            int target = (int)(write + i) & (FftSize - 1);
            leftQueue[target] = double.IsFinite(left) ? (float)left : 0;
            rightQueue[target] = double.IsFinite(right) ? (float)right : 0;
        }
    }

    private void WorkerLoop()
    {
        // 发布方同步序列化，两个数组只在本线程发布回调期间借出。
        var left = new float[BinCount];
        var right = new float[BinCount];
        long previousGeneration = -1;
        long previousEnd = 0;
        while (Volatile.Read(ref _stopWorker) == 0)
        {
            _wake!.WaitOne();
            if (Volatile.Read(ref _stopWorker) != 0) return;
            if (!TryReadWindow(out long generation, out long end)) continue;
            if (previousGeneration != generation) previousEnd = 0;
            if (end <= previousEnd) continue;
            long gap = end - previousEnd - FftSize;
            if (gap > 0) Interlocked.Add(ref _droppedSamples, gap);
            previousEnd = end;
            previousGeneration = generation;
            ComputeSpectrum(_leftWork!, _rightWork!, left, right);
            lock (_publishGate)
            {
                if (generation != Volatile.Read(ref _generation) || !IsEnabled) continue;
                var snapshot = new FftSnapshot(Interlocked.Increment(ref _sequence), _epoch, _sampleRate,
                    FftSize, HopSize, FftFrameFlags.Available, left, right);
                try { _publish(snapshot); }
                catch (Exception ex) { Console.WriteLine($"[fft] publish failed: {ex.Message}"); }
            }
        }
    }

    private bool TryReadWindow(out long generation, out long end)
    {
        var spin = new SpinWait();
        while (true)
        {
            int version = Volatile.Read(ref _version);
            generation = _capturedGeneration;
            end = _frames;
            if (Volatile.Read(ref _stopWorker) != 0) return false;
            if ((version & 1) == 0)
            {
                if (end < FftSize || generation != Volatile.Read(ref _generation)) return false;
                for (int i = 0; i < FftSize; i++)
                {
                    int index = (int)(end + i) & (FftSize - 1);
                    _leftWork![i] = _leftQueue![index] * _window![i];
                    _rightWork![i] = _rightQueue![index] * _window[i];
                }
                // 禁止样本读越过第二次版本检查。若被覆盖，只重试最新窗口。
                Thread.MemoryBarrier();
                if (version == Volatile.Read(ref _version)) return true;
            }
            spin.SpinOnce();
        }
    }

    private static void ComputeSpectrum(double[] real, double[] imaginary, float[] left, float[] right)
    {
        // L + iR 一次复 FFT。利用两个实信号的共轭对称性分离左右频谱。
        Fft(real, imaginary);
        for (int i = 0; i < BinCount; i++)
        {
            int mirror = (FftSize - i) & (FftSize - 1);
            double scale = i is 0 or FftSize / 2 ? 0.5 / FftSize : 1.0 / FftSize;
            left[i] = Magnitude(real[i] + real[mirror], imaginary[i] - imaginary[mirror], scale);
            right[i] = Magnitude(imaginary[i] + imaginary[mirror], real[i] - real[mirror], scale);
        }

        static float Magnitude(double x, double y, double scale)
        {
            float value = (float)(Math.Sqrt(x * x + y * y) * scale);
            return float.IsFinite(value) ? value : 0;
        }
    }

    private static void Fft(double[] real, Span<double> imaginary)
    {
        for (int i = 1, j = 0; i < FftSize; i++)
        {
            int bit = FftSize >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imaginary[i], imaginary[j]) = (imaginary[j], imaginary[i]);
            }
        }
        for (int size = 2; size <= FftSize; size <<= 1)
        {
            double angle = -2 * Math.PI / size;
            double stepReal = Math.Cos(angle), stepImaginary = Math.Sin(angle);
            for (int start = 0; start < FftSize; start += size)
            {
                double rootReal = 1, rootImaginary = 0;
                int half = size / 2;
                for (int i = 0; i < half; i++)
                {
                    int even = start + i, odd = even + half;
                    double oddReal = real[odd] * rootReal - imaginary[odd] * rootImaginary;
                    double oddImaginary = real[odd] * rootImaginary + imaginary[odd] * rootReal;
                    double evenReal = real[even], evenImaginary = imaginary[even];
                    real[even] = evenReal + oddReal;
                    imaginary[even] = evenImaginary + oddImaginary;
                    real[odd] = evenReal - oddReal;
                    imaginary[odd] = evenImaginary - oddImaginary;
                    (rootReal, rootImaginary) = (rootReal * stepReal - rootImaginary * stepImaginary,
                        rootReal * stepImaginary + rootImaginary * stepReal);
                }
            }
        }
    }

    private void PublishUnavailable(bool discontinuity)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var flags = discontinuity ? FftFrameFlags.Discontinuity : FftFrameFlags.None;
        try
        {
            _publish(new FftSnapshot(
                Interlocked.Increment(ref _sequence), Volatile.Read(ref _epoch),
                Volatile.Read(ref _sampleRate), 0, 0, flags, [], []));
        }
        catch (Exception ex) { Console.WriteLine($"[fft] state publish failed: {ex.Message}"); }
    }

    private void StopWorkerLocked()
    {
        Interlocked.Exchange(ref _enabled, 0);
        Volatile.Write(ref _stopWorker, 1);
        var spin = new SpinWait();
        while (Volatile.Read(ref _capturing) != 0) spin.SpinOnce();
        _wake?.Set();
        var worker = _worker;
        // 发布方可能仍在使用工作数组，必须等它返回后才能释放。
        // 完成线程汇合后，才算到达功能禁用的生命周期边界。
        if (worker is not null && worker != Thread.CurrentThread)
            worker.Join();
        _worker = null;
    }

    private void EnsureBuffersLocked()
    {
        if (_leftQueue is not null) return;
        var leftQueue = new float[FftSize];
        var rightQueue = new float[FftSize];
        var leftWork = new double[FftSize];
        var rightWork = new double[FftSize];
        var window = new float[FftSize];
        var wake = new AutoResetEvent(false);
        for (int i = 0; i < FftSize; i++)
            window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1)));
        _leftQueue = leftQueue;
        _rightQueue = rightQueue;
        _leftWork = leftWork;
        _rightWork = rightWork;
        _window = window;
        _wake = wake;
    }

    private void ReleaseBuffersLocked()
    {
        Volatile.Write(ref _leftQueue, null);
        Volatile.Write(ref _rightQueue, null);
        Volatile.Write(ref _leftWork, null);
        Volatile.Write(ref _rightWork, null);
        Volatile.Write(ref _window, null);
        AutoResetEvent? wake = Interlocked.Exchange(ref _wake, null);
        wake?.Dispose();
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            StopWorkerLocked();
            ReleaseBuffersLocked();
        }
    }
}
