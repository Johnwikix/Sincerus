using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record ArtCommand(string Command, int? MusicId = null, string? ArtistKey = null, string? Artist = null,
    string? Input = null, int? SourceId = null, int? MinEdge = null, string? Scope = null, int? Limit = null,
    string? Cursor = null, bool Export = false, bool Apply = false, string? PlanHash = null, string? PlanToken = null)
{
    internal bool Write => Command is "covers set" or "covers reset" or "artists image-set" or "artists image-reset";
    internal bool Set => Command is "covers set" or "artists image-set";
    internal bool Portrait => Command.StartsWith("artists ", StringComparison.Ordinal);

    internal void Validate()
    {
        bool list = Command is "covers missing" or "covers duplicates" or "artists image-missing";
        if (!ArtActions.Descriptions.Any(d => d.Command == Command) ||
            MusicId is <= 0 || MusicId.HasValue != (!Portrait && !list) ||
            (ArtistKey != null || Artist != null) != (Portrait && !list) ||
            Artist != null && (ArtistKey != null || !Write || string.IsNullOrWhiteSpace(Artist) ||
                Artist.Length > 256 || Artist.Any(char.IsControl)) ||
            ArtistKey is { Length: 0 or > 1024 } ||
            Set != (Input != null) || Input != null && (Input.Length is 0 or > 32767 || Input.Any(char.IsControl) ||
                !Path.IsPathFullyQualified(Input) || Input.Split('\\', '/').Contains("..") ||
                Path.GetExtension(Input).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png")) ||
            (SourceId != null || MinEdge != null) && Command != "covers missing" ||
            SourceId < 0 || MinEdge is < 1 or > 64000000 ||
            Scope != null && (Command != "covers duplicates" || Scope is not ("tracks" or "albums")) ||
            !list && (Limit != null || Cursor != null) || Limit is < 1 or > 200 || Cursor is { Length: 0 or > 4096 } ||
            Export && Command != "covers get" || Apply && !Write ||
            (Apply ? PlanHash is not { Length: 64 } || PlanHash.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0 ||
                PlanToken is not { Length: > 0 and <= 2048 } : PlanToken != null || PlanHash != null))
            throw new InvalidDataException("invalid_arguments");
    }
}

internal sealed record ArtImage(string Status, string Source, bool Manual, bool Fallback,
    int? MusicId = null, long? MetadataRevision = null, string? ArtistKey = null, string? Artist = null,
    bool? CanCustomize = null, int? Width = null, int? Height = null, string? Format = null, string? Revision = null);
internal sealed record ArtGroup(string Digest, int TrackCount, int AlbumCount, List<int> MusicIds, bool Truncated);
internal sealed record ArtResult(ArtImage? Image = null, ArtImage? Previous = null, bool? Changed = null,
    byte[]? ThumbnailPng = null, List<ArtImage>? Items = null, List<ArtGroup>? Groups = null, string? Cursor = null,
    string? PlanHash = null, string? PlanToken = null, long? ExpiresAt = null, int? CheckedFiles = null, long? ReadBytes = null);

internal static partial class ArtActions
{
    internal static readonly CommandDescription[] Descriptions =
    [
        new("covers get", Execution.Extension),
        new("covers missing", Execution.Extension),
        new("covers duplicates", Execution.Extension),
        new("covers set", Execution.Extension, Access: 3, Mutates: true),
        new("covers reset", Execution.Extension, Access: 3, Mutates: true),
        new("artists image-missing", Execution.Extension),
        new("artists image-get", Execution.Extension),
        new("artists image-set", Execution.Extension, Access: 3, Mutates: true),
        new("artists image-reset", Execution.Extension, Access: 3, Mutates: true)
    ];

    internal static CommandDescription Describe(Query query, CommandDescription description)
    {
        var art = query.Art!;
        if (art.Apply != (query.RequestId != null) || query.RequestId != null && !BatchCommand.ValidId(query.RequestId) ||
            query.IfRevision != null || query.DryRun)
            throw new InvalidDataException("invalid_arguments");
        return description with { Mutates = art.Apply, Access = art.Export ? 2 : description.Access };
    }
}
