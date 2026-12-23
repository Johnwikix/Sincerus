using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ATL;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    // 在 UI 线程冻结目标身份和修订号。排队期间替换的成员不能被旧窗口的专辑批量保存覆盖。
    private readonly record struct AlbumTarget(int Id, string Path, string Album, long Revision)
    {
        internal static AlbumTarget[] Capture(IReadOnlyList<Music> tracks)
        {
            var targets = new AlbumTarget[tracks.Count];
            for (int i = 0; i < tracks.Count; i++)
            {
                var track = tracks[i];
                targets[i] = new(track.Id, track.Path, track.Album, track.MetadataRevision);
            }
            return targets;
        }

        internal void Verify(SQLite.SQLiteConnection db)
        {
            var stored = db.ExecuteScalar<string>("""
                SELECT COALESCE(Album,'') FROM Music WHERE Id=? AND SourceId=0 AND Path=? AND MetadataRevision=?
                    AND IsDetached=0 AND IsMissing=0 AND COALESCE(IsCueContainer,0)=0
                """, Id, Path, Revision);
            if (stored == null || stored != Album && !(AppData.UnknownAlbums.Contains(stored) && AppData.UnknownAlbums.Contains(Album)))
                throw new InvalidOperationException("MusicMetadataConflict");
        }
    }

    private static void ProtectAlbumEdit(SQLite.SQLiteConnection db, int musicId, AlbumTagEdit edit, bool includeAdditional)
    {
        if (edit.Album != null) ProtectField(db, musicId, "album");
        if (edit.Year != null) ProtectField(db, musicId, "year");
        if (includeAdditional)
        {
            if (edit.AlbumArtist != null) ProtectField(db, musicId, "albumArtist");
            if (edit.Genre != null) ProtectField(db, musicId, "genre");
        }
    }

    /// <summary>把变更字段写入专辑全部曲目的文件并同步数据库；单个文件被占用或失败不中断其余曲目，返回失败路径。</summary>
    public async Task<IReadOnlyList<string>> WriteAlbumTagsAsync(IReadOnlyList<Music> tracks, AlbumTagEdit edit, CancellationToken token,
        Action<int, long>? committed = null)
    {
        var targets = AlbumTarget.Capture(tracks);
        await WhenInitialized.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        using var lease = await LibraryOperationGate.EnterAsync(token, reportBusy: false);
        await _dbConnection.RunInTransactionAsync(db =>
        {
            foreach (var requested in targets) requested.Verify(db);
        });
        foreach (var target in tracks)
        {
            if (!target.CanEditFile || await _dbConnection.ExecuteScalarAsync<int>(
                "SELECT EXISTS(SELECT 1 FROM Music WHERE Path=? COLLATE NOCASE AND (IsCueContainer=1 OR (CueTrackNo>0 AND IsMissing=0 AND IsDetached=0)))", target.Path) != 0)
                throw new InvalidOperationException(ToolUtils.GetString(target.IsRemote ? "WebDavReadOnly" : "CueSharedSource"));
        }
        List<string> failed = [];
        for (int i = 0; i < tracks.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var music = tracks[i];
            var requested = targets[i];
            string path = requested.Path;
            if (music.IsRemote) throw new InvalidOperationException(ToolUtils.GetString("WebDavReadOnly"));
            await _metadataGate.WaitAsync(token);
            try
            {
                string queuedPath = Path.GetFullPath(path);
                var pending = await _dbConnection.FindWithQueryAsync<PendingMetadataWrite>(MetadataWriteHeaders + " WHERE Path=?", queuedPath);
                if (pending is not null)
                {
                    await WritePendingMetadataAsync(pending, token);
                    WakeMetadataWriter();
                    if (await _dbConnection.ExecuteScalarAsync<int>("SELECT EXISTS(SELECT 1 FROM PendingMetadataWrite WHERE Path=?)", queuedPath) != 0)
                    {
                        failed.Add(path);
                        continue;
                    }
                }
                await _dbConnection.RunInTransactionAsync(requested.Verify);
                var (tags, updated, length, ticks, writtenLength) = await Task.Run(() => WriteAlbumTagsCore(path, edit, token), token);
                long committedRevision = 0;
                await _dbConnection.RunInTransactionAsync(db =>
                {
                    requested.Verify(db);
                    ProtectAlbumEdit(db, requested.Id, edit, includeAdditional: true);
                    committedRevision = db.ExecuteScalar<long>("UPDATE Music SET Album=COALESCE(?,Album),Year=COALESCE(?,Year),UpdateTime=?,MetadataRevision=MetadataRevision+1 WHERE Id=? RETURNING MetadataRevision",
                        edit.Album, edit.Year, updated, music.Id);
                    // 其他标签的曲库补全只叠加到入库值，不参与上面的文件写入。
                    if (ConfirmOwnedFile(db, music.Id, path, length, ticks, writtenLength))
                    {
                        var readback = new Music { Id = music.Id, Path = path };
                        tags.ApplyTo(readback);
                        PreserveOwnedTags(db, readback, true);
                        tags = AdditionalMusicMetadata.From(readback);
                    }
                    MusicMetadataStorage.Save(db, music.Id, tags);
                });
                // 提交成功后发布事实到内存对象；失败曲目保持原值，用户可重试。
                if (edit.Album is { } album) music.Album = album;
                if (edit.Year is { } year) music.Year = year;
                music.MetadataRevision = committedRevision;
                committed?.Invoke(i, committedRevision);
                music.UpdateTime = updated;
                tags.ApplyTo(music);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                // 正在播放等共享冲突不算失败终点；计入失败列表，下一轮保存或退出屏障后重试。
                _logger.LogWarning("专辑标签写入被文件占用，保留待重试: {Path}", path);
                failed.Add(path);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "写入专辑标签失败: {Path}", path);
                failed.Add(path);
            }
            finally { _metadataGate.Release(); }
        }
        if (await ApplyAutomaticSongLinksAsync(tracks) > 0 && AppViewModel is not null)
            await AppViewModel.RefreshLibraryChangesAsync();
        return failed;
    }

    /// <summary>使用同一个独占句柄读取和重写文件标签。</summary>
    private static (AdditionalMusicMetadata Tags, DateTime Updated, long Length, long Ticks, long WrittenLength)
        WriteAlbumTagsCore(string path, AlbumTagEdit edit, CancellationToken token)
    {
        // 登记期间媒体扫描跳过该路径，避免与容器级标签重写的独占句柄互相竞争。
        using var gate = AudioFileWriteGate.BeginWrite(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 256 * 1024);
        token.ThrowIfCancellationRequested();
        long length = stream.Length;
        long ticks = File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks;
        Settings.FileBufferSize = 1024 * 256;
        Track track = new(stream, Path.GetExtension(path));
        if (edit.Album is { } album) track.Album = album;
        if (edit.Year is { } year) track.Year = year;
        // 从文件读取全量可选标签再覆写改动项；未加载可选项的曲目不会被空快照清掉作曲等信息。
        var tags = AudioMetadataTags.Read(track);
        if (edit.AlbumArtist is { } albumArtist) tags = tags with { AlbumArtist = albumArtist.Trim() };
        if (edit.Genre is { } genre) tags = tags with { Genre = genre.Trim() };
        AudioMetadataTags.Write(track, tags);
        if (edit.Cover is { } cover)
        {
            track.EmbeddedPictures.Clear();
            track.EmbeddedPictures.Add(PictureInfo.fromBinaryData(cover));
        }
        if (!track.Save()) throw new IOException("Metadata save failed: " + path);
        return (tags, DateTime.Now, length, ticks, stream.Length);
    }

    /// <summary>仅把变更字段写入数据库并同步内存对象；可选标签只更新已读取的曲目，未读旧条目保持懒读文件真相。</summary>
    public async Task SaveAlbumTagsAsync(IReadOnlyList<Music> tracks, AlbumTagEdit edit, CancellationToken token,
        Action<int, long>? committed = null)
    {
        var targets = AlbumTarget.Capture(tracks);
        await WhenInitialized.WaitAsync(token);
        using var lease = await LibraryOperationGate.EnterAsync(token, reportBusy: false);
        var revisions = new long[tracks.Count];
        var covers = new string?[tracks.Count];
        if (edit.Cover is { } bytes)
        {
            await _dbConnection.RunInTransactionAsync(db =>
            {
                foreach (var requested in targets) requested.Verify(db);
            });
            for (int i = 0; i < tracks.Count; i++)
                covers[i] = await SaveVersionCoverAsync(targets[i].Id, bytes, token);
        }
        await _dbConnection.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < tracks.Count; i++)
            {
                targets[i].Verify(db);
                var music = tracks[i];
                var before = music.IsCueTrack ? db.Get<Music>(music.Id) : null;
                bool hasAdditional = (edit.AlbumArtist != null || edit.Genre != null) &&
                    db.ExecuteScalar<int>("SELECT COALESCE(AdditionalMetadataRead,0) FROM Music WHERE Id=?", music.Id) != 0;
                ProtectAlbumEdit(db, music.Id, edit, hasAdditional);
                revisions[i] = MusicMetadataStorage.UpdateAlbumFields(db, music.Id, edit.Album, edit.Year, edit.AlbumArtist, edit.Genre);
                if (before is not null && revisions[i] != 0) CueMetadataOverrides.Capture(db, before, db.Get<Music>(music.Id));
                if (covers[i] is { } path)
                    revisions[i] = db.ExecuteScalar<long>("UPDATE Music SET CoverOverridePath=?,ImageHash=?,MetadataRevision=MetadataRevision+1 WHERE Id=? RETURNING MetadataRevision",
                        path, Path.GetFileNameWithoutExtension(path), music.Id);
            }
        });
        for (int i = 0; i < tracks.Count; i++)
        {
            if (revisions[i] == 0) continue;
            var music = tracks[i];
            music.MetadataRevision = revisions[i];
            committed?.Invoke(i, revisions[i]);
            if (covers[i] is { } path)
            {
                music.CoverOverridePath = path;
                music.ImageHash = Path.GetFileNameWithoutExtension(path);
            }
            if (edit.Album is { } album) music.Album = album;
            if (edit.Year is { } year) music.Year = year;
            if ((edit.AlbumArtist is not null || edit.Genre is not null) && music.AdditionalMetadataRead)
            {
                if (edit.AlbumArtist is { } albumArtist) music.AlbumArtist = albumArtist;
                if (edit.Genre is { } genre) music.Genre = genre;
            }
        }
        if (await ApplyAutomaticSongLinksAsync(tracks) > 0 && AppViewModel is not null)
            await AppViewModel.RefreshLibraryChangesAsync();
    }
}
