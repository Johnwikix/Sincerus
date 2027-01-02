using BassPlayerIpc.Shared;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

/// <summary>Immutable after discovery. All editors and live automation use the same process snapshot.</summary>
internal sealed class AudioPluginCatalog
{
    private static readonly Lazy<Task<AudioPluginCatalog>> Shared = new(() => Task.Run(() => Scan(PluginDirectories.Audio)));
    internal static Task<AudioPluginCatalog> GetAsync() => Shared.Value;
    internal static AudioPluginCatalog BuiltIns { get; } = new();

    private readonly List<QuickPresetDefinition> _quick = [.. DspQuickPreset.BuiltIns];
    private readonly Dictionary<string, EqPreset> _equalizers = new(StringComparer.Ordinal);
    private readonly List<AudioResponse> _responses = [];

    internal IReadOnlyList<QuickPresetDefinition> QuickPresets => _quick;
    internal IReadOnlyDictionary<string, EqPreset> Equalizers => _equalizers;
    internal IReadOnlyList<AudioResponse> Responses => _responses;

    internal int GetQuickPresetIndex(DspSettings settings, SceneEqualizer scene)
    {
        for (int i = 0; i < _quick.Count; i++)
            if (_quick[i].Settings.Matches(settings, scene)) return i;
        return _quick.Count; // Custom is always last. No array index is persisted.
    }

    internal static AudioPluginCatalog Scan(string root)
    {
        var catalog = new AudioPluginCatalog();
        DirectoryInfo[] folders;
        try
        {
            var directory = new DirectoryInfo(root);
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return catalog;
            folders = directory.EnumerateDirectories().Take(257).ToArray();
            if (folders.Length > 256) throw new InvalidDataException("Too many audio plugin directories.");
            Array.Sort(folders, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Audio plugin discovery failed: {0}", error.Message);
            return catalog;
        }

        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remainingBytes = 8 * 1024 * 1024;
        foreach (var folder in folders)
        {
            try
            {
                if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var file = new FileInfo(Path.Combine(folder.FullName, "manifest.json"));
                if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length is <= 0 or > 1024 * 1024 || stream.Length > remainingBytes)
                    throw new InvalidDataException("Audio plugin exceeds the size limit.");
                remainingBytes -= stream.Length;
                using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 12 });
                var package = AudioPluginManifest.Read(json.RootElement);
                if (packages.Contains(package.Id)) throw new InvalidDataException("Duplicate package ID.");
                catalog.Add(package);
                packages.Add(package.Id);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException)
            {
                Trace.TraceWarning("Ignored audio plugin {0}: {1}", folder.Name, error.Message);
            }
        }
        return catalog;
    }

    private void Add(AudioPluginManifest package)
    {
        if (_quick.Count + package.QuickPresets.Count > DspQuickPreset.BuiltIns.Length + 128
            || _equalizers.Count + package.Equalizers.Count > 256 || _responses.Count + package.Responses.Count > 4096)
            throw new InvalidDataException("Audio plugin entries exceed the catalog limit.");

        // Selection is reconstructed from saved values. Aliases and legacy radio values cannot round-trip.
        foreach (var definition in package.QuickPresets)
        {
            var preset = definition.Settings;
            var applied = preset.Apply(new DspSettings());
            if (DspQuickPreset.UpgradeRadioPreset(applied, preset.Equalizer) != applied
                || GetQuickPresetIndex(applied, preset.Equalizer) != _quick.Count
                || package.QuickPresets.Any(other => other != definition && other.Settings.Matches(applied, preset.Equalizer)))
                throw new InvalidDataException("Duplicate or reserved quick preset settings.");
        }

        // Nothing is published until every entry in this package has been validated.
        _quick.AddRange(package.QuickPresets);
        foreach (var entry in package.Equalizers) _equalizers.Add(entry.Key, entry.Value);
        _responses.AddRange(package.Responses);
    }
}
