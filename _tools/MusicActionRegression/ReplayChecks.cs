using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using BassPlayerIpc.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

internal sealed partial class Fixture
{
    private const string ReplayKey = "fixture:Tone/48";
    private const string ReplayMetadata = "{\"take\":2}";

    private async Task SaveReplayTrackAsync()
    {
        var target = new MusicActionTarget(Online: new(a.Id, "fixture", "track", ReplayKey),
            Stamp: MusicIdentityResolver.CaptureStamp(a),
            Track: new("M09 tone", "Local fixture", "Test", "", ReplayMetadata, 8000, "wav"));
        var receipt = await actions.AddToPlaylistAsync(new[] { target }, new(NewName: "M09 replay"));
        Check(receipt.Items.Single() is { Status: MusicActionStatus.Applied, MusicId: > 0, EntryId: > 0 },
            "M09 materialized the selected version and added one persistent entry");
    }

    internal static async Task CheckReplayAsync(SQLiteAsyncConnection database, string player)
    {
        var entry = (await database.QueryAsync<PlayListMusic>(
            "SELECT m.* FROM PlayListMusic m JOIN PlayList p ON p.Id=m.PlayListId WHERE p.Name='M09 replay'")).Single();
        var track = (await database.QueryAsync<RemoteTrack>("SELECT * FROM RemoteTrack WHERE MusicId=?", entry.MusicId)).Single();
        var source = await database.GetAsync<WebDavSource>(track.SourceId);
        var music = await database.GetAsync<Music>(entry.MusicId);
        Check(source.Enabled && source.EffectiveProviderId == "fixture" && music.SourceId == source.Id &&
            music.SongId == entry.SongId && track.SeenRun == "ondemand", "M09 reopened exact source, version and song");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        byte[] wave = MakeTone();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var origin = builder.Build();
        origin.MapGet("/tone.wav", () => Results.File(wave, "audio/wav", enableRangeProcessing: true));
        await origin.StartAsync(token);
        var endpoint = new Uri(new Uri(origin.Urls.Single()), "tone.wav");
        await CheckStoredGuardsAsync(source, track, endpoint, token);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        using var slots = new SemaphoreSlim(4);
        int resolves = 0;
        var opener = ExpiringStreamOpener.ForStoredTrack(source, track, () => "auto",
            (externalId, quality, metadata, reason, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                Check(externalId == ReplayKey && quality == "auto" && metadata == ReplayMetadata && reason == "play",
                    "M09 resolver receives stored external ID, original metadata, quality and reason");
                Interlocked.Increment(ref resolves);
                return Task.FromResult(new ResolvedMediaStream(endpoint, "GET", new Dictionary<string, string>(),
                    true, wave.Length, "", null, ".wav", null, false));
            }, async (media, from, to, foreground, ct) =>
            {
                await slots.WaitAsync(ct);
                HttpResponseMessage? response = null;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, media.Url);
                    if (from.HasValue) request.Headers.Range = new RangeHeaderValue(from, to);
                    response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (response.StatusCode != HttpStatusCode.PartialContent) throw new IOException("Missing range support");
                    return new WebDavResponse(response, await response.Content.ReadAsStreamAsync(ct), slots, null);
                }
                catch { response?.Dispose(); slots.Release(); throw; }
            });
        var audio = new WebDavEntry(track.Href, "tone.wav", false, wave.Length, "", null);
        await using var session = await RemoteReadSession.CreateAsync(opener.OpenAsync, audio, new(),
            "fixture-only", probeRange: true, token, allowCache: false);
        await using var bridge = new WebDavPlaybackBridge(session);
        bridge.Start();
        bridge.SetPlaying(true);
        await Task.Run(() => WithNativePlayer(player, bridge, token), token);
        Check(resolves == 1 && session.NetworkBytes > 0 && bridge.Error is null,
            $"M09 one resolution and {session.NetworkBytes} streamed bytes through the real bridge");
    }

    private static async Task CheckStoredGuardsAsync(WebDavSource source, RemoteTrack track, Uri endpoint, CancellationToken token)
    {
        var reasons = new List<string>();
        int reads = 0;
        ExpiringStreamOpener Create(RemoteTrack remote) => ExpiringStreamOpener.ForStoredTrack(
            source, remote, () => "auto",
            (key, quality, metadata, reason, _) =>
            {
                if (key != ReplayKey || metadata != ReplayMetadata || quality != "auto")
                    throw new InvalidOperationException("Refresh lost the saved track identity");
                reasons.Add(reason);
                return Task.FromResult(new ResolvedMediaStream(endpoint, "GET", new Dictionary<string, string>(),
                    true, 44, "", null, ".wav", null, false));
            },
            (_, _, _, _, _) =>
            {
                reads++;
                throw new WebDavException("RequestFailed", HttpStatusCode.Gone);
            });
        try
        {
            Create(new RemoteTrack { SourceId = source.Id + 1, Href = track.Href });
            throw new InvalidOperationException("Mismatched source was accepted");
        }
        catch (WebDavException ex) when (ex.Code == "SourceUnavailable")
        {
            Check(reasons.Count == 0 && reads == 0, "M09 source mismatch rejected before resolution");
        }
        var opener = Create(track);
        try
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await opener.OpenAsync(0, 0, true, cancelled.Token);
            throw new InvalidOperationException("Cancelled open was accepted");
        }
        catch (OperationCanceledException)
        {
            Check(reasons.Count == 0 && reads == 0, "M09 pre-cancelled open skipped resolver and transport");
        }
        try
        {
            await opener.OpenAsync(0, 0, true, token);
            throw new InvalidOperationException("Expired stream reported success");
        }
        catch (WebDavException ex) when (ex.Status == HttpStatusCode.Gone)
        {
            Check(reasons is ["play", "expired"] && reads == 2, "M09 simulated 410 refreshes original identity once");
        }
    }

    private static byte[] MakeTone(int hertz = 440)
    {
        const int rate = 48000, length = rate * 8 * 4;
        using var stream = new MemoryStream(length + 44);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(length + 36); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)2);
        writer.Write(rate); writer.Write(rate * 4); writer.Write((short)4); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(length);
        for (int i = 0; i < rate * 8; i++)
        {
            short sample = (short)(Math.Sin(2 * Math.PI * hertz * i / rate) * 1000);
            writer.Write(sample);
            writer.Write(sample);
        }
        return stream.ToArray();
    }

    // The mutex is thread-affine. Keep ownership on this worker until both native pipes have been drained.
    private static void WithNativePlayer(string player, WebDavPlaybackBridge bridge, CancellationToken token)
    {
        if (IpcConstants.Scope.Length == 0 || IpcConstants.Scope != "_" + Environment.GetEnvironmentVariable("ORIGINALSOUND_IPC_SCOPE"))
            throw new InvalidOperationException("Missing isolated IPC scope");
        using var mutex = new Mutex(true, IpcConstants.ClientAliveMutexName, out var own);
        if (!own) throw new InvalidOperationException("Isolated IPC scope unavailable");
        try
        {
            var options = new ProcessStartInfo(player)
            {
                WorkingDirectory = Path.GetDirectoryName(player)!, UseShellExecute = false, CreateNoWindow = true
            };
            using var process = Process.Start(options) ?? throw new InvalidOperationException("Audio player failed to start");
            try
            {
                PlayThroughIpcAsync(bridge, token).GetAwaiter().GetResult();
                Check(process.WaitForExit(10000) && process.ExitCode == 0, "M09 native player exited after pipe disconnect");
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(); }
            }
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static async Task PlayThroughIpcAsync(WebDavPlaybackBridge bridge, CancellationToken token)
    {
        using var control = await PipeCommandClient.ConnectAsync(IpcConstants.ControlPipeName, token);
        using var state = await PipeStateClient.ConnectAsync(IpcConstants.StatePipeName, token);
        Check(state.InstanceId == control.InstanceId, "M09 private native pipe pair");
        state.Start();
        byte[] settings = new byte[1024], reply = new byte[IpcConstants.MaxResponseSize];
        int size = BinarySerializer.WriteIpcSetting(settings, new()
        {
            OutputMode = "WasapiShared", BassOutputDeviceId = -1, Latency = 100, Volume = 0,
            DsdGain = 6, DsdPcmFreq = 88200
        });
        var (status, _) = await control.RequestAsync(CommandId.UpdateSettings, settings.AsSpan(0, size), reply, token: token);
        Check(status == MessageTypeId.Success, "M09 player-local mute, no system volume changes");
        await using var stream = new StreamingClient();
        var id = Guid.NewGuid();
        var source = new PlaybackSource
        {
            Kind = PlaybackSourceKind.Http, Location = bridge.Location, ResourceId = "saved-version",
            FileExtension = ".wav", CanSeek = bridge.CanSeek
        };
        Check((await stream.PrepareAsync(source, id, token)).Accepted && (await stream.PlayAsync(id, token)).Accepted,
            "M09 native HTTP stream prepared and played");
        var first = await ProgressAsync(250);
        var second = await ProgressAsync(first.PositionMs + 350);
        Check(second.DurationMs is >= 7990 and <= 8010 && second.CanSeek,
            $"M09 decoded duration {second.DurationMs} ms, progress {first.PositionMs} -> {second.PositionMs} ms");
        Check((await stream.SeekAsync(id, 4300, 1, token)).Accepted, "M09 seek accepted");
        var after = await ProgressAsync(4600);
        Check(after.SeekId == 1 && after.PositionMs < 7000, $"M09 resumed at {after.PositionMs} ms after seeking");
        Check((await stream.StopAsync(id, token)).Accepted, "M09 stop acknowledged");

        async Task<StreamReply> ProgressAsync(long minimum)
        {
            while (true)
            {
                await Task.Delay(35, token);
                var current = await stream.StatusAsync(id, token);
                if (current.Phase == StreamPhase.Playing && current.PositionMs >= minimum) return current;
                if (!current.Accepted || current.Phase is StreamPhase.Failed or StreamPhase.Ended)
                    throw new InvalidOperationException($"Unexpected playback phase {current.Phase}");
            }
        }
    }
}
