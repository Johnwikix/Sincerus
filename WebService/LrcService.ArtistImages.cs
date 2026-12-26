using Lyricify.Lyrics.Helpers;
using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using QQ = Lyricify.Lyrics.Providers.Web.QQMusic;
using Netease = Lyricify.Lyrics.Providers.Web.Netease;

namespace WinUIMusicPlayer.WebService;

internal sealed record ArtistPhoto(string Provider, string Id, byte[] Bytes)
{
    // QQ's shared 500px microphone avatar. Match content, never size or artist identity.
    internal const string QqPlaceholderHash = "6C7EED40EFF38B308104FCEFB29349C01C1C563D28F1DACDA2CD6A95D9EDF608";
    // NetEase's 640x420 grayscale singer silhouette, also found in older on-disk entries.
    internal const string NeteasePlaceholderHash = "D37CCEE78EEBBBE0ADCD031A3A2D7244BC21FCCE86B821A9E4ED994935DA052C";

    internal static bool IsPlaceholder(string hash) => hash is QqPlaceholderHash or NeteasePlaceholderHash;
    internal string Hash { get; } = Convert.ToHexString(SHA256.HashData(Bytes));
}

public partial class LrcService
{
    internal sealed record Candidate(string Id, string? Url);

    // Independent from lyric searches. A healthy provider can still serve the grid.
    private readonly LyricsSearchCircuitBreaker _qqArtists = new(3, 30_000);
    private readonly LyricsSearchCircuitBreaker _neteaseArtists = new(3, 30_000);

    // A null result means both providers answered successfully without a reliable match.
    // A transport failure must never be persisted as a week-long negative result.
    internal async Task<ArtistPhoto?> GetArtistPhotoAsync(string name, string title, string album, CancellationToken token)
    {
        bool failed = false;
        for (int index = 0; index < 2; index++)
        {
            token.ThrowIfCancellationRequested();
            bool qq = index == 0;
            var breaker = qq ? _qqArtists : _neteaseArtists;
            if (!breaker.TryBegin(Environment.TickCount64, out int generation))
            {
                failed = true;
                continue;
            }
            LyricsSearchStatus? status = null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var match = qq
                    ? await FindQqArtistAsync(name, title, album, deadline.Token).ConfigureAwait(false)
                    : await FindNeteaseArtistAsync(name, title, album, deadline.Token).ConfigureAwait(false);
                if (match is null)
                {
                    status = LyricsSearchStatus.NoResult;
                    continue;
                }
                if (ArtistImageUri(match.Url, qq) is not { } original)
                    throw new InvalidDataException("Missing artist photo URL.");

                string resized = qq
                    ? original.Replace("/T001R150x150M000", "/T001R500x500M000", StringComparison.Ordinal)
                    : original + (original.Contains('?') ? "&" : "?") + "param=500y500";
                var bytes = await GetSongAlbumPicData(resized, deadline.Token).ConfigureAwait(false);
                if (bytes is null && resized != original)
                    bytes = await GetSongAlbumPicData(original, deadline.Token).ConfigureAwait(false);
                if (bytes is null)
                {
                    status = LyricsSearchStatus.NetworkError;
                    failed = true;
                    continue;
                }
                var photo = new ArtistPhoto(qq ? "qq" : "netease", match.Id, bytes);
                if (ArtistPhoto.IsPlaceholder(photo.Hash))
                {
                    status = LyricsSearchStatus.NoResult;
                    continue;
                }
                status = LyricsSearchStatus.Found;
                return photo;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !token.IsCancellationRequested)
            {
                status = LyricsSearchStatus.NetworkError;
                failed = true;
                _logger.LogDebug(ex, "艺术家图片来源 {Source} 暂不可用", qq ? "QQ" : "Netease");
            }
            finally
            {
                breaker.Complete(generation, token.IsCancellationRequested ? null : status, Environment.TickCount64);
            }
        }
        token.ThrowIfCancellationRequested();
        if (failed) throw new IOException("Artist image lookup temporarily unavailable.");
        return null;
    }

    private static string? ArtistImageUri(string? url, bool qq)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
        if (qq ? uri.Host != "y.gtimg.cn" && uri.Host != "y.qq.com"
            : !uri.Host.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase)) return null;
        return new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri.AbsoluteUri;
    }

    private static bool Matches(string? left, string right) =>
        string.Equals(left?.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    internal static async Task<Candidate?> FindQqArtistAsync(string name, string title, string album, CancellationToken token)
    {
        var api = ProviderHelper.QQMusicApi;
        var result = await api.Search(name, QQ.Api.SearchTypeEnum.ARTIST, token).ConfigureAwait(false);
        var artists = QqBody(result).Singer?.List ?? throw new InvalidDataException("Missing QQ artist list.");
        Candidate? match = null;
        foreach (var artist in artists)
        {
            if (!Matches(artist.SingerName, name) || string.IsNullOrEmpty(artist.SingerMid)) continue;
            if (match is not null && match.Id != artist.SingerMid)
            {
                if (string.IsNullOrWhiteSpace(title)) return null;
                // Only disambiguate on demand. A duet's first singer need not be this tile's artist.
                var search = await api.Search(name + " " + title, QQ.Api.SearchTypeEnum.SONG_ID, token).ConfigureAwait(false);
                var songs = QqBody(search).Song?.List ?? throw new InvalidDataException("Missing QQ song list.");
                string? id = null;
                foreach (var song in songs)
                {
                    if (!Matches(song.Title ?? song.Name, title) || !MatchesAlbum(song.Album?.Title, album)) continue;
                    foreach (var singer in song.Singer ?? [])
                    {
                        if (!Matches(singer.Name, name) || string.IsNullOrEmpty(singer.Mid)) continue;
                        if (id is not null && singer.Mid != id) return null;
                        id = singer.Mid;
                    }
                }
                if (id is null) return null;
                foreach (var candidate in artists)
                    if (candidate.SingerMid == id && Matches(candidate.SingerName, name))
                        return new(id, candidate.SingerPic);
                return null;
            }
            match = new(artist.SingerMid, artist.SingerPic);
        }
        return match;
    }

    private static QQ.MusicFcgApiResult.MusicFcgReq1.MusicFcgReq1Data.MusicFcgReq1DataBody QqBody(QQ.MusicFcgApiResult? result) =>
        result is { Code: 0, Req_1: { Code: 0, Data: { Code: 0, Body: { } body } } }
            ? body : throw new InvalidDataException("QQ artist search failed.");

    private static bool MatchesAlbum(string? album, string expected) =>
        string.IsNullOrWhiteSpace(expected) || AppData.UnknownAlbums.Contains(expected) || Matches(album, expected);

    private static async Task<Candidate?> FindNeteaseArtistAsync(string name, string title, string album, CancellationToken token)
    {
        var api = ProviderHelper.NeteaseApi;
        var result = await api.Search(name, Netease.Api.SearchTypeEnum.ARTIST, token).ConfigureAwait(false);
        if (result?.Result?.ArtistCount == 0) return null;
        var artists = result?.Result?.Artists ?? throw new InvalidDataException("Missing Netease artist list.");
        Netease.Artist? match = null;
        foreach (var artist in artists)
        {
            if (!Matches(artist.Name, name) || artist.Id <= 0) continue;
            if (match is not null && match.Id != artist.Id)
            {
                if (string.IsNullOrWhiteSpace(title)) return null;
                var search = await api.SearchNew(name + " " + title, token).ConfigureAwait(false);
                var songs = search?.Result?.Songs ?? throw new InvalidDataException("Missing Netease song list.");
                long id = 0;
                foreach (var song in songs)
                {
                    if (!Matches(song.Name, title) || !MatchesAlbum(song.Album?.Name, album)) continue;
                    foreach (var singer in song.Artists ?? [])
                    {
                        if (!Matches(singer.Name, name) || singer.Id <= 0) continue;
                        if (id != 0 && singer.Id != id) return null;
                        id = singer.Id;
                    }
                }
                if (id == 0) return null;
                match = Array.Find(artists, a => a.Id == id && Matches(a.Name, name));
                break;
            }
            match = artist;
        }
        return match is null ? null : new(match.Id.ToString(CultureInfo.InvariantCulture),
            string.IsNullOrWhiteSpace(match.Img1V1Url) ? match.PicUrl : match.Img1V1Url);
    }
}
