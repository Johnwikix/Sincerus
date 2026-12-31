using System.Text.Json;
using BassPlayerIpc.Shared;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel.Controls;

internal static class AudioPluginChecks
{
    public static async Task RunAsync()
    {
        string root = PluginDirectories.Audio;
        string sample = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "sample-audio.json"));
        var before = AppSettings.Dsp;
        var oldScene = AppSettings.SceneEqualizer;
        if (Directory.Exists(root)) throw new IOException("Audio test directory already exists.");
        try
        {
            void Write(string folder, string contents)
            {
                string path = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
                File.WriteAllText(Path.Combine(path, "manifest.json"), contents);
            }

            CheckStandaloneSamples(sample, body => Write("01-first", body));
            Write("00-broken", "{");
            Write("01-first", sample);
            Write("02-duplicate", sample.Replace("studio", "STUDIO").Replace("1.1", "1.2"));
            Write("03-bad-band", sample.Replace("studio", "bad-band").Replace("1.1", "1.2").Replace("7200", "1800"));
            Write("04-bad-target", sample.Replace("studio", "bad-target").Replace("1.1", "1.2").Replace("[1000, 0]", "[1000, 1]"));
            Write("05-invalid-scene", sample.Replace("studio", "bad-scene").Replace("ClearVocals", "9"));
            Write("06-bad-width", sample.Replace("studio", "bad-width").Replace("1.1", "1e1000"));
            Write("07-reserved", sample.Replace("studio", "reserved"));
            Write("08-unknown", sample.Replace("studio", "extra").Replace("1.1", "1.2").Replace("stereoWidth", "script"));
            Write("09-oversize", sample.Replace("studio", "big").Replace("1.1", "1.2").PadRight(1024 * 1024 + 1));
            Write("10-duplicate-key", sample.Replace("studio", "bad-key").Replace("1.1", "1.2")
                .Replace("\"schemaVersion\":", "\"schemaVersion\": 1, \"schemaVersion\":"));
            Write("11-good", """
                {"schemaVersion":1,"id":"solo","quickPresets":[
                  {"id":"stage","name":"Stage","concertHallEnabled":true},
                  {"id":"compress","name":"Compressor","compressor":{"thresholdDb":-20,"ratio":3,"makeupDb":1}},
                  {"id":"both","name":"Mix","concertHallEnabled":true,"compressor":{"thresholdDb":-20,"ratio":3,"makeupDb":1}},
                  {"id":"fraction","name":"Fraction","stereoWidth":1.282}
                ]}
                """);

            Write("12-legacy", """
                {"schemaVersion":1,"id":"legacy","quickPresets":[
                  {"id":"radio","name":"Radio old","equalizer":"Radio","compressor":{"thresholdDb":-30,"ratio":5,"makeupDb":0}}
                ]}
                """);
            Write("13-alias", """
                {"schemaVersion":1,"id":"aliases","quickPresets":[
                  {"id":"a","name":"First","stereoWidth":1.04},
                  {"id":"b","name":"Second","stereoWidth":1.04}
                ]}
                """);
            var catalog = await AudioPluginCatalog.GetAsync();
            Check(catalog.Responses.Count == 2 && catalog.Equalizers.Count == 1 && catalog.QuickPresets.Count == 13,
                "Invalid, oversized or duplicate packages partially loaded, or a valid package was dropped");
            var headphones = HeadphoneCatalog.Load(catalog);
            const string model = "Studio Demo 01 [studio]", target = "Soft Reference [studio]";
            Check(headphones.TargetsFor(model).First() == "Harman over-ear 2018"
                && headphones.TargetsFor("FiiO FT1").Contains(target)
                && headphones.Compare("FiiO FH5", target) == null, "Built-in compatibility or target isolation failed");
            var comparison = headphones.Compare(model, target)!;
            Check(comparison.Measurement.Samples.Select(p => p.Frequency).SequenceEqual(comparison.Target.Samples.Select(p => p.Frequency))
                && comparison.Correction.Single(p => p.Frequency == 1000).GainDb == 0
                && comparison.Correction[0].GainDb == -1 && comparison.Correction[^1].GainDb == 0, "Response resampling failed");
            _ = CorrectionCurve.Parse(CorrectionCurve.Encode(comparison.Correction));

            var eq = catalog.Equalizers["audio:studio/focus"];
            var copy = EqualizerHelper.Snapshot(eq.Name, eq.Bands);
            copy.Bands[1].GainDb = -2;
            var restored = EqualizerHelper.Parse(EqualizerHelper.Serialize(copy))!;
            Check(eq.Bands[1].GainDb == 1.2 && restored.Bands[1] is { GainDb: -2, Q: 1.1, FrequencyHz: 1800 },
                "Snapshot mutated the plugin or lost the personal EQ edit");

            AppSettings.Dsp = new DspSettings { PlaybackRate = 1.25, Crossfeed = 0.4 };
            AppSettings.SceneEqualizer = SceneEqualizer.Personal;
            var db = new MusicDatabaseService();
            var ipc = new IpcService();
            ipc.ChangeOutput("test");
            var license = new LicenseService();
            var vm = new DspSettingsViewModel(ipc, db, license, new());
            var other = new DspSettingsViewModel(ipc, db, license, new());
            int changes = 0;
            vm.QuickPresetOptionsChanged += () =>
            {
                changes++;
                vm.QuickPresetIndex = 0; // Simulate the selection emitted while rebuilding the ComboBox.
            };
            await other.OnViewLoadedAsync();
            await vm.OnViewLoadedAsync(trackCorrectionDevices: false);
            Check(changes > 0 && vm.QuickPresetCount == 14 && vm.QuickPresetName(8) == "Evening [studio]"
                && vm.QuickPresetIndex == 13 && !vm.CanApplyQuickPreset(13), "Dynamic menu binding or custom index failed");
            var unchanged = AppSettings.Dsp;
            ipc.ChangeOutput("test", channels: 6);
            vm.QuickPresetIndex = 8;
            vm.QuickPresetIndex = 9;
            vm.QuickPresetIndex = 11;
            Check(AppSettings.Dsp == unchanged && !vm.CanApplyQuickPreset(8) && !vm.CanApplyQuickPreset(9)
                && vm.CanApplyQuickPreset(10) && !vm.CanApplyQuickPreset(11), "Multichannel guard failed");
            ipc.ChangeOutput("test", channels: 1);
            Check(!vm.CanApplyQuickPreset(8) && vm.CanApplyQuickPreset(9) && vm.CanApplyQuickPreset(11)
                && vm.CanApplyQuickPreset(2), "Mono signal rejected a supported reverb or accepted a stereo-only preset");
            ipc.ChangeOutput("test", channels: 2);
            license.SetRestricted(LicenseFeature.StereoWidth);
            vm.QuickPresetIndex = 8;
            Check(AppSettings.Dsp == unchanged, "Restricted plugin bypassed the license guard");
            license.SetRestricted(LicenseFeature.None);
            vm.QuickPresetIndex = 8;
            Check(vm.QuickPresetIndex == 8 && AppSettings.SceneEqualizer == SceneEqualizer.ClearVocals
                && AppSettings.Dsp is { Crossfeed: 0, PlaybackRate: 1.25, CompressorEnabled: true, StereoWidth: 1.1 }
                && db.SavedDsp == AppSettings.Dsp, "Quick preset was not applied and saved by value");
            other.Balance = 10;
            Check(vm.QuickPresetIndex == 8 && AppSettings.Dsp.CompressorEnabled, "Settings page overwrote the menu preset");
            await other.StopAsync();
            var selected = catalog.QuickPresets[8];
            Check(selected.Id == "audio:studio/evening" && catalog.GetQuickPresetIndex(db.SavedDsp!, selected.Settings.Equalizer) == 8,
                "Saved quick preset identity did not round-trip");
            Check(AudioPluginCatalog.BuiltIns.GetQuickPresetIndex(db.SavedDsp!, selected.Settings.Equalizer) == 8
                && AudioPluginCatalog.BuiltIns.QuickPresets.Count == 8, "Uninstalled quick preset must fall back to Custom");
            vm.QuickPresetIndex = 12;
            vm.Balance = 11;
            Check(vm.QuickPresetIndex == 12 && AppSettings.Dsp.StereoWidth == 1.282,
                "Unrelated edit lost the saved fractional plugin width");
            Check(other.StereoWidth == 1.1 * 100, "Closed editor still observed preset changes");
            await vm.StopAsync();
            Console.WriteLine("PASS: audio manifest isolation, response groups, snapshots, quick presets and channel/license guards.");
        }
        finally
        {
            AppSettings.Dsp = before;
            AppSettings.SceneEqualizer = oldScene;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void CheckStandaloneSamples(string sample, Action<string> write)
    {
        using var document = JsonDocument.Parse(sample);
        foreach (string key in new[] { "measurements", "targets", "equalizers", "quickPresets" })
        {
            string entries = document.RootElement.GetProperty(key).GetRawText();
            write($$"""{"schemaVersion":1,"id":"studio","{{key}}":{{entries}}}""");
            var catalog = AudioPluginCatalog.Scan(PluginDirectories.Audio);
            Check(catalog.Responses.Count == (key is "measurements" or "targets" ? 1 : 0)
                && catalog.Equalizers.Count == (key == "equalizers" ? 1 : 0)
                && catalog.QuickPresets.Count == DspQuickPreset.BuiltIns.Length + (key == "quickPresets" ? 1 : 0),
                $"Unexpected entries from standalone {key}");
            bool usable = key switch
            {
                "measurements" => HeadphoneCatalog.Load(catalog).Compare("Studio Demo 01 [studio]", "Harman over-ear 2018") != null,
                "targets" => HeadphoneCatalog.Load(catalog).Compare("FiiO FT1", "Soft Reference [studio]") != null,
                "equalizers" => catalog.Equalizers["audio:studio/focus"].Bands[1] is { FrequencyHz: 1800, Q: 1.1 },
                _ => catalog.QuickPresets[^1].Settings.Apply(new()).StereoWidth == 1.1
            };
            Check(usable, $"Standalone {key} example is unusable");
        }

        const string boundary = """
            {"schemaVersion":1,"id":"edge","measurements":[{"id":"boundary","name":"Limit","group":"over-ear",
             "source":"fixture","samples":[[20,-80],[999.99,80],[1000,0],[1000.01,80],[20000,-80]]}]}
            """;
        write(boundary);
        var edge = AudioPluginCatalog.Scan(PluginDirectories.Audio);
        var grid = HeadphoneCatalog.Load(edge).Compare("Limit [edge]", "Harman over-ear 2018")!;
        Check(grid.Measurement.Samples.All(p => p.GainDb == CorrectionCurve.Evaluate(edge.Responses[0].Samples, p.Frequency))
            && grid.Correction.All(p => p.GainDb is >= -12 and <= 6), "Extreme response interpolation or clamping failed");
        write(boundary.Replace("1000.01", "1000.009"));
        Check(AudioPluginCatalog.Scan(PluginDirectories.Audio).Responses.Count == 0, "Accepted sub-minimum frequency spacing");
        Console.WriteLine("PASS: four independent studio examples, exact 0.01 Hz spacing and extreme response interpolation.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }
}
