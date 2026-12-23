using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using BassPlayerIpc.Shared;

internal static class MqaCoreProbe
{
    public static int Run(string[] args)
    {
        try
        {
            if (args.Length != 11 || args[0] != "--mqa-core" || args[10] != "--isolated-unity"
                || args[3] is not ("WasapiExclusiveEvent" or "WasapiExclusivePush")
                || !args[4].StartsWith("{0.0.0.00000000}.{", StringComparison.Ordinal)
                || !Guid.TryParseExact(args[4][17..], "B", out _))
                throw new ArgumentException("--mqa-core PLAYER SOURCE MODE ENDPOINT CORE.wav PCM_SHA256 NEW_DIRECTORY SOURCE_SHA256 DEVICE_NAME --isolated-unity");

            string file = Path.GetFullPath(args[2]);
            string capture = Path.GetFullPath(args[7]);
            if (!File.Exists(file) || Directory.Exists(capture))
                throw new IOException("Expected an existing source and a new capture directory");
            using var source = File.OpenRead(file);
            if (!SHA256.HashData(source).AsSpan().SequenceEqual(Convert.FromHexString(args[8])))
                throw new InvalidDataException("Source hash mismatch");
            using var reference = File.OpenRead(args[5]);
            Span<byte> header = stackalloc byte[44];
            reference.ReadExactly(header);
            int rate = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
            if (rate is not (88200 or 96000) || !header[..4].SequenceEqual("RIFF"u8)
                || !header[8..16].SequenceEqual("WAVEfmt "u8) || !header[36..40].SequenceEqual("data"u8)
                || BinaryPrimitives.ReadInt32LittleEndian(header[16..]) != 16
                || BinaryPrimitives.ReadInt32LittleEndian(header[20..]) != 0x20001
                || BinaryPrimitives.ReadInt32LittleEndian(header[32..]) != 0x180006
                || BinaryPrimitives.ReadUInt32LittleEndian(header[40..]) != reference.Length - 44
                || (reference.Length - 44) % 6 != 0 || reference.Length <= 44
                || !SHA256.HashData(reference).AsSpan().SequenceEqual(Convert.FromHexString(args[6])))
                throw new InvalidDataException("Expected pinned stereo PCM24 Core WAV");
            reference.Position = 44;
            capture = Path.Combine(capture, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(capture);
            Console.WriteLine($"[mqa-core] capture={capture}");
            string player = Path.GetFullPath(args[1]);
            string scope = "core-" + Guid.NewGuid().ToString("N");
            Environment.SetEnvironmentVariable("ORIGINALSOUND_IPC_SCOPE", scope);
            using var mutex = new Mutex(true, IpcConstants.ClientAliveMutexName);
            var start = new ProcessStartInfo(player)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(player)!,
            };
            start.Environment["AP_MQA_CORE_FILE"] = file;
            start.Environment["AP_MQA_CORE_ENDPOINT"] = args[4];
            start.Environment["AP_MQA_CAPTURE_DIR"] = capture;
            start.Environment.Remove("AP_DUMP");
            using var server = Process.Start(start) ?? throw new IOException("Cannot start player");
            try
            {
                RunSession(mutex, server, file, args[3], args[4], args[9], capture, rate, (reference.Length - 44) / 6);
            }
            finally
            {
                if (!server.WaitForExit(5000))
                {
                    server.Kill();
                    server.WaitForExit();
                    throw new TimeoutException("Player did not stop");
                }
            }
            if (server.ExitCode != 0) throw new InvalidOperationException($"Player exit {server.ExitCode}");
            Compare(reference, capture, rate);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[mqa-core] {ex.Message}");
            return 1;
        }
    }

    private static void RunSession(Mutex mutex, Process server, string file, string mode, string endpoint, string deviceName, string capture, int rate, long frames)
    {
        using var timeout = new CancellationTokenSource(10000);
        using var states = PipeStateClient.ConnectAsync(IpcConstants.StatePipeName, timeout.Token).GetAwaiter().GetResult();
        using var commands = PipeCommandClient.ConnectAsync(IpcConstants.ControlPipeName, timeout.Token).GetAwaiter().GetResult();
        using var lifetime = new PlayerLifetime(mutex, server);
        if (commands.InstanceId != states.InstanceId ||
            !File.Exists(Path.Combine(capture, "capability.txt")) ||
            File.ReadAllText(Path.Combine(capture, "capability.txt")) != "MQA_CORE_CAPTURE_V1")
            throw new InvalidOperationException("Missing Core capture capability");
        int ended = 0;
        states.NotificationReceived += (type, _) =>
        {
            if (type == MessageTypeId.PlayEnded) Interlocked.Exchange(ref ended, 1);
        };
        states.Start();
        if (!SpinWait.SpinUntil(() => states.CurrentDspState != null, 5000))
            throw new TimeoutException("Initial DSP state missing");

        byte[] response = new byte[IpcConstants.MaxResponseSize];
        void Send(CommandId command, ReadOnlySpan<byte> payload)
        {
            var (type, _) = commands.RequestAsync(command, payload, response, timeoutMs: 5000).GetAwaiter().GetResult();
            if (type != MessageTypeId.Success) throw new InvalidOperationException($"{command} returned {type}");
        }

        bool found = false;
        Span<byte> request = stackalloc byte[1];
        for (int page = 0; page < 256; page++)
        {
            BinarySerializer.WriteGetDevicesRequest(request, new() { Page = (byte)page });
            var (type, count) = commands.RequestAsync(CommandId.GetWasapiDevices, request, response, timeoutMs: 3000)
                .GetAwaiter().GetResult();
            if (type != MessageTypeId.WasapiDevices) throw new InvalidDataException("WASAPI list unavailable");
            var payload = response.AsSpan(0, count);
            var header = BinarySerializer.ReadDeviceListPageHeader(payload);
            int offset = BinarySerializer.DeviceListPageHeaderSize;
            for (int i = 0; i < header.count; i++)
            {
                var (index, name, bytes) = BinarySerializer.ReadDeviceEntry(payload[offset..]);
                offset += bytes;
                var (idIndex, id, idBytes) = BinarySerializer.ReadDeviceEntry(payload[offset..]);
                offset += idBytes;
                if (!endpoint.Equals(id, StringComparison.OrdinalIgnoreCase)) continue;
                if (found || index != idIndex || !name.Equals(deviceName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Endpoint identity mismatch: {name}");
                found = true;
            }
            if (page + 1 >= header.totalPages) break;
        }
        if (!found) throw new InvalidDataException("Requested endpoint unavailable");

        Span<byte> settings = stackalloc byte[1024];
        int length = BinarySerializer.WriteIpcSetting(settings, new()
        {
            OutputMode = mode, WasapiEndpointId = endpoint, BassOutputDeviceId = -1,
            Latency = 100, Volume = 1, IsFadeEnabled = false, IsDopEnabled = false,
        });
        Send(CommandId.UpdateSettings, settings[..length]);
        Span<byte> dsp = stackalloc byte[DspProtocol.SettingsSize];
        DspProtocol.WriteSettings(dsp, new()
        {
            IsEnabled = false, GaplessPlayback = false, ResampleMode = PcmResampleMode.Source,
        });
        Send(CommandId.UpdateDsp, dsp);
        Span<byte> url = stackalloc byte[BinarySerializer.SetMusicUrlRequestSize];
        length = BinarySerializer.WriteSetMusicUrlRequest(url, new() { Url = file });
        Send(CommandId.SetMusicUrl, url[..length]);
        Span<byte> play = stackalloc byte[BinarySerializer.PlayRequestSize];
        length = BinarySerializer.WritePlayRequest(play, new() { Url = file });
        try
        {
            Send(CommandId.Play, play[..length]);
            var clock = Stopwatch.StartNew();
            long? generation = null;
            while (clock.ElapsedMilliseconds < 4500)
            {
                if (states.CurrentDspState?.State is { } state && state.OutputGeneration > 0)
                {
                    // EOF clears ActualOutput immediately before publishing PlayEnded.
                    bool naturalEnd = frames <= rate * 3L && generation.HasValue
                        && state.ActualOutput == ActualOutputMode.None
                        && SpinWait.SpinUntil(() => Volatile.Read(ref ended) != 0, 500);
                    generation ??= state.OutputGeneration;
                    if (generation != state.OutputGeneration || (!naturalEnd && state.ActualOutput != ActualOutputMode.Exclusive)
                        || state.SampleRate != rate || !endpoint.Equals(state.OutputDeviceId, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Unexpected output {state.ActualOutput}/{state.SampleRate}/{state.OutputDeviceId}");
                    bool finished = frames <= rate * 3L ? Volatile.Read(ref ended) != 0
                        : states.TryGetProgress(out var progress) && progress.Playing && progress.CurrentMs >= 3000;
                    if (finished)
                    {
                        Console.WriteLine($"[mqa-core] {mode} {endpoint} {rate} Hz generation={generation} elapsed={clock.ElapsedMilliseconds}ms");
                        return;
                    }
                }
                Thread.Sleep(10);
            }
            throw new TimeoutException("No matching active output or progress");
        }
        finally { Send(CommandId.MusicEnd, []); }
    }

    // Keep both pipes alive while the player observes client exit and drains its capture.
    private sealed class PlayerLifetime(Mutex mutex, Process server) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            server.WaitForExit(2000);
        }
    }

    private static void Compare(Stream reference, string capture, int rate)
    {
        var info = File.ReadLines(Path.Combine(capture, "capture.txt")).Select(line => line.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => pair[1]);
        int frames = int.Parse(info["Frames"]);
        string format = info["Format"];
        if (info["Failed"] != "0" || info["Underruns"] != "0" || int.Parse(info["SampleRate"]) != rate
            || frames < Math.Min(3L * rate, (reference.Length - 44) / 6) || frames > 12 * rate)
            throw new InvalidDataException("Incomplete or invalid capture");
        byte[] expected = new byte[frames * 6];
        reference.ReadExactly(expected);
        byte[] decoded = File.ReadAllBytes(Path.Combine(capture, "decode.pcm"));
        byte[] output = File.ReadAllBytes(Path.Combine(capture, "endpoint.pcm"));
        int stride = format == "Pcm24Packed" ? 3 : 4;
        if (!decoded.AsSpan().SequenceEqual(expected) || output.Length != frames * 2 * stride)
            throw new InvalidDataException($"Decode mismatch or wrong size, frames={frames}, decode={decoded.Length}, endpoint={output.Length}");
        for (int i = 0; i < frames * 2; i++)
        {
            int offset = i * 3;
            int sample = (expected[offset] << 8) | (expected[offset + 1] << 16) | (expected[offset + 2] << 24);
            var value = output.AsSpan(i * stride, stride);
            bool match = format switch
            {
                "Pcm24Packed" => value.SequenceEqual(expected.AsSpan(offset, 3)),
                "Pcm24In32" or "Pcm32" => BinaryPrimitives.ReadInt32LittleEndian(value) == sample,
                "Float32" => BinaryPrimitives.ReadSingleLittleEndian(value) == sample / 2147483648f,
                _ => throw new InvalidDataException($"Unexpected endpoint format {format}"),
            };
            if (!match) throw new InvalidDataException($"Endpoint mismatch frame={i / 2} channel={i % 2}");
        }
        Console.WriteLine($"[mqa-core] PREFIX_MATCH frames={frames} format={format} pcm24={Convert.ToHexString(SHA256.HashData(expected))}");
    }
}
