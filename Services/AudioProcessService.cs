using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services;

public sealed class AudioProcessService : IDisposable
{
    private readonly Lock _gate = new();
    private Task<Process>? _startup;
    private Task? _shutdown;

    public Task StartAsync()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            return _startup ??= Task.Run(Launch);
        }
    }

    internal Task RestartAsync(CancellationToken stopping)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
            stopping.ThrowIfCancellationRequested();
            var previous = _startup;
            // StopAsync 始终持有整个替换操作，包括已经开始且不可取消的 CreateProcess。
            return _startup = Task.Run(async () =>
            {
                await StopCoreAsync(previous).ConfigureAwait(false);
                stopping.ThrowIfCancellationRequested();
                return Launch();
            });
        }
    }

    private static Process Launch()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "AudioPlayer.exe");
        return Process.Start(new ProcessStartInfo(path)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            CreateNoWindow = true,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("Unable to start audio player");
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            return _shutdown ??= StopCoreAsync(_startup);
        }
    }

    private static async Task StopCoreAsync(Task<Process>? startup)
    {
        if (startup is null) return;
        Process process;
        // CreateProcess may still be in flight when WinUI initialization fails.
        try { process = await startup.ConfigureAwait(false); }
        catch
        {
            // The launch failure is observed by startup. There is no process to release.
            return;
        }

        try
        {
            // 子进程也可能因管道关闭自行退出。等命名互斥量和管道句柄释放后再重启。
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        finally { process.Dispose(); }
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();
}
