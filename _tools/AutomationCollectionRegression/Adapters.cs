using System.Text.Json.Serialization;
using WinUIMusicPlayer.Services.Automation;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PlaylistResult))]
internal partial class RegressionJson : JsonSerializerContext;

namespace WinUIMusicPlayer.Services.Automation
{
    internal static class Wire { internal const int MaxBytes = 4 * 1024 * 1024; }
}

namespace WinUIMusicPlayer.Model
{
    public enum PlaylistCreationOrigin { Local, FeiNiu, Jellyfin, Navidrome, M3u8 }
    public enum RemoteSourceKind { WebDav, Jellyfin, Navidrome, FeiNiu }

    public class PlayListMusicItem
    {
        public Music Music { get; set; } = null!;
        public bool IsUnavailable { get; set; }
        internal PlayListMusic? M3u8Relation { get; set; }
    }

    public class Music
    {
        public int Id { get; set; }
        public string Author { get; set; } = "";
        public string Title { get; set; } = "";
        public TimeSpan Duration { get; set; }
        public string Path { get; set; } = "";
        public string CuePath { get; set; } = "";
        public int CueTrackNo { get; set; }
        public bool IsCueTrack => CueTrackNo > 0;
        public bool CueMappingActive { get; set; }
        public bool IsCueContainer { get; set; }
        public bool IsDetached { get; set; }
        public bool IsMissing { get; set; }
        public long StartSample { get; set; }
        public long EndSample { get; set; }
        public int SampleRate { get; set; }
    }
}
