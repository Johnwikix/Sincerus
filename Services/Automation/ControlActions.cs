using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using BassPlayerIpc.Shared;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Automation;

[JsonSerializable(typeof(AudioCorrectionDocument))]
internal partial class ControlSettingsJson : JsonSerializerContext;

internal sealed record CorrectionOption(DspCorrectionInfo Info, CorrectionSettings Settings);

internal static partial class ControlActions
{
    internal static List<DspPresetInfo> Presets(AudioPluginCatalog catalog, DspSettings settings, SceneEqualizer scene, bool restricted)
    {
        int selected = catalog.GetQuickPresetIndex(settings, scene);
        List<DspPresetInfo> items = [];
        foreach (var definition in catalog.QuickPresets)
        {
            var preset = definition.Settings;
            bool graphic = preset.Equalizer != SceneEqualizer.Personal;
            items.Add(new(definition.Id, definition.Name, preset.Equalizer.ToString(),
                preset.RequiresStereoImage ? "stereo" : preset.RequiresMonoOrStereo ? "mono-or-stereo" : "any",
                graphic ? ["pcm", "dsp", "graphic-eq"] : ["pcm", "dsp"], restricted, items.Count == selected));
        }
        return items;
    }

    internal static QuickPresetDefinition FindPreset(AudioPluginCatalog catalog, ControlCommand command) =>
        catalog.QuickPresets.FirstOrDefault(preset => command.Id != null ? preset.Id == command.Id
            : string.Equals(preset.Name, command.Name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("not_found");

    // Temporary keys work across CLI processes. Re-resolution always compares the actual endpoint, never its name or index.
    internal static long Epoch => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 300;
    internal static string DeviceKey(string endpoint, long epoch) =>
        Wire.Digest($"{AutomationIdentity.Family}|{epoch}|{endpoint.ToUpperInvariant()}")[..32];

    internal static bool Matches(string? key, string endpoint)
    {
        long epoch = Epoch;
        return key == DeviceKey(endpoint, epoch) || key == DeviceKey(endpoint, epoch - 1);
    }

    internal static Reply Snapshot(ControlCommand command, string local)
    {
        using var audio = SavedSettings.Read(local, "AudioSettings.json");
        var settings = audio?.RootElement.Deserialize(AudioSettingsJsonContext.Default.AudioSettingsDocument);
        if (settings is { SchemaVersion: not 1 } or { Revision: < 1 } or { Preferences: null })
            throw new InvalidDataException("invalid_data");
        var preferences = settings?.Preferences.Sanitize() ?? new AudioPreferences();
        if (command.Command == "dsp presets")
        {
            var catalog = AudioPluginCatalog.BuiltIns;
            if (LibraryLocation.ForUser(local).Documents is { } library)
            {
                string root = PluginDirectories.AudioAt(Path.GetDirectoryName(library)!);
                if (LibraryLocation.IsLocalFile(root, local)) catalog = AudioPluginCatalog.Scan(root);
            }
            var dsp = DspQuickPreset.UpgradeRadioPreset(preferences.Dsp, preferences.SceneEqualizer);
            return new("ok", Dsp: new("saved", Presets(catalog, dsp, preferences.SceneEqualizer, false),
                UserBypass: !preferences.Dsp.IsEnabled));
        }
        if (command.Command != "dsp correction-list") throw new InvalidDataException("online_required");
        using var saved = SavedSettings.Read(local, "AudioCorrections.json");
        var corrections = saved?.RootElement.Deserialize(ControlSettingsJson.Default.AudioCorrectionDocument);
        if (corrections is { SchemaVersion: not 1 } or { Revision: < 1 } or { Corrections: null })
            throw new InvalidDataException("invalid_data");
        return CorrectionList(command, local, preferences.Dsp, corrections?.Corrections.Validate() ?? new(), null);
    }

    internal static Reply CorrectionList(ControlCommand command, string local, DspSettings global,
        DeviceCorrections bindings, string? active, bool live = false)
    {
        var options = ReadOptions(local, global, bindings);
        var items = options.Select(x => x.Info).Where(x => x.DeviceId == null || command.DeviceId == null ||
            x.DeviceId == command.DeviceId || bindings.Bindings.Any(b =>
                Matches(command.DeviceId, b.DeviceId) && Matches(x.DeviceId, b.DeviceId))).ToList();
        string source = !bindings.Enabled ? "global" : active == null ? "device" :
            bindings.Find(active) == null ? "unbound" : "binding";
        return new("ok", Dsp: new(live ? "live" : "saved", Corrections: items, DeviceBindingsEnabled: bindings.Enabled,
            CorrectionSource: source, UserBypass: !global.IsEnabled));
    }

    internal static List<CorrectionOption> ReadOptions(string local, DspSettings global, DeviceCorrections bindings)
    {
        List<CorrectionOption> options = [];
        using var doc = SavedSettings.Read(local, "ConvolutionCurves.json");
        if (doc != null)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() > 100)
                throw new InvalidDataException("invalid_data");
            foreach (var preset in doc.RootElement.Deserialize(CurvePresetJsonContext.Default.ListCurvePreset)!)
            {
                if (preset == null || string.IsNullOrWhiteSpace(preset.Name) || preset.Name.Length > 80 ||
                    preset.Name.Any(char.IsControl)) throw new InvalidDataException("invalid_data");
                Add(preset.Name, "curve", new()
                {
                    CurvePresetName = preset.Name,
                    CurvePoints = CorrectionCurve.Encode(CorrectionCurve.Parse(preset.Points)),
                    ConvolutionSource = ConvolutionSource.Curve,
                    AutoConvolutionHeadroom = false,
                    ConvolutionTrimDb = 0
                });
            }
        }
        if (!string.IsNullOrEmpty(global.ImpulsePath))
            Add("Global IR", "ir", global with { ConvolutionSource = ConvolutionSource.Wave });
        foreach (var binding in bindings.Bindings)
            Add(binding.Settings.CurvePresetName is { Length: > 0 } name && binding.Settings.ConvolutionSource == ConvolutionSource.Curve
                ? name : binding.DeviceName, "binding", binding.Settings, binding);
        return options;

        void Add(string name, string kind, CorrectionSettings data, DeviceCorrection? binding = null)
        {
            string stamp = "";
            bool wave = !CorrectionCurve.UsesCurve(data);
            bool available = !wave || TryInspectImpulse(local, data.ImpulsePath, out stamp);
            string revision = Wire.Digest(FormattableString.Invariant(
                $"{kind}|{binding?.DeviceId}|{name}|{data.ConvolutionSource}|{data.CurvePoints}|{data.AutoConvolutionHeadroom}|{data.ConvolutionTrimDb:R}|{stamp}"));
            var info = new DspCorrectionInfo(kind + "-" + revision[..24], name, wave ? "ir" : "curve", available, revision,
                binding == null ? null : DeviceKey(binding.DeviceId, Epoch), binding?.DeviceName);
            options.Add(new(info, data));
        }
    }

    private static bool TryInspectImpulse(string local, string path, out string stamp)
    {
        stamp = "";
        try
        {
            using var file = HoldImpulse(local, path, out stamp);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static FileStream HoldImpulse(string local, string path, out string stamp)
    {
        if (!Path.IsPathFullyQualified(path) ||
            !Path.GetFullPath(path).StartsWith(Path.Combine(local, "ImpulseResponses") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("file_changed");
        return AutomationIdentity.HoldAudio(path, local, out stamp);
    }
}
