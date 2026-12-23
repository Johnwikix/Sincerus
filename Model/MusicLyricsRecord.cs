using SQLite;

namespace WinUIMusicPlayer.Model;

[Table("MusicLyricsV2")]
public sealed class MusicLyricsRecord
{
    [PrimaryKey] public int MusicId { get; set; }
    public string Lyrics { get; set; } = "";
    public LyricsFormat LyricsFormat { get; set; }
    public string? TranslatedLyrics { get; set; }
    public string? PronunciationLyrics { get; set; }
    public string SourceKind { get; set; } = "";
    public string SourceKey { get; set; } = "";
    public long Revision { get; set; } = 1;
    public int SchemaVersion { get; set; } = 2;
    public string MigratedFromHash { get; set; } = "";
    public string Diagnostic { get; set; } = "";

    public LyricsSnapshot Snapshot() => new(new(new(Lyrics, LyricsFormat), TranslatedLyrics, PronunciationLyrics), Revision, SourceKind, SourceKey, Diagnostic);
}

[Table("LyricsSearchState")]
public sealed class LyricsSearchStateRecord
{
    [PrimaryKey] public string Key { get; set; } = "";
    [Indexed] public int MusicId { get; set; }
    public string Channel { get; set; } = "";
    public string QueryHash { get; set; } = "";
    public string Status { get; set; } = "";
}

public sealed class AutomaticLyricsRecord
{
    public int MusicId { get; set; }
    public string SourceKind { get; set; } = "";
    public string TrackPath { get; set; } = "";
    public int SourceRevision { get; set; }
    public long Revision { get; set; }
    public string Lyrics { get; set; } = "";
    public LyricsFormat LyricsFormat { get; set; }
    public string? TranslatedLyrics { get; set; }
    public string? PronunciationLyrics { get; set; }

    public LyricsDocument? ReadDocument() => Lyrics.Length == 0 ? null : new(new(Lyrics, LyricsFormat), TranslatedLyrics, PronunciationLyrics);
}

/// <summary>持久化且按原词绑定与语言隔离的一等译文记录（不含一次性 LLM 缓存）。</summary>
public sealed class LyricsTranslationRecord
{
    public int MusicId { get; set; }
    public string LanguageKey { get; set; } = "";
    public string OriginalBindingKey { get; set; } = "";
    public string OriginalSource { get; set; } = "";
    public string OriginalOwnerKind { get; set; } = "";
    public int OriginalOwnerId { get; set; }
    public long OriginalRevision { get; set; }
    public string OriginalHash { get; set; } = "";
    public string SourceHash { get; set; } = "";
    public string LocatorHash { get; set; } = "";
    public string? TranslationLrc { get; set; }
    public string StorageKind { get; set; } = "database";
    public string? TranslationPathHash { get; set; }
    public string? TranslationFileHash { get; set; }
    public string Provenance { get; set; } = "Automation";
    public int Override { get; set; }
    public int Suppressed { get; set; }
    public long Revision { get; set; } = 1;
}

/// <summary>可恢复迁移冲突或异常来源记录的非权威保留表行。</summary>
public sealed class LyricsMigrationConflictRecord
{
    [PrimaryKey, AutoIncrement] public int Id { get; set; }
    public string SourceTable { get; set; } = "";
    public int MusicId { get; set; }
    public string? LanguageKey { get; set; }
    public string Reason { get; set; } = "";
    public string? SourceJson { get; set; }
    public string? Content { get; set; }
    public long CreatedUtc { get; set; }
}
