using BassPlayerIpc.Shared;
using System;
using System.IO;

namespace WinUIMusicPlayer.Services;

internal static class AudioControlEvidence
{
    internal static void CheckEnumeration(MessageTypeId type, ReadOnlySpan<byte> payload)
    {
        if (type != MessageTypeId.Failed || payload.Length != BinarySerializer.FailedResponseSize) return;
        var code = BinarySerializer.ReadFailedResponse(payload).Code;
        if (code == ErrorCode.DeviceAccessDenied) throw new UnauthorizedAccessException();
        if (code == ErrorCode.DeviceEnumerationFailed) throw new InvalidDataException("device_failed");
    }

    // A bypass change can recreate a seekable PCM session with different processing and sample rate.
    internal static bool MatchesDspUpdate(OutputEvidence before, OutputEvidence after, bool bypassChange,
        DspSettings settings, bool enhancement)
    {
        if (before.PlaybackId != after.PlaybackId) return false;
        var old = before.State;
        var current = after.State;
        if (old.OutputGeneration == current.OutputGeneration) return true;
        return bypassChange && before.PlaybackId > 0 && old.IsEnabled != current.IsEnabled &&
            (settings.PlaybackRate != 1 || settings.TruePeakLimiterEnabled ||
                settings.ResampleMode != PcmResampleMode.Source || enhancement) &&
            old.RenderKind == 0 && current.RenderKind == 0 && current.OutputGeneration > old.OutputGeneration &&
            old.ActualOutput != ActualOutputMode.None && old.ActualOutput == current.ActualOutput &&
            !string.IsNullOrEmpty(old.OutputDeviceId) &&
            string.Equals(old.OutputDeviceId, current.OutputDeviceId, StringComparison.OrdinalIgnoreCase) &&
            old.ConfirmedOutput is { Transport: OutputTransport.Pcm } first &&
            current.ConfirmedOutput is { Transport: OutputTransport.Pcm } next && first.ExclusivePush == next.ExclusivePush;
    }
}
