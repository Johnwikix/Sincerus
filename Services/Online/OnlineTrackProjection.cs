#nullable enable
using System;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services.Online;

/// <summary>将在线浏览条目、收藏电台与库外发现候选项投影为队列可消费的临时 Music（Id = 0，不写库）。</summary>
public static class OnlineTrackProjection
{
    public const int LazyMetadataSourceSentinel = -1;

    public static Music ToEphemeralMusic(WebDavSource source, OnDemandItem item, string? preferredQuality = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ProjectItem(source, item, OnlineCoverIdentity.CaptureSource(source), preferredQuality);
    }

    // A page maps a single immutable source snapshot on the UI thread. Share its identity
    // within this batch only. A subsequent response must capture the current revision again.
    internal static Music ProjectItem(WebDavSource source, OnDemandItem item, string sourceIdentity,
        string? preferredQuality = null) =>
        ProjectMusic(source, item, CreatePayload(source, item, sourceIdentity, preferredQuality));

    internal static OnlineTrackPayload CreatePayload(WebDavSource source, OnDemandItem item, string sourceIdentity,
        string? preferredQuality = null)
    {
        ArgumentNullException.ThrowIfNull(item);

        string providerId = source.EffectiveProviderId;
        bool live = item.IsLiveStream || string.Equals(item.Kind, "radio", StringComparison.OrdinalIgnoreCase);
        return new OnlineTrackPayload(
            SourceId: source.Id,
            ProviderId: providerId,
            ExternalId: item.Id,
            CoverId: item.CoverId,
            IsLiveStream: live,
            PreferredQuality: preferredQuality ?? string.Empty,
            ExtraMetaJson: item.ExtraMetaJson,
            Codec: item.Codec,
            HomepageUrl: item.HomepageUrl,
            SourceIdentity: sourceIdentity,
            RadioSubtitle: live ? item.Subtitle : null,
            RadioTags: live && item.Tags is { Count: > 0 } ? string.Join(", ", item.Tags) : null,
            RequiresMetadataResolution: false);
    }

    internal static Music ProjectMusic(WebDavSource source, OnDemandItem item, OnlineTrackPayload payload)
    {
        string providerId = payload.ProviderId;
        string artist = !string.IsNullOrWhiteSpace(item.Artist) ? item.Artist : item.Subtitle;
        string imageHash = string.IsNullOrWhiteSpace(item.CoverId) ? "" :
            OnlineCoverIdentity.Capture(source, MusicSourceProviderRegistry.Default.TryGetDescriptor(providerId), item.CoverId);

        return new Music
        {
            Id = 0,
            SongId = 0,
            SourceId = source.Id,
            OnlineTrack = payload,
            Path = $"online://{source.Id}/{providerId}/{item.Id}",
            Title = string.IsNullOrWhiteSpace(item.Title) ? item.Id : item.Title,
            Author = artist,
            Album = item.Album,
            Isrc = Music.NormalizeIsrc(item.Isrc),
            AlbumArtist = item.AlbumArtist,
            Genre = item.Genre,
            TrackNumber = item.TrackNumber,
            DiskNumber = item.DiscNumber,
            Year = item.Year,
            Duration = payload.IsLiveStream || item.DurationMs <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(item.DurationMs),
            Extension = NormalizeExtension(item.Codec),
            BitRate = item.BitRate,
            CodecId = item.Codec,
            FolderPath = $"online://{source.Id}",
            LastLevelFolderPath = source.Name,
            ImageHash = imageHash
        };
    }

    internal static bool CanProjectStation(PinnedRadioStation station, WebDavSource? source, bool liveStreams) =>
        liveStreams && source is { Enabled: true } && source.Id == station.SourceId &&
        string.Equals(source.EffectiveProviderId, station.ProviderId, StringComparison.OrdinalIgnoreCase);

    public static Music ToEphemeralMusic(PinnedRadioStation station, WebDavSource source)
    {
        ArgumentNullException.ThrowIfNull(station);
        if (!CanProjectStation(station, source, true)) throw new ArgumentException(nameof(source));

        string providerId = station.ProviderId;
        string imageHash = MusicDatabaseService.ComputeOnlineCoverHash($"station:{station.SourceId}:{providerId}", station.CoverId);
        var payload = new OnlineTrackPayload(
            SourceId: station.SourceId,
            ProviderId: providerId,
            ExternalId: station.StationId,
            CoverId: station.CoverId,
            IsLiveStream: true,
            PreferredQuality: string.Empty,
            ExtraMetaJson: station.ExtraMetaJson,
            Codec: station.Codec,
            HomepageUrl: station.HomepageUrl,
            RadioSubtitle: station.Subtitle,
            RadioTags: station.Tags,
            SourceIdentity: OnlineCoverIdentity.CaptureSource(source),
            RequiresMetadataResolution: false);

        return new Music
        {
            Id = 0,
            SongId = 0,
            SourceId = station.SourceId,
            OnlineTrack = payload,
            Path = $"online://{station.SourceId}/{providerId}/{station.StationId}",
            Title = string.IsNullOrWhiteSpace(station.Name) ? station.StationId : station.Name,
            Author = station.Subtitle,
            Album = station.Tags,
            Duration = TimeSpan.Zero,
            Extension = NormalizeExtension(station.Codec),
            BitRate = station.BitRate,
            CodecId = station.Codec,
            IsFavorite = true,
            FolderPath = $"online://{station.SourceId}",
            LastLevelFolderPath = station.Subtitle,
            ImageHash = imageHash
        };
    }

    /// <summary>创建延迟解析的库外发现卡片曲目：展示时不触发插件网络请求，仅点击播放时实时解析直链。</summary>
    public static Music ToLazyDiscoveryMusic(string title, string artist, string album = "")
    {
        string safeTitle = (title ?? string.Empty).Trim();
        string safeArtist = (artist ?? string.Empty).Trim();
        string externalKey = string.Concat(safeArtist.ToLowerInvariant(), "|", safeTitle.ToLowerInvariant());
        var payload = new OnlineTrackPayload(
            SourceId: LazyMetadataSourceSentinel,
            ProviderId: "discovery:lazy",
            ExternalId: externalKey,
            CoverId: string.Empty,
            IsLiveStream: false,
            RequiresMetadataResolution: true);

        return new Music
        {
            Id = 0,
            SongId = 0,
            SourceId = LazyMetadataSourceSentinel,
            OnlineTrack = payload,
            Path = $"online://discovery/{Uri.EscapeDataString(externalKey)}",
            Title = safeTitle,
            Author = safeArtist,
            Album = (album ?? string.Empty).Trim(),
            Duration = TimeSpan.Zero
        };
    }

    private static string NormalizeExtension(string? codecOrExt)
    {
        if (string.IsNullOrWhiteSpace(codecOrExt)) return string.Empty;
        string lower = codecOrExt.Trim().TrimStart('.').ToLowerInvariant();
        if (lower.Contains("flac", StringComparison.Ordinal)) return "flac";
        if (lower.Contains("aac", StringComparison.Ordinal) || lower.Contains("mp4", StringComparison.Ordinal)) return "m4a";
        if (lower.Contains("opus", StringComparison.Ordinal)) return "opus";
        if (lower.Contains("ogg", StringComparison.Ordinal) || lower.Contains("vorbis", StringComparison.Ordinal)) return "ogg";
        if (lower.Contains("mp3", StringComparison.Ordinal) || lower.Contains("mpeg", StringComparison.Ordinal)) return "mp3";
        if (lower.Contains("wav", StringComparison.Ordinal)) return "wav";
        return lower.Length <= 8 ? lower : string.Empty;
    }
}
