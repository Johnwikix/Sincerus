using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BassPlayerIpc.Shared;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Automation;

public sealed partial class ControlAutomationService
{
    private bool PresetRestricted => license.IsFeatureRestricted(LicenseFeature.Crossfeed | LicenseFeature.StereoWidth);
    private static bool Bypassed(DspState state) => state.RenderKind != 0 || !state.IsEnabled;
    private static DspChoices Choices(DspSettings value, SceneEqualizer scene) => new(scene.ToString(),
        value.StereoWidth, value.Crossfeed, value.ConcertHallEnabled, value.CompressorEnabled,
        value.CompressorThresholdDb, value.CompressorRatio, value.CompressorMakeupDb);

    private async Task<Reply> ApplyDspAsync(ControlCommand control, Registration grant, OutputEvidence evidence, CancellationToken token)
    {
        var state = evidence.State;
        var previous = AppSettings.Dsp;
        var scene = AppSettings.SceneEqualizer;
        var candidate = previous;
        var nextScene = scene;
        var bindings = AppSettings.DeviceCorrections;
        DeviceCorrections? nextBindings = null;
        var target = state.OutputDeviceId;
        string? deferred = null;
        string request;
        CheckWrite(grant, token);
        using var reservation = new CorrectionInput();
        switch (control.Command)
        {
            case "dsp preset-apply":
                if (PresetRestricted) throw new InvalidDataException("license_required");
                int index = ControlActions.FindPreset(control);
                if (Bypassed(state) || !previous.IsEnabled ||
                    DspQuickPreset.RequiresStereo(index) && (state.Channels != 2 || previous.Mono) ||
                    DspQuickPreset.RequiresGraphicEq(index) && state.Channels > 2)
                    throw new InvalidDataException("state_conflict");
                candidate = DspQuickPreset.Apply(previous, index);
                nextScene = DspQuickPreset.GetEqualizer(index);
                request = ControlActions.Presets(previous, scene, false)[index].Id;
                break;

            case "dsp bypass":
                candidate = previous with { IsEnabled = !control.Enabled!.Value };
                request = control.Enabled.Value ? "bypass" : "process";
                if (state.RenderKind != 0) deferred = "bitstream";
                break;

            default:
                if (license.IsFeatureRestricted(LicenseFeature.Convolution)) throw new InvalidDataException("license_required");
                var explicitDevice = control.DeviceId == null ? null : await ResolveAsync(control.DeviceId, token);
                target = explicitDevice?.Endpoint ?? state.OutputDeviceId;
                if (string.IsNullOrEmpty(target) || explicitDevice == null && state.ConfirmedOutput == null)
                    throw new InvalidDataException("not_ready");
                if (AppSettings.TryGetLiveCorrection(target, state.OutputGeneration, out _))
                    throw new InvalidDataException("editor_busy");
                var option = await Task.Run(() => reservation.Resolve(control, previous, bindings, token), token);
                request = option.Info.Id;
                var binding = new DeviceCorrection
                {
                    DeviceId = target,
                    DeviceName = explicitDevice?.Name ?? state.ConfirmedOutput?.DeviceName ?? "",
                    Settings = option.Settings.ToUnifiedGain()
                };
                if (explicitDevice != null || bindings.Enabled)
                {
                    var items = bindings.Bindings.ToList();
                    int pos = items.FindIndex(item => string.Equals(item.DeviceId, target, StringComparison.OrdinalIgnoreCase));
                    if (pos >= 0) items[pos] = binding;
                    else if (items.Count < 64) items.Add(binding);
                    else throw new InvalidDataException("state_conflict");
                    nextBindings = (bindings with { Bindings = items.ToArray() }).Validate();
                    _ = DeviceCorrectionProtocol.Write(nextBindings);
                    if (!bindings.Enabled) deferred = "bindings_disabled";
                    else if (!string.Equals(target, state.OutputDeviceId, StringComparison.OrdinalIgnoreCase)) deferred = "inactive_device";
                    else if (!previous.ConvolutionEnabled) deferred = "convolution_disabled";
                }
                else candidate = binding.Apply(previous) with { ConvolutionEnabled = true };
                if (Bypassed(state)) deferred ??= state.RenderKind != 0 ? "bitstream" : "master_bypass";
                var latest = await ReadEvidenceAsync(token);
                if (latest.State.OutputGeneration != state.OutputGeneration || latest.State.OutputDeviceId != state.OutputDeviceId ||
                    latest.PlaybackId != evidence.PlaybackId || !ReferenceEquals(bindings, AppSettings.DeviceCorrections) ||
                    AppSettings.Dsp != previous || AppSettings.SceneEqualizer != scene)
                    throw new InvalidDataException("state_conflict");
                if (license.IsFeatureRestricted(LicenseFeature.Convolution)) throw new InvalidDataException("license_required");
                break;
        }

        CheckWrite(grant, token);
        if (nextBindings == null && !database.CanSaveAudioPreferences) throw new IOException();
        var result = new DspControlResult("live", Requested: request, UserBypass: !candidate.IsEnabled,
            ActualBypass: Bypassed(state), Reason: deferred, OutputGeneration: state.OutputGeneration,
            DeviceId: string.IsNullOrEmpty(target) ? null : ControlActions.DeviceKey(target, ControlActions.Epoch),
            Before: Choices(previous, scene), After: Choices(candidate, nextScene));
        if (control.DryRun == true) return new("ok", Dsp: result, DryRun: true);
        bool saved = false;
        try
        {
            if (nextBindings != null)
            {
                Task save = database.SaveDeviceCorrectionsAsync(nextBindings);
                var applied = AppSettings.DeviceCorrections;
                await save;
                saved = true;
                if (!ReferenceEquals(applied, AppSettings.DeviceCorrections)) throw new InvalidDataException("state_conflict");
                await ipc.UpdateDeviceCorrectionsAsync();
            }
            else
            {
                AppSettings.Dsp = candidate;
                AppSettings.SceneEqualizer = nextScene;
                AppSettings.NotifyExternalDspSettingsChanged();
                await database.FlushSettingsAsync();
                if (AppSettings.Dsp != candidate || AppSettings.SceneEqualizer != nextScene)
                    return new("state_conflict", Dsp: result with { Reason = "settings_changed" });
                saved = true;
                byte[] payload = new byte[DspProtocol.SettingsSize];
                DspProtocol.WriteSettings(payload, LicensePolicy.ApplyDspRestrictions(candidate, license.RestrictedFeatures));
                if (await ipc.SendCommandAsync(CommandId.UpdateDsp, payload) != MessageTypeId.Success)
                    throw new InvalidDataException("unconfirmed");
                if (control.Command == "dsp preset-apply" && await ipc.UpdateEqAsync() != AppSettings.IsEffectiveEqualizerEnabled)
                    throw new InvalidDataException("unconfirmed");
            }
            var observed = await ReadEvidenceAsync(token);
            var actual = observed.State;
            bool consistent = AudioControlEvidence.MatchesDspUpdate(evidence, observed,
                control.Command == "dsp bypass", candidate, app.SpectralEnhancement != 0) &&
                AppSettings.Dsp == candidate && AppSettings.SceneEqualizer == nextScene;
            bool appliedNow = consistent && deferred == null && actual.IsEnabled == candidate.IsEnabled &&
                (control.Command != "dsp correction-apply" || actual.Convolution == ConvolutionStatus.Active);
            bool confirmed = consistent && (appliedNow || deferred != null);
            return new(confirmed ? "ok" : "state_conflict", Dsp: result with
            {
                Saved = true, Effective = appliedNow, Reason = confirmed ? deferred : "unconfirmed",
                ActualBypass = Bypassed(actual), OutputGeneration = actual.OutputGeneration
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or
            UnauthorizedAccessException or OperationCanceledException)
        {
            return new(saved ? "state_conflict" : "storage_error",
                Dsp: result with { Saved = saved, ActualBypass = null, Reason = saved ? "unconfirmed" : "save_unconfirmed" });
        }
    }

    // Keep the referenced file stable until both the save and the device acknowledgement have completed.
    private sealed class CorrectionInput : IDisposable
    {
        private FileStream? _impulse;
        private FileStream? _presets;
        public void Dispose()
        {
            _impulse?.Dispose();
            _presets?.Dispose();
        }

        internal CorrectionOption Resolve(ControlCommand control, DspSettings previous, DeviceCorrections bindings, CancellationToken token)
        {
            string local = AutomationIdentity.Local;
            string path = Path.Combine(SavedSettings.DirectoryFor(local), "ConvolutionCurves.json");
            if (LibraryLocation.IsLocalFile(path, local))
                _presets = AutomationIdentity.HoldAudio(path, local, out _);
            var matches = ControlActions.ReadOptions(local, previous, bindings)
                .Where(x => control.Id != null ? x.Info.Id == control.Id :
                    string.Equals(x.Info.Name, control.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count != 1) throw new InvalidDataException(matches.Count == 0 ? "not_found" : "state_conflict");
            var option = matches[0];
            if (!option.Info.Available) throw new InvalidDataException("file_changed");
            if (option.Info.Source == "ir")
            {
                _impulse = ControlActions.HoldImpulse(local, option.Settings.ImpulsePath, out _);
                ImpulseResponse.Read(_impulse, token);
                if (!ControlActions.ReadOptions(local, previous, bindings).Any(x => x.Info.Id == option.Info.Id))
                    throw new InvalidDataException("file_changed");
            }
            return option;
        }
    }
}
