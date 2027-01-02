using System.Net;
using ATL;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace SourcePluginRegression;

internal sealed class DownloadTransferChecks : IProgress<MusicDownloadProgress>
{
    private static readonly byte[] MinimalPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static readonly byte[] MinimalFlac = Convert.FromBase64String(
        "ZkxhQ4AAACIBAAEAAAAAAAAACsRA8AAAAQC/YZ6sDN8/aNSW6pNEE36L//hgCAD/SAAAAJwi");

    private static byte[] CreateMinimalMp3()
    {
        var bytes = new byte[417 * 8];
        for (int i = 0; i < 8; i++)
            new byte[] { 255, 251, 144, 192 }.CopyTo(bytes, i * 417);
        return bytes;
    }

    public void Report(MusicDownloadProgress value) { }

    internal static async Task RunAsync(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "transfer")).FullName;
        string[] qualities = ["flac24bit", "flac", "320k", "128k"];
        var calls = new List<string>();
        var bytes = new byte[1024];
        "RIFF"u8.CopyTo(bytes);
        "WAVE"u8.CopyTo(bytes.AsSpan(8));
        var sink = new DownloadTransferChecks();
        using var cancel = new CancellationTokenSource();

        Task<MusicDownloadResult> Save(string mode, string requested = "flac")
        {
            calls.Clear();
            int checks = 0;
            return MusicDownloadTransfer.SaveAsync(qualities, requested, folder, "CON", (q, ct) =>
            {
                calls.Add(q);
                if (mode == "denied") throw new WebDavException("AuthenticationFailed");
                if (mode == "none" || mode == "fallback" && q != "128k") return Task.FromResult<ResolvedMediaStream?>(null);
                return Task.FromResult<ResolvedMediaStream?>(new ResolvedMediaStream(
                    new Uri("https://offline.invalid/test"), "GET", new Dictionary<string,string>(), false,
                    mode == "short" ? 2048 : bytes.Length, "", null, mode == "exe" ? "exe" : "wav",
                    null, false, Quality: mode == "wrong" ? "128k" : q));
            }, (media, ct) =>
            {
                if (mode == "expired" && calls.Count == 1) throw new WebDavException("RequestFailed", HttpStatusCode.Gone);
                if (mode == "forbidden") throw new WebDavException("RequestFailed", HttpStatusCode.Forbidden);
                var message = new HttpResponseMessage(HttpStatusCode.OK);
                var data = mode == "html" ? new byte[1024] : bytes;
                var stream = new MemoryStream(data);
                message.Content = new StreamContent(stream);
                message.Content.Headers.ContentLength = null;
                return Task.FromResult(new WebDavResponse(message, stream, new SemaphoreSlim(0, 1), null));
            }, ct =>
            {
                if (++checks == 3)
                {
                    if (mode == "stale") throw new WebDavException("ResourceChanged");
                    if (mode == "cancel") cancel.Cancel();
                }
                return Task.CompletedTask;
            }, sink, cancel.Token);
        }

        var first = await Save("fallback");
        if (first.Quality != "128k" || !calls.SequenceEqual(new[] { "flac", "320k", "128k" }) ||
            !File.ReadAllBytes(first.FilePath).SequenceEqual(bytes) || Path.GetFileName(first.FilePath) != "_CON.wav")
            throw new Exception("Invalid downgrade or file name");
        var retry = await Save("expired", "320k");
        if (retry.Quality != "320k" || calls is not ["320k", "320k"] || retry.FilePath == first.FilePath ||
            !File.Exists(first.FilePath)) throw new Exception("Invalid expiry handling");
        Console.WriteLine("PASS download ordered fallback, actual quality, same-tier expiry and collision handling");
        foreach (string mode in new[] { "none", "denied", "forbidden", "wrong", "exe", "short", "html", "stale", "cancel" })
        {
            try { await Save(mode); throw new Exception($"unexpected success {mode}"); }
            catch (WebDavException error) when (mode != "cancel")
            {
                if (mode == "none" && error.Code != "DownloadUnavailable") throw;
            }
            catch (OperationCanceledException) when (mode == "cancel") { }
            if (calls.Count != (mode == "none" ? 3 : 1) || Directory.GetFiles(folder).Length != 2)
                throw new Exception($"unexpected retry or file {mode}");
            Console.WriteLine($"PASS download stops without partial files: {mode}");
        }

        await CheckTagWritingAsync(root, sink);
    }

    private static async Task CheckTagWritingAsync(string root, DownloadTransferChecks sink)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "tagged")).FullName;
        var resolvedTags = new ResolvedDownloadTags(
            new DownloadTrackTags(
                Title: "晴天",
                Artist: "周杰伦",
                Album: "叶惠美",
                AlbumArtist: "周杰伦",
                Genre: "Pop",
                TrackNumber: 3,
                DiscNumber: 1,
                Year: 2003),
            MinimalPng,
            "[00:01.020]Hello\n[00:01.020]你好\n[00:02.500]World");

        foreach (var (ext, quality, payload) in new[]
        {
            ("mp3", "320k", CreateMinimalMp3()),
            ("flac", "flac", MinimalFlac)
        })
        {
            var result = await MusicDownloadTransfer.SaveAsync(
                [quality], quality, folder, "周杰伦 - 晴天",
                (q, _) => Task.FromResult<ResolvedMediaStream?>(new ResolvedMediaStream(
                    new Uri("https://offline.invalid/track." + ext), "GET", new Dictionary<string, string>(), false,
                    payload.Length, "", null, ext, null, false, Quality: q)),
                (_, _) =>
                {
                    var message = new HttpResponseMessage(HttpStatusCode.OK);
                    var stream = new MemoryStream(payload);
                    message.Content = new StreamContent(stream);
                    return Task.FromResult(new WebDavResponse(message, stream, new SemaphoreSlim(0, 1), null));
                },
                _ => Task.CompletedTask, sink, default,
                (tempPath, media, ct) =>
                {
                    if (!MusicDownloadTagWriter.TryWriteFile(tempPath, media.Extension, resolvedTags, ct))
                        throw new Exception("Tag write failed for " + ext);
                    return Task.CompletedTask;
                });

            Settings.UseFileNameWhenNoTitle = false;
            var track = new Track(result.FilePath);
            if (track.Title != "晴天" || track.Artist != "周杰伦" || track.Album != "叶惠美" ||
                track.AlbumArtist != "周杰伦" || track.Genre != "Pop" || track.TrackNumber != 3 ||
                track.DiscNumber != 1 || track.Year != 2003 ||
                track.EmbeddedPictures.Count != 1 || !track.EmbeddedPictures[0].PictureData.SequenceEqual(MinimalPng) ||
                track.Lyrics.Count == 0 || track.Lyrics[0].SynchronizedLyrics.Count != 3 ||
                track.Lyrics[0].SynchronizedLyrics[1].Text != "你好")
                throw new Exception($"Tag round-trip mismatch for {ext}");

            // Updating only Title must preserve existing album, cover, lyrics and optional tags.
            if (!MusicDownloadTagWriter.TryWriteFile(result.FilePath, ext,
                new ResolvedDownloadTags(new DownloadTrackTags(Title: "晴天 (Remastered)"), null, null), default))
                throw new Exception("Partial tag write failed for " + ext);
            var preserved = new Track(result.FilePath);
            if (preserved.Title != "晴天 (Remastered)" || preserved.Artist != "周杰伦" ||
                preserved.AlbumArtist != "周杰伦" || preserved.EmbeddedPictures.Count != 1 ||
                preserved.Lyrics[0].SynchronizedLyrics.Count != 3)
                throw new Exception($"Existing tags were cleared during partial update for {ext}");

            preserved.EmbeddedPictures.Add(PictureInfo.fromBinaryData(MinimalPng, PictureInfo.PIC_TYPE.Back));
            if (!preserved.Save() || !new Track(result.FilePath).EmbeddedPictures.Any(p => p.PicType == PictureInfo.PIC_TYPE.Back))
                throw new Exception($"Missing back cover fixture for {ext}");
            if (!MusicDownloadTagWriter.TryWriteFile(result.FilePath, ext, resolvedTags, default))
                throw new Exception($"Cover refresh failed for {ext}");
            var pictures = new Track(result.FilePath).EmbeddedPictures;
            if (pictures.Count(p => p.PicType == PictureInfo.PIC_TYPE.Front) != 1 ||
                !pictures.Any(p => p.PicType == PictureInfo.PIC_TYPE.Back))
                throw new Exception($"Cover refresh lost other embedded pictures for {ext}");
        }

        // Unreadable / non-audio bytes must fail tagging cleanly without corrupting the file or leaving .tag files.
        string syntheticWav = Path.Combine(folder, "synthetic.wav");
        var dummyWav = new byte[1024];
        "RIFF"u8.CopyTo(dummyWav);
        "WAVE"u8.CopyTo(dummyWav.AsSpan(8));
        await File.WriteAllBytesAsync(syntheticWav, dummyWav);
        if (MusicDownloadTagWriter.TryWriteFile(syntheticWav, "wav", resolvedTags, default) ||
            !File.ReadAllBytes(syntheticWav).SequenceEqual(dummyWav) ||
            Directory.GetFiles(folder, "*.tag").Length != 0)
            throw new Exception("Invalid audio container was modified or left staging artifacts");

        // Cancellation inside the copy loop happens after CreateNew but before ATL opens the stream.
        try
        {
            MusicDownloadTagWriter.TryWriteFile(syntheticWav, "wav", resolvedTags, new CancellationToken(canceled: true));
            throw new Exception("Expected tag copy cancellation");
        }
        catch (OperationCanceledException) { }
        string staging = syntheticWav + ".tag";
        if (File.Exists(staging) || !File.ReadAllBytes(syntheticWav).SequenceEqual(dummyWav))
            throw new Exception("Canceled tag copy leaked a staging file or changed the source");
        File.WriteAllText(staging, "other");
        if (MusicDownloadTagWriter.TryWriteFile(syntheticWav, "wav", resolvedTags, default) ||
            File.ReadAllText(staging) != "other") throw new Exception("Deleted a staging file owned by another operation");
        File.Delete(staging);

        // Cancellation during finalize must delete temp files and commit nothing.
        int beforeCount = Directory.GetFiles(folder).Length;
        using var cts = new CancellationTokenSource();
        try
        {
            var mp3 = CreateMinimalMp3();
            await MusicDownloadTransfer.SaveAsync(
                ["320k"], "320k", folder, "cancelled",
                (q, _) => Task.FromResult<ResolvedMediaStream?>(new ResolvedMediaStream(
                    new Uri("https://offline.invalid/c.mp3"), "GET", new Dictionary<string, string>(), false,
                    mp3.Length, "", null, "mp3", null, false, Quality: q)),
                (_, _) =>
                {
                    var message = new HttpResponseMessage(HttpStatusCode.OK);
                    var stream = new MemoryStream(mp3);
                    message.Content = new StreamContent(stream);
                    return Task.FromResult(new WebDavResponse(message, stream, new SemaphoreSlim(0, 1), null));
                },
                _ => Task.CompletedTask, sink, cts.Token,
                (_, _, ct) => { cts.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
            throw new Exception("Expected cancellation during finalize");
        }
        catch (OperationCanceledException) { }
        if (Directory.GetFiles(folder).Length != beforeCount)
            throw new Exception("Finalize cancellation left partial files behind");

        Console.WriteLine("PASS download tag writing (MP3/FLAC, cover, bilingual LRC, preservation, safe fallback and cancel cleanup)");
    }
}
