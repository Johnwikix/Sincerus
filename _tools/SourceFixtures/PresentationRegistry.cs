namespace WinUIMusicPlayer.Services.RemoteSources;

// Presentation-only fixtures have no installed plugins. The host should use its fallback labels.
public sealed record MusicSourceProviderDescriptor(string Id, string IconGlyph)
{
    public string ResolveLocalizedName(string? culture) => Id;
}

public sealed class MusicSourceProviderRegistry
{
    public static MusicSourceProviderRegistry Default { get; } = new();
    public MusicSourceProviderDescriptor? TryGetDescriptor(string? providerId) => null;
    public IReadOnlyList<MusicSourceProviderDescriptor> GetReadyPluginDescriptors() => [];
}
