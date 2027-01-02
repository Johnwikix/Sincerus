#nullable enable
using System;
using System.Collections.Generic;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

internal static class LocalRecordingMatch
{
    // The indexed lookup and the final per-file check use the same millisecond precision.
    internal static bool DurationConflict(long requestedMs, long localTicks) =>
        requestedMs > 0 && localTicks > 0 &&
        Math.Abs(requestedMs - localTicks / TimeSpan.TicksPerMillisecond) > 2000;

    internal static List<Music>? Select(Music request, int songId, IReadOnlyList<Music> versions, bool forPlayback)
    {
        if (songId <= 0 || versions.Count == 0) return null;
        long duration = request.Duration.Ticks / TimeSpan.TicksPerMillisecond;
        string? code = Music.NormalizeIsrc(request.Isrc);
        string? bucket = null, foundCode = null;
        HashSet<string>? credits = null;
        List<Music>? matches = null;
        int? preferred = null;
        bool strong = false, ambiguous = false;
        foreach (var local in versions)
        {
            if (local.SongId != songId || local.Id <= 0 || !local.IsPlayable || local.IsMissing || local.IsRetired) continue;
            preferred ??= local.SongPreferredMusicId;
            if (local.IsRemote || local.IsCueTrack || local.IsCueContainer || string.IsNullOrWhiteSpace(local.Path) ||
                DurationConflict(duration, local.Duration.Ticks)) continue;

            string? localCode = Music.NormalizeIsrc(local.Isrc);
            if (code != null && code == localCode)
            {
                if (!strong) matches?.Clear();
                strong = true;
            }
            else
            {
                if (strong || local.TitleFromFileName == true || local.Duration <= TimeSpan.Zero || duration <= 0) continue;
                bucket ??= SongVersionPolicy.GetBucketKey(request.Title, request.Album);
                if (bucket == null || bucket != SongVersionPolicy.GetBucketKey(local.Title, local.Album)) continue;
                credits ??= SongVersionPolicy.ArtistCredits(request.Author);
                if (credits.Count == 0 || !credits.SetEquals(SongVersionPolicy.ArtistCredits(local.Author))) continue;
                // An unlabelled file cannot break a tie between two known recordings in a merged song.
                if (localCode != null && (code != null || foundCode != null && foundCode != localCode))
                    ambiguous = true;
                foundCode ??= localCode;
            }
            (matches ??= []).Add(local);
        }
        if (matches == null || !strong && ambiguous) return null;
        if (matches.Count > 1) matches = SongVersionPolicy.Order(matches, preferred, forPlayback: true);
        if (forPlayback && preferred is > 0 && matches[0].Id != preferred) return null;
        return matches;
    }
}
