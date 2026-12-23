using System.Runtime.CompilerServices;
using System.Threading;
using BassPlayerIpc.Shared;

namespace AudioPlayer.Playback;

/// <summary>Parametric peaking EQ. Control-thread snapshots and render-thread histories are independent.</summary>
internal sealed class Equalizer
{
    internal event Action<PeakCoefficients[]>? ResponseChanged;

    private readonly record struct Band(EqPoint Point, PeakCoefficients Coefficients, bool Active, int Rate)
    {
        public float Frequency => Point.FrequencyHz;

        public bool TryUpdate(EqPoint point, bool active, int rate, out Band updated)
        {
            updated = this;
            bool sameBand = Rate == rate && Active == active && Frequency.Equals(point.FrequencyHz);
            if (sameBand && (!active || Point.GainDb.Equals(point.GainDb) && Point.Q.Equals(point.Q))) return false;
            var coefficients = active ? point.Coefficients(rate) : default;
            // 不同输入可能归一化为同一组系数，仍按实际响应去重。
            if (sameBand && Coefficients == coefficients) return false;
            updated = new(point, coefficients, active, rate);
            return true;
        }
    }

    private struct History
    {
        public double X1_0, X2_0, Y1_0, Y2_0;
        public double X1_1, X2_1, Y1_1, Y2_1;
    }

    private volatile Band[] _snapshot = [];
    private readonly History[] _history = new History[EqParameters.MaxPoints];
    private Band[]? _renderSnapshot;

    /// <summary>仅由渲染线程清除历史样本，重新启用总开关时避免旧 EQ 尾音泄漏。</summary>
    internal void ResetHistory()
    {
        _history.AsSpan().Clear();
    }

    /// <summary>在旧曲目最后一个样本之后由音频线程交接；此时旧音源已停止渲染。</summary>
    internal void ContinueFrom(Equalizer previous)
    {
        previous._history.AsSpan().CopyTo(_history);
        _renderSnapshot = previous._renderSnapshot;
    }

    public void Configure(int sampleRate, bool enabled, ReadOnlySpan<float> gainsDb, ReadOnlySpan<float> qValues = default)
    {
        Span<EqPoint> points = stackalloc EqPoint[EqParameters.LegacyFrequencies.Length];
        EqPoint.WriteLegacy(gainsDb, qValues, points);
        ConfigurePoints(sampleRate, enabled, points);
    }

    public void ConfigurePoints(int sampleRate, bool enabled, ReadOnlySpan<EqPoint> points)
    {
        if (points.Length > EqParameters.MaxPoints) throw new ArgumentOutOfRangeException(nameof(points));
        var previous = _snapshot;
        bool sameLength = previous.Length == points.Length;
        Band[]? snapshot = sameLength ? null : new Band[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            var point = points[i];
            bool active = enabled && Math.Abs(point.GainDb) >= 0.01f && sampleRate > 0 && point.FrequencyHz < sampleRate * 0.5;
            if (!sameLength)
            {
                snapshot![i] = new(point, active ? point.Coefficients(sampleRate) : default, active, sampleRate);
                continue;
            }
            if (!previous[i].TryUpdate(point, active, sampleRate, out var updated)) continue;
            snapshot ??= (Band[])previous.Clone();
            snapshot[i] = updated;
        }
        if (snapshot == null) return;
        _snapshot = snapshot;
        ResponseChanged?.Invoke(snapshot.Where(b => b.Active).Select(b => b.Coefficients).ToArray());
    }

    /// <summary>
    /// 就地处理交织 double 块（≤2 声道，逐声道独立状态）。
    /// &gt;2 声道静默直通：共享模式会话被强制到混音 2ch 不触发；
    /// 仅独占/ASIO 播放多声道文件时出现（与 bass 的 PeakEQ 行为一致）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Process(Span<double> interleaved, int frames, int channels)
    {
        var bands = _snapshot;
        if (channels is < 1 or > 2) return;
        for (int index = 0; index < bands.Length; index++)
        {
            ref readonly var current = ref bands[index];
            ref var history = ref _history[index];
            if (!ReferenceEquals(bands, _renderSnapshot)
                && (_renderSnapshot == null || index >= _renderSnapshot.Length || !current.Active
                    || !_renderSnapshot[index].Active || current.Frequency != _renderSnapshot[index].Frequency
                    || current.Rate != _renderSnapshot[index].Rate)) history = default;
            if (!current.Active) continue;
            var band = current.Coefficients;
            if (channels == 1)
            {
                for (int f = 0; f < frames; f++)
                {
                    double x = interleaved[f];
                    double y = band.B0 * x + band.B1 * history.X1_0 + band.B2 * history.X2_0
                               - band.A1 * history.Y1_0 - band.A2 * history.Y2_0;
                    history.X2_0 = history.X1_0; history.X1_0 = x;
                    history.Y2_0 = history.Y1_0; history.Y1_0 = y;
                    interleaved[f] = y;
                }
            }
            else
            {
                for (int f = 0; f < frames; f++)
                {
                    int i = f * 2;
                    double xl = interleaved[i], xr = interleaved[i + 1];
                    double yl = band.B0 * xl + band.B1 * history.X1_0 + band.B2 * history.X2_0
                                - band.A1 * history.Y1_0 - band.A2 * history.Y2_0;
                    double yr = band.B0 * xr + band.B1 * history.X1_1 + band.B2 * history.X2_1
                                - band.A1 * history.Y1_1 - band.A2 * history.Y2_1;
                    history.X2_0 = history.X1_0; history.X1_0 = xl;
                    history.Y2_0 = history.Y1_0; history.Y1_0 = yl;
                    history.X2_1 = history.X1_1; history.X1_1 = xr;
                    history.Y2_1 = history.Y1_1; history.Y1_1 = yr;
                    interleaved[i] = yl;
                    interleaved[i + 1] = yr;
                }
            }
        }
        _renderSnapshot = bands;
    }
}

/// <summary>控制线程原子发布增益目标；渲染线程独占当前值、步长与剩余帧数。</summary>
internal sealed class GainRamp
{
    private sealed record TargetState(double Gain, int Frames, long ResetVersion, double ResetGain);
    private readonly object _control = new();
    private readonly int _sampleRate;
    private TargetState _target;
    private TargetState? _renderTarget;
    private long _appliedReset;
    private double _current, _step;
    private int _remaining;

    public GainRamp(int sampleRate, double initial = 1)
    {
        _sampleRate = Math.Max(1, sampleRate);
        _current = initial;
        _target = new(initial, 0, 0, initial);
    }

    public double Target => Volatile.Read(ref _target).Gain;

    /// <summary>在下一渲染块安装初值；随后 RampTo 不会丢失尚未消费的初值。</summary>
    public void SetImmediately(double gain)
    {
        gain = double.IsFinite(gain) ? Math.Clamp(gain, 0, 1) : 0;
        lock (_control)
        {
            var previous = _target;
            Volatile.Write(ref _target, new(gain, 0, previous.ResetVersion + 1, gain));
        }
    }

    public void RampTo(double gain, int durationMs)
    {
        gain = double.IsFinite(gain) ? Math.Clamp(gain, 0, 1) : 0;
        lock (_control)
        {
            var previous = _target;
            if (previous.Gain == gain && previous.Frames > 0) return;
            int frames = (int)Math.Clamp((long)durationMs * _sampleRate / 1000, 1, int.MaxValue);
            Volatile.Write(ref _target, new(gain, frames, previous.ResetVersion, previous.ResetGain));
        }
    }

    /// <summary>.NET 11 Span 热路径无锁无分配；旧渲染块不回写控制端目标。</summary>
    public void Apply(Span<double> interleaved, int frames, int channels)
    {
        var target = Volatile.Read(ref _target);
        if (!ReferenceEquals(target, _renderTarget))
        {
            if (_appliedReset != target.ResetVersion)
            {
                _current = target.ResetGain;
                _appliedReset = target.ResetVersion;
            }
            _renderTarget = target;
            _remaining = target.Frames;
            _step = _remaining > 0 ? (target.Gain - _current) / _remaining : 0;
            if (_remaining == 0) _current = target.Gain;
        }
        if (_remaining == 0 && _current == 1) return;
        if (_remaining == 0 && _current == 0) { interleaved[..(frames * channels)].Clear(); return; }
        for (int frame = 0; frame < frames; frame++)
        {
            if (_remaining > 0)
            {
                _current += _step;
                if (--_remaining == 0) _current = target.Gain;
            }
            for (int channel = 0; channel < channels; channel++)
                interleaved[frame * channels + channel] *= _current;
        }
    }
}
