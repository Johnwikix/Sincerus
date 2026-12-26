using System.Diagnostics;
using BassPlayerIpc.Shared;

// Talks only to the test process. No streams, output switches, user media or system configuration changes.
internal static class ControlProbe
{
    internal static int Run(string path)
    {
        string player = Path.GetFullPath(path);
        string scope = "control-" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable("ORIGINALSOUND_IPC_SCOPE", scope);
        if (IpcConstants.Scope != "_" + scope) throw new InvalidOperationException("Missing isolated IPC scope.");
        using var alive = new Mutex(true, IpcConstants.ClientAliveMutexName);
        using var server = Process.Start(new ProcessStartInfo(player)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(player)!,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Could not launch test process.");
        server.BeginOutputReadLine();
        server.BeginErrorReadLine();
        try
        {
            using var timeout = new CancellationTokenSource(30000);
            using var pipe = PipeCommandClient.ConnectAsync(IpcConstants.ControlPipeName, timeout.Token).GetAwaiter().GetResult();
            byte[] response = new byte[IpcConstants.MaxResponseSize];
            int Send(CommandId command, byte[] request, MessageTypeId expected)
            {
                var reply = pipe.RequestAsync(command, request, response, timeoutMs: 10000, token: timeout.Token).GetAwaiter().GetResult();
                if (reply.Type != expected) throw new Exception($"Unexpected response to {command}: {reply.Type}");
                return reply.Length;
            }

            int old = Send(CommandId.GetDspState, [], MessageTypeId.DspState);
            if (old != DspProtocol.StateSize) throw new Exception("Legacy shape changed");
            foreach (bool enabled in new[] { false, true })
            {
                byte[] settings = new byte[DspProtocol.SettingsSize];
                DspProtocol.WriteSettings(settings, new() { IsEnabled = enabled });
                Send(CommandId.UpdateDsp, settings, MessageTypeId.Success);
                int length = Send(CommandId.GetDspState, [OutputEvidence.Request], MessageTypeId.DspState);
                var evidence = OutputEvidence.Read(response.AsSpan(0, length));
                if (evidence.State.IsEnabled != enabled || evidence.PlaybackId != 0 ||
                    evidence.State.ConfirmedOutput != null || evidence.SessionRate != 0)
                    throw new Exception("Unconfirmed DSP change or fabricated stream");
            }

            foreach (bool asio in new[] { false, true })
            {
                int count = 0, defaults = 0;
                HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
                for (byte page = 0; ; page++)
                {
                    int length = Send(asio ? CommandId.GetAsioDevices : CommandId.GetWasapiDevices, [page, 1],
                        asio ? MessageTypeId.AsioDevices : MessageTypeId.WasapiDevices);
                    var payload = response.AsSpan(0, length);
                    var header = BinarySerializer.ReadDeviceListPageHeader(payload);
                    if (header.Item1 != page || header.Item2 <= page || header.Item3 > 1) throw new Exception("Invalid page");
                    if (header.Item3 == 1)
                    {
                        int offset = BinarySerializer.DeviceListPageHeaderSize;
                        var (index, _, size) = BinarySerializer.ReadDeviceEntry(payload[offset..]);
                        offset += size;
                        var (owner, endpoint, bytes) = BinarySerializer.ReadDeviceEntry(payload[offset..]);
                        offset += bytes;
                        if (owner != index || string.IsNullOrWhiteSpace(endpoint) || !ids.Add(endpoint) ||
                            payload.Length != offset + 1 || payload[offset] > 1 ||
                            asio && !endpoint.StartsWith("asio:", StringComparison.Ordinal))
                            throw new Exception("Endpoint identity or default flag missing");
                        defaults += payload[offset];
                        count++;
                    }
                    if (header.Item2 == page + 1) break;
                }
                if (defaults > 1 || asio && defaults != 0) throw new Exception("Ambiguous default");
                Console.WriteLine($"PASS {(asio ? "ASIO" : "WASAPI")} devices={count} defaults={defaults}");
            }
            Console.WriteLine("PASS legacy and extended replies, idle DSP bypass and restore, no stream opened");
            return 0;
        }
        finally
        {
            alive.ReleaseMutex();
            if (!server.WaitForExit(10000))
            {
                server.Kill();
                server.WaitForExit();
                throw new Exception("Test player did not release resources");
            }
        }
    }
}
