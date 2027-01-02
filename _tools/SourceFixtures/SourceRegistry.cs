using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer
{
    public static class AppData { public static string SystemLanguage => "en-US"; }
}

namespace WinUIMusicPlayer.Services.RemoteSources
{
    internal sealed record RemoteSyncCapabilities;

    // Exercise the real descriptors and configuration types with an empty local plugin registry.
    public sealed class MusicSourceProviderRegistry
    {
        public static MusicSourceProviderRegistry Default { get; } = new();
        public event Action? CatalogChanged { add { } remove { } }
        internal MusicSourceProviderDescriptor? TestProvider { get; set; }
        public MusicSourceProviderDescriptor? TryGetDescriptor(string? providerId) =>
            TestProvider is { } descriptor && descriptor.Id == providerId ? descriptor : null;
        public IReadOnlyList<MusicSourceProviderDescriptor> GetPluginDescriptors() => [];
    }
}

namespace WinUIMusicPlayer.Services
{
    public sealed partial class WebDavLibraryService
    {
        public SourcePluginHealthState GetSourceHealth(WebDavSource source) =>
            source.Kind == RemoteSourceKind.Plugin ? SourcePluginHealthState.PluginMissing : SourcePluginHealthState.Ready;

        internal Task SaveAndScanSourceAsync(WebDavSource source, IReadOnlyDictionary<string, string>? secrets)
            => throw new NotSupportedException("No plugins are registered in this fixture.");
    }
}
