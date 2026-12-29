#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services;

// Keep the source-local identifier opaque. A provider name alone does not distinguish accounts.
public sealed record OnlineKey(int SourceId, string ProviderId, string Kind, string ExternalId);
public sealed record SourceStamp(int ConfigurationRevision, string ApprovedPermissionsHash = "",
    string ContentHash = "", long AccountGeneration = 0)
{
    // A package may be replaced and restored byte-for-byte while a picker is open.
    internal long ActivationGeneration { get; init; }

    internal static SourceStamp Capture(WebDavSource source, MusicSourceProviderDescriptor? descriptor)
    {
        // 保存来源（包括刷新凭据）会增加 ConfigurationRevision。运行时另区分同代中被替换的配置。
        // 进程内摘要不落库，重启后必须从当前实例重新取得 stamp。
        long generation = descriptor is not { SchemaVersion: >= 3 } &&
            string.IsNullOrEmpty(source.UserName) && string.IsNullOrEmpty(source.ProviderConfigJson)
            && string.IsNullOrEmpty(source.BaseUri) && string.IsNullOrEmpty(source.Roots)
            ? 0 : HashCode.Combine(source.UserName, source.CredentialKey, source.ProviderConfigJson, source.BaseUri, source.Roots);
        return new(source.ConfigurationRevision, source.ApprovedPermissionsHash,
            descriptor?.ContentHash ?? "", generation) { ActivationGeneration = descriptor?.ActivationGeneration ?? 0 };
    }
}

// Snapshot data, never a live control or a mutable Music shared with the queue.
public sealed record TrackSnapshot(string Title, string Artist, string Album, string CoverId,
    string ExtraMetaJson, long DurationMs = 0, string Codec = "", int BitRate = 0,
    string HomepageUrl = "", string Subtitle = "", string Tags = "");

public sealed record MusicActionTarget(int MusicId = 0, OnlineKey? Online = null,
    SourceStamp? Stamp = null, TrackSnapshot? Track = null, bool PinCue = false);

public enum MusicActionStatus { Applied, Unchanged, Unsupported, Stale, Denied, Canceled, Failed }
public enum MusicActionKind { Favorite, Pin, AddToPlaylist }

public sealed record MusicIdentity(MusicActionTarget Target, int MusicId, int SongId,
    bool Favorite, bool Pinned, MusicActionStatus Status = MusicActionStatus.Unchanged,
    bool Materialized = false, string Reason = "", int EntryId = 0);

public sealed record PlaylistDestination(int PlaylistId = 0, string? NewName = null);

public readonly record struct MusicActionCapabilities(bool CanFavorite, bool CanPin,
    bool CanAddToPlaylist, string Reason = "");

// Items have the same order and cardinality as the accepted selection, including duplicates.
public sealed record MusicActionResult(IReadOnlyList<MusicIdentity> Items, int PlaylistId = 0,
    long Sequence = 0, bool RefreshPending = false, bool CreatedPlaylist = false,
    Guid OperationId = default, string Rejection = "", bool? Desired = null, PlaylistDestination? Destination = null)
{
    public bool HasChanges
    {
        get
        {
            foreach (var item in Items)
                if (item.Materialized || item.Status == MusicActionStatus.Applied) return true;
            return false;
        }
    }
}

internal interface IMusicActionPublisher
{
    // Signal effects of a confirmed transaction once. Retrying the projection must not repeat them.
    void NotifyCommitted(MusicActionKind kind, MusicActionResult change);
    Task PublishAsync(MusicActionKind kind, MusicActionResult change);
}

internal interface ITrackMaterializer
{
    Task<IReadOnlyList<MusicIdentity>> EnsureManyAsync(IReadOnlyList<MusicActionTarget> targets, CancellationToken token);
}

internal interface IPlaylistWriter
{
    Task<MusicActionStatus> ValidateDestinationAsync(PlaylistDestination destination, CancellationToken token);
    Task<MusicActionResult> AddToPlaylistAsync(IReadOnlyList<MusicIdentity> identities,
        PlaylistDestination destination, CancellationToken token);
    Task<MusicActionResult> ReconcileAsync(MusicActionResult uncertain, CancellationToken token);
}
