#nullable enable
using System;

namespace AnimatedWin2dControls.Background;

/// <summary>内置与社区背景着色器的字符串标识约定及旧整型索引兼容映射。</summary>
public static class BackgroundShaderId
{
    public const string BuiltInPrefix = "builtin:";
    public const string Fluid = "builtin:fluid";
    public const string PS3XMB = "builtin:ps3xmb";
    public const string RotatingMesh = "builtin:rotating-mesh";
    public const string LiquidFlow = "builtin:liquid-flow";
    public const string GradientFlow = "builtin:gradient-flow";
    public const string WavyBackground = "builtin:wavy-background";
    public const string ChromaticResonance = "builtin:chromatic-resonance";

    public static string FromLegacyMode(BackgroundShaderMode mode) => mode switch
    {
        BackgroundShaderMode.PS3XMB => PS3XMB,
        BackgroundShaderMode.RotatingMesh => RotatingMesh,
        BackgroundShaderMode.LiquidFlow => LiquidFlow,
        BackgroundShaderMode.GradientFlow => GradientFlow,
        BackgroundShaderMode.WavyBackground => WavyBackground,
        BackgroundShaderMode.ChromaticResonance => ChromaticResonance,
        _ => Fluid,
    };

    public static bool TryToLegacyMode(string? id, out BackgroundShaderMode mode)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            mode = BackgroundShaderMode.FluidBackground;
            return true;
        }

        switch (id.Trim().ToLowerInvariant())
        {
            case Fluid:
                mode = BackgroundShaderMode.FluidBackground;
                return true;
            case PS3XMB:
                mode = BackgroundShaderMode.PS3XMB;
                return true;
            case RotatingMesh:
                mode = BackgroundShaderMode.RotatingMesh;
                return true;
            case LiquidFlow:
                mode = BackgroundShaderMode.LiquidFlow;
                return true;
            case GradientFlow:
                mode = BackgroundShaderMode.GradientFlow;
                return true;
            case WavyBackground:
                mode = BackgroundShaderMode.WavyBackground;
                return true;
            case ChromaticResonance:
                mode = BackgroundShaderMode.ChromaticResonance;
                return true;
            default:
                mode = BackgroundShaderMode.FluidBackground;
                return false;
        }
    }

    public static string Normalize(string? id)
        => string.IsNullOrWhiteSpace(id) ? Fluid : id.Trim();

    public static bool IsBuiltIn(string? id)
        => !string.IsNullOrWhiteSpace(id) &&
           id.Trim().StartsWith(BuiltInPrefix, StringComparison.OrdinalIgnoreCase);
}
