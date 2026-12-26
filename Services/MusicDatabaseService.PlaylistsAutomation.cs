using System;
using System.Collections.Generic;
using System.IO;
using WinUIMusicPlayer.Services.WebDav;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Utils;
using static WinUIMusicPlayer.Services.Automation.AutomationPlaylistEdits;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    // CanPublishState 在退出时单向关闭。发布返回后复核，避免将被跳过的 UI 回调确认为已应用。
    internal bool CanConfirmAutomationPublication => App.MainWindow != null && AppViewModel?.CanPublishState == true;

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

    // 共享事务只处理库中身份和关系。新文件扫描、CUE 解码和远端缓存验证先在宿主准备，
    // 提交时仅允许使用相同的版本、来源和本次事务连接。
    internal async Task PreparePlaylistImportAsync(CollectionOperation op, CancellationToken token)
    {
        var plan = (ImportPlan)op.State!;
        var batch = new M3u8ImportBatch();
        var remote = new Dictionary<int, PreparedPlaylistRemote>();
        var prepared = await PrepareM3u8TracksAsync(plan.Entries, batch, plan.Sheets, remote, token,
            IsSafeAutomationLocalPath).ConfigureAwait(false);
        Dictionary<(PlaylistTrackRequest Key, int? Requested), Match?> committed = [];
        Dictionary<int, bool> verified = [];
        plan.CanResolve = entry => PlaylistTrackRequest.From(entry) is { } key &&
            prepared.TryGetValue(key, out var item) && !item.IsUnavailable && (item.Cue == null || item.Cue.IsCurrent());
        plan.Cached = Cached;
        bool Cached(int id)
        {
            if (verified.TryGetValue(id, out bool exists)) return exists;
            if (!VerifyPreparedPlaylistRemote((SQLiteConnection)op.Connection!, id, batch, remote, verified)) return false;
            // 无窗口缓存实例收不到其他进程的淘汰事件。提交前复核当前完整文件和实际长度。
            var item = remote[id];
            var path = _playlistAudioCache.Policy is { } policy
                ? Path.Combine(WebDavCachePaths.Audio(policy.Root), RemoteAudioCache.GetKey(
                    RemoteTrackResource.Identity(item.Track), RemoteTrackResource.Entry(item.Track)) + ".audio")
                : null;
            try
            {
                if (path != null && LibraryLocation.IsLocalFile(path, AutomationIdentity.Local))
                {
                    using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    _ = AutomationIdentity.Key(file, path);
                    if (RandomAccess.GetLength(file) == item.Track.Length &&
                        ReadPlaylistCacheAvailability(item.Track) == item.Availability) return true;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
            batch.ProbedRemoteAvailability.Remove(id);
            verified[id] = false;
            return false;
        }
        plan.ResolveExternal = Resolve;
        plan.Publish = result =>
        {
            batch.PlaylistsChanged = result.Status is "imported" or "updated";
            if (result.Status == "imported") batch.NewPlaylists.Add(result.PlaylistId);
            return FinalizeM3u8BatchAsync(batch);
        };
        foreach (var item in prepared.Values)
        {
            if (item.Cue == null) continue;
            await _metadataGate.WaitAsync(token).ConfigureAwait(false);
            op.Release = () => _metadataGate.Release();
            break;
        }

        Match? Resolve(MusicPlaylistFile.Entry entry, int? requested)
        {
            if (PlaylistTrackRequest.From(entry) is not { } key || !prepared.TryGetValue(key, out var ready) ||
                ready.Parsed is not { } parsed || ready.IsUnavailable) return null;
            if (committed.TryGetValue((key, requested), out var previous)) return previous;
            if (ready.Cue is { } sheet && !sheet.IsCurrent()) return null;
            var db = (SQLiteConnection)op.Connection!;
            bool changed = false;
            var music = FindCurrentPlaylistTrack(db, entry, requested ?? ready.Hint?.Id, requested != null,
                ready.Cue == null ? null : parsed);
            if (music == null && ready.Cue is { } cue)
            {
                var whole = new PlaylistTrackRequest(new(key.Track.Path, 0, ""));
                if (prepared.ContainsKey(whole)) Resolve(new(entry.Path, null, null, null, null), null);
                music = CommitPlaylistCueTrack(db, cue, parsed, requested, out changed);
            }
            else if (music == null && (requested == null || db.Find<Music>(requested.Value) is { } prior &&
                MusicPlaylistFile.Matches(entry, prior, includeUnavailable: true)))
            {
                VerifyPreparedAudio(plan, entry.Path);
                parsed.Id = requested.GetValueOrDefault();
                var write = CommitScanMusic(db, parsed, ready.Lyrics);
                changed = write.Added != null || write.Updated > 0;
                music = FindCurrentPlaylistTrack(db, entry, requested ?? parsed.Id, requested != null);
            }
            if (changed && !batch.LibraryChanged)
            {
                EnsureExternalFolder(db);
                batch.LibraryChanged = true;
                batch.GroupingNeeded = true;
            }
            Match? match = music == null ? null : new(music.Id, music.SongId);
            committed.Add((key, requested), match);
            return match;
        }
    }
}
