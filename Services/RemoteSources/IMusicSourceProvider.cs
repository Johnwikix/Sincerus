#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.RemoteSources;

/// <summary>统一音乐来源提供者核心接口（内置源与社区插件共用）。</summary>
internal interface IMusicSourceProvider
{
    MusicSourceProviderDescriptor Descriptor { get; }

    Task<CatalogSession> AuthenticateAsync(SourceConnectionContext context, CancellationToken token);
    Task ProbeAsync(CatalogSession session, CancellationToken token);
    Task ProbeAvailabilityAsync(CatalogSession session, CancellationToken token) => ProbeAsync(session, token);

    /// <summary>打开指定曲目的音频流（支持 Range）；可选自动刷新过期直链。</summary>
    Task<WebDavResponse> OpenAudioAsync(CatalogSession session, string trackId, long? start, long? end, bool foreground, CancellationToken token);

    /// <summary>创建带自动过期续签能力的音频打开委托；简单提供者默认直接委托 OpenAudioAsync。</summary>
    Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> CreateAudioOpener(
        Func<CancellationToken, Task<CatalogSession>> getSession,
        Action invalidateSession,
        string trackId)
    {
        return async (start, end, foreground, token) =>
        {
            var session = await getSession(token).ConfigureAwait(false);
            try
            {
                return await OpenAudioAsync(session, trackId, start, end, foreground, token).ConfigureAwait(false);
            }
            catch (WebDavException ex) when (ex.Code == "AuthenticationFailed")
            {
                invalidateSession();
                throw;
            }
        };
    }
}

/// <summary>显式授权的单曲下载。仅当解析返回 null 时允许尝试下一档。</summary>
internal interface IMusicDownloadProvider : IMusicSourceProvider
{
    Task<IReadOnlyList<string>> GetDownloadOptionsAsync(CatalogSession session, string trackId, CancellationToken token);
    Task<ResolvedMediaStream?> ResolveDownloadAsync(CatalogSession session, string trackId, string quality, CancellationToken token);
    Task<WebDavResponse> OpenDownloadAsync(CatalogSession session, ResolvedMediaStream media, CancellationToken token);
}

/// <summary>媒体服务器型（全量结构化曲目枚举）。</summary>
internal interface ICatalogSourceProvider : IMusicSourceProvider
{
    IAsyncEnumerable<CatalogTrack> EnumerateAsync(CatalogSession session, CancellationToken token);
}

/// <summary>目录树/网盘型（支持目录勾选、Range 元数据探测与同目录侧车资源）。</summary>
internal interface ITreeSourceProvider : IMusicSourceProvider
{
    IAsyncEnumerable<RemoteTreeEntry> ListDirectoryAsync(CatalogSession session, string path, CancellationToken token);

    Task<WebDavResponse> OpenFileAsync(CatalogSession session, string path, long? start, long? end, bool foreground, CancellationToken token);

    string NormalizeRootPath(string path);
}

/// <summary>二期非全量入库型在线搜索/浏览/电台提供者接口。</summary>
internal interface IOnDemandSourceProvider : IMusicSourceProvider
{
    Task<IReadOnlyList<string>> SuggestAsync(CatalogSession session, string query, string kind, int limit, CancellationToken token);
    Task<OnDemandPage> SearchAsync(CatalogSession session, string query, string kind, string? cursor, int pageSize, CancellationToken token);
    Task<OnDemandPage> BrowseAsync(CatalogSession session, string? nodeId, string? cursor, int pageSize, CancellationToken token);
    Task<OnDemandCollectionResult> GetCollectionAsync(
        CatalogSession session, string kind, string collectionId, string? cursor, int pageSize, CancellationToken token);
    Task<OnDemandItem?> GetTrackAsync(CatalogSession session, string trackId, CancellationToken token);
    Task<ResolvedMediaStream> ResolveStreamAsync(
        CatalogSession session,
        string trackId,
        string? preferredQuality,
        string? extraMetaJson,
        string reason,
        CancellationToken token);
    Task<WebDavResponse> OpenResolvedMediaAsync(
        CatalogSession session,
        ResolvedMediaStream media,
        long? start,
        long? end,
        bool foreground,
        CancellationToken token);
}

/// <summary>二期独立直链解析器接口：接收曲目元数据返回可播音频流，可与搜索源或库外推荐组合。</summary>
internal interface IStreamResolverProvider : IMusicSourceProvider
{
    Task<ResolvedMediaStream?> ResolveByMetadataAsync(
        CatalogSession session,
        OnlineStreamMetadataQuery query,
        CancellationToken token);
    Task<WebDavResponse> OpenResolvedMediaAsync(
        CatalogSession session,
        ResolvedMediaStream media,
        long? start,
        long? end,
        bool foreground,
        CancellationToken token);
}

/// <summary>可选封面读取能力。</summary>
internal interface IRemoteCoverProvider
{
    Task<WebDavResponse> OpenCoverAsync(CatalogSession session, string coverId, string? trackId, CancellationToken token);
}

/// <summary>可选来源自带歌词能力。</summary>
internal interface IRemoteLyricsProvider
{
    Task<List<string>> ReadLyricsAsync(CatalogSession session, string trackId, CancellationToken token);
}
