# MqaVerification

这是 [MQA 方案](../../docs/MqaDecodingPlan.md) 的离线证据检查工具。它支持原始载体的实验性首次展开、静态系数核对、摘要和 PCM 比较。不会加载播放器、调用音频 API、枚举 DAC 或联网。可选的独立脚本可在本地模拟 FiiO 商业库，它不能替代真实设备观察。只对可信来源、已隔离的本地数据目录运行。以下命令适用于仓库根目录、Windows x64、PowerShell 7 和 .NET 11 SDK。

换机时先读[当前进度与 DAC 测试分工](../../docs/MqaDecodingPlan.md#换机续接)。下文的 Carrier 与 RendererFeed 是待验证的路径，正式播放器内置可选的软件 Core。独立实验构建另有 Core PCM 采集探针。工具自检和采集文件复核均可离线完成。

## 1. 构建与自检

```powershell
$work = Join-Path ([IO.Path]::GetTempPath()) ("MqaCheck-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
dotnet build _tools/MqaVerification/MqaVerification.csproj -c Release -p:Platform=x64 --artifacts-path "$work\out" -p:NuGetAudit=false -p:RestoreSources="$work" --nologo
if ($LASTEXITCODE -ne 0) { throw "构建失败" }
$tool = Join-Path $work 'out\bin\MqaVerification\release\MqaVerification.dll'
dotnet $tool selftest
if ($LASTEXITCODE -ne 0) { throw "自检失败" }
```

工具无 NuGet 包依赖。自检以合成整数极值、低位和跨块帧检查格式、负例和证据关联，使用后删除自身生成的临时文件。实际证据目录与 `$work` 分开存放。提取报告后只清理本次独占的临时目录。不要把商业音源、采集 PCM 或含个人信息的记录提交到仓库。

## 正式播放器和无声回归

正式播放器与本工具共用 [纯 C# 流式解码器](../../External/AudioPlayer/Decode/MqaCore/MqaCoreStream.cs)，包内附有 `Licenses/MqaCore.txt`。软件 Core 默认关闭，关闭时保留原有识别行为。启用后，仅对可定位、非 CUE 的本地双声道 PCM24 WAV 和 FLAC 检查 44.1 或 48 kHz 载体的起始控制包。仅有标签不会触发展开。首次展开输出 88.2 或 96 kHz 普通 PCM，后续处理和设备协商可能改变最终输出率。该功能不生成 Renderer 信令，也不证明音源认证。

主程序和播放器须成对更新。管道 v6 传送 `MqaCoreEnabled`，DSP 状态 v12 以播放编号分别报告识别证据、软件 Core 状态和展开率。同一版进程仍可解析旧数据，设置载荷缺少开关时按关闭处理，旧 DSP 状态没有展开信息。v5 进程与 v6 进程的握手会被拒绝。恢复本地非 CUE 音源时使用 `SetAudioOccurrence` 保留播放编号，该命令不会开始播放。流式校验可在末段才失败，已经播放的样本不能撤销。需要预先确认全曲结果时，使用下文的 `unfold` 并核对冻结摘要。

以下回归不会打开音频输出设备。默认使用仓库合成载体。可选的 `AP_TEST_ROMANCE`、`AP_TEST_NORTH_COUNTRY` 分别指向已按 [FiioResults.json](FiioResults.json) 的 `cases[0]`、`cases[3]` 核验摘要的正例与末块 CRC 反例。不要把真实音源加入仓库。

```powershell
dotnet build _tools/PlaybackSwitchRegression/PlaybackSwitchRegression.csproj -c Release -p:Platform=x64 --artifacts-path "$work\tests" -p:NuGetAudit=false
if ($LASTEXITCODE) { throw '播放器回归构建失败' }
dotnet "$work\tests\bin\PlaybackSwitchRegression\release\PlaybackSwitchRegression.dll" --test-mqa
if ($LASTEXITCODE) { throw '播放器无声回归失败' }
```

## 纯 C# 首次展开实验

```powershell
dotnet $tool unfold .\_tools\MqaVerification\Fixtures\carrierS.wav "$work\short-96k.wav"
dotnet $tool unfold .\_tools\MqaVerification\Fixtures\carrierL.wav "$work\long-88k2.wav"
# 可选的独立静态核对，只打开 ZIP 中指定的 ARM64 库
dotnet $tool fiio-tables "$env:USERPROFILE\Downloads\FiiOMusicAndroid3.3.1.apk"
```

- `unfold INPUT.wav OUTPUT.wav` 要求单一完整的 RIFF WAVE 双声道、每声道 3 字节、24 位整数、44.1 或 48 kHz。接受标准 PCM 和有效位数为 24 的立体声 PCM 扩展头。FLAC 需要事先无损解出相同的整数载体，禁止增益、重采样、混声和额外抖动。暂不接受 16 位 MQA-CD、RF64、浮点或混合采样率区段。
- [CoreWave.cs](CoreWave.cs) 分块读写，处理部分消费和结束排空。只在完成同步、终止位置、帧数和可用校验检查后将临时文件改为目标名。已有文件不覆盖。输出是 88.2 或 96 kHz 的双声道 PCM24 WAV。返回 `EXPERIMENTAL_CORE_2X`、帧数、核类型、有效同步包数、输出 CRC 检查次数及无头 PCM 的 SHA-256。失败返回 `REJECTED` 与退出码 1。
- `OutputCrcChecks` 只统计实际取得期望值并完成比较的块。没有报告 CRC 错误不保证无损坏。实测翻转 S 样本从零计第 231 帧右声道的第 8 位会被拒绝，第 8111 帧同一位的翻转仍可导出不同 PCM。使用独立冻结的输入、输出摘要作完整性判断。控制信息不构成密码学认证。该路径不生成 Renderer 信令，也不输出认证状态。
- `fiio-tables APK` 先核对库的长度和 SHA-256，再逐项比较 [固定偏移表及预测常数](../../docs/MqaDecodingPlan.md#44-从-arm64-静态证据到纯-c-首次展开)。它不执行 APK，不验证 APK 签名，不参与展开。更换库版本必须重新定位偏移。

## FiiO 商业库对照

[结果与取样点](../../docs/MqaDecodingPlan.md#45-fiio-arm64-商业库离线比对) · [机器可读结果与样本 SHA-256](FiioResults.json)

C# 解码和对比仍使用 .NET。可选的 [FiioReference.py](FiioReference.py) 只用于模拟商业 ARM64 参考端、无损读 FLAC 和调用本地比对器。仅使用可信的本地工具、获准测试的文件和第 4.4 节固定版本的 APK。脚本不下载素材、不装应用、不连接设备。以下操作沿用上文的 `$work` 和 `$tool`，本轮使用 Python 3.14，依赖安装到独立环境，运行脚本不需要网络。

以下命令可在新设备上核对第一首《Romance》的文件身份。只在获准使用的情况下从 `archived_demo` 所列公开存档取得对应 FLAC，或使用已有的同版本文件。存档可能不可用或只返回部分数据。若摘要不一致，不能沿用此用例的参考摘要。

```powershell
$report = Get-Content -Raw -LiteralPath '_tools/MqaVerification/FiioResults.json' | ConvertFrom-Json
$sample = $report.cases[0]
$sample | Select-Object title, archived_demo
$flac = Read-Host '输入本地 Romance FLAC 的完整路径'
if ((Get-FileHash -LiteralPath $flac -Algorithm SHA256 -ErrorAction Stop).Hash -ne $sample.source.sha256) {
    throw 'FLAC 与已记录的样本不一致'
}
$sample.comparison.Candidate | Select-Object OutputHz, OutputFrames, OutputCrcChecks, Pcm24Sha256
```

```powershell
python -m venv "$work\venv"
$py = "$work\venv\Scripts\python.exe"
& $py -m pip install unicorn==2.1.4 pyelftools==0.32 soundfile==0.13.1 numpy==2.5.0
$apk = "$env:USERPROFILE\Downloads\FiiOMusicAndroid3.3.1.apk"
& $py _tools\MqaVerification\FiioReference.py $apk $flac $tool
```

脚本逐首以临时文件保存同一载体、商业库重建结果与 JNI 结果，结束时自动清理。建议为单曲预留 1 GB 临时空间。控制台输出 JSON。核对 `source.sha256` 后再与已记录用例比较。对照前后不修改用户输入。

- `core_pass` 要求重建样本和长度完全一致、进入预测路径且未混入直通帧。两边输出 CRC 检查次数须相等、大于零且全部通过。退出码 1 表示拒绝或差异，保留 JSON 查看原因。检查 `reference.crc_failures`，每项按比较序号、实际值、期望值排列。即使重建逐样本相同，末块 CRC 失败也记拒绝。
- `comparison.Jni` 独立报告商业库最终返回数据。它不参与 `core_pass`。比较范围从首帧开始，用较短一侧的完整帧数。长度必须另外比对。帧、声道从 0 开始。
- 已持有两路原始采集时可运行 `dotnet $tool compare-fiio INPUT.wav CORE.raw JNI.raw`。两路均为左右交织小端 int32。CORE 为符号扩展的 24 位值，JNI 为左对齐的 24 位值。该命令只比对候选和文件，无法判断采集来源。检测到错误的 PCM 仅存在于临时文件中，无法通过此命令导出。

### 回归样本与参考来源

[Core 流式解码器](../../External/AudioPlayer/Decode/MqaCore/StreamDecoder.cs) 是 [audioburro/mqa 的 MIT 许可 C 代码](https://github.com/audioburro/mqa/tree/4b00b659d25b5679d334e3dce21f4c693636a8ee) 的托管移植，保留[许可原文](../../External/AudioPlayer/Decode/MqaCore/LICENSE.txt)。保留上游字段名便于对照规格。每个输入使用单独的状态和工作缓冲，按 32 帧成组，前视 480 帧，环长 832 帧。信号整数运算依赖 C# 默认的回绕行为，数组索引则检查溢出。文件适配器不依赖原生库或外部工具。

[CoreSelfTest.cs](CoreSelfTest.cs) 固定三份仓库合成输入的全文件 SHA-256，以及各自 C 参考输出的无头 s24le 摘要。L 用例核对上游 C 输出的前 16368 帧，另为修正排空后的完整 16384 帧保存回归摘要。每份分别以 1、31、32、33、479、480、481、831、832、833、4096 帧读取，验证输出内容、长度和采样率。另测扩展头、奇数长度元数据块、静音、错误位深、损坏及截断。

| 输入 | 母带采样率、帧数 | 上游 `mqae encode` 选项 | 期望输出 |
|---|---|---|---|
| [S](Fixtures/carrierS.wav) | 96000 Hz，16384 | 默认 | 短核，16384 帧 |
| [L](Fixtures/carrierL.wav) | 88200 Hz，16384 | `--variant 0 --bit 2` | 长核含排空，16384 帧 |
| [B](Fixtures/carrierB.wav) | 96000 Hz，40960 | `--bit 3 --scale 21 --salt 2` | 短核，40960 帧，覆盖第 32769 帧跨块增益回归 |

合成母带的帧序号 n 从 0 开始，采样率为 R，左右声道频率 f 分别为 431、1009 Hz。每个样本取 `900000*sin(2πnf/R) + 140000*cos(2πn(27000+f)/R)` 向零截断为有符号整数，存为交织 PCM24。复核解码器时直接用已固定的载体，避免不同数学库和编码器构建差异。

C 参考由固定修订的 `mqa_stream_decoder_init` 以载体采样率初始化，禁用后续渲染。将 s24le 左对齐到 int32，按 4096 帧读取，通过 `mqa_stream_decoder_feed` 反复提交未消费部分，每次后调用 `mqa_stream_decoder_run`，输出容量 16384 帧。末尾调用一次 `mqa_stream_decoder_finish`，再运行至无输出。核实每个 int32 的低字节为 0 后，逐样本与导出 WAV 对比其余三个字节。参考文件和 APK 均不随仓库分发。

## 2. 固定研究向量

使用 [audioburro/mqa 的固定修订](https://github.com/audioburro/mqa/tree/4b00b659d25b5679d334e3dce21f4c693636a8ee/docs/vectors) 原始文件。以下可选步骤需要网络，仅下载 8 个文本文件，不执行外部代码。也可从已核验的离线镜像取得原始字节，避免 Git 自动换行转换。向量属于外部数据，原始 LF 参与摘要，不改写或入库。

```powershell
$rev = '4b00b659d25b5679d334e3dce21f4c693636a8ee'
$vectors = Join-Path $work 'vectors'
New-Item -ItemType Directory -Path $vectors | Out-Null
foreach ($name in 'lcg','descrambler','entropy','predictor','reconstruct','recon2','signalling','render') {
    Invoke-WebRequest -Uri "https://raw.githubusercontent.com/audioburro/mqa/$rev/docs/vectors/$name.txt" -OutFile "$vectors\$name.txt" -ErrorAction Stop
}
dotnet $tool vectors $vectors
if ($LASTEXITCODE -ne 0) { throw "向量校验失败" }
```

[ResearchVectors.cs](ResearchVectors.cs) 固定八份文件的 SHA-256。[VectorTests.cs](Core/VectorTests.cs) 调用移植的发生器、解扰器、熵解码、P/Q 预测和两套重建核，逐项检查六组输出与向量给出的终态。另保留前两组的独立标量复算。signalling 与 render 只核对文件身份。

## 3. 冻结参考与比对 PCM

**一个目录只包含一个录音、配置、采样点和时间区间。** 参考采集人独立进行两次采集，重新打开输入并记录不同运行 ID。两次原始日志均须保留。保留受控的原始数字采集、格式转换命令及输入输出摘要。由复核人抽查还原。比对工具不执行采集程序，也无法辨别复制的同一份录音。

1. 用同一已知数字序列校准参照端与被测端，在每个布局验证符号、端序、声道、采样率、脉冲时间和最低位。记录采集端不会引入混音、变率、增益、抖动或丢帧的证据。
2. **运行候选前**声明源区间、采样点、固定传输延迟、开始帧和有效帧数。默认覆盖整曲。另做启动、尾部、seek 和切换的专项裁片，记录源帧和输出帧映射。只允许扣除经校准的传输延迟与确定的设备空填。不得寻找最优相关偏移、逐曲调参、忽略首尾差异或用短片段代替整曲。
3. 选择相同信令、量化、滤波器和抖动配置的参考。原载体用独立无损解码器的输出，Core 等模式用同阶段的可信解码参考。记录版本、来源授权、参数、实际端点、驱动和信号路径。两次参考若不逐位相同，停止冻结并定位差异。禁止用候选自身产生黄金数据。
4. 按下表准备文件。所有 PCM 均为无头、左右交织、双声道、小端。参考统一为 24 位有符号整数，每帧 6 字节。保留原始采集，规范化只允许不损失信息的布局变换。校验帧数和速率须有日志佐证，裸 PCM 无法自证采样率。ASIO 平面数据按同一缓冲序号恢复 L/R，缺任一声道即作废。
5. 参考人将 `reference.json` 的 SHA-256 通过签名发布记录或独立只读渠道交给复核人。复核人从该渠道取值。候选运行人不得重写参考。使用新发布的二进制，核对采集日志记录的加载路径、哈希和依赖版本。候选执行后封存整个证据包的清单、工具版本和报告，独立复核并签名。哈希只保证内容关联，来源、身份及采集时间依靠受控交接与复核。

| 文件 | 来源 |
|---|---|
| `source.bin` | 原始输入文件逐字节副本，不是参考输出。原始文件名和格式记入日志 |
| `reference.pcm`、`repeat.pcm` | 第一次与第二次独立采集，须完全一致 |
| `first.log`、`repeat.log` | 两次参考的配置、校准、命令、时刻、运行 ID、区间和原始哈希 |
| `reference.json` | 参考人冻结的基线，运行前独立传递其摘要 |
| `player.exe` | 被测 AudioPlayer.exe 的原样副本，工具只读其摘要 |
| `candidate.pcm`、`candidate.log` | 实际候选输出与原始日志，必须注明实际模式、格式、有效位、通道、设备、版本、配置、时间线、掉帧和回退 |
| `capture.json` | 候选人记录的输入身份、执行路径与格式 |

下面是两份清单的字段示例。占位符需要替换为真实值，示例没有验收效力。JSON 采用无 BOM 的 UTF-8，大小写、类型和字段严格匹配，不接收重复、遗漏或未定义字段。每份清单上限 64 KiB。用 `(Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash` 获取原始文件摘要。

`reference.json`

```json
{
  "CaseId": "R48-01-feed",
  "Profile": "RendererFeed",
  "CarrierHz": 48000,
  "CarrierBits": 24,
  "OutputHz": 96000,
  "Frames": 2880000,
  "ReferenceProducer": "<独立解码器、版本、配置和校准记录编号>",
  "SourceSha256": "<source.bin>",
  "PcmSha256": "<reference.pcm>",
  "FirstLogSha256": "<first.log>",
  "RepeatLogSha256": "<repeat.log>"
}
```

`capture.json`

```json
{
  "CaseId": "R48-01-feed",
  "Profile": "RendererFeed",
  "OutputHz": 96000,
  "Channels": 2,
  "Format": "s24in32le",
  "SourceSha256": "<source.bin>",
  "PlayerSha256": "<player.exe>",
  "LogSha256": "<candidate.log>",
  "Tap": "Endpoint",
  "OutputMode": "WasapiExclusiveEvent"
}
```

- `CarrierHz` 限 44100 或 48000，`CarrierBits` 限 16 或 24。`Plain` 和 `Carrier` 倍率为 1，`Core` 和 `RendererFeed` 为 2，`Render2` 为 4，`Render4` 为 8。`Frames` 是输出端有效立体声帧数。工具当前不覆盖其他采样率、声道数或更高精度参考。
- `Format` 支持 `s16le`（提升 8 位）、`s24le`、`s24in32le`（高 24 位有效，最低字节必须为零）、`f32le` 和 `f64le`（必须精确落在有符号 24 位网格）。不得将 24 位内容降到 16 位。测试 16 位仅用于原生 16 位源的载体或普通路径。浮点出口若有额外精度，另建相同精度的参考和比对器，不能四舍五入让本工具通过。
- `Tap` 分为 DSP 前的 `PreDsp`、设备提交前的 `Endpoint` 以及独立数字链路采集的 `Wire`。前两者不覆盖驱动和物理链路。每个采样点单独建包。缺少完整边界信息时不升级证据级别。
- [AP_DUMP](../../External/AudioPlayer/Diagnostics/BufferDump.cs) 默认约 64 MiB，包含设备块，文件写入失败可能静默跳过。当前 [ASIO](../../External/AudioPlayer/Interop/AsioHost.cs#L739) 只写首声道，[WASAPI](../../External/AudioPlayer/Interop/WasapiOutput.cs#L626) 位于提交前。不得把单声道复制成左右声道。后续需要双声道探针、绝对帧序号和有效区间、缓冲代次、溢出计数及原始格式说明。使用预分配队列交给后台写盘，溢出整次作废。不得将同步转储场次用于延迟或分配结论。

```powershell
$caseDir = 'E:\MqaEvidence\R48-01-feed'
$pin = Read-Host '输入独立冻结的 reference.json SHA-256'
dotnet $tool compare $caseDir $pin
if ($LASTEXITCODE -ne 0) { throw "证据不完整或 PCM 不匹配" }
```

`PCM_MATCH` 仅表示给定材料在声明区间通过数据校验。失败样本报告差异样本数、首个错误帧（从 0 起）、声道（0 左、1 右）和最大绝对误差（24 位 LSB）。没有任何自动对齐、比例调整和容差。一个最低位的差异也会失败。


## 实验版 Core PCM 实机探针

此节使用单独的 [AudioPlayerSmokeTest](../AudioPlayerSmokeTest/MqaCoreProbe.cs) 启动实验版 NativeAOT 播放器。`EnableExperimentalMqaCore=true` 只用于编译指定文件、指定端点和采集的测试入口。正式发布不读取这些探针环境变量，日常播放请使用设置中的软件 Core 开关。探针要求明确指定 WASAPI 独占端点，只验证普通 Core PCM。下节的 Carrier 和 RendererFeed 需要另外的硬件与证据。

### 公开测试曲

[2L 测试台说明](https://www.2l.no/hires/documentation/2L-MQA_Comparisons.pdf)介绍了这些试听文件。2026-12-14 可从测试台历史存档取得 [Romance](https://web.archive.org/web/20220929045813id_/http://www.lindberg.no/hires/mqa-2018/2L-125_04_stereo.mqa.flac) 和 [North Country II](https://web.archive.org/web/20200822061900id_/http://www.lindberg.no/hires/mqa-2018/2L-048_14_stereo.mqa.flac)。只在获准的本地测试中使用。不要提交或再分发原曲、解码文件和采集内容。下载失败或摘要不匹配时停止，不要用同名文件替代。

以下命令使用第 1 节的独立目录和工具。另需可用的 FFmpeg 命令行和 NativeAOT 构建环境。使用商业库内部重建采样点的历史摘要校验本次生成的完整参考 WAV。仅凭候选自身摘要不能确认独立性。

```powershell
$report = Get-Content -Raw _tools/MqaVerification/FiioResults.json | ConvertFrom-Json
$sample = $report.cases[0]
$flac = Join-Path $work 'Romance.flac'
$wav = Join-Path $work 'carrier.wav'
$core = Join-Path $work 'Core.wav'
Invoke-WebRequest -Uri $sample.archived_demo -OutFile $flac -ErrorAction Stop
if ((Get-FileHash $flac).Hash -ne $sample.source.sha256) { throw '源文件摘要不符' }
ffmpeg -v error -n -i $flac -map 0:a:0 -c:a pcm_s24le $wav
if ($LASTEXITCODE) { throw 'FLAC 读取失败' }
$result = dotnet $tool unfold $wav $core | ConvertFrom-Json
$pin = $sample.comparison.Core.ReferencePcm24Sha256
if ($LASTEXITCODE -or $result.Pcm24Sha256 -ne $pin -or $result.OutputCrcChecks -ne 1052 -or $result.OutputCrcFailures -ne 0) { throw 'Core 不匹配' }

dotnet publish External/AudioPlayer/AudioPlayer.csproj -c Release -r win-x64 -p:Platform=x64 -p:EnableExperimentalMqaCore=true --artifacts-path "$work\engine" -o "$work\player"
if ($LASTEXITCODE) { throw '实验版构建失败' }
Copy-Item Libraries/FFmpeg/x64/*.dll -Destination "$work\player" -ErrorAction Stop
dotnet build _tools/AudioPlayerSmokeTest/AudioPlayerSmokeTest.csproj -c Release --artifacts-path "$work\smoke"
if ($LASTEXITCODE) { throw '探针构建失败' }
$player = "$work\player\AudioPlayer.exe"
$probe = "$work\smoke\bin\AudioPlayerSmokeTest\release\AudioPlayerSmokeTest.exe"
Get-FileHash $player, $probe
& $probe $player $flac --list-output-devices
```

### 仅在物理隔离后播放

**先拔下耳机，断开音箱和功放或在下游硬件静音。** 探针使用数字单位增益，禁用 DSP 和淡化。核实上一步 WASAPI 列表中的完整设备名称和端点 ID。每轮使用新目录。参数 `--isolated-unity` 表示操作人已确认物理隔离，不能自动判断接线或实际声压。

```powershell
$endpoint = Read-Host '指定 WASAPI 输出端点完整 ID'
$name = Read-Host '指定同一端点完整名称'
& $probe --mqa-core $player $flac WasapiExclusiveEvent $endpoint $core $pin "$work\event" $sample.source.sha256 $name --isolated-unity
if ($LASTEXITCODE) { throw '独占 Event 验证失败' }
```

将模式改为 `WasapiExclusivePush` 并更换目录可单测 Push。探针先核实源文件、无头 PCM24 参考摘要和新目录。子进程通过 `AP_MQA_CORE_FILE`、`AP_MQA_CORE_ENDPOINT` 与 `AP_MQA_CAPTURE_DIR` 锁定输入、端点和随机采集子目录。两条管道实例一致、实验版创建本轮 `capability.txt`、枚举的端点与名称均匹配后才能发播放命令。普通版、名称不符、端点缺失、源摘要错误均已验证拒绝。探针先发送设备和 DSP 设置，再发送同一路径的 SetMusicUrl 和 Play。长曲约 3 秒后停止，短曲等待自然结束。输出设备、模式、采样率和代次必须一致。

采集点为 PCM 环实际读出的 DSP 前双声道数据和交给 WASAPI 的原始字节。排除启动与尾部无效填充，只有 `ReleaseBuffer` 成功才计入帧数。输出释放后写入 `decode.pcm`、`endpoint.pcm` 和 `capture.txt`。探针按实际帧数从参考文件首帧开始核对，逐样本验证两个采样点，拒绝欠载、帧数不足、低位变化和格式不符。`PREFIX_MATCH` 表示本次提交片段与参考一致，不能证明 USB 线上数据、模拟输出、DAC 的 MQA 角色或真实性。实际提交可能比进度计时多一个或多个缓冲块。

### 2026-12-14 现场结果（接入正式播放前的独立实验构建）

Windows x64，FiiO KA13 USB，驱动 5.74.2.15341。按[厂商对照表](https://www.fiio.com/ka13_comparisons)仅作普通 PCM 设备。实验版 AudioPlayer.exe SHA-256 为 `CE1469F2F77E93AD55E35280FB3356C115B3DFA8BC030122A48DCF08BC01AAC1`。下表均为双声道有效 24 位、高位对齐于 32 位容器。两个采样点均无差异，未记录欠载。

| 载体 | Core | 独占 Event 有效帧 | 独占 Push 有效帧 |
|---|---|---:|---:|
| Romance，44.1 kHz 真实 FLAC | 88.2 kHz | 267,786 | 275,500 |
| carrierB.wav，48 kHz 合成 | 96 kHz | 40,960 | 40,960 |

Romance 全曲离线通过 1,052 次 CRC，比对了设备提交前缀。B 在两种模式下均自然结束，全长匹配 [CoreSelfTest 的固定摘要](CoreSelfTest.cs)，没有可比对的输出 CRC。真实 48 kHz 录音 North Country II（`cases[3]`）与历史源摘要相同，离线展开再次因校验失败被拒绝，未送设备。仍缺全部 CRC 通过的真实 48 kHz 阳性样本。


## 异机 DAC 验收

**仅在独立测试机现场执行。** 原开发机没有兼容 DAC。现场使用可操作桌面的 Windows x64 测试机、实际 USB 输入、指定驱动和新发布的程序。本工具只复核采集完的文件，不会远程控制或启动任何设备，也不把模拟文件当实机结论。

### 选择两种已证实的设备角色

| 路径 | 推荐现场设备与可观察量 | 参考 A 与候选 B | 普通负对照 N |
|---|---|---|---|
| Carrier | [iFi ZEN DAC V2 手册](https://downloads.ifi-audio.com/wp-content/uploads/2021/04/ZEN-DAC-V2-Manual_Ver1.0-1-1.pdf) 与[完整解码能力说明](https://downloads.ifi-audio.com/wp-content/uploads/2021/04/iFi_ZENDAC_V2_Lowdown.pdf)。核对具体固件。绿为 MQA，蓝为 MQA Studio，品红的 [OFS](https://downloads.ifi-audio.com/faqs/ofs-shows-instead-of-mqa/) 不算原始直通成功 | A 按 Roon 的 Decoder and Renderer 配置原始直通，B 选 Carrier。均按载体 44.1 或 48 kHz 送入 | 同率、同有效位普通 PCM，不能保持 MQA 或 Studio |
| RendererFeed | [AudioQuest DragonFly Cobalt 的指示说明](https://www.audioquest.com/products/dragonfly-cobalt) 和[型号比较](https://www.audioquest.com/resource/1105/dragonfly-spec-sheet.pdf)。该型号紫色表示 MQA，浅蓝色仅表示 96 kHz，黄色仅表示 88.2 kHz | A 设 Roon 的 Renderer Only 加 Core，B 选 RendererFeed。均送 88.2 或 96 kHz 含信令输出 | 同率 24 位普通 PCM，无 Renderer 指示。另做未展开的原载体输入，记录不能自行完成首次展开的行为 |

以上示例对应 [Roon 设备设置](https://help.roonlabs.com/portal/en/kb/articles/audio-setup-basics)。先用参考端证明指定型号、固件和实际输入支持目标角色。允许等效设备，但必须附对应型号与固件说明、状态映射、端口及阳性对照。产品名包含 MQA、支持 384 kHz、能出声或面板上出现采样率都不能单独判通过。

### 现场步骤

1. 操作人使用另一台主机，记录实验编号、独立复核人、日期与时区、主机别名、Windows 版本、驱动、固件、USB 路径、DAC 型号与匿名设备编号。检查播放器、依赖、源文件、参考清单的摘要。只采集获准的内容，遮蔽个人信息。不要上传音源和私有日志。
2. **先拔下耳机，断开有源音箱及功放或将下游硬件静音。** 确认固定输出与模拟音量位置，禁止佩戴耳机测试直通。仅在确认安全后设置数字单位增益。关闭系统增强、空间音频、采样率转换、淡入淡出、响度、均衡、DSP、抖动、混音及变速。不要为了观察灯色调整系统主音量。完成后恢复原设置。
3. 对每个设备、输入、固件、驱动、输出模式、速率族单独建包。先以 WASAPI 独占 Event 跑两种速率，再分别覆盖 Push 与实际可用的厂商 ASIO。不存在该驱动记不适用，无法取得设备记未测。未测组合不得沿用其他结果。独占被抢、切到共享、设备重选或参考端状态错误均需终止该轮。
4. 完成第 3 节的校准与数字比对。两种角色各测 44.1 与 48 kHz 载体。实际输出只能从驱动、端点协商记录和独立采集相互核对。另测 Core 普通 PCM 与软件渲染，依靠独立数字参考判定，不能要求普通 PCM 触发 MQA 灯。
5. 单段连续录像必须同时看到实验编号、当前播放器和信号路径、DAC 灯或屏幕、切换动作。以画面时钟为统一时基，记录开始送有效帧、锁定目标状态、观察结束的时间。两次应用切换都显式停止、释放独占并重开，确认旧状态消失。不能用剪辑片段、静态截图或上一轮遗留灯色代替。
6. 固定顺序 **N0 → A1 → B1 → N1 → B2 → A2 → N2**。A 和 B 使用相同正样本和固定区间。N0 用参考端，N1 用候选端，N2 用参考端，三次使用同一个经过确认的普通负样本，保持目标输出率。N 段在旧状态清除后计时，监看至少 10 秒。A/B 每次从有效输入起 5 秒内锁定，相同指示持续至少 10 秒，期间掉锁或掉音次数为零。此为项目拟用验收阈值，非厂商规格。控制端也不达标时先判该轮无效并排查，不能为候选临时调宽阈值。
7. 在主矩阵外另录三组。第一组覆盖暂停恢复、跨组 seek、无缝和有间隔切歌。第二组在安全隔离下主动制造增益改动、截位与共享回退，验证保真模式拒绝或退出，不能继续显示直通。第三组覆盖拔插、独占占用和重试，确认没有自动改投其他扬声器或瞬间改变音量。测量并保留恢复耗时和错误原因。掉锁、失败与中止都保留证据，另开新编号复测。
8. 至少冷启动两轮，打乱不同素材的顺序。由第二人复算摘要、随机回查视频时间点、核对数字采集与状态映射，并记录未测项。不得把同一录像分成两轮。相同硬件输出只证明该组合的兼容性，不外推至全部 DAC。

### 异机记录约定

在同一 `compare` 目录增加四个文件。把实际输入、驱动和固件写清，`RunId` 采用无逗号的唯一编号。示例字段均为占位，不能据此生成设备结论。

```json
{
  "CaseId": "R48-01-feed",
  "HostAlias": "<外部主机别名和 OS 版本>",
  "Model": "<DAC 具体型号>",
  "Firmware": "<固件>",
  "Driver": "<驱动及版本>",
  "Input": "<端口及 USB 路径>",
  "RunId": "<实验编号>",
  "Operator": "<操作人代号>",
  "CaptureSha256": "<capture.json>",
  "CandidatePcmSha256": "<candidate.pcm>",
  "NegativeSourceSha256": "<negative.bin>",
  "VideoSha256": "<continuous.mp4>",
  "TrialsSha256": "<trials.csv>"
}
```

- `bench.json` 采用上述字段。`negative.bin` 是负对照曲目原样副本。`continuous.mp4` 是原始连续录像。另存每次实际协商记录和实验日志，连同主包一起签收。
- `trials.csv` 采用无 BOM 的 UTF-8、无引号、无空行，最多 64 KiB。首行严格如下，之后依顺序恰好 7 行。原始失败记录也按真实情况填写，不能为通过检查修改观测。

```csv
RunId,Trial,StartMs,EndMs,OutputHz,Indication,LockMs,Dropouts
```

时间为录像起点以来的非负整数毫秒，`EndMs` 为该段结束。输出率为实际送入 DAC 的速率，不能填母带标称率。N 的 `Indication` 填 `PCM`，`LockMs` 填 0。Carrier 阳性填 `MQA` 或 `Studio`，RendererFeed 阳性填 `Renderer`，A1 的状态须与另三次一致。`LockMs` 取锁定时刻减开始时刻。`Dropouts` 记录观察期间的失锁或掉音次数。阳性不锁填 `Unlocked` 并记录经过时间，工具会拒绝。时钟交叉、少行、多行或不受支持的状态均不接受。

```powershell
dotnet $tool bench $caseDir $pin
if ($LASTEXITCODE -ne 3) { throw "该轮不具备人工复核条件，请保留原始记录" }
```

| 退出码 | 含义 |
|---|---|
| 0 | selftest、vectors、unfold、fiio-tables、compare-fiio 或 compare 在各自范围内通过，具体看 JSON 的 Status |
| 1 | 缺失、摘要或参数不符、样本不同、时间或状态记录异常等。依据失败原因分别记录失败或无效 |
| 2 | 命令用法错误 |
| 3 | AWAITING_REVIEW。仅通过数字数据与异机材料的一致性检查，不能自动计入硬件通过 |

`bench` 只接收 Carrier 或 RendererFeed、独占或 ASIO、Endpoint 或 Wire 以及至少 10 秒的数字比对。它检查摘要、时序、速率、锁定和负对照，**不会解析录像、证明采集发生在指定机器上、验证设备型号或验证数字签名**。即使整套材料由同一人伪造且完全自洽，也不能自动判实机通过。缺少独立数字参考时仍可记录现场观察，标为“互操作性观察，数字证据不足”，不能补造基准。

### 人工判定单

| 字段 | 填写内容 |
|---|---|
| CaseId / RunId / 构建 | 参考 pin、候选和验证工具 SHA-256、完整证据包签名、交接渠道 |
| 独立性 | 参考生成者、操作人、复核人、校准回读、持有材料的权限、受控归档位置 |
| 信号路径 | 构建和设备对应、固件/驱动/输入、实际输出模式、有效位与布局、双声道捕获点、采样区间、无回退证据 |
| 人工复核 | 7 段时间码、状态与原始灯色、失锁/掉音、首次锁定与恢复耗时、跨轮一致性、另录的异常场景 |
| 结论与边界 | 每个角色和组合分别填写通过 / 失败 / 无效 / 未测，列明复现条件、受限能力、复核人签名和日期 |

## 本次离线结果

2026-12-14，Windows x64、.NET SDK 11.0.101 独立 Release 复测，自检覆盖 5 种 PCM 表示、33 次分块展开与 34 个拒绝用例。原开发机另用 SDK 11.0.100 完成以下向量和命令行验证。固定向量 8 份的 SHA-256 一致，6 个阶段复算一致。另外使用独立生成的 44.1 kHz 合成文件运行命令行，验证正常比对、硬件材料只到待复核、末帧右声道 1 LSB 改动、截断和向量篡改。所有临时材料仅用于工具自检，未作为设备证据保留。

修复尾部前做了 20 组端到端逐样本比对，包括上述三组、不同载体类别和尺度、两种核及多次重同步。共输入 6,443,008 帧，输出 12,885,904 帧，左右合计 25,771,808 个样本与同源 C 参考一致。两条超过一分钟的序列分别把 S、L 的母带重复 360、330 次，沿用各自编码参数并追加 `--bit 4 --resync 2`（S）或 `--resync 2`（L），输出 5,898,240 和 5,406,704 帧。20 组均无输出 CRC 期望值比对记录。另一条混入 512 帧原速输出的用例被拒绝，未留下半成品。已有文件未被覆盖。

最新版本改用 FiiO 实测的长核排空规则。五首真实 FLAC 的 179,829,624 个声道样本在商业库内部重建位置完全一致，四首通过全部输出 CRC，一首末块失败。JNI 返回有差异。详情见[商业对照记录](FiioResults.json)。以上商业库摘要和上文的 KA13 提交结果均为历史对照，不能直接认定新版播放器已通过整机验证。
