#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

// Keep only the selection and its identity while the user chooses a destination.
// No session, credentials or expiring URLs are retained across the dialog.
internal sealed record MusicDownloadPlan(int MusicId, int SourceId, string TrackId, SourceStamp Stamp,
    string ProviderId, string FileName, IReadOnlyList<string> Qualities, PluginDownloadStore? Store,
    string PreferredQuality = OnlineAudioQuality.Auto);

internal sealed class MusicDownloadBackend(MusicDatabaseService database, WebDavLibraryService library)
{
    public async Task<MusicDownloadPlan?> PrepareAsync(Music music, CancellationToken token)
    {
        if (!MusicDownloadService.IsCandidate(music)) return null;
        int sourceId = music.SourceId;
        int musicId = music.Id;
        string title = string.IsNullOrWhiteSpace(music.Author) ? music.Title : $"{music.Author} - {music.Title}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var source = await database.GetRemoteSourceAsync(sourceId).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (source is not { Enabled: true, Kind: RemoteSourceKind.Plugin } ||
            library.GetDownloadProvider(source) is not { } provider) return null;
        var descriptor = provider.Descriptor;
        string trackId;
        if (music.OnlineTrack is { IsLiveStream: false, RequiresMetadataResolution: false } payload)
        {
            if (!OnlineTrackAuthorization.Matches(music, source, descriptor)) throw Changed();
            trackId = payload.ExternalId;
            musicId = 0;
        }
        else if (music.OnlineTrack is null && musicId > 0)
            trackId = await StoredIdAsync(musicId, source, descriptor.CatalogMode).ConfigureAwait(false);
        else return null;
        if (string.IsNullOrWhiteSpace(trackId)) return null;

        string preferredQuality = !string.IsNullOrWhiteSpace(music.OnlineTrack?.PreferredQuality)
            ? music.OnlineTrack.PreferredQuality.Trim().ToLowerInvariant()
            : OnlineAudioQuality.NormalizePreference(library.GetPreferredOnlineQuality?.Invoke());
        var plan = new MusicDownloadPlan(musicId, sourceId, trackId, SourceStamp.Capture(source, descriptor),
            source.EffectiveProviderId, title, [], PluginDownloadStore.For(source, descriptor, trackId), preferredQuality);
        var session = await library.ConnectPluginSessionAsync(source, provider, ct).ConfigureAwait(false);
        await VerifyAsync(plan, ct).ConfigureAwait(false);
        var qualities = await provider.GetDownloadOptionsAsync(session, trackId, ct).ConfigureAwait(false);
        await VerifyAsync(plan, ct).ConfigureAwait(false);
        return qualities.Count == 0 ? null : plan with { Qualities = Array.AsReadOnly(qualities.ToArray()) };
    }

    private async Task<string> StoredIdAsync(int id, WebDavSource source, SourceCatalogMode mode)
    {
        var row = await database.GetRemoteTrackAsync(id).ConfigureAwait(false);
        if (row is not { Missing: false } || row.SourceId != source.Id ||
            (row.SeenRun == "ondemand") != (mode == SourceCatalogMode.OnDemand) ||
            mode == SourceCatalogMode.OnDemand &&
                row.ResourcePath != $"online:{source.Id}:{source.EffectiveProviderId}:{row.Href}") throw Changed();
        return row.Href;
    }

    private async Task<(WebDavSource Source, IMusicDownloadProvider Provider)> VerifyAsync(
        MusicDownloadPlan plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = await database.GetRemoteSourceAsync(plan.SourceId).ConfigureAwait(false);
        if (source is not { Enabled: true, Kind: RemoteSourceKind.Plugin } ||
            source.EffectiveProviderId != plan.ProviderId || library.GetDownloadProvider(source) is not { } provider ||
            SourceStamp.Capture(source, provider.Descriptor) != plan.Stamp) throw Changed();
        if (plan.MusicId > 0 &&
            await StoredIdAsync(plan.MusicId, source, provider.Descriptor.CatalogMode).ConfigureAwait(false) != plan.TrackId)
            throw Changed();
        token.ThrowIfCancellationRequested();
        return (source, provider);
    }

    private static WebDavException Changed() => new("ResourceChanged");

    public async Task<MusicDownloadResult> SaveAsync(MusicDownloadPlan plan, string quality, string folder,
        IProgress<MusicDownloadProgress> progress, CancellationToken token)
    {
        var (source, provider) = await VerifyAsync(plan, token).ConfigureAwait(false);
        var session = await library.ConnectPluginSessionAsync(source, provider, token).ConfigureAwait(false);
        using var linked = session is PluginCatalogSession plugin
            ? CancellationTokenSource.CreateLinkedTokenSource(token, plugin.ConnectionContext.Retirement, plugin.Owner.Retirement)
            : CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var saved = await MusicDownloadTransfer.SaveAsync(plan.Qualities, quality, folder, plan.FileName,
                (q, ct) => provider.ResolveDownloadAsync(session, plan.TrackId, q, ct),
                (media, ct) => provider.OpenDownloadAsync(session, media, ct),
                ct => VerifyAsync(plan, ct), progress, linked.Token).ConfigureAwait(false);
            if (plan.Store is { } store)
            {
                store.Remember(saved.FilePath);
                library.NotifyDownloadSaved(store.ResourceId);
            }
            return saved;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && linked.IsCancellationRequested)
        {
            throw Changed();
        }
    }
}
