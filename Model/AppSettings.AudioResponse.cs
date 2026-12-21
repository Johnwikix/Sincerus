using System;
using System.Threading;
using BassPlayerIpc.Shared;

namespace WinUIMusicPlayer.Model;

public static partial class AppSettings
{
    public static event EventHandler? AudioResponseChanged;
    public static event EventHandler? PlaybackTransitionsChanged;
    internal static event EventHandler? PlaybackRateChanged;
    internal static event EventHandler? ExternalDspSettingsChanged;

    internal static void NotifyExternalDspSettingsChanged() =>
        ExternalDspSettingsChanged?.Invoke(null, EventArgs.Empty);

    public static DspSettings Dsp
    {
        get => field;
        set
        {
            if (field == value) return;
            bool transitionsChanged = field.GaplessPlayback != value.GaplessPlayback
                || field.TransitionStyle != value.TransitionStyle || field.CrossfadeMilliseconds != value.CrossfadeMilliseconds;
            bool rateChanged = !field.PlaybackRate.Equals(value.PlaybackRate);
            field = value;
            if (rateChanged) PlaybackRateChanged?.Invoke(null, EventArgs.Empty);
            if (transitionsChanged) PlaybackTransitionsChanged?.Invoke(null, EventArgs.Empty);
            AudioResponseChanged?.Invoke(null, EventArgs.Empty);
        }
    } = new();

    public static DeviceCorrections DeviceCorrections
    {
        get => field;
        set
        {
            if (ReferenceEquals(field, value)) return;
            // Mode changes and removing the active saved binding end its live override.
            if (field.Enabled != value.Enabled || (_liveCorrection is { } live
                && field.Find(live.Correction.DeviceId) != null && value.Find(live.Correction.DeviceId) == null))
                _liveCorrection = null;
            field = value;
            AudioResponseChanged?.Invoke(null, EventArgs.Empty);
        }
    } = new();

    private sealed record LiveCorrection(DeviceCorrection Correction, long Generation, bool IsDraft = false,
        string SourcePresetName = "");
    private static volatile LiveCorrection? _liveCorrection;

    public static bool IsCustomCorrectionDraft => DeviceCorrections.Enabled && _liveCorrection is { IsDraft: true };
    internal static string CustomCorrectionOutputId => _liveCorrection is { IsDraft: true } draft ? draft.Correction.DeviceId : "";
    public static string CustomCorrectionPresetName => IsCustomCorrectionDraft ? _liveCorrection?.SourcePresetName ?? "" : "";

    /// <summary>草稿仅属于当前端点。离线新建的草稿在首播时取得端点身份。</summary>
    public static void SetCustomCorrectionDraft(string outputId, DspSettings settings, string sourcePresetName = "")
    {
        _liveCorrection = new(new DeviceCorrection { DeviceId = outputId, Settings = settings }, 0,
            IsDraft: true, SourcePresetName: sourcePresetName);
        AudioResponseChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>断开时保留草稿。同端点重建继续试听，切到另一个端点后恢复其绑定。</summary>
    public static void BindPendingCorrectionOutput(string outputId, long generation)
    {
        if (string.IsNullOrEmpty(outputId) || _liveCorrection is not { } pending) return;
        LiveCorrection? next;
        if (pending.Correction.DeviceId.Length == 0)
            next = pending with { Correction = pending.Correction with { DeviceId = outputId }, Generation = generation };
        else if (!string.Equals(pending.Correction.DeviceId, outputId, StringComparison.OrdinalIgnoreCase)
            || (!pending.IsDraft && pending.Generation != generation))
            next = null;
        else return;

        // A late device callback must not replace a newer UI edit.
        Interlocked.CompareExchange(ref _liveCorrection, next, pending);
    }

    /// <summary>Session-only correction; never stored in the device binding collection.</summary>
    public static void SetLiveCorrection(string outputId, long generation, DspSettings settings)
    {
        _liveCorrection = new(new DeviceCorrection { DeviceId = outputId, Settings = settings }, generation);
        AudioResponseChanged?.Invoke(null, EventArgs.Empty);
    }

    public static bool TryGetLiveCorrection(string? outputId, long generation, out DspSettings settings)
    {
        var live = _liveCorrection;
        if (DeviceCorrections.Enabled && live != null && (live.IsDraft || live.Generation == generation)
            && (string.Equals(live.Correction.DeviceId, outputId ?? "", StringComparison.OrdinalIgnoreCase)
                || (live.IsDraft && string.IsNullOrEmpty(outputId))))
        {
            settings = live.Correction.Apply(Dsp).Sanitize();
            return true;
        }
        settings = Dsp;
        return false;
    }

    // The playback publisher and both response views resolve the same live/saved correction.
    public static DspSettings ResolveResponseSettings(string? outputId, long generation = 0) =>
        TryGetLiveCorrection(outputId, generation, out var live) ? live : DeviceCorrections.Resolve(Dsp, outputId).Sanitize();
}
