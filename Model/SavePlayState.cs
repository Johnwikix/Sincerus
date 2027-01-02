using System;
using static WinUIMusicPlayer.Utils.ToolUtils;

namespace WinUIMusicPlayer.Model
{
    /// <summary>跨重启保留队列中的非直播临时在线曲目快照（只保存稳定曲目 ID 与元数据，不保存签名音频链接）。</summary>
    public sealed class SavedOnlineQueueItem
    {
        public long EntryId { get; set; }
        public int SourceId { get; set; }
        public string ProviderId { get; set; } = "";
        public string ExternalId { get; set; } = "";
        public string Title { get; set; } = "";
        public string Author { get; set; } = "";
        public string Album { get; set; } = "";
        public double DurationMs { get; set; }
        public string? Isrc { get; set; }
        public string? PreferredQuality { get; set; }
        public string Extension { get; set; } = "";
        public int BitRate { get; set; }
        public string CoverId { get; set; } = "";
        public string ImageHash { get; set; } = "";
        public string ExtraMetaJson { get; set; } = "";
        public bool RequiresMetadataResolution { get; set; }
        public string? SourceIdentity { get; set; }
    }

    public class SavePlayState
    {
        /// <summary>获取或设置队列存档版本；旧 JSON 默认零。</summary>
        public int SchemaVersion { get; set; }
        public Guid QueueCheckpointId { get; set; }
        /// <summary>获取或设置各出现项的固定版本。</summary>
        public int[]? QueueRequestedVersionIds { get; set; }
        /// <summary>获取或设置各出现项的来源限制。</summary>
        public int[]? QueueSourceScopes { get; set; }
        /// <summary>获取或设置来源歌单出现项。</summary>
        public int[]? QueuePlaylistEntryIds { get; set; }
        public PlayMode PlayMode { get; set; } = PlayMode.ListLoop;
        public int? LastPlayedMusicId { get; set; }
        public long[]? QueueEntryIds { get; set; }
        public long[]? QueueOrderIds { get; set; }
        public int[]? QueueMusicIds { get; set; }
        /// <summary>队列中临时在线点播条目的轻量快照（对应 QueueMusicIds == 0 的出现项）。</summary>
        public SavedOnlineQueueItem[]? QueueOnlineItems { get; set; }
        public long CurrentQueueEntryId { get; set; }
        public double Volume { get; set; } = 50;
        public string SortOrder { get; set; } = "DefaultOrder";
        public bool HasWindowBounds { get; set; } = false;
        public int WindowX { get; set; } = 0;
        public int WindowY { get; set; } = 0;
        public int WindowWidth { get; set; } = 1280;
        public int WindowHeight { get; set; } = 810;
        public bool IsMaximized { get; set; } = false;

        internal SavePlayState WithoutQueue()
        {
            var checkpoint = (SavePlayState)MemberwiseClone();
            checkpoint.CopyQueueFrom(null);
            return checkpoint;
        }

        internal void CopyQueueFrom(SavePlayState? state)
        {
            QueueRequestedVersionIds = state?.QueueRequestedVersionIds;
            QueueSourceScopes = state?.QueueSourceScopes;
            QueuePlaylistEntryIds = state?.QueuePlaylistEntryIds;
            QueueEntryIds = state?.QueueEntryIds;
            QueueOrderIds = state?.QueueOrderIds;
            QueueMusicIds = state?.QueueMusicIds;
            QueueOnlineItems = state?.QueueOnlineItems;
        }
    }
}
