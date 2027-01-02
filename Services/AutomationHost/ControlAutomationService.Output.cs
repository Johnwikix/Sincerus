using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BassPlayerIpc.Shared;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Automation;

public sealed partial class ControlAutomationService
{
    private sealed record Device(string Backend, int Index, string Name, string Endpoint, bool Default, long Generation);

    private async Task<List<Device>> EnumerateAsync(string? backend, CancellationToken token)
    {
        List<Device> result = [];
        foreach (string kind in new[] { "wasapi", "asio" })
        {
            if (backend != null && backend != kind) continue;
            token.ThrowIfCancellationRequested();
            IReadOnlyList<(int id, string name, string endpoint)> list;
            try { list = await ipc.GetOutputDeviceOptionsAsync(kind == "asio", refresh: true); }
            catch (InvalidOperationException) { throw new InvalidDataException("not_ready"); }
            if (!ipc.IsConnected || list is not IpcService.DeviceOptions options)
                throw new InvalidDataException("not_ready");
            foreach (var item in options)
            {
                if (string.IsNullOrEmpty(item.endpoint)) continue;
                result.Add(new(kind, item.id, item.name, item.endpoint, item.endpoint == options.DefaultEndpoint, options.Generation));
            }
        }
        return result;
    }

    private async Task<Reply> DevicesAsync(ControlCommand control, CancellationToken token)
    {
        var devices = await EnumerateAsync(control.Backend, token);
        long epoch = ControlActions.Epoch;
        return new("ok", Output: new(Devices: devices.Select(d =>
            new DeviceSummary(ControlActions.DeviceKey(d.Endpoint, epoch), d.Name, d.Backend, d.Default, true)).ToList(),
            Enumeration: devices.Count == 0 ? 0 : devices.Max(d => d.Generation)));
    }

    private async Task<Device> ResolveAsync(string key, CancellationToken token)
    {
        var matches = (await EnumerateAsync(null, token)).Where(d => ControlActions.Matches(key, d.Endpoint)).ToList();
        return matches.Count == 1 ? matches[0] : throw new InvalidDataException(matches.Count == 0 ? "not_found" : "state_conflict");
    }

    private static string Mode(string mode) => mode switch
    {
        "WasapiExclusivePush" => "exclusive-push",
        "WasapiExclusiveEvent" => "exclusive-event",
        "WasapiShared" => "shared",
        "ASIO" => "asio",
        _ => "default"
    };

    private static DeviceSelection Requested() => new(
        string.IsNullOrEmpty(AppSettings.WasapiEndpointId) || AppSettings.OutputMode == "DirectSound"
            ? null : ControlActions.DeviceKey(AppSettings.WasapiEndpointId, ControlActions.Epoch),
        AppSettings.DeviceName, Mode(AppSettings.OutputMode));

    private static FormatEvidence? Stream(OutputStreamFormat? format, string name) => format is { } value && value != default
        ? new(name, Positive(value.SampleRate), Positive(value.Channels), Positive(value.ValidBits),
            Positive(value.ContainerBits), value.Encoding == OutputSampleEncoding.Unknown ? null : value.Encoding.ToString()) : null;

    private static int? Positive(int value) => value > 0 ? value : null;

    private OutputControlResult Present(OutputEvidence evidence, bool diagnostics)
    {
        var state = evidence.State;
        var stream = state.ConfirmedOutput;
        string mode = state.ActualOutput switch
        {
            ActualOutputMode.Asio => "asio",
            ActualOutputMode.Exclusive => stream?.ExclusivePush == true ? "exclusive-push" : "exclusive-event",
            ActualOutputMode.Shared => "shared",
            _ => "none"
        };
        var actual = stream == null || mode == "none" ? null : new DeviceSelection(
            string.IsNullOrEmpty(state.OutputDeviceId) ? null : ControlActions.DeviceKey(state.OutputDeviceId, ControlActions.Epoch),
            stream.Value.DeviceName ?? "", mode);
        var result = new OutputControlResult(Requested: Requested(), Actual: actual, Transport: stream?.Transport.ToString(),
            ConfirmedStream: Stream(stream?.Stream, "audio-client"), SharedMix: Stream(stream?.SharedMix, "system-mix"),
            DsdBitRate: Positive(stream?.DsdBitRate ?? 0), OutputGeneration: state.OutputGeneration,
            PlaybackId: evidence.PlaybackId > 0 ? evidence.PlaybackId : null);
        if (!diagnostics) return result;
        var playback = app.State.Playback;
        var track = evidence.PlaybackId > 0 && playback.MatchesLocalPresentation(evidence.PlaybackId)
            ? playback.DisplayedPlaybackMusic : null;
        var source = track == null ? null : new FormatEvidence("library-metadata", Positive(track.SampleRate),
            Positive(track.Channel), Positive(track.BitDepth));
        FormatEvidence? decoder = evidence.DecoderInputRate > 0 ? new("decoder", evidence.DecoderInputRate) : null;
        FormatEvidence? resampler = evidence.DecoderOutputRate > 0 ? new("decoder-output", evidence.DecoderOutputRate) : null;
        FormatEvidence? dsp = state.RenderKind == 0 && evidence.SessionRate > 0
            ? new("pcm-session", evidence.SessionRate, Positive(state.Channels)) : null;
        List<string> unknown = [];
        if (source == null) unknown.Add("source");
        if (decoder == null) unknown.Add("decoder");
        if (resampler == null) unknown.Add("resampler");
        if (dsp == null) unknown.Add("dsp");
        if (result.ConfirmedStream == null) unknown.Add("confirmedStream");
        if (result.SharedMix == null) unknown.Add("sharedMix");
        bool? changed = source?.SampleRate is int input && result.ConfirmedStream?.SampleRate is int client
            ? input != client : null;
        return result with
        {
            Source = source, Decoder = decoder, Resampler = resampler, Dsp = dsp, Unknown = unknown.ToArray(),
            SampleRateChanged = changed, ChangeStage = decoder != null && resampler != null && decoder.SampleRate != resampler.SampleRate
                ? "decoder-resampler" : "unknown"
        };
    }

    private async Task<Reply> SelectAsync(ControlCommand control, Registration grant, OutputEvidence previous, CancellationToken token)
    {
        var baseline = Requested();
        var device = await ResolveAsync(control.DeviceId!, token);
        string mode = (device.Backend, control.OutputMode) switch
        {
            ("asio", null or "asio") => "ASIO",
            ("wasapi", null or "shared") => "WasapiShared",
            ("wasapi", "exclusive-event") => "WasapiExclusiveEvent",
            ("wasapi", "exclusive-push") => "WasapiExclusivePush",
            _ => throw new InvalidDataException("invalid_arguments")
        };
        var request = new DeviceSelection(control.DeviceId, device.Name, Mode(mode));
        var current = await ReadEvidenceAsync(token);
        if (baseline != Requested() || current.State.OutputGeneration != previous.State.OutputGeneration ||
            current.PlaybackId != previous.PlaybackId) throw new InvalidDataException("state_conflict");
        bool reopen = AppSettings.OutputMode != mode || !string.Equals(AppSettings.WasapiEndpointId,
            device.Endpoint, StringComparison.OrdinalIgnoreCase);
        var preview = Present(current, false) with { Requested = request, ReopensStream = reopen && current.State.ConfirmedOutput != null };
        CheckWrite(grant, token);
        if (!database.CanSaveAudioPreferences) throw new IOException();
        if (control.DryRun == true) return new("ok", DryRun: true, Output: preview);
        output.SelectVerified(mode, device.Index, device.Name, device.Endpoint);
        bool saved = false;
        var latest = preview;
        try
        {
            await database.FlushSettingsAsync();
            saved = AppSettings.OutputMode == mode && AppSettings.WasapiEndpointId == device.Endpoint;
            long until = Environment.TickCount64 + 4500;
            do
            {
                var next = await ReadEvidenceAsync(token);
                var observed = latest = Present(next, false);
                bool newOutput = next.State.OutputGeneration > current.State.OutputGeneration;
                bool same = string.Equals(next.State.OutputDeviceId, device.Endpoint, StringComparison.OrdinalIgnoreCase)
                    && observed.Actual?.OutputMode == request.OutputMode;
                bool effective = (!reopen || newOutput) && same && next.PlaybackId == current.PlaybackId;
                if (effective || newOutput && observed.Actual != null || current.State.ConfirmedOutput == null || !saved)
                {
                    bool deferred = current.State.ConfirmedOutput == null && observed.Actual == null;
                    return new(saved && (effective || deferred) ? "ok" : "state_conflict", Output: observed with
                    {
                        Requested = request, Saved = saved, Effective = effective, ReopensStream = preview.ReopensStream,
                        Fallback = newOutput && observed.Actual != null && !same,
                        Reason = effective ? null : deferred ? "next_stream" : "output_changed"
                    });
                }
                await Task.Delay(75, token);
            } while (Environment.TickCount64 < until);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException) { }
        return new(saved ? "state_conflict" : "storage_error", Output: latest with
        {
            Requested = request, Effective = false, ReopensStream = preview.ReopensStream,
            Saved = saved, Reason = saved ? "unconfirmed" : "save_unconfirmed"
        });
    }
}
