using AnimatedWin2dControls.Messages;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SQLite;
using System;
using System.Windows.Input;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer.Model
{
    /// <summary>二期非全量入库在线曲目或直播电台的运行时载荷；仅随临时 Music 对象在内存流转，不写入 SQLite。</summary>
    public sealed record OnlineTrackPayload(
        int SourceId,
        string ProviderId,
        string ExternalId,
        string CoverId = "",
        bool IsLiveStream = false,
        string PreferredQuality = "",
        string ExtraMetaJson = "",
        string Codec = "",
        string HomepageUrl = "",
        bool RequiresMetadataResolution = false,
        string? RadioSubtitle = null,
        string? RadioTags = null,
        string? SourceIdentity = null)
    {
        public string IdentityKey =>
            RequiresMetadataResolution && string.IsNullOrEmpty(ExternalId)
                ? $"meta:{ProviderId}:{SourceId}"
                : $"online:{SourceId}:{ProviderId}:{ExternalId}";
    }

    public partial class Music : ObservableObject
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }
        /// <summary>获取或设置所属歌曲；文件版本身份仍使用 Id。</summary>
        [Indexed(Name = "IX_Music_SongId")] public int SongId { get; set; }
        /// <summary>获取或设置标签并发修订。</summary>
        public long MetadataRevision { get; set; }
        /// <summary>获取或设置实际编码标识；未知时为空。</summary>
        public string CodecId { get; set => SetProperty(ref field, value); } = "";
        /// <summary>获取或设置编码类别：0 未知、1 无损、2 有损。</summary>
        public int EncodingKind { get; set => SetProperty(ref field, value); }
        /// <summary>本地文件探测和当前播放会话各自确认，切歌仅清除会话证据。</summary>
        [Ignore, System.Text.Json.Serialization.JsonIgnore]
        public bool IsMqa => FileMqa || PlaybackMqa;

        internal bool FileMqa
        {
            get;
            set
            {
                if (field == value) return;
                field = value;
                if (!PlaybackMqa) OnPropertyChanged(nameof(IsMqa));
            }
        }

        internal bool PlaybackMqa
        {
            get;
            set
            {
                if (field == value) return;
                field = value;
                if (!FileMqa) OnPropertyChanged(nameof(IsMqa));
            }
        }
        /// <summary>标题取自文件名时为 true，旧库没有记录来源时为空。</summary>
        public bool? TitleFromFileName { get; set; }
        /// <summary>获取或设置确认缺失状态；保留用户资料。</summary>
        public bool IsMissing { get; set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(IsPlayable)); } }
        /// <summary>获取或设置已从库解绑但为恢复保留的状态。</summary>
        public bool IsDetached { get; set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(IsPlayable)); } }
        public int? CueSheetId { get; set; }
        public string CuePath
        {
            get;
            set
            {
                if (field != value) _cueLocatorKey = null;
                field = value;
            }
        } = "";
        public int CueTrackNo { get; set; }
        public long StartSample { get; set; }
        public long EndSample { get; set; }
        public bool CueMappingActive { get; set; }
        /// <summary>Original CUE title used to reconcile identity after edits and renumbering.</summary>
        public string CueSourceTitle { get; set; } = "";
        public bool CueReusedWhole { get; set; }
        public bool IsCueContainer { get; set; }
        [Ignore] public bool IsCueTrack => CueTrackNo > 0;
        /// <summary>获取或设置共享歌曲的手动首选投影。</summary>
        [Ignore] public int? SongPreferredMusicId { get; set; }
        /// <summary>获取或设置是否使用独立版本歌词。</summary>
        [Ignore] public bool HasVersionLyrics { get; set; }
        public int SourceId { get; set; }
        [Ignore] public bool IsRemote => SourceId != 0;
        /// <summary>临时在线点播曲目或直播电台的运行时载荷；仅用于 Id=0 的未入库在线条目。</summary>
        [Ignore, System.Text.Json.Serialization.JsonIgnore]
        public OnlineTrackPayload? OnlineTrack { get; init; }
        [Ignore, System.Text.Json.Serialization.JsonIgnore]
        public bool IsEphemeralOnline => Id <= 0 && OnlineTrack is not null;
        [Ignore, System.Text.Json.Serialization.JsonIgnore]
        public bool IsLiveStream => OnlineTrack?.IsLiveStream == true;
        /// <summary>当前版本的完整网络音频已提交到缓存目录；不持久化此文件系统状态。</summary>
        [Ignore] public bool IsRemoteCached
        {
            get;
            set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(IsPlayable)); }
        }
        /// <summary>WebDAV 来源最近一次连通性检查失败；仅运行时状态，不写入数据库。</summary>
        [Ignore]
        public bool IsRemoteOffline
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value)) OnPropertyChanged(nameof(IsPlayable));
            }
        }
        /// <summary>供自动切歌和传输控制使用的最近状态；手动播放仍须进入服务重新探活。</summary>
        [Ignore] internal bool IsSourceDisabled
        {
            get;
            set { if (SetProperty(ref field, value)) OnPropertyChanged(nameof(IsPlayable)); }
        }
        [Ignore] public bool IsPlayable => !IsDetached && !IsSourceDisabled && (IsRemoteCached || !IsMissing && !IsRemoteOffline);
        [Ignore] public bool CanEditFile => !IsRemote && !IsCueTrack && !IsCueContainer;
        public string Path
        {
            get;
            set
            {
                if (field == value) return;
                _localLocatorKey = _cueLocatorKey = null;
                FileMqa = false;
                SetProperty(ref field, value);
            }
        } = string.Empty;

        private string? _localLocatorKey;
        private string? _cueLocatorKey;

        // These values index locators in SQLite BINARY order, using the same invariant casing as M3U8 matching.
        [System.Text.Json.Serialization.JsonIgnore]
        public string? LocalLocatorKey
        {
            get => SourceId == 0 ? _localLocatorKey ??= GetLocalLocatorKey(Path) : null;
            set => _localLocatorKey = value;
        }

        [System.Text.Json.Serialization.JsonIgnore]
        public string? CueLocatorKey
        {
            get => SourceId == 0 && !string.IsNullOrEmpty(CuePath)
                ? _cueLocatorKey ??= GetLocalLocatorKey(CuePath, LocalLocatorKey is { } audio ? System.IO.Path.GetDirectoryName(audio) : null)
                : null;
            set => _cueLocatorKey = value;
        }

        internal static string? GetLocalLocatorKey(string? path, string? directory = null) =>
            LocalMusicLocator.GetKey(path, directory);

        public string Title { get; set => SetProperty(ref field, value); } = string.Empty;
        public string Author { get; set => SetProperty(ref field, value); } = string.Empty;
        public TimeSpan Duration { get; set => SetProperty(ref field, value); }
        public string Album { get; set => SetProperty(ref field, value); } = string.Empty;

        /// <summary>获取或设置专辑艺术家；未提供时为空。</summary>
        public string AlbumArtist { get; set => SetProperty(ref field, value ?? string.Empty); } = string.Empty;
        /// <summary>获取或设置流派；未提供时为空。</summary>
        public string Genre { get; set => SetProperty(ref field, value ?? string.Empty); } = string.Empty;
        /// <summary>获取或设置作曲者；未提供时为空。</summary>
        public string Composer { get; set => SetProperty(ref field, value ?? string.Empty); } = string.Empty;
        /// <summary>获取或设置作词者；未提供时为空。</summary>
        public string Lyricist { get; set => SetProperty(ref field, value ?? string.Empty); } = string.Empty;
        /// <summary>获取或设置指挥；未提供时为空。</summary>
        public string Conductor { get; set => SetProperty(ref field, value ?? string.Empty); } = string.Empty;
        /// <summary>获取或设置目录编号；未提供时为空。</summary>
        public string CatalogNumber { get; set => SetProperty(ref field, value ?? string.Empty); } = string.Empty;
        /// <summary>获取或设置附加标签是否已读取；区分未补读与文件确实没有标签。</summary>
        public bool AdditionalMetadataRead { get; set; }

        public string FolderPath { get; set; } = string.Empty;
        public string LastLevelFolderPath { get; set => SetProperty(ref field, value); } = string.Empty;
        public string Extension { get; set => SetProperty(ref field, value); } = string.Empty;
        public int Order { get; set => SetProperty(ref field, value); } = 0;
        public int BitDepth { get; set => SetProperty(ref field, value); } = 0;
        public int BitRate { get; set => SetProperty(ref field, value); } = 0;
        public int SampleRate { get; set => SetProperty(ref field, value); }
        public int Channel { get; set => SetProperty(ref field, value); } = 0;
        public int Year { get; set => SetProperty(ref field, value); } = 0;
        public bool IsFavorite { get; set => SetProperty(ref field, value); } = false;

        // A failed projection is not evidence that an online song is absent from favorites.
        [Ignore]
        public bool IsFavoriteUnknown
        {
            get;
            internal set
            {
                if (SetProperty(ref field, value))
                    OnPropertyChanged(nameof(IsFavorite)); // Existing tray and compiled glyph bindings watch this property.
            }
        }
        /// <summary>仅显式废弃的文件禁止按路径自动恢复。不用于网络或设备暂时离线。</summary>
        public bool IsRetired { get; set; }

        /// <summary>规范化的录音标识。旧库在下次读取标签时按需补充。</summary>
        public string? Isrc { get; set; }

        internal static string? NormalizeIsrc(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var text = value.AsSpan().Trim();
            Span<char> code = stackalloc char[12];
            int length = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (text.Length == 15 && i is 2 or 6 or 9 && c == '-') continue;
                if (length == code.Length || !(length < 2 ? char.IsAsciiLetter(c) :
                    length < 5 ? char.IsAsciiLetterOrDigit(c) : char.IsAsciiDigit(c))) return null;
                code[length++] = char.ToUpperInvariant(c);
            }
            return length == code.Length ? new string(code) : null;
        }

        public int TrackNumber { get; set => SetProperty(ref field, value); } = 0;
        public int DiskNumber { get; set => SetProperty(ref field, value); } = 0;
        public int LyricsOffsetMs
        {
            get;
            set
            {
                if (SetProperty(ref field, value))
                {
                    MusicCommands.OnLyricsOffsetChanged(this, value);
                }
            }
        } = 0;
        public int PlayCount { get; set; } = 0;
        public bool IsLrcSearched { get; set; } = false;
        public bool IsKrcSearched { get; set; } = false;
        // 外部文件一次性播放携带的内嵌歌词（不入库，仅内存使用；入库曲目的歌词走 MusicLyrics 表）。
        [Ignore]
        public string? EmbeddedLyrics { get; set; }
        [Ignore]
        public int IsExistOnDevice { get; set => SetProperty(ref field, value); } = 0;
        /// <summary>艺术家卡片仅拆分显示名称，设备状态仍绑定原始曲库歌曲。</summary>
        [Ignore]
        [System.Text.Json.Serialization.JsonIgnore]
        public Music? ArtistTileSource { get; set => SetProperty(ref field, value); }
        public long CoverAudioWriteTicks { get; set => SetProperty(ref field, value); }
        public string CoverSourceStamp { get; set => SetProperty(ref field, value); } = "";
        [Ignore] public string LocalTrackKey => IsEphemeralOnline
            ? OnlineTrack!.IdentityKey
            : IsCueTrack ? CuePath + "|" + CueTrackNo.ToString(System.Globalization.CultureInfo.InvariantCulture) : Path;
        [Ignore] public bool IsLocal => !IsRemote;
        public string ImageHash { get; set => SetProperty(ref field, value); } = string.Empty;
        /// <summary>获取或设置本版本的数据库封面原件，不随可重建缓存清理。</summary>
        public string CoverOverridePath { get; set => SetProperty(ref field, value); } = "";
        public DateTime CreateTime { get; set => SetProperty(ref field, value); }
        public DateTime UpdateTime
        {
            get;
            set
            {
                if (field != value) FileMqa = false;
                SetProperty(ref field, value);
            }
        }

        internal bool MatchesLibraryRow(Music row) =>
            SongId == row.SongId && MetadataRevision == row.MetadataRevision && SourceId == row.SourceId &&
            IsMissing == row.IsMissing && IsDetached == row.IsDetached && HasVersionLyrics == row.HasVersionLyrics &&
            SongPreferredMusicId == row.SongPreferredMusicId && IsFavorite == row.IsFavorite && Order == row.Order &&
            Path == row.Path && Title == row.Title && TitleFromFileName == row.TitleFromFileName &&
            Isrc == row.Isrc && Author == row.Author && Album == row.Album && Duration == row.Duration && FolderPath == row.FolderPath &&
            LastLevelFolderPath == row.LastLevelFolderPath && Extension == row.Extension &&
            BitDepth == row.BitDepth && BitRate == row.BitRate && SampleRate == row.SampleRate && Channel == row.Channel &&
            TrackNumber == row.TrackNumber && DiskNumber == row.DiskNumber && Year == row.Year &&
            CreateTime == row.CreateTime && UpdateTime == row.UpdateTime && CodecId == row.CodecId && EncodingKind == row.EncodingKind &&
            ImageHash == row.ImageHash && CoverOverridePath == row.CoverOverridePath && CoverSourceStamp == row.CoverSourceStamp && CoverAudioWriteTicks == row.CoverAudioWriteTicks && LyricsOffsetMs == row.LyricsOffsetMs &&
            CueSheetId == row.CueSheetId && CuePath == row.CuePath && CueTrackNo == row.CueTrackNo &&
            StartSample == row.StartSample && EndSample == row.EndSample && IsCueContainer == row.IsCueContainer &&
            CueMappingActive == row.CueMappingActive && CueSourceTitle == row.CueSourceTitle && CueReusedWhole == row.CueReusedWhole &&
            AdditionalMetadataRead == row.AdditionalMetadataRead &&
            AdditionalMusicMetadata.From(this) == AdditionalMusicMetadata.From(row);

        [Ignore] public ICommand PlayCommand => MusicCommands.PlayCommand;
        [Ignore] public ICommand UpdateFavouriteCommand => MusicCommands.UpdateFavouriteCommand;
        /// <summary>插入当前播放队列，不写入个人歌单。</summary>
        [Ignore] public ICommand AddMusicToCurrentPlayListCommand => MusicCommands.AddToPlayListCommand;
        [Ignore] public ICommand OpenSourceCommand => MusicCommands.OpenSourceCommand;
    }
}
