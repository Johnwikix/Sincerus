using BassPlayerIpc.Shared;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using System;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public sealed class FrequencyResponseViewModel : ObservableObject
{
    public static string FormatPoint(double frequency, double gain) => $"{frequency:0.##} Hz   {FormatLevel(gain)}";
    public static string FormatLevel(double value) => $"{value:+0.0;-0.0;0.0} dB";

    public sealed record Preview(double[] Frequencies, double[] Eq, double[][] Fir, double[][] Combined,
        int Rate, double AutoGain, double Preamp, bool IsWave)
    {
        internal bool EqEnabled { get; init; }
        internal CurvePoint[] ActiveCurve { get; init; } = [];
        internal double WaveTrim { get; init; }

        // Use the same design curve as the correction editor. The rendered FIR may
        // already contain both EQ and legacy attenuation, which belong to output preview.
        internal double BeforePreamp(int channel, int bin, double editedEq)
        {
            double correction = ActiveCurve.Length > 0 ? CorrectionCurve.Evaluate(ActiveCurve, Frequencies[bin])
                : IsWave ? Fir[channel][bin] - WaveTrim : 0;
            return correction + (EqEnabled ? editedEq : 0);
        }
    }

    public bool ShowCombined
    {
        get => field;
        set { if (SetProperty(ref field, value)) Updated?.Invoke(); }
    } = true;

    public bool ShowOutput
    {
        get => field;
        set { if (SetProperty(ref field, value)) Updated?.Invoke(); }
    } = true;

    private Preview? _preview;
    public Preview? Current => _preview;
    private CancellationTokenSource? _cancellation;
    private bool _loaded;
    private Task _refreshTask = Task.CompletedTask;
    private PeakCoefficients[] _cachedBands = [];
    private string? _cacheKey;
    private ImpulseResponse? _cacheImpulse;
    private Complex[][]? _cacheSpectra;
    private readonly DispatcherQueue _queue = DispatcherQueue.GetForCurrentThread();
    public string Status { get => field; private set => SetProperty(ref field, value); } = "";
    public event Action? Updated;
    public void Load()
    {
        if (_loaded) return;
        _loaded = true;
        App.Services.GetRequiredService<IpcService>().DspStateChanged += StateChanged;
        App.Services.GetRequiredService<LicenseService>().StateChanged += StateChanged;
        AppSettings.EqUpdated += EqChanged;
        AppSettings.SceneEqualizerChanged += EqChanged;
        AppSettings.AudioResponseChanged += EqChanged;
        Refresh();
    }
    public void Unload()
    {
        _loaded = false;
        App.Services.GetRequiredService<IpcService>().DspStateChanged -= StateChanged;
        App.Services.GetRequiredService<LicenseService>().StateChanged -= StateChanged;
        AppSettings.EqUpdated -= EqChanged;
        AppSettings.SceneEqualizerChanged -= EqChanged;
        AppSettings.AudioResponseChanged -= EqChanged;
        _cancellation?.Cancel();
    }
    private void EqChanged(object? sender, EventArgs e) => StateChanged();
    private void StateChanged() => _queue.TryEnqueue(() => { if (_loaded) Refresh(); });
    public async Task StopAsync()
    {
        Unload();
        await _refreshTask;
        if (_loaded) return;
        _preview = null;
        _cacheKey = null;
        _cachedBands = [];
        _cacheImpulse = null;
        _cacheSpectra = null;
    }
    public void Refresh()
    {
        if (!_loaded) return;
        _cancellation?.Cancel();
        _refreshTask = RefreshCoreAsync(_refreshTask);
    }
    private async Task RefreshCoreAsync(Task previous)
    {
        var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        var token = cancellation.Token;
        var state = App.Services.GetRequiredService<IpcService>().CurrentDspState?.State;
        int rate = state is { SampleRate: >= 8000 } value ? value.SampleRate : 48000;
        // Apply the playback policy after resolving saved/device/live corrections.
        var dsp = LicensePolicy.ApplyDspRestrictions(
            AppSettings.ResolveResponseSettings(state?.OutputDeviceId, state?.OutputGeneration ?? 0),
            App.Services.GetRequiredService<LicenseService>().RestrictedFeatures);
        bool eqEnabled = AppSettings.IsEffectiveEqualizerEnabled && state is not { Channels: > 2 };
        PeakCoefficients[] eq = eqEnabled ? AppSettings.EffectiveEqualizerBands
            .Where(b => Math.Abs((float)b.GainDb) >= 0.01 && b.FrequencyHz < rate * 0.5)
            .Select(b => b.ToPoint().Coefficients(rate)).ToArray() : [];
        bool curve = CorrectionCurve.UsesCurve(dsp);
        bool merge = curve && CorrectionCurve.CanCompose(rate, eq);
        PeakCoefficients[] bands = merge ? eq : [];
        string key = rate + ":" + (CorrectionCurve.UsesCurve(dsp) ? "curve:" + dsp.CurvePoints : "wave:" + dsp.ImpulsePath);
        var cachedImpulse = key == _cacheKey ? _cacheImpulse : null;
        var cachedSpectra = key == _cacheKey && bands.AsSpan().SequenceEqual(_cachedBands) ? _cacheSpectra : null;
        Status = ToolUtils.GetString("ResponsePreparing");
        try
        {
            await previous;
            await Task.Delay(150, token);
            var result = await Task.Run(() =>
            {
                ImpulseResponse? impulse = cachedImpulse;
                Complex[][]? spectra = cachedSpectra;
                bool hasIr = CorrectionCurve.UsesCurve(dsp) || !string.IsNullOrEmpty(dsp.ImpulsePath);
                if (dsp.ConvolutionEnabled && hasIr && spectra == null)
                {
                    impulse ??= CorrectionCurve.Prepare(dsp, rate, token);
                    var compiled = curve ? CorrectionCurve.Compose(impulse, bands, token) : impulse;
                    spectra = compiled.Channels.Select(ResponseMath.Spectrum).ToArray();
                }
                token.ThrowIfCancellationRequested();
                bool merged = dsp.ConvolutionEnabled && merge && spectra != null;
                double automatic = dsp.ConvolutionEnabled && curve && !dsp.AutoPreamp.HasValue && dsp.AutoConvolutionHeadroom
                    ? ResponseMath.AutoAttenuationDb(impulse!) : 0;
                double preamp = dsp.AutoPreamp == true
                    ? ResponseMath.AutoPreampDb(merged ? [] : eq, dsp.ConvolutionEnabled ? spectra : null, rate, token)
                    : dsp.HeadroomDb;
                double trim = dsp.AutoPreamp.HasValue ? 0 : dsp.ConvolutionTrimDb + automatic;
                double[] frequencies = new double[384], equalizer = new double[384];
                double[][] fir = [new double[384], new double[384]], combined = [new double[384], new double[384]];
                double maximum = Math.Min(20000, rate * 0.499);
                for (int i = 0; i < frequencies.Length; i++)
                {
                    double hz = 20 * Math.Pow(maximum / 20, i / (double)(frequencies.Length - 1));
                    frequencies[i] = hz;
                    foreach (var band in eq) equalizer[i] += band.ResponseDb(hz, rate);
                    for (int ch = 0; ch < 2; ch++)
                    {
                        fir[ch][i] = dsp.ConvolutionEnabled && spectra != null
                            ? ResponseMath.MagnitudeDb(spectra[Math.Min(ch, spectra.Length - 1)], rate, hz) + trim : 0;
                        combined[ch][i] = (merged ? 0 : equalizer[i]) + fir[ch][i] + preamp;
                    }
                }
                var preview = new Preview(frequencies, equalizer, fir, combined, rate,
                    dsp.AutoPreamp.HasValue ? preamp : automatic, preamp, !curve && dsp.ConvolutionEnabled)
                {
                    EqEnabled = eqEnabled,
                    ActiveCurve = curve && dsp.ConvolutionEnabled ? CorrectionCurve.Parse(dsp.CurvePoints) : [],
                    WaveTrim = !curve && dsp.ConvolutionEnabled && spectra != null ? trim : 0
                };
                return (Preview: preview, Impulse: impulse, Spectra: spectra);
            }, token);
            if (token.IsCancellationRequested || !_loaded) return;
            _preview = result.Preview;

            _cachedBands = bands;
            _cacheKey = key; _cacheImpulse = result.Impulse; _cacheSpectra = result.Spectra;
            bool bypass = state == null || state.Value.SampleRate <= 0 || state.Value.RenderKind != 0 || !state.Value.IsEnabled || state.Value.Channels > 2;
            Status = string.Format(ToolUtils.GetString(bypass ? "ResponseBypass" : "ResponseReady"), rate / 1000.0, result.Preview.AutoGain);
            Updated?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (token.IsCancellationRequested || !_loaded) return;
            _preview = null; Updated?.Invoke(); Status = ToolUtils.GetString("ResponseFailed");
        }
        finally
        {
            if (ReferenceEquals(_cancellation, cancellation)) _cancellation = null;
            cancellation.Dispose();
        }
    }

}
