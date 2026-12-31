using System.Net;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace SourcePluginRegression;

internal sealed class DownloadTransferChecks : IProgress<MusicDownloadProgress>
{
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
    }
}
