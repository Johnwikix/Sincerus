[**English**](README.en.md) | **中文**

<div align="center">
  <img src="Assets/Music.png" alt="Sincerus 溯音图标" width="120">
  
  <h1>Sincerus 溯音 · 高保真音乐播放器</h1>

  <p><strong>原音 HQ 播放器现已更名为 Sincerus 溯音。</strong></p>

  <h4>
    为 Windows 10/11 打造的高保真本地与流媒体音乐播放器（Bit-Perfect / WASAPI 独占 / ASIO / DSD / MQA）<br>
    内置 4,796 份 AutoEQ 耳机校正与 FIR 卷积，统一管理本地、CUE、WebDAV、Jellyfin、Navidrome 与飞牛音乐
  </h4>

  <p><sub>全功能免费试用 · Microsoft Store 一次性买断无订阅 · 国区 4.7★（59 个评级）</sub></p>

  <div>
    <img src="https://img.shields.io/badge/语言-C%23-purple" alt="C#">
    <img src="https://img.shields.io/badge/框架-WinUI%203-blue" alt="WinUI 3">
    <img src="https://img.shields.io/badge/许可证-AGPL--3.0-blue" alt="License">
    <a href="https://github.com/Johnwikix/Sincerus/stargazers"><img src="https://img.shields.io/github/stars/Johnwikix/Sincerus?label=%E6%98%9F%E6%A0%87%E6%95%B0" alt="Star"></a>
    <a href="https://github.com/Johnwikix/Sincerus/releases/latest"><img src="https://img.shields.io/github/downloads/Johnwikix/Sincerus/total?label=%E4%B8%8B%E8%BD%BD%E9%87%8F" alt="Downloads"></a>
  </div>

  <br>

</div>

<br>

<div align="center">

[**🏠 官网与使用指南**](https://johnwikix.github.io/sincerus-lightrhymes/) | [**✨ 配套动态壁纸 LightRhymes 映律**](https://apps.microsoft.com/detail/9PL2DSHJ79W7?referrer=appbadge&mode=direct) | [**🎬 宣传视频**](https://www.bilibili.com/video/BV13ehE6DErQ) | [**🐞 反馈问题**](https://github.com/Johnwikix/Sincerus/issues)

</div>

<br>

## 📥 下载与安装

<div align="center">

| Microsoft Store（推荐） |
| :---: |
| <a href="https://apps.microsoft.com/detail/9NFW1RPPT999?referrer=appbadge&mode=direct"><img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200"/></a><br>通过 Microsoft Store 获取最佳安装与更新体验 |

</div>

## 🔒 免费试用与完整版

Microsoft Store 版提供全功能免费试用，时长与价格以商店页面为准。试用结束后可**一次性买断完整版**（无订阅），自动获取后续更新。GitHub Release 版（含自行构建的版本）可继续免费播放本地音乐，基础播放、1–16 频段均衡器、MQA 识别与音质徽标、响度归一化、统一前级增益、声道和耳机效果等 DSP 功能保持免费。以下 5 项高级功能需完整版：

- **卷积校正**：曲线编辑器、WAV 脉冲响应（IR）导入、按输出设备绑定与预设管理
- **DSD 位流输出**：DoP 与 DSD Native
- **MQA Core 软件展开（实验性）**：支持本地 24 位双声道 MQA FLAC/WAV（44.1 / 48 kHz，不含 CUE），展开为 88.2 / 96 kHz PCM
- **5.1 多声道 PCM 输出**
- **Atmos（E-AC-3/JOC）HDMI 位流直通**（需兼容接收设备）

受限期间你的原有设置不会被修改或清除；在音效页/通用设置页提示条或「设置 → 关于」页完成购买后，原设置自动恢复生效。非 Microsoft Store 渠道的版本（含自行从源码构建）无法通过商店确认许可，同样按未授权处理；如需使用完整版功能，请通过 Microsoft Store 获取。

> **搭配推荐**：如果你还想把实时光追 3D 场景、同步歌词和音频可视化搬到桌面壁纸，可以搭配同一工作室的 **[LightRhymes 映律](https://apps.microsoft.com/detail/9PL2DSHJ79W7?referrer=appbadge&mode=direct)**，两款应用可独立使用，也能共享歌词设置。

## 🌟 核心功能

- 🎵 **音乐库浏览**
  - 按歌曲、艺术家、专辑、文件夹或收藏夹多维分类浏览
  - 手动添加本地文件夹扫描，自动重新扫描实时同步文件变动
  - 一键定位曲目，直接在专辑和艺人封面上播放或打开更多操作
  - 支持按默认、标题、艺术家、专辑、专辑艺术家、流派、发行年份、添加时间与更新时间排序
  - 搜索覆盖标题、艺术家、专辑、自定义标签与原始文件名（含扩展名）

- 🏠 **首页与个性化推荐**
  - 精选轮播、为你推荐、最近常听、相似听感、好久没听、换个流派听听等栏目
  - 基于本地标签与音频特征的个性化推荐，可结合 Last.fm 相似信号，「换一批」降低重复
  - 轮播、侧卡与推荐共用同一播放队列，换批不会打断正在播放的队列
  - 空库支持拖放导入；可在设置中将首页设为启动默认入口

- ☁️ **WebDAV 音乐源**
  - 接入 WebDAV 服务器（NAS、Alist/OpenList 等），与本地音乐同库管理
  - 目录树浏览选择扫描根，增量扫描；可配置启动时自动更新目录
  - 自动读取远程元数据（标题/艺术家/专辑等）与内嵌封面，自动匹配同名 `.lrc` 歌词
  - HTTP Range 流式播放，断流恢复后从上次进度继续；来源离线实时标记与探活，离线曲目弱化显示、需联网的操作自动置灰
  - WebDAV 播放时可自动缓存音频，完整缓存的歌曲可离线播放。磁盘缓存总上限可单独开启，封面、音频和分析缓存共用额度。
  - 本地与 WebDAV 的同名专辑合并展示，专辑详情跨来源显示全部歌曲
  - HTTPS 自签名证书指纹确认；按来源筛选浏览（全部/本地/单个 WebDAV 来源），来源卡片显示曲目数

- 🌐 **媒体服务器与同步**
  - 添加 Jellyfin、Navidrome 或飞牛音乐账号，将服务器曲目加入本地与网络共用的曲库，支持按音源筛选
  - 按账号同步收藏、歌单和播放上报，支持导入服务器歌单或将已有的本地与远程歌单配对。只读歌单可导入为本地副本
  - 支持本地与网络曲目混播，并在兼容的音源和输出模式下应用无缝播放或淡化过渡

- **在线发现与音乐来源插件**
  - 支持单一来源定制首页、搜索与详情，默认使用播放器布局。可从发现页的四格按钮启用，右键可关闭所有来源布局。
  - [安装、布局协议与兼容说明](docs/MusicSourcePluginGuide.md) · [塞壬唱片（Monster Siren）播放源](https://github.com/Johnwikix/SincerusSiren) · [LX · 酷我音乐播放源](https://github.com/Johnwikix/SincerusLX) · [OpenList 曲库示例](docs/SourcePluginSamples/openlist/)

- 💿 **CUE 整轨专辑**
  - 本地 CUE 专辑按轨序入库，支持分轨播放、定位、标签与歌词管理，并读取同目录封面
  - 支持 FLAC、WAV、PCM AIFF/AIFC、ALAC M4A、可定位的 APE 和无损 PCM WavPack 整轨，分轨转码、声谱图和 USB 导出使用与播放一致的区间

- 📂 **收藏与播放列表**
  - 创建并管理自定义播放列表
  - 支持将歌曲加入收藏的「最爱音频列表」

- 🎚️ **歌曲版本管理**
  - 标题、专辑与艺术家署名一致的重复文件自动归组为同一首歌的多个版本，不删除也不改写音频文件
  - 歌曲详情「版本」页可切换版本、设为首选、关联已有版本或拆出为独立歌曲，并可撤销上一次分组操作
  - 自动播放优先使用可用的本地文件，其次是完整缓存与在线版本，同类版本优先选择更高音质
  - 文件缺失的版本整行置灰并可移除，同一首歌的收藏、歌单位置与歌词共享关系保持不变

- 🎛️ **完整播放控制**
  - 播放、暂停、切歌、随机播放、顺序播放、单曲循环、不重复
  - 普通、无缝、固定交叉淡化和智能曲间过渡，淡化时长可调 300–3000 毫秒，也可用于手动切换下一首
  - 当前播放队列支持拖拽排序，Windows 任务栏图标显示当前曲目进度
  - 0.25–5× 倍速播放，变速不变调
  - 自定义全局快捷键

- 🔊 **专业音频处理**
  - 支持 DSD、FLAC、WAV、MP3 等 12 种以上音乐格式
  - 音频转换：WAV、FLAC、ALAC、MP3、AAC、OGG、OPUS，有损格式可指定码率
  - 内置可编辑均衡器（1–16 个频率控制点，增益与 Q 可调）与多种预设。快速音效提供音乐厅混响、清晰人声、温暖低频等场景
  - 从播放栏打开「均衡器与校正」，在同一张频响图中切换均衡器和曲线编辑。播放栏还可设置快速音效、升频和倍速
  - 单击曲线添加控制点，或从 [4,796 份耳机测量、22 个来源与 40 条目标曲线（36,849 种兼容组合）](Libraries/AutoEq/README.md)中选择匹配的组合，预览后应用并微调
  - MQA 识别与音质徽标（免费）及可选的 MQA Core 软件首次展开（完整版，实验性）：支持本地 24 位双声道 MQA FLAC/WAV（44.1 / 48 kHz，不含 CUE），展开为 88.2 / 96 kHz PCM，并在实际输出区展示处理链路
  - 卷积校正：绘制校正曲线（2–32 个可拖动控制点，支持保存、更新与删除命名预设）或导入耳机/房间校正 WAV 脉冲响应（IR），生成最小相位 FIR 实时卷积，按输出采样率自动重采样；支持按输出设备绑定独立校正曲线，插拔或切换输出设备时自动应用对应校正；编辑即时生效并自动保存，无音频输出时也可离线编辑草稿；编辑器内置 EQ 与卷积合成频响实时预览
  - 统一前级增益：作用于 EQ 与卷积，手动设定或按合成频响峰值自动补偿（预留 1 dB 余量、归一至 −1 dB），避免校正提升造成削波
  - 音量均一化：按 EBU R128 后台分析整曲响度，完成后平滑应用固定增益并缓存结果，不改文件、不压缩动态（目标 −24～−12 LUFS，默认 −18）
  - 动态压限：动态范围压缩与限制，峰值保护上限可调（响度归一化与压限器共用）
  - 输出重采样：可指定目标采样率
  - 声道与耳机效果：左右平衡、声道互换、单声道合并、耳机 Crossfeed、立体声宽度
  - 音效总开关一键旁路全部音效；DoP / Native DSD 位流播放自动旁路并保留设置
  - 全程 float64 高精度音频管线，24bit 源位透明处理

- 🌈 **动态着色器背景与逐字歌词**
  - 5 种内置动态着色器背景（流体、PS3 XMB、旋转网格、液态流、波动），按封面取色实时渲染，支持背景光波、雾化等氛围效果，也可使用自定义图片背景
  - 支持目录式社区 HLSL 背景着色器插件热加载：放入 `Documents\OriginalSoundPlayer\Plugins\Shaders\` 即可自动识别并在保存后约 300ms 热重载（无缝继承动画时间），支持声明式参数（滑块/开关/选项）、静态纹理、封面与音频响应、预编译 `.cso` 免编译秒开、`auto-sdr` / `native` HDR 映射及异常/GPU TDR 自动隔离；详见[插件编写指南](docs/ShaderBackgroundPluginGuide.md)与[官方示例包](docs/ShaderPluginSamples/)（原「渐变流动」「色彩共振」已迁出为预编译示例插件）
  - 播放页支持 HDR 着色器背景、标题和逐字歌词，参考白点与峰值可调，并随显示器的 SDR/HDR 状态切换。支持视差和频谱辉光
  - 播放页逐字歌词动效：逐字点亮、字符浮动与缩放，换行采用流波弹簧、逐行错峰等缓动曲线（可调），歌词字号、颜色与透明度均可自定义
  - 独立桌面歌词窗口：逐字/逐行模式、双行显示（原文+翻译）、描边发光、雾化/飘雪/雨滴特效与自定义配色，锁定不挡操作
  - 歌词翻译与音译：原文+翻译双语对照，兼容 TTML 双语歌词，内置本地发音音译引擎；支持自定义大模型（LLM）歌词翻译（OpenAI 兼容 API、Anthropic、本地无密钥 vLLM），支持思考模型与混排译文自动分离
  - 任务栏歌词与媒体控件：在任务栏查看歌词和频谱，控制播放与音量、查看或切换输出设备，并锁定或缩放歌词区域

- 📝 **音乐信息与歌词**
  - 实时展示歌名、艺人、专辑、时长、采样率、码率与文件类型，曲库和播放栏显示音质徽标。常规设置显示实际输出设备、模式与格式
  - 支持自动匹配专辑封面与歌词
  - 歌曲和专辑属性支持编辑并搜索专辑艺术家、流派、作曲、作词、指挥和目录编号，其中专辑艺术家和流派也可用于排序。批量保存专辑属性时只写入改动字段。
  - 歌曲详情频谱视图：整曲声谱图，支持缩放、平移、悬停读数与双击跳转，游标跟随播放

- 📊 **播放统计与听歌报告**
  - 按时间范围查看总时长、曲目数、活跃天数、时段分布与歌曲、艺人和专辑榜单
  - 查看本月、本年和往期的听歌报告，可预览并导出 1080 × 1350 PNG 总结图

- 🔗 **Last.fm 听歌记录**
  - 填入自备 API 凭据并连接账号后，自动上报听歌记录与正在播放；离线时本地缓存，联网自动补报
  - 本地播放历史可按原始时间补报（默认最近 14 天）
  - 本地收藏与 Last.fm 喜爱曲目单向同步，也可手动上报现有收藏

- 📱 **USB 设备传输（Walkman / 手机）**
  - 同时识别可移动磁盘与无盘符的安卓手机（MTP 内部存储与 SD 卡），在曲库页的设备下拉框中直接选择
  - 右键「发送至USB设备」：原始格式直传，或转码为 WAV、FLAC、ALAC、MP3、AAC、OGG、OPUS（有损格式可选码率）
  - 同步原文、翻译与音译三类歌词文件；转码失败时回退原格式
  - 增量扫描设备音乐并缓存标签，发送台账避免重复传输；写入前预检目标路径，冲突文件不覆盖
  - 逐曲显示发送状态，曲库中已发送的歌曲带设备存在标记
  - 扫描并导入已连接 USB 设备中的音乐

- 🪟 **现代化界面体验**
  - 基于 WinUI 3 构建简洁直观的界面，支持低至 500×540 的窄窗口响应式布局
  - 支持 7 种界面语言（简体中文、英语、德语、西班牙语、日语、俄语、土耳其语），默认跟随系统，也可在常规设置中切换，重启后生效
  - 支持 Mica、Acrylic 等 3 种应用样式
  - 系统默认、深色、浅色 3 套主题
  - 程序字体可更换；歌词与桌面歌词默认跟随程序字体，可各自开启独立字体
  - 集成 SMTC 系统媒体传输控件
  - 显示专辑原始封面与时间轴

- 🗃️ **数据与基础能力**
  - SQLite 存储音乐库与播放列表数据
  - [官方 Agent Skill 与可选 MCP 接口](docs/Agent曲库自动化接口设计.md#14-阶段-d-官方-skill-与-mcp) 支持查询、补全缺失标签、补充缺失的翻译、音频识词、播放列表/M3U8/远程同步、播放控制、听歌统计、收藏与多版本、着色器管理、曲库维护、在线调整播放器设置和批量撤销。默认启用「数据库只读」。
  - 单实例运行，二次启动会激活已有窗口；窗口最小尺寸保护

### 用 Agent 整理本地曲库

在「设置 → 常规 → 命令行与 MCP 访问」中选择三档权限（默认「数据库只读」，无需手动开启）：`数据库只读` / `数据库读写操作` / `允许写入文件`。安装包随附 `sincerus-cli.exe`、[官方 Skill](skills/sincerus-library/SKILL.md) 和可选的本地 MCP 服务（`sincerus-cli.exe mcp --access read|export|write`，分别提供 70 / 79 / 151 个工具），其中 126 个工具提供双模入口。部分设置、着色器诊断、缓存清理和同步状态只允许离线查看已保存的数据或执行部分操作。MTP 需要运行播放器。用 `sincerus-cli.exe capabilities --available` 查看当前可用命令。使用 settings get --view saved 核对保存值，离线修改限于启动页和默认列表。shaders diagnostics --static 可检查清单。歌词支持来源检查、导入、校时和音译。显式请求 app start 或 playback play/start --launch 可启动播放器，运行时可检查输出设备与 DSP。退出后可查询听歌统计、歌单、收藏和歌曲版本，浏览艺人、专辑和目录，或用 `library doctor` 分页体检。可通过 `analysis missing` 检查特征，使用 `recommend personal` 获得本地推荐，或用 `playlists generate --name Jazz --genre Jazz` 预演歌单。保存规则需要二档，自动更新需要运行播放器。二档可预演本地封面和头像变更，使用 `library backup --request-id R` 在受管目录备份主库，再用 `jobs get J` 核对。离线清理仅限 CLI 音频。文件和图片查重、跨页检查丢失文件时，可在包内临时目录保留加密进度，最多 16 个会话，6 小时过期。二档可在退出后整理本地歌单、收藏与首选版本，也可导入或导出 M3U8。使用 `--dry-run` 预演，确认后带 `--if-revision` 和 `--request-id` 提交。退出后可导入新媒体与 CUE、核实远程缓存、重试音频分析或扫描已登记的目录。联网访问远程服务需明确加 --network allow。用 convert 或 devices sync-preview 预演转码与传输，确认后以三档权限执行，用 jobs get 查看结果。展开设置项可一键复制 Skill 安装提示词、MCP 配置和 14 类预设提示词（含曲库体检、补全缺失标签、补充缺失的翻译、音频识词、纠正/分组、批次续做与撤销、数据库压缩、播放器设置、编写背景着色器、创建与整理歌单、播放控制与队列、听歌统计与音质画像、收藏与多版本整理、曲库巡检与维护）。

- **检索与过滤**：`tracks list` 支持 `--search <关键词>`（按标题、艺术家、专辑或文件路径不区分大小写匹配）和 `--missing <字段>` 筛选，支持 `lyrics missing` / `lyrics export` 导出缺失译文；普通本地曲目（FLAC、WAV、M4A、OGG、WavPack、DSF 等）均可查询和修改曲库信息。CUE 分轨暂不参与 CLI 操作。
- **权限与安全**：三档权限均持续有效（无 24 小时到期），单次授权配额 50,000 项 / 256 MiB。「数据库读写操作」包含导出原词及所有仅改数据库的补缺、纠正、改组、补读标签、译文与撤销（直接执行并保留完整撤销记录，译文独立保存于 `LyricsTranslation` 并在播放时合成展示、歌曲信息页提示已通过 CLI 补全）；切换至「允许写入文件」后方可执行本地 FLAC / MP3 音频标签写回，始终保留同目录 `.bak` 原件用于恢复。

```powershell
# 查看状态与检索曲目
sincerus-cli.exe library status
sincerus-cli.exe library compact --dry-run
sincerus-cli.exe tracks list --search "audiotest1" --limit 50
sincerus-cli.exe tracks list --missing composer,year --limit 20
sincerus-cli.exe lyrics missing --target zh-CN
```

详见[命令速查](skills/sincerus-library/references/commands.md)与[架构与接口设计](docs/Agent曲库自动化接口设计.md#15-纠正改组与音频文件写回)。

## 🎵 音频输出模式

针对不同音质需求提供多种专业音频输出方案：

- **WASAPI 独占模式**
  - 推送/事件两种驱动方式，绕过系统混音，降低延迟与干扰
  - 独占格式自动协商与缓冲对齐重试
  - 同格式换曲零设备交互，无缝交接

- **WASAPI 共享 / DirectSound 模式**
  - 源格式直传，采样率与声道转换交给音频引擎
  - 跟随系统默认设备切换、输出格式变更与设备拔插，播放中静默换输出不中断

- **DSD 输出**
  - DSD DoP（独占模式下封装为 PCM 帧输出）
  - DSD Native（通过 ASIO 原生位流输出）

- **ASIO 支持**
  - 原生 ASIO 输出，自动枚举驱动并协商缓冲与采样率
  - 支持 ASIO 原生 DSD 扩展（LSB1/MSB1/NER8）

- **可靠性**
  - 输出失效看门狗自动恢复（保持播放进度），设备热插拔/格式变更不中断聆听
  - 曲尾按设备管线真实排空判定结束、进度扣除待播缓冲——不截尾音、不提前切歌
  - 设备选择使用稳定端点 ID，插拔导致设备列表重排后不会错选输出设备

## 🖼️ 软件截图

<img src="doc/img/zh/playback.png" width="100%" alt="播放详情页与逐字歌词">

<img src="doc/img/zh/library-home.png" width="49%" alt="首页推荐"><img src="doc/img/zh/library-albums.png" width="49%" alt="专辑浏览">

<img src="doc/img/zh/library-album.png" width="49%" alt="专辑详情"><img src="doc/img/zh/library-sources.png" width="49%" alt="本地与远程音乐来源">

<img src="doc/img/zh/library-quality.png" width="49%" alt="曲库音质标记"><img src="doc/img/zh/library-spectrogram.png" width="49%" alt="整曲声谱图与播放游标">

<img src="doc/img/zh/audio-output.png" width="49%" alt="音频输出设备与模式"><img src="doc/img/zh/dsp-equalizer.png" width="49%" alt="十段均衡器与合成频响">

<img src="doc/img/zh/dsp-convolution.png" width="49%" alt="卷积校正曲线编辑器"><img src="doc/img/zh/dsp-loudness.png" width="49%" alt="响度归一化与目标响度">

<img src="doc/img/zh/playback-translation.png" width="49%" alt="逐字歌词与双语译文"><img src="doc/img/zh/playback-shader.png" width="49%" alt="实时着色器背景">

<img src="doc/img/zh/desktop-lyrics.png" width="49%" alt="悬浮桌面歌词"><img src="doc/img/zh/taskbar-lyrics.png" width="49%" alt="任务栏歌词与实时频谱">

<img src="doc/img/zh/listening-stats.png" width="49%" alt="播放统计"><img src="doc/img/zh/listening-report.png" width="49%" alt="年度听歌报告">

<img src="doc/img/zh/library-search.png" width="49%" alt="跨音源搜索歌曲"><img src="doc/img/zh/library-source-filter.png" width="49%" alt="按音源筛选曲库">

<img src="doc/img/zh/playback-queue.png" width="49%" alt="播放队列"><img src="doc/img/zh/audio-transitions.png" width="49%" alt="曲间过渡与淡入淡出">

<img src="doc/img/zh/library-versions.png" width="49%" alt="同一首歌的多个版本"><img src="doc/img/zh/lyrics-sources.png" width="49%" alt="歌词来源优先级">

<img src="doc/img/zh/listening-report-preview.png" width="49%" alt="年度听歌报告预览"><img src="doc/img/zh/audio-convert.png" width="49%" alt="转码格式菜单">

## ❓ 常见问题（FAQ）

<details>
<summary><b>Sincerus 溯音和「原音 HQ 播放器」是什么关系？</b></summary>

「原音 HQ 播放器」现已正式更名为 **Sincerus 溯音**（英文名 Sincerus），原用户数据和协议 `originalsoundhqplayer://` 保持兼容，由 Sennpai Studio 持续开发维护。
</details>

<details>
<summary><b>Sincerus 溯音支持真正的 Bit-Perfect（比特完美）输出吗？</b></summary>

支持。通过 **WASAPI 独占模式**（Push/Event）或原生 **ASIO** 驱动，可直接绕过 Windows 系统混音器与 SRC 重采样；同时支持 **DSD DoP / ASIO Native** 位流输出。音频管线全程使用 float64 高精度处理，24-bit 源在关闭音效时位透明直通，并在播放页/常规设置实时显示实际输出设备、模式与格式。
</details>

<details>
<summary><b>免费版和 Microsoft Store 完整版有什么区别？</b></summary>

Microsoft Store 版提供全功能免费试用，试用结束后可一次性买断完整版（无订阅，自动接收更新）。GitHub Release 与自行构建版本可长期免费播放本地音乐，并包含均衡器、MQA 识别徽标、响度归一化、统一前级、Crossfeed 等基础 DSP。完整版解锁 **5 项高级功能**：卷积校正（含 4,796 份 AutoEQ 与 WAV IR 绑定）、DSD DoP/Native 位流输出、MQA Core 软件首次展开、5.1 多声道 PCM 和 Atmos HDMI 位流直通。
</details>

<details>
<summary><b>支持连接 NAS 或自建音乐服务器吗？</b></summary>

支持。可将 **WebDAV**（NAS、Alist/OpenList）、**Jellyfin**、**Navidrome** 和**飞牛音乐**与本地文件放进同一曲库，支持按音源筛选、HTTP Range 断点续播、边播边缓存离线听、同名专辑跨来源合并，以及收藏/歌单/播放状态同步。
</details>

<details>
<summary><b>如何为耳机自动应用 AutoEQ 和卷积校正？</b></summary>

完整版下，从播放栏打开「均衡器与校正 → 耳机校正」，搜索你的耳机型号并选择兼容目标曲线（离线内置 4,796 份测量、22 个来源、40 条目标曲线），预览合成频响与输出预览后一键应用，也可导入自己的 WAV 脉冲响应（IR）并绑定到指定输出设备，插拔或切换 DAC/耳机时自动生效。
</details>

<details>
<summary><b>支持用 AI Agent 整理本地曲库和翻译歌词吗？</b></summary>

支持。安装包自带 `sincerus-cli.exe`、官方 Skill 和本地 MCP 服务（按只读/读写/文件写入三档权限提供 70/79/151 个工具），可协助查重、体检、补全缺失标签、补充歌词译文、管理歌单与播放控制；此外播放器内置自定义 LLM 歌词翻译设置，可接入在线或本地模型。
</details>

<details>
<summary><b>本地音乐文件和隐私数据会被上传吗？</b></summary>

不会。Sincerus 无需注册开发者账号、无广告投放，本地曲库、音频文件和播放记录均保存在本机；详见 [隐私政策](policy.md)。
</details>

## ✍️ 贡献与构建

欢迎提交 Issue 与 Pull Request。

### 从源码构建

**前置条件**

- [.NET 11 SDK](https://dotnet.microsoft.com/)（主程序与播放进程均以 Satori GC 发布，对应的 MSBuild SDK 由 NuGet 自动还原）
- Windows 10 19041 或更高版本
- Visual Studio 2026 及以上，需安装 WinUI 工作负载

**构建步骤**

1. 克隆仓库：
   ```bash
   git clone https://github.com/Johnwikix/Sincerus.git
   ```
2. 安装私有包 `Microsoft.Windows.CsWinRT 2.3.2-prerelease.261026.1-nogcpressure`：项目引用的是作者自行修改的版本，未发布到任何 NuGet 仓库，需从 [CsWinRT Release 页面](https://github.com/Johnwikix/CsWinRT/releases/tag/2.3.2-prerelease.261026.1) 下载 `Microsoft.Windows.CsWinRT.2.3.2-prerelease.261026.1-nogcpressure.nupkg`，放入本地任意文件夹（如 `C:\nuget-local`）作为本地 nupkg 仓库，并将其注册为 NuGet 包源后再还原：
   ```powershell
   dotnet nuget add source "C:\nuget-local" --name local
   ```
   也可在 VS「工具 → NuGet 包管理器 → 程序包管理器设置 → 程序包源」中添加。下节命令行构建同样依赖此步骤。
3. 在 Visual Studio 中打开 `WinUIMusicPlayer.sln`，还原 NuGet 包
4. 按 `Ctrl+Shift+B` 构建解决方案
5. 按 `Ctrl+F5` 启动调试

### 命令行构建并部署 Release（无需 Visual Studio）

只安装 .NET 11 SDK 时，可用 dotnet CLI 完成与 VS「运行 Release」等效的构建和部署：

```powershell
# 1. 构建 Release 部署布局（路径中的 TFM 段随 TargetFramework 变化）
$layout = "bin\x64\Release\net11.0-windows10.0.26100.0\win-x64"
dotnet build WinUIMusicPlayer.csproj -c Release -p:Platform=x64

# 2. 补齐 Content 资源（应用图标/磁贴、默认封面、UpdateNotes.json 等默认不进入构建输出，
#    VS 部署时会自动完成这一步）
Copy-Item Assets\*.png, Assets\icon.ico "$layout\Assets\" -Force
Copy-Item UpdateNotes.json $layout -Force

# 3. 将构建产物注册到系统，等效于 VS 的部署步骤（需在 Windows 设置中开启开发者模式）
Add-AppxPackage -Register "$layout\AppxManifest.xml"
```

- 注册指向构建输出目录：重新构建（并重复第 2、3 步）后再次启动即运行新版本；清单版本号变更后需重新注册
- 应用出现在开始菜单可直接启动；移除注册：`Get-AppxPackage SennpaiStudio.528762A6196EF | Remove-AppxPackage`
- 应用正在运行时重新注册，追加 `-ForceApplicationShutdown` 参数
- 如需可分发的安装包（.msix），在第 1 步追加 `-p:GenerateAppxPackageOnBuild=true`，包输出于仓库 `AppPackages\` 目录（安装前需自行签名）

> **架构提示**：音频播放由独立进程 `External\AudioPlayer`（FFmpeg + 自研
> WASAPI/ASIO 互操作，NativeAOT 单文件，仓库内 `Player\AudioPlayer.exe` 为发布
> 产物暂存）承担，与主程序经共享内存 IPC 通信。引擎细节见
> [External/AudioPlayer/README.md](External/AudioPlayer/README.md)。

## 💰 赞助

如果溯音对你有帮助，欢迎请作者喝杯咖啡 ☕ 你的支持是项目持续维护与更新的动力！

**[爱发电](https://afdian.com/a/SennpeiStudio)** · 支付宝 / 微信收款码：

| 支付宝 | 微信 |
| :---: | :---: |
| <img src="doc/img/donation/alipay.png" width="240" alt="支付宝收款码"> | <img src="doc/img/donation/wechat.png" width="240" alt="微信收款码"> |

## 💖 依赖与致谢

### 第三方库

| 库 | 用途 | 许可证 |
| :--- | :--- | :--- |
| [H.NotifyIcon.WinUI](https://github.com/HavenDV/H.NotifyIcon) | 系统托盘图标 | MIT |
| [WinUIEx](https://github.com/dotMorten/WinUIEx) | WinUI 窗口功能扩展 | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MVVM 框架 | MIT |
| [DevWinUI](https://github.com/ghost1372/DevWinUI) | 本地移植的滚动、阴影控件及轮播动效 | MIT |
| [atldotnet（z440.atl.core）](https://github.com/Zeugma440/atldotnet) | 多种音频格式元数据读取 | MIT |
| [FFmpeg](https://ffmpeg.org/)（9.0.1 音频最小化构建） | 音频解码/重采样/转码（主程序与播放进程共用同一套 DLL） | LGPL-2.1+ |
| [FFmpeg.AutoGen](https://github.com/FFmpeg/FFmpeg.AutoGen) | FFmpeg 的 .NET 绑定 | MIT |
| [Satori GC](https://github.com/hez2010/Satori) | .NET 11 实验性 GC（主程序与播放进程发布使用） | MIT |
| [WavPack](https://www.wavpack.com/) | WavPack / WavPack-DSD 解码（原生库） | BSD-3-Clause |
| [Lyricify.Lyrics.Helper](https://github.com/WXRIW/Lyricify-Lyrics-Helper) | 歌词搜索与解析 | MIT |
| [Isolation](https://github.com/Storyteller-Studios/Isolation) | 着色器流体背景 | MIT |
| [Microsoft.PinYinConverter](https://github.com/stanzhai/MsPinyinConverter) | 拼音转换 | MIT |
| [ZLinq](https://github.com/dotnet/ZLinq) | 零分配 LINQ | MIT |
| [sqlite-net-pcl](https://github.com/praeclarum/sqlite-net) | SQLite ORM | MIT |
| [Serilog](https://serilog.net/) | 结构化日志 | Apache-2.0 |
| [Microsoft.Graphics.Win2D](https://github.com/microsoft/Win2D) | 2D 图形渲染 | MIT |

### 代码参考

- [BetterLyrics](https://github.com/jayfunc/BetterLyrics)
- [WindowsMusicPlayer-TheUntamedMusicPlayer](https://github.com/LanZhan-Harmony/WindowsMusicPlayer-TheUntamedMusicPlayer)
- [HyPlayer](https://github.com/HyPlayer/HyPlayer)
- [DevWinUI](https://github.com/ghost1372/DevWinUI)
- [AF Media Bar](https://github.com/Fervent-Tempo/AF-Media-Bar)

## 📄 许可证

本项目基于 [GNU AGPL-3.0 许可证](LICENSE) 授权。

## 📬 联系方式

- 问题反馈交流 QQ 群：一群 `1009034363`，二群 `1033738779`
- 邮箱：[dannypan9709@foxmail.com](mailto:dannypan9709@foxmail.com)

## 🗂️ 数据存储

应用程序数据存储位置：

- 用户数据：`%userprofile%\documents\OriginalSoundPlayer`
- 所有[插件](docs/PluginGuide.md)统一放在 `%userprofile%\Documents\OriginalSoundPlayer\Plugins` 下。按类型选择 `Lyrics`（自动歌词）、[`Audio`（音效）](docs/AudioPluginGuide.md)、[`Sources`（音乐来源）](docs/MusicSourcePluginGuide.md) 或 [`Shaders`（背景着色器）](docs/ShaderBackgroundPluginGuide.md)。
  - [音效示例](docs/AudioPluginSamples/) 包括四个独立插件（耳机测量、目标曲线、个人均衡器、快速音效）和 [Studio 综合插件](docs/AudioPluginSamples/studio/)。将所需示例的整个文件夹复制到 `Plugins\Audio` 下并重启播放器，五个示例可以同时使用。
- 升级时，请将使用当前 schema 3 的音乐来源插件安装到 `OriginalSoundPlayer\Plugins\Sources`，将 `OriginalSoundPlayer\ShaderBackgrounds` 中需要的插件文件夹复制到 `OriginalSoundPlayer\Plugins\Shaders`。播放器只读取新目录，不会自动迁移文件。详见[升级说明](docs/PluginGuide.md#从旧版升级)。
- 响度分析缓存：`%LOCALAPPDATA%\WinUIMusicPlayer\LoudnessCache`（Store 打包安装时经 MSIX 虚拟化重定向至 `%LOCALAPPDATA%\Packages\<包家族名>\LocalCache\Local\` 下的同名目录）

### 曲库迁移备份与恢复

旧曲库第一次用新版打开，以及今后需要大规模改表或重写数据时，播放器会在曲库目录的 `Backups` 子目录创建完整的 SQLite 快照。默认位置是系统“文档”下的 `OriginalSoundPlayer\DataBase\Backups`。使用应用本地目录的曲库在对应目录保存备份，启动日志会记录完整路径。文件名中的 `v0-to-v1` 表示从引入统一版本号之前的曲库升级至第 1 代。文件名末尾是快照的 SHA-256，可用 PowerShell 的 `Get-FileHash -Algorithm SHA256` 核对文件内容。

曲库结构每升级一代（歌曲版本归组、USB 发送台账、标签缓存等）都会生成对应代次的快照，`v2-to-v3` 即表示第 2 代升级至第 3 代，因此 `Backups` 目录中可能出现多份不同代次的文件。

快照包含当时已提交的曲目、收藏、歌单、歌词、播放历史等主库数据。音频文件、外部封面、独立缓存和设置文件需单独保存。备份按迁移保留，确认新版曲库正常后可自行归档或清理；迁移中断时请保留对应快照供下次启动校验和续迁。首次从旧文件导入时，磁盘需要同时容纳一份完整快照和一份新版工作库。

**恢复到迁移前**

1. 完全退出播放器。从日志或备份目录找到对应的 `MusicDatabase.v…-to-v….….db`。
2. 将当前活动库 `MusicDatabase.song-v1.db` 连同同名的 `-wal`、`-shm`、`-journal` 文件（如有）一起移至另一个空目录，保留升级后新增的资料。
3. 复制选定的备份到曲库目录，副本命名为 `MusicDatabase.song-v1.db`。启动当前版会从恢复点重新执行适用的迁移。若要退回歌曲版本功能之前的播放器，它读取的是 `MusicDatabase.db`，请使用保留的旧库或对应年代的快照，同样先移走被替换库及其日志文件。

---

<div align="center">
  <sub>由 Sennpai Studio 用 ❤ 制作</sub>
</div>