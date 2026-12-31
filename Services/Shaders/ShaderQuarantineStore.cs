#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace WinUIMusicPlayer.Services.Shaders;

/// <summary>
/// 管理社区着色器插件的激活探针（active-probe.json）与熔断记录（quarantine.json）。
/// 内容哈希变更时自动解除旧哈希的熔断，便于作者修复后复测。
/// </summary>
public sealed class ShaderQuarantineStore(string stateDirectory)
{
    // New probes are always written to the primary directory. Honor both histories,
    // including an old installation restored after the current one was first used.
    private readonly ShaderQuarantineStore? _legacy;
    internal ShaderQuarantineStore(PluginSearchRoots roots) : this(roots.StateDirectory)
    {
        if (roots.LegacyStateDirectory is { } legacy)
            _legacy = new(legacy);
    }

    private readonly object _gate = new();
    private ShaderQuarantineState? _cachedState;
    private long _cachedStateWriteTicks = -1;
    private long _cachedStateLength = -1;
    private string ProbePath => Path.Combine(stateDirectory, "active-probe.json");
    private string QuarantinePath => Path.Combine(stateDirectory, "quarantine.json");

    public ShaderQuarantineEntry? CheckPreviousCrashOnStartup()
    {
        var current = RecoverHere();
        var legacy = _legacy?.RecoverHere();
        return current ?? legacy;
    }

    private ShaderQuarantineEntry? RecoverHere()
    {
        lock (_gate)
        {
            ShaderActiveProbeRecord? probe = ReadProbeUnsafe();
            if (probe is null || string.IsNullOrWhiteSpace(probe.PluginId))
            {
                DeleteQuietly(ProbePath);
                return null;
            }

            DeleteQuietly(ProbePath);
            var entry = new ShaderQuarantineEntry
            {
                PluginId = probe.PluginId,
                ContentHash = probe.ContentHash ?? string.Empty,
                Reason = "Previous session terminated unexpectedly while this shader was active (possible GPU TDR or crash).",
                QuarantinedAtUtc = DateTimeOffset.UtcNow
            };
            AddQuarantineUnsafe(entry);
            return entry;
        }
    }

    public void BeginProbe(string pluginId, string contentHash)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return;

        lock (_gate)
        {
            var probe = new ShaderActiveProbeRecord
            {
                PluginId = pluginId,
                ContentHash = contentHash ?? string.Empty,
                StartedAtUtc = DateTimeOffset.UtcNow
            };
            WriteAtomicUnsafe(ProbePath, JsonSerializer.SerializeToUtf8Bytes(probe, ShaderPluginManifestJsonContext.Default.ShaderActiveProbeRecord));
        }
    }

    public void MarkProbeHealthy(string pluginId, string contentHash)
    {
        lock (_gate)
        {
            var probe = ReadProbeUnsafe();
            if (probe is null)
                return;
            if (string.Equals(probe.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(probe.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
            {
                DeleteQuietly(ProbePath);
            }
        }
    }

    public void ClearProbe()
    {
        lock (_gate)
            DeleteQuietly(ProbePath);
    }

    public void Quarantine(string pluginId, string contentHash, string reason)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return;

        lock (_gate)
        {
            DeleteQuietly(ProbePath);
            AddQuarantineUnsafe(new ShaderQuarantineEntry
            {
                PluginId = pluginId,
                ContentHash = contentHash ?? string.Empty,
                Reason = string.IsNullOrWhiteSpace(reason) ? "Shader rendering failed." : reason,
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
            var match = state.Entries.FirstOrDefault(e =>
                string.Equals(e.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.ContentHash, contentHash ?? string.Empty, StringComparison.OrdinalIgnoreCase));
            reason = match?.Reason;
            return match is not null;
        }
    }

    private void AddQuarantineUnsafe(ShaderQuarantineEntry entry)
    {
        var state = ReadStateUnsafe();
        state.Entries.RemoveAll(e =>
            string.Equals(e.PluginId, entry.PluginId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.ContentHash, entry.ContentHash, StringComparison.OrdinalIgnoreCase));
        state.Entries.Add(entry);
        if (WriteAtomicUnsafe(QuarantinePath, JsonSerializer.SerializeToUtf8Bytes(state, ShaderPluginManifestJsonContext.Default.ShaderQuarantineState)))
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

    private ShaderActiveProbeRecord? ReadProbeUnsafe()
    {
        try
        {
            if (!File.Exists(ProbePath))
                return null;
            using var fs = new FileStream(ProbePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(fs, ShaderPluginManifestJsonContext.Default.ShaderActiveProbeRecord);
        }
        catch
        {
            return null;
        }
    }

    private ShaderQuarantineState ReadStateUnsafe()
    {
        try
        {
            var info = new FileInfo(QuarantinePath);
            if (!info.Exists)
            {
                if (_cachedState is not null && _cachedStateWriteTicks == 0) return _cachedState;
                _cachedState = new ShaderQuarantineState();
                _cachedStateWriteTicks = 0;
                _cachedStateLength = 0;
                return _cachedState;
            }
            long ticks = info.LastWriteTimeUtc.Ticks;
            long length = info.Length;
            if (_cachedState is not null && _cachedStateWriteTicks == ticks && _cachedStateLength == length)
                return _cachedState;
            using var fs = new FileStream(QuarantinePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var loaded = JsonSerializer.Deserialize(fs, ShaderPluginManifestJsonContext.Default.ShaderQuarantineState) ?? new ShaderQuarantineState();
            loaded.Entries.RemoveAll(static e => e is null);
            _cachedState = loaded;
            _cachedStateWriteTicks = ticks;
            _cachedStateLength = length;
            return loaded;
        }
        catch
        {
            return _cachedState ?? new ShaderQuarantineState();
        }
    }

    private static (long Ticks, long Length) TryGetFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : (0, 0);
        }
        catch
        {
            return (-1, -1);
        }
    }

    private bool WriteAtomicUnsafe(string targetPath, byte[] bytes)
    {
        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(stateDirectory);
            tempPath = Path.Combine(stateDirectory, $"{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush();
            }
            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (tempPath is not null)
                DeleteQuietly(tempPath);
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}
