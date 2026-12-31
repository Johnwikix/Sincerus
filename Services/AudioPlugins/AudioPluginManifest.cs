using BassPlayerIpc.Shared;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

internal sealed record AudioResponse(bool IsTarget, string Name, string Group, string Source, CurvePoint[] Samples);

/// <summary>Data only. A package cannot name executable code, external files or settings outside a preset.</summary>
internal sealed class AudioPluginManifest(string id)
{
    internal string Id => id;
    internal List<QuickPresetDefinition> QuickPresets { get; } = [];
    internal Dictionary<string, EqPreset> Equalizers { get; } = new(StringComparer.Ordinal);
    internal List<AudioResponse> Responses { get; } = [];

    internal static AudioPluginManifest Read(JsonElement root)
    {
        CheckFields(root, ["schemaVersion", "id", "measurements", "targets", "equalizers", "quickPresets"]);
        if (root.GetProperty("schemaVersion").GetInt32() != 1) throw new InvalidDataException("Unsupported audio schema.");
        var pack = new AudioPluginManifest(Identifier(root));
        pack.ReadEntries(root, "measurements", 512, item => pack.ReadResponse(item, false));
        pack.ReadEntries(root, "targets", 128, item => pack.ReadResponse(item, true));
        pack.ReadEntries(root, "equalizers", 128, pack.ReadEqualizer);
        pack.ReadEntries(root, "quickPresets", 64, pack.ReadQuickPreset);
        if (pack.Responses.Count + pack.Equalizers.Count + pack.QuickPresets.Count == 0)
            throw new InvalidDataException("Empty audio plugin.");
        return pack;
    }

    private void ReadEntries(JsonElement root, string key, int limit, Action<JsonElement> read)
    {
        if (!root.TryGetProperty(key, out var array)) return;
        if (array.GetArrayLength() > limit) throw new InvalidDataException($"Too many {key}.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in array.EnumerateArray())
        {
            if (!names.Add(Text(item, "name")) || !ids.Add(Identifier(item)))
                throw new InvalidDataException($"Duplicate {key} entry.");
            read(item);
        }
    }

    private string Label(JsonElement item) => $"{Text(item, "name")} [{id}]";
    private string Key(JsonElement item) => $"audio:{id}/{Identifier(item)}";

    private void ReadResponse(JsonElement item, bool target)
    {
        CheckFields(item, ["id", "name", "group", "source", "samples"]);
        string group = Text(item, "group");
        if (group is not ("in-ear" or "over-ear" or "5128 in-ear" or "5128 over-ear"
            or "Rtings in-ear" or "Rtings over-ear" or "Innerfidelity in-ear" or "Innerfidelity over-ear"
            or "Headphone.com Legacy in-ear" or "Headphone.com Legacy over-ear"))
            throw new InvalidDataException("Unsupported measurement group.");

        var array = item.GetProperty("samples");
        if (array.GetArrayLength() is < 3 or > 256) throw new InvalidDataException("Invalid response size.");
        var samples = new CurvePoint[array.GetArrayLength()];
        bool referenced = false;
        double previous = 0;
        int index = 0;
        foreach (var point in array.EnumerateArray())
        {
            if (point.GetArrayLength() != 2) throw new InvalidDataException("Expected [frequency, dB].");
            double hz = Number(point[0], 20, 20000);
            double gain = Number(point[1], -80, 80);
            if (hz - previous < 0.01 - 1e-9) throw new InvalidDataException("Invalid frequency grid.");
            if (hz == 1000 && gain == 0) referenced = true;
            samples[index++] = new(hz, gain);
            previous = hz;
        }
        if (!referenced || samples[0].Frequency != 20 || samples[^1].Frequency != 20000)
            throw new InvalidDataException("Expected 20–20000 Hz and a 0 dB reference at 1000 Hz.");
        Responses.Add(new(target, Label(item), group, Text(item, "source"), samples));
    }

    private void ReadEqualizer(JsonElement item)
    {
        CheckFields(item, ["id", "name", "bands"]);
        var bands = item.GetProperty("bands");
        if (bands.GetArrayLength() is < 1 or > EqParameters.MaxPoints) throw new InvalidDataException("Invalid EQ size.");
        var preset = new EqPreset { Name = Label(item), Version = EqPreset.CurrentVersion };
        double previous = 0;
        foreach (var band in bands.EnumerateArray())
        {
            CheckFields(band, ["frequencyHz", "gainDb", "q"]);
            double hz = Number(band.GetProperty("frequencyHz"), 20, 20000);
            if (hz <= previous || EqBand.SameFrequency(hz, previous)) throw new InvalidDataException("Invalid EQ frequency.");
            preset.Bands.Add(new()
            {
                FrequencyHz = hz,
                GainDb = Number(band.GetProperty("gainDb"), EqPreset.MinGainDb, EqPreset.MaxGainDb),
                Q = OptionalNumber(band, "q", EqPreset.MinQ, EqPreset.MaxQ, EqPreset.DefaultQ)
            });
            previous = hz;
        }
        Equalizers.Add(Key(item), preset);
    }

    private void ReadQuickPreset(JsonElement item)
    {
        CheckFields(item, ["id", "name", "stereoWidth", "equalizer", "concertHallEnabled", "compressor"]);
        double width = OptionalNumber(item, "stereoWidth", 0, 1.5, 1);
        bool hall = item.TryGetProperty("concertHallEnabled", out var flag) && flag.GetBoolean();
        var scene = SceneEqualizer.Personal;
        if (item.TryGetProperty("equalizer", out var value)
            && (!Enum.TryParse(value.GetString(), out scene) || !Enum.IsDefined(scene) || scene.ToString() != value.GetString()))
            throw new InvalidDataException("Unknown scene equalizer.");
        bool compress = item.TryGetProperty("compressor", out var compressor);
        if (compress) CheckFields(compressor, ["thresholdDb", "ratio", "makeupDb"]);
        var settings = new DspQuickPreset(width, compress,
            compress ? Number(compressor.GetProperty("thresholdDb"), -40, -3) : -18,
            compress ? Number(compressor.GetProperty("ratio"), 1, 20) : 4,
            compress ? Number(compressor.GetProperty("makeupDb"), 0, 18) : 0,
            hall, scene, RequiresStereoImage: width != 1);
        QuickPresets.Add(new(Key(item), Label(item), settings));
    }

    private static void CheckFields(JsonElement item, ReadOnlySpan<string> allowed)
    {
        foreach (var field in item.EnumerateObject())
            if (!allowed.Contains(field.Name)) throw new InvalidDataException($"Unknown field {field.Name}.");
    }

    private static string Identifier(JsonElement item)
    {
        string value = Text(item, "id");
        if (value.Length > 32 || !char.IsAsciiLetterOrDigit(value[0])
            || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new InvalidDataException("Invalid audio plugin ID.");
        return value;
    }

    private static string Text(JsonElement item, string key)
    {
        string? value = item.GetProperty(key).GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > 64 || value != value.Trim() || value.Any(char.IsControl))
            throw new InvalidDataException($"Invalid {key}.");
        return value;
    }

    private static double OptionalNumber(JsonElement item, string key, double min, double max, double fallback) =>
        item.TryGetProperty(key, out var value) ? Number(value, min, max) : fallback;

    private static double Number(JsonElement value, double min, double max)
    {
        double result = value.GetDouble();
        return double.IsFinite(result) && result >= min && result <= max
            ? result : throw new InvalidDataException($"Number outside {min}–{max}.");
    }
}
