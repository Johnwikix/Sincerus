using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.LastFm;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services.Automation;

public sealed class FavoritesAutomationService(MusicDatabaseService database, AppViewModel appViewModel, LastFmService lastFm)
{
    private const int ExportContentJsonMarginBytes = 64 * 1024;
    private SQLiteAsyncConnection Db => database.GetDbConnection();

    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(FavoriteSongRow))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(FavoriteMemberRow))]
    internal async Task<Reply> ExecuteAsync(FavoritesCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return command.Action switch
        {
            "list" => await ListAsync(command, token).ConfigureAwait(false),
            "add" => await AddAsync(command, token).ConfigureAwait(false),
            "remove" => await RemoveAsync(command, token).ConfigureAwait(false),
            "reorder" => await ReorderAsync(command, token).ConfigureAwait(false),
            "export-m3u8" => await ExportM3u8Async(command, token).ConfigureAwait(false),
            "import-m3u8" => await ImportM3u8Async(command, token).ConfigureAwait(false),
            _ => throw new InvalidDataException("invalid_arguments")
        };
    }

    private async Task<Reply> ListAsync(FavoritesCommand command, CancellationToken token)
    {
        FavoritesResult? page = null;
        await Db.RunInTransactionAsync(db => page = AutomationCollectionReader.ListFavorites(db, command, token)).ConfigureAwait(false);
        return new("ok", Favorites: page);
    }

    private async Task<Reply> AddAsync(FavoritesCommand command, CancellationToken token)
    {
        var (changed, skipped, invalid, appliedSongs) = await ApplyBatchAsync(command.MusicIds!, loved: true, token)
            .ConfigureAwait(false);
        return new("ok", Favorites: new(
            "add",
            ChangedMusicIds: changed,
            SkippedMusicIds: skipped,
            InvalidMusicIds: invalid));
    }

    private async Task<Reply> RemoveAsync(FavoritesCommand command, CancellationToken token)
    {
        var (changed, skipped, invalid, _) = await ApplyBatchAsync(command.MusicIds!, loved: false, token)
            .ConfigureAwait(false);
        return new("ok", Favorites: new(
            "remove",
            ChangedMusicIds: changed,
            SkippedMusicIds: skipped,
            InvalidMusicIds: invalid));
    }

    private async Task<(List<int> Changed, List<int> Skipped, List<int> Invalid, List<(int SongId, int Order)> AppliedSongs)>
        ApplyBatchAsync(int[] musicIds, bool loved, CancellationToken token)
    {
        var result = await lastFm.SaveFavoriteBatchAsync(tx =>
        {
            var changed = new List<int>();
            var skipped = new List<int>();
            var invalid = new List<int>();
            var appliedSongs = new List<(int SongId, int Order)>();
            var changes = new List<LastFmFavoriteChange>();
            var seenSongs = new HashSet<int>();

            int maxOrder = loved
                ? tx.ExecuteScalar<int>("SELECT COALESCE(MAX(FavoriteOrder), 0) FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL")
                : 0;

            foreach (int id in musicIds)
            {
                token.ThrowIfCancellationRequested();
                var music = tx.Find<Music>(id);
                if (music is null || music.IsDetached || music.IsCueContainer || music.SongId <= 0)
                {
                    invalid.Add(id);
                    continue;
                }
                var song = tx.FindWithQuery<FavoriteSongRow>(
                    "SELECT Id FROM Song WHERE Id=? AND MergedIntoSongId IS NULL",
                    music.SongId);
                if (song is null)
                {
                    invalid.Add(id);
                    continue;
                }
                bool isFav = tx.ExecuteScalar<int>("SELECT COALESCE(IsFavorite,0) FROM Song WHERE Id=?", song.Id) != 0;
                if (isFav == loved || !seenSongs.Add(song.Id))
                {
                    skipped.Add(id);
                    continue;
                }

                int newOrder = loved ? ++maxOrder : 0;
                tx.Execute("UPDATE Song SET IsFavorite=?, FavoriteOrder=?, Revision=Revision+1 WHERE Id=?",
                    loved, newOrder, song.Id);
                tx.Execute("UPDATE Music SET IsFavorite=?, [Order]=? WHERE SongId=?",
                    loved, newOrder, song.Id);

                changes.Add(new LastFmFavoriteChange(
                    id,
                    new(music.Title?.Trim() ?? "", music.Author?.Trim() ?? "", "", 0),
                    loved,
                    newOrder));
                changed.Add(id);
                appliedSongs.Add((song.Id, newOrder));
                database.ObserveFavoriteTransferEdit(song.Id);
            }

            return (changes, (changed, skipped, invalid, appliedSongs));
        }, token).ConfigureAwait(false);

        if (result.appliedSongs.Count > 0)
        {
            database.NotifyRemoteSyncDataChanged();
            if (App.MainWindow is { } window)
            {
                await window.DispatcherQueue.EnqueueAsync(() =>
                {
                    if (!appViewModel.CanPublishState) return;
                    foreach (var (songId, order) in result.appliedSongs)
                    {
                        foreach (var version in appViewModel.FindVersions(songId))
                        {
                            version.IsFavorite = loved;
                            version.Order = order;
                        }
                        if (appViewModel.CurrentPlayingMusic is { } current && current.SongId == songId)
                        {
                            current.IsFavorite = loved;
                            current.Order = order;
                        }
                    }
                    appViewModel.NotifyIdIndexChanged();
                    appViewModel.NotifySharedFavoriteChanged();
                    appViewModel.RefreshAllViews();
                }).ConfigureAwait(false);
            }
            database.NotifyRecommendationPreferencesChanged();
        }

        return result;
    }

    private async Task<Reply> ReorderAsync(FavoritesCommand command, CancellationToken token)
    {
        var orders = new List<LastFmFavoriteOrder>();
        var uiUpdates = new List<(int MusicId, int Order)>();

        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            var songs = db.Query<FavoriteSongRow>("""
                SELECT Id, FavoriteOrder
                FROM Song
                WHERE IsFavorite=1 AND MergedIntoSongId IS NULL
                ORDER BY FavoriteOrder DESC, Id ASC
                """);
            var members = db.Query<FavoriteMemberRow>("""
                SELECT m.Id, m.SongId
                FROM Music m
                JOIN Song s ON s.Id=m.SongId
                WHERE s.IsFavorite=1 AND s.MergedIntoSongId IS NULL
                  AND COALESCE(m.IsDetached,0)=0 AND COALESCE(m.IsCueContainer,0)=0
                ORDER BY m.IsMissing ASC, m.Id ASC
                """);

            var musicToSong = new Dictionary<int, int>(members.Count);
            var repBySong = new Dictionary<int, int>(songs.Count);
            var currentOrderBySong = new Dictionary<int, int>(songs.Count);
            foreach (var s in songs) currentOrderBySong[s.Id] = s.FavoriteOrder;
            foreach (var m in members)
            {
                musicToSong[m.Id] = m.SongId;
                repBySong.TryAdd(m.SongId, m.Id);
            }

            var requestedSongs = new List<int>(command.MusicIds!.Length);
            var requestedSet = new HashSet<int>(command.MusicIds.Length);
            foreach (int musicId in command.MusicIds)
            {
                if (!musicToSong.TryGetValue(musicId, out int songId))
                    throw new InvalidDataException("not_found");
                if (!requestedSet.Add(songId))
                    throw new InvalidDataException("invalid_arguments");
                requestedSongs.Add(songId);
            }

            var finalOrder = new List<int>(songs.Count);
            finalOrder.AddRange(requestedSongs);
            foreach (var s in songs)
            {
                if (!requestedSet.Contains(s.Id))
                    finalOrder.Add(s.Id);
            }

            int total = finalOrder.Count;
            for (int i = 0; i < total; i++)
            {
                int songId = finalOrder[i];
                int desiredOrder = total - i;
                if (currentOrderBySong[songId] != desiredOrder && repBySong.TryGetValue(songId, out int repId))
                {
                    orders.Add(new LastFmFavoriteOrder(repId, desiredOrder));
                    uiUpdates.Add((repId, desiredOrder));
                }
            }
        }).ConfigureAwait(false);

        if (orders.Count > 0)
        {
            await database.SaveFavoriteOrderAsync(orders).ConfigureAwait(false);
            if (App.MainWindow != null)
            {
                await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
                {
                    if (!appViewModel.CanPublishState) return;
                    foreach (var (musicId, order) in uiUpdates)
                    {
                        if (appViewModel.FindById(musicId) is { } live)
                            appViewModel.ApplyManualFavoriteOrder(live, order);
                    }
                    appViewModel.NotifySharedFavoriteChanged();
                    appViewModel.RefreshAllViews();
                }).ConfigureAwait(false);
            }
        }

        return new("ok", Favorites: new("reorder", UpdatedCount: orders.Count));
    }

    private async Task<Reply> ExportM3u8Async(FavoritesCommand command, CancellationToken token)
    {
        string? outputPath = command.OutputPath != null
            ? PlaylistAutomationService.ValidateM3u8Path(command.OutputPath, mustExist: false, command.Overwrite == true)
            : null;

        var preview = await database.PreviewFavoritesM3u8ExportAsync(token).ConfigureAwait(false);
        if (outputPath == null)
        {
            int byteCount = Encoding.UTF8.GetByteCount(preview.Content);
            if (byteCount > Wire.MaxBytes - ExportContentJsonMarginBytes)
                throw new InvalidDataException("too_large");
            return new("ok", Favorites: new(
                "export-m3u8",
                Export: new(preview.Count, preview.Writable, preview.SkippedItems.Count, Content: preview.Content)));
        }

        bool overwrite = command.Overwrite == true;
        FavoriteM3u8ExportResult result;
        try
        {
            result = await database.ExportFavoritesM3u8Async(outputPath, preview, token, overwrite).ConfigureAwait(false);
        }
        catch (IOException ex) when (!overwrite && File.Exists(outputPath))
        {
            throw new InvalidDataException("file_exists", ex);
        }
        long writtenBytes = result.Written > 0 && File.Exists(outputPath) ? new FileInfo(outputPath).Length : 0;
        return new("ok", Favorites: new(
            "export-m3u8",
            Export: new(preview.Count, result.Written, result.Skipped, OutputPath: outputPath, WrittenBytes: writtenBytes)));
    }

    private async Task<Reply> ImportM3u8Async(FavoritesCommand command, CancellationToken token)
    {
        string fullPath = PlaylistAutomationService.ValidateM3u8Path(command.Path!, mustExist: true, overwrite: false);
        FavoriteM3u8ImportPreview preview;
        try
        {
            preview = await database.PreviewFavoritesM3u8Async(fullPath, null, token).ConfigureAwait(false);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("invalid_m3u8", ex);
        }
        if (command.Apply != true)
        {
            return new("ok", Favorites: new(
                "import-m3u8",
                Import: new(
                    Applied: false,
                    SourcePath: fullPath,
                    NewCount: preview.NewCount,
                    AlreadyFavoriteCount: preview.AlreadyFavoriteCount,
                    DuplicateCount: preview.DuplicateCount,
                    UnmatchedCount: preview.UnmatchedCount,
                    AmbiguousCount: preview.AmbiguousCount,
                    UnverifiedRemoteCount: preview.UnverifiedRemoteCount)));
        }

        var applied = await database.ApplyFavoritesM3u8Async(preview, token).ConfigureAwait(false);
        return new("ok", Favorites: new(
            "import-m3u8",
            Import: new(
                Applied: true,
                SourcePath: fullPath,
                NewCount: preview.NewCount,
                AlreadyFavoriteCount: preview.AlreadyFavoriteCount,
                DuplicateCount: preview.DuplicateCount,
                UnmatchedCount: preview.UnmatchedCount,
                AmbiguousCount: preview.AmbiguousCount,
                UnverifiedRemoteCount: preview.UnverifiedRemoteCount,
                AddedCount: applied.Added,
                RejectedCount: applied.Rejected.Count)));
    }

    private sealed class FavoriteSongRow
    {
        public int Id { get; set; }
        public int FavoriteOrder { get; set; }
    }

    private sealed class FavoriteMemberRow
    {
        public int Id { get; set; }
        public int SongId { get; set; }
    }
}
