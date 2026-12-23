#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using AnimatedWin2dControls.Impressionist;
using AnimatedWin2dControls.Interop;
using AnimatedWin2dControls.Renderer.Background;
using AnimatedWin2dControls.Shaders;
using ComputeSharp.D2D1.WinUI;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Windows.Graphics.DirectX;
using Windows.Storage.Streams;

namespace AnimatedWin2dControls.Background.Hlsl;

/// <summary>
/// 社区 HLSL 插件背景渲染器。封装 Win2D PixelShaderEffect（单 CLSID 复用），
/// 统一托管双槽封面交叉淡化、内存解码静态纹理、FP16 缩放/模糊中间目标、HDR scRGB 包装及失败熔断回调。
/// </summary>
public sealed class HlslPluginBackgroundRenderer : BaseBackgroundRenderer
{
    private const float ArtworkTransitionDuration = 0.8f;
    private const int MaxConsecutiveFailures = 3;

    private readonly object _gate = new();
    private readonly object _paramGate = new();
    private readonly CompiledShaderPluginPayload _payload;
    private readonly Action<string, string, Exception>? _onRenderFailure;
    private readonly Vector4 _seed;

    private PixelShaderEffect? _effect;
    private PixelShaderEffect<ScRgbPlaybackEffect>? _hdrWrapper;
    private GaussianBlurEffect? _blurEffect;
    private ScaleEffect? _scaleEffect;
    private CanvasRenderTarget? _scaledTarget;
    private CanvasRenderTarget? _blurTarget;

    private CanvasBitmap?[] _coverBitmaps = new CanvasBitmap?[2];
    private CanvasBitmap?[] _staticTextures = [];
    private CanvasDevice? _resourceDevice;

    private int _scaledWidth;
    private int _scaledHeight;
    private float _targetWidthDip;
    private float _targetHeightDip;
    private float _targetDpi;

    private int _activeArtworkSlot;
    private float _artworkTransitionStart;
    private bool _artworkTransitioning;
    private volatile ArtworkPixelData? _pendingArtwork;
    private volatile ArtworkPixelData? _realArtwork;

    private readonly Vector4[] _paramVectors = new Vector4[4];
    private bool _paramsDirty = true;
    private bool _seedUploaded;
    private bool _uniformsInitialized;
    private Vector3 _lastC1;
    private Vector3 _lastC2;
    private Vector3 _lastC3;
    private Vector3 _lastC4;
    private Vector4 _lastHdr;
    private Vector4 _lastAudio;
    private int _consecutiveFailures;
    private bool _failureReported;
    private volatile bool _lastDrawSucceeded;

    public string ShaderId => _payload.Descriptor.Id;
    public string ContentHash => _payload.Descriptor.ContentHash ?? string.Empty;
    public bool LastDrawSucceeded => _lastDrawSucceeded;

    public HlslPluginBackgroundRenderer(
        CompiledShaderPluginPayload payload,
        Action<string, string, Exception>? onRenderFailure = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        _payload = payload;
        _onRenderFailure = onRenderFailure;
        _seed = new Vector4(
            (float)(Rng.NextDouble() * Math.PI * 2),
            (float)(Rng.NextDouble() * Math.PI * 2),
            (float)(Rng.NextDouble() * Math.PI * 2),
            (float)(Rng.NextDouble() * Math.PI * 2));
        ApplyParameters(null);
    }

    public override void ApplyParameters(IReadOnlyDictionary<string, double>? parameters)
    {
        lock (_paramGate)
        {
            Array.Clear(_paramVectors);
            var defs = _payload.Descriptor.Parameters;
            for (int i = 0; i < defs.Count && i < D2DShaderCompiler.MaxParameters; i++)
            {
                var def = defs[i];
                double val = def.DefaultValue;
                if (parameters is not null && parameters.TryGetValue(def.Key, out double overrideValue) && double.IsFinite(overrideValue))
                    val = overrideValue;

                val = def.Type switch
                {
                    ShaderParameterType.Toggle => val >= 0.5 ? 1.0 : 0.0,
                    ShaderParameterType.Choice => def.Choices is { Count: > 0 }
                        ? Math.Clamp(Math.Round(val), 0, def.Choices.Count - 1)
                        : 0.0,
                    _ => Math.Clamp(val, def.Min, def.Max)
                };

                int vec = i / 4;
                float f = (float)val;
                switch (i % 4)
                {
                    case 0: _paramVectors[vec].X = f; break;
                    case 1: _paramVectors[vec].Y = f; break;
                    case 2: _paramVectors[vec].Z = f; break;
                    default: _paramVectors[vec].W = f; break;
                }
            }
            _paramsDirty = true;
        }
    }

    public override void InheritStateFrom(BaseBackgroundRenderer previous)
    {
        base.InheritStateFrom(previous);
        if (previous is HlslPluginBackgroundRenderer prevPlugin)
        {
            if (_payload.Descriptor.Capabilities.NeedsArtwork && prevPlugin._realArtwork is not null)
            {
                _realArtwork = prevPlugin._realArtwork;
                _pendingArtwork = prevPlugin._realArtwork;
            }
        }
    }

    public override void LoadResources()
    {
        Exception? loadFailure = null;
        lock (_gate)
        {
            ReleaseGpuResources();
            _failureReported = false;
            _consecutiveFailures = 0;
            _lastDrawSucceeded = false;

            try
            {
                _effect = new PixelShaderEffect(_payload.Bytecode)
                {
                    BufferPrecision = CanvasBufferPrecision.Precision16Float
                };

                bool needsArtwork = _payload.Descriptor.Capabilities.NeedsArtwork;
                int baseStaticSlot = needsArtwork ? 2 : 0;

                if (needsArtwork)
                {
                    _effect.Source1Mapping = SamplerCoordinateMapping.Unknown;
                    _effect.Source2Mapping = SamplerCoordinateMapping.Unknown;
                    _effect.Source1Interpolation = CanvasImageInterpolation.Linear;
                    _effect.Source2Interpolation = CanvasImageInterpolation.Linear;
                    _effect.Source1BorderMode = EffectBorderMode.Hard;
                    _effect.Source2BorderMode = EffectBorderMode.Hard;
                }

                var textures = _payload.Textures;
                for (int i = 0; i < textures.Count && i < D2DShaderCompiler.MaxStaticTextures; i++)
                {
                    int effectSlot = baseStaticSlot + i;
                    var tex = textures[i];
                    SetSourceSampling(_effect, effectSlot, tex.LinearFilter, tex.WrapAddress);
                }

                _seedUploaded = false;
                _uniformsInitialized = false;
                lock (_paramGate)
                    _paramsDirty = true;
            }
            catch (Exception ex)
            {
                ReleaseGpuResources();
                _failureReported = true;
                loadFailure = ex;
            }
        }

        if (loadFailure is not null)
        {
            _onRenderFailure?.Invoke(ShaderId, ContentHash, loadFailure);
            return;
        }

        if (CurrentPalette is not null)
            SetPalette(CurrentPalette);
        else
            ApplyDefaultColors();
        SnapToTarget();
    }

    public override void SetArtwork(ArtworkPixelData? artwork)
    {
        if (!_payload.Descriptor.Capabilities.NeedsArtwork)
            return;

        if (artwork is not null)
        {
            _realArtwork = artwork;
            _pendingArtwork = artwork;
        }
        else
        {
            _realArtwork = null;
            _pendingArtwork = BuildPaletteArtwork(CurrentPalette) ?? CreateDefaultArtwork();
        }
    }

    public override void SetPalette(PaletteResult? palette)
    {
        base.SetPalette(palette);
        if (_payload.Descriptor.Capabilities.NeedsArtwork && _realArtwork is null)
            _pendingArtwork = BuildPaletteArtwork(palette) ?? CreateDefaultArtwork();
    }

    public override void Update(TimeSpan deltaTime)
    {
        UpdateBreathing(0f, 0);
        Advance(deltaTime);
    }

    public override void Draw(PlaybackCanvasFrame control, CanvasDrawContext ds)
    {
        if (!Monitor.TryEnter(_gate, 0))
        {
            _lastDrawSucceeded = false;
            return;
        }

        bool drawSucceeded = false;
        Exception? failureToReport = null;
        try
        {
            var effect = _effect;
            if (effect is null || Opacity <= 0 || _failureReported)
                return;

            float widthDip = (float)control.Size.Width;
            float heightDip = (float)control.Size.Height;
            if (widthDip <= 0f || heightDip <= 0f)
                return;

            if (!ReferenceEquals(_resourceDevice, control.Device))
            {
                ReleaseDeviceBoundBitmapsAndTargets();
                _resourceDevice = control.Device;
            }

            float pixelWidth = control.ConvertDipsToPixels(widthDip, CanvasDpiRounding.Round);
            float pixelHeight = control.ConvertDipsToPixels(heightDip, CanvasDpiRounding.Round);

            float renderScale = Math.Clamp(_payload.Descriptor.Render.RenderScale, 0.25f, 1f);
            float postBlurRatio = Math.Clamp(_payload.Descriptor.Render.PostBlurRatio, 0f, 0.15f);
            bool useIntermediate = renderScale < 0.999f || postBlurRatio > 0f;

            float artworkMix = 0f;
            if (_payload.Descriptor.Capabilities.NeedsArtwork)
            {
                EnsureCoverBitmaps(control, effect);
                PushPendingArtwork(control, effect);
                artworkMix = ComputeArtworkMix(control, effect);
            }

            EnsureStaticTextures(control, effect);

            float targetW = useIntermediate ? MathF.Max(1f, MathF.Round(pixelWidth * renderScale)) : pixelWidth;
            float targetH = useIntermediate ? MathF.Max(1f, MathF.Round(pixelHeight * renderScale)) : pixelHeight;

            var props = effect.Properties;
            props["_uFrame"] = new Vector4(Time, targetW, targetH, IsDark ? 1f : 0f);

            Vector3 c1 = C1, c2 = C2, c3 = C3, c4 = C4;
            if (!_uniformsInitialized || c1 != _lastC1)
            {
                props["_uColor1"] = new Vector4(c1.X, c1.Y, c1.Z, 1f);
                _lastC1 = c1;
            }
            if (!_uniformsInitialized || c2 != _lastC2)
            {
                props["_uColor2"] = new Vector4(c2.X, c2.Y, c2.Z, 1f);
                _lastC2 = c2;
            }
            if (!_uniformsInitialized || c3 != _lastC3)
            {
                props["_uColor3"] = new Vector4(c3.X, c3.Y, c3.Z, 1f);
                _lastC3 = c3;
            }
            if (!_uniformsInitialized || c4 != _lastC4)
            {
                props["_uColor4"] = new Vector4(c4.X, c4.Y, c4.Z, 1f);
                _lastC4 = c4;
            }

            bool isNativeHdr = control.Hdr.IsEnabled && _payload.Descriptor.Render.HdrMode == BackgroundShaderHdrMode.Native;
            Vector4 hdrVec = isNativeHdr
                ? new Vector4(control.Hdr.White, control.Hdr.Peak, 1f, artworkMix)
                : new Vector4(0f, 0f, 0f, artworkMix);
            if (!_uniformsInitialized || hdrVec != _lastHdr)
            {
                props["_uHdr"] = hdrVec;
                _lastHdr = hdrVec;
            }

            Vector4 audio = AudioBands;
            if (!_uniformsInitialized || audio != _lastAudio)
            {
                props["_uAudio"] = audio;
                _lastAudio = audio;
            }
            _uniformsInitialized = true;

            if (!_seedUploaded)
            {
                props["_uSeed"] = _seed;
                _seedUploaded = true;
            }

            bool uploadParams = false;
            Vector4 p0 = default, p1 = default, p2 = default, p3 = default;
            lock (_paramGate)
            {
                if (_paramsDirty)
                {
                    p0 = _paramVectors[0];
                    p1 = _paramVectors[1];
                    p2 = _paramVectors[2];
                    p3 = _paramVectors[3];
                    _paramsDirty = false;
                    uploadParams = true;
                }
            }
            if (uploadParams)
            {
                props["_uParams0"] = p0;
                props["_uParams1"] = p1;
                props["_uParams2"] = p2;
                props["_uParams3"] = p3;
            }

            ICanvasImage output = effect;
            if (useIntermediate)
            {
                int scaledW = Math.Max(1, (int)targetW);
                int scaledH = Math.Max(1, (int)targetH);
                EnsureIntermediateTargets(control, widthDip, heightDip, scaledW, scaledH, postBlurRatio);

                using (var pass = CanvasDrawingSessionScope.Create(_scaledTarget!))
                {
                    pass.Context.Clear(Colors.Transparent);
                    pass.Context.DrawImage(effect);
                }

                if (_blurEffect is not null && _blurTarget is not null)
                {
                    using (var blurPass = CanvasDrawingSessionScope.Create(_blurTarget))
                    {
                        blurPass.Context.Clear(Colors.Transparent);
                        blurPass.Context.DrawImage(_blurEffect);
                    }
                    _scaleEffect!.Source = _blurTarget;
                }
                else
                {
                    _scaleEffect!.Source = _scaledTarget;
                }

                output = _scaleEffect!;
            }

            bool wrapHdr = control.Hdr.IsEnabled && _payload.Descriptor.Render.HdrMode == BackgroundShaderHdrMode.AutoSdr;
            if (wrapHdr)
            {
                _hdrWrapper ??= new PixelShaderEffect<ScRgbPlaybackEffect>();
                _hdrWrapper.Sources[0] = output;
                _hdrWrapper.ConstantBuffer = new ScRgbPlaybackEffect(control.Hdr.White);
                output = _hdrWrapper;
            }

            if (Opacity >= 1.0)
            {
                ds.DrawImage(output);
            }
            else
            {
                using var opacityEffect = new OpacityEffect
                {
                    Source = output,
                    Opacity = (float)Opacity,
                    BufferPrecision = control.Hdr.IsEnabled ? CanvasBufferPrecision.Precision16Float : null
                };
                ds.DrawImage(opacityEffect);
            }

            ds.Flush();
            _consecutiveFailures = 0;
            drawSucceeded = true;
        }
        catch (Exception ex)
        {
            _targetDpi = 0f;
            _uniformsInitialized = false;
            _seedUploaded = false;
            lock (_paramGate)
                _paramsDirty = true;
            _consecutiveFailures++;
            bool deviceLost = false;
            try { deviceLost = control.Device.IsDeviceLost(ex.HResult); }
            catch { }

            if (!_failureReported && (deviceLost || _consecutiveFailures >= MaxConsecutiveFailures))
            {
                _failureReported = true;
                failureToReport = ex;
            }
        }
        finally
        {
            _lastDrawSucceeded = drawSucceeded;
            Monitor.Exit(_gate);
        }

        if (failureToReport is not null)
            _onRenderFailure?.Invoke(ShaderId, ContentHash, failureToReport);
    }

    private float ComputeArtworkMix(PlaybackCanvasFrame control, PixelShaderEffect effect)
    {
        if (!_artworkTransitioning)
            return _activeArtworkSlot == 1 ? 1f : 0f;

        float t = Math.Clamp((Time - _artworkTransitionStart) / ArtworkTransitionDuration, 0f, 1f);
        if (t >= 1f)
        {
            _artworkTransitioning = false;
            PushPendingArtwork(control, effect);
            t = _artworkTransitioning ? 0f : 1f;
        }

        float mix = t * t * (3f - 2f * t);
        return _activeArtworkSlot == 0 ? 1f - mix : mix;
    }

    private void EnsureIntermediateTargets(
        PlaybackCanvasFrame control,
        float widthDip,
        float heightDip,
        int scaledW,
        int scaledH,
        float postBlurRatio)
    {
        float dpi = control.Dpi;
        if (_scaledTarget is not null &&
            _scaledWidth == scaledW &&
            _scaledHeight == scaledH &&
            _targetWidthDip == widthDip &&
            _targetHeightDip == heightDip &&
            _targetDpi == dpi &&
            ((postBlurRatio > 0f) == (_blurTarget is not null)))
            return;

        _scaledTarget?.Dispose();
        _scaledTarget = null;
        _blurTarget?.Dispose();
        _blurTarget = null;
        _blurEffect?.Dispose();
        _blurEffect = null;
        _scaleEffect?.Dispose();
        _scaleEffect = null;

        try
        {
            _scaledTarget = new CanvasRenderTarget(
                control.Device, scaledW, scaledH, 96f,
                DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
            if (postBlurRatio > 0f)
            {
                _blurTarget = new CanvasRenderTarget(
                    control.Device, scaledW, scaledH, 96f,
                    DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
            }
        }
        catch
        {
            _scaledTarget?.Dispose();
            _blurTarget?.Dispose();
            _scaledTarget = new CanvasRenderTarget(control.Device, scaledW, scaledH, 96f);
            _blurTarget = postBlurRatio > 0f
                ? new CanvasRenderTarget(control.Device, scaledW, scaledH, 96f)
                : null;
        }

        if (_blurTarget is not null)
        {
            _blurEffect = new GaussianBlurEffect
            {
                Source = _scaledTarget,
                BlurAmount = MathF.Sqrt((float)scaledW * scaledH) * postBlurRatio,
                Optimization = EffectOptimization.Balanced,
                BorderMode = EffectBorderMode.Soft,
            };
        }

        _scaleEffect = new ScaleEffect
        {
            Source = _blurTarget ?? _scaledTarget,
            Scale = new Vector2(widthDip / scaledW, heightDip / scaledH),
            InterpolationMode = CanvasImageInterpolation.Linear,
        };

        _scaledWidth = scaledW;
        _scaledHeight = scaledH;
        _targetWidthDip = widthDip;
        _targetHeightDip = heightDip;
        _targetDpi = dpi;
    }

    private void EnsureCoverBitmaps(PlaybackCanvasFrame control, PixelShaderEffect effect)
    {
        if (_coverBitmaps[0] is not null)
            return;

        var current = _realArtwork ?? _pendingArtwork
            ?? BuildPaletteArtwork(CurrentPalette) ?? CreateDefaultArtwork();
        for (int i = 0; i < 2; i++)
        {
            _coverBitmaps[i] = CreateCoverBitmap(control, current.Pixels);
            SetEffectSource(effect, i, _coverBitmaps[i]);
        }

        if (_pendingArtwork == current)
            _pendingArtwork = null;

        _activeArtworkSlot = 0;
        _artworkTransitioning = false;
    }

    private void PushPendingArtwork(PlaybackCanvasFrame control, PixelShaderEffect effect)
    {
        var pending = _pendingArtwork;
        if (pending is null || _artworkTransitioning)
            return;
        _pendingArtwork = null;

        int slot = 1 - _activeArtworkSlot;
        CanvasBitmap created = CreateCoverBitmap(control, pending.Pixels);
        _coverBitmaps[slot]?.Dispose();
        _coverBitmaps[slot] = created;
        SetEffectSource(effect, slot, created);

        _activeArtworkSlot = slot;
        _artworkTransitionStart = Time;
        _artworkTransitioning = true;
    }

    private void EnsureStaticTextures(PlaybackCanvasFrame control, PixelShaderEffect effect)
    {
        var textures = _payload.Textures;
        if (textures.Count == 0 || _staticTextures.Length == textures.Count)
            return;

        ReleaseStaticTextures();
        int baseStaticSlot = _payload.Descriptor.Capabilities.NeedsArtwork ? 2 : 0;
        _staticTextures = new CanvasBitmap?[textures.Count];

        for (int i = 0; i < textures.Count && i < D2DShaderCompiler.MaxStaticTextures; i++)
        {
            var binding = textures[i];
            CanvasBitmap? bmp = null;
            if (binding.Rgba8Pixels is { Length: > 0 } pixels && binding.DecodedWidth > 0 && binding.DecodedHeight > 0)
            {
                bmp = CanvasBitmap.CreateFromBytes(
                    control.Device,
                    pixels,
                    binding.DecodedWidth,
                    binding.DecodedHeight,
                    DirectXPixelFormat.R8G8B8A8UIntNormalized,
                    96f,
                    CanvasAlphaMode.Premultiplied);
            }
            else if (binding.ImageBytes is { Length: > 0 } bytes)
            {
                using var stream = new InMemoryRandomAccessStream();
                stream.WriteAsync(bytes.AsBuffer()).AsTask().GetAwaiter().GetResult();
                stream.Seek(0);
                bmp = CanvasBitmap.LoadAsync(control.Device, stream, 96f).AsTask().GetAwaiter().GetResult();
            }

            if (bmp is null)
                continue;
            _staticTextures[i] = bmp;
            SetEffectSource(effect, baseStaticSlot + i, bmp);
        }
    }

    private static CanvasBitmap CreateCoverBitmap(PlaybackCanvasFrame control, byte[] pixels)
        => CanvasBitmap.CreateFromBytes(
            control.Device,
            pixels,
            ArtworkPixelData.Edge,
            ArtworkPixelData.Edge,
            DirectXPixelFormat.R8G8B8A8UIntNormalized,
            96f,
            CanvasAlphaMode.Premultiplied);

    private static void SetEffectSource(PixelShaderEffect effect, int slot, ICanvasImage? source)
    {
        switch (slot)
        {
            case 0: effect.Source1 = source; break;
            case 1: effect.Source2 = source; break;
            case 2: effect.Source3 = source; break;
            case 3: effect.Source4 = source; break;
            case 4: effect.Source5 = source; break;
            case 5: effect.Source6 = source; break;
            case 6: effect.Source7 = source; break;
            case 7: effect.Source8 = source; break;
        }
    }

    private static void SetSourceSampling(PixelShaderEffect effect, int slot, bool linear, bool wrap)
    {
        var interp = linear ? CanvasImageInterpolation.Linear : CanvasImageInterpolation.NearestNeighbor;
        var border = wrap ? EffectBorderMode.Soft : EffectBorderMode.Hard;
        switch (slot)
        {
            case 0:
                effect.Source1Mapping = SamplerCoordinateMapping.Unknown;
                effect.Source1Interpolation = interp;
                effect.Source1BorderMode = border;
                break;
            case 1:
                effect.Source2Mapping = SamplerCoordinateMapping.Unknown;
                effect.Source2Interpolation = interp;
                effect.Source2BorderMode = border;
                break;
            case 2:
                effect.Source3Mapping = SamplerCoordinateMapping.Unknown;
                effect.Source3Interpolation = interp;
                effect.Source3BorderMode = border;
                break;
            case 3:
                effect.Source4Mapping = SamplerCoordinateMapping.Unknown;
                effect.Source4Interpolation = interp;
                effect.Source4BorderMode = border;
                break;
            case 4:
                effect.Source5Mapping = SamplerCoordinateMapping.Unknown;
                effect.Source5Interpolation = interp;
                effect.Source5BorderMode = border;
                break;
            case 5:
                effect.Source6Mapping = SamplerCoordinateMapping.Unknown;
                effect.Source6Interpolation = interp;
                effect.Source6BorderMode = border;
                break;
        }
    }

    private static ArtworkPixelData? BuildPaletteArtwork(PaletteResult? palette)
    {
        if (palette?.Palette is not { Count: > 0 })
            return null;

        var colors = palette.Palette;
        return CreateGradientArtwork(
            colors[0] / 255f,
            colors[Math.Min(1, colors.Count - 1)] / 255f,
            colors[Math.Min(2, colors.Count - 1)] / 255f,
            colors[Math.Min(3, colors.Count - 1)] / 255f);
    }

    private static ArtworkPixelData CreateDefaultArtwork()
        => CreateGradientArtwork(
            new Vector3(0.10f, 0.12f, 0.16f),
            new Vector3(0.05f, 0.06f, 0.09f),
            new Vector3(0.07f, 0.08f, 0.12f),
            new Vector3(0.03f, 0.03f, 0.05f));

    private static ArtworkPixelData CreateGradientArtwork(Vector3 c1, Vector3 c2, Vector3 c3, Vector3 c4)
    {
        int edge = ArtworkPixelData.Edge;
        var pixels = new byte[edge * edge * 4];
        float last = edge - 1;
        for (int y = 0; y < edge; y++)
        {
            float v = y / last;
            for (int x = 0; x < edge; x++)
            {
                float u = x / last;
                Vector3 c = Vector3.Lerp(Vector3.Lerp(c1, c2, u), Vector3.Lerp(c3, c4, u), v);
                int o = (y * edge + x) * 4;
                pixels[o] = (byte)Math.Round(Math.Clamp(c.X, 0f, 1f) * 255f);
                pixels[o + 1] = (byte)Math.Round(Math.Clamp(c.Y, 0f, 1f) * 255f);
                pixels[o + 2] = (byte)Math.Round(Math.Clamp(c.Z, 0f, 1f) * 255f);
                pixels[o + 3] = 255;
            }
        }
        return new ArtworkPixelData(pixels);
    }

    private void ReleaseStaticTextures()
    {
        for (int i = 0; i < _staticTextures.Length; i++)
        {
            _staticTextures[i]?.Dispose();
            _staticTextures[i] = null;
        }
        _staticTextures = [];
    }

    private void ReleaseDeviceBoundBitmapsAndTargets()
    {
        _scaledTarget?.Dispose();
        _scaledTarget = null;
        _blurTarget?.Dispose();
        _blurTarget = null;
        _blurEffect?.Dispose();
        _blurEffect = null;
        _scaleEffect?.Dispose();
        _scaleEffect = null;
        _coverBitmaps[0]?.Dispose();
        _coverBitmaps[1]?.Dispose();
        _coverBitmaps[0] = null;
        _coverBitmaps[1] = null;
        ReleaseStaticTextures();
        _targetDpi = 0f;
        _resourceDevice = null;
    }

    private void ReleaseGpuResources()
    {
        ReleaseDeviceBoundBitmapsAndTargets();
        _hdrWrapper?.Dispose();
        _hdrWrapper = null;
        _effect?.Dispose();
        _effect = null;
        _uniformsInitialized = false;
        _seedUploaded = false;
        _lastDrawSucceeded = false;
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            ReleaseGpuResources();
            _pendingArtwork = null;
            _realArtwork = null;
        }
    }
}
