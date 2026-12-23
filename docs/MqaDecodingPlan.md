# AudioPlayer 的 MQA 解码与验证方案

2026-12-14 · 软件 Core 接入与验证 · 仓库基线 `9e0d2cf5119d36f51e613a53e1075140f1832795`

**当前范围**　FFmpeg 负责容器和无损音频解码，纯 C# 完成首次展开。普通发布包含默认关闭的软件 Core。硬件直通、外部 Renderer、软件渲染和真实性验证分别验收。

**交付边界**　本文给出设计和验收条件。[离线验证工具与异机实验步骤](../_tools/MqaVerification/README.md) 已可执行。WinUI 与播放器共用[控制包识别](../External/AudioPlayer/Decode/MqaProbe.cs)。现已接入[播放前的音源徽标](#播放前识别与实际输出)和[软件 Core](#当前播放器的软件-core)。上一轮独立实验构建曾在 FiiO KA13 上验证普通 PCM 提交，尚无 MQA 硬件角色或认证结论。第 4.4、4.5 节记录离线首次展开、FiiO 系数与商业库模拟输出。

## 换机续接

在测试机的仓库根目录依次运行 `git fetch origin`、`git switch MQA`、`git pull --ff-only origin MQA`。用 `git rev-parse HEAD` 记录本次测试提交。首次展开与 FiiO 对照工具的原始提交是 `3e7cadd3`。页首的仓库基线是开发起点。主程序、`Player/AudioPlayer.exe` 与同名 `.hash` 要一起更新，当前管道协议为 v6、DSP 状态为 v12。

**先复核离线结果**　按[构建与自检](../_tools/MqaVerification/README.md#1-构建与自检)运行 `selftest`，预期为 5 种格式、33 次分块回归、34 个拒绝用例。仓库包含工具、三份合成载体、[五首录音的存档地址及校验摘要](../_tools/MqaVerification/FiioResults.json)。真实 FLAC、FiiO APK 和采集 PCM 需要在仓库外另备。只做设备测试时无需 APK 或 Python。模拟 FiiO 时再按[商业库复现说明](../_tools/MqaVerification/README.md#fiio-商业库对照)操作。

**已确认的边界**　[第 4.5 节](#45-fiio-arm64-商业库离线比对)的 179,829,624 个声道样本在 Core 重建位置逐位一致。五首的 JNI 返回均有差异。四首通过全部输出 CRC，唯一的 48 kHz 载体《North Country II》末块两边都失败，保留为拒绝用例。《Romance》已覆盖 44.1 kHz 路径，待补全部 CRC 通过的 48 kHz 真实载体。

### 播放前识别与实际输出

- **音质徽标**　曲目列表、播放栏和播放详情统一显示“MQA”。[TrackBadges](../View/Controls/TrackBadges.xaml.cs) 随行加载或换项订阅[后台检测](../Services/MqaBadgeService.cs)，离开时解除订阅。已入库的旧曲目无需重扫。文件识别独立于播放会话，停止或切歌不会抹掉已确认的文件标记。
- **检测范围**　[WinUI 文件探测](../AudioConverters/MqaFileProbe.cs) 只读本地非 CUE 双声道 44.1/48 kHz、16/24 位 FLAC 和 PCM WAV 的前缀。文件名和 MQA 标签不足以点亮徽标，必须检出有效控制包。探测最多覆盖前 2 秒音频，读取上限 8 MiB（含封面等元数据），逐包循环上限 512 次，时间预算 3 秒，在读取和解码间检查。晚同步、超大封面或慢盘可能导致播放前未识别。未加载的曲目不做全库预读。
- **复用结果**　[MqaBadgeCache](../Services/MqaBadgeCache.cs) 在应用的 `LocalCacheFolder/MqaBadges.bin` 保存最近写入的至多 4096 个路径的阳性和阴性记录，不写曲库。键为路径 SHA-256 前 128 位，不存明文路径。重启后首次需要徽标时后台加载，核对文件长度、UTC 创建及修改时间，匹配即可免解码复用。替换文件但保留全部这些属性时可能沿用旧徽标。校验摘要或版本不符时丢弃缓存，修改探测规则时应递增 `MqaBadgeCache.Version`。取消、读错或超出资源预算不写成阴性，重新加载可重试。队列空闲后合并写入，正常退出等待最后一次原子替换。缓存不可写时仍可显示，退出后可删除此文件强制重建。
- **实际输出**　音源徽标不代表已展开。播放进程仍自行验证载体，按当前播放编号在[实际输出区](../Utils/OutputDeviceText.cs)区分普通 PCM、例如“MQA 44.1 kHz → Core 展开 88.2 kHz”的处理流程和展开失败。设备协商格式另列，共享模式可继续重采样。16 位文件可以被识别，当前软件 Core 仅处理 24 位载体。

`MusicMetadataRegression --mqa` 在隔离目录模拟重启、同名替换、版本变化、损坏与不可写缓存、滚动撤销、并发订阅和退出收尾。`HomeUiRegression --local-controls` 验证实际控件绑定与输出文案，`PlaybackSwitchRegression --test-mqa` 验证载体控制包。

### 当前播放器的软件 Core

**使用方式**　在“设置 → 常规 → 输出设置”打开“MQA Core 软件展开（实验性）”。默认关闭，新老用户一致。下次打开曲目生效，切换不会中断当前播放。无需 MQA 硬件。控制包识别仍用于音源徽标，展开成功后才报告 Core 采样率，实际设备格式由输出设置和设备协商决定。

**输入与状态**　仅对本地固定盘或可移动盘上使用绝对路径、可定位、非 CUE 的 24 位双声道 FLAC 或 PCM S24LE WAV 尝试展开。44.1 kHz 载体展开到 88.2 kHz，48 kHz 展开到 96 kHz。16 位、远程、UNC、映射网络盘、盘型未知、其他速率和布局继续按原有路径播放。文件名、标签和标称母带采样率均不会单独触发展开。开关关闭时播放进程不做 Core 预读。WinUI 的徽标检测独立于此开关。

- [PcmDecoder](../External/AudioPlayer/Decode/PcmDecoder.MqaCore.cs) 在播放进程打开会话时读取原率整数帧，沿用 [MqaProbe](../External/AudioPlayer/Decode/MqaProbe.cs) 的有效控制包校验。上限为前 2 秒载体、256 个 FFmpeg 帧引用或 250 毫秒探测预算，以先到者为准。耗时在包操作之间检查，单次原生读取可能超过预算。晚同步、慢盘或过多小包可能漏检。普通路径完整回放已读帧，包括最后一帧超出探测窗口的部分。探测期可恢复的坏包交回普通解码处理。
- 命中后，[纯 C# 流式解码器](../External/AudioPlayer/Decode/MqaCore/MqaCoreStream.cs) 接收 FFmpeg 的左对齐 24 位样本，先展开，再按需重采样和调整布局，随后沿用变速、DSP、音量及共享或独占 PCM 输出。跳过频谱增强、基于载体的响度扫描和跨曲拼接。切换开关取消旧预载。重建设备时保留已选择的路径。长核最后 16 帧保留原始重建值参与 CRC 校验，写入 PCM24 前做饱和处理。
- 定位沿用同一解码器的预测器和 CRC 状态，向前只处理尚未解码的部分。直出时小缓冲读取和块内回退直接使用最近一次展开的输出块（容量上限 4,096 帧），下次展开后失效。重采样时按转换器已输出帧数续读，预卷也经过滤波。目标早于可用位置时从文件开头重建状态，复用 32 KiB 输出缓冲。首次远跳和大幅回退仍可能较慢，新定位和关闭可以打断预卷。
- 展开中遇到不支持的片段、失步或校验错误会停止并报告失败，禁止回退至原载体或按自然结束切歌。失败后可关闭开关再打开该曲。未做全曲预检，末块错误前的音频可能已经播出。有效控制包及 CRC 均不能证明密码学真实性。
- `AudioPreferences.MqaCoreEnabled` 经管道同步。启动恢复使用 `SetAudioOccurrence` 只预备曲目和编号。按播放编号区分音源识别、实际展开采样率和失败，避免切歌时使用上一曲的状态。没有新增曲库字段。普通构建忽略 `AP_MQA_*`，`EnableExperimentalMqaCore=true` 仅为独立实验启用指定文件、固定端点和采集能力。

**本轮无声验证**　Windows x64、.NET SDK 11.0.101，Release。本轮已同步的 `Player/AudioPlayer.exe` SHA-256 为 `BDF344FEEE27DD192D4829445A0E9D53681C6B0AB7B1BBD692AB1046A632C672`，源码输入摘要为 `96a91c95171062549f2f3657eb8a2fb052950d138bdaae5aa08ec8b74cd06c53`。使用独立临时目录编译，下例不启动设备。真实文件需另备，按[存档清单](../_tools/MqaVerification/FiioResults.json)核对摘要。需要验证跨进程用例时直接运行生成的 EXE。

```powershell
$work = Join-Path ([IO.Path]::GetTempPath()) ("CoreRegression-" + [guid]::NewGuid().ToString("N"))
dotnet build _tools/PlaybackSwitchRegression -c Release -p:Platform=x64 --artifacts-path "$work/tests"
if ($LASTEXITCODE -ne 0) { throw "回归构建失败" }
$test = Join-Path $work 'tests/bin/PlaybackSwitchRegression/release/PlaybackSwitchRegression.exe'
& $test --test-mqa
if ($LASTEXITCODE -ne 0) { throw "Core 回归失败" }
```

[回归](../_tools/PlaybackSwitchRegression/MqaCoreTests.cs)共通过 20 组，含 5 个可选用例。另通过 CUE 10 组、管道 14 组、PCM DSP 28 组、DSP 通知 4 组、过渡实时回归 1 组。整曲与 CUE 交接都沿用预载请求的编号，本轮修正了整曲交接仍断言编号为零的旧测试，保持生产行为不变。

| 输入 | 本轮结果 |
|---|---|
| S、L、B 合成载体 | 自动命中，分块解码和多次定位切片与固定摘要及连续基线一致。另测长核尾帧双向过载（WAV、FLAC）及直出和重采样时的预卷中断与改目标。强制 48 kHz 的 1、2、6 声道和固定 176.4 kHz 通过。另核对四分之一软件增益、DoP、Native DSD 和 Atmos 路由 |
| 普通、伪标签、错率、单声道、16 位、损坏控制包 | 保留普通输出。普通 24 位 FLAC 尾附 64 个垃圾字节，开关两种状态都读出 11,025 帧，回到起点重播一致。可选 `AP_TEST_TINY_FLAC` 采用 1,800 个 64 帧包的 48 kHz 双声道 24 位 FLAC，跨探测上限后无丢帧或重复 |
| `AP_TEST_ROMANCE` 指向清单第 1 首 | 关闭时保留 44.1 kHz、4,311,216 帧，PCM MD5 为 `2F9D61F47ACF1A7A501ECD7DCFBFD132`。开启后 88.2 kHz、8,622,432 帧，1,052 次输出 CRC 通过，完整 PCM24 摘要与下文一致。另测共享强制 48 kHz、定位中改目标与退出 |
| `AP_TEST_NORTH_COUNTRY` 指向清单第 4 首 | 真实 Session 解码线程在末块失败，后续读清零。模拟输出下看门狗停止播放，经真实状态管道收到一次停止和对应编号的 Failed，未收到 PlayEnded。另测暂停、恢复、重新编号和关闭后重试 |

本轮没有启动有声播放。上一轮 KA13 的测量限于当时的实验构建。当前软件路径仍待 G4 新版设备全链路验证，G5 对应的两种 MQA 硬件角色均未测，G6 授权和认证条件未满足。未提供 Carrier、RendererFeed 或软件 Renderer。

### 原开发机与上一轮实验记录

**上一基线**　本次换机从 `210c5e15` 继续。下列历史摘要不能代表本轮软件 Core。上一轮探针和普通版的记录见[实验播放器与 KA13](#2026-12-14-实验播放器与-ka13)。

**原开发机识别版回归**　独立目录的 Release/x64 剪裁和 ReadyToRun 发布成功，随包 AudioPlayer.exe 与仓库文件 SHA-256 均为 `B653B402E545403458EE76E49586EF7527B82B086A11ACE06BF45DF2A61B7B41`。加载新发布的 `Sincerus.dll` 复核 `Music.IsMqa` 通知、去重与复位，并检查 ViewModel 与 TrackBadges 成员仍保留。另用 `PlaybackSwitchRegression --test-mqa` 通过五组识别用例，`HomeUiRegression --local-controls` 验证 MQA 徽标无提示、清除后恢复普通徽标和提示。界面回归使用独立宿主，未在此机播放真实音频。

**到达 DAC 测试机后**　先记录具体型号、固件、驱动、输入端口和厂商说明。按照[异机 DAC 验收](../_tools/MqaVerification/README.md#异机-dac-验收)隔离监听设备，用已知可用的参考播放器做普通 PCM 负对照和 MQA 正对照，再决定被测路径。

| 已核实的设备能力 | 新会话优先做的工作 |
|---|---|
| 完整 MQA 解码 | 用未经展开的 FLAC 建立参考。先核对独占输出的原率和双声道有效位，再验证 Carrier。当前播放器没有专用直通开关。验证载体时应关闭软件 Core。 |
| 仅 MQA Renderer | 先取得带信令的独立阳性参考。当前 `unfold` 导出的普通 PCM 不生成 Renderer 信令。待实现 RendererFeed 后再做候选比对。 |
| 普通 PCM 或角色未知 | 可做 PCM 格式、采样率、声道与采集校准。先保留角色未确认的记录，不能据此判断 MQA 解码成功或失败。 |

**留给下一次复核**　现有 `AP_DUMP` 有长度限制，ASIO 路径只采首声道。按[双声道证据包要求](../_tools/MqaVerification/README.md#3-冻结参考与比对-pcm)补齐可核对边界的双声道采集，参考和候选分别保留原始日志。先运行 `compare`，再用 `bench` 检查设备材料。退出码 3 表示等待人工复核。若只有面板和录像，记录为互操作性观察。将脱敏后的测试条件、结果与未测项补入本文，原始证据留在仓库外。

### 2026-12-14 实验播放器与 KA13

**历史构建范围**　上一轮只有独立实验构建才包含软件展开。本文下方的命令仍用于生成探针，现有普通发布已包含算法，工具侧允许查看失败块的诊断入口不编入播放器。上一轮从空目录完成 Release/x64 剪裁及 ReadyToRun 发布，随包普通版与 `Player/AudioPlayer.exe` 的 SHA-256 均为 `23BBA6B59B216600059C9E9B491A38C3B7C3F2C6B816C6065310FE26FCAFCD74`。加载新发布的 `Sincerus.dll` 复核了 `IsMqa` 去重和复位，`ApplyMqaState` 与 `TrackBadges.QualityBadge` 均保留。

以下命令从仓库根目录运行，使用已安装 .NET 11 和 C++ 工具链的 Windows x64 主机。

```powershell
$work = Join-Path ([IO.Path]::GetTempPath()) ("CorePlayer-" + [guid]::NewGuid().ToString("N"))
dotnet publish External/AudioPlayer/AudioPlayer.csproj -c Release -r win-x64 -p:Platform=x64 -p:EnableExperimentalMqaCore=true --artifacts-path "$work/aot" -o "$work/player"
if ($LASTEXITCODE -ne 0) { throw "实验发布失败" }
Copy-Item Libraries/FFmpeg/x64/*.dll -Destination "$work/player"
dotnet build _tools/PlaybackSwitchRegression -c Release -p:Platform=x64 -p:EnableExperimentalMqaCore=true --artifacts-path "$work/tests"
if ($LASTEXITCODE -ne 0) { throw "回归构建失败" }
dotnet "$work/tests/bin/PlaybackSwitchRegression/release/PlaybackSwitchRegression.dll" --test-mqa
```

**播放边界**　实验进程只为 `AP_MQA_CORE_FILE` 指定的本地完整路径选择 Core，要求 `AP_MQA_CORE_ENDPOINT` 与 IPC 指定的 WASAPI 独占设备 ID 和实际打开的 ID 都相同。只接受可定位、双声道、24 位 FLAC 或 PCM S24LE WAV，44.1 或 48 kHz。强制共享、CUE、变速、增强、重采样和丢失端点都拒绝。暂停保留会话，向前定位沿用解码状态，回退超出当前输出块时从零重放预测器，新定位或退出可打断预卷。禁用该曲的无缝预载、跨曲输出复用和原载体响度扫描，保留普通 PCM 增益。支持这一小部分输入无需硬件 MQA 解码。

**采集边界**　[SmokeTest 探针](../_tools/AudioPlayerSmokeTest/MqaCoreProbe.cs) 为单次子进程设置上述变量和空的 `AP_MQA_CAPTURE_DIR`。采集时拒绝其他文件和流式入口。复测前必须先隔离监听设备，确认具体设备和安全音量，再使用 `--mqa-core` 与 `--isolated-unity`。该探针设置数字单位增益，关闭淡化、DSP 和重采样，核对源文件及完整展开 PCM 的预置摘要和输出代次。不得用待验证的临时结果自行填充参考摘要。

[采集实现](../External/AudioPlayer/Diagnostics/MqaCapture.cs) 在开始渲染前预分配最多 12 秒双声道缓冲。第一处读取环中 DSP 前的有效 PCM24，第二处记录 WASAPI 提交前的实际格式，只有 `ReleaseBuffer` 成功才计入。渲染线程退出后写入 `decode.pcm`、`endpoint.pcm` 与 `capture.txt`，不含起停补零。若有效块之后有补零，随后又送入有效帧，则记为欠载。原始采集含音频内容，留在隔离实验目录，复核后清理。未做独立 USB 线路回读。

**上一轮无声回归**　默认版 5 组、实验版连同选配项共 11 组通过。[用例](../_tools/PlaybackSwitchRegression/MqaCoreTests.cs) 比对 S/L/B 随机分块、全长 SHA-256、反复定位切片、EOF、错误与重试。路由用例给回归进程设置上述三个变量，文件为测试输出下 `MqaFixtures/carrierS.wav`，端点为测试标识，检查默认、错误端点、共享、流式和其他文件均被拒绝。两个可选变量 `AP_TEST_ROMANCE` 与 `AP_TEST_NORTH_COUNTRY` 取[存档清单](../_tools/MqaVerification/FiioResults.json)第 1、4 项的本地 FLAC 路径。

- [《Romance》公开样本](https://web.archive.org/web/20220929045813id_/http://www.lindberg.no/hires/mqa-2018/2L-125_04_stereo.mqa.flac)从 4,311,216 帧展开至 8,622,432 帧，1,052 次输出 CRC 比较通过。完整 PCM24 的 SHA-256 为 `7DEF1C997E3ECBDE7D0BDCDFD8D81FFB5979AE6B7BDDBF24E11149845EB902DF`。另测定位 95 秒后改至 120 毫秒、定位 97 秒时退出。
- [《North Country II》公开样本](https://web.archive.org/web/20200822061900id_/http://www.lindberg.no/hires/mqa-2018/2L-048_14_stereo.mqa.flac)在真实 Session 线程末块校验失败，后续渲染清零且不报正常 EOF。**流式播放无法事前排除末块错误**，此前的样本可能已播放。现场只使用已全长离线通过且有冻结摘要的输入，未将该反例送至 DAC。

**设备和实测**　Windows 11 Pro x64 26300.10251，.NET SDK 11.0.101。FiiO KA13 USB（VID 2972、PID 0062、REV 0015，固件版本未知），FiiO USB/KS 驱动 5.74.2.15341。[厂商参数](https://www.fiio.com/ka13_parameters)与[状态灯说明](https://www.fiio.com/ka13_comparisons)支持按普通 PCM DAC 评估。蓝、黄分别指示不高于和高于 48 kHz，不能据此判定 MQA 角色。WASAPI 双声道独占 100 ms 无声初始化，44.1、48、88.2、96 kHz × 24-in-32、32-in-32 × Event、Push 共 16 组均成功。四个速率的 packed 24 均返回 `0x88890008`。未测 ASIO。

实验 NativeAOT EXE 的 SHA-256 为 `CE1469F2F77E93AD55E35280FB3356C115B3DFA8BC030122A48DCF08BC01AAC1`。以下各段实际协商为双声道 24-in-32，两个采样点与冻结的对应区间逐样本一致，记录的欠载均为 0。摘要按交织 PCM24LE 计算。每轮按有效帧从零开始比较，程序调度会改变短测终止时刻。

| 输入与输出率 | 独占模式 | 设备缓冲帧 | 比较帧 | PCM24 SHA-256 |
|---|---|---:|---:|---|
| Romance 88.2 kHz | Event | 1,102 | 267,786 | `4557C41667564488FB220434FF4FCF1AE1D02B039E6D70BE0680B676A698655D` |
| Romance 88.2 kHz | Push | 8,816 | 275,500 | `1A07CBD38F8BE5E38849D5844FD3B276403585BCDA223E908EB1AA112B67BC72` |
| 合成 B 96 kHz | Event | 1,200 | 40,960 | `8C1EC0FF900600F99C0A8011AB635BD817D214F28EB2B4EF924B6612F9759254` |
| 合成 B 96 kHz | Push | 9,600 | 40,960 | 同上 |

上述短测只覆盖实验程序到 WASAPI 提交点。合成 B 没有输出 CRC 期望值，无法补齐 48 kHz 真实阳性。仍需完整曲目与更多真实录音、设备故障与切歌矩阵、独立数字取样、授权和真实性检查。Carrier、RendererFeed、软件 Renderer 和认证均未放行。

## 1. 先定义每个可验证的结果

| 路径 | 输入与目标 | 信号约束 | 证据 |
|---|---|---|---|
| 普通 PCM（Plain） | 未折叠的普通音频或用户关闭功能 | 保留原有播放策略 | 普通曲目行为回归。比位时使用单位增益、原率及无处理基线 |
| 原载体直通（Carrier） | 完整解码 DAC 接收原始 44.1 / 48 kHz 双声道 | 保留全部有效位、声道、次序、时间和原率 | 独立解出的原载体与实际提交样本一致，完整解码 DAC 正反对照 |
| 软件首次展开（Core） | 44.1 → 88.2 或 48 → 96 kHz | 在任何音量、变速、重采样或增强之前恢复编码内容。输出普通 PCM 后才允许 DSP | 比较同配置的独立 Core 输出。锁定信令是否存在 |
| 外部渲染（RendererFeed） | Core 2 倍率 PCM 加渲染信令，交给 Renderer DAC | 保留信令相关最低位，整段不再做 DSP | 含信令的独立参考、双声道输出与 Renderer 真机三者均满足条件 |
| 软件渲染（Render2 / Render4） | Core 之后按已支持的渲染参数再乘 2 / 4 | 对应载体的 4 / 8 倍，从 176.4 到 384 kHz。未声明或不支持的倍率不得猜测 | 需要同一滤波器、抖动状态与量化配置的独立数字参考。只有阶段向量时保留研究标记 |
| 真实性 | 验证流中签名与对应音频内容 | 标记、校验和、DAC 灯色与应用的密码学验证分开记录 | 需要可信授权接口或完整可核实的规则、信任根及正反签名样本 |

设备能播高采样率不足以确认其 MQA 角色。完整解码 DAC 的成功只能证明该链路的兼容性。它可以直接展开原始文件，完全不执行我们的 Core。Renderer 能识别信令也不能证明恢复的每个样本都正确。软件渲染会做插值和量化，没有依据宣称其逐位还原录音母带或等同于任一 DAC 的模拟滤波。

## 2. 约束与可调整的假设

| 硬约束 | 依据 |
|---|---|
| 原开发机只跑离线工具，硬件证据来自接入 DAC 的测试机 | 本次测试范围 |
| 不新增原生 MQA 库，不改变普通 PCM、DSD、Atmos 的默认行为 | 纯 C# 目标和现有 NativeAOT 进程边界 |
| 保真路径不得暗改音量、采样率、声道或有效精度 | 载体与渲染信令依赖低位，见[研究文档第 2、11 节](https://github.com/audioburro/mqa/blob/4b00b659d25b5679d334e3dce21f4c693636a8ee/docs/mqa-stage1-spec.md) |
| 没有可信签名验证不显示“已认证”或官方认证指示。禁止用常量、标签或虚构的认证结果生成信令 | [研究文档第 12 节和附录 C](https://github.com/audioburro/mqa/blob/4b00b659d25b5679d334e3dce21f4c693636a8ee/docs/mqa-stage1-spec.md) 明示缺失的认证算法 |
| UI、IPC、发布和本地化遵循 [AGENTS.md](../AGENTS.md) | 真实状态由播放进程确认，设置由 ViewModel 管理 |

| 设计假设 | 被证伪后的处理 |
|---|---|
| 首个可交付范围为本地、可定位、双声道、44.1/48 kHz 的 24 位 FLAC / 整数 WAV | 16 位 MQA-CD、CUE 分段、远程和其他容器分别建立样本组，通过后按能力放开。其余继续原 PCM 路径 |
| 现有 double 环可无损承载用 2²³ 归一化的 24 位整数 | 在每种输出布局验证往返。某后端若破坏有效位，停用该布局，评估专用整数环 |
| 两次相同配置的独立参考能产生确定输出 | 若存在随机抖动、非确定的信令或采集链变换，先隔离来源。没有稳定参照就保留“缺证”，不放宽最低位容差 |
| 可从可信产品的数字端或授权测试接口取得比对样本 | 只可观察状态、无法合法取得数字输出时，只报告互操作性。保持该解码级别实验性 |
| 能给外部 Renderer 传递语义正确的信令 | 无法区分未验证与已验证状态，或协议要求认证而未取得时，关闭此输出角色，保留 Core PCM 与由 DAC 自行判断的原载体路径 |

## 3. 生产接入与状态所有权

以下为完整目标架构，包含未实施的直通和渲染路径。当前范围与边界以[软件 Core](#当前播放器的软件-core)为准。

```text
本地 FLAC / WAV → FFmpeg AVFrame → 原率整数立体声 → 探测、重放探测前缀
  ├─ 普通 / 关闭 / 未确认 → 原有 swr 与 DSP
  ├─ 完整解码 DAC → 原始 PCM → 保真输出
  └─ 已确认且支持 → MQA Core
       ├─ 普通 PCM → 可选 DSP
       ├─ 渲染信令 → 保真输出 → 外部 Renderer
       └─ 软件 Renderer → 普通 PCM → 可选 DSP
```

### 3.1 把解码和输出协商分开

1. [PcmDecoder.Open](../External/AudioPlayer/Decode/PcmDecoder.cs#L133) 现按文件速率、增强和设置建立 swr。新增内部 `Prepare` 与 `ConfigureOutput` 两阶段。前者在解码工作线程中识别可用样本格式、提取带符号的左右样本与有效位，不经 swr。后者接收已确定的解码率、设备率与处理策略，在必要时配置 swr。普通音频保留快路径。
2. 在 [avcodec_receive_frame 与 swr_convert 之间](../External/AudioPlayer/Decode/PcmDecoder.cs#L223) 建立只读整数帧适配器。分别处理 packed / planar S16、S32，核实 FFmpeg 的有效位对齐与填充，24 位左对齐算术右移 8，16 位符号扩展后左移 8。未知格式、已缩放或已丢有效位的源不得强行转换。释放 AVFrame 前复制确实需要跨调用的数据。
3. 探测上限先设 2 秒载体帧并加入打开超时及取消。跟踪实际读入帧，最后一个 AVFrame 多出的部分也必须回放。缓存按需分块、由单会话持有，避免每首歌额外开文件。命中、超限或失败都从正确的源帧开始。首段无确认记录按普通 PCM 处理，不能在曲中突然改变输出率。对短曲和静音前缀统计漏检。首播延迟过高则缩小预算并使用已验证的后台扫描结果作提示。
4. 在 [PlaybackEngine](../External/AudioPlayer/Playback/PlaybackEngine.cs#L449) 形成不可变的路由计划，至少包含曲目标识、代次、原率、有效位、展开率、信令、允许的处理、输出设备与实际确认格式。先校验新路由再创建 [Session](../External/AudioPlayer/Playback/Session.cs#L166) 的环和时钟。参考 [Atmos 的设备固定与失败处理](../External/AudioPlayer/Playback/PlaybackEngine.Atmos.cs)，不在失败时改投其他端点。保持 `RenderKind.Pcm` 的物理传输，另设保真策略，避免误走 DoP 或 IEC 61937。
5. `PcmDecoder` 也有分析和其他调用方。新策略由播放会话显式传入，默认关闭，检查所有直接链接此源码的测试工程。普通分析缓存不可直接作为展开后的响度数据。保真会话取消响度扫描、增强、校正预备及不适用的 DSP 后台工作。

### 3.2 核心算法与可信边界

下列类均为拟新增文件，置于 `External/AudioPlayer/Mqa/`。算法基线使用[固定提交的研究说明](https://github.com/audioburro/mqa/blob/4b00b659d25b5679d334e3dce21f4c693636a8ee/docs/mqa-stage1-spec.md)，保留来源、许可和修订记录。每一步先写标量对照，使用明确的有符号算术右移、无符号逻辑右移和规定位置的 `unchecked` 回绕。长度、偏移、帧计数和缓冲区容量用 checked。SIMD 优化逐段比对后才能启用。

| 阶段 | 数据与状态 | 首先要写的回归 |
|---|---|---|
| MqaProbe / ControlReader | 标签仅作内部线索。按 24 位有符号载体两声道 XOR 的第 8–15 位并行查找同步，校验帧长、校验和、datasync、载体率、位置和后续控制包的一致性。原始率未知须保留未知 | 无标签真样本、伪标签、同步字偶合、反相或交换声道、截断、错误率码、位平面切换。单个同步字不授予展开资格 |
| CarrierBuffer / PacketReader | 按 32 输入帧推进，维护 832 帧双声道环、控制前视 480 帧、载体数字的相对窗口与受限消息 FIFO。读写游标独立，参数在指定帧生效 | 不同帧块分割、跨环、跨包、消息过长、EOF 残组、起点非整组 |
| Descrambler / Conditioner | 低字节按双通道发生器解扰、按位置重建状态。按控制记录处理截位、校正、载体细化和复位，区分 16 位 MQA-CD | 固定种子、再播种边界、随机位置复位、两通道状态、中途刷新。未验证的校正模式返回 Unsupported |
| ResidualDecoder | 解消息及增益参数，逐声道维护算术解码区间、概率、P/Q 预测器与载体数字 FIFO，检测重同步和不足输入 | 全状态向量、极值、除零、缺包、非法长度、坏流时有界退出 |
| CoreDecoder | 选择短滤波器或另一套提升重建核，执行预热、延迟补偿、残差合成、规定的定点舍入与输出校验。有效组 32 → 64 帧 | 两个核分别匹配参考，过渡、预卷、首尾真实帧数、分块不变性。未展开区段不能机械复制填满 |
| RendererSignalling | 从已展开 PCM 分支生成协议要求的渲染信息，独立验证消息字段、校验与嵌入后的全样本。按真实性能力限制输出 | 含与不含信令分别留基准，校验低位、输出率和跨组状态。不能靠 DAC 亮灯放行 |
| SoftwareRenderer | 按有效滤波器索引及倍率执行多相插值、历史推进、确定性抖动与可选再量化。记录系数集、位宽、种子与版本 | 2×、4×、滤波器切换、极值溢出、分块重现。同一配置比较，拒绝无定义倍率 |
| Authentication | 独立于检测、音频解码和渲染。接口返回 Unknown / Unavailable / Verified / Failed，绑定来源与验证区间 | 可信签名、被改一位、截断、错误密钥、跨验证块和 seek 后重验。认证服务不可用时清空先前结果 |

每会话创建一个有状态解码器，接口包括 `Push(input, output)`、`Drain(output)`、`Reset(anchor)`、`Dispose()`。每次返回消费和产出的帧数、状态与原因。无进展只能明确等待输入、等待输出空间、结束或报错。固定容量与最大前视限制内存，任何畸形长度都不能驱动未设上限的分配或循环。研究实现未覆盖的对齐模式、通过段变率与校正刷新在补齐前均视为不支持。

### 3.3 输出、时间线和并发

- **保真闸门**　Carrier 与 RendererFeed 仅在用户指定且已确认的 WASAPI 独占或 ASIO 端点启用。按实际源率、双声道、容器位宽、有效位数、左右映射与编码方式协商。拒绝 24 → 16、驱动强制改率、系统共享混音或未验证的浮点路径。[WASAPI 候选顺序](../External/AudioPlayer/Interop/WasapiOutput.cs#L392) 包含 16 位，不能直接复用自动回退。检测 24-in-32 的低位对齐，分别验证 ASIO LSB、MSB 和平面布局，仅放行已测组合。
- **音量与安全**　保真输出禁用软件音量改变。进入前明确显示由外部硬件控制音量，要求确认设备和安全音量，禁止静默跳到全幅。用户请求静音时停止投递并暂停，保持用户意图。若要调整软件音量或启用 DSP，先退出保真模式并恢复偏好，不能一边处理一边显示直通。任何切换先撤销旧缓冲，再按确认的模式发布状态。
- **旁路范围**　统一守卫 [初始增益与淡入](../External/AudioPlayer/Playback/PlaybackEngine.cs#L462)、[运行中调音](../External/AudioPlayer/Playback/PlaybackEngine.cs#L931)、暂停淡出、切歌、GaplessSource 的混音及过渡、解码阶段的变速、重采样和频带增强、[Session.ProcessPcm](../External/AudioPlayer/Playback/Session.cs#L660) 的增益、EQ、响度、卷积、声道处理、限幅与出口抖动。设置变化仅更新偏好或显式重建。Core 和软件渲染后的普通 PCM 可以使用 DSP，验收采样点必须在此之前。
- **样本时间线**　将原载体帧作为唯一位置单位，使用 64 位整型有理数转换与余数累计。分别记录真实已消费源帧、产生帧、解码延迟、入环、提交与设备未播帧。倍率不改变曲长。算法前视与滤波器延迟只扣一次，EOF 按有效区间排空，排除设备起停补零。暂停、快进和自然结束按实际可听位置通知。
- **定位与 CUE**　取消旧预载并提升代次，重置解析器、解扰、预测、滤波、渲染信令和验证状态。从目标前经过校验的重同步点按其位置复位，向前解到目标再丢弃预卷，无可靠锚点从流首开始。对照从头连续解出的同一段，覆盖组边界前后各 1 帧。独立 CUE 切片必须能取得片段之前的依赖，不能套用 [先裁剪再转换的旧路径](../External/AudioPlayer/Decode/PcmSampleRange.cs)。不满足时走明确降级。
- **无缝与并发**　预载仅持有下一首自己的状态。确认信号类型、输出率、有效位、声道、端点和旁路策略均相容才允许帧边界交接，禁止交叉淡化和跨曲预测器污染。切换配置、拔插、旧计划取消、快速重试、启动中退出均校验代次。单一解码线程拥有状态，回调只消费预分配环，不分配、不加锁、不写文件。取消等待后仍由原任务观察异常并释放在途资源，音频线程停止访问后再归还环和原生句柄。
- **失败策略**　首帧前，未标记或误报按普通文件播放。自动模式不支持的素材回到有音量保护的普通 PCM，明确报告原因。用户明确要求直通或指定解码时，不得悄悄换端点、改率或补假信令。在途失步、坏包、输入断开、设备失效或切换失败先停止输出、清空状态，提供同位置普通播放或重试。重建只能经一次有界协商，不循环申请独占。后台回调不得吞掉后续显式播放和暂停。

### 3.4 契约、UI 与发布

1. 通过 `AudioPreferences` 保存用户策略和端点角色。单独发布检测来源、载体率、声明原率、实际展开率、输出角色、确认格式、真实性、失效原因和代次。切歌瞬间清空上一首的检测与验证。当前 TrackBadges 区分有效控制包与实际 Core 展开率，标签和声明原率不单独展示。不根据文件名、Studio 位、采样率或单次设备灯色显示认证。
2. [PipeProtocol](../External/BassPlayerIpc.Shared/PipeProtocol.cs#L16) 已升到 v6。DSP 状态 v12 扩展了 Core 状态和采样率，读取 v11 时只保留播放编号、识别依据和声明的原始采样率，读取旧 v10 状态时清空识别结果。发布时同步更新主程序与播放引擎。后续解码优先新增协商能力与独立状态消息，线格式变化时升级版本并验证旧端拒绝或协商降级。更新服务、主进程同步器、设置 ViewModel、源生成序列化与 IPC 回归。UI 状态在 UI 线程发布，使用 x:Bind 和各语言独立资源键。
3. 初期只在会话内保存结果，不改库。若日后持久化，按路径、长度、修改时间、内容指纹与解析器版本失效，按仓库迁移约定从统一入口升级并验证备份和恢复。
4. 保留标量基线。真实文件、损坏文件、开关关闭、低延迟输出与预载并行分别测试 CPU、首帧、P95/P99 解码耗时、环下溢、回调分配、长期内存和句柄。按设备缓冲周期判断余量，记录硬件与基线。关闭时不新增探测 I/O。未测不承诺收益。
5. 实施时补齐生产单测、IPC 与 NativeAOT 集成测试，按仓库约定从空目录生成 Release/x64 剪裁产物，记录 Git 提交、播放器与依赖哈希。测试新发布的 EXE，检查绑定、本地化、命令和实际输出。更新对应 `.exe`、`.hash` 及变更记录。独立确认代码和系数许可、产品授权、商标和专利范围。可通过 [MQA 技术合作渠道](https://mqalabs.com/contact-us/) 询问可用 SDK 与一致性测试。正式授权若要求特定原生模块，应明确与纯 C# 约束的冲突，另行决策。

## 4. 证据链及放行条件

| 关卡 | 必须先固定的输入 | 判定 | 当前结果 |
|---|---|---|---|
| G0 比对器 | 人工可算边界与故障注入 | 5 种表示一致。错误、截断、换声道、篡改和假硬件记录不能获通过 | 自检 34 个反例均被拒绝，模拟设备包只到待复核 |
| G1 算法阶段 | 上游固定提交、8 个向量的 SHA-256 | 各阶段中间值与终态逐项匹配，最终还要由生产 C# 实现逐项执行 | 8 个文件校验完成，工具复算了 6 个阶段。软件 Core 与工具共用实现，信令与渲染待测 |
| G2 输入与检测 | 独立解出的原载体，标签变体和人工标注的阳性、阴性 | 无标签阳性仍识别，伪标签不能触发展开。保真路径全帧、左右声道、有效位一致 | [合成控制包与 FFmpeg 回归](../_tools/PlaybackSwitchRegression/MqaTests.cs) 已覆盖识别和真实 FLAC，尚缺完整语料矩阵 |
| G3 独立数字输出 | 同一文件、同一信令、采样率和量化条件的独立解码基线，提前冻结哈希 | 每个支持模式全段匹配，偏移与边界事前声明。两次参考不一致则结论不足 | FiiO 模拟重建位置 5 首逐位一致，含 1 首留出样本。4 首通过全部 CRC。JNI 输出不同，96 kHz 阳性样本待补 |
| G4 播放集成 | 同一已发布程序、同一输入、同一计划的解码点和设备提交点 | 无错误样本、无丢帧、无多余静音、进度和模式正确，失败重试与退出正常 | 上一轮实验版 KA13 双采样点短测通过，本轮无声回归通过，实际全链路仍待验收 |
| G5 外部 DAC | 另一台 Windows x64 主机、两种角色、独立正负对照、连续录像 | [异机矩阵](../_tools/MqaVerification/README.md#异机-dac-验收) 每个目标组合独立复核。缺设备记未测 | KA13 只测普通 PCM，两个 MQA 硬件角色未测 |
| G6 真实性与发布 | 授权范围、独立签名验证、发布版回归、审阅人签字 | 每项能力按证据单独放行，未知版本或角色不外推 | 未通过，禁止认证宣称 |

### 4.1 参考来源如何独立

- **算法向量**　[研究实现及其附录 B](https://github.com/audioburro/mqa/blob/4b00b659d25b5679d334e3dce21f4c693636a8ee/docs/mqa-stage1-spec.md#appendix-b-test-vectors) 只用于复现定点与分组行为。它的 C 结果、同一算法的 C# 移植和自身编码器生成的样本属于同一来源。不能用三者相互吻合证明协议正确。
- **独立素材**　[2L 测试台](https://www.2l.no/hires/) 在本次核对时暂停下载。待恢复或从其他独立来源取得有权使用的 MQA 文件，保存来源、版本、载体实际格式与 SHA-256。该页的同一演奏不同来源版本算同源组。另补独立录音与另一个采样率族。原始 DXD、DSD 和普通 Hi-Res 母带仅供内容对照，不能当作应逐位相同的 Core 输出。
- **独立解码**　参照 [Roon 设备策略](https://help.roonlabs.com/portal/en/kb/articles/audio-setup-basics) 分别选用禁用 DSP 的完整解码 DAC 直通、普通设备 Core、Renderer Only。保存应用版本、设备设置及信号路径，不预设软件一定允许导出。可用 [USB Audio Player Pro](https://www.extreamsd.com/index.php/mqa) 做另一条产品路径复测，但两者可能共用同一授权内核，不能按两个独立算法计票。
- **数字采集**　参考端优先选择获准的 SDK 测试向量或有明确数字取样点的授权解码器。其次使用独立数字接收器或协议分析仪，在目标采样率和布局下先用已知双声道 24 位计数序列、负极值和 1 LSB 脉冲校准，回读逐位一致后才采集。禁止用模拟 ADC、共享回环、录桌面、普通重采样或第三方听感充当数字参考。DAC 无数字输出时，将数字和硬件两条证据分开，绝不从灯色推算 PCM。
- **控制偏见**　先冻结参考、采样点、裁切规则和分组，再交给候选执行人。保留一组未用于调试的录音，由第二人盲评并再次运行。每次修复后重测完整矩阵，禁止删掉差异片段。非确定或无法取得参考时，频谱、相位、互相关和误差直方图只能帮助定位，不能替代逐位结论。

### 4.2 最小覆盖与分阶段交付

建议首次放行每个 44.1 / 48 kHz 族至少选 3 个独立录音，含至少 1 个留出样本。每个支持的信令和重建核都有覆盖，至少一首长于 60 秒以覆盖多次重同步和区段切换。不能观察到的分支单独标记。16 位 MQA-CD、分段及远程在各自矩阵通过前保持未支持。

| 用例 | 变化 | 需要保持的结果 |
|---|---|---|
| 识别 | 真样本去标签、普通 FLAC 加伪标签、白噪声、静音、短文件、普通 24 位录音、故意损坏校验 | 按实测混淆矩阵给出 TP / FP / TN / FN，验收集无误触发，损坏流不冒充有效流 |
| 连续性 | 1、31、32、33、479、480、481、831、832、833 帧及随机分块，含有符号边界 | 与单次输入逐帧一致，无依赖 FFmpeg 分帧的差异 |
| 定位 | 起点、末尾、组前后、再播种附近、验证区段边界、反复 seek、CUE 跨段 | 对应源位置与连续基线切片一致，时长不翻倍，旧代次不泄漏 |
| 播放 | 相同与不同倍率无缝、暂停恢复、快速下一首、取消预载、设备拔插、独占占用、未起播退出 | 无混音破坏、无旧事件串入、无静默降级、清理可重入，普通音频恢复原设置 |
| 负向 | 低位翻转、左右交换、增益、抖动、变速、截位、拒绝的布局 | 数字差异必须命中。个别比特损坏仍可能亮灯，不能以灯色未变否认差异 |

交付顺序建议先用 G0–G2 固定输入和基线，再实现 Carrier 并跑 G4、G5。Core 要通过 G1–G4，RendererFeed 另需信令语义与 G5 证据。Render2 / Render4 必须各有独立 G3 参考，不能用硬件 Renderer 的结果替代。G6 中适用的发布检查覆盖每项对外功能。若完整认证与纯 C# 无法同时满足，只发布确有证据的能力，其他能力继续关闭。

### 4.3 FiiO Music Android 3.3.1 静态核对

样本为用户提供的 `FiiOMusicAndroid3.3.1.apk`。清单中包名为 `com.fiio.music`，版本号 `3.3.1`，版本代码 `112`。APK 的 SHA-256 为 `E061154F8108AB573DFB57FE03C8B8EE0AD22563F47C81BB6FF8829E1D046430`。下表中 DEX 偏移指相应文件内的 `code_item`，原生地址指 `lib/arm64-v8a` 下 ELF 的虚拟地址。方法名仅适用于该构建。

| 阶段 | 可复核位置 | 静态观察 |
|---|---|---|
| 曲库扫描 | `classes2.dex` 的 `MusicManager.f`（`0x1C1414`）及 `AC.func2`（`0x38D68C`） | 检查 44.1、48、88.2、96 kHz，查询带路径和文件长度的缓存。`ENCODER` 含 `MQAEncode` 时可直接标记。符合条件且尚未命中的文件进入 PCM 探测，`com.other.AC` 调用 `libfiioac-jni.so` 的 `acfunc1/2/9/4/10`，并由管理器缓存结果。故曲库标识本身不保证发生过展开。 |
| 输出策略 | `classes.dex` 的 `IConfig.e`（`0x40CDFC`）、`FiioMediaPlayer.Z`（`0x402C88`）与 `f0`（`0x403930`） | 检查采样率、位深、蓝牙、USB 能力和 S/PDIF 设置。通常的应用内 Core 路径按输入率族配置 88.2 或 96 kHz，关闭普通 SRC。USB Decoder 和 S/PDIF 的部分模式走不同分支。`isMQA` 和 `needSystemNativeMqa` 共同决定是否进入应用内处理。 |
| PCM 处理 | `classes.dex` 的 `FiioMediaPlayer.d0`（`0x403294`）和 `e0`（`0x4035FC`）。`libfiioa-jni.so` 的 JNI 注册表从 `0x48BC8` 开始 | `libhello-jni.so` 的 `AudioDecodeReadWithBuffer` 读取音频，Java 将样本整理为 32 位整数缓冲区。`com.other.A.func1` 初始化模式和采样率，`func2` 提交输入，返回值乘 4 用作输出字节数，`func9` 取回音频，`func10` 用于收尾。两个 JNI 库都包含实际信号处理代码。 |
| 识别依据 | 播放库 `0x17498`、`0x19578` 和扫描库 `0x17254`、`0x19334` | 两路样本异或后扫描第 8 至 15 位，滑窗比较 `0x319207D5`。后续字低 8 位检查 `0x11`，并从该字第 10、15 位起各取 5 位。与 [MqaProbe](../External/AudioPlayer/Decode/MqaProbe.cs) 的 40 位同步字 `0x11319207D5`、原始率和载体率位置 42、47 一致。 |
| 状态展示 | `classes.dex` 的 `FiioMediaPlayer.j0/k0`（`0x4062A4`、`0x40642C`）和 `MainPlayActivity.a3`（`0x530B28`） | 一条分支查询 `A.func3/4/5/6`，另一条从系统读取 `mqa.ui.state`、`mqa.audio.type`、`mqa.original.rate` 和 `mqa.bit.depth`。播放页按运行时状态选择 Core、MQA 或 Studio 图标。 |

资源中有 MQA Core Decoder、订阅和联网激活文案。本节只记录静态解包，后续模拟执行见第 4.5 节。能核对输入探测和播放分流，尚不能据此确认内核提供商、全部滤波与认证算法、DAC 实际接收格式或输出逐样本正确性。验证时只将以上内容作为 G2 的辅助依据，G3 和 G5 仍需独立数字输出和异机实测。

### 4.4 从 ARM64 静态证据到纯 C# 首次展开

[播放器和离线工具共用实现](../External/AudioPlayer/Decode/MqaCore/StreamDecoder.cs) 由 [audioburro/mqa 的固定修订](https://github.com/audioburro/mqa/tree/4b00b659d25b5679d334e3dce21f4c693636a8ee) 移植，保留 [MIT 许可](../External/AudioPlayer/Decode/MqaCore/LICENSE.txt)。算法、表和合成载体对照取自该研究项目。本节仅用用户 APK 做静态交叉核对。仓库不含 APK 或其原生库，展开不依赖 Android、JNI、C 运行库接口或外部解码程序。

**入口和分流**　静态追踪 ARM64 库中 `func1` 的 `0x86F8 → 0x6A18`，模式 1 进入 `0x6B1C`。音频输入走 `func2` 的 `0x8944 → 0x8454`，模式 1 在 `0x8500` 调用 `0xF348`，`func9` 位于 `0x8768`。下面的指令和只读数据用于辨认计算过程，未穷举间接调用、设备和授权分支。

**系数核对**　[FiioTables.cs](../_tools/MqaVerification/Core/FiioTables.cs) 固定 `lib/arm64-v8a/libfiioa-jni.so` 的长度 234824 字节与 SHA-256 `2E4F88297A5070F69DBEAD3D0CE3D594F31A454DEF9ADA9010F56F22D7F6369A`。表中为这个 ELF 的文件偏移。共比对 356 个小端 32 位字，含 126 个重建与细化相关字。计数包含参数头、打包的短整数与填充零，不能当成 356 阶滤波器。

| ARM64 库偏移 | 32 位字数 | 对应实现和用途 |
|---|---:|---|
| `0x2BEF8` | 4 | [短核](../External/AudioPlayer/Decode/MqaCore/Reconstruct.cs) 的反馈系数，`0x01540000`、`0x2EA50000`、`0x0BF00000`、`0x6B140000`。装载地址见 `0x1FC24–0x1FC40` |
| `0x2BC40`、`0x2BC98` | 22 + 12 | [长核](../External/AudioPlayer/Decode/MqaCore/Recon2.cs) 共用系数表索引 4–25，按 4、14、4 分段，另有 4 组各 3 个整形参数 |
| `0x2DF88` | 88 | [载体细化](../External/AudioPlayer/Decode/MqaCore/Refine.cs) 有 4 组，每组两个头字段和 20 个系数槽 |
| `0x2BD88`、`0x2BDA8` | 8 + 32 | [输入整形](../External/AudioPlayer/Decode/MqaCore/Conditioner.cs) 的 16 个增益值和 4 组参数 |
| `0x2BF18` | 12 | [载体分类](../External/AudioPlayer/Decode/MqaCore/Carrier.cs) 的 4 类取数参数 |
| `0x2BF08`、`0x2BF10`、`0x2BF48`、`0x2BFE0` | 2 + 2 + 32 + 2 | [残差阶段](../External/AudioPlayer/Decode/MqaCore/ResidualStage.cs) 的电平、速率、尺度和衰减参数 |
| `0x2DD54`、`0x2DD74`、`0x2DF74` | 8 + 128 + 4 | [熵解码](../External/AudioPlayer/Decode/MqaCore/Entropy.cs) 的幅度分类、32 条区间记录与高四位索引 |

**定点运算**　`0x26318–0x2632C` 用六条 MOVZ / MOVK 在 W8、W9、W10 中分别合成 K1、K0、K2。核对寄存器、移位和立即数后，得到 K0 = `0x51147576`、K1 = `0x6C1B4748`、K2 = `0x1B06D1D2`。`0x26344–0x263A0` 可见符号扩展、相减、乘加和取高字。对照 [Predictor.cs](../External/AudioPlayer/Decode/MqaCore/Predictor.cs)，令 ea、eb 为两条记录减去各自上一轮预测状态的差。两路修正用 `hi32(ea*K0 + eb*K1)` 与 `hi32(ea*K2 + eb*K0)`。先按 64 位回绕累加再取有符号高 32 位，随后叠加历史符号、抖动和增益量化。两条记录分别保存增益值，不能共享可变对象。

**重建和延迟**　控制包与解扰数据经过区间解码、P/Q 预测和载体细化。短核逐样本交替翻转残差符号，用两组反馈历史重建每声道的两个输出。长核在 `0x20A84–0x20AB0` 计算 `min(3, 3*(param & 7) + (param >> 3))`，调用 `0x16AC4` 按 12 字节步长选整形参数，并设置两个值为 8 的字段。对应 [OutputStage.cs](../External/AudioPlayer/Decode/MqaCore/OutputStage.cs) 的预热和前视。长核用例从 8192 帧得到 16368 帧，短核得到 16384 帧。这是修正前的 C 参考输出。第 4.5 节已按商业内核补齐长核排空，完整导出要求帧数正好翻倍。

**证据强度**　[合成样本复现说明](../_tools/MqaVerification/README.md) 只验证移植一致性。下节另用实际 ARM64 商业库和发行录音进行数字对照。

### 4.5 FiiO ARM64 商业库离线比对

2026-12-14，Windows x64，.NET 11 Release/x64。商业对照来自用户 APK 里的 FiiO 原生库，未安装 APK，未启动播放器，也未调用音频设备。下面记录的是在模拟 CPU 和最小 JNI 环境中的结果。完整 Android 应用的缓冲调度、设备适配和最终播放尚未复现。

**取样方法**　[FiioReference.py](../_tools/MqaVerification/FiioReference.py) 核对第 4.4 节固定的库哈希，映射原始 ELF 段，解析重定位，运行构造函数，核对 JNI 注册表。模拟的是内存分配、单线程 TLS、互斥操作、日志及 `GetDirectBufferAddress`，未知系统调用或导入不转给宿主。未替换解码函数、改写算法指令或伪造授权状态。每个文件启动新实例。FLAC 先由 libsndfile 解出一次，核对 STREAMINFO 帧数、24 位精度和 PCM MD5，两边共用同一个无增益的 WAV。

1. 对照 `FiioMediaPlayer.Z` 正常播放分支，以 `func1(1, 1, carrierHz)` 初始化，确认 `func7/8` 分别返回 512 和 64。每次用 `func2` 提交最多 64 帧，每声道有符号 24 位右对齐在 32 位整数中，最后一块只送剩余数据。调用 `func10` 排空。五首均进入 `0x26318` 的 P/Q 计算，未观察到 `0x1ED0C` 原速复制帧。两倍输出帧数本身不能判断解码成功。
2. **Core 重建输出**取自 `0x1EAEC` 函数入口。主路径 `0x1F0E0` 调用重建，随后将左右缓冲和帧数交给 CRC 例程，返回地址为 `0x1F104`。长核还纳入 `0x1F65C` 对应的最后 16 帧。按寄存器 X1、X2、W3 顺序读两声道和长度。另在 `0x1EBCC` 观察 W8、W9 实际比较值。只读观察，保留全部帧。
3. **JNI 返回输出**逐块取 `func2` 或 `func10` 返回的 32 位字数，用 `func9` 取回左对齐数据。检查低字节为零。独立统计这一位置，避免将后处理、尾部调度和重建混为一谈。
4. [C# 比对器](../_tools/MqaVerification/CoreWave.Compare.cs) 按原顺序比较有符号 PCM24，每帧固定左、右两个样本，起点为 0，逐样本精确比较。无偏移搜索、音量补偿、误差容限或末尾截取。长度不同的结果仅给出重叠区差异数，单列缺少的帧数。SHA-256 均为各自全长交织 s24le，不含 WAV 头。输出 CRC 不一致时仅作诊断，`unfold` 仍拒绝导出。

| 录音 | 载体 → Core（kHz） | 核 | Core 帧数 | 样本差异 | 通过的 CRC |
|---|---|---|---:|---:|---:|
| TrondheimSolistene · Frank Bridge Variations: 4. Romance | 44.1 → 88.2 | 短 | 8,622,432 | 0 | 1052 / 1052 |
| David Elias · Rodeo On A Ridge | 44.1 → 88.2 | 短 | 20,266,376 | 0 | 2473 / 2473 |
| Hoff Ensemble · Innocence | 44.1 → 88.2 | 长 | 27,103,272 | 0 | 3308 / 3308 |
| Ola Gjeilo · North Country II | 48 → 96 | 长 | 30,124,252 | 0 | 3676 / 3677 |
| Tone Wik & Barokkanerne · Vivaldi, RV 679, Recitativo II（留出） | 44.1 → 88.2 | 长 | 3,798,480 | 0 | 463 / 463 |

共 89,914,812 帧，179,829,624 个声道样本。五首在重建位置逐位一致。双方完成 10,973 次输出 CRC 比较，各通过 10,972 次。《North Country II》末块的期望 CRC 为 `F078CD62`，FiiO 与 C# 均算出 `940678BD`。FLAC 的 PCM MD5 通过，尚不能区分编码时校验值、源内容或双方共享的处理规则问题。该曲保留为拒绝用例，96 kHz 全部校验通过的真实录音仍缺。

| JNI 与 C# Core 比较 | JNI 少返回的帧数 | 重叠区差异样本数 | 绝对差大于 1 LSB 的样本数 | 最大绝对差（LSB） |
|---|---:|---:|---:|---:|
| Romance | 896 | 8,622,682 | 192 | 19,448 |
| Rodeo On A Ridge | 768 | 20,270,715 | 271 | 1,023 |
| Innocence | 912 | 27,107,498 | 80 | 7,947 |
| North Country II | 896 | 30,130,715 | 211 | 127 |
| Recitativo II | 896 | 3,800,419 | 192 | 20,527 |

五首的 JNI 输出均不逐位相同。重叠区共 89,932,029 个样本不同，其中 946 个样本的绝对差大于 1 LSB，全部位于 `func10` 排空返回的数据中。其余差异为 ±1 LSB。此处不能把全部差异归因于渲染信令，也不能据此推断 Android 实际播放会丢帧。另用合成 S/L/B 作为探测，FiiO 没有给出与这五首相同的展开状态，不能拿其倍速输出作合成载体的 Core 黄金值。

**本轮修复**　FiiO 在 `0x21FD0`、`0x22224`、`0x222FC` 对末尾不足组仍向残差 FIFO 提交 64 个载体数字。只按剩余帧数推进会改变熵解码边界，导致 Romance 尾部 44 个声道样本不同。长核在 `0x1F600–0x1F658`、`0x17418–0x17494` 用零输入排空 8 对滤波历史。C# 现将这 16 帧纳入 CRC 和输出。它们来自有状态的重建，不能用静音补齐。两处修复均对所有输入生效，未按曲名或哈希选择分支。

**来源与复核**　[2L 测试台说明](https://www.2l.no/hires/documentation/2L-MQA_Comparisons.pdf)、[2L 历史测试目录](https://web.archive.org/web/20220929045813/http://www.2l.no/hires/index.html) 与 [OPPO / David Elias 演示页](https://www.oppodigital.com/hra/dsd-by-davidelias.aspx) 提供素材依据。使用公开存档取得完整文件，舍弃 404 页面与截断副本。[比对记录](../_tools/MqaVerification/FiioResults.json) 列出具体存档、文件摘要、两路全长 PCM 摘要和结果。[运行说明](../_tools/MqaVerification/README.md#fiio-商业库对照) 给出复现命令。前四首用于调试或复核。另留出从未参与调试的 2L-056 第 3 轨。先固定现有 C# 工具 DLL 的摘要，再独立采集该曲 FiiO 的两路全长 PCM 并保存摘要，随后用同一 DLL 首次比较。五首均重新采集，两路各自的全长摘要可重复。留出样本只覆盖 44.1 kHz 载体和长核。结论限于本版商业库的两个取样点，尚不满足完整 G3–G6 发布条件。
