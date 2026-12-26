using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record ControlCommand(string Command, bool? Background = null, int? WaitMs = null, string? Backend = null,
    string? DeviceId = null, string? OutputMode = null, string? Id = null, string? Name = null,
    bool? Enabled = null, bool? DryRun = null, long? ExpectedStart = null)
{
    internal void Validate(string? requestId)
    {
        static InvalidDataException Bad() => new("invalid_arguments");
        if (requestId != null || WaitMs is < 1 or > 60000 || Backend is not (null or "wasapi" or "asio") ||
            OutputMode is not (null or "shared" or "exclusive-event" or "exclusive-push" or "asio") ||
            Id is { } id && !ValidText(id) || Name is { } name && !ValidText(name) ||
            DeviceId is { } device && !ValidText(device)) throw Bad();
        var allowed = Command switch
        {
            "app status" or "output current" or "output diagnostics" or "dsp presets" => new ControlCommand(Command),
            "app start" => new(Command, Background, WaitMs),
            "app quit" when ExpectedStart is null or > 0 => new(Command, WaitMs: WaitMs, ExpectedStart: ExpectedStart),
            "output devices" => new(Command, Backend: Backend),
            "output select" when DeviceId != null => new(Command, DeviceId: DeviceId, OutputMode: OutputMode, DryRun: DryRun),
            "dsp correction-list" => new(Command, DeviceId: DeviceId),
            "dsp preset-apply" or "dsp correction-apply" when (Id == null) != (Name == null) =>
                new(Command, DeviceId: Command == "dsp correction-apply" ? DeviceId : null, Id: Id, Name: Name, DryRun: DryRun),
            "dsp bypass" when Enabled.HasValue => new(Command, Enabled: Enabled, DryRun: DryRun),
            _ => throw Bad()
        };
        if (this != allowed) throw Bad();
    }

    private static bool ValidText(string value) => value.Length is > 0 and <= 128 &&
        value.Trim() == value && !value.Any(char.IsControl);
}

internal sealed record AppControlResult(string State, bool AutomationReady = false, bool EngineReady = false,
    bool? AlreadyRunning = null, bool? Started = null, bool? Ready = null, bool RequiresInteraction = false,
    bool? Accepted = null, bool? Exited = null);

internal sealed record DeviceSummary(string DeviceId, string Name, string Backend, bool IsDefault, bool Available);
internal sealed record DeviceSelection(string? DeviceId, string Name, string OutputMode);
internal sealed record FormatEvidence(string Evidence, int? SampleRate, int? Channels = null,
    int? ValidBits = null, int? ContainerBits = null, string? Encoding = null);
internal sealed record OutputControlResult(List<DeviceSummary>? Devices = null, long? Enumeration = null,
    DeviceSelection? Requested = null, DeviceSelection? Actual = null, string? Transport = null,
    FormatEvidence? ConfirmedStream = null, FormatEvidence? SharedMix = null, int? DsdBitRate = null,
    long? OutputGeneration = null, long? PlaybackId = null, FormatEvidence? Source = null, FormatEvidence? Decoder = null,
    FormatEvidence? Resampler = null, FormatEvidence? Dsp = null, bool? SampleRateChanged = null,
    string? ChangeStage = null, string[]? Unknown = null, bool? Saved = null, bool? Effective = null,
    bool? Fallback = null, string? Reason = null, bool? ReopensStream = null);

internal sealed record DspPresetInfo(string Id, string Name, string Equalizer, string Channels,
    string[] Requires, bool? Restricted, bool Selected);
internal sealed record DspCorrectionInfo(string Id, string Name, string Source, bool Available, string Revision,
    string? DeviceId = null, string? DeviceName = null);
internal sealed record DspChoices(string Equalizer, double StereoWidth, double Crossfeed, bool ConcertHall,
    bool CompressorEnabled, double ThresholdDb, double Ratio, double MakeupDb);
internal sealed record DspControlResult(string Source, List<DspPresetInfo>? Presets = null,
    List<DspCorrectionInfo>? Corrections = null, bool? DeviceBindingsEnabled = null,
    string? CorrectionSource = null, string? Requested = null, bool? Saved = null, bool? Effective = null,
    string? Reason = null, bool? UserBypass = null, bool? ActualBypass = null, DspChoices? Before = null,
    DspChoices? After = null, string? DeviceId = null, long? OutputGeneration = null);

internal static partial class ControlActions
{
    internal static readonly CommandDescription[] Descriptions =
    [
        new("app status", Execution.Snapshot),
        new("app start", Execution.Live, 3, Mutates: true, Timeout: 65),
        new("app quit", Execution.Live, 3, Mutates: true, Timeout: 65),
        new("output devices", Execution.Live),
        new("output current", Execution.Live),
        new("output diagnostics", Execution.Live),
        new("output select", Execution.Live, 3, Mutates: true),
        new("dsp presets", Execution.Snapshot),
        new("dsp correction-list", Execution.Snapshot),
        new("dsp preset-apply", Execution.Live, 3, Mutates: true),
        new("dsp correction-apply", Execution.Live, 3, Mutates: true),
        new("dsp bypass", Execution.Live, 3, Mutates: true)
    ];

    internal static CommandDescription Describe(Query query, CommandDescription description)
    {
        if (query.Control?.Command != description.Command || !Descriptions.Contains(description))
            throw new InvalidDataException("invalid_arguments");
        return query.Control.DryRun == true ? description with { Mutates = false } : description;
    }
}
