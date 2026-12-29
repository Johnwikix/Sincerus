#nullable enable
using System;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.RemoteSources;

/// <summary>Proof belongs to the original queue occurrence, never the account found during restore.</summary>
internal static class OnlineTrackAuthorization
{
    internal static bool Matches(Music music, WebDavSource source, MusicSourceProviderDescriptor? descriptor)
    {
        if (music.OnlineTrack is not { RequiresMetadataResolution: false } track ||
            source is not { Enabled: true, Kind: RemoteSourceKind.Plugin, Id: > 0 } ||
            track.SourceId != source.Id || music.SourceId != source.Id ||
            descriptor is not { Status: MusicSourceProviderStatus.Ready, CatalogMode: SourceCatalogMode.OnDemand } ||
            !descriptor.Id.Equals(source.EffectiveProviderId, StringComparison.OrdinalIgnoreCase) ||
            !descriptor.Id.Equals(track.ProviderId, StringComparison.OrdinalIgnoreCase) ||
            !descriptor.AcceptsApproval(source.ApprovedPermissionsHash)) return false;
        if (track.SourceIdentity is not null)
            return track.SourceIdentity == OnlineCoverIdentity.CaptureSource(source);

        // Live entries are never checkpointed. An unbound station cannot be a legacy queue item.
        if (track.IsLiveStream) return false;
        // For legacy queues we can only establish a match on an unmodified public source.
        return source.ConfigurationRevision == 0 && !descriptor.Permissions.UsesUserBaseUri &&
            descriptor.ConfigFields.Count == 0 && string.IsNullOrEmpty(source.UserName) &&
            string.IsNullOrEmpty(source.BaseUri) && string.IsNullOrEmpty(source.Roots) &&
            (string.IsNullOrWhiteSpace(source.ProviderConfigJson) || source.ProviderConfigJson.Trim() == "{}");
    }
}
