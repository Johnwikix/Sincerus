using BassPlayerIpc.Shared;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer.Model;

/// <summary>Offline measurements and compatible AutoEq targets, referenced to 1 kHz.</summary>
internal sealed class HeadphoneCatalog
{
    internal sealed record Response(string Name, string Group, string Source, string Form, CurvePoint[] Samples);
    internal sealed record Comparison(Response Measurement, Response Target, CurvePoint[] Correction);

    private readonly Dictionary<string, Response> _measurements = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Response> _targets = new(StringComparer.Ordinal);
    private readonly List<(string Key, string Name)> _search = [];

    internal static HeadphoneCatalog Load(AudioPluginCatalog? plugins = null)
    {
        using var stream = typeof(HeadphoneCatalog).Assembly.GetManifestResourceStream("AutoEq.Headphones.tsv")
            ?? throw new InvalidDataException("Missing headphone data.");
        using var reader = new StreamReader(stream);
        var catalog = new HeadphoneCatalog();
        var frequencies = ReadSamples((reader.ReadLine() ?? throw new InvalidDataException()).Split('\t'));
        if (frequencies.Length < 2 || frequencies[0] != 20 || frequencies[^1] != 20000)
            throw new InvalidDataException("Invalid frequency range.");

        for (int i = 1; i < frequencies.Length; i++)
            if (!double.IsFinite(frequencies[i]) || frequencies[i] <= frequencies[i - 1])
                throw new InvalidDataException("Invalid frequency grid.");

        while (reader.ReadLine() is { } line)
        {
            string[] fields = line.Split('\t');
            if (fields.Length != frequencies.Length + 5 || fields[4] is not ("in-ear" or "over-ear" or "earbud"))
                throw new InvalidDataException("Unknown headphone type.");
            double[] gains = ReadSamples(fields);
            var samples = new CurvePoint[gains.Length];
            for (int i = 0; i < gains.Length; i++)
            {
                if (!double.IsFinite(gains[i]))
                    throw new InvalidDataException("Invalid response.");
                samples[i] = new(frequencies[i], gains[i]);
            }
            var response = new Response(fields[2], fields[1], fields[3], fields[4], samples);
            if (fields[0] == "target") catalog._targets.Add(response.Name, response);
            else if (fields[0] == "measurement")
            {
                catalog._measurements.Add(response.Name, response);
                catalog._search.Add((SearchKey(response.Name), response.Name));
            }
            else throw new InvalidDataException("Unknown response type.");
        }
        if (plugins != null)
        {
            foreach (var entry in plugins.Responses)
            {
                // Compare uses matching sample indices. Align sparse plugin points to the embedded grid once.
                var samples = new CurvePoint[frequencies.Length];
                int left = 0;
                for (int i = 0; i < frequencies.Length; i++)
                {
                    double hz = frequencies[i];
                    // Both grids are sorted and share endpoints. Advance through the source only once.
                    while (entry.Samples[left + 1].Frequency < hz) left++;
                    samples[i] = new(hz, CorrectionCurve.Evaluate(entry.Samples.AsSpan(left, 2), hz));
                }
                string form = entry.Group.EndsWith("in-ear", StringComparison.Ordinal) ? "in-ear" : "over-ear";
                var response = new Response(entry.Name, entry.Group, entry.Source, form, samples);
                if (entry.IsTarget) catalog._targets.TryAdd(entry.Name, response);
                else if (catalog._measurements.TryAdd(entry.Name, response))
                    catalog._search.Add((SearchKey(entry.Name), entry.Name));
            }
        }
        catalog._search.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return catalog;
    }

    private static double[] ReadSamples(string[] fields) =>
        fields.Skip(5).Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();

    private static string SearchKey(string text) => new(text.Where(char.IsLetterOrDigit).ToArray());

    internal string[] Search(string query, int limit = int.MaxValue)
    {
        string key = SearchKey(query);
        return _search.Where(item => item.Key.Contains(key, StringComparison.OrdinalIgnoreCase))
            .Take(limit).Select(item => item.Name).ToArray();
    }

    internal string[] TargetsFor(string name) => _measurements.TryGetValue(name, out var measurement)
        ? _targets.Values.Where(t => t.Group == measurement.Group).Select(t => t.Name).ToArray() : [];

    internal Comparison? Compare(string name, string? target)
    {
        if (target == null || !_measurements.TryGetValue(name, out var measurement)
            || !_targets.TryGetValue(target, out var goal) || goal.Group != measurement.Group) return null;

        // Leave spare nodes for manual edits. Limit boosts into dips and taper treble correction.
        ReadOnlySpan<double> anchors = [20, 31.5, 50, 80, 125, 200, 315, 500, 800, 1000, 1250, 1600, 2000,
            2500, 3150, 4000, 5000, 6300, 8000, 10000, 12500, 16000, 20000];
        var points = new CurvePoint[anchors.Length];
        int sample = 0;
        for (int i = 0; i < anchors.Length; i++)
        {
            while (measurement.Samples[sample].Frequency < anchors[i]) sample++;
            var (hz, db) = measurement.Samples[sample];
            double difference = goal.Samples[sample].GainDb - db;
            double strength = Math.Clamp(Math.Log2(16000 / hz), 0, 1);
            points[i] = new(hz, Math.Round(Math.Clamp(difference, -12, 6) * strength, 2));
        }
        return new(measurement, goal, points);
    }
}
