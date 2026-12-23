using Microsoft.Graphics.Canvas;
using System.Numerics;
#nullable enable
using System;
using AnimatedWin2dControls.Background;
using AnimatedWin2dControls.Interop;
using AnimatedWin2dControls.Renderer;
using Windows.Foundation;

namespace AnimatedWin2dControls.Controls;

public sealed partial class NowPlayingCanvas
{
    private PlaybackSpectrumOptions _spectrumOptions = new();
    private IPlaybackSpectrumSource? _spectrumSource;
    private IPlaybackSpectrumSource? _activeSpectrumSource;
    private PlaybackSpectrumRenderer? _spectrum;
    private float[] _spectrumLeft = [];
    private float[] _spectrumRight = [];
    private Vector4 _audioBands;

    public PlaybackSpectrumOptions SpectrumOptions
    {
        get => _spectrumOptions;
        set
        {
            lock (_cacheGate)
            {
                _spectrumOptions = value.Normalize();
                SyncSpectrumSource();
            }
        }
    }

    public IPlaybackSpectrumSource? SpectrumSource
    {
        get => _spectrumSource;
        set
        {
            if (ReferenceEquals(_spectrumSource, value)) return;
            _spectrumSource = value;
            SyncSpectrumSource();
        }
    }

    private void SyncSpectrumSource()
    {
        if (_spectrumSource is null && _activeSpectrumSource is null) return;
        bool visualEnabled = _spectrumOptions.Enabled && _spectrumOptions.Opacity > 0;
        bool backgroundNeedsAudio = BackgroundShaderRegistry.Default.NeedsAudio(_backgroundShaderId);
        bool enabled = (visualEnabled || backgroundNeedsAudio) && CanRenderScene && !_useImageBackground;
        SetActiveSpectrumSource(enabled ? _spectrumSource : null);
    }

    private void SetActiveSpectrumSource(IPlaybackSpectrumSource? source)
    {
        if (ReferenceEquals(_activeSpectrumSource, source)) return;
        lock (_cacheGate)
        {
            _activeSpectrumSource?.SetActive(false);
            _activeSpectrumSource = source;
            _spectrum?.Dispose();
            _spectrum = null;
            _spectrumLeft = [];
            _spectrumRight = [];
            _audioBands = Vector4.Zero;
            _background?.SetAudioBands(Vector4.Zero);
            source?.SetActive(true);
        }
    }

    private void UpdateSpectrum(TimeSpan elapsed)
    {
        if (_activeSpectrumSource is not { } source) return;
        PlaybackSpectrumFrame latest;
        bool success = source is IBufferedPlaybackSpectrumSource buffered
            ? buffered.TryCopy(ref _spectrumLeft, ref _spectrumRight, out latest)
            : source.TryRead(out latest);
        if (!success) latest = default;

        if (_spectrumOptions.Enabled && _spectrumOptions.Opacity > 0)
            (_spectrum ??= new()).Update(latest, Environment.TickCount64, elapsed, _spectrumOptions, _lastPalette, _isDark);

        UpdateAudioBands(latest, elapsed);
        _background?.SetAudioBands(_audioBands);
    }

    private void UpdateAudioBands(PlaybackSpectrumFrame frame, TimeSpan elapsed)
    {
        float dt = Math.Clamp((float)elapsed.TotalSeconds, 0f, 0.1f);
        float frames = dt * 60f;
        float attack = 1f - MathF.Pow(0.60f, frames);
        float release = 1f - MathF.Pow(0.88f, frames);

        float tBass = 0f, tMid = 0f, tHigh = 0f, tAll = 0f;
        if (frame.IsAvailable && frame.SampleRate > 0 && frame.FftSize > 0)
        {
            var left = frame.Left.Span;
            var right = frame.Right.Span;
            int lastBin = Math.Min(left.Length, right.Length) - 1;
            if (lastBin >= 1)
            {
                int b1 = Math.Clamp(250 * frame.FftSize / frame.SampleRate, 1, lastBin);
                int b2 = Math.Clamp(2000 * frame.FftSize / frame.SampleRate, b1, lastBin);
                int b3 = Math.Clamp(12000 * frame.FftSize / frame.SampleRate, b2, lastBin);

                tBass = MeasureAverageEnergy(left, right, 1, b1);
                tMid = MeasureAverageEnergy(left, right, b1, b2);
                tHigh = MeasureAverageEnergy(left, right, b2, b3);
                tAll = tBass * 0.5f + tMid * 0.35f + tHigh * 0.15f;
            }
        }

        _audioBands = new Vector4(
            SmoothBand(_audioBands.X, tBass, attack, release),
            SmoothBand(_audioBands.Y, tMid, attack, release),
            SmoothBand(_audioBands.Z, tHigh, attack, release),
            SmoothBand(_audioBands.W, tAll, attack, release));
    }

    private static float MeasureAverageEnergy(ReadOnlySpan<float> left, ReadOnlySpan<float> right, int startBin, int endBin)
    {
        if (endBin < startBin)
            return 0f;
        float sum = 0f;
        int count = 0;
        for (int i = startBin; i <= endBin; i++)
        {
            sum += MathF.Min(1f, (left[i] + right[i]) * 8f);
            count++;
        }
        return count == 0 ? 0f : Math.Clamp(sum / count, 0f, 1f);
    }

    private static float SmoothBand(float current, float target, float attack, float release)
    {
        float next = float.Lerp(current, target, target > current ? attack : release);
        return target == 0f && next < 0.001f ? 0f : next;
    }

    private void DrawProjectedSpectrum(PlaybackCanvasFrame frame, CanvasDrawContext destination, Matrix4x4 projection)
    {
        if (_spectrum is not { HasEnergy: true } spectrum) return;
        Rect artwork = default;
        float radius = 0f;
        bool aroundArtwork = _spectrumOptions.Placement == SpectrumPlacement.AroundArtwork;
        if (aroundArtwork)
        {
            if (_sceneCover?.TryGetArtworkBounds(out artwork, out radius) != true) return;
        }

        // 顶部与底部频谱以窗口边缘为基线，不随前景 3D 视差倾斜，避免底边脱离屏幕边界悬浮。
        if (!aroundArtwork || projection.IsIdentity)
        {
            spectrum.Draw(frame, destination, _spectrumOptions, artwork, radius);
            return;
        }

        using var commands = new CanvasCommandList(frame.Device);
        using (var drawing = commands.CreateDrawingSession())
        {
            if (frame.Hdr.IsEnabled)
                drawing.EffectBufferPrecision = CanvasBufferPrecision.Precision16Float;
            using var source = CanvasDrawingSessionScope.Borrow(drawing);
            spectrum.Draw(frame, source.Context, _spectrumOptions, artwork, radius);
        }

        DrawProjectedImage(destination, commands, projection, frame.Hdr.IsEnabled, ref _foregroundProjectionEffect);
    }
}
