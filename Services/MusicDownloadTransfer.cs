#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

internal sealed record MusicDownloadResult(string FilePath, string Quality);
internal readonly record struct MusicDownloadProgress(long Bytes, long? Total, string Quality);

internal static class MusicDownloadTransfer
{
    private const long MaxBytes = 4L * 1024 * 1024 * 1024;

    internal static async Task<MusicDownloadResult> SaveAsync(
        IReadOnlyList<string> qualities, string requested, string folder, string title,
        Func<string, CancellationToken, Task<ResolvedMediaStream?>> resolve,
        Func<ResolvedMediaStream, CancellationToken, Task<WebDavResponse>> open,
        Func<CancellationToken, Task> verify, IProgress<MusicDownloadProgress> progress, CancellationToken token,
        Func<string, ResolvedMediaStream, CancellationToken, Task>? finalize = null)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder)) throw new DirectoryNotFoundException();
        int first = 0;
        while (first < qualities.Count && qualities[first] != requested) first++;
        if (first == qualities.Count) throw new WebDavException("DownloadUnavailable");

        // The source owns the order. Never infer it from strings, jump to another
        // source or turn an authentication/transport failure into a lower tier.
        for (int i = first; i < qualities.Count; ++i)
        {
            string quality = qualities[i];
            progress.Report(new(0, null, quality));
            for (int attempt = 0; ; ++attempt)
            {
                token.ThrowIfCancellationRequested();
                await verify(token).ConfigureAwait(false);
                var media = await resolve(quality, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (media is null) break;
                if (media.Quality != quality || media.IsLiveStream || media.IsHls || media.Method != "GET" ||
                    media.Length is 0 or > MaxBytes || !Supported(media.Extension)) throw Invalid();
                if (media.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                {
                    if (attempt == 0) continue;
                    throw new WebDavException("ResourceChanged");
                }
                await verify(token).ConfigureAwait(false);
                WebDavResponse response;
                try { response = await open(media, token).ConfigureAwait(false); }
                catch (WebDavException ex) when (attempt == 0 && ex.Status is
                    HttpStatusCode.Gone or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or HttpStatusCode.ServiceUnavailable)
                {
                    await Task.Delay(350, token).ConfigureAwait(false);
                    continue;
                }
                return await WriteAsync(response, media, folder, title, quality, verify, progress, finalize, token)
                    .ConfigureAwait(false);
            }
        }
        throw new WebDavException("DownloadUnavailable");
    }

    private static WebDavException Invalid() => new("InvalidDirectoryResponse");

    private static bool Supported(string extension) => extension is
        "mp3" or "flac" or "m4a" or "aac" or "wav" or "aiff" or "aif" or "ogg" or "oga" or "opus" or
        "ape" or "wv" or "dsf" or "dff" or "wma";

    // Error pages, playlists and JSON sometimes arrive with a 200 response.
    internal static bool HasValidAudioHeader(ReadOnlySpan<byte> bytes, string extension) =>
        bytes.Length >= 12 && AudioHeader(bytes, extension);

    private static bool AudioHeader(ReadOnlySpan<byte> bytes, string extension) => extension switch
    {
        "flac" => bytes.StartsWith("fLaC"u8) || bytes.StartsWith("ID3"u8),
        "mp3" or "aac" => bytes.StartsWith("ID3"u8) || bytes[0] == 255 && (bytes[1] & 224) == 224,
        "m4a" => bytes[4..].StartsWith("ftyp"u8),
        "ogg" or "oga" or "opus" => bytes.StartsWith("OggS"u8),
        "wav" => (bytes.StartsWith("RIFF"u8) || bytes.StartsWith("RF64"u8)) && bytes[8..].StartsWith("WAVE"u8),
        "aiff" or "aif" => bytes.StartsWith("FORM"u8),
        "ape" => bytes.StartsWith("MAC "u8),
        "wv" => bytes.StartsWith("wvpk"u8),
        "dsf" => bytes.StartsWith("DSD "u8),
        "dff" => bytes.StartsWith("FRM8"u8),
        "wma" => bytes.StartsWith((ReadOnlySpan<byte>)[0x30, 0x26, 0xb2, 0x75]),
        _ => false
    };

    private static async Task<MusicDownloadResult> WriteAsync(WebDavResponse response, ResolvedMediaStream media,
        string folder, string title, string quality, Func<CancellationToken, Task> verify,
        IProgress<MusicDownloadProgress> progress, Func<string, ResolvedMediaStream, CancellationToken, Task>? finalize,
        CancellationToken token)
    {
        string temp = Path.Combine(folder, $".sincerus-{Guid.NewGuid():N}.part");
        string extension = media.Extension;
        bool owned = false;
        try
        {
            await using (response.ConfigureAwait(false))
            {
                var headers = response.Message.Content.Headers;
                if (response.Message.StatusCode != HttpStatusCode.OK || headers.ContentRange is not null ||
                    headers.ContentLength is 0 or > MaxBytes ||
                    media.Length > 0 && headers.ContentLength is long size && size != media.Length) throw Invalid();
                long? total = media.Length > 0 ? media.Length : headers.ContentLength;

                var buffer = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    long written = 0;
                    await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        owned = true;
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                        long last = Environment.TickCount64;
                        for (;;)
                        {
                            idle.CancelAfter(TimeSpan.FromSeconds(30));
                            int count = await response.Stream.ReadAtLeastAsync(buffer.AsMemory(0, 65536), 12,
                                throwOnEndOfStream: false, idle.Token).ConfigureAwait(false);
                            idle.CancelAfter(Timeout.Infinite);
                            if (count == 0) break;
                            if (written == 0 && (count < 12 || !AudioHeader(buffer.AsSpan(0, count), extension))) throw Invalid();
                            written += count;
                            if (written > MaxBytes || written > total) throw Invalid();
                            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                            long now = Environment.TickCount64;
                            if (now - last < 120) continue;
                            last = now;
                            progress.Report(new(written, total, quality));
                        }
                        if (written < 12 || total.HasValue && written != total.Value) throw Invalid();
                        await output.FlushAsync(token).ConfigureAwait(false);
                        progress.Report(new(written, total, quality));
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            await verify(token).ConfigureAwait(false);
            if (finalize is not null)
            {
                await finalize(temp, media, token).ConfigureAwait(false);
                await verify(token).ConfigureAwait(false);
            }

            string name = SafeName(title);
            for (int index = 1; index <= 999; ++index)
            {
                token.ThrowIfCancellationRequested();
                string suffix = index == 1 ? "" : $" ({index})";
                string path = Path.Combine(folder, $"{name}{suffix}.{extension}");
                try { File.Move(temp, path, overwrite: false); }
                catch (IOException) when (File.Exists(path)) { continue; }
                owned = false;
                return new(path, quality);
            }
            throw new IOException("No available file name.");
        }
        finally
        {
            if (owned) File.Delete(temp);
        }
    }

    private static string SafeName(string title)
    {
        if (title.Length > 140) title = title[..(char.IsHighSurrogate(title[139]) ? 139 : 140)];
        string name = string.Join("_", title.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.', ' ');
        if (name.Length == 0) return "Audio";
        string stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            "0123456789¹²³".Contains(stem[3])) return "_" + name;
        return name;
    }
}
