namespace WinUIMusicPlayer.Model;

/// <summary>按数组顺序检索。外部来源仅在当前清单与用户确认的内容相同时启用。</summary>
public sealed record OnlineLyricsPreference(string Id, bool Enabled, string? ManifestHash = null);
