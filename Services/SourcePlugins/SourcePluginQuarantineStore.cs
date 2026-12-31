#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinUIMusicPlayer.Services.SourcePlugins;

/// <summary>
/// 管理社区音乐来源插件的激活探针（active-probe.json）与熔断记录（quarantine.json）。
/// v1/v2 沿用内容摘要。v3 按脚本执行摘要分开持久化，布局更新不会清除隔离。
/// </summary>
public sealed class SourcePluginQuarantineStore(string stateDirectory)
{
    // New probes are always written to the primary directory. Honor both histories,
    // including an old installation restored after the current one was first used.
    private readonly SourcePluginQuarantineStore? _legacy;
    internal SourcePluginQuarantineStore(PluginSearchRoots roots) : this(roots.StateDirectory)
    {
        if (roots.LegacyStateDirectory is { } legacy)
            _legacy = new(legacy);
    }

    private readonly object _gate = new();
    private SourcePluginQuarantineState? _cachedState;
    private long _cachedStateWriteTicks = -1;
    private long _cachedStateLength = -1;
    private string LegacyProbe => Path.Combine(stateDirectory, "active-probe.json");
    private string ExecutionDirectory => Path.Combine(stateDirectory, "execution-v3");
    private SourcePluginQuarantineStore? _executionStore;
    private SourcePluginQuarantineStore Execution => _executionStore ??= new(ExecutionDirectory);

    private static bool IsExecution(string hash) => hash.StartsWith("v3:", StringComparison.Ordinal);

    private string ProbePath(string hash) => !IsExecution(hash) ? LegacyProbe : Path.Combine(ExecutionDirectory,
        $"active-probe-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hash)))}.json");
    private string QuarantinePath => Path.Combine(stateDirectory, "quarantine.json");

    public SourcePluginQuarantineEntry? CheckPreviousCrashOnStartup()
    {
        var current = RecoverHere();
        var legacy = _legacy?.RecoverHere();
        return current ?? legacy;
    }

    private SourcePluginQuarantineEntry? RecoverHere()
    {
        lock (_gate)
        {
            SourcePluginQuarantineEntry? first = RecoverProbe(LegacyProbe);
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
            DeleteQuietly(LegacyProbe);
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

    public bool IsQuarantined(string pluginId, string contentHash, out string? reason) =>
        IsQuarantinedHere(pluginId, contentHash, out reason) ||
        (_legacy is not null && _legacy.IsQuarantinedHere(pluginId, contentHash, out reason));

    private bool IsQuarantinedHere(string pluginId, string contentHash, out string? reason)
    {
        lock (_gate)
        {
            var state = ReadStateUnsafe();
            if (IsExecution(contentHash))
            {
                var migrated = Execution.ReadStateUnsafe();
                foreach (var prior in state.Entries)
                {
                    if (!string.Equals(prior.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (migrated.Entries.Any(e => e.PluginId == pluginId && e.LegacyContentHash == prior.ContentHash)) continue;
                    reason = "Unverified legacy quarantine. Review the original plugin before enabling.";
                    return true;
                }
                state = migrated;
            }
            var match = state.Entries.FirstOrDefault(e =>
                string.Equals(e.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.ContentHash, contentHash ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            reason = match?.Reason;
            return match is not null;
        }
    }

    // Only a verified v1/v2 snapshot can establish the execution identity behind an old content hash.
    internal void RecognizeLegacy(string id, string hash, string executionHash)
    {
        _legacy?.RecognizeLegacy(id, hash, executionHash);
        lock (_gate)
        {
            var prior = ReadStateUnsafe().Entries.FirstOrDefault(e => e.PluginId == id && e.ContentHash == hash);
            if (prior is null || Execution.ReadStateUnsafe().Entries.Any(e => e.PluginId == id && e.LegacyContentHash == hash)) return;
            AddQuarantineUnsafe(new()
            {
                PluginId = id,
                ContentHash = executionHash,
                LegacyContentHash = hash,
                Reason = "Quarantined legacy execution.",
                QuarantinedAtUtc = prior.QuarantinedAtUtc
            });
        }
    }

    private void AddQuarantineUnsafe(SourcePluginQuarantineEntry entry)
    {
        var store = IsExecution(entry.ContentHash) ? Execution : this;
        store.PersistUnsafe(entry);
    }

    private void PersistUnsafe(SourcePluginQuarantineEntry entry)
    {
        var state = ReadStateUnsafe();
        state.Entries.RemoveAll(e =>
            string.Equals(e.PluginId, entry.PluginId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.ContentHash, entry.ContentHash, StringComparison.OrdinalIgnoreCase) &&
            e.LegacyContentHash == entry.LegacyContentHash);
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
