using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record BatchCommand(string Action, string Id, string? PlanHash = null, string? RequestId = null,
    long? Version = null, int Frame = 0, int Frames = 1, int ChunkSize = 16, string Mode = "chunked",
    string OnConflict = "pause", int Offset = 0, int? OnlyMusicId = null, string? OnlyFields = null)
{
    [JsonIgnore] internal bool Writes => Action is not ("show" or "status" or "request" or "undo-plan" or "list");

    internal static bool ValidId(string id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 80 &&
            id.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-") < 0;

    internal void Validate(Query query)
    {
        if (!ValidId(Id) || RequestId != null && !ValidId(RequestId) ||
            Action is not ("stage" or "seal" or "show" or "status" or "apply" or "resume" or "pause" or "cancel"
                or "undo-plan" or "undo" or "request" or "list") || Frame is < 0 or >= 500 || Frames is < 1 or > 500 ||
            Mode is not ("atomic" or "chunked") || OnConflict is not ("skip-conflicts" or "pause") ||
            Mode == "atomic" && OnConflict != "pause" || ChunkSize is < 1 or > 16 || Offset < 0 || Offset > 500 && Action != "list" ||
            (OnlyMusicId != null || OnlyFields != null) && Action is not ("undo" or "undo-plan") ||
            OnlyMusicId <= 0 || OnlyFields?.Length > 256 ||
            PlanHash?.Length > 64 || Action is "apply" or "resume" or "undo" && PlanHash?.Length != 64 ||
            Action is "resume" or "pause" or "cancel" && Version is null ||
            Action != "stage" && query.Items != null || Action == "stage" && Id.StartsWith("undo.", StringComparison.Ordinal))
            throw new InvalidDataException("invalid_arguments");
        if (OnlyFields != null)
            foreach (string key in OnlyFields.Split(','))
                if (key is not ("translation" or "lyrics" or "pronunciation") && Array.IndexOf(LibraryReader.Fields, key) < 0)
                    throw new InvalidDataException("invalid_arguments");
    }
}

internal sealed record BatchHeader(string BatchId, string InstanceId, long Grant, long Policy, long Expires,
    string Target, string PlanHash, string State = "staging", long Version = 0, int Frames = 0, int Count = 0,
    int Next = 0, int Changed = 0, int Conflicts = 0, string Mode = "chunked", string OnConflict = "pause",
    int ChunkSize = 16, string? Parent = null, string? Child = null, int Restored = 0, int Bytes = 0,
    bool? RequiresApproval = null, bool IncludesFiles = false, bool IncludesGrouping = false,
    int? OnlyMusicId = null, string? OnlyFields = null, long? RetainUntil = null, string? ContentHash = null,
    int PlanVersion = 1, bool ContainsLyrics = false);

internal sealed record TranslationSource(string Language, string Source, string OwnerKind, int OwnerId, long Revision,
    string OriginalHash, string SourceHash, string SourceOrder, string LocatorHash,
    string Storage = "database", bool Override = false)
{
    // 撤销恢复旧原词时，Generation 保持递增。调用者还须核对来源、归属和原词内容哈希。
    internal bool MatchesRevision(long current) =>
        Revision == current || Source == "automation" && Revision > 0 && Revision < current;
}

internal sealed record AutomationLyricsSource(string Storage, string ExistingSource, string? ExistingHash, string SourceOrder,
    string PathHash, bool Override = false, bool Instrumental = false);

internal sealed record LyricsFileBaseline(string Kind, bool Existed, string? BeforeKey, string? BeforeHash, long BackupBytes);

internal sealed record LyricsRowSnapshot(bool Existed, string Lyrics, int LyricsFormat, string? TranslatedLyrics,
    string? PronunciationLyrics, string SourceKind, string SourceKey, string Diagnostic, long Revision);

internal sealed record TranslationRowSnapshot(int MusicId, string LanguageKey, string OriginalBindingKey,
    string OriginalSource, string OriginalOwnerKind, int OriginalOwnerId, long OriginalRevision,
    string OriginalHash, string SourceHash, string LocatorHash, string? TranslationLrc,
    string StorageKind, string? TranslationPathHash, string? TranslationFileHash,
    string Provenance, int Override, int Suppressed, long Revision);

internal sealed record LyricsPlan(string PathHash, AutomationLyricsSource Source, string? NormalizedLyrics, int Format,
    string? NormalizedTranslation, TranslationSource? TranslationSource, LyricsFileBaseline[]? Files,
    string? PreviousLyrics = null, string? PreviousSource = null, long? PreviousChangeId = null,
    string? PreviousTranslation = null, string? PreviousTranslationSource = null, long? PreviousTranslationChangeId = null,
    LyricsRowSnapshot? PreviousRow = null, TranslationRowSnapshot? PreviousTranslationRow = null,
    TranslationRowSnapshot? RetiredFileBinding = null, string? OriginalBindingKey = null,
    string[]? PhysicalFileKeys = null, string[]? DependencyFileKeys = null,
    long ExpectedOriginalGeneration = 0, long ExpectedTranslationGeneration = 0,
    string? TranslationFileHashAfter = null, string? TranslationPathHash = null,
    string? NormalizedPronunciation = null);

internal sealed record TranslationPlan(string PathHash, LyricsFileBaseline? File,
    string? PreviousTranslation = null, string? PreviousSource = null, long? PreviousChangeId = null,
    TranslationRowSnapshot? PreviousRow = null, TranslationRowSnapshot? RetiredFileBinding = null,
    string? OriginalBindingKey = null, string[]? PhysicalFileKeys = null, string[]? DependencyFileKeys = null,
    long ExpectedGeneration = 0, string? TranslationFileHashAfter = null, string? TranslationPathHash = null);

internal sealed record PlanItem(Proposal Proposal, int SongId, string FileKey, TranslationSource? Source,
    Dictionary<string, string?>? Before, MetadataPlan? Edit = null,
    LyricsPlan? Lyrics = null, TranslationPlan? Translation = null, LyricEdit? LyricEdit = null);

// v3 以原文档为补偿边界。语言轨独立修改时仍沿用 translation 字段的归属与撤销。
internal sealed record LyricEdit(string Track, string? NativeTranslation = null, string? Binding = null,
    TranslationRowSnapshot[]? Rebound = null, string? RawTranslation = null);

internal sealed record BatchEntry(int Ordinal, int MusicId, string State, string? Field = null, string? Before = null,
    string? After = null, string? Evidence = null, Proposal? Proposal = null, EditPreview? Edit = null,
    long? GroupOperationId = null, string? FileState = null, LyricsPreview? LyricsEdit = null);

internal sealed record BatchResult(string RequestId, BatchHeader? Batch, List<BatchEntry> Items, string? UndoHash = null,
    string? Publication = null, string? Approval = null, List<BatchHeader>? Batches = null, string? Recovery = null);

internal static class BatchJson
{
    // System.Text.Json 的默认行为可能接受同名键的最后一个值。先按解码后的属性名拒绝重复。
    internal static void Validate(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 16 });
    }

    internal static string Serialize(BatchHeader header) => JsonSerializer.Serialize(header, AutomationJson.Default.BatchHeader);
    internal static string Serialize(PlanItem plan) => JsonSerializer.Serialize(plan, AutomationJson.Default.PlanItem);
    internal static string Serialize(TranslationSource source) => JsonSerializer.Serialize(source, AutomationJson.Default.TranslationSource);
}
