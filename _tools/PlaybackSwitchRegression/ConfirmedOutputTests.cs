using AudioPlayer.Interop;
using WinUIMusicPlayer.Services;
using BassPlayerIpc.Shared;

internal static unsafe partial class Program
{
    private static void RunConfirmedOutputTests()
    {
        Run("Output: device details and formats survive IPC, and v9 does not infer a format", CheckOutputStateProtocol);
        Run("Output: enumeration failures and empty device pages are distinct", CheckDeviceErrors);
        Run("Output: DSP bypass confirms only the same stream after expected rebuild", CheckDspRebuild);
        Run("Output: explicit stop hides the last negotiated device with the stream still retained", CheckStoppedOutput);
    }

    private delegate void DeviceHandler(MessageTypeId type, ref (int, string, string, bool)[]? cache,
        Func<(int, string, string, bool)[]> enumerate, ReadOnlySpan<byte> payload);

    private static void CheckDeviceErrors()
    {
        using var service = new AudioPlayer.PlayerIpcService();
        var server = typeof(AudioPlayer.PlayerIpcService);
        var handle = server.GetMethod("HandleGetDevices", Private)!.CreateDelegate<DeviceHandler>(service);
        (int, string, string, bool)[]? cache = null;
        void Scan(Func<(int, string, string, bool)[]> enumerate, bool extended)
        {
            handle(MessageTypeId.WasapiDevices, ref cache, enumerate, extended ? [0, 1] : [0]);
            var type = (MessageTypeId)server.GetField("_responseType", Private)!.GetValue(service)!;
            var buffer = (byte[])server.GetField("_responseBuffer", Private)!.GetValue(service)!;
            int length = (int)server.GetField("_responseLength", Private)!.GetValue(service)!;
            AudioControlEvidence.CheckEnumeration(type, buffer.AsSpan(0, length));
            Require(type == MessageTypeId.WasapiDevices && BinarySerializer.ReadDeviceListPageHeader(buffer) == (0, 1, 0),
                "missing empty enumeration page");
        }

        Scan(() => [], true);
        Scan(() => throw new UnauthorizedAccessException(), false);
        bool denied = false, failed = false;
        try { Scan(() => throw new UnauthorizedAccessException(), true); }
        catch (UnauthorizedAccessException) { denied = true; }
        try { Scan(() => throw new InvalidOperationException(), true); }
        catch (InvalidDataException ex) when (ex.Message == "device_failed") { failed = true; }
        Require(denied && failed, "failed WASAPI scan was treated as zero devices");
    }

    private static void CheckDspRebuild()
    {
        var old = new DspState(0, false, 2, 0, 0, 0, OutputDeviceId: "endpoint", OutputGeneration: 40,
            ActualOutput: ActualOutputMode.Shared)
        {
            ConfirmedOutput = new("Speakers", OutputTransport.Pcm, new(96000, 2, 32, 32, OutputSampleEncoding.Float))
        };
        var before = new OutputEvidence(old, 101, 44100, 96000, 96000);
        var current = old with { OutputGeneration = 52, IsEnabled = false };
        var after = before with { State = current, SessionRate = 44100 };
        foreach (DspSettings settings in new DspSettings[]
                 { new() { TruePeakLimiterEnabled = true }, new() { ResampleMode = PcmResampleMode.Fixed }, new() { PlaybackRate = 1.5 } })
        {
            bool Matches(OutputEvidence next) => AudioControlEvidence.MatchesDspUpdate(before, next, true, settings, false);
            Require(Matches(after) && !Matches(after with { PlaybackId = 102 }) &&
                !Matches(after with { State = current with { OutputGeneration = 39 } }) &&
                !Matches(after with { State = current with { OutputDeviceId = "other" } }) &&
                !Matches(after with { State = current with { ActualOutput = ActualOutputMode.Exclusive } }) &&
                !Matches(after with { State = current with { ConfirmedOutput = null } }) &&
                !AudioControlEvidence.MatchesDspUpdate(before, after, false, settings, false),
                "DSP rebuild mixed up output generation or occurrence");
        }
    }

    private static void CheckOutputStateProtocol()
    {
        var submitted = new OutputStreamFormat(44100, 2, 32, 32, OutputSampleEncoding.Float);
        var mix = new OutputStreamFormat(48000, 2, 24, 32, OutputSampleEncoding.Integer);
        var details = new ConfirmedAudioOutput("USB 输出设备 🎧", OutputTransport.Pcm, submitted, mix);
        var state = new DspState(0, false, 2, LoudnessStatus.Off, 0, double.NaN,
            SampleRate: 88200, OutputDeviceId: "actual-endpoint", ActualOutput: ActualOutputMode.Shared)
        {
            ConfirmedOutput = details
        };
        var bytes = new byte[DspProtocol.StateSize];
        DspProtocol.WriteState(bytes, state);
        Require(DspProtocol.ReadState(bytes) == state && bytes.Length <= IpcConstants.MaxResponseSize,
            "output details do not survive as part of the response");

        var evidence = new OutputEvidence(state with { OutputGeneration = 73 }, 1254, 96000, 48000, 48000);
        byte[] extended = new byte[OutputEvidence.Size];
        evidence.Write(extended);
        Require(extended.Length <= IpcConstants.MaxResponseSize && OutputEvidence.Read(extended) == evidence,
            "extended state lost its playback occurrence, generation, or rates");
        bool rejected = false;
        try { OutputEvidence.Read(bytes); }
        catch (InvalidDataException) { rejected = true; }
        Require(rejected, "plain DSP response was accepted as correlated evidence");

        bytes[3] = 9;
        var legacy = DspProtocol.ReadState(bytes.AsSpan(0, 320));
        Require(legacy.ActualOutput == ActualOutputMode.Shared && legacy.OutputDeviceId == "actual-endpoint"
            && legacy.ConfirmedOutput == null, "a v9 DSP state invented output format details");

        var carrier = new OutputStreamFormat(176400, 2, 24, 32, OutputSampleEncoding.Integer);
        var longName = string.Concat(Enumerable.Repeat("桌🎧", 90));
        foreach (var detail in new[]
        {
            new ConfirmedAudioOutput(longName, OutputTransport.Dop, carrier, DsdBitRate: 2822400, ExclusivePush: true),
            new ConfirmedAudioOutput("ASIO", OutputTransport.NativeDsd, new(0, 2, 0, 0, OutputSampleEncoding.Unknown), DsdBitRate: 5644800)
        })
        {
            DspProtocol.WriteState(bytes, state with { ConfirmedOutput = detail });
            var received = DspProtocol.ReadState(bytes).ConfirmedOutput!.Value;
            Require(received.DeviceName is { Length: > 0 } && detail.DeviceName!.StartsWith(received.DeviceName, StringComparison.Ordinal),
                "bounded device name was not preserved as valid UTF-8");
            Require(received == (detail with { DeviceName = received.DeviceName }), "bitstream fields changed in transit");
            (evidence with { State = state with { ConfirmedOutput = detail } }).Write(extended);
            Require(OutputEvidence.Read(extended).State.ConfirmedOutput == received, "bitstream evidence changed in transit");
        }
        DspProtocol.WriteState(bytes, state with { ConfirmedOutput = null, ActualOutput = ActualOutputMode.None });
        Require(DspProtocol.ReadState(bytes).ConfirmedOutput == null, "old output details survived in the reused payload");
    }

    private static void CheckStoppedOutput()
    {
        var engine = Engine("WasapiShared");
        Set(engine, "_streamLock", new object());
        var output = new WasapiOutput(false, false);
        var confirmed = new ConfirmedAudioOutput("Actual speakers", OutputTransport.Pcm,
            new(48000, 2, 32, 32, OutputSampleEncoding.Float));
        Set(output, "<DeviceId>k__BackingField", "test-endpoint");
        Set(output, "<ConfirmedOutput>k__BackingField", confirmed);
        Set(engine, "_output", output);
        Require(engine.GetDspState().ConfirmedOutput == confirmed, "live output was omitted");
        engine.MusicEnd();
        var stopped = engine.GetDspState();
        Require(stopped.ActualOutput == ActualOutputMode.None && stopped.ConfirmedOutput == null,
            "stopped output still appeared active");
        Require(stopped.OutputDeviceId == "test-endpoint", "stopping disturbed retained device correction identity");
    }
}
