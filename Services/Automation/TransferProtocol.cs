using System;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using WinUIMusicPlayer.AudioConverters;
using WinUIMusicPlayer.Helper;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record TransferCommand(string Command, int? MusicId = null, int[]? MusicIds = null,
    int? PlaylistId = null, string? Output = null, string? OutputDir = null, string? Format = null,
    int? Bitrate = null, string? Metadata = null, string? OnConflict = null, string? DeviceId = null,
    string? Lyrics = null, string? Fallback = null, bool Apply = false, string? PlanHash = null, string? PlanToken = null)
{
    internal const int Maximum = 500;
    internal bool Convert => Command == "convert";
    internal bool Scan => Command == "devices scan";
    internal bool Sync => Command is "devices sync" or "devices sync-preview";
    internal bool Mtp => DeviceId?.StartsWith("mtp-", StringComparison.Ordinal) == true;
    internal string Codec => Format ?? "original";
    internal int Rate => Bitrate ?? 320;
    internal string Tags => Metadata ?? "preserve";
    internal string Extension => Codec is "aac" or "alac" ? "m4a" : Codec;
    internal bool Lossy => Codec is "mp3" or "ogg" or "opus" or "aac";

    internal TransferCommand Parameters() => this with
    {
        Command = Sync ? "devices sync" : Command,
        Apply = false, PlanToken = null, PlanHash = null, Format = Codec, Bitrate = Lossy ? Rate : null,
        Metadata = Convert ? Tags : null, OnConflict = Convert ? OnConflict ?? "fail" : null,
        Lyrics = Sync ? Lyrics ?? "none" : null, Fallback = Sync ? Fallback ?? "fail" : null
    };

    internal void Validate(string? requestId)
    {
        bool list = Command == "devices list";
        if (!list && !Scan && !Convert && !Sync ||
            (list || Convert ? DeviceId != null : !ValidDevice(DeviceId)) ||
            (Apply || Scan ? requestId == null || !BatchCommand.ValidId(requestId) : requestId != null) ||
            (Apply ? !Convert && Command != "devices sync" || PlanHash is not { Length: 64 } ||
                PlanHash.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0 || PlanToken is not { Length: > 0 and <= 2048 }
                : Command == "devices sync" || PlanHash != null || PlanToken != null))
            throw new InvalidDataException("invalid_arguments");
        if (list || Scan)
        {
            if (this != new TransferCommand(Command, DeviceId: DeviceId)) throw new InvalidDataException("invalid_arguments");
            return;
        }

        int selectors = (MusicId.HasValue ? 1 : 0) + (MusicIds != null ? 1 : 0) + (PlaylistId.HasValue ? 1 : 0);
        if (selectors != 1 || MusicId <= 0 || PlaylistId <= 0 || MusicIds != null &&
            (MusicIds.Length is 0 or > Maximum || MusicIds.Any(id => id <= 0) || MusicIds.Distinct().Count() != MusicIds.Length) ||
            !Lossy && Codec is not ("wav" or "flac" or "alac") && (!Sync || Codec != "original") ||
            Bitrate != null && !AllowedRate(Codec, Rate) ||
            Convert && (MusicId.HasValue != (Output != null) || MusicId.HasValue == (OutputDir != null) ||
                !ValidPath(Output ?? OutputDir!) || Output != null &&
                    !Path.GetExtension(Output).Equals("." + Extension, StringComparison.OrdinalIgnoreCase) ||
                Tags is not ("preserve" or "basic" or "none") || OnConflict is not (null or "skip" or "fail") ||
                Lyrics != null || Fallback != null) ||
            Sync && (MusicId != null || Output != null || OutputDir != null || Metadata != null || OnConflict != null ||
                Lyrics is not (null or "none" or "original" or "all") || Fallback is not (null or "fail" or "original") ||
                Codec == "original" && Fallback == "original"))
            throw new InvalidDataException("invalid_arguments");
    }

    private static bool ValidDevice(string? value)
    {
        if (value == null) return false;
        int prefix = value.StartsWith("mtp-", StringComparison.Ordinal) ? 4 :
            value.StartsWith("disk-", StringComparison.Ordinal) ? 5 : 0;
        return prefix > 0 && value.Length == prefix + 64 && value.AsSpan(prefix).IndexOfAnyExcept("0123456789ABCDEF") < 0;
    }

    private static bool AllowedRate(string codec, int rate) => codec switch
    {
        "mp3" => rate is 32 or 40 or 48 or 56 or 64 or 80 or 96 or 112 or 128 or 160 or 192 or 224 or 256 or 320,
        "ogg" => rate is 96 or 128 or 160 or 192 or 224 or 256 or 320,
        "opus" => rate is >= 6 and <= 510,
        "aac" => rate is >= 16 and <= 512,
        _ => false
    };

    private static bool ValidPath(string path) => path.Length is >= 3 and <= 32767 && char.IsAsciiLetter(path[0]) &&
        path[1] == ':' && path[2] == '\\' && !path.AsSpan(2).Contains(':') && Path.GetFullPath(path) == path &&
        !path.Any(char.IsControl) && !path[3..].Split('\\').Any(name => name.Length > 0 && UsbExportPaths.GetFileName(name) != name);
}

internal sealed record TransferDevice(string DeviceId, string Name, string Kind, string Storage,
    long? AvailableBytes, bool Available);
internal sealed record TransferItem(int MusicId, string State, string? Target = null, string? Reason = null,
    long EstimatedBytes = 0, string? FallbackTarget = null, string[]? Warnings = null, string? Cover = null,
    string? Lyrics = null, string[]? MissingLyrics = null, int? EntryId = null);
internal sealed record TransferResult(TransferDevice[]? Devices = null, TransferItem[]? Items = null,
    long? EstimatedBytes = null, long? AvailableBytes = null, int? Added = null, int? Existing = null,
    int? Conflicts = null, int? Unknown = null, int? Unavailable = null, int? OggQuality = null,
    string? PlanHash = null, string? PlanToken = null, long? ExpiresAt = null);
internal sealed record TransferOutcome(int? MusicId = null, string? Format = null, string? Target = null,
    long? Bytes = null, long? DurationMs = null, string[]? Warnings = null, string? Audio = null,
    string[]? Lyrics = null, string? Ledger = null, int? Found = null, int? Added = null, int? Changed = null, int? Removed = null);

internal static partial class TransferActions
{
    internal static readonly CommandDescription[] Descriptions =
    [
        new("convert", Execution.Extension, Access: 2, Timeout: 65),
        new("devices list", Execution.Extension),
        new("devices scan", Execution.Extension, Access: 3, Mutates: true),
        new("devices sync-preview", Execution.Extension, Access: 2, Timeout: 65),
        new("devices sync", Execution.Extension, Access: 3, Mutates: true, RequiredTier: 3, Timeout: 65)
    ];

    internal static CommandDescription Describe(Query query, CommandDescription description) =>
        query.Transfer!.Apply ? description with { Access = 3, RequiredTier = 3, Mutates = true } : description;
}

[JsonSerializable(typeof(TransferOutcome))]
[JsonSerializable(typeof(TransferPlan))]
[JsonSerializable(typeof(TransferProof))]
internal partial class AutomationJson;
