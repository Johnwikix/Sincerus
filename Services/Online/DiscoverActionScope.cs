#nullable enable
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services.Online;

/// <summary>Shared by one mapped batch. It never owns a page, collection, credential or service.</summary>
internal sealed record DiscoverActionScope(object Issuer, long Frame, long Revision, int SourceId,
    string ProviderId, SourceStamp Stamp)
{
    internal static DiscoverActionScope? Capture(object issuer, long frame, long revision, WebDavSource source,
        SourceStamp? expected)
    {
        if (source.Id <= 0 || !source.Enabled || Current(source) is not { } stamp ||
            expected is not null && expected != stamp) return null;
        return new(issuer, frame, revision, source.Id, source.EffectiveProviderId, stamp);
    }

    internal bool Accepts(object issuer, long frame, long revision, WebDavSource source) =>
        ReferenceEquals(Issuer, issuer) && Frame == frame && Revision == revision &&
        source.Enabled && SourceId == source.Id && ProviderId == source.EffectiveProviderId && Stamp == Current(source);

    private static SourceStamp? Current(WebDavSource source)
    {
        var descriptor = MusicSourceProviderRegistry.Default.TryGetDescriptor(source.EffectiveProviderId);
        return descriptor is { Status: MusicSourceProviderStatus.Ready, CatalogMode: SourceCatalogMode.OnDemand } &&
            descriptor.AcceptsApproval(source.ApprovedPermissionsHash) ? SourceStamp.Capture(source, descriptor) : null;
    }
}
