using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    // A display-only override changes neither the tag write queue nor the source's ImageHash.
    // Keeping the catalog key lets reset pick up the latest server version after a rescan.
    internal async Task<string> SetManualSongCoverAsync(Music music, long expectedRevision, byte[]? bytes, CancellationToken token)
    {
        var id = music.Id;
        var sourceId = music.SourceId;
        var path = music.Path;
        var previous = music.CoverOverridePath ?? "";
        var hash = music.ImageHash ?? "";
        var root = AppSettings.MusicCoverCache;
        if (id <= 0 || music.MetadataRevision != expectedRevision ||
            bytes is null && !previous.EndsWith(".manual", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("MusicMetadataConflict");

        await _metadataGate.WaitAsync(token);
        string result = "";
        bool committed = false;
        try
        {
            if (bytes is not null)
                result = await ManualCoverStore.SaveSongAsync(root, id, bytes, token).ConfigureAwait(false);
            else if (WebDavCachePaths.IsVersionCoverKey(hash))
                result = Path.Combine(Path.GetDirectoryName(_dbConnection.DatabasePath)!, "VersionCovers", hash + ".bin");
            else
                result = "";

            token.ThrowIfCancellationRequested();
            if (root != AppSettings.MusicCoverCache ||
                await _dbConnection.ExecuteAsync("""
                    UPDATE Music SET CoverOverridePath=?, MetadataRevision=MetadataRevision+1
                    WHERE Id=? AND SourceId=? AND Path=? AND MetadataRevision=? AND coalesce(CoverOverridePath,'')=?
                    """, result, id, sourceId, path, expectedRevision, previous).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("MusicMetadataConflict");
            committed = true;
        }
        finally
        {
            try
            {
                var unused = committed ? previous : result;
                if (unused.EndsWith(".manual", StringComparison.OrdinalIgnoreCase) && result != previous &&
                    await _dbConnection.ExecuteScalarAsync<int>(
                        "SELECT EXISTS(SELECT 1 FROM Music WHERE CoverOverridePath=? COLLATE NOCASE)", unused)
                        .ConfigureAwait(false) == 0)
                    ManualCoverStore.DeleteSong(root, id, unused);
            }
            catch (Exception ex)
            {
                // A failed cleanup must not turn an already committed edit into a failed save.
                System.Diagnostics.Trace.TraceWarning("Manual cover cleanup failed: {0}", ex.Message);
            }
            finally { _metadataGate.Release(); }
        }
        await PublishLibraryChangesAsync().ConfigureAwait(false);
        return result;
    }
}
