using BassPlayerIpc.Shared;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Model;

internal sealed record QuickPresetDefinition(string Id, string Name, DspQuickPreset Settings, string? ResourceKey = null);

/// <summary>Defines the PCM controls and optional equalizer curve applied together by a quick preset.</summary>
internal readonly record struct DspQuickPreset(
    double StereoWidth = 1,
    bool CompressorEnabled = false,
    double CompressorThresholdDb = -18,
    double CompressorRatio = 4,
    double CompressorMakeupDb = 0,
    bool ConcertHallEnabled = false,
    SceneEqualizer Equalizer = SceneEqualizer.Personal,
    bool RequiresStereoImage = false)
{
    private static readonly DspQuickPreset Radio = new(CompressorEnabled: true, CompressorThresholdDb: -24,
        CompressorRatio: 5, CompressorMakeupDb: 12, Equalizer: SceneEqualizer.Radio);

    // IDs are also part of the CLI contract. The built-in order remains stable.
    internal static readonly QuickPresetDefinition[] BuiltIns =
    [
        new("original", "Original", new(StereoWidth: 1), "DspQuickPresetOriginal"),
        new("wide", "Wide", new(StereoWidth: 1.2, RequiresStereoImage: true), "DspQuickPresetWide"),
        new("concert-hall", "Concert Hall", new(StereoWidth: 1.3, ConcertHallEnabled: true,
            Equalizer: SceneEqualizer.ConcertHall), "DspQuickPresetConcertHall"),
        new("clear-vocals", "Clear Vocals", new(Equalizer: SceneEqualizer.ClearVocals), "DspQuickPresetClearVocals"),
        new("warm-bass", "Warm Bass", new(Equalizer: SceneEqualizer.WarmBass), "DspQuickPresetWarmBass"),
        new("radio", "Radio", Radio, "DspQuickPresetRadio"),
        new("club", "Club", new(StereoWidth: 1.35, CompressorEnabled: true, CompressorThresholdDb: -14,
            CompressorRatio: 2.5, Equalizer: SceneEqualizer.Club, RequiresStereoImage: true), "DspQuickPresetClub"),
        new("bright", "Bright", new(Equalizer: SceneEqualizer.Bright), "DspQuickPresetBright")
    ];

    // The reverb, like the scene EQ, is only instantiated for one or two channels.
    internal bool RequiresMonoOrStereo => ConcertHallEnabled || Equalizer != SceneEqualizer.Personal;

    internal static int CustomIndex => BuiltIns.Length;
    internal static bool RequiresStereo(int index) => BuiltIns[index].Settings.RequiresStereoImage;
    internal static bool RequiresGraphicEq(int index) => GetEqualizer(index) != SceneEqualizer.Personal;
    internal static SceneEqualizer GetEqualizer(int index) => BuiltIns[index].Settings.Equalizer;

    internal static int GetIndex(DspSettings settings, SceneEqualizer equalizer)
    {
        for (int i = 0; i < BuiltIns.Length; i++)
        {
            if (BuiltIns[i].Settings.Matches(settings, equalizer))
                return i;
        }
        return CustomIndex;
    }

    internal static DspSettings Apply(DspSettings settings, int index) => BuiltIns[index].Settings.Apply(settings);

    internal DspSettings Apply(DspSettings settings)
    {
        // Keep the detailed parameters of effects the scene turns off.
        return settings with
        {
            StereoWidth = this.StereoWidth,
            Crossfeed = 0,
            CompressorEnabled = this.CompressorEnabled,
            CompressorThresholdDb = this.CompressorEnabled ? this.CompressorThresholdDb : settings.CompressorThresholdDb,
            CompressorRatio = this.CompressorEnabled ? this.CompressorRatio : settings.CompressorRatio,
            CompressorMakeupDb = this.CompressorEnabled ? this.CompressorMakeupDb : settings.CompressorMakeupDb,
            ConcertHallEnabled = this.ConcertHallEnabled
        };
    }

    internal static DspSettings UpgradeRadioPreset(DspSettings settings, SceneEqualizer equalizer)
    {
        // An earlier stock preset wrote a lower threshold and no makeup gain.
        var legacy = new DspQuickPreset(CompressorEnabled: true, CompressorThresholdDb: -30,
            CompressorRatio: 5, Equalizer: SceneEqualizer.Radio);
        return legacy.Matches(settings, equalizer)
            ? settings with { CompressorThresholdDb = Radio.CompressorThresholdDb, CompressorMakeupDb = Radio.CompressorMakeupDb }
            : settings;
    }

    internal bool Matches(DspSettings settings, SceneEqualizer equalizer) =>
        Equalizer == equalizer
        && settings.ConcertHallEnabled == ConcertHallEnabled
        && settings.StereoWidth == StereoWidth
        && settings.Crossfeed == 0
        && settings.CompressorEnabled == CompressorEnabled
        && (!CompressorEnabled || (settings.CompressorThresholdDb == CompressorThresholdDb
            && settings.CompressorRatio == CompressorRatio && settings.CompressorMakeupDb == CompressorMakeupDb));
}

#if !SINCERUS_CLI
internal static class SceneEqualizerCurves
{
    // Cut competing frequencies to shape the sound without boosting peaks before other DSP.
    private static readonly EqBand[] ConcertHall = Build([-2, -1, 0, 0, -0.5, 0, 0, -0.5, -1.5, -2.5]);
    private static readonly EqBand[] ClearVocals = Build([-4, -3.5, -2.5, -1.5, -0.5, 0, 0, 0, -0.5, -1.5]);
    private static readonly EqBand[] WarmBass = Build([-0.5, 0, 0, -0.5, -1, -1.5, -2, -2.5, -3, -3.5]);

    private static readonly EqBand[] Radio = Build([-12, -12, -12, -10, -3, 0, -1, -10, -12, -12], q: 0.7);
    private static readonly EqBand[] Club = Build([0, 0, -1, -5, -7, -6, -4, -2, -1, -1], q: 0.85);
    private static readonly EqBand[] Bright = Build([-6, -5, -4, -3, -2, -2, -1, 0, 0, 0], q: 0.75);

    private static EqBand[] Build(double[] gains, double q = EqPreset.DefaultQ) =>
        EqualizerHelper.CreatePreset(string.Empty, gains, q).Bands.ToArray();

    internal static EqBand[]? GetBands(SceneEqualizer equalizer) => equalizer switch
    {
        SceneEqualizer.ConcertHall => ConcertHall,
        SceneEqualizer.ClearVocals => ClearVocals,
        SceneEqualizer.WarmBass => WarmBass,
        SceneEqualizer.Radio => Radio,
        SceneEqualizer.Club => Club,
        SceneEqualizer.Bright => Bright,
        _ => null
    };
}
#endif
