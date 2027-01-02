using SQLite;

namespace WinUIMusicPlayer.Model;

public enum PlaylistCreationOrigin { Local, FeiNiu, Jellyfin, Navidrome, M3u8, RemotePlugin }

public sealed class PlayList
{
    [PrimaryKey, AutoIncrement] public int Id { get; set; }
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    public PlaylistCreationOrigin CreationOrigin { get; set; }
    public string OriginProviderId { get; set; } = "";
    [Ignore] public int SongCount { get; set; }
    [Ignore] public Music? CoverMusic { get; set; }
}
