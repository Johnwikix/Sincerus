using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using WinUIMusicPlayer.Services.Lyrics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Reader;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

public sealed record WebDavScanStatus(int SourceId, string Phase, int Found, int Tagged, string? Error = null);

/// <summary>来源同步与元数据的应用级所有者；页面离开后继续，应用退出时显式停止。</summary>
public sealed partial class WebDavLibraryService
{
    private readonly MusicDatabaseService database;
    private readonly WebDavTransport transport;
    private readonly RemoteAudioCache cache;
    private readonly ILogger<WebDavLibraryService> logger;
    private readonly MusicSourceProviderRegistry _registry;
    private long _pluginReloadVersion;
    internal Func<string?>? GetPreferredOnlineQuality { get; set; }

    public WebDavLibraryService(MusicDatabaseService database, WebDavTransport transport,
        RemoteAudioCache cache, ILogger<WebDavLibraryService> logger)
        : this(database, transport, cache, logger, MusicSourceProviderRegistry.Default)
    {
    }

    public WebDavLibraryService(MusicDatabaseService database, WebDavTransport transport,
        RemoteAudioCache cache, ILogger<WebDavLibraryService> logger, MusicSourceProviderRegistry registry)
    {
        this.database = database;
        this.transport = transport;
        this.cache = cache;
        this.logger = logger;
        _registry = registry ?? MusicSourceProviderRegistry.Default;
        _registry.PluginsReloaded += OnPluginsReloaded;
    }
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _metadataSlots = new(2, 2);
    private readonly SemaphoreSlim _coverSlot = new(1, 1);
    // Validated disk reads must still complete while a remote cover is waiting for its server.
    private readonly SemaphoreSlim _cachedOnlineCoverSlot = new(1, 1);
    // Older readers cached DSF as coverless. Recheck these misses once per bounded working set.
    // Access is serialized by _coverSlot; never retain artwork or Music instances here.
    private readonly HashSet<string> _checkedDsfCoverMisses = [];
    private readonly SemaphoreSlim _lyricsSlot = new(1, 1);
    private readonly Dictionary<int, WebDavScanStatus> _statuses = [];
    private readonly Dictionary<int, long> _publishedAt = [];
    private readonly object _gate = new();
    private Task? _availabilityLoop;
    private Task _cacheStatusRefresh = Task.CompletedTask;
    private bool _cacheStatusDirty;
    private AppViewModel? _library;
    private WebDavCacheSettings _cacheSettings = new();
    public CancellationToken StoppingToken => _stop.Token;
    public event Action<WebDavScanStatus>? StatusChanged;
    public event Action<int, bool>? SourceAvailabilityChanged;
    internal event Action<int, bool>? PlaybackSourceChanged;
    internal event Action? OnlineCoversInvalidated;
    public event Action? SourcesChanged;
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".flac", ".m4a", ".aac", ".wav", ".aiff", ".aif", ".ogg", ".oga", ".opus", ".ape", ".wv", ".dsf", ".dff", ".wma" };

    public async Task StartAsync(AppViewModel library)
    {
        _library = library;
        cache.ContentsChanged += OnCacheContentsChanged;
        library.SongsSourceChanged += OnCacheContentsChanged;
        library.PropertyChanged += OnLibraryPropertyChanged;
        await ApplyCacheSettingsAsync(await database.GetWebDavCacheSettingsAsync(), false);
        if (!_stop.IsCancellationRequested) library.State.Preferences.PropertyChanged += OnPreferencesChanged;
    }

    private void OnPreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_stop.IsCancellationRequested && e.PropertyName == nameof(AppSettings.MusicCoverCache)) ConfigureCache();
    }

    private void ConfigureCache() => cache.Configure(_cacheSettings.Enabled, AppSettings.MusicCoverCache,
        _cacheSettings.DiskLimitEnabled ? _cacheSettings.LimitGiB * 1024L * 1024 * 1024 : null);

    private void OnLibraryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppViewModel.CurrentPlayingMusic) or nameof(AppViewModel.CurrentPlayingList))
            OnCacheContentsChanged();
    }

    private void OnCacheContentsChanged()
    {
        App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
        {
            if (_stop.IsCancellationRequested) return;
            _cacheStatusDirty = true;
            if (_cacheStatusRefresh.IsCompleted) _cacheStatusRefresh = RefreshCacheStatusAsync();
        });
    }

    private async Task RefreshCacheStatusAsync()
    {
        await Task.Yield(); // 先登记任务，再合并启动加载、队列恢复和缓存事件。
        while (_cacheStatusDirty && !_stop.IsCancellationRequested)
        {
            _cacheStatusDirty = false;
            try
            {
                var complete = await Task.Run(cache.GetCompleteFiles);
                var cachedIds = new HashSet<int>();
                if (complete.Count != 0)
                {
                    var tracks = await database.GetVisibleRemoteTracksAsync();
                    await Task.Run(() =>
                    {
                        foreach (var track in tracks)
                        {
                            _stop.Token.ThrowIfCancellationRequested();
                            string key = RemoteAudioCache.GetKey(GetResourceIdentity(track), ToEntry(track));
                            if (track.Length > 0 && complete.TryGetValue(key, out long length) && length == track.Length)
                                cachedIds.Add(track.MusicId);
                        }
                    });
                }
                if (_stop.IsCancellationRequested) return;
                if (_cacheStatusDirty || _library is null) continue;
                // 所有绑定对象都在 UI 线程发布，队列可包含不同于曲库的 Music 实例。
                bool playlistAvailabilityChanged = false;
                foreach (var music in _library.SongsSource) playlistAvailabilityChanged |= RefreshRuntimeAvailability(music, cachedIds);
                foreach (var music in _library.CurrentPlayingList) RefreshRuntimeAvailability(music, cachedIds);
                if (_library.CurrentPlayingMusic is { } current) RefreshRuntimeAvailability(current, cachedIds);
                if (playlistAvailabilityChanged)
                {
                    _library.NotifyVersionAvailabilityChanged();
                    _library.RefreshPlayListSummaries();
                    await _library.RefreshPlayListSongMapping();
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "刷新 WebDAV 音频缓存状态失败"); }
        }
    }
    private bool RefreshRuntimeAvailability(Music music, HashSet<int> cachedIds)
    {
        bool cached = music.IsRemote && cachedIds.Contains(music.Id);
        bool wasPlayable = music.IsPlayable;
        music.IsRemoteCached = cached;
        if (music.IsRemote) UpdateSourceState(music);
        return wasPlayable != music.IsPlayable;
    }
    public async Task StartConfiguredScansAsync()
    {
        var sources = await database.GetRemoteSourcesAsync();
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || !_configuredScans.IsCompleted) return;
            _availabilityLoop ??= Task.Run(() => MonitorAvailabilityAsync(_stop.Token));
            // Sources can enumerate in parallel while the final library projection is published once.
            var scans = new List<Task<ScheduledScan>>();
            foreach (var source in sources)
                if (source.Enabled && source.ScanOnStartup) scans.Add(ScanAsync(source, refreshScope: false, deferRefresh: true));
            if (scans.Count != 0) _configuredScans = FinishConfiguredScansAsync(scans);
        }
    }
    public WebDavScanStatus? GetStatus(int sourceId) { lock (_gate) return _statuses.GetValueOrDefault(sourceId); }
    private void Publish(WebDavScanStatus status)
    {
        lock (_gate)
        {
            var previous = _statuses.GetValueOrDefault(status.SourceId);
            _statuses[status.SourceId] = status;
            long now = Environment.TickCount64;
            if (previous?.Phase == status.Phase && now - _publishedAt.GetValueOrDefault(status.SourceId) < 250) return;
            _publishedAt[status.SourceId] = now;
        }
        App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
        {
            if (_stop.IsCancellationRequested) return;
            StatusChanged?.Invoke(status);
        });
    }

    public WebDavConnection Connect(WebDavSource source)
    {
        string password = ReadSourceSecret(source);
        var trust = string.IsNullOrEmpty(source.TrustedCertificateSha256) ? null
            : new WebDavCertificateTrust(source.TrustedCertificateOrigin, source.TrustedCertificateSha256);
        return new(WebDavTransport.NormalizeRoot(source.BaseUri), source.UserName, password, trust);
    }
    public Task RemoveSourceAsync(WebDavSource source) => RunSourceOperationAsync(() => RemoveSourceCoreAsync(source));

    private async Task RemoveSourceCoreAsync(WebDavSource source)
    {
        await _sourceWrites.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            lock (_gate) _changingSources.Add(source.Id);
            CancelSyncOperations(source.Id);
            var current = await database.GetRemoteSourceAsync(source.Id).ConfigureAwait(false);
            if (current is null) return;
            await CancelScanAsync(source.Id).ConfigureAwait(false);
            await database.RemoveWebDavSourceAsync(source.Id).ConfigureAwait(false);
            RemoveSourceSecret(current);
            OnSourceConfigurationChanged(current, false);
            lock (_gate)
            {
                _statuses.Remove(source.Id);
                _publishedAt.Remove(source.Id);
            }
        }
        finally
        {
            lock (_gate) _changingSources.Remove(source.Id);
            _sourceWrites.Release();
        }
        if (_library is not null && !_stop.IsCancellationRequested) await _library.RefreshLibraryChangesAsync().ConfigureAwait(false);
        if (!_stop.IsCancellationRequested)
            await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                if (!_stop.IsCancellationRequested) SourcesChanged?.Invoke();
            }).ConfigureAwait(false);
    }
    private async Task<ScanResult?> ScanCoreAsync(WebDavSource source, CancellationToken token)
    {
        int found = 0, tagged = 0;
        bool changed = false;
        Action onCommitted = () => changed = true;
        string phase = "Completed";
        string? error = null;
        try
        {
            if (!await IsCurrentSourceAsync(source).ConfigureAwait(false)) return null;
            var connection = Connect(source);
            string run = Guid.NewGuid().ToString("N");
            if (WebDavSource.GetDavCatalogNamespace(source.BaseUri, source.UserName) is { } catalogNamespace)
                run += "/" + catalogNamespace;
            var directories = new Queue<string>();
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (string root in source.Roots.Split('\n', StringSplitOptions.RemoveEmptyEntries)) directories.Enqueue(WebDavTransport.Resolve(connection, root).AbsolutePath);
            if (directories.Count == 0) directories.Enqueue(connection.Root.AbsolutePath);
            Publish(new(source.Id, "Scanning", found, tagged));
            while (directories.TryDequeue(out string? directory))
            {
                token.ThrowIfCancellationRequested();
                if (!visited.Add(directory)) continue;
                var batch = new List<WebDavEntry>(64);
                await foreach (var entry in transport.ListAsync(connection, directory, token).ConfigureAwait(false))
                {
                    if (entry.IsDirectory) { directories.Enqueue(entry.Href); continue; }
                    if (!AudioExtensions.Contains(Path.GetExtension(entry.Name))) continue;
                    batch.Add(entry);
                    found++;
                    if (batch.Count < 64) continue;
                    await FlushAsync(directory, batch).ConfigureAwait(false);
                }
                if (batch.Count != 0) await FlushAsync(directory, batch).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                Publish(new(source.Id, "Scanning", found, tagged));
            }
            if (source.ReadMetadata)
            {
                int after = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var pending = await database.GetPendingRemoteMetadataAsync(source.Id, run, after).ConfigureAwait(false);
                    if (pending.Count == 0) break;
                    var updated = new List<Music>(pending.Count);
                    foreach (var remote in pending)
                    {
                        token.ThrowIfCancellationRequested();
                        after = remote.MusicId;
                        RemoteMetadata? metadata = null;
                        string status = "Complete";
                        await _metadataSlots.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            using var input = new HttpRangeReadStream(transport, connection, ToEntry(remote), token);
                            metadata = RemoteMetadataProbe.ReadMetadata(input, Path.GetExtension(remote.Href), token);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (WebDavException ex) when (ex.Status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) { throw; }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or ArgumentException)
                        { status = "Deferred"; }
                        finally { _metadataSlots.Release(); }
                        var music = await database.CommitRemoteMetadataAsync(remote, metadata, status, onCommitted, source, token).ConfigureAwait(false);
                        if (music is not null) updated.Add(music);
                        tagged++;
                        if (updated.Count >= 16)
                        {
                            await PublishBatchAsync(updated).ConfigureAwait(false);
                            updated.Clear();
                        }
                        Publish(new(source.Id, "Metadata", found, tagged));
                    }
                    if (updated.Count != 0) await PublishBatchAsync(updated).ConfigureAwait(false);
                }
            }

            // An empty directory is evidence of absence only after the entire source succeeds.
            await database.CompleteCatalogSyncAsync(source, run, token, onCommitted).ConfigureAwait(false);

            async Task FlushAsync(string directory, List<WebDavEntry> batch)
            {
                var committed = await database.CommitRemoteEntriesAsync(source, directory, run, batch, onCommitted, token).ConfigureAwait(false);
                if (committed.Count != 0) await PublishBatchAsync(committed).ConfigureAwait(false);
                batch.Clear();
                Publish(new(source.Id, "Scanning", found, tagged));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { phase = "Cancelled"; }
        catch (Exception ex)
        {
            // HTTP 异常可能携带供应商签名 URL，只记录固定错误类型。
            error = ex is WebDavException dav ? dav.Code : token.IsCancellationRequested ? "Cancelled" : "ConnectionFailed";
            phase = "Failed";
            logger.LogWarning("WebDAV source {SourceId}: {Error}", source.Id, error);
        }
        return new(new(source.Id, phase, found, tagged, error), changed);
    }
    public static WebDavEntry ToEntry(RemoteTrack track) => RemoteTrackResource.Entry(track);

    private Task PublishBatchAsync(IReadOnlyList<Music> batch) => database.PublishRemoteScanBatchAsync(() =>
    {
        if (_stop.IsCancellationRequested || _library is null || !_library.CanPublishState) return;
        List<Music> added = [];
        foreach (var item in batch)
        {
            UpdateSourceState(item);
            var current = _library.FindById(item.Id);
            if (current is null) { added.Add(item); continue; }
            current.IsRemoteOffline = item.IsRemoteOffline;
            current.IsSourceDisabled = item.IsSourceDisabled;
            // Grouping is reconciled from the committed changes at scan completion.
            if (current.MetadataRevision >= item.MetadataRevision) continue;
            current.Title = item.Title; current.Author = item.Author; current.Album = item.Album;
            current.TrackNumber = item.TrackNumber; current.DiskNumber = item.DiskNumber; current.Year = item.Year;
            current.BitDepth = item.BitDepth; current.BitRate = item.BitRate; current.SampleRate = item.SampleRate;
            current.Channel = item.Channel; current.Duration = item.Duration;
            // Cover behaviors load when the bound Music changes. Let the snapshot replace a row with a new cover key.
            current.Extension = item.Extension;
            current.FolderPath = item.FolderPath;
            current.LastLevelFolderPath = item.LastLevelFolderPath;
            current.EncodingKind = item.EncodingKind;
            current.CodecId = item.CodecId;
            current.MetadataRevision = item.MetadataRevision;
            current.UpdateTime = item.UpdateTime;
            current.TitleFromFileName = item.TitleFromFileName;
            current.IsMissing = item.IsMissing;
            current.IsDetached = item.IsDetached;
            if (item.AdditionalMetadataRead) AdditionalMusicMetadata.From(item).ApplyTo(current);
        }
        // 与本地扫描批次同口径：新增增量进当前列表，就地更新元数据即可；
        // 逐批 NotifySongsSourceChanged 会让曲目列表整表 Reset（扫描期间持续闪烁），
        // 排序与各页投影由扫描结束时的统一刷新收敛。
        if (added.Count != 0) _library.AppendSongsBatch(added);
    }, _stop.Token);

    public async Task<(WebDavSource Source, RemoteTrack Track)> ResolveAsync(Music music)
    {
        var track = await database.GetRemoteTrackAsync(music.Id) ?? throw new WebDavException("ResourceMissing");
        var source = await database.GetRemoteSourceAsync(track.SourceId).ConfigureAwait(false);
        if (source is { Enabled: true } && source.Id == music.SourceId) return (source, track);
        throw new WebDavException("SourceUnavailable");
    }

    private async Task<byte[]> ReadDavCoverAsync(WebDavSource source, RemoteTrack track, string extension, CancellationTokenSource deadline)
    {
        var connection = Connect(source);
        byte[] bytes = await Task.Run(() =>
        {
            using var input = new HttpRangeReadStream(transport, connection, ToEntry(track), deadline.Token, 8 * 1024 * 1024, 64, 20);
            return AudioCoverReader.ReadCover(input, extension);
        }, deadline.Token).ConfigureAwait(false);
        if (await CoverEncodedData.IsDecodableAsync(bytes, deadline.Token).ConfigureAwait(false)) return bytes;
        await foreach (var entry in transport.ListAsync(connection, track.ParentHref, deadline.Token).ConfigureAwait(false))
        {
            if (!entry.Name.Equals("cover.jpg", StringComparison.OrdinalIgnoreCase) && !entry.Name.Equals("folder.jpg", StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.Length <= 0 || entry.Length > 8 * 1024 * 1024) continue;
            await using var response = await transport.OpenAsync(connection, entry.Href, null, null, false, deadline.Token).ConfigureAwait(false);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            bytes = await CoverEncodedData.ReadStreamAsync(response.Stream, response.Message.Content.Headers.ContentLength,
                CatalogCoverLimit, deadline.Token).ConfigureAwait(false);
            if (await CoverEncodedData.IsDecodableAsync(bytes, deadline.Token).ConfigureAwait(false)) return bytes;
        }
        return [];
    }

    public async Task<byte[]> ReadCoverAsync(Music music, CancellationToken token = default) =>
        (await ReadCoverResultAsync(music, token).ConfigureAwait(false)).Bytes;

    /// <summary>CanMatch only permits online matching for a Jellyfin item with a confirmed cover miss.</summary>
    public Task<(byte[] Bytes, bool CanMatch)> ReadCoverResultAsync(Music music, CancellationToken token = default) =>
        ReadCoverResultAsync(CoverRequest.Capture(music), token);

    private async Task<(WebDavSource? Source, RemoteTrack? Track)> ResolveCoverAsync(CoverRequest request)
    {
        var track = await database.GetRemoteCoverTrackAsync(request.Id, request.SourceId, request.Path,
            request.ImageHash, request.CoverOverridePath).ConfigureAwait(false);
        if (track is null) return default;
        var source = await database.GetRemoteSourceAsync(track.SourceId).ConfigureAwait(false);
        return source is { Enabled: true } ? (source, track) : default;
    }

    internal Task<(byte[] Bytes, bool CanMatch)> ReadCoverResultAsync(CoverRequest request, CancellationToken token) =>
        ReadCoverCoreAsync(request, token, cachedOnlineOnly: false);

    internal async Task<byte[]> ReadCachedOnlineCoverAsync(CoverRequest request, CancellationToken token) =>
        (await ReadCoverCoreAsync(request, token, cachedOnlineOnly: true).ConfigureAwait(false)).Bytes;

    // Returns the authorized canonical online cover key, "" when an online track is unauthorized/disabled,
    // or null when the request does not belong to an ephemeral online track.
    internal async Task<string?> ValidateOnlineCoverKeyAsync(CoverRequest request, CancellationToken token)
    {
        if (request.Id > 0 || request.Music.OnlineTrack is not { } onlineTrack) return null;
        if (!request.IsCurrent() || onlineTrack.SourceId <= 0 || onlineTrack.SourceId != request.SourceId ||
            string.IsNullOrWhiteSpace(onlineTrack.CoverId) || string.IsNullOrWhiteSpace(request.ImageHash))
            return "";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        try
        {
            var onlineSource = await database.GetRemoteSourceAsync(onlineTrack.SourceId).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            if (onlineSource is not { Enabled: true } ||
                !onlineTrack.ProviderId.Equals(onlineSource.EffectiveProviderId, StringComparison.OrdinalIgnoreCase))
                return "";
            var descriptor = GetProviderDescriptor(onlineSource);
            string key = OnlineCoverIdentity.Capture(onlineSource, descriptor, onlineTrack.CoverId);
            if (descriptor?.Capabilities.Covers != true || !OnlineCoverIdentity.Matches(request.ImageHash, key) ||
                !OnlineTrackAuthorization.Matches(request.Music, onlineSource, descriptor))
                return "";
            return request.IsCurrent() ? key : "";
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return "";
        }
    }

    internal async Task<CoverData?> ReadOnlineCoverForQueueAsync(CoverRequest request, int decodeSize,
        string cacheRoot, long cacheRevision, CancellationToken token)
    {
        int generation = PlaybackCoverCache.Generation;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        await _coverSlot.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (!request.IsCurrent()) return null;
            if (request.Id > 0 || request.Music.OnlineTrack is not { } onlineTrack)
            {
                var fallback = await ReadCoverCoreAfterLockAsync(request, linked, cachedOnlineOnly: false, generation).ConfigureAwait(false);
                return request.IsCurrent() ? new CoverData(fallback.Bytes, request) : null;
            }
            return await ReadOnlineCoverCoreAsync(request, onlineTrack, decodeSize, cachedOnlineOnly: false,
                cacheRoot, cacheRevision, generation, linked).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested && !token.IsCancellationRequested)
        { return request.IsCurrent() ? new CoverData([], request) : null; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        { return request.IsCurrent() ? new CoverData([], request) : null; }
        finally { _coverSlot.Release(); }
    }

    private async Task<CoverData?> ReadOnlineCoverCoreAsync(CoverRequest request, OnlineTrackPayload onlineTrack,
        int decodeSize, bool cachedOnlineOnly, string cacheRoot, long cacheRevision, int generation, CancellationTokenSource linked)
    {
        if (onlineTrack.SourceId <= 0 || onlineTrack.SourceId != request.SourceId ||
            string.IsNullOrWhiteSpace(onlineTrack.CoverId) || string.IsNullOrWhiteSpace(request.ImageHash))
            return request.IsCurrent() ? new CoverData([], request) : null;

        var onlineSource = await database.GetRemoteSourceAsync(onlineTrack.SourceId).ConfigureAwait(false);
        linked.Token.ThrowIfCancellationRequested();
        if (onlineSource is not { Enabled: true } ||
            !onlineTrack.ProviderId.Equals(onlineSource.EffectiveProviderId, StringComparison.OrdinalIgnoreCase))
            return request.IsCurrent() ? new CoverData([], request) : null;
        var descriptor = GetProviderDescriptor(onlineSource);
        string key = OnlineCoverIdentity.Capture(onlineSource, descriptor, onlineTrack.CoverId);
        if (descriptor?.Capabilities.Covers != true || !OnlineCoverIdentity.Matches(request.ImageHash, key) ||
            !OnlineTrackAuthorization.Matches(request.Music, onlineSource, descriptor))
            return request.IsCurrent() ? new CoverData([], request) : null;

        string onlineFile = WebDavCachePaths.Cover(cacheRoot, key);
        bool IsCacheLocationCurrent() =>
            cacheRevision == AppSettings.CacheRevision &&
            string.Equals(cacheRoot, AppSettings.MusicCoverCache, StringComparison.OrdinalIgnoreCase);

        if (onlineFile.Length > 0 && IsCacheLocationCurrent() && WebDavCachePaths.IsOwnedCacheFile(cacheRoot, onlineFile))
        {
            var existingInfo = new FileInfo(onlineFile);
            long existingLength = existingInfo.Length;
            DateTime existingWrite = existingInfo.LastWriteTimeUtc;
            var cachedOnline = await CoverEncodedData.ReadFileAsync(onlineFile, linked.Token, maxBytes: CatalogCoverLimit)
                .ConfigureAwait(false);
            if (cachedOnline is { Length: > 0 })
            {
                if (decodeSize > 0)
                {
                    var decodedCached = await CoverEncodedData.DecodeAsync(cachedOnline, decodeSize, linked.Token).ConfigureAwait(false);
                    if (decodedCached is not null)
                    {
                        return await StillCurrentAsync().ConfigureAwait(false)
                            ? new CoverData(cachedOnline, request) { DecodedPixels = decodedCached, OnlineCoverKey = key }
                            : request.IsCurrent() ? new CoverData([], request) : null;
                    }
                }
                else if (await CoverEncodedData.IsDecodableAsync(cachedOnline, linked.Token).ConfigureAwait(false))
                {
                    return await StillCurrentAsync().ConfigureAwait(false)
                        ? new CoverData(cachedOnline, request) { OnlineCoverKey = key }
                        : request.IsCurrent() ? new CoverData([], request) : null;
                }

                // A corrupt cached original must not permanently block recovery from a healthy provider.
                if (!cachedOnlineOnly && IsCacheLocationCurrent() && WebDavCachePaths.IsOwnedCacheFile(cacheRoot, onlineFile))
                {
                    PlaybackCoverCache.TryEvict(existingInfo, existingLength, existingWrite, generation,
                        () => IsCacheLocationCurrent() && WebDavCachePaths.IsOwnedCacheFile(cacheRoot, onlineFile));
                }
            }
        }
        if (cachedOnlineOnly || IsSourceOffline(onlineSource.Id))
            return request.IsCurrent() ? new CoverData([], request) : null;

        var (onlineBytes, decoded) = await ReadOnDemandCoverAsync(onlineSource, onlineTrack.CoverId,
            onlineTrack.ExternalId, decodeSize, linked.Token).ConfigureAwait(false);
        if (onlineBytes.Length == 0 || !await StillCurrentAsync().ConfigureAwait(false))
            return request.IsCurrent() ? new CoverData([], request) : null;
        if (onlineFile.Length != 0 && IsCacheLocationCurrent() && WebDavCachePaths.CanWriteCacheFile(cacheRoot, onlineFile))
        {
            try
            {
                await PlaybackCoverCache.StoreAsync(onlineFile, onlineBytes, linked.Token, generation,
                    canPublish: () => IsCacheLocationCurrent() && WebDavCachePaths.CanWriteCacheFile(cacheRoot, onlineFile))
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { logger.LogWarning(ex, "写入在线封面缓存失败"); }
        }
        return await StillCurrentAsync().ConfigureAwait(false)
            ? new CoverData(onlineBytes, request) { DecodedPixels = decoded, OnlineCoverKey = key }
            : request.IsCurrent() ? new CoverData([], request) : null;

        async Task<bool> StillCurrentAsync()
        {
            var current = await database.GetRemoteSourceAsync(onlineSource.Id).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            return current is { Enabled: true } && request.IsCurrent() &&
                SamePluginAccount(onlineSource, current) && ReferenceEquals(descriptor, GetProviderDescriptor(current));
        }
    }

    private async Task<(byte[] Bytes, bool CanMatch)> ReadCoverCoreAsync(CoverRequest request, CancellationToken token,
        bool cachedOnlineOnly)
    {
        int generation = PlaybackCoverCache.Generation;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        var slot = cachedOnlineOnly ? _cachedOnlineCoverSlot : _coverSlot;
        await slot.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            return await ReadCoverCoreAfterLockAsync(request, linked, cachedOnlineOnly, generation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested && !token.IsCancellationRequested)
        { return ([], false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) { return ([], false); }
        finally { slot.Release(); }
    }

    private async Task<(byte[] Bytes, bool CanMatch)> ReadCoverCoreAfterLockAsync(CoverRequest request,
        CancellationTokenSource linked, bool cachedOnlineOnly, int generation)
    {
        if (!request.IsCurrent()) return ([], false);
        if (request.Id <= 0 && request.Music.OnlineTrack is { } onlineTrack)
        {
            long cacheRevision = AppSettings.CacheRevision;
            string onlineCacheRoot = AppSettings.MusicCoverCache;
            var onlineResult = await ReadOnlineCoverCoreAsync(request, onlineTrack, decodeSize: 0, cachedOnlineOnly,
                onlineCacheRoot, cacheRevision, generation, linked).ConfigureAwait(false);
            return (onlineResult?.Bytes ?? [], false);
        }
        if (cachedOnlineOnly) return ([], false);
        var (source, track) = await ResolveCoverAsync(request).ConfigureAwait(false);
        if (source is null || track is null) return ([], false);
        var pluginDescriptor = source.Kind == RemoteSourceKind.Plugin ? GetProviderDescriptor(source) : null;
        if (source.Kind == RemoteSourceKind.Jellyfin || pluginDescriptor?.Capabilities.CoverFallbackToOnlineMatch == true)
            return await ReadJellyfinCoverAsync(request, source, track, linked.Token, generation).ConfigureAwait(false);
        bool isPluginTree = source.Kind == RemoteSourceKind.Plugin && pluginDescriptor?.CatalogMode == SourceCatalogMode.Tree;
        bool dav = source.Kind == RemoteSourceKind.WebDav;
        bool treeMode = dav || isPluginTree;
        if (!treeMode && string.IsNullOrEmpty(track.CoverId)) return ([], false);
        long revision = AppSettings.CacheRevision;
        string cacheRoot = AppSettings.MusicCoverCache;
        string file = WebDavCachePaths.Cover(cacheRoot, request.ImageHash);
        bool dsf = treeMode && request.Extension.TrimStart('.').Equals("dsf", StringComparison.OrdinalIgnoreCase);
        byte[]? cached = WebDavCachePaths.IsOwnedCacheFile(cacheRoot, file)
            ? await CoverEncodedData.ReadFileAsync(file, linked.Token, allowEmpty: true, maxBytes: CatalogCoverLimit).ConfigureAwait(false)
            : null;
        if (cached is not null &&
            (cached.Length > 0 || !dsf || _checkedDsfCoverMisses.Contains(request.ImageHash)))
            return (cached, false);
        if (track.Missing || IsSourceOffline(source.Id)) return ([], false);
        if (source.Kind == RemoteSourceKind.Plugin && GetSourceHealth(source) != SourcePluginHealthState.Ready)
            return ([], false);
        byte[] bytes = dav
            ? await ReadDavCoverAsync(source, track, request.Extension, linked).ConfigureAwait(false)
            : isPluginTree
                ? await ReadPluginTreeCoverAsync(source, track, request.Extension, linked).ConfigureAwait(false)
                : (await ReadCatalogCoverAsync(source, track, linked.Token).ConfigureAwait(false)).Bytes;
        if (!request.IsCurrent()) return ([], false);
        if (file.Length != 0 && revision == AppSettings.CacheRevision &&
            string.Equals(cacheRoot, AppSettings.MusicCoverCache, StringComparison.OrdinalIgnoreCase) &&
            WebDavCachePaths.CanWriteCacheFile(cacheRoot, file))
        {
            try
            {
                await PlaybackCoverCache.StoreAsync(file, bytes, linked.Token, generation,
                    canPublish: () => revision == AppSettings.CacheRevision &&
                        string.Equals(cacheRoot, AppSettings.MusicCoverCache, StringComparison.OrdinalIgnoreCase) &&
                        WebDavCachePaths.CanWriteCacheFile(cacheRoot, file)).ConfigureAwait(false);
                if (dsf && bytes.Length == 0 && generation == PlaybackCoverCache.Generation)
                {
                    if (_checkedDsfCoverMisses.Count >= 256) _checkedDsfCoverMisses.Clear();
                    _checkedDsfCoverMisses.Add(request.ImageHash);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { logger.LogWarning(ex, "写入 WebDAV 封面缓存失败"); }
        }
        return (bytes, false);
    }

    private static bool IsOwnedCoverDirectory(DirectoryInfo folder) =>
        folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) == 0 &&
        folder.Parent is { } parent && (parent.Attributes & FileAttributes.ReparsePoint) == 0;

    private static bool IsDisplayCoverCacheFile(string path) =>
        PlaybackCoverImage.GetDisplayCacheSuffix(path) is { } suffix &&
        WebDavCachePaths.IsCoverKey(path[..^suffix.Length]);

    private static bool IsCoverCacheFile(string path) =>
        IsDisplayCoverCacheFile(path) || path.EndsWith("_raw.bin", StringComparison.OrdinalIgnoreCase) &&
        WebDavCachePaths.IsCoverKey(path[..^"_raw.bin".Length]);

    private static bool IsOnlineThumbnailCacheFile(string name) =>
        WebDavCachePaths.TryParseOnlineThumbnailFileName(name, out _);

    /// <summary>与原图读写互斥，只清封面，不影响音频租约。</summary>
    public async Task ClearCoverCacheAsync(string cacheRoot)
    {
        await _coverSlot.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            _checkedDsfCoverMisses.Clear();
            if (string.IsNullOrWhiteSpace(cacheRoot)) return;
            await Task.Run(() =>
            {
                string folder = WebDavCachePaths.Covers(cacheRoot);
                if (IsOwnedCoverDirectory(new DirectoryInfo(folder)))
                {
                    foreach (string file in Directory.EnumerateFiles(folder))
                    {
                        if (!IsCoverCacheFile(Path.GetFileName(file))) continue;
                        _stop.Token.ThrowIfCancellationRequested();
                        try { File.Delete(file); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { logger.LogWarning(ex, "清理 WebDAV 封面缓存失败"); }
                    }
                }
                string onlineThumbnails = WebDavCachePaths.OnlineThumbnails(cacheRoot);
                if (IsOwnedCoverDirectory(new DirectoryInfo(onlineThumbnails)))
                {
                    foreach (string file in Directory.EnumerateFiles(onlineThumbnails))
                    {
                        if (!IsOnlineThumbnailCacheFile(Path.GetFileName(file))) continue;
                        _stop.Token.ThrowIfCancellationRequested();
                        try { File.Delete(file); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { logger.LogWarning(ex, "清理在线封面缩略图缓存失败"); }
                    }
                }
            }, _stop.Token).ConfigureAwait(false);
        }
        finally { _coverSlot.Release(); }
    }
    private sealed record CachedLyrics(int SourceId, int ConfigurationRevision, long PluginVersion, long CheckedAt, string Order, string Signature, LyricsDocument? Document);
    private readonly Dictionary<int, CachedLyrics> _lyricsCache = [];

    public Task<(LyricsDocument? Document, bool SourceAvailable, bool RequestFailed, int SourceRevision)> ReadLyricsDocumentAsync(
        Music music, RemoteSourceKind expectedKind, string order, CancellationToken token) =>
        ReadLyricsDocumentAsync(music, expectedKind, order, preferSidecar: expectedKind == RemoteSourceKind.WebDav, token);

    public async Task<(LyricsDocument? Document, bool SourceAvailable, bool RequestFailed, int SourceRevision)> ReadLyricsDocumentAsync(
        Music music, RemoteSourceKind expectedKind, string order, bool preferSidecar, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        await _lyricsSlot.WaitAsync(linked.Token).ConfigureAwait(false);
        CachedLyrics? previous = null;
        WebDavSource? activeSource = null;
        try
        {
            if (music.Id <= 0 && music.OnlineTrack is { } onlineTrack)
            {
                if (onlineTrack.IsLiveStream || onlineTrack.SourceId <= 0 || string.IsNullOrWhiteSpace(onlineTrack.ExternalId))
                    return default;
                var onlineSource = await database.GetRemoteSourceAsync(onlineTrack.SourceId).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                if (onlineSource is not { Enabled: true, Kind: RemoteSourceKind.Plugin } || expectedKind != RemoteSourceKind.Plugin ||
                    preferSidecar || !HasPluginServerLyrics(onlineSource) ||
                    !OnlineTrackAuthorization.Matches(music, onlineSource, GetProviderDescriptor(onlineSource)))
                    return default;
                activeSource = onlineSource;
                linked.CancelAfter(TimeSpan.FromSeconds(15));
                var doc = await ReadPluginProviderLyricsAsync(onlineSource, onlineTrack.ExternalId, order, linked.Token).ConfigureAwait(false);
                return (doc, true, false, onlineSource.ConfigurationRevision);
            }
            // 槽位排队期间音源可能已停用或保存了新凭据。先验证最新配置，再复用缓存或发出请求。
            var (source, track) = await ResolveAsync(music).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            if (source.Kind != expectedKind || source.Kind is not (RemoteSourceKind.WebDav or RemoteSourceKind.FeiNiu or RemoteSourceKind.Plugin))
                return default;
            if (source.Kind == RemoteSourceKind.Plugin && GetSourceHealth(source) != SourcePluginHealthState.Ready)
                return default;
            activeSource = source;
            long pluginVersion = Volatile.Read(ref _pluginReloadVersion);
            string cacheOrderKey = preferSidecar ? "sidecar:" + order : "provider:" + order;
            _lyricsCache.TryGetValue(music.Id, out previous);
            if (previous is not null && (previous.SourceId != source.Id || previous.ConfigurationRevision != source.ConfigurationRevision ||
                previous.PluginVersion != pluginVersion || previous.Order != cacheOrderKey))
                previous = null;
            if (previous is not null && Environment.TickCount64 - previous.CheckedAt < 300000)
                return (previous.Document, true, false, source.ConfigurationRevision);
            if (source.Kind == RemoteSourceKind.FeiNiu)
            {
                linked.CancelAfter(TimeSpan.FromSeconds(15));
                var catalogLyrics = await ReadFeiNiuLyricsAsync(source, track.Href, order, linked.Token).ConfigureAwait(false);
                if (!await IsCurrentSourceAsync(source).ConfigureAwait(false)) return default;
                CacheRemoteLyrics(music.Id, source, pluginVersion, cacheOrderKey, "", catalogLyrics);
                return (catalogLyrics, true, false, source.ConfigurationRevision);
            }
            if (source.Kind == RemoteSourceKind.Plugin)
            {
                if (!preferSidecar)
                {
                    if (!HasPluginServerLyrics(source)) return default;
                    linked.CancelAfter(TimeSpan.FromSeconds(15));
                    var pluginLyrics = await ReadPluginProviderLyricsAsync(source, track.Href, order, linked.Token).ConfigureAwait(false);
                    if (!await IsCurrentSourceAsync(source).ConfigureAwait(false)) return default;
                    CacheRemoteLyrics(music.Id, source, pluginVersion, cacheOrderKey, "", pluginLyrics);
                    return (pluginLyrics, true, false, source.ConfigurationRevision);
                }
                if (!HasPluginSidecarLyrics(source)) return default;
                return await ReadPluginSidecarLyricsAsync(music, source, track, order, cacheOrderKey, pluginVersion, previous, linked).ConfigureAwait(false);
            }
            var connection = Connect(source);
            string stem = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(track.Href));
            linked.CancelAfter(TimeSpan.FromSeconds(15));
            var entries = new Dictionary<string, WebDavEntry>(StringComparer.OrdinalIgnoreCase);
            await foreach (var entry in transport.ListAsync(connection, track.ParentHref, linked.Token).ConfigureAwait(false))
                if (!entry.IsDirectory && entry.Length is > 0 and <= LyricsParser.MaxContentLength &&
                    (Path.GetFileNameWithoutExtension(entry.Name).Equals(stem, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileNameWithoutExtension(entry.Name).Equals(stem + "_Translated", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileNameWithoutExtension(entry.Name).Equals(stem + "_Pronunciation", StringComparison.OrdinalIgnoreCase)))
                    entries[entry.Name] = entry;
            string signature = string.Join("|", entries.Values.OrderBy(entry => entry.Name).Select(entry => $"{entry.Href}:{entry.ETag}:{entry.Modified}:{entry.Length}"));
            if (previous is not null && previous.Signature == signature)
            {
                if (!await IsCurrentSourceAsync(source).ConfigureAwait(false)) return default;
                _lyricsCache[music.Id] = previous with { CheckedAt = Environment.TickCount64 };
                return (previous.Document, true, false, source.ConfigurationRevision);
            }
            var document = await ParseSidecarEntriesAsync(entries.Keys, stem, order, name => ReadEntry(entries[name]), linked.Token).ConfigureAwait(false);
            if (!await IsCurrentSourceAsync(source).ConfigureAwait(false)) return default;
            CacheRemoteLyrics(music.Id, source, pluginVersion, cacheOrderKey, signature, document);
            return (document, true, false, source.ConfigurationRevision);

            async Task<string> ReadEntry(WebDavEntry entry)
            {
                await using var response = await transport.OpenAsync(connection, entry.Href, null, null, false, linked.Token).ConfigureAwait(false);
                byte[] bytes = new byte[(int)entry.Length];
                await response.Stream.ReadExactlyAsync(bytes, linked.Token).ConfigureAwait(false);
                return LyricsFilePolicy.ReadText(bytes);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _stop.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or System.Net.Http.HttpRequestException or OperationCanceledException or System.Xml.XmlException)
        {
            if (activeSource is null || !await IsCurrentSourceAsync(activeSource).ConfigureAwait(false)) return default;
            return (previous?.Document, true, true, activeSource.ConfigurationRevision);
        }
        finally { _lyricsSlot.Release(); }
    }

    private async Task<LyricsDocument?> ParseSidecarEntriesAsync(IEnumerable<string> names, string stem, string order,
        Func<string, Task<string>> readContent, CancellationToken token)
    {
        var available = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var parser = new LyricsParser();
        LyricsDocument? document = null;
        foreach (string ext in LyricsFilePolicy.Extensions(order))
        {
            string mainName = stem + "." + ext;
            if (!available.Contains(mainName)) continue;
            try
            {
                string content = await readContent(mainName).ConfigureAwait(false);
                try { document = parser.Import(content, token: token, preferredLanguage: AppData.SystemLanguage); }
                catch (FormatException ex)
                {
                    logger.LogWarning(ex, "Could not split remote embedded translation");
                    document = parser.Import(content, token: token, extractEmbeddedTranslation: false);
                }
                if (!parser.HasLyrics(document, token)) { document = null; continue; }
                foreach (string name in LyricsFilePolicy.TranslationNames(stem, ext, order))
                {
                    if (!available.Contains(name)) continue;
                    try
                    {
                        string normalized = parser.NormalizeTranslation(await readContent(name).ConfigureAwait(false), token);
                        if (string.IsNullOrWhiteSpace(normalized)) continue;
                        document = document with { TranslationLrc = normalized };
                        break;
                    }
                    catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or IOException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException)
                    { logger.LogWarning(ex, "Could not import remote translation"); }
                }
                foreach (string name in LyricsFilePolicy.PronunciationNames(stem, ext, order))
                {
                    if (!available.Contains(name)) continue;
                    try
                    {
                        string normalized = parser.NormalizeTranslation(await readContent(name).ConfigureAwait(false), token);
                        if (string.IsNullOrWhiteSpace(normalized)) continue;
                        document = document with { PronunciationLrc = normalized };
                        break;
                    }
                    catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or IOException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException)
                    { logger.LogWarning(ex, "Could not import remote pronunciation"); }
                }
                break;
            }
            catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or IOException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException)
            { document = null; logger.LogWarning(ex, "Could not import remote lyrics"); }
        }
        return document;
    }

    private async Task<(LyricsDocument? Document, bool SourceAvailable, bool RequestFailed, int SourceRevision)> ReadPluginSidecarLyricsAsync(
        Music music, WebDavSource source, RemoteTrack track, string order, string cacheOrderKey, long pluginVersion,
        CachedLyrics? previous, CancellationTokenSource linked)
    {
        if (ResolvePluginProvider(source) is not ITreeSourceProvider provider) return default;
        var session = await ConnectPluginAsync(source, provider, linked.Token).ConfigureAwait(false);
        string stem = Path.GetFileNameWithoutExtension(track.Href);
        linked.CancelAfter(TimeSpan.FromSeconds(15));
        var entries = new Dictionary<string, RemoteTreeEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await foreach (var entry in provider.ListDirectoryAsync(session, track.ParentHref, linked.Token).ConfigureAwait(false))
            {
                if (entry.IsDirectory || entry.Length > LyricsParser.MaxContentLength) continue;
                string entryStem = Path.GetFileNameWithoutExtension(entry.Name);
                if (entryStem.Equals(stem, StringComparison.OrdinalIgnoreCase) ||
                    entryStem.Equals(stem + "_Translated", StringComparison.OrdinalIgnoreCase) ||
                    entryStem.Equals(stem + "_Pronunciation", StringComparison.OrdinalIgnoreCase))
                    entries[entry.Name] = entry;
            }
        }
        catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
        {
            _catalog.Forget(source);
            throw;
        }
        string signature = string.Join("|", entries.Values.OrderBy(static e => e.Name).Select(static e => $"{e.Path}:{e.ETag}:{e.Modified}:{e.Length}"));
        if (previous is not null && previous.Signature == signature)
        {
            if (!await IsCurrentSourceAsync(source).ConfigureAwait(false)) return default;
            _lyricsCache[music.Id] = previous with { CheckedAt = Environment.TickCount64 };
            return (previous.Document, true, false, source.ConfigurationRevision);
        }
        var document = await ParseSidecarEntriesAsync(entries.Keys, stem, order, ReadPluginEntryAsync, linked.Token).ConfigureAwait(false);
        if (!await IsCurrentSourceAsync(source).ConfigureAwait(false)) return default;
        CacheRemoteLyrics(music.Id, source, pluginVersion, cacheOrderKey, signature, document);
        return (document, true, false, source.ConfigurationRevision);

        async Task<string> ReadPluginEntryAsync(string name)
        {
            var entry = entries[name];
            await using var response = await provider.OpenFileAsync(session, entry.Path, null, null, false, linked.Token).ConfigureAwait(false);
            using var content = await RemoteMediaHttp.ReadBodyAsync(response, LyricsParser.MaxContentLength, linked.Token).ConfigureAwait(false);
            return LyricsFilePolicy.ReadText(content.ToArray());
        }
    }

    private async Task<LyricsDocument?> ReadFeiNiuLyricsAsync(WebDavSource source, string trackId, string order, CancellationToken token)
    {
        var provider = (FeiNiuProvider)_catalog.Get(source.Kind);
        var session = await ConnectCatalogAsync(source, provider, token).ConfigureAwait(false);
        List<string> candidates;
        try { candidates = await provider.ReadLyricsAsync(session, trackId, token).ConfigureAwait(false); }
        catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
        {
            _catalog.Forget(source);
            throw;
        }
        return SelectBestLyricsCandidate(candidates, order, token);
    }

    private async Task<LyricsDocument?> ReadPluginProviderLyricsAsync(WebDavSource source, string trackId, string order, CancellationToken token)
    {
        var provider = ResolvePluginProvider(source);
        if (provider is not IRemoteLyricsProvider lyricsProvider) return null;
        var session = await ConnectPluginAsync(source, provider, token).ConfigureAwait(false);
        List<string> candidates;
        try { candidates = await lyricsProvider.ReadLyricsAsync(session, trackId, token).ConfigureAwait(false); }
        catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
        {
            _catalog.Forget(source);
            throw;
        }
        return SelectBestLyricsCandidate(candidates, order, token);
    }

    private static LyricsDocument? SelectBestLyricsCandidate(List<string> candidates, string order, CancellationToken token)
    {
        if (candidates.Count == 0) return null;
        var parser = new LyricsParser();
        string[] formats = LyricsFilePolicy.Extensions(order);
        LyricsDocument? best = null;
        int bestRank = formats.Length;
        foreach (string text in candidates)
        {
            try
            {
                LyricsDocument document;
                try { document = parser.Import(text, token: token, preferredLanguage: AppData.SystemLanguage); }
                catch (FormatException) { document = parser.Import(text, token: token, extractEmbeddedTranslation: false); }
                if (!parser.HasLyrics(document, token)) continue;
                int rank = Array.IndexOf(formats, LyricsFilePolicy.Extension(document.Original.Format)[1..]);
                if (rank == 0) return document;
                if (rank >= bestRank) continue;
                best = document;
                bestRank = rank;
            }
            catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or OverflowException or System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                // 首选歌词可能只有纯文本或格式无效，继续尝试服务端提供的下一份。
            }
        }
        return best;
    }

    private void CacheRemoteLyrics(int musicId, WebDavSource source, long pluginVersion, string order, string signature, LyricsDocument? document)
    {
        if (_lyricsCache.Count >= 128) _lyricsCache.Clear();
        _lyricsCache[musicId] = new(source.Id, source.ConfigurationRevision, pluginVersion, Environment.TickCount64, order, signature, document);
    }

    public async Task ApplyCacheSettingsAsync(WebDavCacheSettings settings, bool save = true)
    {
        settings.LimitGiB = Math.Clamp(settings.LimitGiB, 1, 1024);
        _cacheSettings = settings;
        ConfigureCache();
        if (save) await database.SaveWebDavCacheSettingsAsync(settings);
    }
    public async Task StopAsync()
    {
        _stop.Cancel();
        _registry.PluginsReloaded -= OnPluginsReloaded;
        cache.ContentsChanged -= OnCacheContentsChanged;
        if (_library is not null)
        {
            _library.SongsSourceChanged -= OnCacheContentsChanged;
            _library.PropertyChanged -= OnLibraryPropertyChanged;
        }
        await DrainSourceSavesAsync();
        await _cacheStatusRefresh;
        if (_library is not null) _library.State.Preferences.PropertyChanged -= OnPreferencesChanged;
        Task[] scans;
        Task[] probes;
        Task? availabilityLoop;
        Task configuredScans;
        lock (_gate)
        {
            scans = new Task[_scans.Count];
            int i = 0;
            foreach (var scan in _scans.Values) scans[i++] = scan.Work;
            probes = [.. _probeWork];
            availabilityLoop = _availabilityLoop;
            configuredScans = _configuredScans;
        }
        if (availabilityLoop is not null) await availabilityLoop;
        await Task.WhenAll(probes);
        await Task.WhenAll(scans);
        await configuredScans;
        await _cachedOnlineCoverSlot.WaitAsync();
        _cachedOnlineCoverSlot.Release();
        await _coverSlot.WaitAsync();
        _coverSlot.Release();
        await _lyricsSlot.WaitAsync();
        _lyricsSlot.Release();
        _catalog.Dispose();
        lock (_gate)
        {
            foreach (var scan in _scans.Values) scan.Cancel.Dispose();
            _scans.Clear();
            _probes.Clear();
            _availabilityLoop = null;
        }
        StatusChanged = null;
        SourceAvailabilityChanged = null;
        PlaybackSourceChanged = null;
        OnlineCoversInvalidated = null;
        DownloadSaved = null;
        SourcesChanged = null;
    }
}
