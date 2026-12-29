#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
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
