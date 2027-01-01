# 音效数据插件

[示例目录](AudioPluginSamples/) 提供四个可独立安装的单类插件和一个 Studio 综合插件。开发单项功能时，直接复制对应的示例作为模板。需要在一个包里发布多类数据时，可参考 [Studio 清单](AudioPluginSamples/studio/manifest.json)。五个包可以同时安装，无需拆分或合并 JSON。

## 安装示例

1. 在播放器的 **设置 → 常规 → 高级 → 插件目录 → 打开插件目录** 打开[统一插件目录](PluginGuide.md)，进入 `Audio`。
2. 从仓库的 `docs/AudioPluginSamples/` 中选择一个或多个示例，将各自的**整个文件夹**直接复制到 `Audio` 下。例如，安装 `headphone` 后应得到 `OriginalSoundPlayer\Plugins\Audio\headphone\manifest.json`。安装全部示例时，将五个文件夹并排放在 `Audio` 下。
3. 完全退出并重新启动播放器。以后添加、替换或移除示例也需重启。

## 验证独立示例

下表每行都能单独验证。耳机测量和目标曲线使用合成数据，仅用于演示。

| 示例文件夹与清单 | 数据数组 | 单独安装后的验证方法 |
| --- | --- | --- |
| [headphone](AudioPluginSamples/headphone/manifest.json) · 耳机测量 | `measurements` | 在均衡器的 **耳机校正** 页搜索并选择 `Demo H1 [headphone]`，搭配内置目标 `Harman over-ear 2018`。20 Hz 处校正量为 +1.92 dB。 |
| [target](AudioPluginSamples/target/manifest.json) · 目标曲线 | `targets` | 在 **耳机校正** 页选择内置耳机 `FiiO FT1`，再选 `Warm Reference [target]`。20 Hz 处校正量为 −2.42 dB。 |
| [equalizer](AudioPluginSamples/equalizer/manifest.json) · 个人均衡器 | `equalizers` | 切回个人 EQ，在内置「平调」所在的预设列表选择 `Gentle Treble [equalizer]`。2500、6000、11000 Hz 三个频段的增益依次为 −1、−2、−1 dB。 |
| [quick](AudioPluginSamples/quick/manifest.json) · 快速音效 | `quickPresets` | 播放 PCM 音频并启用音效，在音效设置或播放栏的更多菜单中，从内置「原声」切换到 `Quiet Listening [quick]`。个人 EQ 保留，压缩器阈值为 −22 dB，压缩比为 2.5，补偿增益为 +2 dB。 |

同时安装 `headphone` 和 `target` 时，两者都属于 `over-ear` 组。将 `Demo H1 [headphone]` 与 `Warm Reference [target]` 配对，20 Hz 处校正量为 +3 dB。

## 验证 Studio 综合示例

[studio](AudioPluginSamples/studio/manifest.json) 在同一份清单中提供四类数据。它保留原有的包标识、条目和参数，与独立示例共存时可通过名称末尾的 `[studio]` 识别。

- 在 **耳机校正** 页将 `Studio Demo 01 [studio]` 与 `Soft Reference [studio]` 配对，20 Hz 处校正量为 −1 dB。
- 在个人 EQ 中选择 `Studio Focus [studio]`，确认有 90、1800、7200 Hz 三个频段。
- 播放立体声 PCM 音频，关闭单声道合并，选择快速音效 `Evening [studio]`，确认宽度为 110%，压缩器已开启，场景均衡器为「清晰人声」。

## 用命令行预览快速音效

运行 `sincerus-cli.exe dsp presets` 查看快速音效标识。播放器运行且已获得相应授权时，可用以下命令预览已安装的预设。这两条命令都不会应用更改。

```powershell
sincerus-cli.exe dsp preset-apply --id audio:quick/quiet --dry-run
sincerus-cli.exe dsp preset-apply --id audio:studio/evening --dry-run
```

插件只提供 JSON 数据，由宿主校验和计算音效。插件不能加载程序、脚本或外部文件。设备绑定、个人预设、已有 IR 文件及音效许可仍由播放器管理。

## 清单

清单为 UTF-8 JSON，最大嵌套深度 12，属性名区分大小写。`schemaVersion` 为 `1`，`id` 为稳定的包标识。至少提供 `measurements`、`targets`、`equalizers`、`quickPresets` 四个数组中的一个，且含有有效条目。

每个条目必须有 `id`、`name`。包和条目的 `id` 最长 32 个字符，首字符为 ASCII 字母或数字，后续还允许点、下划线、短横线。`name`、`source` 长度为 1 至 64，无首尾空白及控制字符。每个数组内的名称和标识分别忽略大小写去重。界面自动追加 `[包标识]`。基于示例创建新插件时，给包分配新的 `id`，并为快速音效选择与现有预设不同的参数组合。发布更新时请保留包和条目的标识及其大小写。

### 耳机测量和目标

`measurements` 与 `targets` 每项均须提供 `group`、`source` 和 `samples`。

- `group` 只与完全相同的测量组配对。基础组为 `in-ear`、`over-ear`。专用设备组在基础组前加 `5128`、`Rtings`、`Innerfidelity` 或 `Headphone.com Legacy` 加一个空格，例如 `5128 over-ear`。选择与测量设备和佩戴方式对应的组。
- `source` 记录来源。`samples` 为 3 至 256 对 `[频率 Hz, 相对电平 dB]`，从 20 到 20000 严格升序，间隔至少 0.01 Hz，包含 `[1000, 0]`，电平范围为 −80 到 80 dB。
- 程序沿对数频率轴将采样点插值到内置网格。插件测量可以配内置目标，插件目标也能配内置测量。内置目标保持原有优先顺序。应用后只替换编辑中的曲线，保存设备绑定仍需手动操作。

### 个人均衡器

`equalizers` 的 `bands` 包含 1 至 16 个参数均衡点。`frequencyHz` 范围为 20 至 20000 Hz，升序排列且相邻间隔至少 0.05 Hz。`gainDb` 范围为 −12 至 12 dB。`q` 可选，范围为 0.1 至 20，默认为 1。

选择时播放器复制完整频段，保留频率、增益、Q 和手动调整。删除包后保留上次保存的快照，菜单显示自定义。更新包不会自动更改已保存的声音，切换到其他预设再重新选择即可使用新参数。

### 快速音效

`quickPresets` 可使用下列字段。

| 字段 | 取值及默认行为 |
| --- | --- |
| `stereoWidth` | 0 至 1.5，默认 1。偏离 1 时需要立体声，须先手动关闭单声道合并 |
| `equalizer` | 默认为 `Personal`，保留个人 EQ。可选内置场景 `ConcertHall`、`ClearVocals`、`WarmBass`、`Radio`、`Club`、`Bright`，场景 EQ 仅支持单声道或立体声 |
| `concertHallEnabled` | 布尔值，默认关闭。混响独立于场景 EQ，开启时要求单声道或立体声 |
| `compressor` | 提供时同时填写 `thresholdDb`（−40 至 −3）、`ratio`（1 至 20）和 `makeupDb`（0 至 18）。不启用时省略整个 `compressor` 键，不可写 null、false 或空对象。省略时压缩器关闭，预设内部默认参数为 −18 dB、4 和 0 dB |

预设含多个效果时，当前声道必须同时支持这些效果。例如，六声道可使用仅含压缩器的预设，加入混响后该预设将不可选。

快速音效与内置预设一样会把交叉馈送归零，保留倍速、设备校正和其他未涉及的参数。应用后按实际参数和场景保存，重新启动时按值识别。若插件移除且无匹配项，菜单显示自定义，声音参数保持不变。预设参数组合不可与内置或已加载预设重复，也不能使用旧版 Radio 迁移值。

## 加载限制及排查

播放器在首次需要时后台读取一次。独立命令行离线查询会重新读取磁盘。插件按目录名的序数顺序扫描，首个有效包占用其包标识，忽略大小写。重复字段、未知字段、无效数据或超限会使整个包跳过，诊断跟踪中可查 `Ignored audio plugin`。请勿使用符号链接或联接点。

| 范围 | 限制 |
| --- | --- |
| 根目录 | 最多 256 个直接子目录，超过时只提供内置内容 |
| 清单 | 每包最多 1 MiB，单次扫描总读取量最多 8 MiB |
| 每包 | 512 个测量、128 个目标、128 个 EQ、64 个快速音效 |
| 全部插件 | 测量和目标合计 4096 个、256 个 EQ、128 个快速音效 |

开发时可运行仓库中的 [CurvePresetRegression](../_tools/CurvePresetRegression/AudioPluginChecks.cs) 分别验证四类独立示例、与 Studio 同时安装、无效包隔离、内置兼容性和快速音效的应用限制。
