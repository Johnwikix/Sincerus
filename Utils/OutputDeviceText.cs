using System;
using System.Collections.Generic;
using BassPlayerIpc.Shared;

namespace WinUIMusicPlayer.Utils;

/// <summary>实际输出的设备标题及模式与格式的两种排版。</summary>
public readonly record struct ActualOutputPresentation(string Heading, string DetailLines, string InlineDetails)
{
    internal OutputTransport Transport { get; init; }
    public bool HasMqa { get; init; }
    public bool CanEditDsdPcmSettings => Transport is not (OutputTransport.Dop or OutputTransport.NativeDsd);
}

internal static class OutputDeviceText
{
    private const string FieldSeparator = " · ";

    internal static ActualOutputPresentation Waiting => new(FormatStatus(ToolUtils.GetString("OutputWaiting")), string.Empty, string.Empty);

    internal static ActualOutputPresentation Format(ActualOutputMode mode, ConfirmedAudioOutput? output, string? deviceName, MqaInfo mqa = default)
    {
        if (mqa.CoreStatus == MqaCoreStatus.Failed)
            return new(FormatStatus(ToolUtils.GetString("OutputMqaFailed")), string.Empty, string.Empty) { HasMqa = true };
        if (mode == ActualOutputMode.None) return Waiting;
        var path = FormatMqaPath(mqa);
        var modeText = mode switch
        {
            ActualOutputMode.Shared => ToolUtils.GetString("WasapiSharedText"),
            ActualOutputMode.Exclusive when output is { ExclusivePush: true } => ToolUtils.GetString("WasapiExclusivePushText"),
            ActualOutputMode.Exclusive when output.HasValue => ToolUtils.GetString("WasapiExclusiveEventText"),
            ActualOutputMode.Exclusive => ToolUtils.GetString("OutputWasapiExclusive"),
            ActualOutputMode.Asio => "ASIO",
            _ => null
        };
        var (transport, parameters) = output is { } detail
            ? FormatTransport(mode, detail, path != null)
            : (null, ToolUtils.GetString("OutputFormatUnavailable"));
        if (string.IsNullOrWhiteSpace(deviceName)) deviceName = ToolUtils.GetString("OutputDeviceNameUnavailable");
        var status = FormatStatus(deviceName);
        var protocol = (modeText, transport) switch
        {
            (null, _) => transport,
            (_, null) => modeText,
            _ => $"{modeText}{FieldSeparator}{transport}"
        };
        if (path != null) parameters = $"{path}\n{parameters}";
        var details = protocol is null ? parameters : $"{protocol}\n{parameters}";
        return new(status, $"\n{details}", FieldSeparator + details.Replace("\n", FieldSeparator, StringComparison.Ordinal))
        {
            HasMqa = path != null,
            Transport = output?.Transport ?? OutputTransport.None
        };
    }

    private static string FormatStatus(string text) => string.Format(ToolUtils.GetString("OutputActualStatus"), text);

    private static string? FormatMqaPath(MqaInfo mqa)
    {
        // Core 在本协议中只支持二倍展开。OriginalSampleRate 是声明的母带率，不是载体率。
        if (mqa.CoreStatus == MqaCoreStatus.Active && mqa.CoreSampleRate is 88200 or 96000)
            return string.Format(ToolUtils.GetString("OutputMqaCore"), mqa.CoreSampleRate / 2000m, mqa.CoreSampleRate / 1000m);
        return mqa.Evidence == MqaEvidence.ControlPacket ? ToolUtils.GetString("OutputMqaPlain") : null;
    }

    private static (string? Transport, string Parameters) FormatTransport(ActualOutputMode mode, ConfirmedAudioOutput output, bool showPath)
    {
        var stream = FormatStream(output.Stream);
        return output.Transport switch
        {
            OutputTransport.Pcm when mode == ActualOutputMode.Shared => ("PCM", FormatSharedPcm(output, stream, showPath)),
            OutputTransport.Pcm => ("PCM", stream),
            OutputTransport.Dop => ("DoP", $"{FormatDsdRate(output.DsdBitRate)}\n{string.Format(ToolUtils.GetString("OutputCarrier"), stream)}"),
            OutputTransport.NativeDsd => ("Native DSD", $"{FormatDsdRate(output.DsdBitRate)}\n{stream}"),
            OutputTransport.Eac3 => ("E-AC-3", string.Format(ToolUtils.GetString("OutputCarrier"), stream)),
            _ => (null, ToolUtils.GetString("OutputFormatUnavailable"))
        };
    }

    private static string FormatSharedPcm(ConfirmedAudioOutput output, string stream, bool showPath)
    {
        var mix = string.Format(ToolUtils.GetString("OutputMixFormat"), FormatStream(output.SharedMix));
        if (!showPath && output.Stream == output.SharedMix) return mix;
        var submitted = string.Format(ToolUtils.GetString("OutputSubmittedFormat"), stream);
        return showPath ? $"{submitted}\n{mix}" : $"{mix}\n{submitted}";
    }

    private static string FormatDsdRate(int rate)
    {
        if (rate <= 0) return ToolUtils.GetString("OutputFormatUnavailable");
        int multiplier = rate % 44100 == 0 ? rate / 44100 : rate % 48000 == 0 ? rate / 48000 : 0;
        string bitRate = $"{rate / 1000000.0:0.####} MHz";
        return multiplier > 0 ? $"DSD{multiplier} ({bitRate})" : bitRate;
    }

    private static string FormatStream(OutputStreamFormat stream)
    {
        var parts = new List<string>(3);
        if (stream.SampleRate > 0) parts.Add($"{stream.SampleRate / 1000.0:0.###} kHz");
        if (stream.ValidBits > 0)
        {
            var depth = stream.Encoding == OutputSampleEncoding.Float
                ? string.Format(ToolUtils.GetString("OutputFloatBitDepth"), stream.ValidBits)
                : string.Format(ToolUtils.GetString("OutputBitDepth"), stream.ValidBits);
            if (stream.ContainerBits > stream.ValidBits)
                depth = string.Format(ToolUtils.GetString("OutputContainerBitDepth"), depth, stream.ContainerBits);
            parts.Add(depth);
        }
        if (stream.Channels > 0) parts.Add(string.Format(ToolUtils.GetString("OutputChannels"), stream.Channels));
        return parts.Count > 0 ? string.Join(" / ", parts) : ToolUtils.GetString("OutputFormatUnavailable");
    }
}
