# Sincerus 社区着色器背景插件编写指南

Sincerus 支持以「文件夹即插件」的方式热加载社区 HLSL 播放页背景。无需编译 DLL、无需安装向导，只需将插件文件夹放入指定目录即可自动识别与热重载。

## 1. 插件目录与安装方式

默认插件目录：

```text
文档\OriginalSoundPlayer\Plugins\Shaders\
```

也可在「设置 → 封面与背景 → 背景着色器」右侧点击**打开着色器目录**按钮直达。

从旧版升级时，请把 `文档\OriginalSoundPlayer\ShaderBackgrounds` 中需要的插件文件夹直接复制到 `文档\OriginalSoundPlayer\Plugins\Shaders`。播放器只扫描和监听新目录，仅读写 `Plugins\Shaders\.state` 中的探针与隔离记录。命令行静态检查也只读取新位置，不会创建目录。旧文件不会自动迁移，移除新目录中的插件后也不会加载旧位置的同 ID 副本。详见[升级说明](PluginGuide.md#从旧版升级)。

支持的文件夹布局：

- 标准一级目录：`Plugins\Shaders\aurora-palette\manifest.json`
- 兼容单层解压套娃：`Plugins\Shaders\aurora-palette\aurora-palette\manifest.json`（最多向下自动识别 1 层）

隐藏目录（如 `.state`、`.git`）、`__MACOSX`、`node_modules` 会被自动忽略。删除插件文件夹时不会出现文件占用报错（宿主读取后立即关闭句柄），若当前正在使用该插件且 `Plugins\Shaders` 下没有同 ID 的可用副本，会自动回退至内置「流体」背景。

## 2. 目录结构

```text
my-shader/
├── manifest.json     # 必需：元数据、能力声明、自定义参数、静态纹理
├── shader.hlsl       # 必需：HLSL 入口源码（UTF-8）
├── common.hlsli      # 可选：同目录私有头文件（#include "common.hlsli"）
└── noise.png         # 可选：静态纹理（最多 4 张，.png / .jpg / .jpeg / .webp）
```

安全与体积限制：

- `Plugins\Shaders` 最多扫描 128 个插件目录。
- 单插件目录最多 32 个文件、总大小 ≤ 16 MB；
- 单 `.hlsl` / `.hlsli` 文件 ≤ 256 KB，`#include` 嵌套深度 ≤ 4，仅允许相对路径且不可逃逸出插件目录；
- 单张纹理 ≤ 4 MB，解码宽高 ≤ 2048 × 2048；
- 禁止符号链接 / 目录联接点（`ReparsePoint`）。

## 3. `manifest.json` 规范（Schema v1）

```json
{
  "schemaVersion": 1,
  "id": "community.example.aurora-palette",
  "version": "1.0.0",
  "minHostVersion": "1.4.3",
  "name": {
    "default": "Aurora Palette",
    "zh-CN": "极光调色板"
  },
  "description": {
    "default": "Soft drifting aurora driven by album palette colors.",
    "zh-CN": "基于专辑取色的柔光极光流动背景。"
  },
  "author": "Sincerus",
  "license": "MIT",
  "entry": "shader.hlsl",
  "render": {
    "hdrMode": "auto-sdr",
    "renderScale": 1.0,
    "postBlurRatio": 0.0,
    "previewTime": 2.0
  },
  "capabilities": {
    "needsArtwork": false,
    "needsAudio": false
  },
  "textures": [
    {
      "slot": 0,
      "file": "noise.png",
      "filter": "linear",
      "address": "wrap"
    }
  ],
  "parameters": [
    {
      "key": "speed",
      "type": "slider",
      "label": { "default": "Flow Speed", "zh-CN": "流动速度" },
      "default": 1.0,
      "min": 0.1,
      "max": 3.0,
      "step": 0.1
    },
    {
      "key": "glow",
      "type": "toggle",
      "label": { "default": "Soft Glow", "zh-CN": "柔光增强" },
      "default": 1
    },
    {
      "key": "style",
      "type": "choice",
      "label": { "default": "Style", "zh-CN": "风格" },
      "default": 0,
      "options": [
        { "default": "Calm", "zh-CN": "舒缓" },
        { "default": "Vivid", "zh-CN": "鲜明" }
      ]
    }
  ]
}
```

### 字段说明

- `schemaVersion`：固定为 `1`。
- `id`：匹配 `^[a-z0-9][a-z0-9._-]{2,63}$`，禁止以 `builtin:` 开头或使用 Windows 保留名。
- 纯 HLSL 包用 `entry: "shader.hlsl"`，由宿主编译并缓存。纯 CSO 包用 `entry: "shader.cso"`，直接加载有效的 DXBC 像素着色器，没有源码回退。双文件包的 entry 仍指向 HLSL，另用 precompiled 指向 CSO。直接入口和附带文件的字节码上限均为 4 MiB。
- `precompiledHash` 使用宿主的 SHA-256 编译键，输入包括编译签名（能力、渲染配置、纹理绑定和参数）、规范化入口源码及附加内容摘要。附加摘要覆盖目录中按顺序处理的全部 .hlsli 相对路径和规范化内容，以及纹理槽位、相对路径和原始图像字节。不直接混入 manifest.json 原文或 CSO 文件。哈希失配时走缓存或源码编译流程。
- `precompiled` / `precompiledHash`（可选）：随插件分发预编译的 `ps_4_0` 字节码 `.cso` 及源码编译哈希（计算前会剥离 UTF-8 BOM 并将换行符归一化为 LF，确保 CRLF/LF 检出一致）；哈希匹配时免编译秒开，修改 `shader.hlsl` 或 `.hlsli` 后哈希失配会自动重新编译并热重载。
- `render.hdrMode`：
  - `"auto-sdr"`（默认）：着色器输出 `[0, 1]` sRGB；HDR 显示器上由宿主自动包装 scRGB 映射。
  - `"native"`：着色器自行调用 `SincerusHdrBackground(srgb, crest)` 输出 HDR 线性色。
- `render.renderScale`：`0.25 ~ 1.0`（默认 `1.0`）。高开销效果可降低渲染分辨率后由宿主线性上采样。
- `render.postBlurRatio`：`0.0 ~ 0.15`（默认 `0.0`）。大于 `0` 时在输出后串联高斯模糊（σ 按 `sqrt(width * height) * ratio` 计算）。
- `render.previewTime`：`0 ~ 3600` 秒，缺省 `1.0` 秒，听歌报告海报离线导出时采样的静态时间点。
- `capabilities.needsArtwork`：为 `true` 时宿主按需解码封面并托管双槽交叉淡化。
- `capabilities.needsAudio`：为 `true` 时即使关闭可视化频谱叠加层，宿主仍会计算并注入平滑后的 `uAudio`。
- `textures`：最多 4 张（`slot` 为 `0..3`），`filter` 支持 `linear` / `nearest`，`address` 支持 `wrap` / `clamp`。两者忽略大小写。nearest 或 point 选择最近邻，其余（含缺省）按 linear。wrap 或 repeat 选择重复，其余按 clamp。
- `parameters`：最多 16 项，支持 `slider` / `toggle`（`0` 或 `1`）/ `choice`（选项下标 `0..N-1`）。

## 4. HLSL 编写契约（Shader Model 4.0 / `ps_4_0`）

宿主使用系统自带 `d3dcompiler_47.dll` 以 **`ps_4_0`**（Direct2D Win2D `PixelShaderEffect` 要求）编译并缓存为 `.cso`。作者只需实现：

```hlsl
float4 RenderBackground(float2 fragCoord, float2 resolution)
{
    float2 uv = fragCoord / resolution;
    float3 col = lerp(uColor1, uColor2, uv.x);
    return float4(saturate(col + SincerusDither(fragCoord)), 1.0);
}
```

### 内置 Uniform

| 名称 | 类型 | 说明 |
| :--- | :--- | :--- |
| `uTime` | `float` | 累计运行时间（秒） |
| `uResolution` | `float2` | 当前渲染目标像素尺寸 |
| `uIsDark` | `float` | 暗色模式为 `1.0`，亮色模式为 `0.0` |
| `uColor1`..`uColor4` | `float3` | 经过平滑过渡的 4 色专辑调色板 |
| `uAudio` | `float4` | 归一化平滑音频能量 `(bass, mid, high, overall)` |
| `uSeed` | `float4` | 实例化随机相位种子 `[0, 2π)` |
| `uHdrWhite` / `uHdrPeak` / `uIsHdr` | `float` | HDR 参数（SDR 模式下 `uHdrWhite == 0`） |
| `uCoverMix` | `float` | 换歌封面双槽交叉淡化进度（宿主 `SampleCover` 已自动使用） |
| `p_<key>` | `float` | `manifest.json` 中声明的自定义参数值 |

### 内置辅助函数

- `float4 SampleCover(float2 uv)`（仅 `needsArtwork: true`）：采样当前封面并自动处理换歌过渡。
- `float4 SampleTexture0(float2 uv)`..`SampleTexture3(float2 uv)`：采样静态纹理（自动按 `address` 应用 `frac(uv)` 或 `saturate(uv)`）。
- `float SincerusDither(float2 fragCoord)`：屏幕空间防色带抖动偏移。
- `float3 SincerusToLinear(float3 srgb)`：sRGB 转线性。
- `float3 SincerusHdrBackground(float3 srgb, float crest)`：与内置背景一致的 HDR 肩部映射。

## 5. 热重载、诊断与 TDR 熔断

- **热重载**：保存 `manifest.json`、`.hlsl` 或 `.hlsli` 后约 300ms 自动重新编译；若当前正在使用且编译成功，会**继承当前 `uTime`** 无缝替换。
- **保留旧画面**：编辑正在使用的着色器时若出现语法错误，屏幕会继续保持上一个编译成功的版本，并在设置页 `InfoBar` 中显示精确到行号的编译报错（通过 `#line 1` 映射回用户文件）。
- **GPU TDR 熔断**：激活社区插件时会写入 `.state\active-probe.json` 探针，连续成功渲染 10 帧后自动清除。若发生设备丢失、连续绘制失败或异常退出，下次启动会自动将该插件的当前内容哈希写入 `.state\quarantine.json` 并回退至内置「流体」背景。修改任意源码或清单使内容哈希变化后，会自动解除隔离以便复测。

## 6. 官方示例包

仓库在 `docs/ShaderPluginSamples/` 下提供了 5 个可直接复制到插件目录使用的示例包：

1. `gradient-flow`（含预编译 `shader.cso`）：从默认内置迁出的 4 色渐变流动背景（`native` HDR）
2. `chromatic-resonance`（含预编译 `shader.cso`）：从默认内置迁出的音频响应色彩光带背景（`needsAudio: true`、`native` HDR）
3. `aurora-palette`：4 色取色 + `slider`/`toggle`/`choice` 自定义参数 + `auto-sdr`
4. `vinyl-glow`：封面驱动（`SampleCover`）+ `renderScale: 0.5` + `postBlurRatio: 0.08`
5. `pulse-ribbons`：音频驱动（`uAudio`）+ `native` HDR 高光映射
