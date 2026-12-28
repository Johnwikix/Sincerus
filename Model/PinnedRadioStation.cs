using System.Diagnostics.CodeAnalysis;
using SQLite;

namespace WinUIMusicPlayer.Model;

/// <summary>用户收藏的在线直播电台频道；独立存储，绝不污染 Music/Song 曲库表。</summary>
[Table("PinnedRadioStation")]
[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)]
public sealed class PinnedRadioStation
{
    [PrimaryKey, AutoIncrement] public int Id { get; set; }
    [Indexed] public int SourceId { get; set; }
    public string ProviderId { get; set; } = "";
    public string StationId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Tags { get; set; } = "";
    public string CoverId { get; set; } = "";
    public string Codec { get; set; } = "";
    public int BitRate { get; set; }
    public string HomepageUrl { get; set; } = "";
    public string ExtraMetaJson { get; set; } = "";
    public int SortOrder { get; set; }
    public long PinnedAtUtcTicks { get; set; }
}
