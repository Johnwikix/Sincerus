# 音效数据插件

在 **设置 → 常规 → 高级 → 插件目录** 打开[统一插件目录](PluginGuide.md)。把 [示例清单](AudioPluginSamples/studio/manifest.json) 所在的 `studio` 文件夹复制到 Windows 文档库下的 `OriginalSoundPlayer\Plugins\Audio\`。确认文件位于 `Audio\studio\manifest.json`。添加、替换或移除后重启播放器。若只想安装一类，删除其余三个数组即可。

## 分别验证四类示例

四类示例共用 [studio/manifest.json](AudioPluginSamples/studio/manifest.json)。单独安装一类时，保留 `schemaVersion`、`id` 和表中对应的数组，并检查逗号。测量与目标均为演示数据。

| 能力 | 清单中的示例 | 验证方法 |
| --- | --- | --- |
| 耳机测量 | `measurements[0]`，`demo-01` | 在均衡器的耳机校正页搜索并选中 `Studio Demo 01 [studio]`，确认默认目标为内置的 `Harman over-ear 2018` |
| 目标曲线 | `targets[0]`，`soft` | 选中内置耳机 `FiiO FT1`，然后选择 `Soft Reference [studio]` 预览校正曲线 |
| 个人均衡器 | `equalizers[0]`，`focus` | 切回个人 EQ，选择 `Studio Focus [studio]`，确认有 90、1800、7200 Hz 三个频段，可另存为个人预设 |
| 快速音效 | `quickPresets[0]`，`evening` | 在立体声 PCM 下关闭单声道合并，在音效设置或播放栏的更多菜单选择 `Evening [studio]`，确认宽度为 110%，压缩器已开启 |

同时安装测量与目标后，将 `Studio Demo 01 [studio]` 与 `Soft Reference [studio]` 配对，20 Hz 处的校正量应为 −1 dB。

命令行使用 `sincerus-cli.exe dsp presets` 查看标识，使用 `sincerus-cli.exe dsp preset-apply --id audio:studio/evening --dry-run` 预览更改。应用命令需要运行中的播放器及相应授权。

插件只提供 JSON 数据，由宿主校验和计算音效。插件不能加载程序、脚本或外部文件。设备绑定、个人预设、已有 IR 文件及音效许可仍由播放器管理。

## 清单

清单为 UTF-8 JSON，属性名区分大小写。`schemaVersion` 为 `1`，`id` 为稳定的包标识。至少提供 `measurements`、`targets`、`equalizers`、`quickPresets` 四个数组中的一个，且含有有效条目。

每个条目必须有 `id`、`name`。包和条目的 `id` 最长 32 个字符，首字符为 ASCII 字母或数字，后续还允许点、下划线、短横线。`name`、`source` 长度为 1 至 64，无首尾空白及控制字符。每个数组内的名称和标识分别忽略大小写去重。界面自动追加 `[包标识]`。替换版本时请保留包和条目的标识及其大小写。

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
| `compressor` | 提供时同时填写 `thresholdDb`（−40 至 −3）、`ratio`（1 至 20）和 `makeupDb`（0 至 18）。省略时关闭压缩器并保留其详细参数 |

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

开发时可运行仓库中的 [CurvePresetRegression](../_tools/CurvePresetRegression/AudioPluginChecks.cs) 分别验证四类独立示例、组合安装、无效包隔离、内置兼容性和快速音效的应用限制。
