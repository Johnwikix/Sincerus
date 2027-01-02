using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

internal sealed partial class TestApp
{
    private async Task CheckActionRecoveryAsync(Music song, InfoBar notice, Button recover)
    {
        int before = await Store.ExecuteScalarAsync<int>("SELECT total_changes()");
        await Actions.AddToPlaylistAsync(new[] { new Music(), new Music { Id = int.MaxValue } });
        Check(!Actions.CanRetry && Actions.Message.Contains(string.Format(ToolUtils.GetString("MusicActionSkipped"), 1)) &&
            Actions.Message.Contains(string.Format(ToolUtils.GetString("MusicActionExpired"), 1)) &&
            await Store.ExecuteScalarAsync<int>("SELECT total_changes()") == before,
            "M08 no eligible row shows unavailable and stale counts without opening the picker or writing");
        var other = MainModel.SongsSource.First(row =>
            row.IsLocal && !row.IsCueTrack && row.IsFavorite && row.SongId != song.SongId);
        var target = new MusicActionTarget(song.Id);
        int attempts = 0;
        bool loseFirstUpdate = false;
        // Fault one real subscription only. The DB, command, projection and Dispatcher run as shipped.
        using var observer = Hearts.Observe(new(target, song.Id, song.SongId, true, false), _ =>
        {
            ++attempts;
            if (!loseFirstUpdate) return;
            loseFirstUpdate = false;
            throw new InvalidOperationException("Isolated observer failure");
        });

        await Store.ExecuteAsync("""
            CREATE TEMP TRIGGER RejectSecondClick BEFORE UPDATE OF IsFavorite ON Song
            WHEN NEW.IsFavorite=1 AND OLD.IsFavorite=0
            BEGIN SELECT RAISE(ABORT,'M03 isolated second click failure'); END
            """);
        try
        {
            // Both calls see the same original icon. Only the second FIFO intent is a love.
            await Task.WhenAll(Actions.ToggleAsync(song), Actions.ToggleAsync(song));
            Check(Actions.CanRetry && await IsFavoriteAsync(song) == 0 && attempts == 1,
                "M03 second click fails in storage after the first click committed");
        }
        finally { await Store.ExecuteAsync("DROP TRIGGER RejectSecondClick"); }
        await Actions.RetryCommand.ExecuteAsync(null);
        Check(!Actions.CanRetry && await IsFavoriteAsync(song) == 1 && attempts == 2,
            "M03 retry uses the actual queued goal and reverses the first click");

        loseFirstUpdate = true;
        await Actions.SetFavoritesAsync(new[] { song, new Music(), other }, false);
        await UntilAsync(() => notice.IsOpen && recover.Visibility == Visibility.Visible && recover.IsEnabled,
            "M05 pending recovery button is independently bound");
        Check(await IsFavoriteAsync(song) == 0 && await IsFavoriteAsync(other) == 0 &&
            notice.Message.Contains(string.Format(ToolUtils.GetString("MusicActionSummary"), 2, 0, 1)) &&
            notice.Message.Contains(string.Format(ToolUtils.GetString("MusicActionAwaitRefresh"), 1)) &&
            notice.Message.Contains(string.Format(ToolUtils.GetString("MusicActionSkipped"), 1)) &&
            !Actions.CanRetry && Actions.HasRecovery && recover.Command == Actions.RecoverCommand,
            "M05 unlove batch includes the saved tail, skipped row and pending projection");
        int writes = await Store.ExecuteScalarAsync<int>("SELECT total_changes()");
        notice.IsOpen = false;
        await UntilAsync(() => !Actions.IsOpen, "M05 close the first notice");
        await Actions.AddToPlaylistAsync(Enumerable.Repeat(song, 201).ToArray());
        Check(notice.IsOpen && Actions.HasRecovery && Equals(recover.Content,
            string.Format(ToolUtils.GetString("MusicActionCheck"), 1)), "M05 replacing the notice preserves recovery");
        notice.IsOpen = false;
        await UntilAsync(() => !Actions.IsOpen && recover.ActualWidth > 0, "M05 recovery survives a second close");
        await SendPickerKeyAsync(recover, 0x0D);
        await UntilAsync(() => !Actions.HasRecovery && !Actions.RecoverCommand.IsRunning,
            "M05 retry only the affected subscription");
        Check(attempts == 4 && recover.Visibility == Visibility.Collapsed &&
            await Store.ExecuteScalarAsync<int>("SELECT total_changes()") == writes &&
            await IsFavoriteAsync(song) == 0 && await IsFavoriteAsync(other) == 0,
            "M05 recovery by keyboard re-reads the commit without replaying writes");
        await Actions.SetFavoritesAsync(new[] { song, other });

        static Task<int> IsFavoriteAsync(Music row) =>
            Store.ExecuteScalarAsync<int>("SELECT IsFavorite FROM Song WHERE Id=?", row.SongId);
    }
}
