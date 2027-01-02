using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    public async Task<List<WebDavSource>> GetWebDavSourcesAsync()
    {
        await WhenInitialized;
        return await _dbConnection.QueryAsync<WebDavSource>("SELECT * FROM WebDavSource WHERE COALESCE(Kind,0)=0");
    }

    public async Task<List<WebDavSource>> GetRemoteSourcesAsync()
    {
        await WhenInitialized;
        return await _dbConnection.Table<WebDavSource>().ToListAsync();
    }

    public async Task<WebDavSource?> GetRemoteSourceAsync(int sourceId)
    {
        await WhenInitialized;
        return await _dbConnection.FindAsync<WebDavSource>(sourceId);
    }

    partial void RegisterRemoteSyncSource(SQLite.SQLiteConnection db, WebDavSource source);

    private const string HasOnlineItemsSql = """
        SELECT EXISTS(SELECT 1 FROM RemoteTrack WHERE SourceId=?)
            OR EXISTS(SELECT 1 FROM PinnedRadioStation WHERE SourceId=?)
        """;

    internal async Task<bool> HasOnlineItemsAsync(int sourceId)
    {
        await WhenInitialized.ConfigureAwait(false);
        return await _dbConnection.ExecuteScalarAsync<bool>(HasOnlineItemsSql, sourceId, sourceId).ConfigureAwait(false);
    }

    public Task SaveWebDavSourceAsync(WebDavSource source) => SaveWebDavSourceAsync(source, null);

    internal async Task SaveWebDavSourceAsync(WebDavSource source, string? linkedAccountError)
    {
        await WhenInitialized.ConfigureAwait(false);
        bool inserting = false;
        try
        {
            await _dbConnection.RunInTransactionAsync(db =>
            {
                if (string.IsNullOrWhiteSpace(source.ProviderId))
                    source.ProviderId = source.EffectiveProviderId;
                inserting = source.Id == 0;
                if (inserting)
                {
                    db.Insert(source);
                    RegisterRemoteSyncSource(db, source);
                }
                else
                {
                    // Recheck in the same transaction: a track can be saved while the dialog is open.
                    if (linkedAccountError is not null && db.ExecuteScalar<bool>(HasOnlineItemsSql, source.Id, source.Id))
                        throw new WebDavException(linkedAccountError);
                    if (source.Kind == RemoteSourceKind.Plugin && !string.IsNullOrWhiteSpace(source.Roots) &&
                        db.Find<WebDavSource>(source.Id) is { } previous &&
                        (previous.BaseUri != source.BaseUri || previous.ProviderConfigJson != source.ProviderConfigJson ||
                         previous.CredentialKey != source.CredentialKey || previous.EffectiveProviderId != source.EffectiveProviderId))
                    {
                        // 同一路径可能已指向另一个服务器或账号，不能按旧目录版本继续离线命中。
                        db.Execute("UPDATE RemoteTrack SET ETag='', MetadataState='Pending' WHERE SourceId=?", source.Id);
                    }
                    if (db.Update(source) != 1) throw new WebDavException("SourceUnavailable");
                }
                if (source.Kind == RemoteSourceKind.WebDav) ApplyWebDavScope(db, source);
                else if (source.Kind == RemoteSourceKind.Plugin && !string.IsNullOrWhiteSpace(source.Roots))
                    ApplyPluginTreeScope(db, source);
            }).ConfigureAwait(false);
        }
        catch
        {
            // SQLite can assign the ID before a later step in the transaction fails.
            if (inserting) source.Id = 0;
            throw;
        }
    }

    private static void MigrateWebDavScopes(SQLite.SQLiteConnection db)
    {
        foreach (var source in db.Table<WebDavSource>())
            if (source.Kind == RemoteSourceKind.WebDav) ApplyWebDavScope(db, source);
    }

    private static void ApplyWebDavScope(SQLite.SQLiteConnection db, WebDavSource source)
    {
        var connection = new WebDavConnection(WebDavTransport.NormalizeRoot(source.BaseUri), "", "");
        var roots = source.Roots.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (roots.Length == 0) roots = [connection.Root.AbsolutePath];
        var sql = new StringBuilder("SourceId = ? AND NOT (");
        var parameters = new List<object>(1 + roots.Length * 2) { source.Id };
        for (int i = 0; i < roots.Length; i++)
        {
            string root = WebDavTransport.Resolve(connection, roots[i]).AbsolutePath.TrimEnd('/') + "/";
            if (i != 0) sql.Append(" OR ");
            // 按完整目录前缀匹配，避免 music/ 匹配 music-old/ 或把 %、_ 当通配符。
            sql.Append("substr(Href, 1, ?) = ? COLLATE BINARY");
            parameters.Add(root.Length);
            parameters.Add(root);
        }
        sql.Append(')');
        var args = parameters.ToArray();
        db.Execute("UPDATE RemoteTrack SET Missing=1 WHERE Missing=0 AND " + sql, args);
        db.Execute("UPDATE Music SET IsDetached=1,IsMissing=1 WHERE IsDetached=0 AND Id IN (SELECT MusicId FROM RemoteTrack WHERE " + sql + ")", args);
    }

    private static void ApplyPluginTreeScope(SQLite.SQLiteConnection db, WebDavSource source)
    {
        var roots = source.Roots.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (roots.Length == 0) return;
        var normalized = new List<string>(roots.Length);
        foreach (string raw in roots)
        {
            string root = NormalizePluginTreeRoot(raw);
            if (root == "/") return;
            normalized.Add(root);
        }
        var sql = new StringBuilder("SourceId = ? AND NOT (");
        var parameters = new List<object>(1 + normalized.Count) { source.Id };
        for (int i = 0; i < normalized.Count; i++)
        {
            string root = normalized[i];
            if (i != 0) sql.Append(" OR ");
            // SQLite counts Unicode code points, while .NET string.Length counts UTF-16 units.
            sql.Append("instr(Href, ?) = 1");
            parameters.Add(root);
        }
        sql.Append(')');
        var args = parameters.ToArray();
        db.Execute("UPDATE RemoteTrack SET Missing=1 WHERE Missing=0 AND " + sql, args);
        db.Execute("UPDATE Music SET IsDetached=1,IsMissing=1 WHERE IsDetached=0 AND Id IN (SELECT MusicId FROM RemoteTrack WHERE " + sql + ")", args);
    }

    internal static string NormalizePluginTreeRoot(string raw)
    {
        string trimmed = raw.Trim().Replace('\\', '/');
        if (trimmed.Length == 0 || trimmed == "/") return "/";
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        return trimmed.TrimEnd('/') + "/";
    }
    /// <summary>保留缺失版本的资料和歌曲共享状态，显式解绑的墓碑不进入曲库。</summary>
    public Task<List<Music>> GetVisibleMusicAsync() => _dbConnection.QueryAsync<Music>(
        "SELECT Music.* FROM Music WHERE IsDetached=0 ORDER BY Title");
    public Task<RemoteTrack?> GetRemoteTrackAsync(int musicId) => _dbConnection.FindAsync<RemoteTrack>(musicId)!;
    internal Task<RemoteTrack?> GetRemoteCoverTrackAsync(int musicId, int sourceId, string path, string hash, string overridePath) =>
        _dbConnection.FindWithQueryAsync<RemoteTrack>("""
            SELECT r.* FROM RemoteTrack r JOIN Music m ON r.MusicId=m.Id
            WHERE m.Id=? AND m.SourceId=? AND r.SourceId=m.SourceId AND m.Path=? AND coalesce(m.CoverOverridePath,'')=?
              AND (coalesce(m.ImageHash,'')=? OR (?='' AND coalesce(r.CoverId,'')=''))
            """, musicId, sourceId, path, overridePath, hash, hash)!;
    public Task<List<RemoteTrack>> GetVisibleRemoteTracksAsync() => _dbConnection.QueryAsync<RemoteTrack>(
        "SELECT r.* FROM RemoteTrack r WHERE EXISTS(SELECT 1 FROM Music m WHERE m.Id=r.MusicId AND m.IsDetached=0)");
    public Task<Music?> GetRemoteMusicAsync(int sourceId, string href) =>
        _dbConnection.FindWithQueryAsync<Music>("SELECT Music.* FROM Music JOIN RemoteTrack ON Music.Id=RemoteTrack.MusicId WHERE RemoteTrack.SourceId=? AND Href=? COLLATE BINARY AND Missing=0", sourceId, href)!;
    public async Task<WebDavCacheSettings> GetWebDavCacheSettingsAsync()
    {
        await WhenInitialized;
        var rows = await _dbConnection.QueryAsync<WebDavCacheSettings>("SELECT * FROM WebDavCacheSettings WHERE Id IN (1,2)");
        var playback = rows.Find(static row => row.Id == 1) ?? new WebDavCacheSettings();
        // Until the first edit, both switches inherit the old playback preference.
        var disk = rows.Find(static row => row.Id == 2) ?? playback;
        playback.DiskLimitEnabled = disk.Enabled;
        playback.LimitGiB = Math.Clamp(disk.LimitGiB, 1, 1024);
        return playback;
    }
    // One atomic statement keeps both switches consistent and preserves the previous client's capacity field.
    public Task SaveWebDavCacheSettingsAsync(WebDavCacheSettings settings) => _dbConnection.ExecuteAsync(
        "INSERT OR REPLACE INTO WebDavCacheSettings (Id, Enabled, LimitGiB) VALUES (1, ?, ?), (2, ?, ?)",
        settings.Enabled, settings.LimitGiB, settings.DiskLimitEnabled, settings.LimitGiB);

    private sealed class SourceTrackCount
    {
        public int SourceId { get; set; }
        public int Count { get; set; }
    }

    /// <summary>各 WebDAV 来源的常驻曲目数；与可见曲库同口径，只统计 Missing = 0 的远程曲目。</summary>
    public async Task<Dictionary<int, int>> GetWebDavSourceTrackCountsAsync()
    {
        await WhenInitialized;
        var rows = await _dbConnection.QueryAsync<SourceTrackCount>(
            "SELECT SourceId, COUNT(*) AS Count FROM RemoteTrack WHERE Missing = 0 GROUP BY SourceId");
        var counts = new Dictionary<int, int>(rows.Count);
        foreach (var row in rows) counts[row.SourceId] = row.Count;
        return counts;
    }

    public async Task<int> GetWebDavSourceTrackCountAsync(int sourceId)
    {
        await WhenInitialized;
        return await _dbConnection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM RemoteTrack WHERE SourceId = ? AND Missing = 0", sourceId);
    }

    // 播放探测与来源编辑、重扫可以并行。只有仍在当前目录版本下的曲目才能接受探测结果。
    internal async Task<bool> TryBindPluginAudioVersionAsync(WebDavSource source, WebDavEntry entry,
        string version, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.Kind != RemoteSourceKind.Plugin || !entry.IsPluginFile || entry.Modified is null || entry.Length <= 0 ||
            !version.StartsWith(WebDavEntry.MediaVersionPrefix, StringComparison.Ordinal)) return false;
        int changed = await _dbConnection.ExecuteAsync("""
            UPDATE RemoteTrack SET ETag=?
            WHERE SourceId=? AND Href=? COLLATE BINARY AND Missing=0 AND Length=? AND Modified=? AND ETag=?
              AND EXISTS (SELECT 1 FROM WebDavSource WHERE Id=? AND Enabled=1 AND Kind=? AND ConfigurationRevision=?)
            """, version, source.Id, entry.Href, entry.Length, entry.Modified.Value.ToString("O"), entry.ETag,
            source.Id, (int)RemoteSourceKind.Plugin, source.ConfigurationRevision).ConfigureAwait(false);
        return changed == 1;
    }

    /// <summary>记录扫描状态，仅返回新增、复现或属性变化的曲目。</summary>
    public async Task<List<Music>> CommitRemoteEntriesAsync(WebDavSource source, string parent, string run,
        IReadOnlyList<WebDavEntry> entries, Action? onCommitted = null, CancellationToken token = default)
    {
        var changed = new List<Music>(entries.Count);
        await _dbConnection.RunInTransactionAsync(db =>
        {
            // 删除来源与迟到扫描提交通过数据库事务串行，迟到结果不能重建已移除来源。
            token.ThrowIfCancellationRequested();
            RequireCurrentCatalog(db, source);
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var remote = db.FindWithQuery<RemoteTrack>("SELECT * FROM RemoteTrack WHERE SourceId = ? AND Href = ? COLLATE BINARY", source.Id, entry.Href);
                var music = remote is null ? null : db.Find<Music>(remote.MusicId);
                bool inserted = music is null;
                if (music is null)
                {
                    bool plugin = source.Kind == RemoteSourceKind.Plugin;
                    string scheme = plugin ? "remote" : "webdav";
                    string displayParent = plugin ? parent : Uri.UnescapeDataString(parent);
                    string resourcePath = $"{scheme}://{source.Id}{entry.Href}";
                    music = new Music
                    {
                        SourceId = source.Id, Path = resourcePath,
                        TitleFromFileName = true, Title = Path.GetFileNameWithoutExtension(entry.Name), Extension = Path.GetExtension(entry.Name).TrimStart('.').ToLowerInvariant(),
                        FolderPath = $"{scheme}://{source.Id}{parent}", LastLevelFolderPath = source.Name + " / " + displayParent,
                        CreateTime = DateTime.Now, UpdateTime = DateTime.Now
                    };
                    db.Insert(music);
                    MusicMetadataStorage.AttachSong(db, music);
                    remote = new RemoteTrack
                    {
                        MusicId = music.Id, SourceId = source.Id, Href = entry.Href, ParentHref = parent,
                        ResourcePath = plugin ? resourcePath : "", Extension = music.Extension
                    };
                }
                string modified = entry.Modified?.ToString("O") ?? "";
                string version = entry.ETag;
                if (source.Kind == RemoteSourceKind.Plugin && version.Length == 0 && modified.Length != 0 &&
                    remote!.Length == entry.Length && remote.Modified == modified && !remote.Missing &&
                    remote.ETag.StartsWith(WebDavEntry.MediaVersionPrefix, StringComparison.Ordinal))
                    version = remote.ETag;
                bool versionChanged = remote!.Length != entry.Length || remote.ETag != version || remote.Modified != modified;
                bool normalizeExtension = music.Extension.StartsWith('.');
                bool restoreAvailability = music.IsMissing || music.IsDetached;
                bool updateCover = versionChanged || music.ImageHash.Length == 0;
                if (normalizeExtension) music.Extension = music.Extension.TrimStart('.');
                if (updateCover)
                {
                    remote.MetadataState = "Pending";
                    music.ImageHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{source.Id}\n{entry.Href}\n{entry.ETag}\n{modified}\n{entry.Length}")));
                }
                if (restoreAvailability)
                {
                    music.IsMissing = false;
                    music.IsDetached = false;
                }
                if (normalizeExtension || updateCover || restoreAvailability) db.Update(music);
                if (inserted || normalizeExtension || updateCover || restoreAvailability || remote.Missing) changed.Add(music);
                remote.Length = entry.Length;
                remote.ETag = version;
                remote.Modified = modified;
                remote.SeenRun = run;
                remote.Missing = false;
                db.InsertOrReplace(remote);
            }
        });
        if (changed.Count != 0)
        {
            onCommitted?.Invoke();
            await ApplyAutomaticSongLinksAsync(changed);
        }
        return changed;
    }

    internal async Task<int> CompleteCatalogSyncAsync(WebDavSource source, string run, CancellationToken token, Action? onCommitted = null)
    {
        int missing = 0;
        DateTime scanned = default;
        await _dbConnection.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            RequireCurrentCatalog(db, source);
            db.Execute("UPDATE Music SET IsMissing=1 WHERE Id IN (SELECT MusicId FROM RemoteTrack WHERE SourceId=? AND SeenRun<>? AND Missing=0)",
                source.Id, run);
            missing = db.Execute("UPDATE RemoteTrack SET Missing=1 WHERE SourceId=? AND SeenRun<>? AND Missing=0", source.Id, run);
            scanned = DateTime.UtcNow;
            db.Execute("UPDATE WebDavSource SET LastScanUtc=? WHERE Id=?", scanned, source.Id);
            if (source.Kind != RemoteSourceKind.WebDav && missing != 0) AdvanceRemoteSyncCatalogRevision(db);
            token.ThrowIfCancellationRequested();
        }).ConfigureAwait(false);
        source.LastScanUtc = scanned;
        if (missing != 0)
        {
            onCommitted?.Invoke();
            if (source.Kind != RemoteSourceKind.WebDav) NotifyRemoteSyncCatalogChanged();
        }
        return missing;
    }

    partial void AdvanceRemoteSyncCatalogRevision(SQLiteConnection db);
    partial void NotifyRemoteSyncCatalogChanged();

    private static void RequireCurrentCatalog(SQLiteConnection db, WebDavSource source)
    {
        var current = db.Find<WebDavSource>(source.Id);
        if (current is null || !current.Enabled || current.Kind != source.Kind || current.ConfigurationRevision != source.ConfigurationRevision ||
            !string.Equals(current.EffectiveProviderId, source.EffectiveProviderId, StringComparison.OrdinalIgnoreCase) ||
            (source.Kind == RemoteSourceKind.WebDav && (current.BaseUri != source.BaseUri || current.Roots != source.Roots)) ||
            (source.Kind == RemoteSourceKind.Plugin && (current.BaseUri != source.BaseUri || current.Roots != source.Roots ||
                current.ProviderConfigJson != source.ProviderConfigJson || current.ApprovedPermissionsHash != source.ApprovedPermissionsHash)))
            throw new WebDavException("SourceUnavailable");
    }

    public Task<List<RemoteTrack>> GetPendingRemoteMetadataAsync(int sourceId, string run, int afterId) =>
        // DSF/DFF entries written by older builds contain FFmpeg's DSD byte rate (1/8 rate).
        // Include those rows once more so an unchanged remote file is corrected after upgrade.
        _dbConnection.QueryAsync<RemoteTrack>(
            "SELECT RemoteTrack.* FROM RemoteTrack JOIN Music ON Music.Id = RemoteTrack.MusicId " +
            "WHERE RemoteTrack.SourceId = ? AND RemoteTrack.SeenRun = ? AND RemoteTrack.MusicId > ? AND RemoteTrack.Missing = 0 " +
            "AND (RemoteTrack.MetadataState IN ('Pending','Deferred') OR " +
            "(lower(Music.Extension) IN ('dsf', 'dff', '.dsf', '.dff') AND Music.SampleRate > 0 AND Music.SampleRate < 2822400 AND Music.SampleRate % 8 = 0)) " +
            "ORDER BY RemoteTrack.MusicId LIMIT 64", sourceId, run, afterId);

    public async Task<Music?> CommitRemoteMetadataAsync(RemoteTrack expected, RemoteMetadata? metadata, string status,
        Action? onCommitted = null, WebDavSource? source = null, CancellationToken token = default)
    {
        Music? result = null;
        await _dbConnection.RunInTransactionAsync(db =>
        {
            token.ThrowIfCancellationRequested();
            if (source is not null) RequireCurrentCatalog(db, source);
            var remote = db.Find<RemoteTrack>(expected.MusicId);
            if (remote is null || remote.SeenRun != expected.SeenRun || remote.ETag != expected.ETag || remote.Modified != expected.Modified || remote.Length != expected.Length) return;
            var music = db.Find<Music>(expected.MusicId);
            if (music is null) return;
            if (metadata is not null)
            {
                bool titleFromFileName = string.IsNullOrWhiteSpace(metadata.Title);
                string title = titleFromFileName
                    ? Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(remote.Href))
                    : metadata.Title;
                TimeSpan duration = TimeSpan.FromMilliseconds(metadata.DurationMs);
                if (music.TitleFromFileName != titleFromFileName || music.Title != title || music.Author != metadata.Artist ||
                    music.Album != metadata.Album || music.TrackNumber != metadata.Track || music.DiskNumber != metadata.Disc ||
                    music.Year != metadata.Year || music.SampleRate != metadata.SampleRate || music.Channel != metadata.Channels ||
                    music.BitDepth != metadata.BitDepth || music.BitRate != metadata.BitRate || music.Duration != duration ||
                    music.CodecId != metadata.CodecId || music.EncodingKind != metadata.EncodingKind ||
                    (metadata.AdditionalMetadata is { } tags && (!music.AdditionalMetadataRead || AdditionalMusicMetadata.From(music) != tags)))
                {
                    music.TitleFromFileName = titleFromFileName;
                    music.Title = title;
                    music.Author = metadata.Artist;
                    music.Album = metadata.Album;
                    music.TrackNumber = metadata.Track;
                    music.DiskNumber = metadata.Disc;
                    music.Year = metadata.Year;
                    music.SampleRate = metadata.SampleRate;
                    music.Channel = metadata.Channels;
                    music.BitDepth = metadata.BitDepth;
                    music.BitRate = metadata.BitRate;
                    music.Duration = duration;
                    music.CodecId = metadata.CodecId;
                    music.EncodingKind = metadata.EncodingKind;
                    music.UpdateTime = DateTime.Now;
                    // 仅更新元数据，不覆盖在 UI 上并发发生的收藏、统计和歌词偏移。
                    db.Execute("UPDATE Music SET Title=?,TitleFromFileName=?,Author=?,Album=?,TrackNumber=?,DiskNumber=?,Year=?,SampleRate=?,Channel=?,BitDepth=?,BitRate=?,Duration=?,UpdateTime=?,CodecId=?,EncodingKind=?,MetadataRevision=MetadataRevision+1 WHERE Id=?",
                        music.Title, music.TitleFromFileName, music.Author, music.Album, music.TrackNumber, music.DiskNumber, music.Year, music.SampleRate, music.Channel,
                        music.BitDepth, music.BitRate, music.Duration, music.UpdateTime, music.CodecId, music.EncodingKind, music.Id);
                    if (metadata.AdditionalMetadata is { } additional)
                    {
                        additional.ApplyTo(music);
                        MusicMetadataStorage.Save(db, music.Id, additional);
                    }
                    music.MetadataRevision++;
                    result = music;
                }
            }
            if (remote.MetadataState != status)
                db.Execute("UPDATE RemoteTrack SET MetadataState=? WHERE MusicId=?", status, remote.MusicId);
        });
        if (result is not null)
        {
            onCommitted?.Invoke();
            await ApplyAutomaticSongLinksAsync([result]);
        }
        return result;
    }

    partial void RemoveRemoteSyncSource(SQLite.SQLiteConnection db, int sourceId);
    partial void RemoveOnDemandSourceArtifacts(SQLite.SQLiteConnection db, int sourceId);

    public Task RemoveWebDavSourceAsync(int sourceId) => _dbConnection.RunInTransactionAsync(db =>
    {
        db.Execute("UPDATE Music SET IsDetached=1,IsMissing=1 WHERE SourceId=?", sourceId);
        db.Execute("DELETE FROM RemoteTrack WHERE SourceId = ?", sourceId);
        RemoveRemoteSyncSource(db, sourceId);
        RemoveOnDemandSourceArtifacts(db, sourceId);
        db.Delete<WebDavSource>(sourceId);
    });
}
