using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services;

/// <summary>句柄的生命周期覆盖 SQLite 连接。只有播放器可持 gate 等待上一块结束。</summary>
internal sealed class LibraryOwnership : IDisposable
{
    private readonly FileStream? _gate;
    private readonly FileStream _owner;
    internal string ActivePath { get; }

    private LibraryOwnership(string active, FileStream owner, FileStream? gate)
    {
        ActivePath = active;
        _owner = owner;
        _gate = gate;
    }

    internal static Task<LibraryOwnership> AcquirePlayerAsync(LibraryLocation location, CancellationToken token) =>
        Task.Run(async () =>
        {
            long start = Stopwatch.GetTimestamp();
            FileStream? gate = null;
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5))
                        throw new TimeoutException("曲库正由其他进程使用，请稍后重试。");

                    gate ??= TryGate(location, player: true);
                    if (gate is not null)
                    {
                        var (active, _) = location.SelectForPlayer();
                        if (TryLock(active + ".owner") is { } owner)
                        {
                            var lease = new LibraryOwnership(active, owner, gate);
                            gate = null;
                            return lease;
                        }
                    }
                    await Task.Delay(40, token).ConfigureAwait(false);
                }
            }
            finally { gate?.Dispose(); }
        }, token);

    // 非阻塞。失败后调用方必须在两个锁之外退避，重新探测路径。
    internal static LibraryOwnership? TryAcquireOffline(LibraryLocation location, Action<string>? validate = null)
    {
        location.ValidateAutomationPaths();
        using var gate = TryGate(location);
        if (gate is null) return null;
        string? active = location.FindActive(requireUnique: true);
        if (active is null)
        {
            if (LibraryLocation.HasJournal(location.PreferredPath) || LibraryLocation.HasJournal(location.LocalPath))
                throw new InvalidDataException("recovery_required");
            throw new InvalidDataException(location.FindLegacy() is null ? "library_missing" : "upgrade_required");
        }

        LibraryLocation.IsLocalFile(active + ".owner", location.Local);
        validate?.Invoke(active);
        var owner = TryLock(active + ".owner");
        if (owner is null) return null;
        try
        {
            if (location.FindActive(requireUnique: true) != active) throw new InvalidDataException("library_changed");
            return new LibraryOwnership(active, owner, null);
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    internal static bool IsPlayerWaiting(LibraryLocation location)
    {
        using var gate = TryGate(location);
        return gate == null;
    }

    private static FileStream? TryGate(LibraryLocation location, bool player = false)
    {
        string gate = Path.Combine(location.Local, "LibraryAutomation", "player.gate");
        LibraryLocation.IsLocalFile(gate, location.Local);
        Directory.CreateDirectory(Path.GetDirectoryName(gate)!);
        // 离线客户端共同探测，只有播放器独占 gate 才是交接信号。曲库 .owner 始终独占。
        return TryLock(gate, player ? FileShare.None : FileShare.ReadWrite);
    }

    private static FileStream? TryLock(string path, FileShare sharing = FileShare.None)
    {
        try
        {
            if (LibraryLocation.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("unsupported_location");
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, sharing);
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020)) { return null; }
    }

    public void Dispose()
    {
        try { _owner.Dispose(); }
        finally { _gate?.Dispose(); }
    }
}
