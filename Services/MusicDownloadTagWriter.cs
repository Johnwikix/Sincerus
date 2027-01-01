#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ATL;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

internal sealed record ResolvedDownloadTags(DownloadTrackTags Tags, byte[]? CoverBytes, string? Lyrics)
{
    public bool HasAny => !Tags.IsEmpty || CoverBytes is { Length: > 0 } || !string.IsNullOrWhiteSpace(Lyrics);
}

internal static class MusicDownloadTagWriter
{
    private const int MaxCoverBytes = 5 * 1024 * 1024;
    private const int MaxLyricsChars = 512 * 1024;
    private const long MaxTaggableBytes = 512L * 1024 * 1024;

    internal static bool ShouldWriteTags(MusicSourceProviderDescriptor descriptor, ResolvedMediaStream media) =>
        descriptor.CatalogMode == SourceCatalogMode.OnDemand || media.DownloadTags is { IsEmpty: false };

    internal static bool CanWriteTags(string extension) => extension is
        "mp3" or "flac" or "m4a" or "aac" or "wav" or "aiff" or "aif" or "ogg" or "oga" or "opus" or
        "ape" or "wv" or "dsf" or "wma";

    internal static async Task<bool> ApplyAsync(
        string filePath,
        string extension,
        IMusicSourceProvider provider,
        CatalogSession session,
        string trackId,
        DownloadTrackTags baseTags,
        ResolvedMediaStream media,
        CancellationToken token,
        Func<byte[], CancellationToken, Task<bool>>? validateCover = null,
        Func<IReadOnlyList<string>, CancellationToken, string?>? selectLyrics = null)
    {
        if (!ShouldWriteTags(provider.Descriptor, media) || !CanWriteTags(extension)) return false;
        token.ThrowIfCancellationRequested();

        // Avoid metadata lookups for a file that cannot be tagged.
        if (new FileInfo(filePath) is not { Exists: true, Length: >= 12 and <= MaxTaggableBytes }) return false;
        var resolved = await ResolveAsync(provider, session, trackId, baseTags, media, token, validateCover, selectLyrics)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!resolved.HasAny) return false;

        return await Task.Run(() => TryWriteFile(filePath, extension, resolved, token), token).ConfigureAwait(false);
    }

    internal static async Task<ResolvedDownloadTags> ResolveAsync(
        IMusicSourceProvider provider,
        CatalogSession session,
        string trackId,
        DownloadTrackTags baseTags,
        ResolvedMediaStream media,
        CancellationToken token,
        Func<byte[], CancellationToken, Task<bool>>? validateCover = null,
        Func<IReadOnlyList<string>, CancellationToken, string?>? selectLyrics = null)
    {
        var descriptor = provider.Descriptor;
        var tags = baseTags ?? new DownloadTrackTags();
        string albumId = "";

        if (descriptor.CatalogMode == SourceCatalogMode.OnDemand && provider is IOnDemandSourceProvider onDemand)
        {
            if (descriptor.Capabilities.EffectiveOnDemand.HasTrackExport)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    var item = await onDemand.GetTrackAsync(session, trackId, timeout.Token).ConfigureAwait(false);
                    if (item is { Kind: "track" } && item.Id == trackId)
                    {
                        albumId = item.AlbumId;
                        tags = tags.MergeWith(FromOnDemandItem(item));
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { Warn("track metadata", ex); }
            }

            tags = tags.MergeWith(media.DownloadTags);

            if (!string.IsNullOrEmpty(albumId) &&
                (tags.Year <= 0 || string.IsNullOrWhiteSpace(tags.AlbumArtist)) &&
                descriptor.Capabilities.EffectiveOnDemand.HasCollectionExport)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var album = await onDemand.GetCollectionAsync(session, "album", albumId, cursor: null, pageSize: 1, timeout.Token)
                        .ConfigureAwait(false);
                    if (album.Meta is { Kind: "album" } meta && meta.Id == albumId)
                    {
                        string albumArtist = !string.IsNullOrWhiteSpace(meta.Artist)
                            ? meta.Artist
                            : meta.Details?.ArtistName ?? "";
                        var albumDefaults = new DownloadTrackTags(
                            Album: string.IsNullOrWhiteSpace(tags.Album) ? meta.Title : "",
                            AlbumArtist: string.IsNullOrWhiteSpace(tags.AlbumArtist) ? albumArtist : "",
                            Genre: string.IsNullOrWhiteSpace(tags.Genre) ? meta.Genre : "",
                            Year: tags.Year <= 0 ? meta.Year : 0);
                        tags = tags.MergeWith(albumDefaults).MergeWith(media.DownloadTags);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { Warn("album metadata", ex); }
            }
        }
        else
        {
            tags = tags.MergeWith(media.DownloadTags);
        }

        byte[]? coverBytes = null;
        if (!string.IsNullOrWhiteSpace(tags.CoverId) &&
            !tags.CoverId.StartsWith("asset:", StringComparison.Ordinal) &&
            descriptor.Capabilities.Covers &&
            provider is IRemoteCoverProvider coverProvider)
        {
            coverBytes = await TryFetchCoverAsync(coverProvider, session, tags.CoverId.Trim(), trackId, token, validateCover)
                .ConfigureAwait(false);
        }

        string? lyrics = null;
        if (!string.IsNullOrWhiteSpace(tags.Lyrics))
        {
            try
            {
                var candidates = new[] { tags.Lyrics };
                lyrics = selectLyrics is not null
                    ? selectLyrics(candidates, token)
                    : SelectDefaultLyrics(candidates);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Warn("inline lyrics", ex); }
        }
        if (lyrics is null && descriptor.Capabilities.Lyrics && provider is IRemoteLyricsProvider lyricsProvider)
        {
            lyrics = await TryFetchLyricsAsync(lyricsProvider, session, trackId, token, selectLyrics)
                .ConfigureAwait(false);
        }

        return new(tags, coverBytes, lyrics);
    }

    internal static bool TryWriteFile(string filePath, string extension, ResolvedDownloadTags resolved, CancellationToken token)
    {
        if (!CanWriteTags(extension) || !resolved.HasAny) return false;
        var info = new FileInfo(filePath);
        if (!info.Exists || info.Length is < 12 or > MaxTaggableBytes) return false;

        string staged = filePath + ".tag";
        bool owned = false;
        try
        {
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.SequentialScan))
            {
                owned = true;
                CopyFile(filePath, output, token);
            }
            token.ThrowIfCancellationRequested();

            Settings.UseFileNameWhenNoTitle = false;
            Settings.FileBufferSize = 256 * 1024;

            using (var stream = new FileStream(staged, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 256 * 1024))
            {
                var track = new Track(stream, "." + extension);
                if (track.SampleRate <= 0 || !double.IsFinite(track.DurationMs) || track.DurationMs <= 0)
                    return false;

                var tags = resolved.Tags;
                bool touched = false;
                if (CleanSingleLine(tags.Title) is { Length: > 0 } title) { track.Title = title; touched = true; }
                if (CleanSingleLine(tags.Artist) is { Length: > 0 } artist) { track.Artist = artist; touched = true; }
                if (CleanSingleLine(tags.Album) is { Length: > 0 } album) { track.Album = album; touched = true; }
                if (CleanSingleLine(tags.AlbumArtist) is { Length: > 0 } albumArtist) { track.AlbumArtist = albumArtist; touched = true; }
                if (CleanSingleLine(tags.Genre) is { Length: > 0 } genre) { track.Genre = genre; touched = true; }
                if (tags.TrackNumber > 0) { track.TrackNumber = tags.TrackNumber; touched = true; }
                if (tags.DiscNumber > 0) { track.DiscNumber = tags.DiscNumber; touched = true; }
                if (tags.Year is >= 1000 and <= 9999) { track.Year = tags.Year; touched = true; }

                if (resolved.CoverBytes is { Length: >= 16 } cover)
                {
                    var picture = PictureInfo.fromBinaryData(cover, PictureInfo.PIC_TYPE.Front);
                    if (picture.NativeFormat != Commons.ImageFormat.Unsupported)
                    {
                        var pictures = track.EmbeddedPictures;
                        for (int i = pictures.Count - 1; i >= 0; i--)
                            if (pictures[i].PicType == PictureInfo.PIC_TYPE.Front) pictures.RemoveAt(i);
                        pictures.Insert(0, picture);
                        touched = true;
                    }
                }

                if (!string.IsNullOrWhiteSpace(resolved.Lyrics))
                {
                    var lyricsInfo = new LyricsInfo();
                    lyricsInfo.Parse(resolved.Lyrics);
                    if (lyricsInfo.SynchronizedLyrics.Count > 0 || !string.IsNullOrWhiteSpace(lyricsInfo.UnsynchronizedLyrics))
                    {
                        track.Lyrics = [lyricsInfo];
                        touched = true;
                    }
                }

                if (!touched) return false;
                token.ThrowIfCancellationRequested();

                bool saved = extension == "wav"
                    ? track.Save(ATL.AudioData.MetaDataIOFactory.TagType.ID3V2)
                    : track.Save();
                if (!saved) return false;

                stream.Flush(flushToDisk: false);
                if (stream.Length < 12) return false;
                Span<byte> header = stackalloc byte[12];
                stream.Position = 0;
                stream.ReadExactly(header);
                if (!MusicDownloadTransfer.HasValidAudioHeader(header, extension)) return false;
            }

            token.ThrowIfCancellationRequested();
            File.Move(staged, filePath, overwrite: true);
            owned = false;
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Warn("tag write", ex);
            return false;
        }
        finally
        {
            if (owned)
            {
                try { File.Delete(staged); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static DownloadTrackTags FromOnDemandItem(OnDemandItem item) => new(
        Title: item.Title,
        Artist: !string.IsNullOrWhiteSpace(item.Artist) ? item.Artist : item.Subtitle,
        Album: item.Album,
        AlbumArtist: item.AlbumArtist,
        Genre: item.Genre,
        TrackNumber: item.TrackNumber,
        DiscNumber: item.DiscNumber,
        Year: item.Year,
        CoverId: item.CoverId);

    private static async Task<byte[]?> TryFetchCoverAsync(
        IRemoteCoverProvider provider,
        CatalogSession session,
        string coverId,
        string trackId,
        CancellationToken token,
        Func<byte[], CancellationToken, Task<bool>>? validateCover)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await using var response = await provider.OpenCoverAsync(session, coverId, trackId, timeout.Token).ConfigureAwait(false);
            if (!response.Message.IsSuccessStatusCode) return null;
            long? length = response.Message.Content.Headers.ContentLength;
            if (length is < 16 or > MaxCoverBytes) return null;

            byte[]? bytes = await ReadBoundedAsync(response.Stream, length, MaxCoverBytes, timeout.Token).ConfigureAwait(false);
            if (bytes is not { Length: >= 16 }) return null;

            var probe = PictureInfo.fromBinaryData(bytes, PictureInfo.PIC_TYPE.Front);
            if (probe.NativeFormat == Commons.ImageFormat.Unsupported) return null;
            if (validateCover is not null && !await validateCover(bytes, timeout.Token).ConfigureAwait(false))
                return null;
            return bytes;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Warn("cover fetch", ex);
            return null;
        }
    }

    private static async Task<string?> TryFetchLyricsAsync(
        IRemoteLyricsProvider provider,
        CatalogSession session,
        string trackId,
        CancellationToken token,
        Func<IReadOnlyList<string>, CancellationToken, string?>? selectLyrics)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var candidates = await provider.ReadLyricsAsync(session, trackId, timeout.Token).ConfigureAwait(false);
            if (candidates is not { Count: > 0 }) return null;
            return selectLyrics is not null
                ? selectLyrics(candidates, timeout.Token)
                : SelectDefaultLyrics(candidates);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Warn("lyrics fetch", ex);
            return null;
        }
    }

    private static string? SelectDefaultLyrics(IReadOnlyList<string> candidates)
    {
        foreach (string candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > MaxLyricsChars) continue;
            string trimmed = candidate.Trim();
            var probe = new LyricsInfo();
            probe.Parse(trimmed);
            if (probe.SynchronizedLyrics.Count > 0) return trimmed;
        }
        return null;
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream input, long? declaredLength, int limit, CancellationToken token)
    {
        using var output = new MemoryStream(declaredLength is > 0 and <= MaxCoverBytes ? (int)declaredLength.Value : 0);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                int remaining = limit - (int)output.Length;
                int read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)), token)
                    .ConfigureAwait(false);
                if (read == 0) return output.ToArray();
                if (read > remaining) return null;
                output.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void CopyFile(string sourcePath, Stream output, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = input.Read(buffer, 0, buffer.Length);
                if (count == 0) break;
                output.Write(buffer, 0, count);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string CleanSingleLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string trimmed = value.Trim();
        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
            {
                var buffer = new char[trimmed.Length];
                int n = 0;
                foreach (char ch in trimmed)
                    if (!char.IsControl(ch)) buffer[n++] = ch;
                return new string(buffer, 0, n).Trim();
            }
        }
        return trimmed;
    }

    private static void Warn(string stage, Exception ex) =>
        Trace.TraceWarning("Plugin download {0} skipped ({1}).", stage, ex.GetType().Name);
}
