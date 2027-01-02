#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services;

/// <summary>只为可定位的在线单曲查找本地录音。收藏的 SongId 用于缩小范围，不能直接授权替换录音。</summary>
internal sealed class LocalRecordingResolver(MusicActionProjection projection, AppViewModel state,
    WebDavLibraryService library) : ILocalRecordingResolver
{
    public long LibraryVersion => state.State.Library.Version;

    private static bool HasEvidence(Music music) =>
        music.IsEphemeralOnline && !music.IsDetached && !music.IsSourceDisabled && !music.IsMissing && !music.IsRetired &&
        music.OnlineTrack is { IsLiveStream: false, RequiresMetadataResolution: false } &&
        (music.Isrc != null || music.TitleFromFileName != true && music.Duration > TimeSpan.Zero &&
            !string.IsNullOrWhiteSpace(music.Album) && !string.IsNullOrWhiteSpace(music.Author));

    public bool CanPrefer(Music music)
    {
        if (!HasEvidence(music)) return false;
        var online = music.OnlineTrack!;
        string? quality = string.IsNullOrWhiteSpace(online.PreferredQuality)
            ? library.GetPreferredOnlineQuality?.Invoke() ?? state.State.Preferences.OnlinePlaybackQuality
            : online.PreferredQuality;
        return string.IsNullOrWhiteSpace(quality) || quality.Equals(OnlineAudioQuality.Auto, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<List<Music>?> FindAsync(Music music, bool forPlayback, CancellationToken token)
    {
        if (!HasEvidence(music)) return null;

        // Visible rows share the existing batch. A queue item may never have been realized.
        // Revalidate the source and split/merge state at playback, independently of any old badge.
        if (!forPlayback && music.IsFavoriteUnknown) await projection.PendingRead.WaitAsync(token);
        var targets = await projection.CaptureAsync(new[] { music }, false, token);
        var target = targets[0];
        if (target.Online?.Kind != "track" || target.Stamp == null) return null;
        if (forPlayback || !projection.TryGet(target, out var identity))
            identity = (await projection.ResolveAsync(targets, token))[0];
        token.ThrowIfCancellationRequested();
        if (identity is not { SongId: > 0, Reason: "" } || !MusicRelationWrite.IsCandidate(identity)) return null;
        return LocalRecordingMatch.Select(music, identity.SongId, state.FindVersions(identity.SongId), forPlayback);
    }
}
