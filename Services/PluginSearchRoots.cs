#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace WinUIMusicPlayer.Services;

/// <summary>新目录优先。只读扫描和播放器共用目录策略，不搬动已有插件或隔离记录。</summary>
internal readonly record struct PluginSearchRoots(string Primary, string? Legacy)
{
    internal string StateDirectory => Path.Combine(Primary, ".state");
    internal string? LegacyStateDirectory => Legacy is null ? null : Path.Combine(Legacy, ".state");

    internal static bool Contains(string root, string folder) =>
        folder.Length > root.Length &&
        folder.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        (Path.EndsInDirectorySeparator(root) || folder[root.Length] is '\\' or '/');

    internal IEnumerable<string> Enumerate(Func<string, string[]> list, Action<string> onBusy)
    {
        foreach (string folder in Read(Primary, list, onBusy)) yield return folder;
        if (Legacy is not null)
            foreach (string folder in Read(Legacy, list, onBusy)) yield return folder;
    }

    private static string[] Read(string root, Func<string, string[]> list, Action<string> onBusy)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return [];
        try
        {
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return [];
            string[] folders = list(root);
            Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
            return folders;
        }
        catch (DirectoryNotFoundException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
        catch (IOException)
        {
            // A busy root may retain its previous snapshot. Never restore a missing or denied root.
            onBusy(root);
            return [];
        }
    }
}
