namespace AnimatedWin2dControls
{
    /// <summary>
    /// 内置背景着色器枚举。对应 SaveSettings.BackgroundShader 旧版整型索引。
    /// 0 保留给 Fluid 以保证旧版本设置文件向前兼容。
    /// GradientFlow(4) 与 ChromaticResonance(6) 已移出默认内置，改为社区示例插件；
    /// 保留 WavyBackground = 5 的原始编号，旧配置中的 4/6 加载时自动回退到 FluidBackground(0)。
    /// </summary>
    public enum BackgroundShaderMode : byte
    {
        FluidBackground = 0,
        PS3XMB = 1,
        RotatingMesh = 2,
        LiquidFlow = 3,
        WavyBackground = 5
    }
}
