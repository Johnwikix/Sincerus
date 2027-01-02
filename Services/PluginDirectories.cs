#nullable enable
using System;
using System.IO;

namespace WinUIMusicPlayer.Services;

internal static class PluginDirectories
{
    private static string PlayerDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OriginalSoundPlayer");

    internal static string Root => Path.Combine(PlayerDirectory, "Plugins");
    internal static string Sources => Path.Combine(Root, "Sources");
    internal static string Shaders => ShadersAt(PlayerDirectory);
    internal static string Lyrics => Path.Combine(Root, "Lyrics");
    internal static string Audio => AudioAt(PlayerDirectory);

    internal static string ShadersAt(string playerDirectory) => Path.Combine(playerDirectory, "Plugins", "Shaders");
    internal static string AudioAt(string playerDirectory) => Path.Combine(playerDirectory, "Plugins", "Audio");
    internal static string StateAt(string root) => Path.Combine(root, ".state");

    // Busy directories can reuse their last snapshot. Missing or denied directories must retire it.
    internal static string[] ReadFolders(string root, out bool busy, Func<string, string[]>? enumerate = null)
    {
        busy = false;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return [];
        try
        {
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return [];
            string[] folders = enumerate is null ? Directory.GetDirectories(root) : enumerate(root);
            Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
            return folders;
        }
        catch (DirectoryNotFoundException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
        catch (IOException)
        {
            busy = true;
            return [];
        }
    }

    internal static bool Contains(string root, string folder) =>
        folder.Length > root.Length &&
        folder.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        (Path.EndsInDirectorySeparator(root) || folder[root.Length] is '\\' or '/');

    internal static void EnsureCreated()
    {
        Directory.CreateDirectory(Sources);
        Directory.CreateDirectory(Shaders);
        Directory.CreateDirectory(Lyrics);
        Directory.CreateDirectory(Audio);
    }
}
