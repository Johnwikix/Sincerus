using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(AutomationPlaylistIdRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(AutomationPlaylistEntryRow))]
    internal async Task PublishPlaylistChangesAsync(CancellationToken token = default)
    {
        var window = App.MainWindow;
        if (window is null || AppViewModel is null) return;
        // Post-commit UI publication must not be cancelled by a timed-out client pipe request.
        await _remoteSyncPublishGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await PublishLibraryChangesAsync(CancellationToken.None, refreshAllViews: true).ConfigureAwait(false);
            var saved = await _dbConnection.QueryAsync<PlayList>("SELECT * FROM PlayList ORDER BY SortOrder,Id")
                .ConfigureAwait(false);
            await window.DispatcherQueue.EnqueueAsync(() =>
            {
                if (!AppViewModel.CanPublishState) return Task.CompletedTask;
                AppViewModel.ApplyLibraryPlaylists(saved);
                return AppViewModel.RefreshPlayListSongMapping();
            }).ConfigureAwait(false);
        }
        finally { _remoteSyncPublishGate.Release(); }
    }

    internal async Task<(List<int> AddedEntryIds, List<int> SkippedMusicIds, List<int> InvalidMusicIds)>
        AddTracksToPlayListForAutomationAsync(int playlistId, IReadOnlyList<int> musicIds, int? position,
            bool pinCueTracks, CancellationToken token = default)
    {
        List<int> added = [];
        List<int> skipped = [];
        List<int> invalid = [];
        bool changed = false;

        await _dbConnection.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            if (db.Find<PlayList>(playlistId) is null)
                throw new InvalidDataException("playlist_not_found");

            var existingRows = db.Query<AutomationPlaylistEntryRow>(
                "SELECT Id,[Order],SongId,MusicId,RequestedMusicId FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC,Id ASC",
                playlistId);
            var existingSongs = new HashSet<int>();
            var existingPinned = new HashSet<int>();
            var existingUnlinkedMusic = new HashSet<int>();
            var orderedIds = new List<int>(existingRows.Count + musicIds.Count);
            var originalOrder = new Dictionary<int, int>(existingRows.Count);
            foreach (var row in existingRows)
            {
                orderedIds.Add(row.Id);
                originalOrder[row.Id] = row.Order;
                if (row.RequestedMusicId.HasValue) existingPinned.Add(row.RequestedMusicId.Value);
                if (row.SongId > 0) existingSongs.Add(row.SongId);
                else if (row.MusicId > 0) existingUnlinkedMusic.Add(row.MusicId);
            }

            int insertAt = position.HasValue ? Math.Clamp(position.Value, 0, orderedIds.Count) : orderedIds.Count;
            int insertedOffset = 0;
            foreach (int id in musicIds)
            {
                token.ThrowIfCancellationRequested();
                var music = db.Find<Music>(id);
                if (music is null || music.IsDetached || music.IsCueContainer)
                {
                    invalid.Add(id);
                    continue;
                }

                bool pin = pinCueTracks && music.IsCueTrack;
                bool duplicate = pin
                    ? existingPinned.Contains(id)
                    : music.SongId > 0 ? existingSongs.Contains(music.SongId) : existingUnlinkedMusic.Contains(id);
                if (duplicate)
                {
                    skipped.Add(id);
                    continue;
                }

                var entry = new PlayListMusic
                {
                    PlayListId = playlistId,
                    MusicId = id,
                    SongId = music.SongId,
                    RequestedMusicId = pin ? id : null,
                    Order = 0
                };
                db.Insert(entry);
                added.Add(entry.Id);
                orderedIds.Insert(insertAt + insertedOffset++, entry.Id);
                if (pin) existingPinned.Add(id);
                if (music.SongId > 0) existingSongs.Add(music.SongId);
                else existingUnlinkedMusic.Add(id);
            }

            if (added.Count == 0) return;

            int total = orderedIds.Count;
            for (int i = 0; i < total; i++)
            {
                int entryId = orderedIds[i];
                int desiredOrder = total - i;
                if (!originalOrder.TryGetValue(entryId, out int currentOrder) || currentOrder != desiredOrder)
                {
                    db.Execute("UPDATE PlayListMusic SET [Order]=? WHERE PlayListId=? AND Id=?",
                        desiredOrder, playlistId, entryId);
                }
            }
            RemoteSyncStore.AdvanceRevision(db);
            changed = true;
        }).ConfigureAwait(false);

        if (changed)
        {
            RemoteSyncDataChanged?.Invoke();
            await PublishPlaylistChangesAsync(token).ConfigureAwait(false);
        }
        return (added, skipped, invalid);
    }

    internal async Task<int> RemoveTracksFromPlayListForAutomationAsync(int playlistId,
        IReadOnlyList<int>? entryIds, IReadOnlyList<int>? musicIds, CancellationToken token = default)
    {
        int removed = 0;
        await _dbConnection.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            if (db.Find<PlayList>(playlistId) is null)
                throw new InvalidDataException("playlist_not_found");

            if ((entryIds is null || entryIds.Count == 0) && (musicIds is null || musicIds.Count == 0)) return;

            var entrySet = entryIds is { Count: > 0 } ? entryIds.ToHashSet() : null;
            var musicSet = musicIds is { Count: > 0 } ? musicIds.ToHashSet() : null;
            HashSet<int>? songSet = null;
            if (musicSet != null)
            {
                songSet = [];
                foreach (int mid in musicSet)
                {
                    var m = db.Find<Music>(mid);
                    if (m is { IsDetached: false, IsCueContainer: false, SongId: > 0 })
                        songSet.Add(m.SongId);
                }
            }
            var rows = db.Query<AutomationPlaylistEntryRow>(
                "SELECT Id,SongId,MusicId,RequestedMusicId FROM PlayListMusic WHERE PlayListId=?",
                playlistId);
            var matchedIds = new List<int>();
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                bool matchEntry = entrySet != null && entrySet.Contains(row.Id);
                bool matchMusic = musicSet != null &&
                    (musicSet.Contains(row.MusicId) ||
                     (row.RequestedMusicId.HasValue && musicSet.Contains(row.RequestedMusicId.Value)) ||
                     (row.RequestedMusicId is null && row.SongId > 0 && songSet!.Contains(row.SongId)));
                if (matchEntry || matchMusic) matchedIds.Add(row.Id);
            }
            if (matchedIds.Count == 0) return;

            foreach (int id in matchedIds)
            {
                token.ThrowIfCancellationRequested();
                RemoteSyncStore.RecordPlaylistRemoval(db, playlistId, id);
                removed += db.Execute("DELETE FROM PlayListMusic WHERE PlayListId=? AND Id=?", playlistId, id);
            }
            if (removed > 0) RemoteSyncStore.AdvanceRevision(db);
        }).ConfigureAwait(false);

        if (removed > 0)
        {
            RemoteSyncDataChanged?.Invoke();
            await PublishPlaylistChangesAsync(token).ConfigureAwait(false);
        }
        return removed;
    }

    internal async Task<int> ReorderPlayListsForAutomationAsync(IReadOnlyList<int> playlistIds,
        CancellationToken token = default)
    {
        int updated = 0;
        await _dbConnection.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            var existing = db.Query<AutomationPlaylistIdRow>("SELECT Id FROM PlayList ORDER BY SortOrder,Id");
            var existingSet = existing.Select(static r => r.Id).ToHashSet();
            foreach (int id in playlistIds)
            {
                if (!existingSet.Contains(id))
                    throw new InvalidDataException("playlist_not_found");
            }

            var requestedSet = playlistIds.ToHashSet();
            var finalOrder = new List<int>(existing.Count);
            finalOrder.AddRange(playlistIds);
            foreach (var row in existing)
            {
                if (!requestedSet.Contains(row.Id))
                    finalOrder.Add(row.Id);
            }

            for (int i = 0; i < finalOrder.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                int desiredOrder = i + 1;
                updated += db.Execute("UPDATE PlayList SET [SortOrder]=? WHERE Id=? AND [SortOrder] IS NOT ?",
                    desiredOrder, finalOrder[i], desiredOrder);
            }
        }).ConfigureAwait(false);

        if (updated > 0)
            await PublishPlaylistChangesAsync(token).ConfigureAwait(false);
        return updated;
    }

    internal async Task<int> ReorderPlayListTracksForAutomationAsync(int playlistId, IReadOnlyList<int> entryIds,
        CancellationToken token = default)
    {
        int updated = 0;
        await _dbConnection.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            if (db.Find<PlayList>(playlistId) is null)
                throw new InvalidDataException("playlist_not_found");

            var existing = db.Query<AutomationPlaylistEntryRow>(
                "SELECT Id,[Order],SongId,MusicId,RequestedMusicId FROM PlayListMusic WHERE PlayListId=? ORDER BY [Order] DESC,Id ASC",
                playlistId);
            var existingOrder = existing.ToDictionary(static r => r.Id, static r => r.Order);
            foreach (int id in entryIds)
            {
                if (!existingOrder.ContainsKey(id))
                    throw new InvalidDataException("not_found");
            }

            var requestedSet = entryIds.ToHashSet();
            var finalOrder = new List<int>(existing.Count);
            finalOrder.AddRange(entryIds);
            foreach (var row in existing)
            {
                if (!requestedSet.Contains(row.Id))
                    finalOrder.Add(row.Id);
            }

            int total = finalOrder.Count;
            for (int i = 0; i < total; i++)
            {
                token.ThrowIfCancellationRequested();
                int entryId = finalOrder[i];
                int desiredOrder = total - i;
                if (existingOrder[entryId] != desiredOrder)
                {
                    updated += db.Execute("UPDATE PlayListMusic SET [Order]=? WHERE PlayListId=? AND Id=? AND [Order]<>?",
                        desiredOrder, playlistId, entryId, desiredOrder);
                }
            }
            if (updated > 0) RemoteSyncStore.AdvanceRevision(db);
        }).ConfigureAwait(false);

        if (updated > 0)
        {
            RemoteSyncDataChanged?.Invoke();
            await PublishPlaylistChangesAsync(token).ConfigureAwait(false);
        }
        return updated;
    }

    private sealed class AutomationPlaylistIdRow
    {
        public int Id { get; set; }
    }

    private sealed class AutomationPlaylistEntryRow
    {
        public int Id { get; set; }
        public int Order { get; set; }
        public int SongId { get; set; }
        public int MusicId { get; set; }
        public int? RequestedMusicId { get; set; }
    }
}
