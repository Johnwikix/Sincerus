#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services;

internal sealed class MusicActionPublisher(MusicDatabaseService database, MusicStateIndex state)
    : IMusicActionPublisher
{
    public void NotifyCommitted(MusicActionKind kind, MusicActionResult change)
    {
        if (kind == MusicActionKind.Pin || !change.Items.Any(static item => item.Status == MusicActionStatus.Applied))
            return;

        // Wake the sync worker even if the UI is already closing. Never repeat on a projection retry.
        database.NotifyRemoteSyncDataChanged();
    }

    public Task PublishAsync(MusicActionKind kind, MusicActionResult change) =>
        database.PublishMusicActionAsync(kind, change, state);
}

public partial class MusicDatabaseService
{
    internal async Task PublishMusicActionAsync(MusicActionKind kind, MusicActionResult change, MusicStateIndex state)
    {
        bool delivered = false;
        // Reuse both the library publication gate and the Dispatcher turn. Pin-only changes may have no SQL delta.
        await PublishLibraryChangesCoreAsync(CancellationToken.None, kind == MusicActionKind.Favorite,
            change.CreatedPlaylist, () =>
            {
                // A canceled relationship can follow a committed version. Bind only the confirmed identity.
                var projected = change.Items.Any(static item => item.Materialized &&
                    item.Status is MusicActionStatus.Canceled or MusicActionStatus.Failed)
                    ? change.Items.Select(static item => item.Materialized &&
                        item.Status is MusicActionStatus.Canceled or MusicActionStatus.Failed
                        ? item with { Status = MusicActionStatus.Unchanged } : item).ToArray()
                    : change.Items;
                state.Apply(projected, change.Sequence);
                AppViewModel.MusicActions?.Projection.VersionsAdded(projected);
                if (kind == MusicActionKind.Pin) PinnedRadioStationsChanged?.Invoke();
                if (kind != MusicActionKind.Pin && change.Items.Any(static item => item.Status == MusicActionStatus.Applied))
                {
                    if (kind == MusicActionKind.Favorite) AppViewModel.NotifySharedFavoriteChanged();
                    NotifyRecommendationPreferencesChanged();
                }
                delivered = true;
            }).ConfigureAwait(false);

        if (!delivered)
        {
            _librarySnapshotRequired = true;
            throw new InvalidOperationException("Library projection is unavailable.");
        }
    }
}
