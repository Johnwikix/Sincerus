#nullable enable
using System;
using System.Diagnostics;
using System.Threading;
using Jint;

namespace WinUIMusicPlayer.Services.SourcePlugins;

internal sealed class PluginTimeoutException(string message) : Exception(message);
internal sealed class PluginMemoryLimitException(string message) : Exception(message);

/// <summary>
/// 跨异步等待切片的自定义 Jint 约束：统一统计单次调用的语句数、纯 JS CPU 时间、
/// 单次调用累计托管分配字节数以及实时 CancellationToken（HTTP 等待期间自动暂停计时与分配统计）。
/// </summary>
internal sealed class PluginExecutionConstraint(
    int maxStatements = 500_000,
    TimeSpan? maxCpuTime = null,
    long maxAllocatedBytes = 32L * 1024 * 1024) : Constraint
{
    private readonly int _defaultMaxStatements = maxStatements;
    private readonly long _defaultMaxCpuTicks = ToTicks(maxCpuTime ?? TimeSpan.FromSeconds(5));
    private readonly long _defaultMaxAllocatedBytes = maxAllocatedBytes;

    private int _maxStatements = maxStatements;
    private long _maxCpuTicks = ToTicks(maxCpuTime ?? TimeSpan.FromSeconds(5));
    private long _maxAllocatedBytes = maxAllocatedBytes;

    private CancellationToken _cancellationToken;
    private int _statements;
    private long _accumulatedCpuTicks;
    private long _accumulatedAllocatedBytes;
    private long _sliceStartTimestamp;
    private long _sliceStartAllocatedBytes;
    private bool _inSlice;
    private bool _active;

    private static long ToTicks(TimeSpan duration) =>
        (long)(Math.Max(0.05, duration.TotalSeconds) * Stopwatch.Frequency);

    public void BeginInvocation(CancellationToken cancellationToken) =>
        BeginInvocation(cancellationToken, _defaultMaxStatements, null, _defaultMaxAllocatedBytes);

    public void BeginInvocation(
        CancellationToken cancellationToken,
        int maxStatements,
        TimeSpan? maxCpuTime,
        long maxAllocatedBytes)
    {
        _maxStatements = maxStatements > 0 ? maxStatements : _defaultMaxStatements;
        _maxCpuTicks = maxCpuTime.HasValue ? ToTicks(maxCpuTime.Value) : _defaultMaxCpuTicks;
        _maxAllocatedBytes = maxAllocatedBytes > 0 ? maxAllocatedBytes : _defaultMaxAllocatedBytes;
        _cancellationToken = cancellationToken;
        _statements = 0;
        _accumulatedCpuTicks = 0;
        _accumulatedAllocatedBytes = 0;
        _inSlice = false;
        _active = true;
    }

    public void BeginJsSlice()
    {
        if (!_active || _inSlice) return;
        _sliceStartTimestamp = Stopwatch.GetTimestamp();
        _sliceStartAllocatedBytes = GC.GetAllocatedBytesForCurrentThread();
        _inSlice = true;
    }

    public void EndJsSlice()
    {
        if (!_inSlice) return;
        long nowTicks = Stopwatch.GetTimestamp();
        long elapsed = Math.Max(0, nowTicks - _sliceStartTimestamp);
        _accumulatedCpuTicks += elapsed;

        long nowAlloc = GC.GetAllocatedBytesForCurrentThread();
        long allocDelta = Math.Max(0, nowAlloc - _sliceStartAllocatedBytes);
        _accumulatedAllocatedBytes += allocDelta;
        _inSlice = false;
    }

    public void EndInvocation()
    {
        EndJsSlice();
        _active = false;
        _cancellationToken = CancellationToken.None;
    }

    public override void Check()
    {
        if (!_active) return;

        if (_cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(_cancellationToken);

        if (++_statements > _maxStatements)
            throw new PluginTimeoutException("Plugin statement limit exceeded.");

        if (!_inSlice) return;

        // Check Stopwatch & thread allocation every 64 statements to keep hot-loop overhead minimal.
        if ((_statements & 63) != 0) return;

        long elapsedTicks = _accumulatedCpuTicks + Math.Max(0, Stopwatch.GetTimestamp() - _sliceStartTimestamp);
        if (elapsedTicks > _maxCpuTicks)
            throw new PluginTimeoutException("Plugin CPU time limit exceeded.");

        long totalAlloc = _accumulatedAllocatedBytes + Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - _sliceStartAllocatedBytes);
        if (totalAlloc > _maxAllocatedBytes)
            throw new PluginMemoryLimitException("Plugin memory allocation limit exceeded.");
    }

    public override void Reset()
    {
        // Invocation budgets are explicitly controlled via BeginInvocation / BeginJsSlice / EndJsSlice
        // so microtask drains (ProcessTasks) never reset accumulated limits.
    }
}
