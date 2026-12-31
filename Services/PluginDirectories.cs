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
    internal static string LegacySources => Path.Combine(PlayerDirectory, "SourcePlugins");
    internal static string LegacyShaders => LegacyShadersAt(PlayerDirectory);

    internal static string ShadersAt(string playerDirectory) => Path.Combine(playerDirectory, "Plugins", "Shaders");
    internal static string AudioAt(string playerDirectory) => Path.Combine(playerDirectory, "Plugins", "Audio");
    internal static string LegacyShadersAt(string playerDirectory) => Path.Combine(playerDirectory, "ShaderBackgrounds");

    internal static void EnsureCreated()
    {
        Directory.CreateDirectory(Sources);
        Directory.CreateDirectory(Shaders);
        Directory.CreateDirectory(Lyrics);
        Directory.CreateDirectory(Audio);
    }
}
