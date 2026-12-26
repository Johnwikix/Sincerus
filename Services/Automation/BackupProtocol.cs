using System;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record BackupSummary(string BackupId, string Kind, int Version, long SizeBytes, DateTimeOffset CreatedAt,
    DateTimeOffset? VerifiedAt, string Status);
internal sealed record BackupManifest(string BackupId, string LibraryId, string InstanceId, int Version,
    long MusicCount, long SongCount, long SizeBytes, DateTimeOffset CreatedAt, DateTimeOffset VerifiedAt, string Digest,
    string? Label, string[] ExternalDependencies, long ModifiedTicks);
