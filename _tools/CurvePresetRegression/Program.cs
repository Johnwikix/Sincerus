using WinUIMusicPlayer.Utils;
using BassPlayerIpc.Shared;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Controls;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
var store = new CurvePresetService();
var original = new CurvePreset("Reference", CorrectionCurve.Flat);
await store.SaveAsync([original]);
var ipc = new IpcService();
var database = new MusicDatabaseService();
var responseLicense = new LicenseService();
WinUIMusicPlayer.App.Services = new Dictionary<Type, object>
{
    [typeof(IpcService)] = ipc,
    [typeof(LicenseService)] = responseLicense
};
await AudioPluginChecks.RunAsync();
CheckPersonalEq();
await CheckHeadphonesAndInsertion();

void CheckPersonalEq()
{
    var before = AppSettings.EqualizerBands;
    var correction = AppSettings.Dsp;
    var eq = new EqualizerPointViewModel();
    var fallback = EqualizerHelper.Normalize(null);
    Check(fallback.Bands.Count == 3 && EqualizerHelper.GetGains(fallback).Length == 3, "Missing settings must start flat");
    eq.SetBands(fallback.Bands.ToArray());
    Check(!eq.InsertPoint(500), "Disabled EQ accepted an edit");
    eq.CanEdit = true;
    eq.Bass = 4.2;
    eq.Midrange = -2;
    eq.Treble = -0.1;
    Check(eq.Bands.Length == 3 && eq.Bands[0].GainDb == 4.2 && eq.Bands[2].GainDb == -0.1,
        "Sliders did not reuse EQ anchors");
    Check(eq.InsertPoint(735) && eq.Gain == 0 && !eq.InsertPoint(735), "Inserting must be neutral and distinct");
    eq.MovePoint(eq.Selected, 740, 2);
    eq.Quality = 4.5;
    Check(eq.Frequency == 740 && eq.Gain == 2 && AppSettings.EqualizerBands[eq.Selected].Q == 4.5, "Inspector lost point edits");
    eq.RemovePointCommand.Execute(null);
    eq.MovePoint(0, 80, -3);
    Check(eq.Bass == -3 && eq.Bands.Length == 3, "Graph and tone control out of sync");
    eq.MovePoint(0, 110, -3);
    eq.Bass = 2;
    Check(eq.Bands.Length == 4 && eq.Bands[0].FrequencyHz == 80 && eq.Bands[1].FrequencyHz == 110,
        "A moved point was overwritten by a quick control");
    while (eq.AddPointCommand.CanExecute(null)) eq.AddPointCommand.Execute(null);
    Check(eq.Bands.Length == EqParameters.MaxPoints && !eq.InsertPoint(18500), "Invalid EQ point cap");
    eq.ResetFlatCommand.Execute(null);
    Check(eq.Bands.Length == 3 && eq.Bass == 0 && AppSettings.Dsp == correction && !AppSettings.IsCustomCorrectionDraft,
        "Personal EQ edits changed headphone correction");
    AppSettings.EqualizerBands = before;
    Console.WriteLine("PASS: independent EQ points, gain/Q edits, three linked sliders, reset and point cap.");
}

async Task CheckHeadphonesAndInsertion()
{
    var catalog = HeadphoneCatalog.Load();
    var models = catalog.Search("");
    Check(models.Length == 4796, "Unexpected measurement count");
    Check(catalog.Search("hd600").Contains("Sennheiser HD 600"), "Model search should tolerate punctuation and spacing");
    Check(catalog.Compare("FiiO FH5", "Harman over-ear 2018") == null, "Wrong target type accepted");
    var profiles = new HashSet<string>();
    var sources = new HashSet<string>();
    int comparisons = 0;
    foreach (string model in models)
    {
        var targets = catalog.TargetsFor(model);
        Check(targets.Length >= 2, $"Missing targets for {model}");
        foreach (string target in targets)
        {
            var pair = catalog.Compare(model, target)!;
            profiles.Add(pair.Target.Name);
            sources.Add(pair.Measurement.Source);
            Check(pair.Target.Group == pair.Measurement.Group && !string.IsNullOrWhiteSpace(pair.Measurement.Source),
                "Wrong rig or missing source");
            var correction = CorrectionCurve.Parse(CorrectionCurve.Encode(pair.Correction));
            Check(correction.Length < CorrectionCurve.MaxPoints && correction.All(p => p.GainDb is >= -12 and <= 6)
                && correction[^1].GainDb == 0 && correction[^2].GainDb == 0
                && correction.Single(p => p.Frequency == 1000).GainDb == 0, $"Bad correction for {model}");
            double difference = pair.Target.Samples[0].GainDb - pair.Measurement.Samples[0].GainDb;
            Check(Math.Abs(correction[0].GainDb - Math.Clamp(difference, -12, 6)) < 0.001, "Correction sign or clamp");
            comparisons++;
        }
    }

    Check(profiles.Count == 40 && sources.Count == 22 && comparisons == 36849, "Missing profile or provider");
    Check(catalog.Compare("FiiO FT1", "Innerfidelity Harman over-ear 2018") == null, "Mixed measurement rigs");
    Check(catalog.Search("", 80).Length == 80, "Search must bound the suggestion list");
    var saved = AppSettings.Dsp;
    AppSettings.Dsp = saved with { ConvolutionSource = ConvolutionSource.Wave, ImpulsePath = "example.wav",
        ConvolutionEnabled = true, AutoPreamp = false, HeadroomDb = -3 };
    var editor = new ConvolutionCurveViewModel(ipc, store, database, responseLicense);
    Check(!editor.InsertPoint(500), "Closed editor accepted click");
    await editor.OpenAsync();
    var wave = AppSettings.Dsp;
    await editor.LoadHeadphonesAsync();
    Check(!editor.CanSelectTarget && editor.Targets.Length == 0, "Targets enabled with no model");
    editor.SearchHeadphones("Studio Demo 01");
    Check(editor.Suggestions.Contains("Studio Demo 01 [studio]"), "Plugin headphone missing from suggestions");
    editor.SelectHeadphone("Studio Demo 01 [studio]");
    editor.Target = "Soft Reference [studio]";
    Check(editor.CanApplyHeadphones && editor.Comparison!.Correction[0].GainDb == -1 && AppSettings.Dsp == wave,
        "Selecting plugin measurements must preview without affecting playback");
    editor.SearchHeadphones("FiiO");
    Check(editor.Suggestions.Contains("FiiO FT1") && !editor.CanApplyHeadphones, "Incomplete model selection");
    editor.SelectHeadphone("FiiO FT1");
    Check(editor.Target == "Harman over-ear 2018" && editor.CanSelectTarget && editor.CanApplyHeadphones, "Over-ear default target");
    var first = editor.Comparison!.Correction;
    editor.Target = "Harman over-ear 2015";
    Check(!editor.Comparison!.Correction.SequenceEqual(first), "Changing the target must refresh the preview");
    editor.SearchHeadphones("not-a-model");
    Check(!editor.CanSelectTarget && editor.Target == null && !editor.CanApplyHeadphones && editor.Comparison == null, "A stale match could be applied");
    editor.SelectHeadphone("FiiO FH5");
    Check(editor.Target == "Harman in-ear 2019" && AppSettings.Dsp == wave, "Selection changed settings or mixed form factors");
    responseLicense.SetRestricted(LicenseFeature.Convolution);
    editor.ApplyHeadphonesCommand.Execute(null);
    Check(!editor.InsertPoint(100) && AppSettings.Dsp == wave, "Restricted editor changed DSP");
    responseLicense.SetRestricted(LicenseFeature.None);
    editor.ApplyHeadphonesCommand.Execute(null);
    Check(AppSettings.Dsp is { ConvolutionSource: ConvolutionSource.Curve, ConvolutionEnabled: true, AutoPreamp: false,
        HeadroomDb: -3, ImpulsePath: "example.wav" } && editor.Points.SequenceEqual(editor.Comparison!.Correction)
        && store.Saved.SequenceEqual([original]), "Generated correction altered existing preferences");
    var originalCurve = editor.Draft.CurvePoints;
    Check(editor.CurveEnabled, "Generated curve switch stayed off");
    editor.CurveEnabled = false;
    Check(!AppSettings.Dsp.ConvolutionEnabled && editor.Draft.CurvePoints == originalCurve, "Bypass changed the working curve");
    editor.CurveEnabled = true;
    Check(AppSettings.Dsp.ConvolutionEnabled && AppSettings.Dsp.CurvePoints == originalCurve, "Reactivation dropped the curve");
    double expectedGain = CorrectionCurve.Evaluate(editor.Points, 410);
    Check(editor.InsertPoint(410) && editor.Frequency == 410 && editor.Gain == expectedGain
        && editor.Points[editor.SelectedNode].Frequency == 410, "Click did not select the interpolated point");
    Check(!editor.InsertPoint(410) && !editor.InsertPoint(410.01) && !editor.InsertPoint(double.NaN)
        && !editor.InsertPoint(20001) && !editor.InsertPoint(0), "Invalid or duplicate click accepted");
    editor.MovePoint(editor.SelectedNode, 420, 8);
    Check(editor.Points[editor.SelectedNode] == new CurvePoint(420, 8), "Inserted node did not drag");
    while (editor.CanAdd)
    {
        int count = editor.Points.Length;
        editor.AddPointCommand.Execute(null);
        Check(editor.Points.Length == count + 1, "Keyboard add failed");
    }
    Check(editor.Points.Length == CorrectionCurve.MaxPoints && !editor.InsertPoint(1100), "Control point cap exceeded");
    editor.ResetFlatCommand.Execute(null);
    editor.MovePoint(0, 200, 4);
    editor.MovePoint(1, 8000, -3);
    Check(editor.InsertPoint(30) && editor.SelectedNode == 0 && editor.Gain == 4
        && editor.InsertPoint(18000) && editor.SelectedNode == 3 && editor.Gain == -3, "Extension at either end failed");
    Check(await editor.CloseAsync() && database.SavedDsp!.CurvePoints == editor.Draft.CurvePoints
        && !editor.InsertPoint(900), "Close failed to commit or allowed late input");
    AppSettings.Dsp = saved;
    Console.WriteLine($"PASS: {models.Length} measurements, {comparisons} compatible targets, preview, apply and point insertion.");
}

var vm = new ConvolutionCurveViewModel(ipc, store, database, new LicenseService());
var beforeOpen = AppSettings.Dsp;
await vm.OpenAsync();
Check(AppSettings.Dsp == beforeOpen, "Opening must not enable or rewrite convolution.");
vm.SelectedPreset = vm.Presets[0];
Check(!vm.CanUpdatePreset && vm.CanDeletePreset, "Unchanged preset cannot be updated.");
vm.MovePoint(0, 20, 3);
Check(AppSettings.Dsp.CurvePoints == vm.Draft.CurvePoints && AppSettings.Dsp.ConvolutionEnabled,
    "Curve edits must immediately update the shared DSP settings without Apply.");
Check(vm.SelectedPreset == original && vm.CanUpdatePreset, "Editing must retain the overwrite target.");
Check(vm.Draft.CurvePresetName == "", "Modified draft must not claim the saved preset still matches.");
Check(vm.CanApplyPreset, "A modified selected preset must be available for reapplication.");
vm.AutoPreamp = false;
vm.PreampDb = -4;
await vm.ApplyPresetCommand.ExecuteAsync(null);
Check(vm.Draft.CurvePoints == original.Points && AppSettings.Dsp.CurvePoints == original.Points
    && database.SavedDsp!.CurvePoints == original.Points && store.Saved[0] == original,
    "Apply preset must restore and publish stored points without overwriting the preset.");
Check(vm.PreampDb == -4 && !vm.AutoPreamp && !vm.CanApplyPreset && !vm.CanUpdatePreset,
    "Apply preset preserves preamp settings and disables redundant restore/update actions.");
Microsoft.UI.Dispatching.DispatcherQueueTimer.FirePending();
Check(AppSettings.Dsp.CurvePoints == original.Points, "Pending drag must not overwrite the restored preset.");
vm.MovePoint(0, 20, 3);
await vm.UpdatePresetCommand.ExecuteAsync(null);
Check(store.Saved.Count == 1 && store.Saved[0].Name == "Reference"
    && store.Saved[0].Points == vm.Draft.CurvePoints && !vm.CanUpdatePreset, "Update must replace, not append.");
Check(vm.Draft.CurvePresetName == "Reference", "Updated draft should match its preset.");

vm.MovePoint(0, 20, 4);
var stored = store.Saved[0];
store.FailSave = true;
await vm.UpdatePresetCommand.ExecuteAsync(null);
Check(vm.HasError && vm.CanUpdatePreset && vm.Presets[0] == stored, "Failed update must preserve stored state.");
await vm.DeletePresetCommand.ExecuteAsync(null);
Check(vm.HasError && vm.Presets.Count == 1 && vm.SelectedPreset != null, "Failed delete must preserve selection.");
store.FailSave = false;
store.SaveGate = new();
var update = vm.UpdatePresetCommand.ExecuteAsync(null);
Check(vm.IsPresetBusy && !vm.CanSavePreset && !vm.CanDeletePreset, "Serialize preset mutations.");
Check(!vm.CanApplyPreset, "Restore must be unavailable while the preset is being overwritten.");
store.SaveGate.SetResult();
await update;
store.SaveGate = null;
string draft = vm.Draft.CurvePoints;
await vm.DeletePresetCommand.ExecuteAsync(null);
Check(store.Saved.Count == 0 && vm.Presets.Count == 0 && vm.SelectedPreset == null,
    "Delete must persist and remove selection.");
Check(vm.Draft.CurvePoints == draft && vm.Draft.CurvePresetName == "", "Delete must retain the working curve.");
Check(!vm.CanApplyPreset, "A deleted preset cannot be reapplied.");
vm.PresetName = "New";
await vm.SavePresetCommand.ExecuteAsync(null);
Check(vm.Presets.Count == 1 && vm.SelectedPreset?.Name == "New", "Save new preset still works.");
await vm.SavePresetCommand.ExecuteAsync(null);
Check(vm.HasError && vm.Presets.Count == 1, "Duplicate names remain rejected.");
await vm.CloseAsync();
Check(database.SavedDsp == AppSettings.Dsp && ipc.LastPreview == null,
    "Closing must save live settings without an audition or rollback.");
Console.WriteLine("PASS: live edits, preset update/delete/save-as, persistence and error recovery.");

var global = AppSettings.Dsp;
var a = new CurvePreset("Headphones", "20,-6;20000,-6");
var b = new CurvePreset("Speakers", "20,3;20000,3");
await store.SaveAsync([a, b]);
AppSettings.DeviceCorrections = new DeviceCorrections { Enabled = true, Bindings = [
    new DeviceCorrection { DeviceId = "a", Settings = global with { CurvePoints = a.Points, CurvePresetName = a.Name } },
    new DeviceCorrection { DeviceId = "b", Settings = global with { CurvePoints = b.Points, CurvePresetName = b.Name } }
] };
ipc.ChangeOutput("a");
var following = new ConvolutionCurveViewModel(ipc, store, database, new LicenseService());
await following.OpenAsync();
Check(following.Draft.CurvePoints == a.Points, "Open on actual binding.");
DspSettings Effective() => AppSettings.ResolveResponseSettings(ipc.CurrentDspState?.State.OutputDeviceId,
    ipc.CurrentDspState?.State.OutputGeneration ?? 0);
var bindingLicense = new LicenseService();
var bindingsVm = new DspSettingsViewModel(ipc, database, bindingLicense, new());
await bindingsVm.OnViewLoadedAsync();
bindingsVm.BeginCorrectionEditing(() => following.Draft, following.LoadCorrectionDraft, following.RefreshOutputCorrection);
following.SelectedPreset = following.Presets.First(p => p.Name == b.Name);
Check(Effective().CurvePoints == b.Points && AppSettings.DeviceCorrections.Find("a")!.Settings.CurvePoints == a.Points,
    "Switching presets must play the new curve without overwriting A's saved binding.");
await following.FlushAsync();
Check(ipc.LastPreview!.CurvePoints == b.Points, "Live correction must reach playback.");
await bindingsVm.LoadCorrectionCommand.ExecuteAsync(null);
Check(Effective().CurvePoints == a.Points && following.SelectedPreset?.Name == a.Name,
    "Load correction must restore the saved A curve after manually selecting B's preset.");
following.MovePoint(0, 20, -4);
var editedA = Effective();
Check(AppSettings.DeviceCorrections.Find("a")!.Settings.CurvePoints == a.Points,
    "Dragging must not overwrite the saved correction.");
await bindingsVm.BindCorrectionCommand.ExecuteAsync(null);
Check(AppSettings.DeviceCorrections.Find("a")!.Settings.CurvePoints == editedA.CurvePoints
    && database.SavedCorrections!.Find("a")!.Settings.CurvePoints == editedA.CurvePoints,
    "Explicit Update binding must persist the live curve.");
following.MovePoint(0, 20, -9);
await bindingsVm.LoadCorrectionCommand.ExecuteAsync(null);
Check(Effective().CurvePoints == editedA.CurvePoints, "Load must restore the explicitly updated binding.");
ipc.ChangeOutput("b");
Check(following.Draft.CurvePoints == b.Points, "Switch to B's saved binding.");
following.MovePoint(0, 20, 5);
await following.ApplyPresetCommand.ExecuteAsync(null);
Check(Effective().CurvePoints == b.Points && AppSettings.DeviceCorrections.Find("a")!.Settings.CurvePoints == editedA.CurvePoints,
    "Apply preset restores only the current curve, without changing another device's binding.");
following.MovePoint(0, 20, 5);
await following.FlushAsync();
Check(await following.CloseAsync() && Effective().CurvePoints == following.Draft.CurvePoints,
    "Closing must keep the live curve active without saving the binding.");
following = new ConvolutionCurveViewModel(ipc, store, database, new LicenseService());
await following.OpenAsync();
Check(following.Draft.CurvePoints == Effective().CurvePoints && following.Draft.CurvePoints != b.Points,
    "Reopening the editor must show the still-active live curve.");
await following.ApplyPresetCommand.ExecuteAsync(null);
ipc.ChangeOutput("a");
Check(following.Draft.CurvePoints == editedA.CurvePoints, "A -> B -> A must restore A's saved binding.");
ipc.ChangeOutput("b");
Check(following.Draft.CurvePoints == b.Points, "Returning to B discards its unbound live changes.");
following.MovePoint(0, 20, 8);
ipc.ChangeOutput("b", 100);
Check(following.Points[0].GainDb == 8 && ipc.LastPreview!.CurvePoints == following.Draft.CurvePoints, "A rebuilt output must receive the custom draft with its new generation.");
await following.ApplyPresetCommand.ExecuteAsync(null);
Check(AppSettings.Dsp.CurvePoints == global.CurvePoints, "Device editing must retain the global curve.");
ipc.ChangeOutput("unbound");
Check(!Effective().ConvolutionEnabled, "Unbound output initially bypasses convolution.");
following.MovePoint(0, 20, -2);
Check(AppSettings.DeviceCorrections.Find("unbound") == null && Effective().CurvePoints == following.Draft.CurvePoints,
    "Unbound-device editing is live only and must not create a saved binding.");
ipc.ChangeOutput("");
Check(following.CanEdit && following.IsOfflineEditing, "No endpoint must allow a live session draft.");
AppSettings.DeviceCorrections = AppSettings.DeviceCorrections with { Enabled = false };
Check(following.Draft.CurvePoints == global.CurvePoints, "Leaving device mode restores global settings.");
following.MovePoint(0, 20, 7);
var globalEdit = AppSettings.Dsp;
ipc.ChangeOutput("b");
Check(following.Draft.CurvePoints == globalEdit.CurvePoints, "Global edits survive output switching.");
await following.CloseAsync();
Check(database.SavedDsp == globalEdit, "Close persists the final global edit.");
Console.WriteLine("PASS: load/update binding commands, live-only device edits, reopen, output generations and global mode.");

// Retry is an error recovery action, not an ordinary Apply button.
bindingsVm.EndCorrectionEditing();
Check(!bindingsVm.ShowRetryCorrection && !bindingsVm.CanRetryCorrection, "Healthy bindings must hide Retry.");
database.FailSave = true;
await bindingsVm.BindCorrectionCommand.ExecuteAsync(null);
Check(bindingsVm.ShowRetryCorrection && bindingsVm.CanRetryCorrection, "A failed binding save must expose Retry.");
database.FailSave = false;
await bindingsVm.RetryCorrectionCommand.ExecuteAsync(null);
Check(!bindingsVm.ShowRetryCorrection && !bindingsVm.CanRetryCorrection, "A successful save retry must hide Retry.");
ipc.SetSyncFailed(true);
Check(bindingsVm.ShowRetryCorrection && bindingsVm.CanRetryCorrection, "An IPC failure must expose Retry.");
await bindingsVm.RetryCorrectionCommand.ExecuteAsync(null);
Check(!bindingsVm.ShowRetryCorrection && !bindingsVm.CanRetryCorrection, "Successful synchronization hides Retry.");
Console.WriteLine("PASS: retry visibility and actual retry commands for save/synchronization failures.");

// Exercise both production response VMs, with real FIR and EQ math.
var eqResponse = new FrequencyResponseViewModel();
var convolutionResponse = new FrequencyResponseViewModel();
Check(eqResponse.ShowCombined && eqResponse.ShowOutput && convolutionResponse.ShowCombined && convolutionResponse.ShowOutput,
    "Both editors should start with combined and output curves visible.");
eqResponse.Load(); convolutionResponse.Load();
async Task CheckResponses(string reason)
{
    for (int attempt = 0; attempt < 200; attempt++)
    {
        if (eqResponse.Status != "ResponsePreparing" && convolutionResponse.Status != "ResponsePreparing") break;
        await Task.Delay(20);
    }
    Check(eqResponse.Current != null && convolutionResponse.Current != null, reason + ": response generation failed");
    Check(eqResponse.Current!.Combined[0].SequenceEqual(convolutionResponse.Current!.Combined[0]), reason + ": curves differ");
}
await CheckResponses("initial");
var disabled = eqResponse.Current!;
Check(!disabled.EqEnabled && disabled.BeforePreamp(0, 0, 9) == disabled.BeforePreamp(0, 0, 0),
    "Disabled EQ must not affect the combined overlay.");
var before = eqResponse.Current!.Combined[0].ToArray();
AppSettings.IsEqualizerEnabled = true;
AppSettings.EqualizerBands[0].GainDb = 8;
AppSettings.OnEqUpdated();
await CheckResponses("EQ edit");
Check(!before.SequenceEqual(eqResponse.Current!.Combined[0]), "EQ edit must refresh both curves.");
before = eqResponse.Current!.Combined[0].ToArray();
AppSettings.EqualizerBands[0].Q = 3;
AppSettings.OnEqUpdated();
await CheckResponses("EQ Q edit");
Check(!before.SequenceEqual(eqResponse.Current!.Combined[0]), "Q edit must refresh both curves.");
var live = new ConvolutionCurveViewModel(ipc, store, database, new LicenseService());
await live.OpenAsync();
before = eqResponse.Current!.Combined[0].ToArray();
live.MovePoint(0, 20, -9);
await CheckResponses("convolution edit");
var composed = CorrectionCurve.Compose(CorrectionCurve.Generate(live.Draft.CurvePoints, eqResponse.Current!.Rate),
    [PeakCoefficients.Create(1000, 8, 3, eqResponse.Current.Rate)]);
var combinedSpectrum = ResponseMath.Spectrum(composed.Channels[0]);
var design = CorrectionCurve.Parse(live.Draft.CurvePoints);
for (int i = 0; i < eqResponse.Current.Frequencies.Length; i++)
{
    double level = ResponseMath.MagnitudeDb(combinedSpectrum, eqResponse.Current.Rate, eqResponse.Current.Frequencies[i]);
    Check(Math.Abs(eqResponse.Current.Combined[0][i] - eqResponse.Current.Preamp - level) < 1e-6,
        "The preview counted the legacy preset twice");
    var preview = eqResponse.Current;
    double intended = CorrectionCurve.Evaluate(design, preview.Frequencies[i]) + preview.Eq[i];
    Check(Math.Abs(preview.BeforePreamp(0, i, preview.Eq[i]) - intended) < 1e-6
        && Math.Abs(preview.BeforePreamp(0, i, preview.Eq[i] + 3) - intended - 3) < 1e-6,
        "The EQ overlay must substitute a live edit only once, including for merged FIRs.");
}
Check(!before.SequenceEqual(eqResponse.Current!.Combined[0]), "Convolution edit must refresh the EQ curve without Apply.");
before = eqResponse.Current!.Combined[0].ToArray();
live.AutoPreamp = false;
live.PreampDb = -11;
await CheckResponses("preamp edit");
var attenuated = eqResponse.Current!;
Check(Math.Abs(attenuated.BeforePreamp(0, 0, attenuated.Eq[0]) - design[0].GainDb - attenuated.Eq[0]) < 1e-6
    && Math.Abs(attenuated.Combined[0][0] - ResponseMath.MagnitudeDb(combinedSpectrum, attenuated.Rate, 20) + 11) < 1e-6,
    "Only output preview should include the -11 dB preamp.");
Check(!before.SequenceEqual(eqResponse.Current!.Combined[0]), "Preamp changes must refresh both curves.");
var unifiedDsp = AppSettings.Dsp;
AppSettings.Dsp = unifiedDsp with { AutoPreamp = null, HeadroomDb = 0, ConvolutionTrimDb = -6, AutoConvolutionHeadroom = false };
await CheckResponses("legacy trim");
var legacyPreview = eqResponse.Current!;
Check(Math.Abs(legacyPreview.BeforePreamp(0, 0, 0) - design[0].GainDb) < 1e-6
    && Math.Abs(legacyPreview.Combined[0][0] - ResponseMath.MagnitudeDb(combinedSpectrum, legacyPreview.Rate, 20) + 6) < 1e-6,
    "Legacy trim belongs to output preview only.");
AppSettings.Dsp = unifiedDsp;
AppSettings.DeviceCorrections = AppSettings.DeviceCorrections with { Enabled = true };
ipc.ChangeOutput("a");
await CheckResponses("device A");
Check(AppSettings.ResolveResponseSettings("a").CurvePoints == editedA.CurvePoints, "Response uses A's binding.");
before = eqResponse.Current!.Combined[0].ToArray();
live.MovePoint(0, 20, -10);
await CheckResponses("live device correction");
Check(!before.SequenceEqual(eqResponse.Current!.Combined[0])
    && AppSettings.DeviceCorrections.Find("a")!.Settings.CurvePoints == editedA.CurvePoints,
    "Both response VMs must show live device edits while the saved binding remains intact.");
responseLicense.SetRestricted(LicenseFeature.Convolution);
await CheckResponses("restricted live device correction");
Check(eqResponse.Current!.Fir.SelectMany(x => x).All(x => x == 0), "A live device correction must not bypass the response license gate.");
responseLicense.SetRestricted(LicenseFeature.None);
await CheckResponses("restored live device correction");
await live.CloseAsync();
await CheckResponses("closed live device editor");
Check(Effective().CurvePoints != editedA.CurvePoints, "Closing must retain the audible live curve for EQ.");
live = new ConvolutionCurveViewModel(ipc, store, database, new LicenseService());
await live.OpenAsync();
live.LoadCorrectionDraft(AppSettings.DeviceCorrections.Find("a")!.Settings);
await live.FlushAsync();
await CheckResponses("reload saved device correction");
Check(Effective().CurvePoints == editedA.CurvePoints && ipc.LastPreview!.CurvePoints == editedA.CurvePoints,
    "Loading the saved binding updates both plots and playback.");
ipc.ChangeOutput("missing");
await CheckResponses("unbound bypass");
Check(eqResponse.Current!.Fir.SelectMany(x => x).All(x => x == 0), "Unbound response must have no FIR contribution.");
AppSettings.DeviceCorrections = AppSettings.DeviceCorrections with { Enabled = false };
live.MovePoint(0, 20, 1); live.MovePoint(0, 20, 2); live.MovePoint(0, 20, 3);
await CheckResponses("latest edit wins");
await live.CloseAsync();
await CheckResponses("licensed response before expiration");
var savedResponseSettings = AppSettings.Dsp;
var licensedFir = eqResponse.Current!.Fir[0].ToArray();
Check(licensedFir.Any(x => Math.Abs(x) > 0.01), "Expiration test must start with an audible convolution curve.");
responseLicense.SetRestricted(LicenseFeature.Convolution);
await CheckResponses("trial expired with cached convolution");
Check(eqResponse.Current!.Fir.SelectMany(x => x).All(x => x == 0), "Expired trial must remove cached convolution from both response plots.");
Check(eqResponse.Current.Eq.Any(x => Math.Abs(x) > 0.01)
    && eqResponse.Current.Combined[0].Zip(eqResponse.Current.Eq).All(x => Math.Abs(x.First - x.Second - savedResponseSettings.HeadroomDb) < 1e-9),
    "Expiration must preserve free EQ and manual preamp contributions.");
Check(AppSettings.Dsp == savedResponseSettings, "Response gating must not overwrite saved preferences.");
eqResponse.ShowCombined = false;
convolutionResponse.ShowOutput = false;
eqResponse.Unload(); convolutionResponse.Unload();
eqResponse.Load(); convolutionResponse.Load();
Check(!eqResponse.ShowCombined && eqResponse.ShowOutput && convolutionResponse.ShowCombined && !convolutionResponse.ShowOutput,
    "Reopening a tab must preserve its own layer choices.");
await CheckResponses("open response after expiration");
Check(eqResponse.Current!.Fir.SelectMany(x => x).All(x => x == 0), "Opening an expired response must keep convolution bypassed.");
responseLicense.SetRestricted(LicenseFeature.None);
await CheckResponses("license restored");
Check(eqResponse.Current!.Fir[0].SequenceEqual(licensedFir), "Restoring a license must restore the saved convolution response.");
responseLicense.SetRestricted(LicenseFeature.Convolution);
responseLicense.SetRestricted(LicenseFeature.None);
responseLicense.SetRestricted(LicenseFeature.Convolution);
await CheckResponses("rapid license changes");
Check(eqResponse.Current!.Fir.SelectMany(x => x).All(x => x == 0), "A superseded refresh must not restore restricted convolution.");
AppSettings.Dsp = savedResponseSettings with { AutoPreamp = true };
await CheckResponses("restricted automatic preamp");
var eqOnlyPreamp = ResponseMath.AutoPreampDb(AppSettings.EqualizerBands
    .Select(b => PeakCoefficients.Create(b.FrequencyHz, (float)b.GainDb, (float)b.Q, eqResponse.Current!.Rate)).ToArray(),
    null, eqResponse.Current!.Rate);
Check(Math.Abs(eqResponse.Current.AutoGain - eqOnlyPreamp) < 1e-9,
    "Automatic preamp must exclude cached restricted FIR and still compensate EQ.");
AppSettings.Dsp = savedResponseSettings with { AutoPreamp = null, AutoConvolutionHeadroom = true };
await CheckResponses("restricted legacy convolution headroom");
Check(eqResponse.Current!.AutoGain == 0, "Legacy automatic convolution headroom must ignore a restricted cached FIR.");
AppSettings.Dsp = savedResponseSettings;
await CheckResponses("restore saved preferences");
eqResponse.Unload(); convolutionResponse.Unload();
responseLicense.SetRestricted(LicenseFeature.None);
Console.WriteLine("PASS: both real response VMs refresh on EQ, convolution, device binding and rapid edits.");
Console.WriteLine("PASS: response license expiration, cached FIR bypass, free EQ/preamp, reopen and license restoration.");

var saving = new ConvolutionCurveViewModel(ipc, store, database, new LicenseService());
await saving.OpenAsync();
saving.MovePoint(0, 20, 4);
database.SaveGate = new();
var pending = saving.FlushAsync();
saving.MovePoint(0, 20, 6);
database.SaveGate.SetResult();
await pending;
database.SaveGate = null;
Check(database.SavedDsp!.CurvePoints == saving.Draft.CurvePoints, "In-flight save must drain newer edits.");
saving.MovePoint(0, 20, 8);
database.FailSave = true;
Check(!await saving.CloseAsync() && saving.HasError, "Failed save remains visible and retryable.");
database.FailSave = false;
Check(await saving.CloseAsync() && database.SavedDsp!.CurvePoints == saving.Draft.CurvePoints,
    "Retry close persists the latest curve.");
Console.WriteLine("PASS: slow saves preserve newer edits; failed saves can be retried on close.");

var offline = new ConvolutionCurveViewModel(ipc, store, database, new LicenseService());
await offline.OpenAsync();
offline.MovePoint(0, 20, -7);
ipc.FailPublish = true;
Check(await offline.CloseAsync() && database.SavedDsp!.CurvePoints == offline.Draft.CurvePoints,
    "Offline playback must not prevent saving or closing; IPC owns synchronization retries.");
ipc.FailPublish = false;
Console.WriteLine("PASS: offline playback still saves live edits and permits closing.");

// A delayed preset overwrite must not steal selection from the newly active device.
await store.SaveAsync([a, b]);
AppSettings.DeviceCorrections = new DeviceCorrections { Enabled = true, Bindings = [
    new DeviceCorrection { DeviceId = "a", Settings = AppSettings.Dsp with { CurvePoints = a.Points, CurvePresetName = a.Name } },
    new DeviceCorrection { DeviceId = "b", Settings = AppSettings.Dsp with { CurvePoints = b.Points, CurvePresetName = b.Name } }
] };
ipc.ChangeOutput("a");
var switching = new ConvolutionCurveViewModel(ipc, store, database, new LicenseService());
await switching.OpenAsync();
switching.MovePoint(0, 20, -8);
store.SaveGate = new();
var overwrite = switching.UpdatePresetCommand.ExecuteAsync(null);
ipc.ChangeOutput("b");
switching.SelectedPreset = switching.Presets.First(p => p.Name == b.Name);
switching.MovePoint(0, 20, 9);
store.SaveGate.SetResult();
await overwrite;
store.SaveGate = null;
Check(switching.SelectedPreset?.Name == b.Name && switching.CanApplyPreset,
    "A delayed overwrite on A must preserve B's preset selection and restore action.");
var preservedA = AppSettings.DeviceCorrections.Find("a")!.Settings;
await switching.ApplyPresetCommand.ExecuteAsync(null);
Check(Effective().CurvePoints == b.Points
    && AppSettings.DeviceCorrections.Find("a")!.Settings == preservedA,
    "After the delayed save, Apply must restore B, never A's preset.");
await switching.CloseAsync();
Console.WriteLine("PASS: delayed preset saves cannot change the active device's restore target.");

// An already open editor must follow license changes, not just the entry button.
var license = new LicenseService();
var licensedEditor = new ConvolutionCurveViewModel(ipc, store, database, license);
await licensedEditor.OpenAsync();
var savedBeforeRestriction = AppSettings.Dsp;
license.SetRestricted(LicenseFeature.Convolution);
Check(!licensedEditor.CanEdit && !licensedEditor.CanSavePreset && !licensedEditor.CanDeletePreset
    && !licensedEditor.AddPointCommand.CanExecute(null), "Open editor did not lock after license change.");
licensedEditor.MovePoint(0, 20, 11);
Check(AppSettings.Dsp == savedBeforeRestriction, "Locked editor changed saved preferences.");
license.SetRestricted(LicenseFeature.None);
Check(licensedEditor.CanEdit && licensedEditor.AddPointCommand.CanExecute(null), "Editor did not unlock after license recovery.");
license.SetRestricted(LicenseFeature.Preamp);
Check(licensedEditor.CanEdit && !licensedEditor.PreampEditable && !licensedEditor.ManualGainEnabled,
    "Adding only preamp to the policy must leave curve editing available.");
double preservedGain = AppSettings.Dsp.HeadroomDb;
licensedEditor.PreampDb = preservedGain + 1;
Check(AppSettings.Dsp.HeadroomDb == preservedGain, "Curve editor bypassed the configurable preamp gate.");
await licensedEditor.CloseAsync();
bindingLicense.SetRestricted(LicenseFeature.Convolution);
bool modeBeforeRestriction = bindingsVm.DeviceCorrectionEnabled;
bindingsVm.DeviceCorrectionEnabled = !modeBeforeRestriction;
Check(bindingsVm.DeviceCorrectionEnabled == modeBeforeRestriction && !bindingsVm.CanChangeCorrectionMode
    && !bindingsVm.BindCorrectionCommand.CanExecute(null), "Device binding bypassed the convolution gate.");
await bindingsVm.StopAsync();
Console.WriteLine("PASS: live convolution editor and device bindings follow the feature gate without changing saved settings.");

// Use the production correction output publisher even while no dialog is open.
AppSettings.DeviceCorrections = AppSettings.DeviceCorrections with { Enabled = false };
AppSettings.DeviceCorrections = new DeviceCorrections { Enabled = true, Bindings = [
    new DeviceCorrection { DeviceId = "cold-a", Settings = AppSettings.Dsp with { CurvePoints = a.Points, CurvePresetName = a.Name } },
    new DeviceCorrection { DeviceId = "cold-b", Settings = AppSettings.Dsp with { CurvePoints = b.Points, CurvePresetName = b.Name } }
] };
var coldStore = new CurvePresetService();
await coldStore.SaveAsync([a, b]);
var coldIpc = new IpcService();
var coldDatabase = new MusicDatabaseService();
var coldLicense = new LicenseService();
var cold = new ConvolutionCurveViewModel(coldIpc, coldStore, coldDatabase, coldLicense);
await cold.OpenAsync();
cold.SelectedPreset = cold.Presets.First(p => p.Name == a.Name);
cold.MovePoint(0, 20, -11);
var customCurve = cold.Draft.CurvePoints;
var globalCurve = AppSettings.Dsp.CurvePoints;
Check(cold.CanEdit && cold.IsOfflineEditing && AppSettings.IsCustomCorrectionDraft, "Cold start must create a live session draft.");
await cold.CloseAsync();
Check((coldDatabase.SavedDsp == null || coldDatabase.SavedDsp.CurvePoints == globalCurve) && coldDatabase.SavedCorrections == null,
    "Closing must not persist the custom curve as global settings or device bindings.");
coldIpc.ChangeOutput("cold-a");
Check(coldIpc.LastPreview?.CurvePoints == customCurve && coldIpc.PreviewDeviceId == "cold-a",
    "First playback with the dialog closed must publish the unsaved draft.");
cold = new ConvolutionCurveViewModel(coldIpc, coldStore, coldDatabase, coldLicense);
await cold.OpenAsync();
Check(cold.Draft.CurvePoints == customCurve && cold.SelectedPreset?.Name == a.Name && cold.CanApplyPreset,
    "Reopening after first playback must preserve both draft and its reapply target.");
coldIpc.ChangeOutput("");
coldIpc.ChangeOutput("COLD-A", 499);
Check(cold.Draft.CurvePoints == customCurve && coldIpc.LastPreview?.CurvePoints == customCurve
    && coldIpc.PreviewGeneration == 499 && !cold.IsOfflineEditing,
    "Unplugging and reconnecting the same endpoint must preserve its unsaved draft.");
coldIpc.ChangeOutput("");
cold.MovePoint(0, 20, -6);
coldIpc.ChangeOutput("cold-b");
Check(!AppSettings.IsCustomCorrectionDraft && cold.SelectedPreset?.Name == b.Name && cold.Draft.CurvePoints == b.Points
    && coldIpc.LastPreview == null, "A draft must not mask B's binding in the player or editor.");
cold.MovePoint(0, 20, 4);
Microsoft.UI.Dispatching.DispatcherQueue.DeferCallbacks = true;
coldIpc.ChangeOutput("cold-a", 500);
cold.MovePoint(0, 20, 7);
Check(!AppSettings.IsCustomCorrectionDraft && AppSettings.ResolveResponseSettings("cold-a", 500).CurvePoints == a.Points,
    "A drag from B queued during the output switch must not overwrite A.");
coldIpc.ChangeOutput("cold-b", 501);
Microsoft.UI.Dispatching.DispatcherQueue.Drain();
Microsoft.UI.Dispatching.DispatcherQueue.DeferCallbacks = false;
Check(cold.SelectedPreset?.Name == b.Name && cold.Draft.CurvePoints == b.Points && coldIpc.LastPreview == null,
    "Rapid changes must not resurrect a discarded draft when the UI queue catches up.");
coldIpc.ChangeOutput("cold-a", 502);
Check(cold.SelectedPreset?.Name == a.Name && cold.Draft.CurvePoints == a.Points, "A must restore its saved preset.");
cold.MovePoint(0, 20, -9);
await cold.FlushAsync();
Check(coldIpc.LastPreview?.CurvePoints == cold.Draft.CurvePoints && coldIpc.PreviewDeviceId == "cold-a",
    "Editing after a switch must affect the current audio output.");
await cold.ApplyPresetCommand.ExecuteAsync(null);
Check(!AppSettings.IsCustomCorrectionDraft && coldIpc.LastPreview?.CurvePoints == a.Points,
    "Reapplying the preset must immediately audition it and exit custom mode.");
coldIpc.ChangeOutput("cold-b");
Check(cold.Draft.CurvePoints == b.Points && coldIpc.LastPreview == null,
    "After reapply, switching devices must restore saved bindings without restarting or toggling.");
cold.MovePoint(0, 20, 7);
cold.MovePoint(0, 20, 3);
Check(!cold.CanUpdatePreset && cold.CanApplyPreset, "A draft identical to its preset must still allow exiting custom mode.");
await cold.ApplyPresetCommand.ExecuteAsync(null);
coldIpc.ChangeOutput("cold-a");
Check(cold.Draft.CurvePoints == a.Points, "Reapplying an identical preset must restore automatic binding.");
cold.MovePoint(0, 20, 9);
cold.SelectedPreset = cold.Presets.First(p => p.Name == b.Name);
await cold.FlushAsync();
Check(!AppSettings.IsCustomCorrectionDraft && coldIpc.LastPreview?.CurvePoints == b.Points,
    "Selecting another preset also exits custom mode and auditions it immediately.");
coldIpc.ChangeOutput("cold-b");
coldIpc.ChangeOutput("cold-a");
Check(cold.Draft.CurvePoints == a.Points, "Preset selection must leave subsequent automatic binding intact.");
var coldBindings = new DspSettingsViewModel(coldIpc, coldDatabase, coldLicense, new());
await coldBindings.OnViewLoadedAsync();
coldBindings.BeginCorrectionEditing(() => cold.Draft, cold.LoadCorrectionDraft, cold.RefreshOutputCorrection);
cold.MovePoint(0, 20, 4);
coldBindings.SelectedCorrectionDevice = new BassOutputDevice { EndpointId = "cold-b", Name = "Speakers" };
await coldBindings.BindCorrectionCommand.ExecuteAsync(null);
Check(AppSettings.IsCustomCorrectionDraft && coldDatabase.SavedCorrections!.Find("cold-b")!.Settings.CurvePoints == cold.Draft.CurvePoints,
    "Saving a binding stores a snapshot but does not implicitly apply a preset.");
await coldBindings.LoadCorrectionCommand.ExecuteAsync(null);
await cold.FlushAsync();
Check(!AppSettings.IsCustomCorrectionDraft && coldIpc.LastPreview?.CurvePoints == cold.Draft.CurvePoints,
    "Explicitly loading a saved binding must exit custom mode and audition on the current output.");
cold.MovePoint(0, 20, 10);
AppSettings.DeviceCorrections = AppSettings.DeviceCorrections with { Enabled = false };
AppSettings.DeviceCorrections = AppSettings.DeviceCorrections with { Enabled = true };
Check(!AppSettings.IsCustomCorrectionDraft && cold.Draft.CurvePoints == a.Points,
    "Toggling binding mode clears the session draft and restores the actual binding.");
coldBindings.EndCorrectionEditing();
await coldBindings.StopAsync();
await cold.CloseAsync();

// An offline preset applies once to the first output, then follows normal device bindings.
AppSettings.DeviceCorrections = AppSettings.DeviceCorrections with { Enabled = false };
AppSettings.DeviceCorrections = AppSettings.DeviceCorrections with { Enabled = true };
coldIpc.ChangeOutput("");
cold = new ConvolutionCurveViewModel(coldIpc, coldStore, coldDatabase, coldLicense);
await cold.OpenAsync();
cold.SelectedPreset = cold.Presets.First(p => p.Name == b.Name);
await cold.CloseAsync();
coldIpc.ChangeOutput("cold-a");
Check(coldIpc.LastPreview?.CurvePoints == b.Points && !AppSettings.IsCustomCorrectionDraft,
    "Offline preset must be applied to the first real output without requiring an open editor.");
coldIpc.ChangeOutput("cold-b");
coldIpc.ChangeOutput("cold-a");
Check(AppSettings.ResolveResponseSettings("cold-a", coldIpc.CurrentDspState!.State.OutputGeneration).CurvePoints == a.Points,
    "Pending offline preset must not become a permanent cross-device override.");

// Every response graph resolves the same audible session draft.
WinUIMusicPlayer.App.Services = new Dictionary<Type, object>
{
    [typeof(IpcService)] = coldIpc,
    [typeof(LicenseService)] = coldLicense
};
var responseA = new FrequencyResponseViewModel();
var responseB = new FrequencyResponseViewModel();
AppSettings.SetCustomCorrectionDraft("cold-a", AppSettings.Dsp with { CurvePoints = "20,8;20000,8", ConvolutionSource = ConvolutionSource.Curve });
responseA.Load(); responseB.Load();
async Task WaitForSessionResponses()
{
    for (int i = 0; i < 200 && (responseA.Status == "ResponsePreparing" || responseB.Status == "ResponsePreparing"); i++)
        await Task.Delay(20);
    Check(responseA.Current != null && responseB.Current != null, "Session response calculation failed.");
}
await WaitForSessionResponses();
Check(responseA.Current!.Fir[0].SequenceEqual(responseB.Current!.Fir[0]) && responseA.Current.Fir[0].Any(v => Math.Abs(v) > 1),
    "All plots must show the audible custom curve, not a separate detached preview.");
coldLicense.SetRestricted(LicenseFeature.Convolution);
await WaitForSessionResponses();
Check(responseA.Current!.Fir.SelectMany(c => c).All(v => v == 0), "Session drafts must respect license restrictions.");
responseA.Unload(); responseB.Unload();
Console.WriteLine("PASS: first playback with closed dialog, endpoint-scoped drafts and reconnect, reapply/selection recovery, binding reset and shared response.");

coldLicense.SetRestricted(LicenseFeature.None);
AppSettings.DeviceCorrections = AppSettings.DeviceCorrections with { Enabled = false };
AppSettings.DeviceCorrections = AppSettings.DeviceCorrections with { Enabled = true };
coldIpc.ChangeOutput("");
var delayedUi = new ConvolutionCurveViewModel(coldIpc, coldStore, coldDatabase, coldLicense);
await delayedUi.OpenAsync();
Microsoft.UI.Dispatching.DispatcherQueue.DeferCallbacks = true;
coldIpc.ChangeOutput("cold-a");
delayedUi.MovePoint(0, 20, -4);
await delayedUi.FlushAsync();
Check(coldIpc.LastPreview?.CurvePoints == delayedUi.Draft.CurvePoints,
    "A stale no-output UI flag must not suppress audition after the actual output has appeared.");
Microsoft.UI.Dispatching.DispatcherQueue.Drain();
Microsoft.UI.Dispatching.DispatcherQueue.DeferCallbacks = false;
int previewsBeforeFeedback = coldIpc.PreviewCount;
coldIpc.ChangeOutput("cold-a", coldIpc.CurrentDspState!.State.OutputGeneration);
Check(coldIpc.PreviewCount == previewsBeforeFeedback, "Ordinary DSP feedback must not create a preview notification loop.");
await delayedUi.CloseAsync();
Console.WriteLine("PASS: first-output/UI interleaving and no repeated preview on ordinary DSP notifications.");

// Closing an editor is a real barrier, including a commit that started before shutdown.
var shutdownDatabase = new MusicDatabaseService();
var shutdownEditor = new ConvolutionCurveViewModel(ipc, store, shutdownDatabase, new LicenseService());
await shutdownEditor.OpenAsync();
shutdownEditor.MovePoint(0, 20, 3);
shutdownDatabase.SaveGate = new();
var shutdownWrite = shutdownEditor.FlushAsync();
var shutdownBarrier = shutdownEditor.StopAsync();
Check(!shutdownBarrier.IsCompleted, "Editor stop must wait for the actual settings write.");
shutdownDatabase.SaveGate.SetResult();
await shutdownWrite;
await shutdownBarrier;
Check(!shutdownEditor.CanEdit, "Stopped editor must reject new edits.");
var stoppingResponse = new FrequencyResponseViewModel();
stoppingResponse.Load();
await stoppingResponse.StopAsync();
Check(stoppingResponse.Current is null, "Frequency response stop must drain work and release its preview.");
Console.WriteLine("PASS: real curve shutdown waits for slow save; stopped editing rejected; frequency task and cache drained.");

await CheckPresetFilesAsync();

static async Task CheckPresetFilesAsync()
{
    var directory = Directory.CreateTempSubdirectory("CurvePreset-");
    var path = Path.Combine(directory.FullName, "curve.json");
    try
    {
        AppSettings.DeviceCorrections = AppSettings.DeviceCorrections with { Enabled = false };
        var store = new CurvePresetService();
        var original = new CurvePreset("参考 🎧", "20,-1.25;1000,0;12500.5,3;20000,-2", false, 7);
        await store.SaveAsync([original]);
        var editor = new ConvolutionCurveViewModel(new(), store, new(), new());
        store.FailLoad = true;
        await editor.OpenAsync();
        Check(editor.HasError && !editor.ImportPresetCommand.CanExecute(null) && !editor.CanSavePreset,
            "Import must not replace an unreadable collection.");
        await editor.CloseAsync();
        store.FailLoad = false;
        await editor.OpenAsync();
        editor.SelectedPreset = null;
        Check(!editor.ExportPresetCommand.CanExecute(null) && editor.ImportPresetCommand.CanExecute(null),
            "Only export requires a selected preset.");
        editor.SelectedPreset = original;
        editor.MovePoint(0, 20, 6);
        editor.AutoPreamp = false;
        editor.PreampDb = -5;
        var draft = editor.Draft;
        await editor.ImportPresetCommand.ExecuteAsync(null);
        Check(!editor.HasError && store.Saved.Count == 1 && draft == editor.Draft, "Cancel changed editor state.");

        store.FilePath = Path.Combine(directory.FullName, "missing", "curve.json");
        await editor.ExportPresetCommand.ExecuteAsync(null);
        Check(editor.ErrorMessage == "EqExportFailed" && editor.Draft == draft && editor.CanExportPreset,
            "Failed export changed the draft or blocked retry.");
        store.FilePath = path;
        await editor.ExportPresetCommand.ExecuteAsync(null);
        var json = await File.ReadAllTextAsync(path);
        Check(json.Contains("GainDb") && !json.Contains("TrimDb") && !json.Contains("AutoHeadroom"),
            "File must only contain the named response.");
        var imported = await CurvePresetFile.ReadAsync(path);
        Check(imported == new CurvePreset(original.Name, original.Points), "Exported unsaved edits or lost precision.");

        store.FailSave = true;
        await editor.ImportPresetCommand.ExecuteAsync(null);
        Check(editor.HasError && editor.Presets.Count == 1 && draft == editor.Draft, "Failed import changed the draft.");
        store.FailSave = false;
        await editor.ImportPresetCommand.ExecuteAsync(null);
        Check(!editor.HasError && store.Saved.SequenceEqual([original, imported with { Name = "参考 🎧 (2)" }])
            && editor.SelectedPreset == store.Saved[1] && editor.Draft.CurvePoints == original.Points
            && !editor.AutoPreamp && editor.PreampDb == -5, "Import replaced an existing preset or preamp.");
        await editor.FlushAsync();
        var applied = editor.Draft;
        foreach (var bad in new[] { "{", "{}", """{"Name":"EQ","Bands":[]}""", new string(' ', 17000) + json,
            """{"Name":"test","Points":[{"Frequency":20},{"Frequency":1000,"GainDb":1}]}""",
            json.Replace("12500.5", "25"), json.Replace("-1.25", "-13"), json.Replace("20000", "20001") })
        {
            await File.WriteAllTextAsync(path, bad);
            await editor.ImportPresetCommand.ExecuteAsync(null);
            Check(editor.ErrorMessage == "CurveImportFailed" && store.Saved.Count == 2 && editor.Draft == applied,
                "Malformed, oversized or invalid curve accepted.");
        }
        await File.WriteAllTextAsync(path, json);
        store.PickerGate = new();
        var pending = editor.ImportPresetCommand.ExecuteAsync(null);
        Check(!editor.ExportPresetCommand.CanExecute(null) && !editor.CanSavePreset, "Concurrent preset change allowed.");
        editor.MovePoint(0, 20, 4);
        store.PickerGate.SetResult(path);
        await pending;
        Check(editor.Draft.CurvePoints != original.Points && editor.Gain == 4 && store.Saved.Count == 3,
            "Import replaced a newer draft.");
        store.PickerGate = new();
        var picking = editor.ImportPresetCommand.ExecuteAsync(null);
        await editor.StopAsync();
        Check(picking.IsCompleted && !editor.IsPresetBusy && !editor.CanExportPreset && store.Saved.Count == 3,
            "Shutdown left a picker pending.");
        var ipc = new IpcService();
        AppSettings.DeviceCorrections = new DeviceCorrections { Enabled = true };
        ipc.ChangeOutput("a");
        var switching = new ConvolutionCurveViewModel(ipc, store, new(), new());
        await switching.OpenAsync();
        store.PickerGate = null;
        store.SaveGate = new();
        store.SaveStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var saving = switching.ImportPresetCommand.ExecuteAsync(null);
        await store.SaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ipc.ChangeOutput("b");
        var newOutputDraft = switching.Draft;
        var newOutputSelection = switching.SelectedPreset;
        store.SaveGate.SetResult();
        await saving;
        Check(store.Saved.Count == 4 && switching.Draft == newOutputDraft && switching.SelectedPreset == newOutputSelection,
            "A pending import on A applied to B.");
        await switching.CloseAsync();

        string longName = new string('A', 75) + "🎧123";
        var longPreset = original with { Name = longName };
        await CurvePresetFile.WriteAsync(path, longPreset);
        var full = new CurvePresetService { FilePath = path };
        await full.SaveAsync([longPreset, .. Enumerable.Range(1, 98).Select(i => original with { Name = $"Preset {i}" })]);
        var lastSlot = new ConvolutionCurveViewModel(ipc, full, new(), new());
        await lastSlot.OpenAsync();
        await lastSlot.ImportPresetCommand.ExecuteAsync(null);
        Check(full.Saved.Count == 100 && full.Saved[^1].Name == new string('A', 75) + " (2)",
            "Renaming a duplicate split a surrogate pair or exceeded the name limit.");
        await lastSlot.ImportPresetCommand.ExecuteAsync(null);
        Check(lastSlot.ErrorMessage == "CurvePresetNameError" && full.Saved.Count == 100,
            "Import exceeded preset capacity.");
        await lastSlot.CloseAsync();
        Console.WriteLine("PASS: curve JSON round trip, duplicate names, validation, edits, device switch, failure and cancellation.");
    }
    finally
    {
        directory.Delete(recursive: true);
    }
}
