using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.WebService;

namespace WinUIMusicPlayer.Services;

internal sealed record ArtistImageMetadata(string Name, string? Provider, string? Id, string? Hash, DateTime RetryUtc);

[JsonSerializable(typeof(ArtistImageMetadata))]
internal partial class ArtistImageJson : JsonSerializerContext;

public sealed class ArtistImageService : IArtistImageSource
{
    private sealed class Flight
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal Task<ArtistImage?> Task = null!;
        internal Task? Canceling;
        internal int Readers;
        internal bool Notified;

        // Cancel from the UI without running the provider's HTTP callbacks under _gate.
        internal void Cancel() => Canceling ??= Cancellation.CancelAsync();
    }

    // Missing on disk, not a negative provider result. Reuse the same bounded index
    // while scrolling; the first eligible network result replaces this sentinel.
    private static readonly ArtistImage NotOnDisk = new(null, null, DateTime.MinValue);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Flight> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Flight> _running = [];
    private readonly Dictionary<string, ArtistImage> _index = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _insertionOrder = new();
    private readonly SemaphoreSlim _downloads = new(2, 2);
    private readonly Func<string, string, string, CancellationToken, Task<ArtistPhoto?>> _fetch;
    private readonly ILogger<ArtistImageService> _logger;
    private string _root = "";
    private bool _enabled;
    private bool _manualDirectoryMissing;
    private bool CanFetch => _enabled && !PlaybackCoverCache.IsClearing;
    bool IArtistImageSource.AutoEnabled => CanFetch;
    private bool _stopped;
    private int _revision;

    public ArtistImageService(LrcService service, ILogger<ArtistImageService> logger)
        : this(service.GetArtistPhotoAsync, logger) { }

    internal ArtistImageService(Func<string, string, string, CancellationToken, Task<ArtistPhoto?>> fetch,
        ILogger<ArtistImageService> logger)
    {
        _fetch = fetch;
        _logger = logger;
    }

    public event Action<string?, string?>? Changed;

    // Called on the UI thread for preference changes and explicit cache clears.
    internal void Configure(string? root, bool enabled, bool clear = false)
    {
        lock (_gate)
        {
            if (_stopped || !clear && _enabled == enabled && _root == (root ?? "")) return;
            if (_root != (root ?? "")) _manualDirectoryMissing = false;
            _root = root ?? "";
            _enabled = enabled;
            Invalidate();
        }
        Changed?.Invoke(null, null);
    }

    private void Invalidate()
    {
        _revision++;
        _index.Clear();
        _insertionOrder.Clear();
        foreach (var work in _pending.Values) work.Cancel();
        _pending.Clear();
    }

    internal Task StopAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            Invalidate();
            Changed = null;
            var tasks = new List<Task>(_running.Count);
            foreach (var work in _running) tasks.Add(work.Task);
            return Task.WhenAll(tasks);
        }
    }

    internal static bool CanCustomize(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 256 &&
        !AppData.UnknownArtists.Contains(name) && !name.Equals("Various Artists", StringComparison.OrdinalIgnoreCase);

    public bool CanLoad(string name) => (CanFetch || !_manualDirectoryMissing) && !_stopped &&
        !string.IsNullOrWhiteSpace(_root) && CanCustomize(name);

    // Called on the owning UI thread. The auto cache remains intact when a manual
    // portrait replaces it, so resetting works offline and never edits a representative song.
    internal async Task SetManualAsync(string name, byte[]? bytes, CancellationToken token)
    {
        string root;
        lock (_gate)
        {
            if (_stopped || !CanCustomize(name))
                throw new InvalidOperationException("Invalid artist.");
            root = _root;
        }
        await ManualCoverStore.ArtistGate.WaitAsync(token);
        try
        {
            lock (_gate)
                if (_stopped || root != _root) throw new InvalidOperationException("Image root changed.");
            await ManualCoverStore.SetArtistAsync(root, name, bytes, token);
        }
        finally { ManualCoverStore.ArtistGate.Release(); }
        InvalidateManual(root);
    }

    internal void InvalidateManual(string? root = null)
    {
        lock (_gate)
        {
            if (_stopped || root != null && root != _root) return;
            _manualDirectoryMissing = false;
            Invalidate();
        }
        Changed?.Invoke(null, null);
    }

    ValueTask<ArtistImage?> IArtistImageSource.LookupAsync(string name, CancellationToken token)
    {
        lock (_gate)
        {
            if (!CanLoad(name)) return default;
            if (_index.TryGetValue(name, out var hit))
                return ValueTask.FromResult(ReferenceEquals(hit, NotOnDisk) ? null : hit);
            return ReadMetadataAsync(_root, name, _revision, CanFetch, !_manualDirectoryMissing, token);
        }
    }

    private ValueTask<ArtistImage?> ReadMetadataAsync(string root, string name, int revision, bool auto,
        bool manual, CancellationToken token) =>
        new(Task.Run(() => ReadMetadata(root, name, revision, auto, manual, token), token));

    private ArtistImage? ReadMetadata(string root, string name, int revision, bool auto, bool manual, CancellationToken token)
    {
        try
        {
            if (manual)
            {
                var original = new FileInfo(ManualCoverStore.ArtistPath(root, name));
                if (original.Exists && (original.Attributes & FileAttributes.ReparsePoint) == 0 &&
                    AnimatedWin2dControls.Impressionist.CoverImageLimits.IsEncodedSizeSupported(original.Length))
                {
                    using var input = new FileStream(original.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    string digest = Convert.ToHexString(SHA256.HashData(input));
                    return Record(new(original.FullName, digest, DateTime.MaxValue));
                }
                if (!original.Directory!.Exists)
                {
                    lock (_gate)
                        if (revision == _revision) _manualDirectoryMissing = true;
                }
            }
            if (!auto) return Record(NotOnDisk);
            var path = MetadataPath(root, name);
            var info = new FileInfo(path);
            if (!info.Exists) return Record(NotOnDisk);
            if (info.Length is <= 0 or > 8192 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var meta = JsonSerializer.Deserialize(stream, ArtistImageJson.Default.ArtistImageMetadata);
            token.ThrowIfCancellationRequested();
            if (meta is null || !name.Equals(meta.Name, StringComparison.OrdinalIgnoreCase)) return null;
            string? file = null;
            if (meta.Hash is { } hash)
            {
                // Previously cached placeholders must not suppress the fallback for 30 days.
                if (ArtistPhoto.IsPlaceholder(hash)) return Record(NotOnDisk);
                if (hash.Length != 64 || hash.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0) return null;
                file = ImagePath(root, hash);
            }
            return Record(new(file, meta.Hash, meta.RetryUtc));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogDebug(ex, "无法读取艺术家图片索引");
            return null;
        }

        ArtistImage? Record(ArtistImage entry)
        {
            lock (_gate)
            {
                if (revision != _revision || token.IsCancellationRequested) return null;
                if (!_index.TryGetValue(name, out var current)) current = Remember(name, entry);
                return ReferenceEquals(current, NotOnDisk) ? null : current;
            }
        }
    }

    // This small index contains only file references, never image data or Music objects.
    private ArtistImage Remember(string name, ArtistImage entry)
    {
        if (!_index.ContainsKey(name))
        {
            if (_index.Count >= 512) _index.Remove(_insertionOrder.Dequeue());
            _insertionOrder.Enqueue(name);
        }
        return _index[name] = entry;
    }

    async Task<ArtistImage?> IArtistImageSource.RefreshAsync(string name, string title, string album,
        ArtistImage? previous, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Flight flight;
        lock (_gate)
        {
            if (!CanFetch || !CanLoad(name)) return null;
            if (_index.TryGetValue(name, out var newer) && !ReferenceEquals(previous, newer) &&
                newer.RetryUtc > DateTime.UtcNow) return newer;
            if (!_pending.TryGetValue(name, out flight!))
            {
                flight = new();
                _pending.Add(name, flight);
                _running.Add(flight);
                string root = _root;
                int generation = PlaybackCoverCache.Generation;
                flight.Task = Task.Run(() => FetchAsync(flight, root, generation, name, title, album, previous));
            }
            flight.Readers++;
        }

        // Resume on the requesting UI thread. A grid can still show its song preview
        // when a separate detail request obtains the first valid portrait.
        try
        {
            var image = await flight.Task.WaitAsync(token);
            if (image?.Hash is { } hash && hash != previous?.Hash)
            {
                lock (_gate)
                {
                    if (!_index.TryGetValue(name, out var current) || !ReferenceEquals(current, image)) return null;
                    if (flight.Notified) return image;
                    flight.Notified = true;
                }
                Changed?.Invoke(name, hash);
            }
            return image;
        }
        finally
        {
            lock (_gate)
            {
                if (--flight.Readers == 0 && _pending.TryGetValue(name, out var current) && current == flight)
                {
                    _pending.Remove(name);
                    flight.Cancel();
                }
            }
        }
    }

    private async Task<ArtistImage?> FetchAsync(Flight flight, string root, int generation, string name,
        string title, string album, ArtistImage? previous)
    {
        var token = flight.Cancellation.Token;
        try
        {
            // Do not start a network request for a tile that only crosses the viewport.
            await Task.Delay(140, token).ConfigureAwait(false);
            await _downloads.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var photo = await _fetch(name, title, album, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (photo is null && previous?.Hash is not null)
                    return Publish(previous with { RetryUtc = DateTime.UtcNow.AddDays(7) });

                string? hash = null;
                string? file = null;
                if (photo is not null)
                {
                    hash = photo.Hash;
                    file = ImagePath(root, hash);
                    await PlaybackCoverCache.StoreAsync(file, photo.Bytes, token, generation).ConfigureAwait(false);
                }
                var retry = DateTime.UtcNow.AddDays(photo is null ? 7 : 30);
                var meta = new ArtistImageMetadata(name, photo?.Provider, photo?.Id, hash, retry);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(meta, ArtistImageJson.Default.ArtistImageMetadata);
                await PlaybackCoverCache.StoreAsync(MetadataPath(root, name), bytes, token, generation).ConfigureAwait(false);
                return Publish(new(file, hash, retry));
            }
            finally { _downloads.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "暂时无法更新艺术家图片");
            return Publish(new(previous?.Path, previous?.Hash, DateTime.UtcNow.AddMinutes(2)));
        }
        finally
        {
            Task? canceling;
            lock (_gate)
            {
                if (_pending.TryGetValue(name, out var current) && current == flight) _pending.Remove(name);
                canceling = flight.Canceling;
            }
            try
            {
                if (canceling is not null) await canceling.ConfigureAwait(false);
            }
            catch (Exception ex) { _logger.LogDebug(ex, "取消艺术家图片请求失败"); }
            finally
            {
                flight.Cancellation.Dispose();
                lock (_gate) _running.Remove(flight);
            }
        }

        ArtistImage? Publish(ArtistImage image)
        {
            lock (_gate)
                return token.IsCancellationRequested || generation != PlaybackCoverCache.Generation ||
                    PlaybackCoverCache.IsClearing ? null : Remember(name, image);
        }
    }

    private static string MetadataPath(string root, string name)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())));
        return Path.Combine(root, "Cache", "Artists", key + ".json");
    }

    private static string ImagePath(string root, string hash) => Path.Combine(root, "Cache", "Artists", hash + ".bin");
}
