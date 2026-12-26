using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SQLite;

namespace WinUIMusicPlayer.Services.Automation;

public sealed class VersionsAutomationService(MusicDatabaseService database)
{
    private SQLiteAsyncConnection Db => database.GetDbConnection();

    internal async Task<Reply> ExecuteAsync(VersionsCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return command.Action switch
            {
                "set-preferred" => await SetPreferredAsync(command, token).ConfigureAwait(false),
                _ => throw new InvalidDataException("invalid_arguments")
            };
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException("state_conflict", ex);
        }
    }

    private async Task<Reply> SetPreferredAsync(VersionsCommand command, CancellationToken token)
    {
        int anchorMusicId = 0;
        int songId = 0;
        int? preferred = command.Clear == true ? null : command.PreferredMusicId;

        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            songId = AutomationCollectionQueries.ResolveSongId(db.Handle, command, token);
            var exists = db.ExecuteScalar<int>(
                "SELECT COUNT(*) FROM Song WHERE Id=? AND MergedIntoSongId IS NULL", songId);
            if (exists == 0) throw new InvalidDataException("not_found");

            anchorMusicId = db.ExecuteScalar<int>(
                "SELECT Id FROM Music WHERE SongId=? AND COALESCE(IsDetached,0)=0 ORDER BY Id LIMIT 1", songId);
            if (anchorMusicId <= 0) throw new InvalidDataException("not_found");

            if (preferred is int prefId)
            {
                int valid = db.ExecuteScalar<int>(
                    "SELECT COUNT(*) FROM Music WHERE Id=? AND SongId=? AND COALESCE(IsDetached,0)=0 AND COALESCE(IsCueContainer,0)=0",
                    prefId, songId);
                if (valid != 1) throw new InvalidDataException("not_found");
            }
        }).ConfigureAwait(false);

        await database.Versions.SetPreferredAsync(anchorMusicId, preferred, token).ConfigureAwait(false);
        await database.PublishLibraryChangesAsync(CancellationToken.None, refreshAllViews: true).ConfigureAwait(false);

        SongVersionGroupInfo? group = null;
        await Db.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            group = AutomationCollectionQueries.ReadGroup(db.Handle, songId, token);
        }).ConfigureAwait(false);

        return new("ok", Versions: new("set-preferred", Group: group));
    }
}
