using System.IO;
using System.Threading;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Utils;

// Captures the source and lookup fields before work is admitted. Music is only used to verify
// that this version, or a version explicitly accepted by the reader, still belongs to the view.
internal readonly record struct CoverRequest(
    Music Music, int Id, int SourceId, string Path, string ImageHash,
    string CoverSourceStamp, string CoverOverridePath, long CoverAudioWriteTicks,
    string Extension, string Title, string Author, string Album)
{
    // Portraits have immutable, content-addressed files. Never resolve them through song metadata.
    internal string? ArtistImagePath { get; init; }
    internal bool IsRemote => ArtistImagePath is null && SourceId != 0;

    internal CoverRequest ForArtist(string path, string hash) =>
        this with { ArtistImagePath = path, ImageHash = hash, CoverOverridePath = "" };

    internal static CoverRequest Capture(Music music) => new(
        music, music.Id, music.SourceId, music.Path ?? "",
        music.CoverOverridePath is { } path && path.EndsWith(".manual", System.StringComparison.OrdinalIgnoreCase)
            ? System.IO.Path.GetFileNameWithoutExtension(path) : music.ImageHash ?? "",
        music.CoverSourceStamp ?? "", music.CoverOverridePath ?? "", music.CoverAudioWriteTicks,
        music.Extension ?? "", music.Title ?? "", music.Author ?? "", music.Album ?? "");

    internal bool IsCurrent() => ArtistImagePath is not null || this == Capture(Music);

    // A temporary online row has no durable version. Its raw bytes must pass the library's
    // account and permission checks even when an in-memory or disk thumbnail already exists.
    internal bool NeedsSourceValidation => IsRemote && Id <= 0;
    internal bool HasOnlineCover => NeedsSourceValidation && ImageHash.Length != 0 && CoverOverridePath.Length == 0;

    internal bool IsKnownLocalCacheCurrent() => !NeedsSourceValidation && (ArtistImagePath is not null ||
        CoverOverridePath.Length == 0 && (IsRemote || LocalCoverSource.IsKnownCacheCurrent(Path, CoverSourceStamp, CoverAudioWriteTicks)));

    internal bool IsLocalCacheCurrent(string cache, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ArtistImagePath is not null) return true;
        if (CoverOverridePath.Length != 0)
            return File.Exists(CoverOverridePath) && ImageHash == System.IO.Path.GetFileNameWithoutExtension(CoverOverridePath);
        if (IsRemote) return !NeedsSourceValidation;
        if (Path.Length == 0) return false;
        if (LocalCoverSource.IsWatchedCacheCurrent(Path, CoverSourceStamp, CoverAudioWriteTicks, cache)) return true;
        var audio = LocalCoverSource.GetAudioState(Path);
        var folder = LocalCoverSource.GetDirectoryState(System.IO.Path.GetDirectoryName(Path) ?? "", false, token);
        return LocalCoverSource.IsCacheCurrent(audio, folder, CoverSourceStamp, CoverAudioWriteTicks, cache);
    }

    internal static bool IsCoverProperty(string? name) => name is null or "" or
        nameof(Music.Id) or nameof(Music.SourceId) or nameof(Music.Path) or nameof(Music.ImageHash) or
        nameof(Music.CoverSourceStamp) or nameof(Music.CoverOverridePath) or nameof(Music.CoverAudioWriteTicks) or
        nameof(Music.Extension) or nameof(Music.Title) or nameof(Music.Author) or nameof(Music.Album);
}

internal readonly record struct CoverData(byte[] Bytes, CoverRequest Version)
{
    internal (int Width, int Height, byte[] Bytes)? DecodedPixels { get; init; }
    internal string? OnlineCoverKey { get; init; }
}
