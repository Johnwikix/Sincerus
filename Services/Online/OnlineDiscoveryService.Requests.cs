#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.Online;

public sealed partial class OnlineDiscoveryService
{
    private readonly object _requestGate = new();
    private readonly Dictionary<int, SourceGate> _requests = new();
    private readonly ConditionalWeakTable<IOnDemandSourceProvider, Generation> _generations = new();
    private long _nextGeneration;

    private sealed record Generation(long Value);
    private sealed record Snapshot(WebDavSource Source, IOnDemandSourceProvider Provider, DiscoverySourceKey Key);

    private sealed class SourceGate
    {
        internal readonly SemaphoreSlim Semaphore = new(1, 1);
        internal int Users;
    }

    private async Task<Snapshot> CurrentAsync(int sourceId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = await _database.GetRemoteSourceAsync(sourceId).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var provider = source is null ? null : _library.TryGetOnDemandProvider(source);
        if (source is null || provider is null || provider.Descriptor is not
            { Status: MusicSourceProviderStatus.Ready, CatalogMode: SourceCatalogMode.OnDemand })
            throw new WebDavException("SourceUnavailable");

        return new(source, provider, KeyFor(source, provider));
    }

    private DiscoverySourceKey KeyFor(WebDavSource source, IOnDemandSourceProvider provider)
    {
        var descriptor = provider.Descriptor;
        if (!_generations.TryGetValue(provider, out var generation))
            generation = _generations.GetValue(provider, _ => new Generation(Interlocked.Increment(ref _nextGeneration)));
        return new DiscoverySourceKey(source.Id, source.EffectiveProviderId, descriptor.Version,
            generation.Value, SourceStamp.Capture(source, descriptor), CultureInfo.CurrentUICulture.Name,
            source.IncludeInGlobalSearch);
    }

    private async Task VerifyCurrentAsync(Snapshot original, CancellationToken token)
    {
        var current = await CurrentAsync(original.Source.Id, token).ConfigureAwait(false);
        if (original.Key != current.Key) throw new WebDavException("ResourceChanged");
    }

    private async Task<Snapshot?> PlaylistPickerSourceAsync(OnlineKey key, SourceStamp stamp, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _stopping.ThrowIfCancellationRequested();
        if (key.Kind != "track" || key.SourceId <= 0 || string.IsNullOrWhiteSpace(key.ExternalId) ||
            key.ExternalId.Contains('\0') || key.ExternalId != key.ExternalId.Trim()) throw new WebDavException("SourceUnavailable");

        var current = await CurrentAsync(key.SourceId, token).ConfigureAwait(false);
        var descriptor = current.Provider.Descriptor;
        var caps = descriptor.Capabilities.EffectiveOnDemand;
        if (current.Key.Stamp != stamp || !string.Equals(current.Key.Provider, key.ProviderId, StringComparison.OrdinalIgnoreCase) ||
            !descriptor.AcceptsApproval(current.Source.ApprovedPermissionsHash)) throw new WebDavException("ResourceChanged");
        if (descriptor.SchemaVersion < 3 || (!caps.HasPlaylistPickerExport && !caps.HasNativePlaylistPickerExport)) return null;

        // A native marker is a commitment to the host-controlled flow, even on a misconfigured source.
        if (caps.HasNativePlaylistPickerExport && (!caps.HasPlaylistPickerExport ||
            !descriptor.Permissions.AllowPrivateNetwork || !descriptor.Permissions.Hosts.Contains("127.0.0.1") ||
            !descriptor.ConfigFields.Any(f => f is { Key: "userId", Type: SourceConfigFieldType.Text }) ||
            !descriptor.ConfigFields.Any(f => f is { Key: "pairingKey", Type: SourceConfigFieldType.Secret })))
            throw new WebDavException("SourceUnavailable");

        // Only inspect saved non-secret configuration. Authentication belongs to the explicit action.
        if (descriptor.ConfigFields.Any(f => f.Key == "userId"))
        {
            var config = SourceConfigJson.ParseStringMap(current.Source.ProviderConfigJson);
            if (!config.TryGetValue("userId", out var userId) || string.IsNullOrWhiteSpace(userId))
                throw new WebDavException("AuthenticationFailed");
        }
        return current;
    }

    internal async Task<INativePlaylistPicker?> CreateNativePlaylistPickerAsync(
        OnlineKey key, SourceStamp stamp, CancellationToken token)
    {
        var current = await PlaylistPickerSourceAsync(key, stamp, token).ConfigureAwait(false);
        if (current is null || !current.Provider.Descriptor.Capabilities.EffectiveOnDemand.HasNativePlaylistPickerExport)
            return null;

        return NativePlaylistPicker.Defer(ct => ConnectNativePlaylistPickerAsync(current, key.ExternalId, ct));
    }

    private async Task<INativePlaylistPicker> ConnectNativePlaylistPickerAsync(
        Snapshot current, string trackId, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await VerifyCurrentAsync(current, deadline.Token).ConfigureAwait(false);
        var session = await _library.ConnectPluginSessionAsync(current.Source, current.Provider, deadline.Token).ConfigureAwait(false);
        await VerifyCurrentAsync(current, deadline.Token).ConfigureAwait(false);
        if (session is not PluginCatalogSession plugin || plugin.ConnectionContext.IsDraft ||
            !ReferenceEquals(plugin.Owner.Descriptor, current.Provider.Descriptor))
            throw new WebDavException("SourceUnavailable");

        var context = plugin.ConnectionContext;
        if (context.Source.Id != current.Key.Id || SourceStamp.Capture(context.Source, plugin.Owner.Descriptor) != current.Key.Stamp ||
            !string.Equals(context.Source.EffectiveProviderId, current.Key.Provider, StringComparison.OrdinalIgnoreCase))
            throw new WebDavException("ResourceChanged");
        if (!context.Config.TryGetValue("userId", out var userId) || string.IsNullOrWhiteSpace(userId) ||
            !context.Secrets.TryGetValue("pairingKey", out var pairingKey) || string.IsNullOrWhiteSpace(pairingKey))
            throw new WebDavException("AuthenticationFailed");

        // The picker retains just the cancellation tokens and source snapshot, never the credential-bearing session.
        var sessionRetired = context.Retirement;
        var pluginRetired = plugin.Owner.Retirement;
        async Task VerifyAsync(CancellationToken ct)
        {
            await VerifyCurrentAsync(current, ct).ConfigureAwait(false);
            _stopping.ThrowIfCancellationRequested();
            if (sessionRetired.IsCancellationRequested || pluginRetired.IsCancellationRequested)
                throw new WebDavException("ResourceChanged");
        }

        return await NativePlaylistPicker.CreateAsync(current.Provider.Descriptor.Id, userId.Trim(), pairingKey,
            trackId, VerifyAsync, deadline.Token).ConfigureAwait(false);
    }

    internal async Task<string?> GetPlaylistPickerLabelAsync(OnlineKey key, SourceStamp stamp, CancellationToken token)
    {
        var lookup = PlaylistPickerSourceAsync(key, stamp, token);
        try
        {
            var current = await lookup.WaitAsync(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            return current?.Provider.Descriptor.ResolveLocalizedName(CultureInfo.CurrentUICulture.Name);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failed or slow optional lookup must leave the local playlist dialog usable.
            _ = ObserveCompletionAsync(lookup);
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal async Task OpenPlaylistPickerAsync(OnlineKey key, SourceStamp stamp, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var work = OpenPlaylistPickerOnceAsync(key, stamp, deadline.Token);
        try
        {
            await work.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            _ = ObserveCompletionAsync(work);
            if (token.IsCancellationRequested || _stopping.IsCancellationRequested) throw;
            throw new WebDavException("PluginTimeout");
        }
    }

    private async Task OpenPlaylistPickerOnceAsync(OnlineKey key, SourceStamp stamp, CancellationToken token)
    {
        var current = await PlaylistPickerSourceAsync(key, stamp, token).ConfigureAwait(false)
            ?? throw new WebDavException("SourceUnavailable");
        if (current.Provider.Descriptor.Capabilities.EffectiveOnDemand.HasNativePlaylistPickerExport)
            throw new WebDavException("SourceUnavailable");
        var session = await _library.ConnectPluginSessionAsync(current.Source, current.Provider, token).ConfigureAwait(false);
        await VerifyCurrentAsync(current, token).ConfigureAwait(false);
        // A failed response can still mean the external picker opened. Never repeat this action.
        token.ThrowIfCancellationRequested();
        await current.Provider.OpenPlaylistPickerAsync(session, key.ExternalId, token).ConfigureAwait(false);
        await VerifyCurrentAsync(current, token).ConfigureAwait(false);
    }

    internal async Task<DiscoveryPage> ReadAsync(DiscoveryRequest request, DiscoveryPageCache? cache,
        long routeId, bool bypassCache, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var work = ReadSerializedAsync(request, cache, routeId, bypassCache, deadline.Token);
        try
        {
            return await work.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // An uncooperative provider keeps its own slot until it exits, never the caller or the UI.
            _ = ObserveCompletionAsync(work);
            if (token.IsCancellationRequested || _stopping.IsCancellationRequested) throw;
            throw new WebDavException("PluginTimeout");
        }
    }

    private static async Task ObserveCompletionAsync(Task work)
    {
        try { await work.ConfigureAwait(false); }
        catch (Exception) { /* The canceled request cannot publish a result or an error. */ }
    }

    private async Task<DiscoveryPage> ReadSerializedAsync(DiscoveryRequest request, DiscoveryPageCache? cache,
        long routeId, bool bypassCache, CancellationToken token)
    {
        SourceGate slot;
        lock (_requestGate)
        {
            if (!_requests.TryGetValue(request.SourceId, out slot!))
                _requests.Add(request.SourceId, slot = new SourceGate());
            slot.Users++;
        }

        bool acquired = false;
        try
        {
            await slot.Semaphore.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            var current = await CurrentAsync(request.SourceId, token).ConfigureAwait(false);
            var caps = current.Provider.Descriptor.Capabilities.EffectiveOnDemand;
            // v1/v2 browse plugins without any search scopes used a single-source track fallback.
            bool legacyTrack = current.Provider.Descriptor.SchemaVersion < 3 && !request.Global && request.Kind == "track" && caps.Browse &&
                !caps.HasSearch && !caps.LiveStreams;
            if ((request.Global && !current.Source.IncludeInGlobalSearch) ||
                (request.Operation == DiscoveryOperation.Search && !legacyTrack && !SupportsSearchKind(caps, request.Kind)) ||
                (request.Operation == DiscoveryOperation.Browse && !caps.Browse))
                throw new WebDavException("SourceUnavailable");

            var cached = bypassCache ? null : cache?.Find(routeId, request, current.Key);
            if (cached is not null)
            {
                await VerifyCurrentAsync(current, token).ConfigureAwait(false);
                return cached;
            }

            var page = await QueryAsync(current, request, token).ConfigureAwait(false);
            await VerifyCurrentAsync(current, token).ConfigureAwait(false);
            cache?.Remember(routeId, request, current.Key, page, token);
            token.ThrowIfCancellationRequested();
            return page;
        }
        catch (WebDavException ex) when (ex.Code is "SourceUnavailable" or "ResourceChanged")
        {
            if (!token.IsCancellationRequested) cache?.EvictSource(request.SourceId);
            throw;
        }
        finally
        {
            if (acquired) slot.Semaphore.Release();
            lock (_requestGate)
            {
                if (--slot.Users == 0)
                {
                    _requests.Remove(request.SourceId);
                    slot.Semaphore.Dispose();
                }
            }
        }
    }

    private async Task<DiscoveryPage> QueryAsync(Snapshot current, DiscoveryRequest request, CancellationToken token)
    {
        var provider = current.Provider;
        for (int attempt = 0; ; attempt++)
        {
            var session = await _library.ConnectPluginSessionAsync(current.Source, provider, token).ConfigureAwait(false);
            // Authentication can outlive a permission review or an account change.
            await VerifyCurrentAsync(current, token).ConfigureAwait(false);
            try
            {
                if (request.Operation == DiscoveryOperation.Browse)
                    return new(await provider.BrowseAsync(session, request.Value, request.Cursor, request.PageSize, token).ConfigureAwait(false));
                if (request.Operation == DiscoveryOperation.Search)
                    return new(await provider.SearchAsync(session, request.Value!, request.Kind, request.Cursor, request.PageSize, token).ConfigureAwait(false));

                var collection = await provider.GetCollectionAsync(session, request.Kind, request.Value!,
                    request.Cursor, request.PageSize, token).ConfigureAwait(false);
                return new(new OnDemandPage(collection.Tracks, collection.NextCursor), collection.Meta);
            }
            catch (WebDavException ex) when (attempt == 0 && ex.Code == "AuthenticationFailed")
            {
                await VerifyCurrentAsync(current, token).ConfigureAwait(false);
                _library.ForgetPluginSession(current.Source);
            }
        }
    }
}
