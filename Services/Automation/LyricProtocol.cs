using System;
using System.IO;
using System.Linq;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record LyricCommand(string Command, int? MusicId = null, string? Target = null, string? View = null,
    int? SourceId = null, int? Limit = null, string? Cursor = null, int? Ms = null, string? Scope = null,
    string? Layout = null, string? Output = null, bool Overwrite = false, string? Input = null, string? Track = null,
    string? Intent = null, string? Language = null, bool WriteFile = false, bool Apply = false,
    string? PlanHash = null, string? PlanToken = null)
{
    internal bool Edit => Command is "lyrics import" or "lyrics offset" or "lyrics romanize";
    internal bool Scan => Command == "lyrics mismatched";

    internal LyricCommand Normalize() => this with
    {
        Target = Target == null ? null : LyricTasks.Canonical(Target),
        Scope = Command == "lyrics offset" ? Scope ?? "all" : Scope,
        Track = Command == "lyrics import" ? Track ?? "original" : Track,
        Intent = Command == "lyrics import" ? Intent ?? "fill" : Intent,
        Layout = Command == "lyrics export-lrc" ? Layout ?? "original" : Layout,
        Language = LyricActions.Language(Language)?.ToString().ToLowerInvariant()
    };

    internal void Validate(string? requestId)
    {
        bool import = Command == "lyrics import";
        bool export = Command == "lyrics export-lrc";
        bool offset = Command == "lyrics offset";
        if (!LyricActions.Descriptions.Any(d => d.Command == Command) ||
            Scan != (MusicId == null) || MusicId <= 0 ||
            !Scan && (SourceId != null || Limit != null || Cursor != null) ||
            SourceId < 0 || Limit is < 1 or > 200 || Cursor is { Length: 0 or > 4096 } ||
            Target != null && (Command is not ("lyrics get" or "lyrics validate" or "lyrics export-lrc" or "lyrics offset") &&
                !(import && Track == "translation") || string.IsNullOrWhiteSpace(Target) ||
                Target.Length > 64 || Target != Target.Trim() || Target.Any(c => char.IsControl(c) || c is '/' or '\\' or ':')) ||
            View != null && (Command != "lyrics get" || View is not ("composed" or "original")) ||
            offset != (Ms != null) || Ms is 0 or < -604800000 or > 604800000 ||
            Scope != null && (!offset || Scope is not ("all" or "original" or "translation" or "pronunciation")) ||
            Layout != null && (!export || Layout is not ("original" or "bilingual" or "separate")) ||
            Output != null && (!export || !ValidFile(Output, false)) || Overwrite && Output == null ||
            import != (Input != null) || Input != null && !ValidFile(Input, true) ||
            Track != null && (!import || Track is not ("original" or "translation" or "pronunciation")) ||
            Track == "translation" && Target == null ||
            Intent != null && (!import || Intent is not ("fill" or "correct")) ||
            Language != null && (Command != "lyrics romanize" || LyricActions.Language(Language) == null) ||
            WriteFile && !Edit || requestId != null && (!BatchCommand.ValidId(requestId) || !Apply && Output == null) ||
            (Apply ? !Edit || requestId == null || PlanHash is not { Length: 64 } ||
                PlanHash.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0 ||
                PlanToken is not { Length: > 0 and <= 2048 } : PlanHash != null || PlanToken != null))
            throw new InvalidDataException("invalid_arguments");
    }

    private static bool ValidFile(string path, bool input) =>
        path.Length is > 0 and <= 32767 && !path.Any(char.IsControl) && Path.IsPathFullyQualified(path) &&
        !path.Split('\\', '/').Contains("..") && path.IndexOf(':', 2) < 0 &&
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".lrc" => true,
            ".ttml" or ".krc" or ".qrc" => input,
            _ => false
        };
}

internal sealed record LyricSourceInfo(string Source, string State, bool Selected, string Reason,
    bool Manual, bool Changed, int SharedVersions, string? Format = null);
internal sealed record LyricTranslationInfo(string Language, string Source, bool Valid, bool Manual, bool Suppressed);
internal sealed record LyricIssue(string Kind, string Severity, int? Line = null,
    double? StartMs = null, double? EndMs = null, string? Track = null);
internal sealed record LyricMismatch(int MusicId, string Confidence, string[] Evidence);
internal sealed record LyricOutput(string Track, string? Content = null, string? OutputPath = null,
    long? WrittenBytes = null, string? Digest = null);
internal sealed record LyricResult(string State, int? MusicId = null, string? Resolution = null, string[]? MissingSources = null,
    string? Source = null, string? OwnerKind = null, int? OwnerId = null, long? Revision = null,
    string? Format = null, string? OriginalHash = null, string? SourceHash = null,
    int? SharedVersions = null, string[]? Languages = null, LyricSourceInfo[]? Sources = null,
    LyricTranslationInfo[]? Translations = null, ParsedLyricLine[]? Lines = null, LyricIssue[]? Issues = null,
    LyricMismatch[]? Items = null, string? Cursor = null, LyricOutput[]? Outputs = null,
    string[]? MissingTracks = null, bool? WordTimingLost = null, int? OutOfBounds = null,
    string[]? AffectedTracks = null, string? Storage = null, string? PlanHash = null,
    string? PlanToken = null, long? ExpiresAt = null, string? BatchId = null, string? Language = null, double? DurationMs = null);

internal static partial class LyricActions
{
    internal static readonly CommandDescription[] Descriptions =
    [
        new("lyrics get", Execution.Library, Access: 2),
        new("lyrics sources", Execution.Library),
        new("lyrics translations", Execution.Library),
        new("lyrics validate", Execution.Library),
        new("lyrics mismatched", Execution.Library),
        new("lyrics offset", Execution.Library, Access: 3, Mutates: true),
        new("lyrics export-lrc", Execution.Library, Access: 2),
        new("lyrics import", Execution.Library, Access: 3, Mutates: true),
        new("lyrics romanize", Execution.Library, Access: 2)
    ];

    internal static CommandDescription Describe(Query query, CommandDescription description)
    {
        var command = query.Lyric!;
        bool writes = command.Apply || command.Output != null;
        return description with
        {
            Access = writes || command.WriteFile ? 3 : description.Access,
            RequiredTier = command.Output != null || command.WriteFile ? 3 : description.MinTier,
            Mutates = writes
        };
    }

    internal static LyricsLanguage? Language(string? name) => name?.ToLowerInvariant() switch
    {
        "mandarin" or "zh" or "zh-cn" or "cmn" => LyricsLanguage.Mandarin,
        "cantonese" or "yue" => LyricsLanguage.Cantonese,
        "japanese" or "ja" => LyricsLanguage.Japanese,
        "korean" or "ko" => LyricsLanguage.Korean,
        _ => null
    };
}
