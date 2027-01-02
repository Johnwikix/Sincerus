#nullable enable
using System.Collections.Generic;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.State;

namespace WinUIMusicPlayer.Services;

public sealed partial class PlaybackStatePersistence
{
    partial void IsPersistableEphemeralSelection(Music music, ref bool persistable)
    {
        persistable = music.Id == 0 && music.OnlineTrack is { IsLiveStream: false } online &&
            (!string.IsNullOrWhiteSpace(online.ExternalId) || online.RequiresMetadataResolution);
    }

    partial void CaptureOnlineQueueItems(PlaybackQueueState queue, long[] entryIds, ref SavedOnlineQueueItem[]? items)
    {
        var sequential = queue.Sequential;
        if (sequential.Count != entryIds.Length) return;
        List<SavedOnlineQueueItem>? captured = null;
        for (int i = 0; i < sequential.Count; i++)
        {
            var music = sequential[i];
            if (music.Id != 0 || music.OnlineTrack is not { IsLiveStream: false } online) continue;
            if (string.IsNullOrWhiteSpace(online.ExternalId) && !online.RequiresMetadataResolution) continue;
            (captured ??= []).Add(new SavedOnlineQueueItem
            {
                EntryId = entryIds[i],
                SourceId = online.SourceId,
                ProviderId = online.ProviderId,
                ExternalId = online.ExternalId,
                Title = music.Title,
                Author = music.Author,
                Album = music.Album,
                DurationMs = music.Duration.TotalMilliseconds,
                Isrc = music.Isrc,
                PreferredQuality = online.PreferredQuality,
                Extension = music.Extension,
                BitRate = music.BitRate,
                CoverId = online.CoverId,
                ImageHash = music.ImageHash,
                ExtraMetaJson = online.ExtraMetaJson,
                RequiresMetadataResolution = online.RequiresMetadataResolution,
                SourceIdentity = online.SourceIdentity
            });
        }
        items = captured?.ToArray();
    }
}
