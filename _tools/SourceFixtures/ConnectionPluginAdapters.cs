using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

public sealed partial class WebDavLibraryService
{
    internal static string MapHealthErrorCode(SourcePluginHealthState health) =>
        health == SourcePluginHealthState.PluginMissing ? "PluginMissing" : "PluginInvalid";

    internal MusicSourceProviderDescriptor? GetProviderDescriptor(string? providerId) =>
        MusicSourceProviderRegistry.Default.TryGetDescriptor(providerId);

    internal Task<Func<string, CancellationToken, Task<List<RemoteTreeEntry>>>> OpenPluginFolderBrowserAsync(
        WebDavSource source, IReadOnlyDictionary<string, string>? secrets, CancellationToken token)
        => throw new NotSupportedException("No plugins are registered in this fixture.");

    internal Task TestSourceAsync(WebDavSource source, string? password, IReadOnlyDictionary<string, string>? secrets,
        CancellationToken token) => GetProviderDescriptor(source.EffectiveProviderId) != null
            ? Task.Delay(10, token)
            : throw new NotSupportedException("No plugins are registered in this fixture.");
}
