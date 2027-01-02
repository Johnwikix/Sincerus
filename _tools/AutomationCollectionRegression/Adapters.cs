using System.Text.Json.Serialization;
using WinUIMusicPlayer.Services.Automation;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OnlineBaseline))]
internal partial class RegressionJson : JsonSerializerContext;

internal sealed record OnlineBaseline(PlaylistResult Playlists, PlaylistResult Details, FavoritesResult Favorites,
    VersionsResult Versions, VersionsResult Members);

namespace WinUIMusicPlayer.Services.Automation
{
    internal sealed record Query(string Command, PlaylistCommand? Playlist = null, FavoritesCommand? Favorites = null,
        VersionsCommand? Versions = null, bool CollectionMetadata = false);
    internal sealed record Reply(string Code, PlaylistResult? Playlist = null, FavoritesResult? Favorites = null,
        VersionsResult? Versions = null, string? Revision = null);
    internal sealed record ReadPolicy(long WriteUntil);
    internal sealed record Registration(int Access, ReadPolicy Policy);
    internal static class Wire { internal const int MaxBytes = 4 * 1024 * 1024; }
}

namespace WinUIMusicPlayer.Model
{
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
