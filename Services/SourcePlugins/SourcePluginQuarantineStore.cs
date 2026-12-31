#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinUIMusicPlayer.Services.SourcePlugins;

/// <summary>
/// 每个脚本执行摘要单独记录崩溃探针。只修改布局不会解除隔离。
/// </summary>
public sealed class SourcePluginQuarantineStore(string stateDirectory)
{
    private readonly object _gate = new();
    private SourcePluginQuarantineState? _cachedState;
    private long _cachedStateWriteTicks = -1;
    private long _cachedStateLength = -1;
    private string ExecutionDirectory => Path.Combine(stateDirectory, "execution-v3");
    private string ProbePath(string hash) => Path.Combine(ExecutionDirectory,
        $"active-probe-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hash)))}.json");
    private string QuarantinePath => Path.Combine(ExecutionDirectory, "quarantine.json");

    public SourcePluginQuarantineEntry? CheckPreviousCrashOnStartup()
    {
        lock (_gate)
        {
            SourcePluginQuarantineEntry? first = null;
            foreach (string path in ExecutionProbes())
            {
                var entry = RecoverProbe(path);
                first ??= entry;
            }
            return first;
        }
    }

    private string[] ExecutionProbes()
    {
        try
        {
            return Directory.Exists(ExecutionDirectory)
                ? Directory.GetFiles(ExecutionDirectory, "active-probe-*.json") : [];
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private SourcePluginQuarantineEntry? RecoverProbe(string path)
    {
        var probe = ReadProbeUnsafe(path);
        if (probe is null || string.IsNullOrWhiteSpace(probe.PluginId))
        {
            DeleteQuietly(path);
            return null;
        }
        var entry = new SourcePluginQuarantineEntry
        {
            PluginId = probe.PluginId,
            ContentHash = probe.ContentHash ?? string.Empty,
            Reason = "Previous session terminated unexpectedly while this source plugin was active.",
            QuarantinedAtUtc = DateTimeOffset.UtcNow
        };
        AddQuarantineUnsafe(entry);
        DeleteQuietly(path);
        return entry;
    }

    public void BeginProbe(string pluginId, string contentHash)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        lock (_gate)
        {
            var probe = new SourcePluginActiveProbeRecord
            {
                PluginId = pluginId,
                ContentHash = contentHash ?? string.Empty,
                StartedAtUtc = DateTimeOffset.UtcNow
            };
            WriteAtomicUnsafe(ProbePath(probe.ContentHash), JsonSerializer.SerializeToUtf8Bytes(probe, SourcePluginJsonContext.Default.SourcePluginActiveProbeRecord));
        }
    }

    public void MarkProbeHealthy(string pluginId, string contentHash)
    {
        lock (_gate)
        {
            var probe = ReadProbeUnsafe(ProbePath(contentHash));
            if (probe is null) return;
            if (string.Equals(probe.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(probe.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
            {
                DeleteQuietly(ProbePath(contentHash));
            }
        }
    }

    public void ClearProbe()
    {
        lock (_gate)
        {
            foreach (string path in ExecutionProbes()) DeleteQuietly(path);
        }
    }

    public void Quarantine(string pluginId, string contentHash, string reason)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        lock (_gate)
        {
            DeleteQuietly(ProbePath(contentHash));
            AddQuarantineUnsafe(new SourcePluginQuarantineEntry
            {
                PluginId = pluginId,
                ContentHash = contentHash ?? string.Empty,
                Reason = string.IsNullOrWhiteSpace(reason) ? "Source plugin failed repeatedly." : reason,
                QuarantinedAtUtc = DateTimeOffset.UtcNow
            });
        }
    }

    public bool IsQuarantined(string pluginId, string contentHash, out string? reason)
    {
        lock (_gate)
        {
            var state = ReadStateUnsafe();
            var match = state.Entries.FirstOrDefault(e =>
                string.Equals(e.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.ContentHash, contentHash ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            reason = match?.Reason;
            return match is not null;
        }
    }

    private void AddQuarantineUnsafe(SourcePluginQuarantineEntry entry)
    {
        var state = ReadStateUnsafe();
        state.Entries.RemoveAll(e =>
            string.Equals(e.PluginId, entry.PluginId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.ContentHash, entry.ContentHash, StringComparison.OrdinalIgnoreCase));
        state.Entries.Add(entry);
        if (WriteAtomicUnsafe(QuarantinePath, JsonSerializer.SerializeToUtf8Bytes(state, SourcePluginJsonContext.Default.SourcePluginQuarantineState)))
        {
            _cachedState = state;
            (_cachedStateWriteTicks, _cachedStateLength) = TryGetFileStamp(QuarantinePath);
        }
        else
        {
            _cachedState = null;
            _cachedStateWriteTicks = -1;
            _cachedStateLength = -1;
        }
    }

    private static SourcePluginActiveProbeRecord? ReadProbeUnsafe(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(fs, SourcePluginJsonContext.Default.SourcePluginActiveProbeRecord);
        }
        catch { return null; }
    }

    private SourcePluginQuarantineState ReadStateUnsafe()
    {
        try
        {
            var info = new FileInfo(QuarantinePath);
            if (!info.Exists)
            {
                if (_cachedState is not null && _cachedStateWriteTicks == 0) return _cachedState;
                _cachedState = new SourcePluginQuarantineState();
                _cachedStateWriteTicks = 0;
                _cachedStateLength = 0;
                return _cachedState;
            }
            long ticks = info.LastWriteTimeUtc.Ticks;
            long length = info.Length;
            if (_cachedState is not null && _cachedStateWriteTicks == ticks && _cachedStateLength == length)
                return _cachedState;
            using var fs = new FileStream(QuarantinePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var loaded = JsonSerializer.Deserialize(fs, SourcePluginJsonContext.Default.SourcePluginQuarantineState) ?? new SourcePluginQuarantineState();
            loaded.Entries.RemoveAll(static e => e is null);
            _cachedState = loaded;
            _cachedStateWriteTicks = ticks;
            _cachedStateLength = length;
            return loaded;
        }
        catch { return _cachedState ?? new SourcePluginQuarantineState(); }
    }

    private static (long Ticks, long Length) TryGetFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : (0, 0);
        }
        catch { return (-1, -1); }
    }

    private bool WriteAtomicUnsafe(string targetPath, byte[] bytes)
    {
        string? tempPath = null;
        try
        {
            string directory = Path.GetDirectoryName(targetPath)!;
            Directory.CreateDirectory(directory);
            tempPath = Path.Combine(directory, $"{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush();
            }
            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;
            return true;
        }
        catch { return false; }
        finally
        {
            if (tempPath is not null) DeleteQuietly(tempPath);
        }
    }

    private static void DeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
