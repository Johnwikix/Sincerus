#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

// Keep only the selection and its identity while the user chooses a destination.
// No session, credentials or expiring URLs are retained across the dialog.
internal sealed record MusicDownloadPlan(int MusicId, int SourceId, string TrackId, SourceStamp Stamp,
    string ProviderId, string FileName, IReadOnlyList<string> Qualities, PluginDownloadStore? Store,
    string PreferredQuality = OnlineAudioQuality.Auto, DownloadTrackTags? Tags = null);

internal sealed class MusicDownloadBackend(MusicDatabaseService database, WebDavLibraryService library,
    DownloadLinkService links)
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
        string coverId = "";
        if (music.OnlineTrack is { IsLiveStream: false, RequiresMetadataResolution: false } payload)
        {
            if (!OnlineTrackAuthorization.Matches(music, source, descriptor)) throw Changed();
            trackId = payload.ExternalId;
            coverId = payload.CoverId;
            musicId = 0;
        }
        else if (music.OnlineTrack is null && musicId > 0)
            (trackId, coverId) = await StoredTrackAsync(musicId, source, descriptor.CatalogMode).ConfigureAwait(false);
        else return null;
        if (string.IsNullOrWhiteSpace(trackId)) return null;

        var baseTags = new DownloadTrackTags(
            Title: music.Title,
            Artist: music.Author,
            Album: music.Album,
            AlbumArtist: music.AlbumArtist,
            Genre: music.Genre,
            TrackNumber: music.TrackNumber,
            DiscNumber: music.DiskNumber,
            Year: music.Year,
            CoverId: coverId);
        string preferredQuality = !string.IsNullOrWhiteSpace(music.OnlineTrack?.PreferredQuality)
            ? music.OnlineTrack.PreferredQuality.Trim().ToLowerInvariant()
            : OnlineAudioQuality.NormalizePreference(library.GetPreferredOnlineQuality?.Invoke());
        var plan = new MusicDownloadPlan(musicId, sourceId, trackId, SourceStamp.Capture(source, descriptor),
            source.EffectiveProviderId, title, [], PluginDownloadStore.For(source, descriptor, trackId,
                coverId, music.OnlineTrack?.ExtraMetaJson ?? ""),
            preferredQuality, baseTags);
        var session = await library.ConnectPluginSessionAsync(source, provider, ct).ConfigureAwait(false);
        await VerifyAsync(plan, ct).ConfigureAwait(false);
        var qualities = await provider.GetDownloadOptionsAsync(session, trackId, ct).ConfigureAwait(false);
        await VerifyAsync(plan, ct).ConfigureAwait(false);
        return qualities.Count == 0 ? null : plan with { Qualities = Array.AsReadOnly(qualities.ToArray()) };
    }

    private async Task<(string Href, string CoverId)> StoredTrackAsync(int id, WebDavSource source, SourceCatalogMode mode)
    {
        var row = await database.GetRemoteTrackAsync(id).ConfigureAwait(false);
        if (row is not { Missing: false } || row.SourceId != source.Id ||
            (row.SeenRun == "ondemand") != (mode == SourceCatalogMode.OnDemand) ||
            mode == SourceCatalogMode.OnDemand &&
                row.ResourcePath != $"online:{source.Id}:{source.EffectiveProviderId}:{row.Href}") throw Changed();
        return (row.Href, row.CoverId ?? "");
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
            (await StoredTrackAsync(plan.MusicId, source, provider.Descriptor.CatalogMode).ConfigureAwait(false)).Href != plan.TrackId)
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
            var baseTags = plan.Tags ?? new DownloadTrackTags();
            var saved = await MusicDownloadTransfer.SaveAsync(plan.Qualities, quality, folder, plan.FileName,
                (q, ct) => provider.ResolveDownloadAsync(session, plan.TrackId, q, ct),
                (media, ct) => provider.OpenDownloadAsync(session, media, ct),
                ct => VerifyAsync(plan, ct), progress, linked.Token,
                (tempPath, media, ct) => MusicDownloadTagWriter.ApplyAsync(
                    tempPath, media.Extension, provider, session, plan.TrackId, baseTags, media, ct,
                    CoverEncodedData.IsDecodableAsync, SelectAndExportLyrics)).ConfigureAwait(false);
            if (plan.Store is { } store)
            {
                if (store.Remember(saved.FilePath)) links.Observe(store);
                library.NotifyDownloadSaved(store.ResourceId);
            }
            return saved;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && linked.IsCancellationRequested)
        {
            throw Changed();
        }
    }

    private static string? SelectAndExportLyrics(IReadOnlyList<string> candidates, CancellationToken token)
    {
        if (candidates.Count == 0) return null;
        var parser = new LyricsParser();
        string[] formats = LyricsFilePolicy.Extensions(AppSettings.LocalLyricsFormatOrder);
        LyricsDocument? best = null;
        int bestRank = formats.Length;
        foreach (string text in candidates)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > LyricsParser.MaxContentLength) continue;
            try
            {
                LyricsDocument document;
                try { document = parser.Import(text, token: token, preferredLanguage: AppData.SystemLanguage); }
                catch (FormatException) { document = parser.Import(text, token: token, extractEmbeddedTranslation: false); }
                if (!parser.HasLyrics(document, token)) continue;
                int rank = Array.IndexOf(formats, LyricsFilePolicy.Extension(document.Original.Format)[1..]);
                if (rank < 0) rank = formats.Length;
                if (rank == 0) { best = document; break; }
                if (rank >= bestRank) continue;
                best = document;
                bestRank = rank;
            }
            catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or OverflowException
                or System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
            }
        }
        if (best is null) return null;
        string exported = parser.ExportLrc(best, token);
        return string.IsNullOrWhiteSpace(exported) ? null : exported;
    }
}
