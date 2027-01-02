using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.LastFm;

namespace WinUIMusicPlayer.Services.Automation;

public sealed class FavoritesAutomationService(MusicDatabaseService database, LastFmService lastFm)
{
    internal async Task<Reply> ExecuteAsync(Query query, CollectionOperation op, Func<Task<Reply>> execute, CancellationToken token)
    {
        if (op.Preview || query.Favorites!.Action == "export-m3u8") return await execute().ConfigureAwait(false);
        long editVersion = database.BeginFavoriteTransfer();
        Reply? result = null;
        try
        {
            if (query.Favorites.Action == "reorder") result = await execute().ConfigureAwait(false);
            else
            {
                result = await lastFm.RunFavoriteEditAsync(async enqueue =>
                {
                    op.Context = enqueue;
                    try { return result = await execute().ConfigureAwait(false); }
                    finally { op.Context = null; }
                }, () => op.Committed, token).ConfigureAwait(false);
            }
            if (!op.Committed) return result;
            if (op.State is List<AutomationFavoriteEdits.Change> { Count: > 0 } changes)
            {
                var updates = changes.ConvertAll(static change =>
                    new FavoriteM3u8Transfer.AppliedFavorite(change.SongId, change.Order));
                try { await database.PublishImportedFavoritesAsync(updates, editVersion).ConfigureAwait(false); }
                finally
                {
                    if (query.Favorites.Action != "reorder")
                    {
                        try { database.NotifyRemoteSyncDataChanged(); }
                        finally { database.NotifyRecommendationPreferencesChanged(); }
                    }
                }
            }
            return result with { Publication = "applied" };
        }
        catch when (op.Committed && result != null) { return result with { Publication = "next_start" }; }
        finally { database.EndFavoriteTransfer(); }
    }
}
