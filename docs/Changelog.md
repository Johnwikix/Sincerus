## 2027-01-02 联合审查修复：在线封面缓存失效与重解析点安全、队列排空及发现页/解封装边界问题

- `Services/WebDavLibraryService*.cs`、`Services/StartupCoordinator.cs`、`Utils/CoverLoadQueue.cs`、`Utils/ToolUtils.RemoteCovers.cs` 新增同步事件 `OnlineCoversInvalidated` 与在线纪元（`_onlineCacheEpoch`）并在入队、解码、UI 派发全链路校验，防止音源撤权或配置变更时投递过期在线封面；在线权限校验纳入队列并发限流（4 槽）、同请求去重与 `ShutdownAsync` 排空，并发同键曲目复用热像素/缩略图，损坏的在线原图缓存自动剔除并回退上游恢复。
- `Services/WebDav/WebDavCachePaths.cs`、`Helper/CoverDiskMaintenance.cs`、`Helper/PlaybackCoverCache.cs`、`Helper/CoverEncodedData.cs`、`Model/AppSettings.cs` 严格限定在线缩略图归属为规范 `od2_<64hex>_{1..1280}.bmp`（避免清理/配额淘汰误删无关 `.bmp`），全路径拦截缓存目录与文件的重解析点/Junction，按 `AppSettings.CacheRevision` 阻断 `A → B → A` 缓存迁移后的旧代回写，并在缩略图原图回退路径执行 8 MiB `OnlineCatalogCoverLimit` 上限。
- `View/DiscoverPage.xaml(.cs)`、`View/Controls/MusicCoverControl.xaml.cs`、`View/Controls/DownloadBadge.cs`、`Utils/CoverScrollViewport.cs`、`View/SubView/AddPlayListDialog.xaml.cs` 为收藏电台 `PinnedRows` 补齐 `SetRealized` 回收清理，修正 `ShowPreviewThumbnail` 借用位图释放顺序，为下载徽章补充卸载取消与候选录音续扫，优化宿主定向通知为 `HashSet` 与复用缓冲区，并强化选择器模式单次使用守卫。
- `AudioConverters/FFmpegAudioConverter.cs`、`Libraries/FFmpeg/x64/BUILD_INFO.txt`、`_tools/SourcePluginRegression/Program.cs` 补齐本地探测/转码 `format_whitelist` 的 `matroska,webm` 支持、修正 FFmpeg 构建说明，并让 `SourcePluginRegression` 对已退役的 `--lx-catalog` 及未知参数明确报错退出（退出码 2）；同步扩充 `SmtcCoverRegression`、`StatsCoverUiRegression`、`DiscoverUiRegression` 对应回归用例。

## 2027-01-02 修复首页与发现页封面首次淡入动画，新增在线封面独立缩略图缓存并优化发现页滚动卡顿

- `Helper/FadingCoverPresenter.cs`、`View/Controls/MusicCoverControl.xaml.cs` 在首次加载（`Image.Source == null` 且采用居中裁切）时回退检查父容器有效尺寸，恢复首页卡片/侧边图与发现页封面的首次淡入过渡；`DiscoverLayoutView.xaml`、`DiscoverPage.xaml`、`DiscoverDetailBar.xaml`、`DiscoverPage.Video.cs` 补全 `EnableFadeTransition="True"`，默认模板回收时同步 `SetRealized` 并保留圆角裁切对象至真正卸载。
- `Services/WebDav/WebDavCachePaths.cs`、`Helper/CoverDiskMaintenance.cs`、`Helper/CoverEncodedData.cs`、`Services/WebDavLibraryService*.cs`、`Utils/CoverRequest.cs`、`Utils/ToolUtils.RemoteCovers.cs`、`Utils/CoverLoadQueue.cs`、`Services/StartupCoordinator.cs` 为在线发现页封面新增独立缩略图缓存目录 `<MusicCoverCache>\WebDav\OnlineThumbnails`、带来源权限校验的独立内存像素缓存与首下即解单次 WIC 解码路径，纳入配额淘汰与手动清空管理，并在音源变更/重载时清理在线内存缓存。
- `Utils/CoverScrollViewport.cs`、`Utils/LibraryCoverScope.cs`、`Utils/VisibleCoverLoader.cs`、`View/DiscoverPage.xaml.cs`、`View/DiscoverPage.Layout.cs` 将新挂载卡片的宿主可见性检查改为定向单播，启用发现页快速滚动节流、低优先级位图派发、按需边缘色计算与受限 `WriteableBitmap` 复用池（切源/卸布局时立即清空）。
- `View/Controls/DownloadBadge.cs`、`View/Controls/DiscoverLayoutView.xaml.cs`、`View/SubView/AddPlayListDialog.xaml.cs` 合并下载徽章后台检查并复用自定义布局操作槽按钮，同时在歌单选择弹窗关闭后解绑事件委托避免多轮 WinRT 引用环延迟回收；补充 `HomeUiRegression`、`StatsCoverUiRegression`、`SmtcCoverRegression`、`DiscoverUiRegression` 对应回归用例。

## 2027-01-02 内置 FFmpeg 启用 Matroska/WebM 解封装支持

- `build/ffmpeg-network.sh`、`Libraries/FFmpeg/build-audio-net.sh`、`Libraries/FFmpeg/build-audio.sh` 在 `--enable-demuxer` 中启用 `matroska`（`matroska,webm`）。
- 使用 FFmpeg `n9.0.1` 源码重新构建并更新 `Libraries/FFmpeg/x64/avformat-63.dll`（同步更新 `BUILD.md`、`BUILD_INFO.txt`），使音频内核、频谱/MIR 分析及 FFmpeg 元数据探测能够按容器魔数识别并解码 Matroska/WebM 音频（含扩展名误标为 `.mp3` 的 WebM/Opus 文件）。

## 2027-01-02 移除仓库内置 LX 示例并更新外部来源插件指引

- 删除 `docs/SourcePluginSamples/lx-online/`（已迁出为独立仓库 `SincerusLX`），`docs/SourcePluginSamples/` 仅保留 `openlist` 示例。
- `README.md`、`README.en.md`、`docs/MusicSourcePluginGuide.md`、`docs/PluginGuide.md` 补充 `SincerusSiren`（塞壬唱片）与 `SincerusLX` 独立仓库链接。
- `_tools/SourcePluginRegression/SampleChecks.cs`、`DownloadChecks.cs`、`Program.cs` 移除对 `docs/SourcePluginSamples/lx-online` 的路径依赖，保留指南清单/UI v1 校验、OpenList 示例检查与 v3/UI 降级回归覆盖。

## 2027-01-01 发现页识别并优先播放本地录音

- `LocalRecordingResolver.cs`、`LocalRecordingMatch.cs` 在收藏关联的歌曲内按录音码或完整标签与时长筛选可用文件，排除歧义、已拆分和已退役版本。
- `DownloadBadge.cs`、`DiscoverPresenter.cs`、`DiscoverPage.xaml`、`DiscoverLayoutView.xaml`、`MusicActionProjection.cs` 和七种语言资源复用列表查询，曲库副本显示已下载及本地音质，标记独立于来源的下载能力。
- `PlaybackCoordinator*.cs`、`PlaybackQueueState.cs` 在自动音质下为点播、队列和智能过渡优先选用匹配录音，保留原在线出现项，文件不可用时回退原来源，尊重指定版本、来源和音质。
- `SavePlayState.cs`、`PlaybackStatePersistence.Online.cs`、`MusicDatabaseService.cs` 在队列快照保留录音码和单曲音质，兼容旧快照，重启播放时重新匹配。

## 2027-01-01 跨来源收藏识别与歌曲版本管理

- `Services/MusicActions`、`SongVersionStore.Automatic.cs` 优先沿用来源映射，按录音标识或完整标签与时长批量识别未入库单曲，写入时重新核对歌曲，尊重手动拆分，同插件的独立账号不借用对方的在线收藏。
- `LibraryDatabaseMigration*.cs`、`Automation/Protocol.cs`、`Music.cs`、`MusicDatabaseService.Scanning.cs`、`ToolUtils.cs` 将曲库与 CLI 支持版本同步到 v35，记录可选 ISRC 和显式清理状态。同路径新文件不复用已清理版本，保留旧收藏、歌单、历史和歌词。
- `WebDavLibraryService*.cs`、`LibraryQueries.cs`、`MusicDetailControl.xaml`、`MusicDetailsViewModel.cs` 默认隐藏不可用副本，可展开管理。来源恢复后沿用原有偏好，全部不可用时保留代表项，首次切换版本也能共享已加载的歌词草稿。
- `SourcePlugins/AccountProjection.cs` 直接按声明字段取最后一个值，减少重复 JSON 键处理的临时分配，保留状态与账号身份字段的唯一性校验。

## 2027-01-01 修复音乐来源页外部导入行图标缺失与标题偏上

- `View/AddFolderPage.xaml` 为外部导入虚拟行补充与本地文件夹及远程来源一致的 40×40 非交互式导入图标徽章（`&#xE8B5;`），并通过 `BindUtils.NonEmptyTextVisibility(Path)` 折叠空路径文本，使标题在卡片内垂直居中对齐。
- `_tools/FolderBrowserUiRegression` 补充生产 `AddFolderPage` 外部导入行图标对齐、空路径折叠、垂直居中、卡片等高及 500×540 窄窗布局回归校验。

## 2027-01-01 修复账号读取接口因上游嵌套重复 JSON 键失败

- `Services/SourcePlugins/AccountApi.cs`、`SourceAccountProfile.cs`、`AccountProjection.cs`、`AccountPlaylistPicker.cs` 放宽账号读取响应的整树重复键解析，改为对状态码、身份/归属、订阅状态、写入回执与投影输出逐项执行唯一性/去重校验，避免上游非关键字段重复键（如网易云 `updateFrequency`）导致个性化推荐回退。
- `_tools/SourcePluginRegression/SourceAccountChecks.cs` 补充嵌套重复键兼容与状态码/身份重复键拒绝回归用例。

## 2027-01-01 修复下载写标中断清理、封底保留与歌词插件限流

- `MusicDownloadTagWriter.cs` 在复制中断时清理本次创建的暂存文件，替换正面封面时保留其他图片，跳过不可写文件的元数据请求，隔离内嵌歌词解析失败。
- `LyricsPlugin.cs`、`LyricsPluginTransport.cs` 按原排序只保留前 32 个候选目录，同一域名的并发限流取较晚的重试时间。

## 2027-01-01 发现页与已下载的本地版本共享收藏

- `PluginDownloadStore.cs`、`MusicDownloadBackend.cs`、`DownloadBadge.cs` 按点播来源和曲目 ID 核对实际下载文件，兼容旧记录，支持稍后扫描入库。
- `DownloadLinkService.cs`、`DownloadVersionLinks.cs`、`MusicDatabaseService.OnDemand.cs` 将已入库文件与对应在线版本关联到同一首歌，保留收藏、用户首选和手动拆分。仅下载不会导入歌曲，也不修改来源账号收藏。

## 2027-01-01 在线音源下载自动写入音乐标签、封面与歌词

- `Services/RemoteSources/MusicSourceModels.cs`、`Services/SourcePlugins/SourcePluginManifest.cs`、`JintMusicSourceProvider.cs`、`OnlineTrackProjection.cs`、`MusicDatabaseService.OnDemand.cs` 扩展点播条目与 `resolveDownload.tags` 的可选标签字段（专辑艺术家、流派、音轨号、碟号、年份、封面与歌词）。
- `Services/MusicDownloadTagWriter.cs`、`MusicDownloadTransfer.cs`、`MusicDownloadBackend.cs` 在提交 `ondemand`（或显式提供 `tags`）下载前，自动合并曲目/`getTrack`/专辑详情、封面与歌词并通过 ATL 原子写入音频标签，保留 `tree` 来源（如 OpenList）原始文件不变，并由 `PluginDownloadStore` 记录写标后的文件大小与时间戳。
- `docs/SourcePluginSamples/lx-online/kuwo.js` 补全 `trackNumber`、`year` 与专辑 `albumArtist` 提取；更新 `docs/MusicSourcePluginGuide.md` 与 `_tools/SourcePluginRegression` 回归用例。

## 2027-01-01 修复发现页插件插画显示为占位图

- `MusicSourcePluginService.cs` 启用和重新加载来源时保留扫描阶段校验的本地封面资源表。

## 2027-01-01 音乐来源支持播放器内扫码登录

- `SourceAccountProfile.cs`、`AccountApi.cs`、`SourcePluginManifest.cs` 新增可选的 v4 账号声明、受限读取和会话缓存，保留 v3 插件协议。
- `WebDavConnectionDialog.xaml`、`WebDavConnectionViewModel.cs`、`WebDavLibraryService.Providers.cs` 支持扫码、取消、退出和按来源保存凭据，旧版外部配对来源升级时需首次扫码并重新确认权限。
- `AccountPlaylistPicker.cs`、`OnlineDiscoveryService.Requests.cs`、`JintMusicSourceProvider.cs` 支持播放器内确认并写入在线歌单，以及读取校验过的插件插画。

## 2027-01-01 修复音源播放续签、下载与发现页返回

- `LyricsLoader.cs`、`LyricsPlugin*.cs` 保留在线曲目身份，直播跳过搜词，稳定歌词插件扫描和并发限流。
- `HostHttpProxy.cs`、`WebDavCertificates.cs` 统一证书固定与连接地址校验，支持有界解压、媒体类型及同源 307/308 正文重放。
- `RemoteReadSession.cs`、`OnlinePlaybackResolver.cs`、`ExpiringStreamOpener.cs` 等区分禁用拖动与跳过探测，修复重认证降档，续签锁定原档并统一拒绝 HLS 和非 GET 媒体。
- `OnlineAudioQuality.cs`、`PluginDownloadStore.cs`、`Discover*.cs`、`DownloadBadge.cs` 保留自定义音质排序，统一嵌套安装下载目录，按能力提供下载并恢复多个货架。
- `docs/SourcePluginSamples`、插件指南及 `_tools` 同步示例、协议参考、发布夹具、资源门禁和回归用例。

## 2026-12-31 稳定发现页顶栏和首页返回布局

- `View/DiscoverPage.xaml`、`DiscoverPage.Layout.cs` 固定常规宽度下的来源和音质选择器，窄屏按可用宽度收缩、换行。
- `View/DiscoverPage*.cs`、`View/Controls/DiscoverShelf.xaml(.cs)` 用 ScrollViewer 恢复横排位置，避免自定义首页重复构建，默认和自定义首页返回时先恢复滚动、货架和焦点再显示结果。
- `_tools/DiscoverUiRegression/MatrixSurfaceChecks.cs`、`MatrixRouteChecks.cs`、`DiscoverRowChecks.cs` 实测菜单展开、音质切换、七语文案和滚动返回后的首帧布局。

## 2026-12-31 全局在线播放音质回退与播放接口下载

- `Model/OnlineAudioQuality.cs`、`SaveSettings.cs`、`State/GeneralPreferencesState.cs`、`Services/SettingsCoordinator.cs`、`Services/Online/OnlinePlaybackResolver.cs`、`Services/RemoteSources/OnlineQualityFallback.cs`、`Services/WebDavLibraryService.Providers.cs` 新增并持久化全局在线播放音质偏好（自动、FLAC 24-bit、FLAC、320 kbps、128 kbps；旧配置默认自动），在线点播、已入库点播与解析器均支持当前档位不可用时完整回退到最好可用音质。
- `View/DiscoverPage.xaml`、`DiscoverPage.Layout.cs`、`DiscoverPage.xaml.cs`、`ViewModel/Pages/DiscoverViewModel.cs`、`Strings/*/Resources.resw` 在发现页顶栏恢复全局在线音质选择器并适配窄屏换行与七语资源。
- `Services/MusicDownloadBackend.cs`、`ViewModel/MusicDownloadViewModel.cs` 让手动下载默认选中与当前在线播放音质匹配的档位；`docs/SourcePluginSamples/lx-online` 新增基于播放接口的 `320k`/`128k` 下载与最高可用音质回退。

## 2026-12-31 标记已下载的在线歌曲

- `DownloadBadge.cs`、`DiscoverPage.xaml`、`DiscoverLayoutView.xaml`、`MusicListRowControl.xaml`、`MainPage.xaml` 在发现页、歌曲行、当前队列和播放栏显示已下载对勾，支持七种语言提示。
- `WebDavLibraryService.Downloads.cs`、`MusicDownloadBackend.cs` 复用插件的本地下载记录。保存后通知同曲条目，切回窗口时复查已显示的图标，普通缓存不计作下载。

## 2026-12-31 插件记忆下载目录并优先播放已下载文件

- `PluginDownloadStore.cs`、`MusicDownloadBackend.cs`、`MusicDownloadViewModel.cs` 按插件记住上次选择的文件夹，在插件的 `.state` 下按来源和曲目记录下载结果，不写入曲库数据库。
- `WebDavLibraryService.Availability.cs`、`RemotePlaybackService.Gapless.cs`、`RemoteReadSession.cs` 在点播、收藏和无缝候播时优先读取对应的本地文件，文件失效时沿用原有播放流程。
- `DiscoverUiRegression`、`RemotePlaybackRegression` 覆盖跨歌曲恢复目录、取消选择、失效目录、账号隔离、离线读取及文件失效回退。

## 2026-12-31 在线音源手动下载与同源音质回退

- `Services/SourcePlugins`、`Services/RemoteSources`、`docs/MusicSourcePluginGuide.md` 增加可选的单曲下载协议，独立校验来源、下载资格和音质，保留现有插件的播放接口。
- `Services/MusicDownloadBackend.cs`、`MusicDownloadTransfer.cs` 按来源给出的顺序逐档回退，复核账号和曲目，验证传输完整性后保存。取消、失败均清理临时文件，不覆盖已有文件。
- `Controls/PlaybackMoreButton`、`View/DiscoverPage`、`DiscoverLayoutView`、`Services/MusicCommands.cs` 增加单曲下载入口。`MusicDownloadDialog` 可选择音质和目录、查看进度、取消并查看实际保存的音质。
- `docs/SourcePluginSamples/openlist` 支持有权限访问的原文件。`_tools/SourcePluginRegression`、`_tools/DiscoverUiRegression` 等补充下载授权、回退、文件保存和界面回归。

## 2026-12-31 恢复在线音源的实时频谱

- `DesktopLyrics/DesktopLyricsWindow.xaml.cs`、`ViewModel/Pages/PlayingDetailViewModel.cs` 让任务栏与播放详情页订阅远程曲目的实时频谱。沿用播放器的 PCM 分析结果，无需音源插件额外请求。

## 2026-12-31 修复点播队列恢复、底栏导航和在线歌单选择

- `Services/RemotePlaybackService.cs` 区分恢复队列与活动会话。重启、断流和无缝切回本地后，首次播放可重新开流。
- `Services/StartupCoordinator.cs`、`MusicDatabaseService.cs` 等待音源注册后再加载点播封面。临时队列校验来源身份和授权后按当前插件版本更新封面键。
- `View/MainPage.xaml`、`LibraryNavigationService.cs`、`Services/Online` 和 `DiscoverViewModel` 按当前曲目和来源打开专辑或歌手。支持已入库的点播曲目，保留本地和目录曲库导航。
- `Services/SourcePlugins`、`docs/SourcePluginSamples/lx-online` 支持从单曲详情读取歌手 ID 和专辑 ID，缺少 ID 时按原来源检索。
- `View/SubView/NativePlaylistDialog`、`NativePlaylistPickerViewModel.cs` 固定歌单弹窗内容尺寸并适配小窗口，自动读取后续歌单，添加成功自动关闭，结果不明时禁止重复提交。

## 2026-12-31 统一音源插件清单，扩展 LX 发现页

- `Services/SourcePlugins` 只接收当前 schema 3，分别检查目录曲库、媒体曲库、点播及电台、直链解析器的导出。统一执行隔离与权限批准，移除旧版清单、浏览器选歌单和错误兼容分支。
- `Services/Online` 和 `ViewModel/Pages/Discover*` 统一根节点续页和搜索能力。在线歌单改由清单声明，账号来源使用播放器原生确认。
- `docs/SourcePluginSamples/lx-online` 增加新歌榜、排行榜、歌手专辑、简介和专辑回跳，完善 VIP、封面、分区容错与播放日志。OpenList 保持目录曲库，`_tools/LxSource` 生成同一版本的清单。

## 2026-12-31 在线歌曲权限、封面与分级日志

- `Services/RemotePlaybackService*.cs` 和 `Services/PlaybackCoordinator.cs` 在点播插件确认单曲不可用时跳过该项，已收藏的在线歌曲也适用。网络或账号错误不会连续跳过队列，单次媒体请求失败不会把整源标为离线。
- `Services/SourcePlugins/HostHttpProxy.cs` 和 `Services/RemoteSources/ExpiringStreamOpener.cs` 区分匿名媒体链接失效和账号认证失败，避免撤销其他歌曲和封面正在使用的会话。
- `Services/SourcePlugins/JintMusicSourceProvider.cs` 和 `Services/WebDavLibraryService.Providers.cs` 为可用性探测传递独立原因，保留手动测试时的账号验证。
- `View/Controls/DiscoverLayoutView.xaml` 在单行副标题中显示插件提供的标记，默认布局保留原有角标。
- `Services/ApplicationLogging.cs` 为主日志增加来源类别、大小滚动和分级配置，`JintPluginRuntimePool.cs` 新增调试与错误日志，限制条数和输出内容。

## 2026-12-31 修复起播暂停、播放回执和多版本搜索

- `Services/PlaybackCoordinator.cs`、`Services/PlaybackCommands.cs` 保留首帧前暂停的曲目，连续播放与暂停按实际回执处理，取消未发出的暂停不会阻塞起播确认，暂停回执丢失后仍可恢复原曲并记录播放。CUE 失败重试保留采样区间并更新播放编号。
- `External/AudioPlayer`、`Services/IpcService.cs`、`Player/AudioPlayer.exe` 增加独立的恢复命令，重复 Play 不会反向暂停。播放器与主程序需同步更新。
- `Services/AutomationHost/PlaybackAutomationService.cs`、`Services/RemotePlaybackService.cs` 据实际控制回执报告失败或冲突，单一候选为当前曲目时禁用手动切歌。
- `Services/StartupCoordinator.cs`、`Services/ShutdownCoordinator.cs` 在来源插件启动前登记停机回调，消费者停止后再排空来源服务。
- `Services/LibraryProjectionService.cs` 统一歌曲、专辑、艺人和自动选版歌单的多版本搜索，保留来源限制，减少单版本搜索分配。
- `External/Lyricify.Lyrics.Helper` 省略缺失的可选歌手字段，兼容已有歌词 JSON。
- `Strings`、`Style/ComboBoxNMenuFlyoutStyle.xaml` 修正七种语言的歌词缓动说明和菜单快捷键列宽绑定。

## 2026-12-31 停止读取旧插件目录

- `Services/SourcePlugins`、`Services/Shaders`、`Services/Automation/SavedShaders.cs` 仅从 `Plugins\Sources` 和 `Plugins\Shaders` 加载音乐来源、背景着色器及各自的隔离记录。
- 旧 `SourcePlugins`、`ShaderBackgrounds` 目录及其内容原样保留，不自动迁移。要继续使用旧目录中的插件，请将所需插件文件夹放入对应的新目录。

## 2026-12-31 修复插件兼容性、歌词重试与音效预设同步

- `Services/PluginDirectoryWatchers.cs`、`Services/SourcePlugins`、`Services/Shaders` 在目录改名或文件保留时间戳时仍能热加载。未装完的同 ID 插件不再遮住可用旧版，播放器和命令行均检查新旧两份隔离记录。
- `Services/Lyrics/LyricsPlugin*.cs`、`LyricsOnlineSearch.cs` 按歌曲身份隔离临时曲目的无结果缓存，避免限流等待触发误熔断，支持日期格式的 Retry-After、UTF-8 BOM 和半秒进位，拒绝本地及单标签主机名。
- `Model/DspQuickPreset.cs`、`DspSettingsViewModel`、`ControlActions.cs` 同步设置页与播放栏的预设，保留小数宽度，混响限制为单声道或双声道，离线识别旧 Radio 参数。
- `Model/HeadphoneCatalog.cs` 按有序频率网格单次遍历重采样。

## 2026-12-31 统一插件目录，支持自动歌词来源排序与音效数据包

- `Services/PluginDirectories.cs`、`GeneralSettingsControl.xaml` 在「常规 → 高级」打开统一插件目录，按 Sources、Shaders、Lyrics、Audio 分类。
- `Services/SourcePlugins`、`Services/Shaders`、`Services/Automation/SavedShaders.cs` 同时扫描新旧目录，保留热加载、原隔离记录及 CLI 只读兼容。
- `Services/Lyrics`、`LyricsSettingsControl.xaml` 让自动匹配与手动检索共用可排序、可停用的在线来源。声明式插件需用户启用，旧配置保留原顺序，已有自动歌词缓存继续复用。
- `Services/AudioPlugins`、`Model/HeadphoneCatalog.cs`、`DspSettingsViewModel` 等加载耳机型号、目标曲线、均衡器和快速音效预设，保留内置选项。
- `docs/PluginGuide.md`、`docs/AudioPluginGuide.md` 说明安装、兼容性和示例。歌词与音效插件文件变更后需重启应用。

## 2026-12-31 托盘收藏菜单不再重复显示歌名

- `Controls/NotifyIconControl.xaml`、`Utils/BindUtils.cs` 让托盘收藏项只显示操作文案，保留电台固定和收藏状态未知时的提示。其他入口文案不变。

## 2026-12-31 发现页详情页头与封面动效

- `View/Controls/DiscoverDetailBar.xaml` 统一艺术家与专辑页头。封面旁显示标题、资料和播放操作，歌手名可直接打开作品页，窄窗口下操作栏移到封面下方。
- `View/DiscoverPage.xaml` 移除发现页悬浮预览，保留行内操作。首页悬浮预览和轮播继续使用原有交互。
- `View/Controls/DiscoverCardMotion.cs`、`Behaviors/CoverGridMotion.cs` 将本地网格缩放动效用于发现页横排和网格卡片，回收时还原，并遵循系统动画设置。
- `Utils/CoverScrollViewport.cs` 修复返回专辑网格后封面变空的问题。滚动容器误报未加载时，核对当前窗口的可见祖先和裁剪范围。

## 2026-12-30 发现页预览、封面与在线详情

- `View/DiscoverPage.Preview.cs`、`View/Controls/HomeSongPreview.xaml` 在发现页复用首页歌曲悬浮卡片，保留发现页原有命令。轮播图未改动。
- `ViewModel/Pages/DiscoverViewModel.cs`、`DiscoverViewModel.Layout.cs` 在提交搜索后显示分类，布局按钮图标随操作切换。
- `View/Controls/DiscoverDetailBar.cs`、`Services/SourcePlugins/JintMusicSourceProvider.cs` 支持可选的歌手与专辑资料、关联节点及只读 MV 信息。未提供详情的来源保留原布局。
- `Utils/CoverLoadQueue.cs`、`Utils/VisibleCoverLoader.cs` 在权限校验后优先读取在线封面缓存，返回详情前一页时避开网络排队，仍可见的失败请求最多重试一次。

## 2026-12-30 在播放器内选择在线歌单

- `View/SubView/NativePlaylistDialog.xaml`、`ViewModel/NativePlaylistPickerViewModel.cs` 在播放器内显示当前歌曲和可添加的歌单，支持翻页、明确选择后确认以及结果反馈。
- `Services/PlaylistPicker.cs`、`Services/Online/OnlineDiscoveryService.Requests.cs` 让支持原生选择的来源直接使用新窗口，旧来源继续使用自己的选择器。本地歌单、爱心与多选行为保持不变。
- `Services/SourcePlugins/NativePlaylistPicker.cs` 通过同一 Windows 用户的命名管道向本机助手申请单曲票据。翻页和提交前重新核对来源，提交结果未知时不重试。

## 2026-12-30 托盘菜单、发现页卡片和在线歌单

- `Controls/NotifyIconControl.xaml` 让当前歌曲与收藏项共用左边距和最大宽度，长标题显示省略号。
- `View/DiscoverPage.xaml`、`View/Controls/DiscoverLayoutView.xaml` 将卡片标题与歌手名各限制为一行，悬停显示全文，避免操作栏错位。
- `Services/PlaylistPicker.cs`、`View/SubView/AddPlayListDialog.xaml` 为支持的点播单曲加入在线歌单入口，选择在线操作不会写入本地曲库。
- `Services/SourcePlugins`、`Services/Online/OnlineDiscoveryService.Requests.cs` 支持 v3 的可选 `openPlaylistPicker` 导出，打开前复核来源和曲目身份。旧插件保留原有操作。

## 2026-12-30 发现页滚动续页与返回定位

- `View/DiscoverPage.Paging.cs`、`View/DiscoverPage.xaml` 在单源搜索和详情接近底部时自动续页，短列表自动补满，失败保留已加载内容并显示重试。首页和聚合搜索仍保留“查看更多”。
- `View/Controls/DiscoverLayoutView.xaml.cs`、`ViewModel/Pages/DiscoverLayoutPreview.cs` 只为新行创建布局数据，累计超过 200 条仍使用插件布局，单次响应限制不变。修复返回后首行封面偶尔空白。
- `ViewModel/Pages/DiscoverPresenter.cs`、`Services/Online/OnlineTrackProjection.cs` 按需创建歌曲预览，允许已滚出视口且未被其他位置使用的预览对象回收。
- `ViewModel/Pages/DiscoverViewModel.Loading.cs`、`Services/Online/DiscoveryPageCache.cs` 取消 1000 条重置，缓存保留连续的前几页，返回时从缺失页续取并恢复滚动锚点。

## 2026-12-30 修复首页悬浮卡片收起时的封面跳变

- `View/HomePage.xaml.cs`、`View/Controls/HomeSongPreview.xaml.cs` 按实际封面边缘对齐动画，矮窗口展开时居中裁切，收起时恢复原图比例和位置。
- `_tools/HomeUiRegression/HoverFrameChecks.cs`、`PreviewLayoutChecks.cs` 在普通和矮视口下逐帧核对封面与原缩略图的四条边。

## 2026-12-29 发现页导航与首页卡片悬停

- `View/DiscoverPage.xaml`、`ViewModel/Pages/DiscoverViewModel.cs` 将来源、刷新和布局合并到共用页头，移除音质下拉框，沿用自动音质。仅输入有效关键词且有多个类别时显示分类。
- `View/Controls/DiscoverShelf.xaml`、`View/Controls/DiscoverLayoutView.xaml.cs` 让横排忽略滚轮，保留按钮翻页和返回位置，统一“查看更多”的文字和箭头。
- `View/BrowseHost.cs`、`View/DiscoverPage.xaml.cs` 在发现页搜索、进入详情和返回时复用本地页面过渡，遵循系统动画设置。
- `View/Controls/FeaturedCarousel.xaml`、`View/HomePage.xaml.cs` 将轮播箭头与三张推荐卡的悬停区域分开，预览期间保持轮播暂停。

## 2026-12-29 发现页列表与翻页交互

- `View/DiscoverPage.xaml`、`View/Controls/DiscoverLayoutView.xaml` 对齐时长和操作列，收藏沿用本地红心。单击封面或双击歌曲行播放，单击歌单、专辑和歌手仍进入详情。
- `View/Controls/DiscoverShelf.xaml` 为默认和来源布局提供左右翻页按钮，隐藏横排滚动条。
- `View/DiscoverPage.Restoration.cs`、`ViewModel/Pages/DiscoverViewModel.Navigation.cs` 复用标题栏返回入口，移除重复的详情返回按钮及命令。

## 2026-12-29 洛雪酷我自定义发现页

- `docs/SourcePluginSamples/` 保留 OpenList 和 LX · 酷我音乐，后者沿用原 ID 升级至 v3，新增四个浏览分区、歌单搜索与详情，修正歌手详情，并提供六页自定义布局。已有来源仍需主动启用布局。
- `View/DiscoverPage.Layout.cs` 对齐行内搜索框和来源选择器，`View/Controls/MusicCoverControl.xaml.cs` 让歌手封面按布局要求显示为圆形。
- `_tools/SourcePluginRegression/` 覆盖分区降级、翻页、同 ID 升降级，增加可选的在线目录检查。

## 2026-12-29 统一曲目操作与发现页导航

- `Services/MusicActions/` 统一批量身份查询、按需入库、收藏和歌单编辑，按受理顺序执行，提交结果不明时先核对数据库。
- `Services/MusicActionUiService.cs` 和 `View/MainPage.xaml` 将待核实操作独立于消息提示保留。重试采用实际提交的收藏目标，新歌单编号未经确认时须重新选择，批量取消逐项汇总。
- `Services/MusicActionProjection.cs`、`Services/PlaylistPicker.cs` 和 `Strings/` 在收藏状态未知时先重读，选择目标歌单时显示已有曲目数。固定电台保留原副标题和标签。
- `Services/RemoteSources/`、`Model/SavePlayState.cs` 和 `View/SubView/WebDavConnectionDialog.xaml` 校验恢复队列的来源归属，防止旧账号曲目误交给新账号。已有个人数据的来源更换账号或服务器需另建来源。
- `Services/WebDavLibraryService.Providers.cs` 仅向点播插件提供当前清单声明的凭据字段，无密钥字段的点播会话跳过凭据库读取。
- `App.xaml.cs`、`Services/MusicDatabaseService*.cs`、`Services/LastFm/`、`Services/RemoteSync/` 复用现有数据库和账户同步流程，合并提交后的界面通知，无曲库迁移。
- `Services/MusicAction*.cs`、`Services/MusicCommands.cs`、`ViewModel/` 和 `View/` 让首页、发现、播放栏、托盘、详情和曲库共享收藏状态与操作，发现页可直接把歌曲加入歌单。
- `View/DiscoverPage.xaml(.cs)` 修复首行漏订阅及隐藏分组继续接收收藏通知的问题。释放页面时解除原生控件的集合监听。
- `ViewModel/Pages/Discover*.cs`、`View/DiscoverPage*.cs` 和 `View/MainPage*.cs` 统一发现页内和主窗口返回，恢复搜索草稿、分类、列表位置和焦点，显式切换来源重置历史。
- `Services/Online/DiscoverDataSession.cs` 和 `OnlineDiscoveryService*.cs` 按来源和访问代次核验缓存，取消过期请求，追加分页时识别重复游标并支持重试。
- `View/DiscoverPage.xaml`、`ViewModel/Pages/DiscoverActions.cs` 支持从带专辑标识的歌曲查看专辑，播放时保留分组顺序和重复歌曲的实际点击位置。
- `Services/SourcePlugins/`、`Services/RemoteSources/` 按包和脚本分别校验 v3 来源，热更新按同一版本替换，限制 Jint 池并发并回收已失效的会话。
- `Services/MusicActions/`、`Services/WebDavLibraryService*.cs` 和 `Utils/Cover*.cs` 隔离不同账号的临时封面，按权限和启用代次拒绝旧卡片操作。
- `Services/SourcePlugins/DiscoverLayout*.cs`、`View/Controls/DiscoverLayoutView.xaml` 和 `Strings/` 支持 UI v1 布局校验与原生预览。浏览型 v3 来源仅显示声明且可用的检索类别。
- `View/DiscoverPage*.cs`、`View/Controls/DiscoverLayoutView.xaml(.cs)` 和 `ViewModel/Pages/Discover*.cs` 支持单一来源定制首页、搜索、节点和歌手、专辑、歌单详情，沿用宿主搜索框、导航与曲目操作，单页异常保留已有结果并恢复默认布局。
- `ViewModel/Pages/DiscoverViewModel.Loading.cs`、`View/DiscoverPage.Layout.cs` 和 `View/Controls/DiscoverLayoutView.xaml.cs` 在搜索页返回时复用同一视口并优先显示首批结果，保留相同的分类控件，更多菜单按需创建。
- `Services/Online/DiscoverLayoutSettings.cs` 和 `DiscoverActionScope.cs` 默认关闭定制布局。可按来源切换或从布局按钮菜单全局关闭，换源、换账号或更新插件后拒绝旧卡片操作。
- `ViewModel/AppViewModel.cs`、`ViewModel/Controls/MusicDetailsViewModel.cs` 和 `Controls/PlaybackMoreButton.xaml.cs` 在启动就绪时刷新恢复曲目的收藏与歌单命令。
- `Services/PlaylistPicker.cs`、`MainWindow.xaml.cs`、`View/MainPage.xaml` 和 `Strings/` 统一歌单选择与新建，显示重复、部分成功及重试结果，取消后恢复原按钮焦点。下一首仍只修改播放队列。
- `Services/MusicActions/MusicActionService.cs` 增加独立的运维禁写开关，默认不禁用编辑，不改变播放或布局选择。
- `docs/MusicSourcePluginGuide.md` 和 `docs/SourcePluginSamples/` 提供 v3 布局协议、兼容说明和两个可独立安装的布局示例。
- `Model/AppSettings.cs` 将默认封面目录延迟到首次读取，排序或已指定封面路径时不再触发包存储访问，默认位置不变。
- `Services/WebDavLibraryService.Providers.cs` 和 `Services/RemoteSources/ExpiringStreamOpener.cs` 统一已入库在线版本重播时的来源校验和流地址更新。
- `_tools/MusicActionRegression/`、`_tools/DiscoverUiRegression/` 和 `_tools/HomeUiRegression/` 增加隔离曲库、跨页操作、取消、失败恢复及实际音频桥重播回归。

## 2026-12-29 重设发现页并对齐播放栏云图标

- `View/DiscoverPage.xaml(.cs)`、`ViewModel/Pages/DiscoverViewModel.cs` 和 `Strings/` 按来源能力显示分类页签，整合搜索与来源选择，调整浏览、结果和详情布局，补齐空结果及重试提示。
- `Services/LibraryNavigationService.cs`、`View/MainPage.xaml.cs` 允许从发现页无来源提示直接进入音乐来源管理。
- `View/MainPage.xaml(.cs)` 修复主播放栏缺少音频格式信息时云图标偏右，常规和紧凑布局均与曲目信息左对齐，同步更新 `_tools/LocalControlsUiRegression/` 布局回归。

## 2026-12-29 移除 LX 维基共享资源示例

- `docs/SourcePluginSamples/` 移除仅含三条固定录音的 `lx-commons`。已安装的副本不受影响。

## 2026-12-29 在线搜索联想与 LX 点播

- `docs/SourcePluginSamples/lx-online/` 和 `archive-audio/` 分别接入酷我与互联网档案馆的在线检索，可从歌手、专辑详情进入曲目列表。酷我插件采用 pdone 收录的杰翔脚本的酷我分支。
- `Services/SourcePlugins/`、`Services/RemoteSources/`、`Services/Online/OnlineDiscoveryService.cs` 和 `docs/MusicSourcePluginGuide.md` 新增可选的 `suggest` 接口，旧插件默认关闭。
- `View/`、`ViewModel/Pages/` 和 `Strings/` 在发现页的两个搜索框按来源与类别提供联想，区分输入草稿与已提交的分页查询，增加无结果提示。其他页面输入时不发送在线联想请求。

## 2026-12-29 新增可搜索的 LX 维基共享资源示例

- `docs/SourcePluginSamples/lx-commons/` 可直接复制到来源插件目录，搜索 `Apollo` 或 `Bach`，点播时通过 LX 事件接口向维基共享资源解析原始 Ogg 音频。

## 2026-12-29 修复来源扫描、连接、缓存与插件兼容问题

- `Services/SourcePlugins/JintMusicSourceProvider.cs`、`SourcePluginManifest.cs`、`docs/SourcePluginSamples/openlist/` 和 `MusicDatabaseService.RemoteCatalog.cs` 拒绝损坏、重复或未完成的分页，避免把未读到的曲目标为缺失。OpenList 示例更新至 1.0.1，已有本地副本需手动替换。
- `MusicDatabaseService.WebDav.cs` 修正保存含表情符号的扫描目录时误解绑歌曲的问题。此前已解绑的歌曲可在修复后重新扫描恢复。
- `WebDavConnectionViewModel.cs`、`WebDavLibraryService.Providers.cs` 和 `WebDavSourcesControl.xaml.cs` 统一地址比较方式，异步读取已保存的凭据状态，浏览目录时复用登录会话，只向目录树返回文件夹。重新编辑 WebDAV 连接时保留原有的证书确认。
- `View/MainPage.LibraryNavigation.cs` 修复返回曲库时专辑或艺术家详情页的返回按钮失效。
- `RemoteReadSession.cs`、`RemoteResourceVersion.cs` 和 `MusicDatabaseService.WebDav.cs` 使用实际下载时的强 ETag 校验插件音频缓存，文件版本或来源配置变化后重新验证。
- `WebDavSourcesViewModel.cs` 和 `OnlineDiscoveryService.cs` 避免插件热更新重复刷新。`JintPluginRuntimePool.cs` 为模块初始化接入取消、连续失败隔离和探针清理，按需加载加密模块。`HostHttpProxy.cs` 区分系统代理和请求目标，继续校验目标网络与重定向。
- `_tools/LxSource/`、`Services/Online/OnlinePlaybackResolver.cs` 和 `docs/MusicSourcePluginGuide.md` 提供 LX 的 `inited`、`musicUrl` 接口子集离线转换，支持在自有曲目目录中搜索或按已知曲目 ID 解析。转换后仍需确认域名并测试连接，不附带曲库。
- `_tools/*Regression/` 更新来源、播放、歌词等回归工程的测试适配，新增分页、目录范围、重试、缓存、运行时初始化、代理和 LX 转换用例。

## 2026-12-28 非全量入库在线搜索、电台与直链解析源架构改造（二期）

- `Services/RemoteSources/*`、`Services/SourcePlugins/*` 将插件清单扩展至 Schema v2，正式启用 `catalogMode: "ondemand"` 与独立直链解析器 `"resolver"`（`search`、`browse`、`getCollection`、`getTrack`、`resolveStream`、`resolveByMetadata`、音质声明），并在 `JintPluginRuntimePool` 隔离交互车道与后台扫描车道。
- `Model/PinnedRadioStation.cs`、`Model/WebDavSource.cs`、`Model/Music.cs`、`Services/LibraryDatabaseMigration*.cs`、`Services/MusicDatabaseService.OnDemand.cs` 升级曲库至 v34，新增独立收藏电台表 `PinnedRadioStation`、来源路由偏好列（首页展示/参与搜索/解析优先级）以及试听临时不入库、收藏/加歌单按需单曲物化机制。
- `Services/Online/*`、`Services/RemotePlaybackService*.cs`、`Services/PlaybackCoordinator*.cs`、`Services/PlaybackProgressService.cs`、`Services/LyricsRefreshService.cs`、`Services/PlaybackStatePersistence.cs`、`Services/LastFm/LastFmPlaybackBridge.cs` 支持临时在线点播、直播电台无时长 `LIVE` 态（禁用 Seek/Gapless/Scrobble）、多解析器优先级回退、经 `HostHttpProxy` 代理的在线封面缓存与混合队列跨重启恢复。
- `View/DiscoverPage.xaml`、`ViewModel/Pages/DiscoverViewModel.cs`、`View/MainPage.xaml*`、`View/HomePage.xaml*`、`ViewModel/Pages/HomeViewModel.cs` 新增条件可见的独立「发现」页（未启用在线源时完全隐藏）、全局搜索在线显式触发入口，以及首页异步在线电台、Last.fm 库外延伸发现（点击延迟解析）与在线精选货架，并解除 0 本地文件用户的空库全屏拦截。
- `Strings/*/Resources.resw`、`docs/SourcePluginSamples/{radiobrowser,jamendo,resolver-template}/`、`docs/MusicSourcePluginGuide.md` 补齐 7 语言资源、官方 Radio Browser / Jamendo / Resolver 模板示例与开发文档。
- 独立代码审查与加固：修复无缝候播失败时 `_candidateSlot` 租约泄漏与退出死锁、物化曲目收藏未同步 `Song` 表及取消收藏失效、跨线程更新绑定属性、首次播放重复 `resolveStream`、退出阶段先释放插件运行时池、`PluginExecutionConstraint` 复用槽位限额未重置、`HasExport` 字符串误判、直播流 SMTC 时间轴越界与 EOF 紧循环重试、临时在线播放态跨重启恢复以及 `DiscoverViewModel` / `HomeViewModel` 取消与空态并发问题。

## 2026-12-28 网络音乐来源插件化（进程内 Jint 4 沙箱与 OpenList 示例）

- `Model/WebDavSource.cs`、`Model/PlayList.cs`、`Services/LibraryDatabaseMigration*.cs` 将曲库结构升级至 v33，新增插件来源标识、配置 JSON、权限哈希与歌单来源提供者字段，并为存量内置源自动回填 `builtin:*`。
- `Services/RemoteSources/*`、`Services/WebDavLibraryService*.cs`、`Services/RemotePlaybackService.Gapless.cs`、`Services/LyricsRefreshService.cs` 抽象统一来源注册表与 `catalog`/`tree`（及二期预留 `ondemand`）提供者接口，支持插件曲库扫描、Range 元数据探测、直链过期自动续签、封面与侧车/服务端歌词，并在插件移除后保留已缓存曲目的离线播放。
- `Services/SourcePlugins/*` 基于进程内 Jint 4（禁用 CLR / `eval` / 文件系统，自定义内存 ES Module 加载器与语句/CPU/取消/内存分配约束）实现「文件夹即插件」扫描、300ms 防抖热重载、崩溃/异常自动隔离与统一 `HostHttpProxy`（域名白名单、私网/云元数据 SSRF 阻断、跨源重定向凭据剥离、`{{secret*}}` 占位符受控展开与 TLS 证书固定）。
- `View/AddFolderPage.xaml`、`View/SubView/WebDavSourcesControl.xaml`、`View/SubView/WebDavConnectionDialog.xaml`、`ViewModel/Pages/WebDavConnectionViewModel.cs`、`ViewModel/Pages/WebDavSourcesViewModel.cs` 和七种语言资源新增动态插件入口、权限说明与变更复审、全 `x:Bind` 动态表单渲染及插件异常诊断提示。
- `docs/SourcePluginSamples/openlist/`、`docs/MusicSourcePluginGuide.md`、`_tools/SourcePluginRegression/` 新增官方 OpenList（AList v3）示例插件、开发文档与自动化沙箱/安全/真机端到端回归；兼容性：存量 4 个内置网络源保留原生实现并无感迁移至 v33。

## 2026-12-27 释放播放页更多菜单的音效绑定

- `PlayingDetailControl.xaml.cs`、`PlaybackMoreButton.xaml.cs` 在播放页销毁时停止更多菜单的独立绑定，释放被全局事件订阅保留的 DSP 视图模型，快速返回时仍可复用菜单。

## 2026-12-27 修复播放页重建时的资源累积和智能过渡封面回跳

- `MainPage.xaml`、`PlaybackOverlay`、`PlayingDetailControl.xaml`、`NowPlayingCanvas.cs` 让播放页复用窗口内的 SDR 画布和共享图形设备，退出时暂停并按原期限释放页面，透明歌词只创建图像表面。
- `DspSettingsViewModel.cs` 在编辑音效时按需创建提交计时器，离开编辑会话时停止计时并解绑事件。
- `GaplessSource.cs`、`PlaybackEngine.cs` 跳过跨越歌曲交接的进度采样，避免智能过渡期间封面和背景短暂回到上一首，同步更新 `AudioPlayer.exe` 和哈希。

## 2026-12-27 耳机校正预设支持 JSON 导入导出

- `CurveEditor.xaml`、`CurveEditor.xaml.cs` 将统一前级增益输入框左对齐，预设操作在窄窗口下自动换行。
- `ConvolutionCurveViewModel.cs`、`CurvePresetFile.cs`、`CurvePresetService.cs` 支持导入和导出单个曲线预设，同名导入自动加编号，保留本机前级增益和设备绑定。

## 2026-12-27 减少反复进出歌单详情时的原生合成资源占用

- `Style/BtnStyle.xaml`、`View/Controls/MusicListRowControl.xaml` 将歌曲行六个操作按钮的圆角背景与内容分层，减少重复创建的圆角裁剪，保留主题配色、焦点和按压动效。
- `_tools/HomeUiRegression/PlaylistRowChecks.cs` 补充歌曲行按钮的键盘焦点、悬停、按压与回收后命令检查。[播放列表回归](../_tools/PlaylistCoverRegression/README.md) 记录逐项对照与混合切换结果。

## 2026-12-27 修正艺术家和专辑详情页头计数

- `MusicGroupDetailViewModel.cs` 按详情列表统计歌曲、专辑和艺术家，排除已隐藏的缺失文件和重复版本，并随来源和搜索结果更新。

## 2026-12-27 稳定播放列表页头并减少切换时的模板与封面分配

- `PlayListPage`、`PlaylistOverviewItem` 恢复页头控件默认高度，排序框按最长译文预留宽度。列表播放和更多按钮沿用轻量背景，补齐悬停、按压和回弹动画。
- `PlayListViewModel`、`PlaylistOverviewProjection` 和 `PlayListPage` 在浏览时复用排序投影和虚拟化容器，隐藏时暂停绑定并释放封面，手排编辑时切回共享集合。快速切换布局和进入手排编辑时保留当前浏览位置。
- `LibraryCoverScope`、`VisibleCoverLoader`、`CoverLoadQueue` 和 `AlbumCoverBehavior` 在页面内限量复用已脱离图片控件的位图，完整重写像素后显示，离页清空。
- [播放列表回归](../_tools/PlaylistCoverRegression/README.md) 覆盖页头尺寸、动画、模板与位图复用。隔离主工程预热后连续 10 轮混合切换未新建总览模板，仍有封面像素复制。

## 2026-12-27 播放列表总览支持列表视图和独立排序（#38）

- `PlayListPage`、`PlaylistOverviewItem` 和七种语言资源增加紧凑列表、布局切换、排序及编辑时的上移和下移，仅当前布局加载歌单和封面。
- `PlayListViewModel`、`PlaylistOverviewProjection` 和 `MusicDatabaseService` 分离总览排序与共享手排，按名称或添加顺序浏览不改写手排，移动时校验并保存顺序。
- `SaveSettings`、偏好状态和 `SettingsSnapshotFactory` 记住布局与排序。新用户默认网格和添加顺序，旧配置保留网格和原手排。

## 2026-12-27 曲库与详情列表退役时释放文本排版

- `ListTextLayout.cs`、曲库四个页签和分组、歌单详情在最终释放列表前清理已实现曲目行和卡片的 DirectWrite 文本布局，快速返回和正常滚动继续复用。

## 2026-12-27 解除旧网格和首页卡片对曲目的监听

- `MusicGroupGridCardControl`、`HomeCarouselTile` 在确认卸载后停止绑定跟踪，重新挂载时恢复更新。
- `HomePage` 最终释放时回收推荐栏和轮播缩略图的歌曲模板绑定，避免多次导航后曲目保留失效监听。

## 2026-12-26 释放播放详情标题画布并避免空歌词占用显存

- `AnimatedTextBlock.cs` 在播放详情销毁时断开标题模板与 Win2D 画布的引用，临时离页仍可复用。
- `AdvanceLyricsCanvasControl.Transparent.cs` 在歌词为空时清除旧画面，不再创建全尺寸透明表面，保留导航和歌词淡入淡出。
- `_tools/PlaybackHdrProbe` 覆盖标题重挂与销毁、空歌词和占位行切换，并同步背景着色器绑定。

## 2026-12-26 修正自动化任务交接、回执权限和跨页检查

- 任务调度与曲库锁（`JobActions`、`LibraryOwnership`）区分短暂争用和播放器接管，等待在途操作结束再确认取消，按原任务档位检查重放和回执。
- 命令入口与着色器（`AutomationCommands`、`SavedShaders`、`McpServer`）要求带请求编号的远程扫描明确授权联网，隐藏低权限结果中的诊断路径。
- 播放与输出（`PlaybackAutomationService`、`AudioControlEvidence`、`AudioPlayer`）核实队列项和音频流代次，处理取消、迟到回调和设备枚举失败。
- `WebDavLibraryService`、`MusicDatabaseService.WebDav` 和 `RemoteAutomation` 仅在完整枚举并复核配置后标记缺失，按本次扫描结果结算任务。
- `LyricSidecarUsers`、`TransferSource` 检查同名音频的歌词文件冲突，转码预演在单次请求内复用受保护的共用音源摘要。
- `AutomationFavoriteEdits` 和 `SmartActions` 校验收藏清单的实际匹配结果，动态歌单暂停后需显式刷新。
- `CatalogActions.Files` 与 `DiagnosticSession` 为丢失文件多页检查复用临时索引，避免每页重新分组。

## 2026-12-26 释放歌曲行卸载后保留的文本控件

- `View/Controls/MusicListRowControl.xaml.cs` 和 `View/Controls/TrackBadges.xaml.cs` 在确认卸载后停止绑定跟踪，解除文字缩放服务和曲目对旧文本控件的引用。
- `_tools/HomeUiRegression/CompositionLifetimeChecks.cs` 验证歌曲行换曲重挂、宽窄切换和卸载后文本控件的回收。

## 2026-12-26 转码、设备传输、独立扫描与远程同步

- `External/Sincerus.Cli` 和 `Services/Automation` 新增 5 个工具，read / export / write 共 70 / 79 / 151 个，其中 126 个提供双模入口。联网访问远程服务的独立请求需显式授权。
- `JobActions.Durable.cs`、`HeadlessAutomation.cs` 和 v32 迁移增加任务明细、阶段、续做校验与设备台账。独立进程不启动播放器和音频引擎。
- `Transfer*.cs` 和 `FFmpegAudioConverter.cs` 支持七种本地音频转换、CUE 分轨与单向增量传输。二档预演，三档执行，MTP 仍需本体运行。
- `ScanActions*.cs` 支持扫描已登记的本地根、离线重试音频分析。歌单导入在退出后也能扫描新媒体、展开独立 CUE 并核实完整缓存。
- `RemoteAutomation.cs` 和 `RemoteSyncService*.cs` 支持指定来源扫描、远程歌单和已保存的冲突分页与修订校验。独立双端删除须先查快照再预演，提交返回待同步状态。

## 2026-12-26 播放器启停、歌词工具、离线设置与音频输出

- `External/Sincerus.Cli` 和 `Services/Automation` 增加 21 个 MCP 工具，read / export / write 共 69 / 76 / 146 个。108 个可用两种路由，其中 6 个受参数或目标限制。
- `ControlAutomationService*.cs` 和 `AppControl.cs` 支持显式启动、退出、唤醒播放、选择输出和预演 DSP 设置。更新音频引擎与 IPC，按设备身份复核选择，修复 WASAPI 默认设备标记。
- `Lyric*.cs` 和 `BatchEngine.Lyrics.cs` 增加来源、译文、错配、校验、内容与 LRC 导出，导入、偏移和音译复用计划与批次撤销。
- `SettingsSchema.cs` 和 `SavedSettings.cs` 共用设置描述，离线仅可改启动页与默认列表。静态着色器检查复用清单、资源边界、隔离与保存参数，不触发编译或 GPU。

## 2026-12-26 音频分析查询、本地推荐与智能歌单

- `External/Sincerus.Cli` 和 `Services/Automation` 新增 12 个 MCP 工具，read / export / write 共 59 / 63 / 125 个。87 个完整双模，另 2 个部分双模。
- `DiscoveryActions*.cs` 检查已存特征并按相似度、个人偏好和收听历史推荐，支持按上次查询解释排序。`AudioNeighborProfile.cs` 固定近邻和相似度的向量求和顺序，避免在线和离线产生分数偏差。失败分析只在本体运行时接受一轮重试。
- `SmartActions*.cs` 支持按规则预演、创建、调整和解除动态歌单，手动编辑后暂停自动刷新。`LibraryDatabaseMigration.Smart.cs` 升级至 v31 保存规则，自动更新需要本体运行和二档授权。

## 2026-12-26 曲库浏览、体检任务、受管备份与图片管理

- `External/Sincerus.Cli` 与 `Services/Automation` 新增 29 个 MCP 工具，read / export / write 共 51 / 55 / 113 个。76 个完整双模，歌单导入及缓存清理部分双模。
- `CatalogActions*.cs` 增加版本详情、专辑、艺术家及目录浏览、重复与失效条目检查，体检支持分页或持久任务。文件和图片查重的续页进度保存在包内临时目录，最长 6 小时。
- `LibraryDatabaseMigration.Jobs.cs` 升级至 v30。`JobActions*.cs` 增加任务回执、取消与恢复，`ManagedBackups.cs` 在单独受管目录发布经独立校验的主库备份。
- `ArtActions*.cs` 提供曲目图片和艺术家头像查询及预演式编辑，手动覆盖与音频原件分开保存。
- `MaintenanceQueries.cs` 增加双模来源与缓存占用，CLI 音频缓存支持预演和离线清理，远程音频仍依赖播放器，仅清理受管文件，播放占用项释放后删除。

## 2026-12-26 本地歌单、收藏、首选版本与 M3U8 支持离线编辑

- `Services/Automation/CollectionEdits.cs` 与 `External/Sincerus.Cli` 共用 15 个动作，增加可选预演、修订条件与请求回执。MCP 31 / 35 / 84 个工具中 45 个完整支持双模，另 1 个歌单导入工具部分支持离线。本期新增 14 个完整双模动作和 1 个受限动作。
- `AutomationPlaylistEdits*.cs` 在单次事务内创建歌单及其条目。导入时扫描新媒体、独立 CUE 和远程缓存核对仍需本体，能力查询列出限制。
- `AutomationFavoriteEdits.cs` 与 `LibraryDatabaseMigration*.cs` 升级到 v29，保留旧批次回执，同事务记录本地收藏与同步范围，重启核对账号及代次。
- `CollectionFiles.cs` 与 `CollectionReceipts.cs` 在写出前校验 M3U8 目标，原子发布并按文件摘要核对，已提交的同 ID 重试不会覆盖后续修改。

## 2026-12-26 CLI 和 MCP 支持离线查询听歌统计、歌单、收藏和版本

- `Services/Automation/AutomationCommands.cs`、`External/Sincerus.Cli` 按动作选路并检查授权，新增 `capabilities` 和 `library status` 的 `data.effectiveTier`。MCP 三档分别提供 31 / 35 / 84 个工具。
- `StatsQueries.cs`、`AutomationCollectionQueries*.cs` 与 `LibraryAutomationHost.cs` 共用 10 个查询，保留分页、版本和歌单条目身份。离线只读，不启动播放引擎。无损 PCM 位深未知时音质归入 other。
- `Utils/MusicPlaylistEntry.cs` 将不可用 M3U8 条目标题中的完整路径或带查询串的网址缩短为文件名，导出内容不变。
- `_tools/LibraryMigrationGate` 增加隔离 MSIX 双模对照，更新随包命令表、七种语言统计引导和中英文 README。

## 2026-12-26 艺术家网格换图、默认头像过滤与位图复用

- `ArtistViewModel.cs`、`ArtistCoverCommands.cs` 让艺术家卡片的更多菜单和详情共用本机换图、恢复命令。
- `MusicGroupDetailControl.xaml` 将编辑按钮移至圆形头像裁剪层外的右下角，复用网格按钮样式与间距。
- `LrcService.ArtistImages.cs`、`ArtistImageService.cs`、`VisibleCoverLoader.cs` 过滤已确认的网易云默认剪影及旧缓存，头像获取成功后同步仍显示歌曲封面的同名卡片。
- `LibraryCoverScope.cs`、`CoverLoadQueue.cs` 保留可复用的其他尺寸位图，直接复制到像素缓冲区，缓存上限与加载并发度不变。

## 2026-12-26 本机自选封面、艺术家图片与缩略图复用

- `MusicDetailControl.xaml`、`MusicGroupDetailControl.xaml` 在详情图片上提供本机选图和恢复入口。歌曲按版本生效，艺术家按名称生效，关闭自动获取后仍可用。
- `ManualCoverStore.cs`、`MusicDatabaseService.ManualCovers.cs`、`ArtistImageService.cs` 将自选原图保存在当前封面缓存目录的 `ManualCovers` 下，不写音频文件，常规清理保留原图。
- `CoverLoadQueue.cs`、`CoverThumbnail.cs` 在原有像素缓存需要淘汰时复用同尺寸的闲置磁盘缩略图缓冲区，保护并发读取和 UI 复制。
- `VisibleCoverLoader.cs` 让艺术家网格复用 WinUI 的有效视口通知，减少滚动期间逐卡片遍历父节点和创建坐标变换对象。

## 2026-12-26 艺术家头像过滤与快速滚动优化

- `LrcService.ArtistImages.cs`、`ArtistImageService.cs` 过滤已确认的 QQ 默认头像及其旧缓存，继续尝试网易云。各来源连续失败 3 次后独立暂停 30 秒。
- `CoverScrollViewport.cs`、`VisibleCoverLoader.cs` 优先显示本地头像和歌曲缩略图，视口稳定后只为仍可见的艺人补查，复用已有索引记录磁盘缺图。
- `AlbumCoverBehavior.cs`、`LibraryCoverScope.cs`、`CoverLoadQueue.cs` 在当前艺术家网格内复用已卸下的同尺寸位图，备用像素最多 2 MiB，离页释放。

## 2026-12-26 艺术家网格和详情页自动获取头像

- `MusicGroupGridCardControl.xaml`、`MusicGroupDetailControl.xaml` 按独立艺术家名称显示头像，无匹配时沿用歌曲封面，保留原有歌曲、专辑和播放图片。
- `LrcService.ArtistImages.cs`、`Lyricify.Lyrics.Helper` 依次查询 QQ 音乐和网易云音乐，同名候选用代表曲目及歌手 ID 核对。
- `ArtistImageService.cs`、`VisibleCoverLoader.cs`、`CoverLoadQueue.cs` 按可见区域合并和取消请求，复用现有缩略图、像素缓存、磁盘配额与清理流程。
- `CoverBackgroundSettingsControl.xaml`、`SaveSettings.cs` 新增独立开关，首次升级沿用自动封面匹配选项，之后分别保存。

## 2026-12-26 修复快速切页和换句时的动画残留与资源占用

- `MusicDetailsPresenter.cs`、`ConnectedAnimationScope.cs` 在布局或查找封面期间切换详情时，阻止旧请求重复订阅逐帧渲染事件或重新绑定已取消的封面动画。
- `CompositionShadow.cs`、`WindowBackgroundImage.cs` 在控件移出后立即重新挂载时保留背景、阴影、裁剪与呼吸动画，离开页面后释放资源。
- `MusicDetailControl.xaml.cs`、`SpectrogramControl.xaml.cs` 在快速切回频谱时复用现有画布，避免叠加画布、丢失播放光标或停用当前频谱。
- `HomePage.xaml.cs`、`FeaturedCarousel.xaml.cs`、`HomeHeroCard.xaml.cs`、`CarouselCountdown.cs` 避免旧首页卸载时停用新首页的播放命令，快速重挂轮播时保留灯光、阴影与倒计时。
- `TextBlockSwitchAnimator.cs`、`TextBlockLyricsRenderer.cs` 快速换句、隐藏或卸载时结束旧动画批次并恢复文字透明度，释放渲染器时解除文字尺寸事件订阅。
- `TextBlockLyricsRenderer.cs` 切到无歌词的歌曲或尚未到达首句时清空桌面歌词，避免旧句重新显示。
- `DesktopLyricsWindow.xaml.cs` 启动同步失败时停止跟踪绑定，解除窗口、ViewModel 与全局事件订阅，释放渲染器并关闭窗口，保留原有位置设置。
- `DesktopLyricsWindow.xaml.cs`、`DesktopLyricsManager.cs` 关闭歌词窗口时解除计时器订阅，通过系统关闭浮窗时同步释放宿主并关闭桌面歌词。

## 2026-12-26 修复首页预览、播放控制和歌单自动化

- `HomeSongPreview.xaml.cs`、`HomePage.xaml.cs` 避免矮窗口展开或收起预览时歌名与正文重叠，滚动时仅清理待开或已显示的预览。
- `MusicCoverControl.xaml.cs`、`VisibleCoverLoader.cs` 复用同版本且分辨率足够的封面，解码未提升清晰度时保留原图。滚动后再次打开预览时，`HomePage.xaml.cs` 在当前视口内测量，避免遗漏高清封面请求。
- `PlaybackAutomationService.cs`、`PlaybackCoordinator.cs`、`RemotePlaybackService.cs` 清空队列时同步记录移除数，暂停缓冲或切换中的播放，避免误删随后加入的歌曲或暂停新曲目。远程播放暂停后立即恢复时，界面与实际播放状态保持一致。
- `PlaybackAutomationService.cs`、CLI/MCP 与 `references/commands.md` 在队列已清但暂停未确认时保留移除数和当前状态，CLI 退出码为 5，MCP 返回 `queue_cleared_pause_unconfirmed`。
- `PlaybackAutomationService.cs`、`PlaybackCoordinator.cs` 统一手动切歌的结果判定，批量加入 CUE 时一次提交固定版本。
- `PlaybackEngine.cs`、`BassPlayerCommandService.cs`、`PlaybackCommands.cs` 在本地播放尚未回执或输出设备恢复时仍执行显式暂停。
- `IpcService.cs`、`PlayerIpcService.cs`、`Enums.cs`、`Player/AudioPlayer.exe` 与 `.hash` 为启动和重连预置的 CUE 音轨保留播放编号和样本区间，避免再次断线后丢失位置。
- `AutomationCollectionReader.cs`、`PlaylistAutomationService.cs`、`FavoritesAutomationService.cs` 按页查询歌单和收藏，保留 Unicode 搜索。CUE 区间变化时标记不可用，导出时保留导入的 M3U8 条目。
- `AutomationCollectionReader.cs`、`FavoriteM3u8Transfer.cs` 在同一事务中核对读取数量，避免查询中断后返回残缺分页或用不完整的导出覆盖已有歌单和收藏文件。
- `PlaylistProtocol.cs`、CLI/MCP 帮助与 `references/commands.md` 为歌单详情补充精确播放所需的 `resolvedMusicId`。
- `Strings/*/Resources.resw`、`McpTools.cs`、`skills/sincerus-library/SKILL.md` 与 `references/commands.md` 补充二档权限可覆盖外部歌单文件、删除远程歌单和清理缓存等说明，授权策略不变。

## 2026-12-26 改为无悬停外框的整项放大动效

- `AlbumPage.xaml`、`ArtistPage.xaml`、`PlayListPage.xaml*`、`CoverGridItemHover.*` 移除常规主题的悬停外框和未选项按压底色，保留固定命中区域、键盘焦点、歌单编辑选中态和高对比度主题的系统高亮。
- `CoverGridMotion.cs`、`MusicGroupGridCardActions.cs`、`MusicGroupGridCardControl.xaml*` 让封面、文字与操作一起轻微放大，离开时平滑回落，快速重入时从当前状态接续。
- `BtnStyle.xaml` 为播放和更多按钮使用半透明背景，悬停、按下时逐步提高背景不透明度，减轻按压缩放。高对比度主题沿用系统实色底。两套封面回归检查整项缩放、操作层显隐和容器复用。

## 2026-12-26 修复断线后的播放进度与听歌统计

- `StartupCoordinator.AudioRecovery.cs`、`PlaybackCoordinator.cs`、`IpcService*.cs` 区分暂停与主动停止，保留播放器确认的曲目编号，避免恢复定位阻塞下一首的进度。
- `PlaybackPresentationClock.cs`、`PlaybackProgressService.cs` 在恢复后尚未继续播放就再次断线时保留已确认的位置。
- `RemotePlaybackService*.cs`、`PlaybackStatsService.cs` 合并同一次远程播放的收听时长，避免续播重复计次。首次成功播放与显式重播单独计次，已结束的流不会恢复。
- `RemotePlaybackBridge.cs`、`RemotePlaybackProgress.cs`、`LastFmPlaybackBridge.cs` 在本地曲目重连后沿用原上报记录，按新播放编号继续累计收听时间。

## 2026-12-26 修复首页预览展开时调整视口导致原卡片消失

- `HomePage.xaml.cs`、`HomeUiRegression/HoverPointerChecks.cs` 在同步布局后重新检查预览与原卡片，避免卡片消失且无法点击，并验证 Esc 回焦和收起期间切换焦点。

## 2026-12-26 为专辑、艺术家和播放列表添加封面动效

- `CoverGridItemHover.cs`、`CoverGridMotion.cs` 让首屏可见卡片错峰缩放淡入，滚动时不重播。每个网格复用交互动效，遵循系统动画开关。
- `MusicGroupGridCardActions.cs`、`MusicGroupGridCardControl.xaml.cs`、`PlayListPage.xaml.cs` 在悬停或键盘聚焦时轻推近封面，播放和更多图标向两侧滑入，保留按钮命中区域和详情转场。
- `ManualLocationUiRegression`、`PlaylistCoverRegression` 检查封面动画、操作状态和容器复用。

## 2026-12-26 修复首页悬浮卡片靠近滚动区域边缘时的阴影截断

- `View/HomePage.xaml*`、`View/Controls/HomeSongPreview.xaml.cs` 按阴影范围统一测量和定位，底部预留 32 DIP，窄视口减小投影并保留操作按钮，视口尺寸变化时收起旧卡片。
- `_tools/HomeUiRegression/HomeArtworkChecks.cs` 检查视口边缘的阴影像素、左右间距、窗口高度变化和最窄布局。

## 2026-12-26 修复首页悬浮卡片圆角处的阴影截断

- `View/Controls/HomeSongPreview.xaml*` 将裁切限制在内容层，圆角底板和系统阴影随展开、收起动画同步调整高度。
- `_tools/HomeUiRegression/Program.cs`、`HoverFrameChecks.cs` 检查阴影与内容的裁切范围，逐帧验证时同步放慢底板、歌名和内容动画。

## 2026-12-26 调整听歌报告预览布局

- `ListeningReportPreviewDialog.xaml`、`ListeningReportPreviewDialog.xaml.cs` 让两个下拉框与下方按钮对齐，移除可见标签和图片尺寸，保留下拉框的无障碍名称。
- `ListeningReportViewModel.cs`、`Strings/*/Resources.resw` 移除复制成功提示，避免复制后预览跳动，保留失败提示。

## 2026-12-25 修复音频断线退出和报告导出异常，支持复制听歌报告图片

- `IpcService.Connection.cs`、`StartupCoordinator.AudioRecovery.cs`、`AudioProcessService.cs` 在播放进程意外断开后尝试重连，恢复为暂停待播并保留可确认的本地进度。恢复失败或一分钟内再次断开时，保留主界面并提示重启。
- `ListeningReportPreviewDialog.xaml`、`ListeningReportViewModel.cs`、`ListeningReportImages.cs` 在预览中增加导出方式下拉框，可保存 PNG 或将报告图片复制到剪贴板。每次打开默认保存 PNG。
- `ListeningReportPage.xaml.cs`、`ListeningReportPreviewDialog.xaml.cs`、`ListeningReportViewModel.cs` 处理预览弹窗冲突，在按钮回调结束后打开文件选择器，避免重复保存或关闭后继续导出。

## 2026-12-25 首页悬浮卡片移出收起与歌名过渡

- `View/HomePage.xaml*` 由页面统一跟踪指针位置，离开时撤销待展开的卡片，过滤滚动、布局和动画生成的指针事件，避免移出后残留或意外展开。
- `View/Controls/HomeSongPreview.xaml*` 从原歌名的位置和字号过渡到面板标题，收起时沿原路返回，中途移回时从当前帧继续展开。
- `_tools/HomeUiRegression` 增加指针移出、滚动、卡片复用、跨卡切换和标题正反向动画回归。

## 2026-12-25 修复首页悬浮卡片封面闪烁和边缘露图

- `HomePage.xaml.cs`、`HomeSongPreview.xaml*` 展开时隐藏原卡片，收起或切换后恢复，避免靠近视口边缘时露出原封面和标题。
- `MusicCoverControl.xaml.cs`、`VisibleCoverLoader.cs` 先显示当前曲目的有效缩略图，再淡入大图。读取失败时保留缩略图并延迟重试一次，关闭时取消。
- `_tools/HomeUiRegression/HomeArtworkChecks.cs` 覆盖读取延迟、失败、恢复、取消、快速切换及视口底部收起。

## 2026-12-25 关于页增加社区背景着色器指南链接

- `View/SubView/Settings/AboutSettingsControl.xaml`、`Strings/{zh-CN,en,de,es,ja,ru,tr}/Resources.resw`：在「设置 → 关于」应用信息卡片第二行链接中新增 `ShaderGuide`（`HyperlinkButton`），使用独立资源键 `ShaderPluginGuide` 并通过 `NavigateUri` 打开 GitHub 仓库的 `docs/ShaderBackgroundPluginGuide.md`。

## 2026-12-24 本地播放独立预读与 DSF 曲尾爆音修复

- `External/AudioPlayer/Decode/{LocalFileInput,LocalReadAhead,PcmDecoder,DsdRawReader}.cs` 为本地 FFmpeg 播放按源码率异步预读约 6 秒，单文件最多 8 MiB、进程预读合计最多 16 MiB，独立于设备延迟。小文件与预算不足时直接读取。
- `External/AudioPlayer/Decode/DsfPacket.cs` 限制 DSF 封面探测产生的额外音频读取，按有效采样数与每声道块边界去除末包填充，覆盖 PCM、DoP 和原生 DSD。
- `External/AudioPlayer/Playback/{Session,Ring,PcmEffects,LoudnessScanner}.cs` 让响度扫描在预读不足时等待，刷新 DSF 响度缓存，欠载后重新缓冲并对本地普通 PCM 做 5 ms 淡入。
- `_tools/PlaybackSwitchRegression` 增加本地预读、定位、取消、内存限额与曲尾样本回归，更新 `Player/AudioPlayer.exe` 和同名哈希。

## 2026-12-24 新增 CLI / MCP 新能力示例提示词预设

- `ViewModel/LibraryOnboardingViewModel.cs`、`Strings/{zh-CN,en,de,es,ja,ru,tr}/Resources.resw`：在「设置 → 常规 → 曲库命令行访问」示例提示词下拉菜单末尾新增 5 项预设（共 14 项）：「创建与整理歌单（在线）」（`LibraryPromptPlaylists`）、「播放控制与队列（在线）」（`LibraryPromptPlayback`）、「听歌统计与音质画像（只读）」（`LibraryPromptStats`）、「收藏与多版本整理（在线）」（`LibraryPromptFavoritesVersions`）与「曲库巡检与维护（在线）」（`LibraryPromptMaintenance`），全部使用无属性后缀的独立资源键并同步 7 语种；同时更新第 9 项 `LibraryPromptShader` 结尾，补充在二档在线模式下可直接调用 `shaders reload`、`shaders diagnostics`、`shaders select`、`shaders set-params` 校验与预览。
- `README.md`、`README.en.md`：同步更新 CLI / MCP 能力概览、MCP 工具数量（`30 / 34 / 83`）与示例提示词数量（`14`）。
- 验证：7 语种 `Resources.resw` 均通过 XML 解析、零重复键、1,741 键齐备、占位符核验（仅 `LibraryPromptShader` 保留 `{0}`）及全部改动文件 CRLF 检查，`GeneralSettingsControl.xaml` 无 `{Binding}`；全新目录 `WinUIMusicPlayer.csproj` Release/x64 剪裁 + ReadyToRun 发布 0 错误，`Sincerus.dll`（SHA256 `5641E1D5A1E40EC36A5A039BFAA0449FFED5A0C3FD700444491C82E82172D71E`，ReadyToRun header `196`）确认保留 `LibraryAccessViewModel` 与 `LibraryPromptPreset` 绑定成员，`resources.pri`（3,640,936 B）经 `makepri dump` 确认 10 个新增键与更新后的 `LibraryPromptShader` 均包含 7 个语言候选。

## 2026-12-24 修复 CLI / MCP 全量双路审查发现的权限、安全、一致性与并发缺陷

- `Services/AutomationHost/StatsAutomationService.cs`、`Services/Automation/StatsProtocol.cs`、`Utils/SourceAudioFormat.cs`：移除一档只读 `summary`/`report`/`history` 中的破坏性 `FlushSessionAsync()`（避免丢弃或截断进行中的听歌会话）；限制 `OlderThanDays`（`1..36500`）与日期范围（`1970-01-01..9999-12-30`）防止溢出误报 `storage_error`；`audio-profile` 改用 `SQLitePCL.raw` 流式遍历避免全表实体化，并抽取共享 `SourceAudioFormat.ClassifyQualityTier` 正确区分容器内编解码（ALAC-in-M4A、WMA Lossless、压缩 WAV 等）。
- `Services/RemoteSync/{RemoteSyncService,RemoteSyncService.PlaylistCommands}.cs`、`Services/AutomationHost/PlaylistAutomationService.cs`、`Services/MusicDatabaseService.{PlaylistsAutomation,M3u8}.cs`、`Model/M3u8Import.cs`：`GetPlaylistsAsync`/`OpenSyncRunAsync` 新增 `allowEnroll: false` 只读校验模式防止一档 `remote-list` 持久化账号注册；对外改为返回不透明 `Wire.Digest(AccountKey)` 摘要（不再泄露 Navidrome URL 与用户名）；`ValidateM3u8Path`/`ValidateBaseDirectory`/`IsSafeAutomationLocalPath` 强制本地盘符、拒绝 UNC/网络盘与 NTFS ADS，并在 `import-m3u8` 探测/读取前校验内嵌曲目与 CUE 路径及扩展名；`ReadEntryDetails` 未固定条目改为按 `Song.PreferredMusicId`/可用版本解析，`remove-tracks --music-ids` 支持按 `SongId` 匹配未固定项；`CreateAsync` 在全无效 `musicIds` 时仍发布空歌单；提交后 UI 发布脱离客户端请求取消令牌并固定 `App.MainWindow` 引用；文件模式 `import-m3u8` 与 `remote-sync` 失败/取消/`UnknownWriteOutcome` 改为映射顶层错误码，且 `remote-sync` 强制要求开启歌单同步。
- `Services/FavoriteM3u8Transfer.cs`、`Services/MusicDatabaseService.{FavoriteM3u8,cs}`、`Services/AutomationHost/FavoritesAutomationService.cs`、`Services/AutomationHost/VersionsAutomationService.cs`：`WriteAsync` 透传 `overwrite` 闭合无 `--overwrite` 覆写竞态并修复空导出误报旧文件 `writtenBytes`；`favorites add`/`remove` 改用 `LastFmService.SaveFavoriteBatchAsync` 单事务原子批处理（不再先改 UI 活对象或循环 500 次重建索引与刷新视图）；`favorites import-m3u8` 映射 `FormatException` 为 `invalid_m3u8`；`versions set-preferred` 提交后发布脱离客户端取消令牌。
- `Services/Shaders/BackgroundShaderPluginService.cs`、`Services/AutomationHost/ShadersAutomationService.cs`、`ViewModel/LibraryAccessViewModel.cs`、`Model/BackgroundShaderUiModels.cs`、`ViewModel/Pages/SettingsViewModel.Shaders.cs`：新增同步内存隔离集与 `IsQuarantined` 消除 TDR 熔断后 300ms 重扫激活窗口，`select` 在 UI 线程二次复核；`shaders get`/读写统一在 UI 线程快照或修改 `BackgroundShaderParams`（消除跨线程字典竞争，无窗口改抛 `not_ready`）；`rootDirectory` 改为仅二档及以上返回；`ShaderParameterItemViewModel.SyncValue` 与 `SettingsViewModel.Shaders` 监听 `BackgroundShaderParamsVersion` 同步已打开设置页控件。
- `Services/MusicCommands.cs`、`Services/AutomationHost/PlaybackAutomationService.cs`、`Services/Automation/MaintenanceProtocol.cs`、`Services/AutomationHost/MaintenanceAutomationService.cs`、`Services/WebDav/RemoteAudioCache.cs`：播放控制显式 `musicId` 精确匹配并传 `exactVersion: true`，歌单/专辑/艺人播放传无限制 `sourceScope: -1` 并按 `SongId` 去重，队列添加保留 CUE 固定，`queue-clear` 先调用 `StopPendingSelection()`，`next`/`previous` 预判候选避免无动作报 `ok`；`scan-trigger` 在 UI 线程原子校验忙碌与入队并记录异常日志（无窗口抛 `not_ready`）；同步状态/问题排除纯 `WebDav` 源，`sync-resolve` 纳入扩展超时并校验返回布尔结果；`RemoteAudioCache.Clear` 增加重解析点祖先与文件检查。
- `External/Sincerus.Cli/{McpTools,McpServer}.cs`、`skills/sincerus-library/{SKILL.md,references/commands.md}`：`playback_control` 增加 action 白名单，`tracks_list` 的 `album`/`artist` `maxLength` 对齐 `128`，按工具修正 `idempotentHint`/`openWorldHint`；`McpServer` 在 `--access read` 下脱敏 `M3u8SourcePath`/`M3u8Path`/`RootDirectory`；同步更新技能文档。
- 验证：28 个改动文件全 CRLF；`ReviewFixTests` 40/40 断言通过（日期边界、编解码分档、扩展超时、MCP 校验/注解/脱敏、内存 SQLite 未固定歌单首选解析）；全新目录 `WinUIMusicPlayer.csproj` Release/x64 剪裁 + ReadyToRun 发布 0 错误，`Sincerus.dll`（SHA256 `7183FA52FDF1B6DF8AA167FB3AE114BB9969EA4D64FDF49C65177A31017918A4`，ReadyToRun header `196`）确认保留全部 13 个关键方法与 5 个 SQLite DTO setter，随包 `Sincerus.Cli.exe`（25,531,392 B）、`e_sqlite3.dll` 与技能文件哈希一致，CLI 冒烟（`--help` 退出 `0`、`--older-than-days 999999` 与 `--to 9999-12-31` 退出 `2`、非打包退出 `3` `package_required`）通过。未执行：MSIX 包内实机在线管道、真实 Last.fm / 远程同步服务器与真实社区 HLSL TDR 端到端联调。

## 2026-12-24 CLI / MCP 第三期：开放着色器管理（shaders）与曲库维护运维（maintenance）

- `Services/Automation/{ShadersProtocol,MaintenanceProtocol,Protocol}.cs`、`State/AppearancePreferencesState.cs`：新增 `shaders`（7 个动作：`list`/`get`/`diagnostics`/`reload`/`select`/`set-params`/`reset-params`）与 `maintenance`（9 个动作：`sources`/`scan-status`/`scan-trigger`/`sync-status`/`sync-issues`/`sync-resolve`/`analysis-status`/`cache-stats`/`cache-trim`）仅在线协议与源生成 `AutomationJson` 注册（无批次撤销，隐藏原始目录/缓存路径、远程凭据与 URL）；`AppearancePreferencesState` 新增 `ResetShaderParams`。
- `Services/AutomationHost/{ShadersAutomationService,MaintenanceAutomationService,LibraryAutomationHost}.cs`、`App.xaml.cs`、`ViewModel/LibraryAccessViewModel.cs`：`ShadersAutomationService` 仅暴露插件子目录名 `folderName` 与根插件目录，`select` 严格校验 `Ready` 状态拒绝绕过 TDR 隔离，`set-params` 按 `Slider`/`Toggle`/`Choice` 约束全量校验后经 UI 线程应用并调用 `SaveSettingAsync(throwOnError: true)`；`MaintenanceAutomationService` 的 `sources` 使用 `GetFoldersWithSongCountsAsync` 返回实时曲目数，`scan-trigger` 异步非阻塞入队（多目录顺序重扫保持 UI 线程上下文），`sync-resolve` 校验冲突项能力标记并复用 `RemoteSyncException` 映射，`cache-stats`/`cache-trim` 安全统计与清理音频/CLI 临时缓存（不双计 `RemoteAudioBytes`）；`LibraryAutomationHost` 尾部追加可选 `runShaders`/`runMaintenance` 回调、60 秒扩展超时（`reload`/`cache-trim`）及 `_writeGate` 与在途排空。
- `External/Sincerus.Cli/{Commands,McpTools,Program}.cs`、`skills/sincerus-library/{SKILL.md,references/commands.md}`、`_tools/LibraryMigrationGate/Run.ps1`：接入仅在线路由、65 秒超时、全部 CLI 子命令（`shaders set-params` 支持可重复 `--param k=v` 与 `--input <file|->`）与 MCP 工具（1/3 档门控，隔离 `maintenance_scan_trigger`/`maintenance_cache_trim` 的 `scope` 枚举及 `shaders_reset_params` 的 `keys` 正则）；同步更新用法帮助、技能文档与剪裁门禁。
- 验证：16 个改动/新增文件全 CRLF；`Phase3Tests` 91/91 断言通过（参数边界、源生成 JSON 往返、MCP 门控/schema 隔离、CLI 参数解析）；审查修复后全新目录 `WinUIMusicPlayer.csproj` Release/x64 剪裁 + ReadyToRun 发布 0 错误，`Sincerus.dll`（SHA256 `BE3BD2382D6C39F6E9AE5BAD7E3B9B873DC5647B65D4E753B85790E37CCDABD3`，ReadyToRun header `196`）确认保留 `LibraryAutomationHost.{RunShadersAsync,RunMaintenanceAsync}`、`ShadersAutomationService.ExecuteAsync`、`MaintenanceAutomationService.ExecuteAsync` 与 `AppearancePreferencesState.ResetShaderParams`，随包 `Sincerus.Cli.exe`（25,524,224 B）、`e_sqlite3.dll` 与技能文件哈希一致，CLI 冒烟（`--help` 退出 `0`、`NaN` 参数与缺参 `sync-resolve` 退出 `2`、非打包 `maintenance sources --mode offline` 退出 `3` `package_required`）通过。未执行：MSIX 包内实机在线管道、真实社区 HLSL 热重载/TDR 隔离、远程同步冲突处理与实盘缓存清理端到端验证。

## 2026-12-24 CLI / MCP 第二期：开放收藏管理（favorites）、曲库多维筛选与多版本管理（versions）

- `Services/Automation/{FavoritesProtocol,VersionsProtocol,Protocol}.cs`、`Services/Automation/LibraryReader.cs`：新增 `favorites`（6 个动作：`list`/`add`/`remove`/`reorder`/`export-m3u8`/`import-m3u8`）与 `versions`（3 个动作：`list`/`get`/`set-preferred`）仅在线协议及源生成 `AutomationJson` 注册（无批次撤销）；为 `tracks list` 新增 10 维参数化筛选（`genre`/`artist`/`album`/`yearMin`/`yearMax`/`favorite`/`sourceId`/`format`/`minSampleRate`/`minBitDepth`，支持在线与离线双模，`sourceId>0` 自动包含远程曲目）。
- `Services/MusicDatabaseService.cs`、`Services/AutomationHost/{FavoritesAutomationService,VersionsAutomationService,LibraryAutomationHost}.cs`、`App.xaml.cs`、`ViewModel/LibraryAccessViewModel.cs`：从 `AddToFavourite` 抽取 `SaveFavouriteCoreAsync`（保持 UI 既有捕获日志语义，同时向自动化宿主真实传播写入异常并对 `App.MainWindow` 做空值保护）；新增 `FavoritesAutomationService` 与 `VersionsAutomationService`（4 个私有 SQLite 行 DTO 均标注 `[DynamicDependency]`，`remove`/`reorder` 统一过滤 `IsDetached=0`/`IsCueContainer=0`，`export-m3u8`/`import-m3u8` 复用受限路径校验与 60 秒扩展超时）；`LibraryAutomationHost` 尾部增加可选 `runFavorites`/`runVersions` 回调并将写操作纳入 `_writeGate` 与在途排空。
- `External/Sincerus.Cli/{Commands,McpTools,Program}.cs`、`skills/sincerus-library/{SKILL.md,references/commands.md}`、`_tools/LibraryMigrationGate/Run.ps1`：接入仅在线路由、65 秒超时、全部 CLI 子命令与 MCP 工具（1/2/3 档门控，`tracks_list` 的 `sourceId` 允许 `0`，`favorites_list` 支持 `limit` 1..500、`versions_list` 支持 `limit` 1..200），修复 `McpTools.Bind` 将子命令 `search` 误写入 `Query.Search` 的问题；同步更新用法帮助、技能文档与剪裁门禁。
- 验证：17 个改动/新增文件全 CRLF；`Phase2Tests` 66/66 断言通过（含真实 SQLite 十维筛选与 MCP `search`/`limit` 隔离）；审查修复后全新目录 `WinUIMusicPlayer.csproj` Release/x64 剪裁 + ReadyToRun 发布 0 错误，`Sincerus.dll`（SHA256 `3E9AE5B8BD9AEAAF8051DD575D9BBF6B5980A17C19BF1B590A4AF63607DF44C9`，ReadyToRun header `196`）确认保留 `LibraryAutomationHost.{RunFavoritesAsync,RunVersionsAsync}`、`FavoritesAutomationService.ExecuteAsync`、`VersionsAutomationService.ExecuteAsync`、`MusicDatabaseService.SaveFavouriteCoreAsync` 及 4 个 SQLite DTO 的全部 setter，随包 `Sincerus.Cli.exe`（24,942,080 B）、`e_sqlite3.dll` 与技能文件校验一致，CLI 冒烟（`--help` 退出 `0`、非法 `--year-min`/`--year-max` 与缺参 `versions get` 退出 `2`、非打包 `favorites list --mode offline` 退出 `3` `package_required`）通过。未执行：MSIX 包内实机在线管道、Last.fm 上报与远程同步端到端联调。

## 2026-12-24 CLI / MCP 开放播放列表增删改查、排序、M3U8 导入导出与远程同步歌单（二档仅在线）

- `Services/Automation/PlaylistProtocol.cs`、`Services/Automation/Protocol.cs`、`Services/Automation/LibraryReader.cs`：新增 `playlists` 在线协议（18 个动作：`list`/`get`/`create`/`rename`/`delete`/`reorder`/`add-tracks`/`remove-tracks`/`reorder-tracks`/`export-m3u8`/`import-m3u8`/`remote-list`/`remote-pull`/`remote-publish`/`remote-bind`/`remote-detach`/`remote-delete`/`remote-sync`）及 `PlaylistResult.TotalPlaylists` 与源生成 `AutomationJson` 注册；为 `tracks list` 新增可选 `includeRemote`（返回远程与 CUE 曲目并标记 `remote_track`/`cue_track`，不计算 `TaskId`、不触发 `HoldAudio`；默认本地普通曲目省略 `sourceId`/`cueTrackNo` 保持既有 `TaskId` 兼容）。
- `Model/M3u8Import.cs`、`Utils/MusicPlaylistFile.cs`、`Services/MusicDatabaseService.M3u8.cs`、`Services/MusicDatabaseService.PlaylistsAutomation.cs`：`M3u8ImportResult` 尾部追加 `PlaylistId`；抽取 `MusicPlaylistFile.ParseWithBaseDirectory` 并新增 `ImportM3u8ContentAsync` 与 `FinalizeM3u8BatchAsync`；新增基于 SQLite 事务与同步记录维护的 `PublishPlaylistChangesAsync`、`AddTracksToPlayListForAutomationAsync`（`SongId`/`RequestedMusicId` 独立去重、0-based 指定位置插入）、`RemoveTracksFromPlayListForAutomationAsync`（集合过滤避免 SQL 占位符上限）、`ReorderPlayListsForAutomationAsync` 与 `ReorderPlayListTracksForAutomationAsync`（行 DTO 均标注 `[DynamicDependency]`）。
- `Services/AutomationHost/PlaylistAutomationService.cs`、`Services/AutomationHost/LibraryAutomationHost.cs`、`App.xaml.cs`、`ViewModel/LibraryAccessViewModel.cs`：新增 `public sealed class PlaylistAutomationService`（统一映射 `RemoteSyncException`/`ArgumentException`/`InvalidOperationException`，一档隐藏本地 M3U8 路径，`export-m3u8` 统一要求二档权限，文件读写限定 `.m3u8`/`.m3u` 且校验无重解析点与防覆盖，6 个 SQLite 行 DTO 均标注 `[DynamicDependency]`）；`LibraryAutomationHost` 尾部增加可选 `runPlaylists` 参数、60 秒扩展超时、`_writeGate` 串行与在途排空。
- `External/Sincerus.Cli/{Commands,McpTools,Program}.cs`、`skills/sincerus-library/{SKILL.md,references/commands.md}`、`_tools/LibraryMigrationGate/Run.ps1`：接入仅在线路由（离线/未就绪返回 `online_required`/`not_ready` 退出码 `4`）、65 秒超时、新错误码映射、`tracks list --include-remote`、18 个 CLI 子命令与 18 个 MCP 工具（1/2/3 档权限门控、`playlists_import_m3u8` 与 `batch_seal` 分离 `onConflict` 枚举、`playlists_list`/`get` 支持 `limit` 1..500）；同步更新技能文档、用法帮助与门禁剪裁符号检查（`RunPlaylistsAsync`、`PlaylistAutomationService.ExecuteAsync`）。
- 兼容性说明：不引入批次撤销（不传 `batchId`/`requestId`），`LibraryAutomationHost` 新增尾部可选参数与 `M3u8ImportResult` 尾部默认字段均保持既有调用兼容；`playlists delete` 仅删除本地歌单并解绑远程，双端删除需显式调用 `playlists remote-delete`。
- 验证：18 个本次修改/新增文件全 CRLF；`Sincerus.Cli.csproj` NativeAOT Release/win-x64 发布 0 错误且 `--help`/参数校验/`package_required` 冒烟通过；临时 `PlaylistTests` 112/112 断言通过（18 动作校验边界、源生成 JSON 往返、`TotalPlaylists`、`McpTools` 1/2/3 档门控、`Commands.ParseAsync`、`LibraryReader` SQLite 远程/CUE 查询与跳过 `HoldAudio`）；全新目录 `WinUIMusicPlayer.csproj` Release/x64 剪裁 + ReadyToRun 发布 0 错误，`Sincerus.dll`（SHA256 `FFD5A0799D1D766DE8D8F6CF3531B55D736A9794D9C99A3845D3DF3B6B59201B`，ReadyToRun header `196`）元数据确认保留全部 14 个核心方法与 8 个 SQLite DTO 的全部 setter，随包技能与 `Sincerus.Cli.exe`/`e_sqlite3.dll` 核验通过。未执行：MSIX 包内实机播放器在线管道端到端调用与真实远程服务器（飞牛/Jellyfin/Navidrome）联调。

## 2026-12-24 CLI / MCP 第一期：开放播放控制与队列（playback）及听歌统计与音质画像（stats）

- `Services/Automation/{PlaybackProtocol,StatsProtocol,Protocol}.cs`：新增 `playback`（15 个动作：`status`/`queue-list`/`play`/`pause`/`toggle`/`next`/`previous`/`seek`/`volume`/`mode`/`start`/`queue-add`/`queue-remove`/`queue-reorder`/`queue-clear`）与 `stats`（5 个动作：`summary`/`report`/`history`/`unplayed`/`audio-profile`）仅在线协议与源生成 `AutomationJson` 注册（无批次撤销，不暴露本地路径或原始输出设备端点）。
- `State/PlaybackQueueState.cs`：新增 `InsertAt`、`RemoveEntries`、`ReorderEntries`、`Clear` 四个 UI 线程队列操作原语（先调用 `EndReorder()` 再夹紧索引与重建，使用 `FillFrom` 保持集合绑定稳定）。
- `Services/AutomationHost/{PlaybackAutomationService,StatsAutomationService,LibraryAutomationHost}.cs`、`App.xaml.cs`、`ViewModel/LibraryAccessViewModel.cs`：`PlaybackAutomationService` 全程在 UI 线程调度 `PlaybackCommands`/`PlaybackCoordinator`/`AppViewModel`（单曲 `start` 不锁死 `sourceScope`）；`StatsAutomationService` 复用 `PlaybackStatsService`、`ListeningReportQuery`（`summary`/`report`/`history` 查询前统一刷写活跃会话，并防护夏令时午夜跳变）与单趟 SQLite 聚合（3 个私有投影 DTO 均标注 `[DynamicDependency]`）；`LibraryAutomationHost` 尾部增加可选 `runPlayback`/`runStats` 回调并将 `playback` 写操作纳入 `_writeGate` 与在途排空。
- `External/Sincerus.Cli/{Commands,McpTools,Program}.cs`、`skills/sincerus-library/{SKILL.md,references/commands.md}`、`_tools/LibraryMigrationGate/Run.ps1`：接入仅在线路由、全部 CLI 子命令与 MCP 工具（一档只读开放 `playback_status`/`queue_list` 与 `stats_*`，二档开放播放控制与队列编辑），并修复 `McpTools.Bind` 将 `playlists`/`playback`/`stats` 的 `limit`（最高 200/500）误写入 `Query.Limit`（上限 100）的缺陷；同步更新用法帮助、技能文档与剪裁门禁。
- 验证：16 个改动/新增文件全 CRLF；`Phase1Tests` 123/123 断言通过；`Sincerus.Cli.csproj` NativeAOT Release/`win-x64` 发布 0 错误且 `--help`/参数校验/`package_required` 冒烟通过；全新目录 `WinUIMusicPlayer.csproj` Release/x64 剪裁 + ReadyToRun 发布 0 错误，`Sincerus.dll`（SHA256 `FC1E1C858BCC1C528CC06AABB45722D890577BAD2FC574B24145327CB616ADCA`，ReadyToRun header `196`）确认保留 `PlaybackQueueState` 4 方法、`LibraryAutomationHost.{RunPlaybackAsync,RunStatsAsync}`、`PlaybackAutomationService.ExecuteAsync`、`StatsAutomationService.ExecuteAsync` 及 3 个 SQLite DTO 的全部 setter，随包技能与 `Sincerus.Cli.exe` 核验通过。未执行：MSIX 包内实机在线管道端到端调用与播放交互测试。

## 2026-12-24 曲库命令行访问权限下拉框移入展开子项以修正卡高

- `View/SubView/Settings/GeneralSettingsControl.xaml`：将「曲库命令行访问」`SettingsExpander` 头部 `Content` 中的权限 `ComboBox` 移入 `Items` 的第一个子 `SettingsCard`（`Header` 与 `AutomationProperties.Name` 使用独立键 `LibraryAccessLevel` 的 `GetString` 绑定，保留原 `IsEnabled`/`SelectedIndex` 与三个 `x:Uid` 选项不变），消除头部内层模板与右侧箭头叠加导致的收起卡高偏高、文字偏上；代价是切换权限需先展开该卡片。
- `Strings/{zh-CN,en,de,es,ja,ru,tr}/Resources.resw`：新增 7 语种独立键 `LibraryAccessLevel` 并更新 `LibraryAccessHint.Text` 提示展开可调整权限。
- 验证：8 个改动文件静态检查通过（CRLF、XML 合法、XAML 无 `{Binding`、7 语种含新键且无重复键）；`HEAD` 干净导出叠加本次 8 文件的 Release/x64 剪裁 + ReadyToRun 全新目录发布 0 编译错误，剪裁后 `Sincerus.dll` 含 `LibraryAccessLevel` 与 `get_AccessIndex` 元数据、`resources.pri` 含 7 语种 `LibraryAccessLevel` 及文案。未执行 GUI 实机交互测试（按要求与另一会话统一测试）；当前工作区直接发布会因其他未提交改动 `LibraryAccessViewModel.cs` 引用 `internal PlaylistAutomationService` 报 `CS0051` 而失败（与本次改动无关）。

## 2026-12-23 MQA Core 软件展开加入许可门控

- `Services/LicensePolicy.cs`：新增 `LicenseFeature.MqaCore = 1 << 11` 并纳入 `AllOutput` 与 `RestrictedFeatures`，在 `ApplyOutputRestrictions` 中受限时仅对发往引擎的 IPC 快照置 `MqaCoreEnabled = false`（不改写持久化偏好，不改动 `External/AudioPlayer`，沿用“下次打开曲目生效”与取消无间隙预加载语义）。
- `ViewModel/AppViewModel.{License,Mqa,OutputPreferences}.cs`、`View/SubView/Settings/GeneralSettingsControl.xaml`、`View/SubView/SettingsDialog.xaml`：新增 `MqaCoreAllowed` 与分部通知 `NotifyMqaCoreLicenseChanged`，为 `MqaCoreEnabled` setter 增加许可守卫（保留 `RestoreOutputPreferences` 恢复历史值），受限时锁定开关并将说明/提示切换为 `LicenseMqaCoreLocked`（覆盖普通与失败说明）。
- `Services/AutomationHost/SettingsAutomationService.cs`、`skills/sincerus-library/{SKILL.md,references/commands.md}`、`Strings/{zh-CN,en,de,es,ja,ru,tr}/Resources.resw`：为 `audio.mqaCoreEnabled` 标注 `LicenseFeature.MqaCore`（读取返回 `licenseRestricted: true`，写入/按需重置返回 `license_required`，按类别重置跳过受限项），同步更新文档并新增 7 语种独立资源键 `LicenseMqaCoreLocked`。
- `_tools/LicenseRegression/{Program,StartupPreferenceChecks}.cs`、`_tools/PlaybackNavigationRegression/{Adapters,Program}.cs`、`_tools/SettingsNavigationUiRegression/DialogFixtures.cs`：将启动/试用到期组合测试扩展至 4 个输出开关（64 启动 + 16 到期）并补充 `MqaCore` 独立门控、`MqaCoreAllowed` 与 `LicenseMqaCoreLocked` 断言。
- 兼容性说明：存量已开启 MQA Core 软件展开的用户在许可未激活或 Store 不可用时暂时关闭展开但保留已保存偏好，购买或试用恢复后自动生效；MQA 音源识别与音质徽标保持免费。
- 验证：21 个改动文件静态检查通过（CRLF、零 `{Binding`、7 份 `Resources.resw` 合法且含 `LicenseMqaCoreLocked`）；`LicenseRegression`（Release）与 `PlaybackNavigationRegression` 全部通过；全新目录 Release/x64 剪裁及 ReadyToRun 发布 0 错误，`Sincerus.dll`（SHA256 `46B9892D3201981DA18B6DA3D1093F9938F85480FB9AFF69F60000ED278F3144`，ReadyToRun header `196`）确认保留 `AppViewModel.get_MqaCoreAllowed`/`get_MqaCoreDescription`/`get_MqaCoreEnabled`/`set_MqaCoreEnabled`、`LicensePolicy.ApplyOutputRestrictions` 与 `LicenseFeature.MqaCore`，`resources.pri` 确认包含 `LicenseMqaCoreLocked`。未执行：GUI 实机设置页/弹窗交互测试，以及因既有无关缺口无法编译的两项 UI 回归工程（`SettingsNavigationUiRegression` 缺 `BackgroundShaderOptionItem`，`PlaybackNavigationUiRegression` 缺 `AutomationAudioCache.Store.cs`）。

## 2026-12-23 新增背景着色器预设提示词、更名缺译提示词并更新 README

- `ViewModel/LibraryOnboardingViewModel.cs` 与 7 语种 `Strings/*/Resources.resw`：在示例提示词下拉菜单末尾新增第 9 项「编写背景着色器」（`LibraryPromptShader` / `LibraryPromptTitleShader`），复制时自动填入当前用户的实际插件目录（`BackgroundShaderPluginService.GetDefaultRootDirectory()`）及完整 `manifest.json` / `ps_4_0` HLSL 契约说明；将 `LibraryPromptTitleLyrics` 文案由「翻译缺失歌词」统一调整为「补充缺失的翻译」（7 语种同步更新）。
- `skills/sincerus-library/SKILL.md`、`README.md`、`README.en.md`：同步将 `SKILL.md` 描述中的「翻译缺失歌词」改为「补充缺失的翻译」；更新中英文 README 的动态着色器背景说明（5 种内置 + 目录式社区 HLSL/CSO 热重载插件及文档/示例链接，注明原渐变流动与色彩共振已迁出为预编译示例）、Agent/CLI 提示词列表（9 类）与 `LyricsTranslation` 表名，并补充社区着色器插件数据目录。

## 2026-12-23 修复着色器插件系统审查发现的时序、TDR 探针、哈希校验与回归问题

- `External/AnimatedWin2dControls/AnimatedWin2dControls/Background/Hlsl/{D2DShaderCompiler,HlslPluginBackgroundRenderer}.cs`、`Controls/NowPlayingCanvas.cs`、`View/PlayingDetailControl.xaml(.cs)`、`ViewModel/AppViewModel.Settings.cs`：`BackgroundShaderParameters` 改为 `DependencyProperty` 并通过 `x:Bind` 与 `BackgroundShaderId` 同步传入（消除首次打开参数未生效与修改滞后一拍），增加 `EnsureActivePluginLoaded` 闭合启动竞态；分离 `_paramGate` 锁并增加 uniform 脏检查（异常回退同步复位 `_seedUploaded`/`_paramsDirty`）；`AutoSdr` 模式向着色器注入 `uHdrWhite = 0` 避免双重 HDR 变换；`LoadResources` 捕获损坏字节码异常转为熔断回调，渲染器释放 `_gate` 后再派发失败/健康回调，仅在真实 `Draw + Flush` 成功后计数健康帧；SDR↔HDR 设备切换时重新布防 TDR 探针；`PlayingDetailControl.OnShaderPluginsReloaded` 在 UI 线程复核 `ids.Contains(currentId)`；`D2DShaderCompiler` 按入口文件子目录解析 `#include`、传递共享锁重试标志、在 `finally` 兜底释放未关闭原生缓冲并修正 `ps_4_0` 注释。
- `Services/Shaders/{ShaderPluginManifest,ShaderQuarantineStore,ShaderDirectoryScanner,BackgroundShaderPluginService}.cs`、`Services/StartupCoordinator.cs`：`sourceCompileHash` 改为剥离 BOM 并归一化 LF（修复 CRLF 示例包 `precompiledHash` 失配）；增加 DXBC 容器、块表边界与 `SHDR`/`SHEX` 最小长度校验；重复 ID 落败项保留原始编译结果与 `NewestWriteUtc`（删除胜出者后立即升格，顶层 `IOException` 回退不翻转胜出者）；诊断目录加入指纹去重；嵌套目录遍历改为有界栈遍历（`MaxDirsPerPlugin = 64`）并拦截子目录联接点；拦截畸形 JSON `[null]` 元素并隔离单目录异常；修复顶层 `IOException` 清空插件表、`.hlsli` 共享锁被吞及单头文件异常漏算后续头文件；`ShaderQuarantineStore` 增加按 `(LastWriteTimeUtc.Ticks, Length)` 缓存并过滤 `null` 项；`GetCurrentHostVersion` 优先读取 `Package.Current.Id.Version` 并规整 4 段版本号比较；`ReportRenderHealthy`/`ReportRenderFailure` 经 `_stateLock` 串行化单读者后台队列并修复退出丢隔离竞态，`IsStatePath` 增加目录边界分隔符，`RefreshAsync` 保留重试信号，`RunScanCoreAsync` 取消后放弃发布，`ShutdownAsync` 等待在途刷新与状态队列并清除探针；启动崩溃记录通过 `StartupQuarantinedEntry` 在设置恢复后回退 `builtin:fluid`。
- `State/AppearancePreferencesState.cs`、`Services/SettingsCoordinator.cs`、`Model/BackgroundShaderUiModels.cs`、`ViewModel/{Pages/SettingsViewModel.Shaders,ListeningReportViewModel}.cs`、`View/SubView/Settings/CoverBackgroundSettingsControl.xaml`、`View/SubView/SettingsDialog.xaml`、`View/SettingsPage.xaml(.cs)`、`docs/ShaderBackgroundPluginGuide.md`：修复旧枚举同值切回内置着色器无效、参数滑块无防抖写盘、`SettingsPage`/`SettingsDialog` 双入口不同步及缺失插件无法直接点选流体；抽取 `BackgroundShaderOptionFactory` 并在无关目录更新时保留活动参数控件；ComboBox 模板改为 `Grid` 修复省略号与徽章裁切；设置页宽屏标题与分类栏改为外层统一 `Margin="0,4,0,6"` 对齐垂直中线；指南示例 `minHostVersion` 改为 `1.4.3`。
- `_tools/StatsCoverUiRegression/{StatsCoverUiRegression.csproj,Program.cs,ListeningReportChecks.cs}`：适配 `ListeningReportViewModel` 新构造函数、`BackgroundShaderOptionItem`、`SelectedShaderOption` 与按 ID 查索引，恢复回归工程编译。
- 验证：`AnimatedWin2dControls`、`DrawPathProbe`、`StatsCoverUiRegression` Release/x64 构建 0 错误；`ShaderFixesVerifier` 23/23 通过（含并发 `ReportRenderFailure` 单读者排水、`quarantine.json` `[null]` 容错与超限 `.hlsli` 不漏算后续头文件）；经独立代码审查子代理复审并修复全部高/中/低优先级问题；全新目录 `WinUIMusicPlayer` Release/x64 剪裁及 ReadyToRun 发布 0 错误且符号核验通过；静态检查 25 个修改文件全 CRLF、XAML 零 `{Binding}`、`GetString` 无属性后缀键。未执行：GUI 实机播放页/设置页交互及真实显卡 TDR 触发测试。

## 2026-12-23 修复着色器热重载/刷新栈溢出冻结，并迁出渐变流动与色彩光带为预编译示例插件

- `ViewModel/Pages/SettingsViewModel.Shaders.cs`、`ViewModel/ListeningReportViewModel.cs`：修复 `SelectedBackgroundShaderOption`（及 `SelectedShaderOption`）无后备字段且在 setter 中无条件触发 `OnPropertyChanged()`，导致列表刷新时与 WinUI 3 `ComboBox.SelectedItem` 双向绑定同步重入引发 `0xc00000fd` 栈溢出冻结/闪退；新增后备字段与全程 `_updatingShaderSelection` 重入守卫，移除手动刷新后的重复 UI 刷新，并安全延迟获取 UI `DispatcherQueue`。
- `Services/Shaders/{BackgroundShaderPluginService,ShaderDirectoryScanner}.cs`、`External/AnimatedWin2dControls/AnimatedWin2dControls/Background/{BackgroundShaderModels,Hlsl/HlslPluginBackgroundRenderer}.cs`：`RefreshAsync` 强制移至后台线程扫描，且仅在目录变化/首扫/显式刷新时发布 `ReplacePlugins`；静态纹理改为在扫描后台线程经 `BitmapDecoder` 解码为预乘 RGBA8 像素，渲染线程同步 `CreateFromBytes` 上传，消除 UI 线程 `.GetAwaiter().GetResult()` 阻塞风险。
- 删除内置 `GradientFlowEffect.cs`、`GradientFlowBackgroundRenderer.cs`、`ChromaticResonanceEffect.cs`、`ChromaticResonanceBackgroundRenderer.cs`；更新 `BackgroundShaderMode`（保留 `WavyBackground = 5` 原编号）、`BackgroundShaderId`、`BackgroundShaderRegistry`、`BackgroundShaderRenderer`、`NowPlayingCanvas`、`AppearancePreferencesState`、`MusicDatabaseService`、`AppViewModel.Settings`、`SettingsAutomationService`、`SettingsDialog.xaml(.cs)`（同步改为编译期 `x:Bind` 动态列表）及 7 语种 `Resources.resw` 与 3 个 `_tools` 回归用例；旧配置中的 `4`/`6` 及 `"builtin:gradient-flow"`/`"builtin:chromatic-resonance"` 统一回退到 `FluidBackground`（`builtin:fluid`）。
- `Services/Shaders/{ShaderPluginManifest,ShaderDirectoryScanner}.cs`、`docs/ShaderPluginSamples/{gradient-flow,chromatic-resonance}/` 与 `docs/ShaderBackgroundPluginGuide.md`：支持 `entry: "*.cso"` 与可选 `precompiled` + `precompiledHash`（匹配时免编译秒开，修改源码自动失效重编译），将原渐变流动与色彩光带 1:1 移植为 HLSL 并预编译 `ps_4_0` `shader.cso` 放入 `docs/ShaderPluginSamples/`。
- 验证：`CompileAndVerify` 通过旧值回退断言、5 个示例包（含 2 个预编译 `.cso` 免编译快路径）SDR/HDR/96&144 DPI/海报导出、后台 RGBA8 纹理零文件锁与 `precompiledHash` 失效重编译；静态校验 29 个文件全 CRLF、4 个 XAML 零 `{Binding}`、7 语种键完整无残留。

## 2026-12-23 播放页背景着色器支持目录式社区 HLSL 插件热加载

- `External/AnimatedWin2dControls/AnimatedWin2dControls/Background/*`（`BackgroundShaderId.cs`、`BackgroundShaderModels.cs`、`BackgroundShaderRegistry.cs`、`Hlsl/D2DShaderCompiler.cs`、`Hlsl/ShaderBytecodeCache.cs`、`Hlsl/HlslPluginBackgroundRenderer.cs`）：新增统一着色器注册表（内置 7 项 + 动态插件）与系统 `d3dcompiler_47.dll` 编译管线（`ps_4_0`、零反射 `UnmanagedCallersOnly` `ID3DInclude` 沙箱、`#line 1` 精确行号报错、`.cso` 内容哈希缓存），并基于 Win2D `PixelShaderEffect` 实现单 CLSID 复用的插件渲染器（托管双槽封面交叉淡化、内存解码静态纹理 `frac`/`saturate` 采样、FP16 降采样与后模糊、SDR→HDR `ScRgbPlaybackEffect` 自动包装及失败熔断回调）。
- `External/AnimatedWin2dControls/AnimatedWin2dControls/Renderer/Background/{BaseBackgroundRenderer,ChromaticResonanceBackgroundRenderer,BackgroundShaderRenderer}.cs` 与 `Controls/NowPlayingCanvas*.cs`：新增 `SetAudioBands` / `ApplyParameters` / `InheritStateFrom`（热重载继承 `Time` 保持动画连续），`NowPlayingCanvas` 支持 `BackgroundShaderId`、声明式参数快照、10 帧稳定探针与四频段零分配音频能量驱动；`BackgroundShaderRenderer.RenderCoverStillAsync` 改为按 ID/参数/预览时间渲染并在插件异常时回退内置流体。
- `Services/Shaders/{ShaderPluginManifest,ShaderQuarantineStore,ShaderDirectoryScanner,BackgroundShaderPluginService}.cs`、`App.xaml.cs`、`Services/StartupCoordinator.cs`：新增社区插件目录（`Documents\OriginalSoundPlayer\ShaderBackgrounds\`）扫描与热重载服务，支持 1 层解压防套娃识别、隐藏/系统目录忽略、UTF-8 BOM 兼容、路径穿越与符号链接拦截、文件数/体积/纹理尺寸限额、零文件句柄占用内存读取、写入锁退避重试、增量指纹复用、重复 ID 裁决、删除检测及 `.state\active-probe.json` / `quarantine.json` TDR 自动熔断隔离（源码内容哈希变化自动解除）。
- `Model/SaveSettings.cs`、`State/{AppearancePreferencesState,PreferencesState}.cs`、`Services/{MusicDatabaseService,SettingsSnapshotFactory,SettingsCoordinator,CoverPresentationService}.cs`、`Utils/BindUtils.cs`、`Model/BackgroundShaderUiModels.cs`、`ViewModel/{AppViewModel*,Pages/SettingsViewModel*,ListeningReportViewModel}.cs`、`View/{PlayingDetailControl,SubView/Settings/CoverBackgroundSettingsControl,ListeningReportPreviewDialog}.xaml(.cs)` 与 7 语种 `Strings/*/Resources.resw`：新增 `BackgroundShaderId`/`BackgroundShaderParams` 持久化（兼容并同步旧整型 `BackgroundShader`），封面解码改为按 `NeedsArtwork` 能力驱动，设置页采用极简入口（动态 `ComboBox` + 打开目录/刷新按钮 + 就地错误 `InfoBar` + 动态 `ItemsRepeater` 参数表单，全部使用 `x:Bind` 与无属性后缀独立本地化键 `BackgroundShaderName_*`/`ShaderPlugin*`），并在 `docs/ShaderBackgroundPluginGuide.md` 与 `docs/ShaderPluginSamples/` 附带编写指南与 3 个示例插件。
- 验证：实机 Win2D 1.4.0 通过 `Win2dShaderSmoke` / `ShaderPluginTests`（3 个示例插件 SDR/HDR/96&144 DPI/海报导出、防套娃、安全限额、重复 ID、删除通知、共享冲突重试、零文件锁删除、TDR 隔离与哈希变更自动解除、UTF-8 BOM、wrap/clamp 采样）；静态校验零 `{Binding}`、7 语种 16 个新键无冲突且全覆盖、42 个文件均为 CRLF；Release/x64 剪裁发布通过（0 错误），并修复 `ShaderParameterTemplateSelector` 的 `CsWinRT1028` 提示。未执行：GUI 实机端到端打开播放页/设置页手动拖拽与真实显卡 TDR 触发测试。

## 2026-12-23 设置页顶部分类栏下外边距对齐音乐库

- `View/SettingsPage.xaml`、`View/SettingsPage.xaml.cs`：将 `SettingsNavScroll`（承载 `SectionSelector`）的下外边距由宽屏 `0` / 窄屏 `4` 统一改为 `6`，与音乐库 `WrapPanel` 的下外边距（6）一致，其余间距不变。

## 2026-12-22 托盘菜单固定宽度为 200 并启用超长文字省略号

- `Controls/NotifyIconControl.xaml`、`Style/ComboBoxNMenuFlyoutStyle.xaml`：移除无效的 `MenuFlyoutPresenterStyle` 覆盖（含 `Border.Resources` 局部 `MenuFlyoutItemTextTrimming`——`H.NotifyIcon` 的 `SecondWindow` 模式不会应用该 presenter 资源作用域），保留首项 `MenuFlyoutItem` 上的 `Width="200"`，并在 `MenuFlyoutItem`/`ToggleMenuFlyoutItem`/`RadioMenuFlyoutItem`/`MenuFlyoutSubItem` 模板的 `TextBlock` 上直接设置 `TextTrimming="CharacterEllipsis"`（替代默认值为 `Clip` 的 `MenuFlyoutItemTextTrimming`）。

## 2026-12-22 扩展设置页曲库命令行预设提示词并改为下拉选择

- `ViewModel/LibraryOnboardingViewModel.cs`、`View/SubView/Settings/GeneralSettingsControl.xaml` / `.xaml.cs` 与 7 语种 `Strings/*/Resources.resw`：将「示例提示词」从 3 个固定按钮改为 `ComboBox` 下拉选择 + 单个「复制」按钮（卡片描述保持简洁，不额外展开提示词全文预览），并简写 `LibraryAccessHint.Text` 三档权限说明；融合并补齐 8 条覆盖全部主要功能的提示词（只读曲库体检、补全缺失标签、翻译缺失歌词、音频识词与纯音乐、纠正/分组与写文件、批次续做与撤销、数据库检查与压缩、在线查询与调整设置），保留 `CopyPrompt` 兼容门禁符号检查并清理 3 个旧按钮资源键。

## 2026-12-22 修复代码审查高/中优先级缺陷、拆解歌词编辑协调器并优化批量查询与迁移内存

- `Services/LibraryDatabaseMigration.UnifiedLyrics.cs`、`TrimmerRoots.xml`、`Services/Lyrics/LyricsRepository.cs`：为 v27→v28 迁移私有 DTO 添加 `[DynamicDependency]` 并在 `TrimmerRoots.xml` 显式保活 `LyricsTranslationRecord` / `LyricsMigrationConflictRecord`；`LyricsGuard_Translation_UPDATE`/`DELETE` 同步失效物理文件键 `file:<pathHash>`；v27 `storage='file'` 含正文记录保留为数据库回退、无正文但侧车存在时校验并写入文件哈希、缺失时记录 `LyricsMigrationConflict`；JSON `ownerId`/`revision` 校验数字类型防止脏数据中断迁移；`promotedOriginals` 仅保留哈希且按 256 行分批分页读取；移除未调用的 `HasVersionTranslationAsync` / `CacheLanguageKey`。
- `Services/Lyrics/LyricsTranslationRebind.cs`、`Services/Automation/GroupEdits.cs`、`Services/SongVersionStore.cs`、`Services/SongVersionStore.Automatic.cs`：补齐 SQLitePCL 全部 `prepare`/`bind`/`step` 返回码校验，防止 INSERT 失败后提交孤立 DELETE；修复合组撤销硬编码 `before.Songs[0].Id` 导致 `sourceSongId > targetSongId` 时译文错绑目标歌及修订号硬编码问题；手动/自动合并原词相同的歌曲时同样重绑非目标歌未覆盖成员的 `LyricsTranslation`。
- 新增 `Services/Lyrics/LyricsEditorCoordinator.cs` 并瘦身 `ViewModel/Controls/LyricsEditorViewModel.cs`、`ViewModel/Controls/MusicDetailsViewModel.cs`、`Services/MusicDatabaseService.Metadata.cs`：将来源解析、侧车哈希校验、变更分类与保存文档构建下沉至后台协调器，UI 线程仅提交结果；`QueueMetadataWriteAsync` 支持字段级歌词与语言译文单事务提交（修复“保存到文件”同时改原词+译文漏写译文及两事务部分提交）；`LyricsRepository.SaveAsync`/`SaveFieldsAsync` 将 `LyricsEditConflict` 捕获移出事务避免部分提交；保存后按实际提交字段回写基线与来源，避免破坏叠加译文或本地侧车原词；修复仅改发音将叠加译文写入共享 `SongLyrics.TranslatedLyrics`；补齐 `LyricsTranslation` 并发修订与原词存在性校验；修复 `ShareDraftWith` 过早跳过未加载版本侧车、KRC/TTML `LocatorHash` 改用导入前哈希、空行列表仍构建默认绑定、多语种目标语稳定优先、混排分离重绑及 `ownerId == 0` 保护；更新 `HomeUiRegression` / `LyricsUiRegression` 工程与适配器。
- `Services/Automation/LyricTasks.cs`、`BatchChanges.cs`、`BatchEngine.cs`、`LibraryReader.cs`、`Services/AutomationHost/LibraryAutomationHost.cs`、`AutomationRecovery.cs`、`Services/LibraryDatabaseMigration.Player.cs`、`Services/MusicDatabaseService.cs`、`Services/LyricsRefreshService.cs`：`fill` 写文件保护已有 `_Pronunciation.lrc`（返回 `pronunciation_present`）并校验对齐；文件译文撤销前核验绑定仍为 `file`/`Automation`；修复已有纯音乐行 `correct` 的 `PreviousLyrics` 冲突；`TaskId` 同时纳入 DB/文件两份代次支持二次纠正；`Suppressed=1` 返回 `cleared`；数据库优先缺失时回退本地侧车；历史 v1 纯元数据撤销子批次置 `PlanVersion=2` 支持多块 `resume`；被动重配保留有效有限 `WriteUntil`；启动归档捕获 `InvalidDataException`；延迟自动分组纳入 `PlayerLibrarySession.OpenAsync` 退出屏障并透传取消令牌（单签名尾部可选 `afterOpen = null`，兼容 6 参数调用方与发布探针）；`LibraryReader.Capture` 批量读取译文与状态消除 N+1 并计入字节预算；显式发音轨在仅开粤语时正常投影展示。
- 统一修复 6 个 LF 文件及新增文件的 CRLF 行尾，清理 `docs/Agent曲库自动化接口设计.md` 与 3 处过时审批注释，并在 `SongVersionRegression`、`LyricsUiRegression`、`LyricsUnificationRegression` 与 `PublishedLibraryMigration.cs`（含非空 v27 剪裁升级）补充对应回归测试。

## 2026-12-22 统一归档与译文重绑、修复分组空覆写、移除闲置文件批次审批体系

- `Services/Automation/LibraryCompact.cs` 与 `Services/AutomationHost/AutomationRecovery.cs`：启动自动归档改为直接复用 `LibraryCompact.ArchiveExpired(..., maxCount: 1)`，统一清理 `LyricsMutationState.CurrentChangeId`，消除 30 天归档后改组长期误报 `lyrics_in_use`/`translation_in_use` 的隐患。
- 新增零依赖（仅 `SQLitePCL`）共享助手 `Services/Lyrics/LyricsTranslationRebind.cs`，由 `Services/SongVersionStore.cs` 与 `Services/Automation/GroupEdits.cs` 共同调用（同步链接至 `Sincerus.Cli.csproj` 及 7 个回归工程）；修正 `GroupPlan.cs`/`GroupEdits.cs`，源曲无有效歌词时不再插入空的 `VersionLyricsOverride` 占位行。
- `Services/Automation/BatchChanges.cs`：清理 `MatchesOwner` 中 v27 遗留的 `"lyrics"`/`"translation"` JSON 反序列化死分支。
- 移除已闲置的文件批次审批体系（`BatchApproval.cs`、`LibraryApprovalService.cs`、`LibraryReviewViewModel.cs`、`LibraryReviewDialog.xaml/.cs`、`LibraryReviewFixture.cs`、设置页「待审批的文件批次」卡片、29 条 7 语种本地化键、技能说明及门禁旧审批断言）；保留 `ReadPolicy.RequireFileApproval` / `BatchHeader.RequiresApproval` / `BatchResult.Approval` / `EditPreview.RequiresApproval` 为可空兼容字段（`WhenWritingNull`），零升库、兼容现有 `access.json` 与历史回执。
- 修复 `ViewModel/Controls/LyricsEditorViewModel.cs` 中 `LoadCoreAsync` 4 处 `.ConfigureAwait(false)` 导致的 WinUI 跨线程异常 `0x8001010E`，并补充 UI 线程亲和性回归测试。

## 2026-12-22 统一本地侧车读取、补齐歌词/发音来源显示并接入 CLI 发音字段

- 新增共享 `Services/Lyrics/LyricsSidecarReader.cs`，将 `Services/LyricsRefreshService.cs` 与 `ViewModel/Controls/LyricsEditorViewModel.cs` 的本地同目录侧车读取合并为单一入口（支持 `.krc`/`.qrc`/`.lrc`/`.ttml` 及 `_Translated.*`/`_Pronunciation.*` 精确文件名记录）；同步更新 4 个链接相关 `_tools/*.csproj` 测试工程。
- `ViewModel/Controls/LyricsEditorViewModel.cs`、`Services/MusicDetailsEditorFactory.cs`、`View/Controls/MusicDetailControl.xaml` 与 7 语种 `Strings/*/Resources.resw` 新增原词（`OriginalSourceNotice`）与发音（`PronunciationSourceNotice`）来源显示，并为译文来源补充 `LocalFile` 与 `FeiNiuCache`；详情编辑器按 `LyricsSourceOrder` 读取本地同目录文件并展示文件名，支持 `LyricsRomanizer` 本地预览发音（仅预览不误落库），对 `LocalFile` 隔离跨版本草稿且元信息保存不覆盖曲库原词。
- `Services/Lyrics/LyricsDocumentPolicy.cs`、`LyricsLanguagePolicy.cs`、`ViewModel/LibraryAccessViewModel.cs`、`Services/Automation/*.cs` 与 `Services/LibraryDatabaseMigration.UnifiedLyrics.cs` 将 `pronunciation` 接入 CLI / MCP 自动化链路：`ReadPolicy`（字符串字段保证记录值相等）与 `AudioTask` 暴露发音开关及语种清单，仅在对应语种开启时接受对齐的 `pronunciation` LRC（否则返回 `pronunciation_not_needed` / `pronunciation_misaligned`），写库至 `VersionLyricsOverride.PronunciationLyrics` 或三档导出 `<stem>_Pronunciation.lrc` 并支持完整撤销与触发器守卫；同步修复 `BatchChanges.cs` 中 `PhysicalFileKeys[^1]` 对多文件键顺序的假设。
- `External/Sincerus.Cli/Program.cs`、`McpTools.cs` 与 `skills/sincerus-library/{SKILL.md,references/commands.md}` 更新 `--help`、MCP Schema 与技能文档（同步至本地已安装技能与发布包）。

## 2026-12-22 统一歌词与多语言译文存储架构（v28）并修复管道瞬态断连误报

- `Services/LibraryDatabaseMigration.UnifiedLyrics.cs`、`LibraryDatabaseMigration.cs`、`MusicDatabaseService.cs`、`Services/Lyrics/LyricsDocumentPolicy.cs` 与 `Model/MusicLyricsRecord.cs` 升至 v28：废弃 `AutomationLyrics` / `AutomationTranslation` 覆盖表及 14 个会清空歌词的旧触发器，改为 `VersionLyricsOverride`（版本原词与 `Instrumental`）、`LyricsTranslation`（主键 `(MusicId, LanguageKey, OriginalBindingKey)`，支持库内与侧车文件双来源）、`LyricsMutationState`（代际与所有权）三表正交结构并新增 `LyricsMigrationConflict` 留档迁移冲突；仅安装元数据级 `UPDATE`/`DELETE` 守卫（零 `INSERT` 触发器），在升级初始化前解除旧触发器并推迟自动分组，彻底根治惰性写入空 `LegacyUnknown` 行抹掉原词/译文的问题。
- `Services/Lyrics/LyricsRepository.cs`、`Services/LyricsRefreshService.cs`、`ViewModel/Controls/LyricsEditorViewModel.cs`、`Services/MusicDatabaseService.Metadata.cs`、`Services/SongVersionStore*.cs` 与 `Services/AutomationHost/LibraryEnrichmentReader.cs`（移除 `AcceptedLyrics.cs`）统一 6 级译文解析与侧车哈希校验，实现字段级编辑保存（`SaveDetailsFieldsAsync`、`Suppressed=1` 显式清除、仅译文保存不递增原文修订号）、同组版本草稿隔离，并确保仅保存标签排队写入时保留已有显式歌词写回请求。
- `Services/Automation/*.cs`、`Services/AutomationHost/LibraryAutomationHost.cs`、`External/Sincerus.Cli/Commands.cs` 与 `skills/sincerus-library/*` 同步升级至 `Wire.SupportedMain = 28` 与 `PlanVersion = 2`（升级前未执行计划与旧歌词/分组撤销安全返回 `schema_upgraded`，保留已迁移内容），`access.json` 升级重签时保留有限授权，`LibraryCompact` 补充新表孤儿清理与归档退役；同时将 `AutomationPipe.SendAsync` 合并为单次池化写帧，并为 `Commands.RequestAsync` 握手前与只读查询的命名管道瞬态 `IOException`/`EndOfStreamException` 增加一次短退避重试与 `not_ready` 归类，避免误报 `storage_error`（退出码 `8`）。
- `_tools/SongVersionRegression`、`_tools/LyricsUnificationRegression`、`_tools/LyricsUiRegression`、`_tools/HomeUiRegression` 与 `_tools/LibraryMigrationGate` 补充 v27→v28 升级与 `musicId=63` 场景回归，更新裁剪入口断言（`SaveDetailsFieldsAsync` / `CommitDetailsCoreAsync`）、`v25-split` 旧摘要 `schema_upgraded` 校验与 `PublishedLibraryMigration.cs` 模拟源库触发器清理，并同步更新随包与已安装的 `skills/sincerus-library`。

## 2026-12-22 歌曲详情歌词编辑页直接展示 CLI / 缓存译文及来源说明

- `Services/Lyrics/LyricsRepository.cs` 在 `GetForEditingAsync` 回退至 `AutomaticLyrics` 时保留 `Revision`/`OwnerId` 并返回准确的 `SourceKind`。
- `Services/AutomationHost/AcceptedLyrics.cs`、`App.xaml.cs`、`Services/MusicDetailsEditorFactory.cs` 新增并注册 `LyricsAutomationReader`（实现 `ILyricsAutomationReader`），按版本读取并校验 `AutomationLyrics`、`AutomationTranslation` 及匹配的本地侧车原词。
- `ViewModel/Controls/LyricsEditorViewModel.cs` 分离 `PersistedDocument` 与 `BaselineDocument`，在编辑页加载时自动回填 CLI / AI 缓存译文而不污染未修改的保存，隔离同组多版本草稿共享，并暴露 `TranslationSourceKind` 与 `TranslationSourceNotice`。
- `ViewModel/Controls/MusicDetailsEditorViewModel.cs`、`View/Controls/MusicDetailControl.xaml`、`Strings/*/Resources.resw` 移除歌词页 `InfoBar`（`CliTranslationNotice`）及已废弃文案，改为在「译文」页签文本框上方用 `TextBlock`（`x:Bind`）显示当前译文来源（同步全部 7 种语言资源）。
- `_tools/HomeUiRegression/EditorAdapters.cs` 与 `_tools/LyricsUiRegression/EditorRecoveryChecks.cs` 修正桩签名并补充 CLI 叠加、元信息保存隔离、来源切换与跨版本共享隔离回归。

## 2026-12-21 修复 CLI / MCP 歌词撤销、音频导出和在线设置同步

- `Services/Automation/Batch*.cs`、`LibraryReader.cs`、`LyricTasks.cs` 与 `Services/Lyrics/LyricsParser.cs` 校验译文时间，阻止原词改写误删其他译轨，修复连续纠正后无法逐层撤销的问题并兼容旧批次。
- `Services/Automation/AutomationAudioCache.cs` 与 `AutomationAudioTranscoder.cs` 合并同进程同曲转码，减少缓存命中时的目录遍历，处理坏帧、空输出、取消与编码器资源释放。
- `External/Sincerus.Cli` 与 `skills/sincerus-library` 为音频导出补齐目标语言参数，修正设置参数校验，并说明离线路由、文件备份和撤销限制。
- `Services/AutomationHost/SettingsAutomationService.cs` 与 `ViewModel/Controls/DspSettingsViewModel.cs` 按需初始化设置表，跳过未变化的设置写入，避免 DSP 面板用旧值覆盖在线修改。
- `WinUIMusicPlayer.csproj` 与 `_tools/LibraryMigrationGate` 补齐独立发布目录的托盘图标，校验图标并扩充 CLI / MCP 集成回归。

## 2026-12-21 新增 CLI / MCP 在线程序设置读写（含音频与 DSP 安全子集）

- `Services/Automation/SettingsProtocol.cs` 与 `Protocol.cs` 新增 `settings` 协议消息（`list`/`get`/`set`/`reset`）与源生成 JSON 类型（无反射、兼容剪裁与 NativeAOT）。
- `Services/AutomationHost/SettingsAutomationService.cs`、`Model/AppSettings.AudioResponse.cs`、`ViewModel/Controls/DspSettingsViewModel.cs` 与 `App.xaml.cs` 注册并实现 `general`、`appearance`（含 `appearance.spectrum.*`）、`lyrics`、`desktopLyrics`、`audio`（安全子集）与 `dsp`（安全子集）静态白名单，在 UI 线程全量校验后原子应用、同步 IPC/桌面歌词/打开中的 DSP 视图并立即刷盘；排除命令行权限、凭据、任意文件路径与原始音频端点，动态检查许可限制（`license_required`）。
- `Services/AutomationHost/LibraryAutomationHost.cs`、`ViewModel/LibraryAccessViewModel.cs` 与 `_tools/LibraryMigrationGate/Run.ps1` 接入 `RunSettingsAsync`（写入沿用二档及以上 `RequireWriteGrant`，默认允许、无新增 UI 开关，经 `_writeGate` 串行）并在策略变更重启管道前等待在途设置写入回包完成；新增剪裁符号断言 `RunSettingsAsync`。
- `External/Sincerus.Cli/Commands.cs`、`McpTools.cs`、`Program.cs` 与 `skills/sincerus-library` 文档新增 `settings list|get|set|reset` 及 `settings_list|settings_get|settings_set|settings_reset`（全部仅在线模式，离线返回 `online_required` 退出码 `4`，未知键返回 `unknown_setting` 退出码 `2`，许可受限返回 `license_required` 退出码 `3`），支持 `--dry-run` 预览 `before`/`after`。

## 2026-12-21 曲库自动化管道升级为有界多实例并发并限制并发转码

- `Services/AutomationHost/LibraryAutomationHost.cs` 将命名管道从单连接串行改为 16 实例并发监听（首实例保留 `PipeOptions.FirstPipeInstance` 排他校验），只读查询与 `audio_export` 转码可并发执行，变更操作（`compact` 写入与 `batch` 写入）经 `_writeGate` 串行执行避免并发触发 `editor_busy`；停止时等待全部 worker 退出并释放全部管道句柄。
- `Services/Automation/AutomationAudioCache.cs` 与 `LyricTasks.cs` 新增异步 `PrepareAsync` 与 `TranscodeGate`（上限 `Math.Clamp(ProcessorCount / 2, 2, 4)`），命中缓存与透传路径跳过门闩，冷转码排队不占用线程池并在入闩后二次检查复用同曲并发转码结果。

## 2026-12-21 修复 CLI 转码/缓存审查问题并支持纯音乐标记

- `Services/Automation/AutomationAudioTranscoder.cs` 抽出 `NormalizeChannelLayout` 并在解码帧比对前归一化 `AV_CHANNEL_ORDER_UNSPEC`；`RebuildSwr` 切换重采样器前冲刷旧残留样本；编码端 `avcodec_receive_packet` 循环结束校验返回码（非 `EAGAIN`/`EOF` 抛 `transcode_failed`）；`FrameChunker` 仅在 `_capacity > 0` 时分配帧且 `Flush` 移除多余 `ReallocFrame()`。
- `Services/Automation/AutomationAudioCache.Store.cs`（拆分自 `AutomationAudioCache.cs`）、`Helper/DiskCacheMaintenance.cs`、`ViewModel/Pages/WebDavSourcesViewModel.cs`、`Services/Automation/LyricTasks.cs`、`Services/AutomationHost/LibraryAutomationHost.cs` 与 `_tools/SmtcCoverRegression`/`PlaybackNavigationRegression` 回归工程：拆分零依赖存储层修复回归工程编译；`PruneIfExists`/`Prune` 返回是否实际删文件并并入 `DiskCacheMaintenance` 的 `trimmed` 通知；`ClearCacheAsync` 同步清空 `CliAudio`；缓存覆盖被占锁（含 `UnauthorizedAccessException`）时优先复用并避免误报 `access_denied`；FFmpeg 加载异常（`EntryPointNotFoundException`/`BadImageFormatException`/`NotSupportedException`/对应 `TypeInitializationException`）统一映射 `transcode_failed`；管道单请求超时改用 2s 回复预算回传 `timeout` JSON。
- `Services/Automation/Protocol.cs`、`BatchProtocol.cs`、`LyricTasks.cs`、`LibraryReader.cs`、`BatchEngine.cs`、`BatchChanges.cs`、`Services/AutomationHost/AcceptedLyrics.cs`、`External/Sincerus.Cli/McpTools.cs` 与 `skills/sincerus-library` 文档：在保持 v27 表结构零迁移的前提下，复用 `AutomationLyrics`（`Lyrics = NULL` + `Source.instrumental = true`）支持受控 `instrumental: true` 纯音乐提案（预演返回 `would_mark_instrumental`，禁止同时传 `lyrics`/`translation`/`writeFile`），`lyrics_original_missing` 自动过滤、`lyrics_audio_export` 返回 `state="instrumental"`、播放回退与详情摘要忽略纯音乐标记；显式 `intent: "correct"` 可覆盖为真实原词且支持完整撤销链（`onlyFields: "lyrics"`）与 `SongLyrics`/`VersionLyricsOverride` 自动失效。

## 2026-12-21 CLI / MCP 音频识词接入自带 FFmpeg 自动轻量转码与缓存清理

- `Services/Automation/AutomationAudioTranscoder.cs`、`External/Sincerus.Cli/Sincerus.Cli.csproj` 新增按需懒加载同目录 FFmpeg 9.0.1 DLL 的轻量转码器（`mp3` 单声道 24 kHz 64 kbps、剥离封面与元数据、禁用 FFmpeg 日志避免污染 JSON/MCP 输出、支持中途输入格式变化与取消）。
- `Services/Automation/AutomationAudioCache.cs`、`Protocol.cs`、`LyricTasks.cs`、`LibraryReader.cs`、`ViewModel/LibraryAccessViewModel.cs`、`Services/AutomationHost/LibraryAutomationHost.cs`、`External/Sincerus.Cli/Commands.cs`、`McpTools.cs`、`Program.cs` 为 `lyrics audio-export` / `lyrics_audio_export` 新增 `--prepare auto|always|none`（默认 `auto`：非 MP3 或 >12 MiB MP3 自动转码，小 MP3 透传），在保持 `audioPath`/`taskId` 语义不变的前提下返回 `preparedAudioPath`/`preparedFormat`/`preparedSizeBytes`/`transcoded`；在线/离线超时分别放宽至 60s/65s。
- 缓存写入设置中通用缓存目录（`ReadPolicy.CacheRoot` 同步自 `MusicCoverCache`）的 `CliAudio` 子目录，单次准备与主程序后台维护均自动执行 24 小时 TTL 与 256 MiB LRU 清理（严格校验哈希命名与重解析点）；`Helper/CacheSizeCalculator.cs`、`Helper/DiskCacheMaintenance.cs` 与 `_tools/PlaybackNavigationRegression/CacheSizeRegression.cs` 接入缓存统计与配额管理，同步更新 `skills/sincerus-library/SKILL.md` 与 `references/commands.md`。

## 2026-12-21 支持 CLI / MCP 音频识词生成原词与译文（存库或导出 .lrc）

- `Services/LibraryDatabaseMigration.cs`、`LibraryDatabaseMigration.Batches.cs`、`LibraryDatabaseMigration.Edits.cs` 与 `Services/Automation/Protocol.cs` 升至 v27（`Wire.SupportedMain = 27`），新增 `AutomationLyrics` 表、索引与 `SongLyrics`/`VersionLyricsOverride`/`Music`/`AutomationTranslation` 联动失效触发器；归档（`AutomationRecovery.cs`、`LibraryCompact.cs`）排除 `'lyrics'` 字段 `AfterValue`。
- `Services/Automation/Protocol.cs`、`BatchProtocol.cs`、`External/Sincerus.Cli/Commands.cs`、`Program.cs`、`McpTools.cs` 新增 `lyrics original-missing` / `lyrics_original_missing`（一档只读，不暴露路径）与 `lyrics audio-export` / `lyrics_audio_export`（二档及以上返回经校验的本机音频绝对路径、格式、时长、大小与基线 `taskId`）；扩展 `Proposal` 支持 `lyrics` + 可选 `translation`，并为原词和译文提案开放 `intent: "fill" | "correct"` 与三档 `writeFile: true`。
- `Services/Automation/LibraryReader.cs`、`LyricTasks.cs`、`AutomationFiles.cs`、`BatchEngine.cs`、`BatchChanges.cs`、`GroupPlan.cs` 与 `Services/AutomationHost/LibraryApprovalService.cs` 实现原词/译文存库与同目录 `<stem>.lrc` / `<stem>_Translated.lrc` 安全写盘（覆盖保留 `.bak`、新建撤销校验哈希删除、支持崩溃恢复与高优先级非 `.lrc` 侧车拦截），支持分层覆盖与 `onlyFields: lyrics`。
- `Services/LyricsRefreshService.cs`、`Services/AutomationHost/AcceptedLyrics.cs`、`ViewModel/Controls/MusicDetailsEditorViewModel.cs` 与 7 语种 `Strings/*/Resources.resw` 接入 `AutomationLyrics` 回退加载、DB 译文覆盖展示与 CLI 原词补全提示，更新 `LibraryAccessHint.Text` 与 `skills/sincerus-library`、`docs/Agent曲库自动化接口设计.md`。

## 2026-12-20 修复曲库自动化、压缩维护、设置交互与门禁审查问题

- `Services/Automation/BatchChanges.cs` 修复 v26 `Automation_Rebind` 保留 `CurrentChangeId` 后经二次 `correct + undo` 通过 `RestoresChangeId` 复活禁撤旧批次的问题（`Protected=true` 的原始归属不再写入 `RestoresChangeId`）。
- `Services/Automation/LibraryCompact.cs`、`BatchSql.cs`、`Services/AutomationHost/LibraryAutomationHost.cs` 与 `External/Sincerus.Cli/Commands.cs` 为在线/离线 `library compact` 接入 `CancellationToken` 与 `sqlite3_progress_handler` 取消支持、将 `wal_checkpoint(TRUNCATE)` 移出事务外、统一只读/损坏库映射为 `recovery_required`、在已提交归档/孤儿清理后保留后续 `VACUUM`/checkpoint 告警（`CompactReport.Vacuumed`/`Warning`）、修复离线 `sqlite3_open_v2` 失败句柄泄漏、在线写入断连/超时返回 `outcome_unknown` 并消除 `ArchiveExpired` 循环内重复 `sqlite_master` 查询与 O(N²) 扫描。
- `Services/Automation/BatchEngine.cs`、`Protocol.cs`、`LyricTasks.cs`、`External/Sincerus.Cli/Commands.cs`、`McpTools.cs` 与 `skills/sincerus-library/SKILL.md` 将 `stage` 阶段 `AllowFileWrites` 拦截前置至文件读取前、将 `file_write_disabled` 归入退出码 `3`、统一拒绝纯空白 `search` 参数并注明 ASCII 大小写折叠、修正 `LyricTasks` 过期时间比较；`LibraryAutomationHost.ConfigureAsync` 将存量有效写授权升级至持续有效并清理死代码。
- `Services/MusicDatabaseService.Album.cs` 与 `Services/Llm/AutoLyricsTranslationCoordinator.cs` 修复专辑仅存库保存对未补读可选标签曲目误设 `Protected=1` 阻断后续 `readTags` 补读，以及自动译文 `jobKey` 缺少 `MusicId` 导致同词多版本切歌 `CommitVersion` 校验错位的问题。
- `ViewModel/LibraryAccessViewModel.cs`、`LibraryReviewViewModel.cs`、`View/SubView/Settings/GeneralSettingsControl.xaml` / `.xaml.cs`、`LibraryReviewDialog.xaml` 与 7 语种 `Resources.resw` 修复审批卡片无刷新入口/报错自隐藏/并发切档旧快照覆盖、授权失败态下拉框误显且不可重试、开启 CLI 执行别名后切回应用不刷新、窄窗/长译文按钮行裁切与审阅弹窗最小宽度超主窗、持续有效授权文案语病（新增 `LibraryApplyScopePersistent` / `LibraryUndoScopePersistent`）及复制提示错位，并将待审批批次刷新纳入 `StopAsync` 排空。
- `_tools/LibraryMigrationGate/Run.ps1`、`Msix.ps1`、`Mcp.ps1`、`Edits.ps1`、`Consistency.ps1`、`Scale.ps1`、`LibraryMsixHost.cs`、`LibraryConsistencyFixture.cs` 与 `LibraryReviewFixture.cs` 同步适配三档权限、新剪裁符号清单、审阅弹窗 `Border` 结构，并补充 `--search`、`library compact`、二档 `file_write_disabled`、v26 重绑定防复活与未读专辑保护回归。

## 2026-12-20 消除主页面 SelectorBarItem 顶部额外留白

- `View/MusicBrowsePage/MusicBrowsePage.xaml` 与 `View/SettingsPage.xaml` 为所有 `SelectorBarItem` 显式设置 `Padding="12,4,12,4"`（覆盖 WinUI 默认 `12,10,12,7`），消除分栏顶部额外留白，避免音乐库 `SelectorBar` 撑高页头并将标题向下挤压。
- `View/PlayListPage.xaml` 将关闭态 `InfoBar` 的顶边距由 `8` 调整为 `0`（`Margin="16,0,16,0"`），消除歌单页顶部隐形留白。

## 2026-12-20 紧凑化页面标题顶部间距、统一文件夹页标题字号并缩短设置分栏标签

- `View/HomePage.xaml`、`AddFolderPage.xaml`、`MusicBrowsePage/MusicBrowsePage.xaml`、`FolderBrowsePage.xaml`、`PlayListPage.xaml`、`StatsPage.xaml`、`ListeningReportPage.xaml`、`SettingsPage.xaml` 与 `SettingsPage.xaml.cs` 将各主页面标题顶部外边距统一收紧至 `4`（同步收紧底部间距，含设置页窄窗堆叠布局），使页面标题更贴近顶部标题栏。
- `View/FolderBrowsePage.xaml` 将左侧页面标题 `ViewModel.PageTitle` 的字号由 `22` 调整为 `28`，与其他主页面保持一致。
- `Strings/*/Resources.resw`（7 种语言）将设置页 `SelectorBar` 的 `SettingsSectionCoverBackground.Text` 缩短以降低分栏总宽度（`zh-CN`: `视觉`、`en`: `Visuals`、`ja`: `視覚効果`、`de`: `Visuell`、`es`: `Visual`、`ru`: `Визуал`、`tr`: `Görsel`），避免与“常规”页内的“外观”/“界面”分组重名。

## 2026-12-20 三档权限、检索、引导面板、CLI 补全提示与数据库压缩

- `Services/Automation/LibraryCompact.cs`、`Protocol.cs`、`LibraryAutomationHost.cs`、`External/Sincerus.Cli/Commands.cs`、`McpTools.cs` 与 `Program.cs` 新增安全可控的 `library compact` / `library_compact` 命令：默认 `--dry-run` 只读报告库大小（含 `-wal`）、空闲页、过期 CLI 批次与孤立派生行（保护 `MergedIntoSongId`、`PlayListMusic` 以及被 `Song.LyricsSourceMusicId` / `RemoteTrack.MusicId` 引用的旧歌词行）；写选项在 MCP 仅对 `--access write` 开放且禁止与 `dryRun` 混用；离线写路径校验 `LibraryVersions`，`VACUUM` 后再执行 `wal_checkpoint(TRUNCATE)` 并正确映射 SQLite 忙碌/满盘/只读错误码。
- `Services/Automation/Protocol.cs`、`LibraryReader.cs`、`BatchEngine.cs`、`BatchChanges.cs`、`MetadataEdits.cs`、`LibraryAutomationHost.cs` 与 `LibraryApprovalService.cs` 将命令行权限收敛为持续有效的三档（`数据库只读` / `数据库读写操作` / `允许写入文件`，单次配额 50,000 项 / 256 MiB），在 `Page` 返回 `allowFileWrites`，拦截二档 `writeFile: true`（`file_write_disabled`）及遗留文件批审批，并修复 `BatchEngine.ReadWork` 对直通批次误报 `plan_changed` 的校验；旧版本升级时仍仅对匹配登记保留写权限。
- `Services/AutomationHost/AcceptedLyrics.cs`、`ViewModel/Controls/MusicDetailsEditorViewModel.cs`、`View/Controls/MusicDetailControl.xaml` 在歌曲信息与歌词页展示「已通过 CLI 补全」提示条，说明独立保存于 `AutomationTranslation` 的译文会在播放时自动合成显示。
- `External/Sincerus.Cli/Program.cs`、`Commands.cs`、`McpTools.cs` 新增 `sincerus-cli.exe` `--help` / 无参数用法、`tracks list --search` / `search` 检索（按标题/艺术家/专辑/路径字面转义匹配）并同步更新 MCP 工具说明。
- `ViewModel/LibraryAccessViewModel.cs`、`LibraryOnboardingViewModel.cs`、`LibraryReviewViewModel.cs`、`GeneralSettingsControl.xaml` / `.xaml.cs`、`LibraryReviewDialog.xaml`、`UpdateNotes.json` 与 7 种语言 `Resources.resw` 将「曲库命令行访问」升级为 `SettingsExpander`，移除手输批次 ID、逐页强制点击、硬编码 Skill 目标和冗余审批开关，提供 CLI 别名检测、打开 Skill 目录、复制 Skill 安装提示词、复制 MCP 配置及 3 条示例提示词，并清理废弃资源键。
- `README.md`、`README.en.md`、`skills/sincerus-library/SKILL.md` 与 `references/commands.md` 同步更新三档权限、`--search`、`library compact`、`data.allowFileWrites` 与 MCP 工具数（`5 / 6 / 18`）。兼容说明：从 `033a3605` 升级时，原有效写授权若无 `AllowFileWrites` 会平滑映射至二档「数据库读写操作」。

## 2026-12-20 修正曲库批次的文件保护、分组和撤销边界

- `LibraryDatabaseMigration.Batches.cs` 升至 v26，按歌词来源保护译文，人工改组后保留文件基线，增加合并关系索引，保留待写任务的字段范围。升级后须重新开启限时写入。
- `LibraryApprovalService.cs`、`LibraryReviewDialog.xaml.cs`、`LibraryReviewViewModel.cs` 和七种语言资源在显示前绑定审批内容及按钮，显示实际撤销方向和组号，允许排除失效曲目并撤回批准。
- `Services/Automation`、`LibraryAutomationHost.cs`、`External/Sincerus.Cli` 统一预检，保护准备中的原件，取消断线请求，允许清理故障后查询已提交的回执。
- `MetadataOwnership.cs`、`SongVersionStore.Automatic.cs`、`AppViewModel.cs`、`AutoLyricsTranslationCoordinator.cs` 保护重扫和人工接管，避免补曲序后误合并，同步播放信息与目标语言。
- `MusicDatabaseService.Metadata.cs`、`AlbumDetailsViewModel.cs` 与 `MusicMetadataEditorViewModel.cs` 防止延迟写回、其他窗口的旧草稿和迟到回调覆盖后续修改。
- `_tools/LibraryMigrationGate`、`_tools/SongVersionRegression` 和 `_tools/LlmTranslationRegression` 新增跨进程取消、文件恢复、迁移、自动关联和译文时序回归，`-Scale` 可复验大库并发负载。

## 2026-12-19 支持逐批审批曲库纠正、歌曲改组和音频文件写回

- `Services/Automation`、`External/Sincerus.Cli`、`skills/sincerus-library` 支持纠正、完整标签补读、改组预演、批次历史、限定范围撤销及同一套 MCP 命令。
- `LibraryReviewDialog.xaml`、`LibraryAccessViewModel.cs`、`Services/AutomationHost` 和七种语言资源增加正向及撤销审批。文件替换需另行确认，原件以同目录 .bak 保留。
- `LibraryDatabaseMigration.Edits.cs` 升至 v25，新增审批、文件恢复凭据及分组快照。升级需重新开启限时写权限，协议更新至 2026-12-19.3。
- `_tools/LibraryMigrationGate/Edits.ps1` 增加真实音频、跨模式提交、崩溃恢复、分组及人工修改保护回归。[命令与边界](Agent曲库自动化接口设计.md#15-纠正改组与音频文件写回)

## 2026-12-19 发布溯音曲库官方 Agent Skill 和可选 MCP 接口

- `skills/sincerus-library`、`WinUIMusicPlayer.csproj` 随安装包提供查询、标签补缺、歌词翻译、续做和撤销的操作指引。
- `External/Sincerus.Cli` 增加 `sincerus-cli.exe mcp`，通过标准输入输出提供工具。默认仅查询和元数据预览，导出与写入需显式配置并受播放器授权限制。
- `_tools/LibraryMigrationGate` 验证随包 Skill、隔离 Agent 会话、MCP 权限、跨模式提交及撤销。[接入说明](Agent曲库自动化接口设计.md#14-阶段-d-官方-skill-与-mcp)

## 2026-12-19 支持在线与离线接续的曲库批量补全及撤销

- `LibraryDatabaseMigration.Batches.cs` 升至 v24，升级前备份。保存批次进度、归属、译文、变更日志和幂等回执。
- `External/Sincerus.Cli`、`Services/Automation` 新增分帧暂存、封存、分块执行、暂停、取消、续做及逆序撤销。支持原子提交和显式跳过冲突。
- `Services/AutomationHost`、`MusicDatabaseService.*`、`EditorSessions.cs` 保护人工修改、扫描和文件队列，未采纳的补全仅保存在曲库中。
- `LyricsRefreshService.cs`、`Services/Llm` 按版本和语言展示独立译文，协调迟到的自动翻译与批量提交。
- `GeneralSettingsControl.xaml`、`LibraryAccessViewModel.cs`、`Strings` 增加独立的 24 小时写授权，每次最多补全及撤销各 500 项。已有授权不会自动升级。隐私政策与应用内协议更新至 2026-12-19.2，需要重新确认。
- `_tools/LibraryMigrationGate/Msix.ps1` 增加跨模式批量写入、故障回滚、人工接管与部分撤销回归。[命令及验证记录](Agent曲库自动化接口设计.md#13-阶段-c-批量补全与撤销)

## 2026-12-19 开放可选的曲库只读查询与歌词翻译任务导出

- `Package.appxmanifest`、`WinUIMusicPlayer.csproj`、`External/Sincerus.Cli` 随 x64 安装包发布 `sincerus-cli.exe` 执行别名，自动选择播放器管道或独立只读访问。
- `LibraryDatabaseMigration*.cs` 升至 v23，升级前备份。新增曲库身份和授权记录，所有库默认关闭命令行访问。
- `GeneralSettingsControl.xaml`、`LibraryAccessViewModel.cs`、`Strings/*/Resources.resw` 增加仅查询、允许原词导出及关闭选项。同步更新 `policy.md`、应用内隐私政策和协议版本，存量用户需重新确认。
- `Services/Automation*`、`Services/Llm` 共用分页查询、歌词来源判定、翻译任务导出和建议预览，支持设置变更及退出时停用管道。当前没有歌曲写入或撤销命令。
- `_tools/LibraryMigrationGate/Msix.ps1` 增加独立包身份下的文档目录、LocalState 回退、授权失效及在线离线结果对照。命令和复现步骤见 [阶段 B](Agent曲库自动化接口设计.md#12-阶段-b-实现与验证)。

## 2026-12-19 播放器与 NativeAOT 曲库探测程序交接

- `LibraryAccess/*.cs`、`LibraryDatabaseMigration.Player.cs`、`StartupCoordinator.cs`、`ShutdownCoordinator.cs` 在打开曲库前取得独占访问权，退出时等在途任务和连接关闭后再交还。
- `External/Sincerus.Cli`、`_tools/LibraryMigrationGate` 增加独立只读诊断和跨进程交接回归，覆盖干净 WAL 曲库、迁移中断和异常退出。当前不发布曲库编辑命令，数据库版本保持 22。

## 2026-12-19 修复歌词翻译、暂停显示和设置弹窗布局问题

- `LibraryTrackActions.cs` 将排队的手动翻译绑定到提交时的服务配置，请求配置变更后停止旧任务并提示用户。
- `LyricsTranslationPipeline.cs`、`LyricsParser.cs`、`LlmErrors.cs`、`Strings/*/Resources.resw` 按时间戳展开后的实际长度限制译文，拒绝无效 LRC，遇到 429 转串行重试前清除未完成分块的部分译文。
- `LlmTranslationCache.cs`、`LlmTranslationService.cs` 按 UTF-8 序列化大小检查缓存，超过 2 MiB 时保留旧文件，临时显示自动译文并暂停该曲的自动重试。
- `LyricsRefreshService.cs`、`LyricsFilePolicy.cs`、`LyricsExporter.cs`、`AutoLyricsTranslationCoordinator.cs` 在手动和自动另存前复核本地原词来源与内容，跳过已变更的来源并保留已有译文文件。
- `AdvanceLyricsCanvasControl.Transparent.cs`、`LyricsRenderCoordinator*.cs`、`LyricsSynchronizer.cs` 分帧测量透明歌词，同曲重排时按屏幕上的歌词响应点击并保留滚轮输入，换曲时保留淡入淡出。普通模式暂停稳定后跳过重绘，拖动进度仍能定位歌词，回到前奏时清除旧高亮。
- `LlmTranslationService.cs`、`LlmTranslationCardViewModel.cs` 区分密钥缺失和读取失败，凭据恢复可用后允许继续翻译。
- `MainWindow.xaml.cs`、`MainWindowPresentation.cs` 在快速还原窗口时同步最小化状态，更新桌面歌词和曲目列表布局。
- `LyricsParser.MixedTranslation.cs` 按显式译文标注判断混排歌词的原译方向，兼顾同行和跨行配对。
- `LlmUrlHelper.cs`、`LlmTranslationService.cs` 拒绝无法规范化的国际化域名，避免修正地址后沿用来源不明的旧密钥。
- `LyricsParser.cs`、`LyricsTranslationPipeline.cs`、`LlmTranslationCache.cs` 复用原词解析结果，已有独立译轨时仅查找手动覆盖缓存，跳过无关译文的反序列化。
- `LlmSettingsViewModel.cs`、`LlmTranslationService.cs` 在配置锁外异步查询密钥状态，编辑服务地址时不再逐字读取凭据，切换方案后忽略过期结果。
- `StartupCoordinator.cs`、`LlmTranslationService.cs` 在后台预热翻译配置，复用首次读取任务，首窗无需等待凭据查询。
- `PlaybackCoverCache.cs` 让缓存淘汰跳过正在写入或校验复用的封面，删除前复核文件状态。取得写锁后优先响应排队期间的取消请求。
- `LyricsRefreshService.cs`、`LyricLine.cs`、`DesktopLyricsWindow.xaml.cs`、`TextBlockLyricsRenderer.cs` 让任务栏歌词中未标明结束时间的普通末句随实际曲长更新。
- `ContentDialogLayout.cs`、`SettingsDialog.xaml` 仅在弹窗模板内调整布局和按钮圆角，设置弹窗恢复原三列宽度上限，窄窗两侧保留边距。

## 2026-12-19 统一播放页封面展开和收回动画

- `PlaybackOverlay*.cs`、`PlayingDetailControl.HdrEntrance.cs`、`PlaybackSceneCoverPresenter.cs` 让透明、着色器和自定义图片背景都从底栏封面展开并收回。切换背景后等待当前画布就绪，窗口尺寸、显示缩放和 3D 投影变化时按实际画面定位封面。
- `MainPage.xaml*`、`FadeImageBehavior.cs`、`ImageSwitcher.xaml.cs`、`PlayingDetailControl.HdrCover.cs` 在大图加载期间借用当前歌曲的底栏缩略图，即使动画已结束也保留到大图接管，换歌或退出时释放引用。
- `PlayingDetailControl.xaml`、`PlayingDetailViewModel.Presentation.cs` 让独立歌词始终使用透明绘制，修复横屏过渡中歌词区域遮断浏览页的问题。

## 2026-12-19 播放页从底栏封面展开，进退场保持实时绘制

- `PlaybackOverlay*.cs`、`PlayingDetailControl.HdrEntrance.cs` 根据实际封面位置展开和收回播放页，途中返回可从当前位置收回。封面未就绪时从底边展开，关闭系统动画时直接切换。
- `NavigationFrameGate.cs`、`NowPlayingCanvas.cs`、`AdvanceLyricsCanvasControl*.cs` 等待 SDR 背景或独立歌词恢复绘制后再开始动画，等待超时则跳过动画，避免旧画面随页面移动。
- `PlayingDetailControl.HdrCover.cs` 在播放页原有的 2.5 秒保留期内，仅当歌曲、封面标识和解码尺寸相同时复用封面像素，离场时仍释放 GPU 纹理。
- `MainPage*.cs`、`HotKeyService.cs` 在退场期间按最后一次请求处理播放页、歌曲详情和返回操作。

## 2026-12-19 任务栏歌词悬浮按钮不再挤压歌词

- `DesktopLyricsWindow.xaml.cs` 右上角按钮覆盖在歌词上方，显隐和解锁时保持歌词的可用宽度、字号与位置不变。

## 2026-12-19 任务栏歌词按实际内容调整字号

- `DesktopLyricsWindow.xaml.cs`、`TextBlockLyricsRenderer.cs`、`TaskbarLyricsLayout.cs` 在设定字号内，按当前歌词、译文和发音实测布局。空行不占位，空间不足时优先显示原文，过长的原句随播放进度横移。

## 2026-12-19 复用内容相同的播放封面

- `PlaybackCoverCache.cs` 保留相同原图的写入时间，避免重复生成展示图。内容变更时即使文件长度相同也会原子替换。

## 2026-12-19 明确 AI 歌词翻译开关与请求范围

- `LyricsSettingsControl.xaml`、`LlmSettingsDialog.xaml`、`LlmTranslationCardViewModel.cs`、`LlmSettingsViewModel.cs` 只在歌词设置页保留 AI 总开关，关闭时也能预设各方案的自动翻译和限额，保存方案不改变总开关。服务来源变化时清除未保存的密钥输入，避免向新服务发送旧密钥。
- `LlmTranslationService.cs`、`LlmAuthentication.cs`、`AutoLyricsTranslationCoordinator.cs` 检查云服务所需密钥，设置变化时取消不再适用的请求，保留本地免密服务支持。
- `LlmTranslationCache.cs`、`LyricsRefreshService.cs`、`LyricsEditorViewModel.cs` 区分手动覆盖与自动缓存，保护已有译文和编辑中的草稿。
- `LibraryTrackActions.cs`、`LyricsExporter.cs`、`Strings/*/Resources.resw` 只新建译文文件，保留已有文件，批量翻译后分别报告生成、缓存失败和文件写入结果。

## 2026-12-19 歌词设置中的翻译选项单独分组

- `LyricsSettingsControl.xaml`、`Strings/*/Resources.resw` 将播放详情页与桌面及任务栏的译文显示、自动分离和 AI 歌词翻译集中到“翻译”组，保留原有开关行为。

## 2026-12-19 自动分离混排歌词中的译文

- `LyricsSettingsControl.xaml`、`SettingsCoordinator.cs` 新增“自动分离歌词翻译”开关，新老用户默认开启，切换后重新加载当前歌曲的歌词。
- `LyricsParser.MixedTranslation.cs`、`LyricsRefreshService.cs` 在播放时尝试分离手动输入和歌词文件中混排的 LRC 原文与译文，优先使用已有独立译文，保留编辑原稿、文件及缓存。

## 2026-12-19 恢复窗口时校验歌曲列表列布局

- `MainWindow.xaml.cs`、`View/Controls/TrackListAdaptiveColumns.cs` 在切回前台、从托盘显示或从最小化还原后，按列表实际宽度校验已实现的行，仅修正不一致的列布局。同宽恢复保留原来的宽窄切换迟滞。
- `_tools/ManualLocationUiRegression/Run-LibraryCover.ps1 -TrackListRestore` 验证隐藏和最小化还原、模拟重新激活后的整表与单行错档修正，以及临界宽度的迟滞行为。

## 2026-12-19 统一 HDR 流波歌词末字辉光衰减，优化播放页频谱和伪星空背景

- `NowPlayingCanvas*.cs`、`LyricsRenderCoordinator.cs`、`LyricsAnimator.cs`、`HdrWordGlowExit.cs` 让流波切行时的 HDR 余亮按同一速率衰减，亮度更高的字稍晚退完，快速连唱时沿用相同速率，额外时长最多 650 毫秒。
- `RenderLyricsLine.cs`、`RenderLyricsGlyphCluster.Drawing.cs`、`LyricsLineRenderer.cs` 让字芯和光晕共用余亮进度，字芯降到纸白后接续普通字的透明度和散焦过渡。
- `PlaybackSpectrumRenderer.cs`、`CanvasDrawContext.cs` 复用频谱曲线进行填充与直接描边，缩小顶部和底部频谱的辉光纹理。
- `PS3XMBEffect.cs` 跳过光带外的灰尘采样和不可见星点的闪烁计算。
- `_tools/DrawPathProbe` 对比同一行不同余亮的 HDR 字形像素和退场时序，并检查频谱辉光纹理尺寸及关闭后的释放。

## 2026-12-19 统一全部 ContentDialog 及底部按钮圆角

- `App.xaml`：新增 `ContentDialogButtonStyle`（基于 `DefaultButtonStyle`，`CornerRadius="4"`）与隐式 `ContentDialog` 样式（基于 `DefaultContentDialogStyle`，`CornerRadius="10"`，并绑定 `PrimaryButtonStyle`/`SecondaryButtonStyle`/`CloseButtonStyle`），覆盖所有 XAML 与代码创建的对话框。
- `Helper/ContentDialogLayout.cs`：将外层 `BackgroundElement` 与 `DialogSpace` 统一设为 `10` DIP 圆角，优先匹配当前对话框对应的 Popup；底部按钮圆角查找限定在 `CommandSpace` 内（避免误改 `EqualizerDialog`/`SettingsDialog` 内容区标题栏同名的 `CloseButton`），并将 `PrimaryButton`、`SecondaryButton`、`CloseButton` 均显式设为 `4` DIP 圆角（在 `DefaultButtonStates` 切换 `AccentButtonStyle` 或资源解析异常时仍保持圆角）。
- `View/ListeningReportPreviewDialog.xaml`、`View/SubView/LlmSettingsDialog.xaml`、`View/SubView/UserAgreementDialog.xaml`、`View/SubView/WebDavBrowserDialog.xaml`、`View/SubView/WebDavConnectionDialog.xaml`：补齐显式 `CornerRadius="10"`，与既有 5 个对话框保持一致（含独立回归宿主场景）。

## 2026-12-19 新增 AI 翻译总开关、歌曲列表右键 AI 翻译入口与不可关思考模型兼容加固

- `Model/LlmSettings.cs`、`Services/LlmTranslationService.cs`、`Services/Llm/AutoLyricsTranslationCoordinator.cs`、`Services/StartupCoordinator.cs`：将总开关与自动翻译拆分为两级——`LlmSettingsFile.FeatureEnabled`（控制右键菜单与手动翻译，默认关闭，`SchemaVersion` 升至 `3`）与 `LlmProviderProfile.Enabled`（控制播放且歌词可见时自动补译）；V2→V3 迁移时仅当活动配置原 `Enabled=true` 自动开启 `FeatureEnabled`；启动阶段并发预热 `GetSettingsAsync` 以便冷启动立即可用右键菜单；`SetFeatureEnabledQuickAsync` 替代原 `SetAutoEnabledQuickAsync`，关闭总开关立即取消在途及宽限任务。
- `Services/Llm/LlmErrors.cs`、`Services/Llm/LyricsTranslationPipeline.cs`、`Services/Llm/LlmProtocolClient.cs`：思考强度新增 `auto`（跟随模型默认、不发送任何禁用或思考参数）；扩展 `IsReasoningParameterMessage` 并新增 `IsModelOrEndpointNotFoundMessage`；对携带推理/禁用参数却返回非模型缺失 HTTP `400`/`422` 的端点增加一次性启发式剥离 `StripReasoning` 重试（仅重试成功后写入降级缓存）；`TestConnectionAsync` 在 `ThinkingLevel="auto"` 时不再强行关闭思考，并在 `256` token 因 `length`/`MAX_TOKENS` 耗尽导致空文本时自动以 `2048`–`4096` 预算重试一次。
- `Services/Llm/LlmTranslationCache.cs`、`Services/LyricsRefreshService.cs`、`Services/LibraryTrackActions.cs`、`ViewModel/ProgressCenter.cs`、`ViewModel/AppViewModel.cs`、`Utils/ToolUtils.cs`、`Utils/LlmLocalizedErrors.cs`：缓存条目新增 `IsManualOverride`（默认 `false`，兼容旧 SchemaVersion 1），使右键显式翻译可在展示层覆盖权威译文而不改写原文；从 `LyricsRefreshService` 抽出 `ResolveSourceDocumentAsync`；新增带去重、单飞锁、致命错误短路、进度汇报、可选 `_Translated.lrc` 写入与当前播放曲目立即刷新的批量 `LibraryTrackActions.TranslateLyricsAsync`；`ToolUtils.UpdateMusicMenuAvailability` 以 `IsFeatureReady` 门控 `AiTranslateLyrics` 菜单可用态。
- `ViewModel/LlmSettingsViewModel.cs`、`View/SubView/LlmSettingsDialog.xaml`、`View/SubView/Settings/LyricsSettingsControl.xaml`、`View/SubView/Settings/LyricsSettingsControl.xaml.cs`、`ViewModel/Controls/LyricsEditorViewModel.cs`、`ViewModel/Pages/SongListViewModel.cs`、`ViewModel/Pages/FavouritePlayListViewModel.cs`、`ViewModel/Controls/MusicGroupDetailViewModel.cs`、`ViewModel/Controls/PlaylistDetailViewModel.cs`、`Strings/{de,en,es,ja,ru,tr,zh-CN}/Resources.resw`：设置卡片与弹窗拆分为总开关 + 自动翻译开关 + 静置/限额联动禁用，新增“仅手动”状态文案与 `LlmThinkingAuto` 选项；歌词编辑器订阅 `SettingsChanged` 并按 `IsFeatureReady` 更新命令可用态；全部 6 个歌曲列表视图（经 4 个 ListView ViewModel）右键菜单统一新增“使用 AI 翻译歌词”；补全 7 语种 7 个新增独立键并更新 4 个现有键文案。
- `_tools/LlmTranslationRegression/Program.cs`、`_tools/HomeUiRegression/EditorAdapters.cs`、`_tools/ManualLocationUiRegression/Adapters.cs`：新增 V2→V3 迁移、两级开关门控、总开关即时取消、手动覆盖缓存、`auto` 省略参数、启发式 `400` 降级与失败不污染缓存、模型不存在不重试及 `TestConnection` 扩预算重试回归（`247` 项全部通过）；`HomeUiRegression`、`LyricsUiRegression`、`LyricsUnificationRegression`、`LyricsRenderRegression`、`ManualLocationUiRegression` 5 个工程 Release 构建通过；静态检查（CRLF / 0 `{Binding}` / 7 语种 `131` 键 0 缺失）与 `git diff --check` 通过；全新目录 Release/x64 剪裁及 ReadyToRun 发布成功产出 `Sincerus.exe`、`Sincerus.dll`、`resources.pri`（本次修改代码无新增告警）。未执行：实际桌面 WinUI 界面点检与真实强制思考模型在线联调。

## 2026-12-19 优化 LLM 歌词翻译速度（单次全曲上限提至 90 行 + 均衡并发 + 关闭思考显式传参）

- `Services/Llm/LyricsTranslationPipeline.cs`：将 `SingleRequestLineLimit` 从 `35` 提升至 `90`（常见歌曲一次请求完成并保留全曲上下文、节省往返与 RPM），超长歌曲按 `ChunkLineLimit = 50` 均衡分块并以最多 `3` 路并发执行；遇无长 `Retry-After`（`<= 2s`）的 HTTP `429` 时仅对未完成分块回退串行，遇认证/配置等致命错误立即取消同批兄弟请求；将长度耗尽递归二分深度放宽至 `3` 层（支持 `90` 行向下拆分至 `<= 23` 行）。
- `Model/LlmSettings.cs`、`Services/Llm/LlmUrlHelper.cs`、`Services/Llm/LlmErrors.cs`、`Services/Llm/LlmProtocolClient.cs`：新增源生成 `LlmChatTemplateKwargs` 与 `IsLoopbackOrPrivateNetwork` 判断；当 `ThinkingLevel = "off"` 时，对 OpenAI Chat/Responses/Azure 的 `gpt-5*` 系列显式发送 `reasoning_effort`/`reasoning.effort: "minimal"`，对本地/私网 OpenAI 兼容端点（如 vLLM）显式发送 `chat_template_kwargs: { enable_thinking: false }`（公网非 `gpt-5` 不附加该字段），并将 `chat_template_kwargs`/`enable_thinking`/`extra_forbidden`/`unknown field` 纳入 HTTP `400` 自动剥离与端点降级缓存。
- `_tools/LlmTranslationRegression/Program.cs`：同步更新 `75` 行单请求与 `100` 行跨块重编号断言，新增 `130` 行均衡并发（`44+43+43`）、短 `429` 串行回退、长 `Retry-After` 不重试、`401` 取消兄弟请求、`90` 行二分恢复及 `chat_template_kwargs`/`minimal` 传参与 `400` 降级缓存回归（共 `222` 项全部通过）；Release/x64 剪裁及 ReadyToRun 发布验证通过。

## 2026-12-19 延迟清除 API 密钥、接入本地无密钥 vLLM 并完成 Codex 审查全部修复

- `ViewModel/LlmSettingsViewModel.cs`、`View/SubView/LlmSettingsDialog.xaml`、`View/SubView/Settings/LyricsSettingsControl.xaml.cs`、`App.xaml.cs`：将“清除密钥”改为先在草稿中暂存清除标记（`Replace`/`Clear`/未改动三态分离），仅在点击“保存”后原子写入 `PasswordVault`，取消或直接关闭保留原有凭据，且暂存清除/清空输入框期间点击“测试连接”或“拉取模型”按无密钥探测；在地址或预设变更且与已绑定来源 `ApiKeyBoundOrigin` 不一致时，拦截旧密钥跨服外发并提示来源变更；请求期间锁定设置控件并校对 `_providerEditGeneration` 防止响应串写到切换后的配置；改由弹窗调用方直接持有并 `Dispose` `LlmSettingsViewModel`；将操作按钮容器替换为 `CommunityToolkit.WinUI.Controls.WrapPanel` 避免长译文/大字号换行溢出；异步化缓存统计、清理与熔断读取，并在加载超限配置文件时显示警告。
- `Model/LlmSettings.cs`、`Services/Llm/LlmErrors.cs`、`Services/Llm/LlmUrlHelper.cs`、`Services/Llm/LlmProtocolClient.cs`：新增 `vLLM (Local)` 预设（默认 `http://127.0.0.1:8000/v1`、自动允许未加密 HTTP、无密钥跳过认证头），识别并自动降级 vLLM 上下文长度超限 HTTP 400 的 `max_tokens` 参数，将模型拉取与测试连接超时放宽至 `30s`；禁用默认 `SocketsHttpHandler` 自动重定向并将 3xx 拦截为 `ConfigurationFatal`（`RedirectBlocked`）；为 Gemini（`nextPageToken`）与 Anthropic（`has_more`/`last_id`）模型拉取补充有界去重分页；改用 `ArrayPool<byte>` 按解压后 UTF-8 字节严格限制 4 MiB 响应上限；新增结构化 `LlmErrorCode` 并完善 7 语种独立错误与状态资源键。
- `Services/LlmTranslationService.cs`、`Services/Llm/LlmCircuitBreaker.cs`、`Services/Llm/LlmTranslationCache.cs`、`Services/Llm/LyricsTranslationPipeline.cs`、`Services/Lyrics/LyricsExporter.cs`、`Services/LyricsRefreshService.cs`、`Utils/LlmLocalizedErrors.cs`、`ViewModel/Controls/LyricsEditorViewModel.cs`：加载配置保留无效 `BaseUrl` 供用户编辑并在读取凭据或联网前执行严格校验；仅将 `0x80070490` 视为凭据不存在并向上传递真实 `PasswordVault` 错误（离线程卸载执行）；保存前校验 256 KiB UTF-8 字节上限与重复方案 ID，并实现“先写临时配置 -> 快照旧密钥 -> 写入凭据（失败自动回滚）-> 替换正式配置”的事务提交；持久化每日自动翻译配额至 `LlmQuota.json`（不改变既有单参测试默认行为，重启按本地日期延续并在跨日清零）；移除 `400` 行静默截断改为完整分块（超出 `1000` 唯一行显式报错），严格校验或按连续 `1..N` 序列重映射跨块编号；将缓存目录创建纳入尽力而为异常处理；新增 `LyricsExporter.TryCreateTranslationFileIfAbsentAsync` 避免自动译文覆盖用户新建或更新的 `_Translated.lrc`。
- `Services/Llm/AutoLyricsTranslationCoordinator.cs`、`State/DesktopLyricsState.cs`、`MainWindow.xaml.cs`、`Services/StartupCoordinator.cs`、`Strings/{de,en,es,ja,ru,tr,zh-CN}/Resources.resw`：新增 `IsMainWindowMinimized` 独立门控，避免主窗口最小化到任务栏期间继续后台自动翻译；用 `_jobsLock`、`IsCancellationRequested` 终态标志与 `GraceEpoch` 修复取消任务误复接与过期宽限误杀新宽限竞态；在关闭自动翻译或切换方案时立即取消在途/宽限任务并在发布与写侧车前二次校对开关与目标语言；切换目标语言为歌曲原语种时先还原原文投影，清除残留旧译文。
- `_tools/LlmTranslationRegression/Program.cs`、`_tools/HomeUiRegression/EditorAdapters.cs`：回归测试扩充至 `207` 项（含真实本地环回 307 重定向拦截、多配置凭据回滚、无密钥 vLLM、并发宽限与停机排空）全部通过；`FolderBrowserUiRegression` `151` 项全部通过（0 失败）；`HomeUiRegression`、`LyricsUiRegression`、`LyricsUnificationRegression`、`SharedStateRegression` Release 构建均通过；`FontUiRegression` 因既有提交 `984521daf` 中 `State\LyricsPreferencesState.cs` 缺少 `LyricsSourcePriority` 引用而编译失败（与本次修改无关）；7 语种资源（89 个 LLM 键）/CRLF/`x:Bind` 静态检查与 `git diff --check` 通过；主工程 Release/x64 剪裁及 ReadyToRun 发布成功生成 `Sincerus.exe`、`Sincerus.dll` 与 `resources.pri`（无 LLM 裁剪或 XAML 告警）。未执行：实际桌面 WinUI 界面交互点检与真实本地 vLLM 服务联调。

## 2026-12-18 修复 AI 歌词翻译设置弹窗初始左偏问题

- `View/SubView/LlmSettingsDialog.xaml`、`View/SubView/LlmSettingsDialog.xaml.cs`、`View/SubView/Settings/LyricsSettingsControl.xaml.cs`：移除对 `ContentDialog.Width` 的直接赋值（保留 `Width` 为 `double.NaN` 使弹窗模板根节点始终铺满视口居中），改由 `UpdateResponsiveBounds` 仅约束内部 `DialogBody.Width`（内边距预留 `50` DIP）与命名滚动区 `DialogScrollViewer.MaxHeight`（上限 `480`、下限 `160`），并在 `OpenLlmSettingsDialogAsync` 调用 `ShowThemedAsync` 前预计算响应式尺寸。
- 实机离屏 WinUI 3 窗口（`1008×720`、`444×520`、`1084×760`）实测初始打开、触发测试连接展开底部 `InfoBar`、缩放至窄矮窗口及恢复宽屏均保持水平/垂直居中且无水平漂移，并通过 152 项回归及 Release/x64 剪裁发布验证；实际主程序完整桌面流程未手动点检。

## 2026-12-18 开放 LLM max_tokens 配置并将默认输出上限提升至 32K

- `Model/LlmSettings.cs`、`Services/Llm/LlmErrors.cs`、`Services/Llm/LlmProtocolClient.cs`、`Services/LlmTranslationService.cs`：新增可配置的 `MaxOutputTokens`（范围 `1024`–`131072`，默认 `32768`）并贯穿五类协议发送；补充 Gemini `maxOutputTokens` 400 参数识别与 Anthropic 阶梯回退（`32768` → `16384` → `8192`，非 Anthropic 协议回退剔除），在保存设置或重置状态时清空协议降级缓存。存量配置缺少 `MaxOutputTokens` 或值为 `0` 时自动归一化为 `32768`。
- `ViewModel/LlmSettingsViewModel.cs`、`View/SubView/LlmSettingsDialog.xaml`、`Strings/{de,en,es,ja,ru,tr,zh-CN}/Resources.resw`：在弹窗中以 `x:Bind` 双向绑定暴露 `NumberBox` 输入框，并补全 7 语种 `LlmMaxTokensLabel` 独立资源键。
- `_tools/LlmTranslationRegression/Program.cs`：扩充默认值、边界归一化、阶梯/按参数 400 降级及保存刷新降级缓存回归测试（共 152 项通过），并通过 Release/x64 剪裁发布验证；实际桌面 UI 交互与各厂商在线限额实测未执行。

## 2026-12-18 接入自定义在线 LLM 歌词翻译与快速切歌调度

- `Model/LlmSettings.cs`、`Services/Llm/*`、`Services/LlmTranslationService.cs`：开启并重构在线 LLM 歌词翻译服务，通过源生成 JSON 适配器零反射支持 OpenAI Chat、OpenAI Responses、Anthropic Messages、Google Gemini 与 Azure OpenAI 五类协议，内置 OpenAI/DeepSeek/Gemini/Anthropic/OpenRouter/硅基流动/Azure/Ollama 及 MiniMax CN（`MiniMax-M4`）、Kimi（`kimi-for-coding`、`kimi-k3.1-pro-highspeed`，默认启用 Bearer 认证）、GLM（`glm-4.7`）Token Plan 预设并附带推荐模型清单；修复五类协议非版本化子路径 `/v1` 补全、版本段识别（`/v1beta/openai`、`/paas/v4`）、重复 `/models` 与重复 `api-version` 拼接问题；放开 `ListModelsAsync` 本地空密钥限制；引入按参数隔离的 HTTP 400 降级标记 `LlmDowngradeFlags` / `DowngradeHint`（如剥离 `temperature` 时保留 `reasoning_effort`、Anthropic 默认 `max_tokens` 提至 `16384` 并支持回退 `8192`、`RequestTimeout` 延至 `90s`），连接测试上限调至 `256` tokens 且空文本输出按 `ContentOrFormatFailure` 如实报错；缩小单块行数（`SingleRequestLineLimit = 35`、`ChunkLineLimit = 30`）并新增耗尽长度/思考额度时的递归二分重译与 Anthropic `refusal` 拦截；补齐 `http://` 仅本地环回默认放行、熔断/Retry-After/每日限额及 `LocalFolder\LlmTranslationCache` 独立缓存（默认 `SaveTranslationFile = false`）。
- `Services/Llm/AutoLyricsTranslationCoordinator.cs`、`Services/LyricsLoader.cs`、`Services/LyricsRefreshService.cs`、`Services/Lyrics/LyricsLanguagePolicy.cs`、`Services/Lyrics/LyricsParser.cs`、`App.xaml.cs`、`Services/StartupCoordinator.cs`：新增严格播放态与译文可见性门控及静置防抖（默认 3 秒），实现快速切歌 `< 1.5s` 立即取消与 `>= 1.5s` 单槽 5 秒宽限落盘/复接、中途切换 `TargetLanguage` 重译、同语种自动跳过、重复时间戳等量逐行配对，以及应用退出时的 UI 调度安全取消与排空。
- `ViewModel/LlmSettingsViewModel.cs`、`View/SubView/LlmSettingsDialog.xaml(.cs)`、`View/SubView/Settings/LyricsSettingsControl.xaml(.cs)`、`View/Controls/MusicDetailControl.xaml`、`ViewModel/Controls/LyricsEditorViewModel.cs`、`Strings/{de,en,es,ja,ru,tr,zh-CN}/Resources.resw`：提供基于 `x:Bind` 的多配置设置弹窗（服务商预设、基于预设/主机名与模型自动推导方案显示名并移除手动方案名称输入框、拉取模型失败时针对 `404`/`405` 或无密钥 `401`/`403` 自动回填预设推荐模型并给出提示、测试连接、`PasswordVault` 凭据存储、熔断与缓存管理）、歌词设置开关卡片、歌曲详情“翻译歌词”入口与手动错误反馈，并补全 7 语种独立本地化资源键。
- `_tools/LlmTranslationRegression`、`_tools/HomeUiRegression/EditorAdapters.cs`：新增 126 项协议与路径、预设、流水线、自适应二分、按参数降级、熔断配额、协调器状态机与缓存回归测试，并通过 `--live-probe` 实测 `api.kimi.com/coding` 的 Anthropic（`ThinkingLevel=off`）与 OpenAI Chat（`ThinkingLevel=low`）端到端 50 行歌词翻译全部完成（`50/50`）；其余厂商接口及桌面界面交互未实测。

## 2026-12-18 修复窄屏下文件夹双栏布局右侧歌单溢出裁剪

- `View/Controls/BoundedGridSplitter.cs`：新增带最小栏宽约束与拖拽完成通知的 `BoundedGridSplitter`，在不为 `ColumnDefinition` 设置 `MinWidth` 的前提下于拖拽与键盘调节时限制两侧最小宽度。
- `View/FolderBrowsePage.xaml`、`View/FolderBrowsePage.xaml.cs`：移除文件夹/歌曲双 `Star` 列的 `ColumnDefinition.MinWidth` 与双向列宽绑定（规避 WinUI `Grid` `Star`+`MinWidth` 溢出缺陷），改为按当前可用宽度夹紧实际 `Star` 比例并保留 `FolderViewModel` 中的原始偏好比例。
- `_tools/FolderBrowserUiRegression/Program.cs`、`FolderBrowserUiRegression.csproj`、`_tools/ManualLocationUiRegression/LibraryCoverChecks.cs`、`ManualLocationUiRegression.csproj`：补充 `604` DIP 与 `760` DIP 窄双栏及非对称分栏拖拽回归断言，并将缓存导航回归中恢复窗口内容的写法改为保存并还原 `Window.Content`。

## 2026-12-18 播放栏溢出菜单中的最爱图标统一为红色

- `Controls/PlaybackMoreButton.xaml.cs`：为主栏与播放详情底栏共用的溢出“最爱”菜单项图标设置 `Colors.Red` 前景色，与播放栏、歌词列表及托盘菜单保持一致。
- `_tools/FavoriteM3u8UiRegression/Program.cs`：在 `500` DIP `--overflow` 回归（覆盖 `MainToolbar` 与 `DetailToolbar`）中补充最爱菜单图标红色前景断言。

## 2026-12-18 将歌词文件与歌词来源优先级重构为 SettingsExpander 分项设置

- `View/SubView/Settings/LyricsSettingsControl.xaml(.cs)`：回退 `SettingsCard` 运行时 `ContentAlignment` 切换方案，将 `LyricsFilePriorityExpander` 与 `LyricsSourcePriorityExpander` 重构为 `SettingsExpander`，在 `Items` 中分别以四张带 `LyricsPriorityFirst`–`LyricsPriorityFourth` 标题的 `SettingsCard` 承载对应的格式/来源 `ComboBox`（`MinWidth="140"`、`MaxWidth="220"`），原生适配窄窗堆叠与恢复宽屏后的左右对齐。
- `_tools/LyricsUiRegression`：更新 `TestPanel.xaml(.cs)` 与 `Program.cs`，验证两张 `SettingsExpander` 的四项子卡片结构、窄窗展开不裁切与多语言长标签适配，以及恢复宽屏后选项回到右侧对齐。

## 2026-12-18 音乐详情页窄模式下增大封面以对齐操作按钮底边

- `View/Controls/MusicDetailControl.xaml.cs`：移除极窄（`< 560` DIP）下的 `84` DIP 封面缩档，在堆叠布局下将 `HeroText.VerticalAlignment` 设为 `Top` 并以 `HeroText` 实际高度（限制在 `112–156` DIP）同步方形封面尺寸，使窄窗下封面底边与操作按钮底边齐平。
- `_tools/HomeUiRegression/Program.cs`：将窄窗音乐详情断言更新为校验方形封面尺寸（`>= 112` DIP）及其底边与 `Actions` 底边对齐。

## 2026-12-18 主窗口与播放详情底栏常驻保留当前播放列表按钮并统一播放栏对称布局

- `View/MainPage.xaml(.cs)`、`View/PlayingDetailControl.xaml(.cs)`：将 `CurrentPlayListButton` 与 `CurrentPlayListButtonPlayingDetail` 设为 `OverflowPriority="0"` 并移除 `OverflowItem="Queue"`，溢出菜单不再重复挂载队列项；主栏 `PlayPauseButton` 图标尺寸统一为 `32×32`（`FontSize="26"`）、右侧按钮顺序对齐为 `CurrentPlayListButton` → `VolumeButton`（`Margin="5"`）→ `DesktopLyricsButton` → `PlayModeButton` → `MainPlaybackMoreButton`，并将 `PlaybackBarLayout.CompactMinLeftWidth` 调整为 `150`；播放详情页将 `LyricsTranslationButton` 调整为 `OverflowPriority="3"`，使最窄宽度下左右两侧保持 `3 vs 3` 对称。
- `_tools/ManualLocationUiRegression/ResponsiveLayoutChecks.cs`：补充主栏 `464/500 DIP`（队列→音量→更多）及播放详情底栏 `452/500 DIP` 左右 `3 vs 3` 对称居中回归断言。

## 2026-12-17 修复统计页间距、窄行标题间隔、竖屏歌词高度与详情页头对齐

- `View/StatsPage.xaml(.cs)`：移除 `StatsScroll` 内部 `Grid`、`AutoHeightUniformPanel` 与 `TopStatsGrid` 的 `12` DIP 间距，恢复全页 0 DIP 紧贴排版。
- `View/Controls/MusicListRowControl.xaml(.cs)`：仅在 `Narrow` 档位下收紧 `MusicTitleButton` 的 `MinHeight`（`0`）、`Margin`（`6,0`）与 `Padding`（`6,2`），并将 `NarrowAuthorText` 下边距收紧至 `2` DIP，保留非窄档位单行按钮命中高度。
- `View/PlayingDetailControl.Layout.cs`：竖屏改回单行 `1*` 全高布局，移除 `PortraitBottomSafeHeight = 100`，使竖屏歌词上下边缘与横屏一致且封面标题栏、底栏悬浮其上；并将 `LeftControlPanel` 的外边距改为内边距且自顶部全宽铺满至 `topHeight + topMargin + 8`，消除标题栏与封面信息面板之间及两侧的鼠标穿透间隙。
- `View/FolderBrowsePage.xaml(.cs)`：移除页面外层右侧 `16` DIP 边距使文件夹歌曲列表 `DetailView` 与窗口右边缘对齐（与其他页面一致），同时在顶部/错误 `InfoBar`、`SongsHeader`、空库占位及单栏树视图保持 `16` DIP 右侧内嵌边距。
- `View/Controls/MusicGroupDetailControl.xaml(.cs)`、`View/Controls/PlaylistDetailControl.xaml(.cs)`：宽窗取消封面 `RowSpan="2"` 并保留 `DetailTextGrid` 的 `Auto,*,*,Auto` 行分布，将 `DetailActionButtons` 放回 `DetailTextGrid` 末行以对齐 `150` DIP 封面底边；仅窄窗（`< 540` DIP）移至页头第二行跨列显示。
- `_tools/StatsCoverUiRegression`、`_tools/ManualLocationUiRegression`、`_tools/PlaylistCoverRegression`、`_tools/PlaybackHdrProbe`：补充统计页 0 间距、窄行标题/歌手间距、竖屏全高歌词及顶栏防穿透、文件夹列表右对齐及详情页头对齐回归断言。

## 2026-12-17 修复窄窗布局、文字缩放与播放栏交互

- `View/PlaybackLyricsLayout.cs`、`View/PlayingDetailControl.Layout.cs`、`View/PlayingDetailControl.xaml.cs`：独立歌词与歌词容器使用同一网格行，统一计算文字区域，修复竖屏歌词高度归零。
- `Controls/PlaybackMoreButton.xaml.cs`、`Controls/PlaybackBarOverflowMenuBuilder.cs`：打开“更多操作”后切歌，收藏命令、图标和文案同步到当前歌曲。
- `View/FolderBrowsePage.xaml(.cs)`：单栏目录树恢复选中项时保留目录视图，用户主动打开文件夹时才进入歌曲列表。
- `View/MainPage.xaml(.cs)`、`Utils/BindUtils.cs`：左下角歌曲信息关闭系统文字缩放，封面固定为 80 DIP，默认图标固定为 40 DIP。
- `View/Controls/MusicListRowControl.xaml(.cs)`：系统文字缩放变化时重新测量曲序、音质徽标和时长列的最小宽度。
- `Controls/Charts/HourlyBarChartControl.xaml.cs`：按实际文字尺寸计算小时刻度间隔和位置，避免窄窗及大字下刻度裁切。
- `View/Controls/MusicRowPanel.cs`、`Controls/PlaybackBarPanel.cs`：复用测量阶段的子项和优先级信息，减少布局时重复读取控件属性，卸载时清空分组引用。
- `_tools/PlaybackHdrProbe`、`FavoriteM3u8UiRegression`、`FolderBrowserUiRegression`、`LocalControlsUiRegression`、`ManualLocationUiRegression`、`StatsCoverUiRegression`：更新歌词布局探针，补充切歌收藏、目录还原、文字缩放、刻度边界与布局缓存回归。

## 2026-12-17 自适应播放栏、歌曲列表分级列与多语言窄窗布局优化

- `Controls/PlaybackBarPanel.cs`、`Controls/PlaybackBarOverflow.cs`、`Controls/PlaybackBarOverflowMenuBuilder.cs`、`Controls/PlaybackMoreButton.xaml(.cs)`、`View/MainPage.xaml(.cs)`、`View/PlayingDetailControl.xaml(.cs)`：实现主播放栏与播放详情底栏三段式自适应布局，按优先级（P1 快进/快退/停止、P2 最爱/桌面歌词/歌词译音/播放模式、P3 队列/设置/歌词偏移）在宽度不足时渐进隐藏次要按钮，加 12 DIP 迟滞防抖并自动收入“更多操作”顶部溢出菜单；极窄态切换为紧凑左侧排布。
- `View/Controls/TrackListAdaptiveColumns.cs`、`View/Controls/MusicRowPanel.cs`、`View/Controls/MusicListRowControl.xaml(.cs)`、`View/SongListPage.xaml`、`View/FavouritePlayListPage.xaml`、`View/Controls/PlaylistDetailControl.xaml(.cs)`、`View/Controls/MusicGroupDetailControl.xaml(.cs)`：在四处歌曲列表 `ListView` 引入零 INPC 广播的 `Full/Medium/Compact/Narrow` 四档列自适应与 20 DIP 迟滞，`x:Load` 按档位卸载非可见列控件，单遍线性面板 `MusicRowPanel` 跳过已折叠节点；以线程静态缓存的 `DurationText.MinWidth` 替代每行隐藏测量控件；`Style/ColorStyle.xaml` 抽取全局音质徽标画刷并与 `TrackBadges` / `MusicCoverControl` 联动，仅在可见且加载态订阅 `MqaBadgeService.Track`。
- `MainWindow.xaml`、`View/Controls/AutoHeightUniformPanel.cs`、`Controls/Charts/HourlyBarChartControl.xaml.cs`、`View/StatsPage.xaml(.cs)`、`View/ListeningReportPage.xaml(.cs)`、`View/ListeningReportPreviewDialog.xaml`、`View/PlayListPage.xaml`、`View/Controls/FeaturedCarousel.xaml(.cs)`、`View/FolderBrowsePage.xaml(.cs)`、`View/PlayingDetailControl.xaml`、`View/PlayingDetailControl.Layout.cs`、`View/PlaybackLyricsLayout.cs`、`View/SettingsPage.xaml(.cs)`、`View/SubView/SettingsDialog.xaml(.cs)`、`View/SubView/Settings/*.xaml` 及各详情/空状态/弹窗：将主窗口最小尺寸调整至 `500×540`，修复多语言文本裁切、表头挤压、图例与轴标签拥挤及窄窗布局溢出（`AutoHeightUniformPanel`、`HourlyBarChartControl` 24 根柱条池化、`<640` 轮播单排条形图与动态网格行列、`<580/610` 文件夹单栏切换、播放详情宽矮横屏维持双栏及窄竖屏收紧封面内边距、设置页响应式换行）；本地化七种语言资源 `Strings/*/Resources.resw` 修复字面量转义/错译并补充 8 个无属性后缀资源键。
- `_tools/ManualLocationUiRegression`、`_tools/HomeUiRegression`、`_tools/StatsCoverUiRegression`、`_tools/PlaylistCoverRegression`、`_tools/FavoriteM3u8UiRegression`、`_tools/FolderBrowserUiRegression`、`_tools/AppearanceUiRegression`、`_tools/LastFmUiRegression`：补充自适应播放栏、分级列迟滞、`AutoHeightUniformPanel`、`FeaturedCarousel` `<640` 堆叠与 `500 DIP` 详情页回归断言，适配无水平列视口的歌曲行验证、`Playlist`/`Generic.xaml`/`WrapPanel` 元数据与 LVT 回归脚本。
- `Controls/PlaybackBarPanel.cs`：新增 `CompactMinLeftWidth` 与三段式居中求解（宽窗优先对称、中窄窗收缩左侧最小宽度保持严格居中、极窄态按最小边界夹紧而非紧贴右侧）。
- `View/MainPage.xaml(.cs)`、`Style/NavigationViewStyle.xaml`、`View/PlayingDetailControl.xaml`、`Controls/PlaybackBarOverflowMenuBuilder.cs`、`Strings/*/Resources.resw`：标题栏返回键改用透明禁用背景并取消灰底盒；仅在 `Minimal`（窄窗）显示标题栏导航折叠键，宽窗/紧凑态将其恢复至左侧导航栏内；左下播放信息紧凑态保留全部四行并收紧水平边距；将 `StopButton` 调整为 P2 使中段按钮（最爱 + 停止）各档对称，并为溢出菜单中的“歌词翻译 / 歌词发音”补齐 `\uE8C1` / `\uEFA9` 图标。
- `View/Controls/MusicLibraryHeaderPanel.cs`、`View/Controls/MusicListRowControl.xaml(.cs)`、`View/Controls/MusicRowPanel.cs`、`Themes/Generic.xaml`、`View/FolderBrowsePage.xaml(.cs)`：页头筛选栏/按钮组换行左对齐；为 `RowTrackBadges` 与 `TrackNumberText` 缓存固定最小槽宽、`DurationText` 右对齐、`MusicRowPanel.ArrangeOverride` 按最终宽度重算星形列；文件夹页支持单栏下再次点击已选中文件夹重进歌曲列表，`ShowFoldersButton` 跨标题+路径两行齐高，且路径与标题左边缘对齐。

## 2026-12-16 首页推荐栏翻页矢量路径图标替换为系统 TTF FontIcon

- `View/Controls/RecommendationShelf.xaml`：将 `PreviousButton`/`NextButton` 内手写的 `<Path>` 三角矢量图标替换为系统内置图标字体的 `<FontIcon FontSize="8" Glyph="&#xEDD9;" />` 与 `&#xEDDA;`，消除仅存的静态路径矢量图标并自然继承模板各交互状态前景色。

## 2026-12-16 托盘菜单支持收藏/取消收藏当前播放歌曲

- `Controls/NotifyIconControl.xaml`：在托盘菜单顶部当前曲目项下方（首条分隔线之前）新增基于 `x:Bind` 的“添加到最爱 / 取消最爱”菜单项，复用主题前景色与心形状态图标。
- `ViewModel/TrayViewModel.cs`：新增 `IsCurrentFavorite` 与 `ToggleFavoriteCommand`，监听生命周期、`DisplayedPlaybackMusic` 切换及当前曲目 `IsFavorite`/`IsMissing` 变化，复用 `Music.UpdateFavouriteCommand` 并在 `Dispose` 中解绑订阅；在无曲目、启动/退出阶段及未入库缺失曲目时自动置灰拦截。
- `Utils/BindUtils.cs`、`Strings/*/Resources.resw`：新增独立资源键 `CancelFavorite`（七种语言）及 `FavouriteStatusToTextConverter`。
- `_tools/LifecycleRegression`、`_tools/SingleInstanceRegression`：补齐桩定义并补充托盘收藏状态同步、生命周期门控与资源释放回归断言。

## 2026-12-16 播放模式新增“不重复”

- `Utils/ToolUtils.cs`、`Utils/BindUtils.cs`、`Assets/Fonts/PlayModeIcons.ttf`、`App.xaml`、`WinUIMusicPlayer.csproj`、`ViewModel/AppViewModel.cs`、`Services/MusicDatabaseService.cs`：新增 `PlayMode.NoRepeat`（值 4，保留 `RepeatOff` 为“单曲播放”及旧存档数值 0–3 兼容）；`NoRepeat` 使用 `\uF5E7`，`RepeatOff` 使用独立单字形字体 `PlayModeIcons.ttf`（`\uE001`，带斜杠循环 + `1` 徽章）并通过 `PlayModeFontFamily` 与 `PlayModeToFontFamilyConverter` 按模式切换字体，补充文本与枚举恢复校验。
- `Services/PlaybackCommands.cs`、`Services/PlaybackCoordinator.cs`、`Services/PlaybackCoordinator.Gapless.cs`、`ViewModel/Pages/WebDavBrowserViewModel.cs`：`NoRepeat` 在队列内按顺序播放、非末曲支持无缝/交叉淡化预载，末曲自然结束或末尾版本失败后停止播放不回绕；手动上下曲与 WebDAV 队列保持兼容。
- `ViewModel/Pages/MusicBrowseViewModel.cs`、`Controls/NotifyIconControl.xaml`、`View/MainPage.xaml`、`View/PlayingDetailControl.xaml`、`Strings/*/Resources.resw`：在模式循环、托盘菜单与七种语言资源中加入“不重复”，主播放栏、播放详情页及托盘菜单保持单 `FontIcon` 渲染，并补充工具提示与无障碍名称。
- `_tools/PlaybackNavigationRegression`、`_tools/PlaybackCheckpointRegression` 及回归桩：补充 `NoRepeat` 顺序播放、末曲停止、模式切换取消预载、故障不回绕及存档读写回归。

## 2026-12-14 设置页保持 MQA 实际输出单行并统一右侧输入宽度为 220

- `GeneralSettingsControl.xaml` 移除实际输出区的 MQA 多行切换文本块，统一沿用 `Heading` + `InlineDetails` 单行截断与悬停提示。
- `GeneralSettingsControl.xaml`、`CoverBackgroundSettingsControl.xaml`、`PlaybackSpectrumSettingsControl.xaml`、`LyricsSettingsControl.xaml`、`LyricsEffectsSettingsControl.xaml`、`RemoteSyncSettingsControl.xaml`、`LastFmSettingsControl.xaml`、`AboutSettingsControl.xaml` 将右侧输入控件及复合控件组的最大总宽度收紧至 220 DIP（跳过快捷键与 DSP 页）。

## 2026-12-14 设置弹窗将频谱拆分为独立页签并三列平铺

- `SettingsDialog.xaml`、`Strings/*/Resources.resw`、`Utils/BindUtils.cs` 新增“频谱”`SelectorBarItem`，将原效果页中的频谱叠加层 `SettingsExpander` 拆出并按 250×3 网格三列平铺展示。

## 2026-12-14 修复 MQA Core 定位和末尾失真，减少频谱与均衡器开销

- `PcmDecoder.MqaCore`、`MqaCoreStream` 仅对本地固定盘和可移动盘启用 Core，向前定位时复用解码状态，回退时保留可复用的已校验样本。
- `OutputStage` 在校验后限制末尾滤波样本的幅度，避免超出 24 位范围时正负翻转。
- `PlaybackEngine` 在暂停换曲和输出回退时保留新 Core 会话的起始预读，显式定位和非零进度恢复仍生效。
- `FftAnalyzer`、`Session`、`GaplessSource` 丢弃定位和切歌前的旧频谱，只显示任务栏频谱时将分析频率上限降至 30 Hz。
- `BassPlayerIpc.Shared`、`IpcService`、`PlaybackSpectrumSignal`、`DesktopLyricsWindow` 复用频谱缓冲区，按帧接收时间处理延迟和超时。主程序与播放进程需同步更新。
- `Dsp`、`EqParameters` 对相同的均衡器设置复用频段和滤波系数，避免重复分配快照。
- `PlaybackSwitchRegression` 增加 Core 中断与定位、频谱传输与显示、均衡器分配回归。

## 2026-12-14 播放前识别 MQA，实际输出区显示处理流程

- `TrackBadges`、`MqaFileProbe` 在本地 FLAC/WAV 行加载后异步核验控制包，列表、播放栏与详情的音质徽标统一显示“MQA”。
- `MqaBadgeService`、`MqaBadgeCache` 在应用本地缓存最多 4096 条正负结果，重启后核对文件属性即可复用，文件变化、检测版本升级或缓存损坏时重新检测。缓存可删除重建，无需升级曲库。
- `OutputDeviceText`、`OutputDeviceService` 在实际输出区显示原率 PCM、Core 展开前后采样率或失败状态。开关仍位于“设置 → 常规 → 输出设置 → MQA Core 软件展开（实验性）”。

## 2026-12-14 在播放器中启用可选的软件 MQA Core 展开

- `GeneralSettingsControl.xaml`、`AudioPreferences` 增加“MQA Core 软件展开（实验性）”，默认关闭，下次打开曲目生效。
- `AudioPlayer/Decode`、`Playback` 对本地 24 位双声道 FLAC/WAV 的有效控制包自动展开至 88.2 或 96 kHz，再走普通 PCM 输出。校验失败停止播放，关闭开关后可重新打开。
- `BassPlayerIpc.Shared`、`PlaybackCoordinator`、`TrackBadges` 按播放编号同步展开率与失败状态。管道 v6 和 DSP 状态 v12 需随主程序与播放进程一起更新。
- `PlaybackSwitchRegression` 覆盖普通音频回放、重采样、定位、重试和末块错误。[软件 Core 验证记录](MqaDecodingPlan.md#当前播放器的软件-core)区分本次无声回归与上一轮设备短测。

## 2026-12-14 在独立实验播放器接入纯 C# MQA Core

- `External/AudioPlayer`、`_tools/MqaVerification/Core/MqaCoreStream.cs` 为指定本地 24 位载体提供两倍采样率 PCM 播放，支持定位和末尾校验，独占输出失败即停止。普通发布仍只识别 MQA。
- `_tools/PlaybackSwitchRegression`、`_tools/AudioPlayerSmokeTest` 增加解码与双声道提交点回归。[KA13 实测](MqaDecodingPlan.md#2026-12-14-实验播放器与-ka13)覆盖 WASAPI 独占 Event 和 Push，限普通 PCM。

## 2026-12-14 用 FiiO 商业库验证 MQA 首次展开

- `_tools/MqaVerification/Core` 修正残差解码末组和长核排空，完整输出的帧数为输入两倍。校验失败仍拒绝导出。
- `FiioReference.py`、`CoreWave.Compare.cs` 分别采集并比对 FiiO 重建和 JNI 输出。五首曲目的差异与校验记录见 [FiioResults.json](../_tools/MqaVerification/FiioResults.json)。[换机续接](MqaDecodingPlan.md#换机续接)列出设备角色、缺少的采集和复核步骤。

## 2026-12-14 离线验证 MQA 首次展开

- `_tools/MqaVerification` 新增纯 C# 首次展开、FiiO 静态表核对和合成载体回归。仅用于离线实验，播放器仍只识别 MQA。
- `docs/MqaDecodingPlan.md` 记录 ARM64 证据与数字比对范围，后续商业对照见第 4.5 节，异机 DAC 仍待验证。

## 2026-12-14 播放时识别 MQA 音源

- `AudioPlayer/Decode/MqaProbe.cs`、`PcmDecoder.cs` 在本地双声道 FLAC、整数 WAV 的原始样本中检查 MQA 控制包，仅有编码器标签时保留原音质徽标。沿用原 PCM 播放，不展开或认证。
- `AppViewModel.Mqa.cs`、`Music.cs`、`TrackBadges.xaml` 在原音质徽标位置显示 MQA，保留音源文字且不新增悬浮提示。
- `BassPlayerIpc.Shared` 的管道协议升至 v5，DSP 状态升至 v11，按播放编号关联音源。主程序与 `Player/AudioPlayer.exe` 需同步更新。

## 2026-12-13 更新桌面歌词、播放效果和 DSD 输出设置

- `DesktopLyricsWindow.xaml`、`.xaml.cs` 将音量滑块从 72 缩至 43.2 DIP，新增最爱按钮和与托盘共用的悬浮窗口、任务栏模式菜单，随锁定按钮显隐。
- `SettingsDialog.xaml`、`CoverBackgroundSettingsControl.xaml`、`PlaybackSpectrumSettingsControl` 和 `Strings/*/Resources.resw` 将“空间效果”改为“效果”，与原设置页共用频谱叠加层设置。
- `OutputDeviceText.cs`、`GeneralSettingsControl.xaml`、`SettingsDialog.xaml` 在实际输出为 DoP 或原生 DSD 时禁用 DSD 转 PCM 采样率和增益设置。

## 2026-12-13 修复封面重绘闪退，兼容旧版 CUE 清单

- `ImageHelper` 让 WinUI 图像源持有输入位图直至关闭，避免重建显示资源时读取已释放的像素。
- `ListeningReportViewModel` 让预览图使用独立像素，避免关闭或切换预览时提前释放渲染和导出需要的原图。
- `CueSheetReader` 通过同目录实际文件名辨别旧编码，兼容跨文件间隙和每个独立文件从 01 重新编号的清单，继续拒绝越界及歧义映射。
- `CueValidationLog`、`AddFolderService`、`MusicDatabaseService.Cue` 按天合并同一清单的相同验证警告，保留具体失败原因，每次扫描仍会重试。

## 2026-12-13 优化播放页标题滚动与频谱换色

- `AnimatedTextBlock.Layout`、`AnimatedTextBlock.Document` 在 Win2D 标题滚动时羽化左右边缘，扩大循环滚动时首尾之间的间距。
- `NowPlayingCanvas.Spectrum`、`PlaybackSpectrumRenderer` 让自适应彩色频谱在切歌时从当前颜色平滑过渡到新配色。

## 2026-12-12 改善播放页拖窗和密集歌词流畅度，增强 HDR 频谱辉光

- `MainWindow`、`WindowCaptionDrag`、`MainPage.Startup` 将标题栏按钮留在可点击区域，HDR 下按住空白处时保持绘制，超过拖动阈值后交给系统移动。
- `LyricsRenderCoordinator`、`LyricsLineRenderer` 对所有字在行首同时完成的歌词复用整行绘制，对正常逐字歌词分帧准备接下来 250 毫秒内最多两行的字形蒙版。
- `PlaybackSpectrumRenderer` 将 HDR 曲线辉光集中到波峰，限制曲线和柱状辉光增益，避免大面积泛白和轮廓发暗，保留 SDR 表现。

## 2026-12-12 均衡器与耳机校正的频响图置顶对齐

- `EqualizerDialog`、`EqualizerControl`、`CurveEditor` 将两页频响图统一放在页签下方，开关、预设、耳机选择和提示移到图下。

## 2026-12-12 均衡器与耳机校正页边距对齐

- `EqualizerDialog.xaml` 去掉均衡器额外的左右和底部边距，沿用耳机校正页的留白。

## 2026-12-12 均衡器与耳机校正默认显示合成曲线和输出预览

- `FrequencyResponseControl`、`FrequencyResponseViewModel` 在两页默认勾选合成曲线和输出预览。EQ 页单独叠加合成结果，校正页取消勾选可独立编辑校正曲线。
- `EqualizerDialog`、`EqualizerControl` 固定同一窗口下两页的内容高度，超出部分在页内滚动，切换后停止隐藏页的频响计算。

## 2026-12-12 分开均衡器与耳机校正，按输出设备恢复校正预设

- `EqualizerDialog`、`EqualizerControl`、`EqualizerPointViewModel` 将点式 EQ 和低、中、高音滑杆放在同一页，预设与参数直接可见。个人调音不再修改耳机校正草稿。
- `EqualizerHelper`、`BinarySerializer`、`PlaybackEngine`、`Player/AudioPlayer.exe` 支持 1 至 16 个可移动频率点，保留旧十段预设读取，新预设按 v2 保存频率、增益和 Q。
- `CurveEditor`、`ConvolutionCurveViewModel` 单独展示耳机校正，未选型号时禁用目标列表，选定后仅显示兼容目标。
- `AppSettings.AudioResponse`、`IpcService.CorrectionState` 将校正草稿限定在当前输出设备，重连同一设备保留草稿，切换设备后恢复各自绑定。

## 2026-12-12 用一张可编辑频响图调音，扩充耳机与目标库

- `EqualizerDialog`、`CurveEditor`、`FrequencyResponseControl` 取消十段滑杆和分页，耳机实测、目标与合成曲线在同图显示。可直接点线增添节点，开关曲线对比效果。
- `ConvolutionCurveViewModel` 将低音、中音、高音调整写入当前控制点，沿用曲线预设和设备绑定。旧预设导入导出及 Q 值调整放入折叠区。
- `CorrectionCurve`、`PcmEffects`、`FrequencyResponseViewModel` 和 `Player/AudioPlayer.exe` 将经典预设和绘制曲线编译为同一个 FIR，统一播放和预览。WAV、独立旧预设及超过 FIR 衰减预算的窄峰保留原处理。
- `HeadphoneCatalog`、`Libraries/AutoEq` 扩充至 22 个来源的 4,796 份测量与 40 条目标，按测量体系提供兼容目标。

## 2026-12-12 合并均衡器与校正编辑器，支持耳机测量和目标曲线

- `EqualizerDialog`、`PlaybackMoreButton`、`DspSettingsControl` 将两个入口合为「均衡器与校正」。十段 EQ 和校正曲线共用频响图，保留各自的处理和预设。
- `FrequencyResponseControl`、`ConvolutionCurveViewModel` 支持单击设定曲线插入控制点并直接拖动，点击已有点只选中。
- `CurveEditor`、`HeadphoneCatalog`、`Libraries/AutoEq` 内置 734 份 oratory1990 测量和 6 条目标曲线。选择时仅预览，应用后生成 23 个可编辑控制点。
- `DspSettings.cs`、`DspSettingsControl.xaml`、`Player/AudioPlayer.exe` 将共用峰值上限范围改为 −12 至 0 dB，默认仍为 −1 dB，已有设置保持不变。

## 2026-12-12 修复统计首屏跳动，减少重开播放页后切歌的长帧

- `StatsPage.xaml(.cs)`、`StatsViewModel.cs` 在首次查询完成后一起显示统计卡片，提前设置星期标签，避免时段活跃和榜单先占用热度图的位置。刷新时保留上次结果。
- `LyricsRenderCoordinator.cs`、`RenderLyricsAuxiliaryLayer.cs`、`RenderLyricsLine.cs` 和 `LyricsGlyphClusterCapture.cs` 在歌词淡入前分帧准备当前行的逐字蒙版和可见行的译文、注音缓存，切歌、跳转或重排时清理未完成的蒙版。
- `StatsCoverUiRegression` 和 `LyricsRenderRegression` 增加慢查询离页重进、字形蒙版中断及像素一致性检查。`PlaybackHdrProbe --check-track-switch --reopen` 记录播放控件重建后的首次切歌。

## 2026-12-12 减少短时间往返曲库时的控件重建

- `BrowseHost.cs`、`MusicBrowsePage.xaml.cs` 在离开曲库后停用页签和封面请求，保留原控件树 8 秒。经过其他页面不延长时限，返回时可直接复用。最近离开的普通页面仍单独保留 2.5 秒，宿主卸载或关闭时清空两处缓存。
- `_tools/ManualLocationUiRegression` 检查跨页复用、逐帧滚动位置和封面恢复、到期重建及退出清理，同步调整回归等待时间。

## 2026-12-12 降低播放页过期重建时的图形内存占用

- `NowPlayingCanvas.cs` 在播放页最终销毁、释放渲染资源后清理 SDR 设备缓存。保留原有 2.5 秒快速返回复用，播放和切歌时不触发清理。

## 2026-12-12 减少曲库连续快速滚动时的封面加载

- `LibraryCoverScope.cs`、`VisibleCoverLoader.cs`、`CoverScrollViewport.cs` 合并连续大幅滚动时的封面请求，停止约 120 毫秒后按当前可见项和封面版本加载。持续快速滚动时每批最多等待 300 毫秒，首次跳转和普通滚动仍立即加载，切页取消待处理的刷新。
- `LibraryCoverChecks.cs` 验证专辑和艺人列表连续跳屏后，无需再次滚动即可显示正确的封面。

## 2026-12-12 降低曲库切页和滚动的内存峰值，修复返回时列表跳动

- `SongListPage.xaml`、`FavouritePlayListPage.xaml`、`AlbumPage.xaml`、`ArtistPage.xaml` 将屏外缓存长度从 1 调至 0.3，减少同时保留的歌曲行和封面卡片。
- `MusicBrowsePage.xaml.cs` 重建页签时先对齐上次可见项，再显示列表并加载对应封面。中途切页保留原位置，快速返回仍复用已有视图。
- `LibraryPresenterChecks.cs` 逐帧检查四个页签的恢复位置，并验证跳过列表顶部的临时封面请求。

## 2026-12-12 减少浏览曲库时的音源磁盘访问

- `LibraryWatcherService`、`LocalCoverSource`、`CoverRequest` 和 `ToolUtils.Covers` 在文件和目录监视均正常时直接复用缩略图和已缓存的原图。音频、同目录封面或目录变更时按路径失效。
- `MusicDatabaseService.Scanning` 在手动重扫和启动扫描发现变更时重新校验封面。未监视的目录或监视异常时保留原有的 10 秒元数据校验策略。

## 2026-12-12 统一磁盘缓存上限

- `AboutSettingsControl.xaml`、`WebDavSourcesViewModel` 和各语言资源将 WebDAV 自动缓存与磁盘总上限分开。旧用户的两个开关沿用原开关状态和容量，新用户默认均关闭。
- `DiskCacheMaintenance`、`CoverDiskMaintenance` 和 `RemoteAudioCache` 取消各项独立额度。开启后封面、缩略图、播放音频和分析缓存共用总上限，关闭后不按容量淘汰。保留使用中的音频、分析数据库和手动清理功能。

## 2026-12-12 将浏览区切页动画调整为 450 毫秒

- `View/BrowseHost.cs` 将侧栏切页、进入听歌报告和返回统计页的位移与淡入时长统一为 400 毫秒。

## 2026-12-12 固定统计页入场时的卡片间距

- `View/StatsPage.xaml` 将听歌报告、时间范围和统计结果放在同一容器内入场，修复时间范围下方的间隙先变宽再收窄的问题。
- `_tools/StatsCoverUiRegression/ListeningReportChecks.cs` 检查三块内容共用父容器的入场过渡，防止重新给各控件单独添加动画。

## 2026-12-12 统一统计页与设置页的入场动画

- `View/StatsPage.xaml` 中的听歌报告入口、时间范围和统计结果一起使用设置页的入场过渡，标题保留原有切页动画。

## 2026-12-12 减少播放详情切歌时的歌词绘制长帧

- `LyricsRenderCoordinator`、`LyricsLayoutManager` 在渲染线程分帧测量新歌词，沿用原有淡入淡出时长。连续切歌时丢弃未完成的旧排版，字号和区域变化时重新测量。
- `RenderLyricsLine`、`RenderLyricsAuxiliaryLayer` 按绘制范围创建描边，复用译文和注音的测量结果，行高不变时跳过逐帧重排。
- `PlaybackHdrProbe --check-track-switch` 记录切歌后的 Win2D 绘制间隔、GC 暂停与新歌词首次绘制时间。支持 `--stroke` 和 `--fast-handoff`。

## 2026-12-12 减少曲库浏览时的常驻控件和屏外缓存

- `AlbumPage`、`ArtistPage` 首次进入详情或恢复选中项时创建详情控件，随页签释放。两处网格与歌曲、收藏、分组及歌单详情列表的 `CacheLength` 统一设为 1。
- `MusicGroupGridCardControl` 在首次悬停、聚焦或触摸长按时创建遮罩、播放按钮和菜单。`MusicListRowControl` 改为复用 `Themes/Generic.xaml` 中的文字和滚动样式。

## 2026-12-12 缩短离页视图的保留时间，改用按需创建的播放详情控件

- 主窗口和浏览区改用内容宿主。离页时停用列表与封面请求，最多保留最近离开的一个浏览页 2.5 秒，再次切换时提前清理。报告返回只记录目标页类型和滚动位置。
- 曲库停止切换页签 8 秒后释放隐藏页签。重新打开时按可见项索引与相对位置恢复列表，保留语义缩放状态。释放详情控件时解除歌曲集合订阅、列表数据源以及已创建的行和封面引用，内存由运行时自然回收。
- 播放详情从单例页面改为按需创建的 `PlayingDetailControl`。保留底栏和详情栏各自布局，共用播放命令、进度拖动、音量滚轮及一个播放队列弹层。退出时暂停 Win2D、停止绑定跟踪，2.5 秒内重开可以复用，超时释放绘制资源。
- 播放详情进出由合成器执行。SDR 首帧准备与短距离滑动、淡入同时进行，仅在透明歌词模式下同时淡出浏览区，HDR 保留不透明首帧交接。支持中途取消和系统关闭动画设置。

## 2026-12-10 延迟释放切换离页时列表与网格已显示的封面

- `Utils/VisibleCoverLoader.cs`、`Utils/LibraryCoverScope.cs`：曲库页签停用或页面切走时仍立即取消在途/排队封面请求并停止监听属性变更，但不再在点击切换瞬间清空已显示的 `ImageSource`，而是延迟到页面实际卸载脱离视觉树（或宿主隐藏、最小化、祖先折叠）时释放；卸载前同轮切回且封面版本未变化时直接沿用原图，避免闪烁与重复解码。
- `Utils/CoverScrollViewport.cs`：区分列表视口在页面退场过渡中暂时脱离根视觉树与宿主/祖先折叠状态，使非作用域页面切页期间同样保留已显示封面直至卸载完成。

## 2026-12-10 统一 GitHub 仓库地址为 Sincerus

- `Services/SettingsActions.cs`、`Services/StartupCoordinator.cs`：「关于」页的 GitHub 入口和更新历史对话框的发布页链接改为 `https://github.com/Johnwikix/Sincerus`。
- `README.md`、`README.en.md`：星标/下载徽章、问题反馈、克隆命令与 CsWinRT 私有包说明中的仓库地址同步更新；产品主页与许可等外部链接不变。
- `_tools/update_store_listing.py`：三语商店说明的“主程序”仓库链接同步更新。
- `doc/GC卡顿诊断报告.md`、`doc/issue-windowsappsdk-periodic-gc.md`、`docs/LyricsUnificationPlan.md`：项目地址与 issue 链接同步更新。

## 2026-12-10 将大图封面最长边限制为 1280px

- 封面解码和展示缓存按原比例限制最长边为 1280px，小图保持原尺寸，匹配及曲库原图保留完整字节和哈希。
- 封面缓存使用新版展示文件。原图无法读取时，旧展示图和超标缩略图可按需重建，确认有同一封面的有效替代后再清理旧文件。

## 2026-12-10 修复匹配封面在播放界面回退到默认图

- `Utils/ToolUtils.Covers.cs` 在本地曲目的匹配图命中旧版或新版缓存时补齐原图缓存，供正在播放页、主播放栏和任务栏显示。

## 2026-12-09 优化播放页频谱显示、平滑算法与视差行为

- `PlaybackSpectrumSignal`：改用基于 60 Hz 的非对称起落阻尼（主曲线与余韵拖尾独立响应）、RMS 与峰值混合的频段聚合、按频率递进的感知高频增益及 `Tanh` 软上限压缩，并对曲线与柱状分别施加多轮空间二项滤波，消除剧烈跳变与低频闷满。
- `PlaybackSpectrumRenderer`：重做环绕封面波形的顺时针细分采样（统一从底边中点出发、每圆角 14 段精细插值并向封面内缩 0.75 DIP 消除暗缝）、三次 B 样条插值与向心 Catmull-Rom 曲线拟合，避免拐角折线与过冲；曲线与柱状改用分层透明度、渐变淡出、主波形边缘高亮线与圆角柱顶，顶部/底部波形两端平滑收束到窗口边缘。
- `NowPlayingCanvas.Spectrum`：保持 `AroundArtwork` 频谱随封面参与前景 3D 视差投影，使 `Top` 与 `Bottom` 频谱锁定窗口边缘基线不再随视差倾斜悬浮。
- `PlaybackSpatialForegroundChecks`：补充 `Top`/`Bottom` 视差豁免、环绕封面曲线（圆角/直角）视差跟踪，以及边界条数与关闭辉光资源释放的回归校验。

## 2026-12-09 恢复封面列表滚动流畅度并保留后台与折叠恢复

- `CoverLoadQueue`、`AlbumCoverBehavior`：普通和前台封面请求恢复同步创建独立 `WriteableBitmap`，切换新图时直接替换 `Image.Source`，减少滚动期间 `SoftwareBitmap` 拷贝、`SetBitmapAsync` 续体及多余 DP 变更；听歌报告、播放栏与详情页等低频大图解码继续保留 `SoftwareBitmapSource` 与显式 `Dispose()`。
- `CoverScrollViewport`、`VisibleCoverLoader`：移除逐项进出视口时全链增删祖先 `Visibility` 回调的开销，改为按滚动容器（无滚动容器的固定封面在 `Attach` 时）共享监听公共祖先并缓存 `IsVisible` 与单次发布裁剪矩形；`Attach()` 恢复一次性布局观察，仅在窗口隐藏/最小化恢复、祖先展开及页签激活时触发有限 400 ms 收敛等待，`ScrollView`/`ItemsRepeater` 日常滚动走 `EffectiveViewportChanged` 快速路径。
- `CoverRootObserver`、`LibraryCoverChecks`、`StatsCoverUiRegression`：修复 `AppWindow` 延迟绑定与 `OverlappedPresenter` 最小化/恢复识别（最小化取消加载并清屏显封面，保留 8 MiB 内存像素缓存直至隐藏到托盘）；回归测试恢复 `WriteableBitmap` 像素断言，补充最小化恢复用例及列表缩略图退役后的 `WeakReference` 回收验证。

## 2026-12-09 修复窗口缩放重试与稳态祖先折叠释放

- `CoverScrollViewport`、`VisibleCoverLoader`：区分真实根/窗口变更与内部布局收敛通知，让首次失败或回退缩略图的可见封面在调整窗口大小后恢复重试且不在收敛期内重复请求；封面可见/加载中持续通过共享 `CoverVisibilityObserver` 监听祖先 `Visibility`，越过 400 ms 布局观察期后折叠祖先也能立即取消加载并释放图片。

## 2026-12-09 修复页面切换与后台恢复封面空白及释放回收

- `VisibleCoverLoader`、`CoverScrollViewport`、`MainWindow`：监听祖先 `Visibility` 与窗口隐藏/恢复，支持 `ScrollView`/`ItemsRepeater` 多级实时视口裁剪并延长页面/转场布局收敛等待，修复切页（含播放页）和托盘恢复后封面需滚动才显示的问题；隐藏到后台时清空 `CoverLoadQueue` 内存像素缓存。
- `CoverLoadQueue`、`ImageHelper`、`AlbumCoverBehavior`、`FadeImageBehavior`、`ImageSwitcher`、`ListeningReportViewModel`：普通封面恢复使用可确定性释放的 `SoftwareBitmapSource` 并在替换、隐藏与卸载时立即 `Dispose()`，去掉 `ImageHelper` 解码时的额外 LOH `byte[]` 拷贝。

## 2026-12-09 修复封面复用与媒体歌单删除重试

- `VisibleCoverLoader` 按嵌套滚动视口的交集加载封面，文件夹切入和返回时无需滚动即可显示首屏图片。
- `MusicGroupGridCardControl`、`MusicGroupDetailViewModel` 的艺人图片使用代表歌曲的实时封面。
- `CoverLoadQueue`、`ToolUtils`、`ListeningReportImages` 在原图不可用时复用历史尺寸的缩略图，并保留可用于重开的封面哈希。
- `RemoteSyncStore`、`RemoteSyncService` 和同步设置保留已有双向配置。缺少明确授权的旧删除须在原来源重新确认，重试仍按授权时的同步模式执行。

## 2026-12-08 修复音乐库切换标签后封面等待滚动

- `MusicBrowsePage`、`VisibleCoverLoader` 在切换标签后主动检查当前滚动视口并加载可见封面。离开标签时取消未完成的封面请求，返回时按当前视口重新加载。
- `CoverLoadQueue` 将缩略图读取与原图读取分开调度，让缓存命中和新标签可见行尽早显示，并复用旧目录中的同尺寸缩略图。
- `LocalCoverSource`、`ToolUtils` 短期复用已校验的文件状态，曲库监视器发现变更时立即失效。本地音源离线时可继续使用封面缓存，也可复用旧版在线匹配缓存。
- `CoverDiskMaintenance` 后台首次整理时扫描缓存目录，此后按写入记录更新缓存大小，避免反复扫描。手动清除后停止回读旧版在线匹配缓存。

## 2026-12-08 修复封面加载、媒体同步和标签页切换

- `CoverLoadQueue`、`AlbumCoverBehavior`、`MusicCoverControl` 按当前封面版本和可见范围加载，给前台留出队列容量，独立取消等待并在退出时异步收尾。缩略图按屏幕像素解码，小图在内存中按字节限额复用，控件各自拥有位图。
- `VisibleCoverLoader` 按窗口边界加载固定页头封面，并在控件进入滚动容器后按滚动视口判定可见性。
- `ToolUtils`、`ImageHelper`、`CoverPresentationService` 校验封面文件、版本和尺寸，隔离新旧缩略图缓存。
- `CoverDiskMaintenance` 后台合并整理请求。本地缓存按 512 MiB、远程缓存按 256 MiB 整理，远程优先淘汰可重建的展示副本。曲库中的覆盖原件保留。
- `LibraryDatabaseMigration` 升级曲库至 v22。歌单双端删除沿用审批时的同步模式，仅自动拉取模式须在原来源手动推送。发送删除请求前重新核对本地和远端快照，删除冲突按原来源显示。同步服务逐项确认未验证歌单的添加，设置页反馈完成、无变更、部分完成、失败或取消。
- `RemotePlaybackStore` 在领取待发送的播放事件时按事务内的时间判断有效性，避免 SQLite 等待期间新写入的有效事件被误判为不可发送。
- `MusicBrowsePage` 合并同一调度轮内的标签选择，只预热最终标签。`SettingsPage` 等已缓存页面加载后恢复标签高亮。`UiLayoutDiagnostics` 记录标签和布局状态，提供可选的 UI 卡顿诊断。

## 2026-12-08 媒体服务同步默认改为仅自动拉取

- `RemoteSyncService`、`RemoteSyncStore` 默认同步模式改为「仅自动拉取（`PullOnly`）」：自动与「立即拉取」只从服务器拉取收藏、歌单和解决 `UseRemote` 冲突，不自动推送本地改动；`PushNowAsync` 显式推送本地收藏、已配对歌单改动及待发布歌单。升级至曲库 v21 后，新增连接及存量连接默认均为「仅自动拉取」，保留原有功能开关与修订号，用户可在设置页切换回双向同步或手动推送。
- `RemoteSyncSettingsControl`、`RemoteSyncViewModel` 与七语资源新增「同步模式」（仅自动拉取 / 双向同步）和带确认弹窗的「手动推送（推送到服务器）」，仅自动拉取模式下队列发布与删单提示等待手动推送。
- `LibraryDatabaseMigration` 升级曲库版本至 v21，为 `RemoteSyncSource` 幂等补齐 `SyncMode` 列，并为 `RemoteSyncPlaylistBinding` 补齐 `DeleteSnapshot` 列；待删歌单改用单歌单快照校验，避免无关拉取阻断手动推送删除。

## 2026-12-08 统一输出设备枚举节流

- `IpcService` 统一处理播放菜单、设置、任务栏、DSP 设备校正和启动恢复的输出设备查询。每种设备类型合并在途请求，枚举结束后 10 秒内复用结果；失败也按同一间隔重试。

## 2026-12-07 播放栏快速切换输出设备

- `PlaybackMoreButton` 在主播放栏和播放页的「更多选项」底部加入输出设备子菜单，以分隔线隔开，并标记当前选择。

## 2026-12-07 曲库升级回归检查

- `LibraryDatabaseMigration` 按来源和目标版本执行适用的升级步骤，可复测较早曲库和中断后的重试。
- `LibraryMigrationGate` 在 Windows 本地和 GitHub Actions 运行迁移回归、重复扫描和 Release/x64 剪裁迁移验收。发布验收使用隔离曲库，校验独立恢复、数据身份、完整性和同代重开。

## 2026-12-07 曲库 v20 存储迁移与增量刷新

- `LibraryDatabaseMigration`、`SongVersionStore` 压缩版本操作快照并兼容既有格式。迁移前保留可独立恢复的备份，迁移中归档未被歌词表覆盖的旧歌词，清理已确认无引用的歌单行和重复索引。
- `MusicDatabaseService`、`LibraryChanges`、`LibraryState` 按已提交的曲目和歌单变更刷新视图，文件夹筛选使用曲库路径索引，减少扫描和编辑后的整库重载。
- `MetadataWriteService`、`MusicDatabaseService.Metadata` 在队列提交后唤醒标签回写，记录重试时间，等文件可写时读取封面。CUE 强制刷写关联音源，专辑直写先处理同路径待写任务。

## 2026-12-07 曲库迁移备份最多保留五份

- `LibraryDatabaseMigration` 打开曲库时轮换自动生成的迁移备份，按修改时间保留最近五份；本次迁移的恢复点优先保留，手动备份不参与轮换。

## 2026-12-07 修复任务栏歌词启动时弹出独立窗口

- `DesktopLyricsManager`、`TaskbarDesktopLyricsHost` 让任务栏歌词在成功挂接后再显示。任务栏暂时不可用时保持隐藏，恢复后重新挂接。

## 2026-12-07 修复 M3U8 导入、歌单排序与队列持久化

- `MusicDatabaseService.M3u8` 在批量导入时按路径查询候选。原样重导仍离线的条目时跳过曲库候选查询。远程曲目不可用时仍可播放匹配的完整本地缓存，缓存清空或切换后保留已固定的版本并将条目标为不可用。
- `MusicPlaylistFile`、`M3u8ImportStore` 校验显式 CUE 的起止时间。轨界不符的条目保持不可用，导出时保留原指令。
- `RemoteSyncService` 在用户执行「同步同名歌单」时允许唯一、可写的同名 M3U8 歌单配对。歧义、只读和已占用的项目跳过。
- `FavoriteM3u8Transfer` 通过 v19 曲库迁移加入本地路径和远程曲目标识索引，预览和确认时按候选匹配与复核。
- `FavoriteM3u8TransferViewModel` 关闭通知时释放详情，合并结果列出预览后变动而略过的曲目。
- `PlaybackCheckpointCoordinator` 忽略对队列没有影响的曲库对账，避免重写播放状态。
- `PlayListViewModel` 在歌单卡片拖动时保留现有摘要和封面。`LastFmFavoriteStore` 仅更新顺序有变化的最爱项，保留同曲顺序，避免向 Last.fm 发送收藏状态更新。

## 2026-12-07 音乐分析重试读取修复后的文件

- `AudioAnalysisService` 对同一音源路径的失败项读取当前文件版本，原地修复后可直接重试。

## 2026-12-07 修复音乐库顶栏过早换行

- `MusicBrowsePage` 按页头内容的实际宽度安排标签和筛选器，空间不足时才换行，筛选器的每一行都与页面右边缘保持 16 DIP 间距。

## 2026-12-07 后台音乐分析支持重试失败项

- `AudioAnalysisSettingsControl` 在分析计数旁提供「重试失败项」，将符合条件的失败曲目重新排队。
- `AudioAnalysisService` 将失败详情单独记录为 `AudioAnalysisFailures-*.log`，可从播放器的「打开日志目录」查看。

## 2026-12-07 对齐歌曲版本详情并调整重启播放行为

- `MusicDetailControl` 将格式与状态文字对齐到同一首行基线，统一状态列起点，允许长文本换行。
- `PlaybackStatePersistence` 在运行中保存当前曲目、队列和播放偏好。曲内播放位置不保存，重启后按下播放从曲首或 CUE 分轨起点开始。

## 2026-12-07 异常退出后恢复播放状态

- `PlaybackCheckpointCoordinator` 在切歌、队列编辑和偏好变更后保存会话状态。音量、播放模式、排序和窗口位置随同保存。
- `PlaybackStatePersistence`、`PlaybackCheckpointStore` 以同一快照原子写入队列和当前曲目，兼容旧存档。
- `StartupCoordinator`、`MusicDatabaseService` 恢复同一曲目及其队列出现项，继续遵循原有启播行为。

## 2026-12-07 从播放栏更多选项导入和导出最爱

- `PlaybackMoreButton` 将最爱的两项 M3U8 操作置于更多选项顶部，与播放相关操作分隔。
- `NotificationService` 在最爱 M3U8 保存成功后发送 Windows 系统通知，显示文件名、保存数量和未写入数量。

## 2026-12-07 最爱支持 M3U8 导入和导出

- `MusicBrowsePage` 在「音乐库 → 最爱」提供导入和导出。支持预览、目录映射、跳过原因和完成汇总。
- `FavoriteM3u8Transfer` 按歌曲合并收藏，新收藏按文件顺序排在前面，保留既有收藏顺序和首选版本。导出按全库收藏顺序写入 M3U8。

## 2026-12-07 M3U8 支持直接引用 CUE 文件

- `MusicPlaylistFile`、`MusicDatabaseService` 按 CUE 的曲目顺序展开 `.cue` 条目，保留清单位置、重复引用、各轨的音频源和精确样本范围。
- `M3u8ImportStore` 在同一清单重导时恢复缺失的 CUE 条目，保留其他曲目及已做的手工编辑。曲库扫描保留直接导入时已有的整轨版本，并在音源重新联机后恢复。

## 2026-12-07 按文件版本导入和导出 M3U8 歌单

- `MusicPlaylistFile`、`MusicDatabaseService` 按原文件或 CUE 分轨导入，保留条目顺序、重复项和不可用文件路径，导出时可完整还原这些条目。
- `PlayListPage`、`PlaylistDetailControl` 支持批量导入结果、按来源文件确认更新，并显示缺失文件路径。

## 2026-12-07 DSP 增加 PCM 采样率上限模式

- `PcmResampling` 仅在普通 PCM 的源采样率超过上限时降采样，沿用原模式和默认值。
- `DspSettingsControl`、`DspSettingsViewModel.Pcm` 和多语言资源增加采样率上限选项。

## 2026-12-06 文件夹歌曲详情固定到所选文件

- `MusicGroupDetailControl`、`MusicGroupDetailViewModel`、`MusicDetailsWindow` 将文件夹里的详情和独立属性窗口打开到所选文件。
- `MusicDetailsPresenter`、`MusicDetailsViewModel`、`MusicDetailControl` 在文件夹入口隐藏「版本」并默认显示歌曲信息。编辑、频谱和文件信息对应所选文件，曲库入口继续提供版本管理。
- `MusicCommands`、`AppViewModel` 在文件详情中按所选文件播放和加入队列，区分同一首歌的不同文件。

## 2026-12-06 恢复定位按钮的实底与动效

- `FloatingCommandStyle` 将列表定位按钮调整为 38 DIP，恢复不透明底色、鼠标悬浮上浮和按压缩放。

## 2026-12-06 缩小列表定位按钮

- `FloatingCommandStyle` 及各曲目列表、详情和播放队列将定位按钮缩为 32 DIP，采用 WinUI 标准按钮的半透明底色和准星图标。

## 2026-12-06 始终显示音质徽标

- `GeneralSettingsControl` 移除外观设置中的音质徽标开关。
- `TrackBadges` 在曲库、底部播放栏和播放详情中按曲目的音质信息显示徽标，忽略旧版关闭设置。

## 2026-12-06 本地化关于页的映律入口标题

- Strings 将关于页的映律入口改为音乐动态壁纸短标题，覆盖中、英、德、西、日、俄、土七种界面语言。
- UpdateNotes 同步中英文更新说明里的入口名称。

## 2026-12-06 修正有损音乐版本的位深显示

- `MusicVersionItem` 为有损版本省略位深，保留采样率、码率和时长。

## 2026-12-05 放大开始菜单图标并补齐无底板资源

- `Assets/Square44x44Logo` 补齐 Windows 应用列表图标所用的 14 个像素尺寸，各提供默认、深色无底板和浅色无底板资源。图形贴齐画布四边，保留圆角与双音符。

## 2026-12-05 本地化西语商店名称与开始菜单短名

- `Strings/es`、`_tools/update_store_listing.py` 将西语安装包与商店名称统一为 Sincerus — Reproductor de música Hi‑Fi。
- `Package.appxmanifest` 将开始菜单显示名改为本地化短名，简体中文的开始菜单与应用内统一显示 Sincerus 溯音。安装包标题采用商店全名。

## 2026-12-05 去除应用图标边缘高光

- `Assets` 采用哑光边缘，保留双音符轮廓，小尺寸图标增加透明边距，改善任务栏和托盘的显示。

## 2026-12-05 在设置中显示实际输出

- `GeneralSettingsControl`、`OutputDeviceText` 在输出设备卡片的描述中单行显示实际使用的设备、输出模式和格式，过长的设备名称以省略号显示，悬停可查看全名。

## 2026-12-05 播放器更名为 Sincerus 溯音

- `Strings`、`MainWindow`、`Package.appxmanifest` 更新应用内简称与系统安装显示名。主程序发布为 `Sincerus.exe`，包身份、现有唤醒协议和用户数据路径继续沿用。
- `README`、`UpdateNotes`、`Legal` 和商店文案同步新名称。协议版本及既有同意记录继续有效。
- `ListeningReportViewModel` 和远程服务客户端标识同步新品牌。
- `Assets` 保留圆角方形和双音符轮廓，采用深青蓝底与暖象牙色音符，更新应用、启动画面、任务栏、README 和音频子进程图标。

## 2026-12-05 更新关于页的映律入口

- `AboutSettingsControl`、`Strings`、`Assets/SpectrumVisualization.png` 将音频可视化入口更新为映律（LightRhymes），并显示官方彩色图标。

## 2026-12-05 缩短播放器启动等待

- `Program`、`App` 在 WinUI 初始化期间准备 Host，到启动回调再异步等待，继续在界面线程解析和启动服务。
- `Program`、`AudioProcessService` 在确认首实例后后台启动音频进程，与 WinUI 和曲库初始化重叠。
- `App` 在目标语言变化时更新系统语言覆盖，启动时继续应用保存的语言选择。
- `StartupCoordinator`、`MainWindow` 在曲库打开期间构造隐藏主窗口，恢复窗口设置后再注册托盘与显示窗口。
- `MusicDatabaseService`、`StartupCoordinator` 并行读取已保存的歌单和窗口设置，在一次界面调度中发布缓存曲库、歌单关系和播放队列。
- `MusicDatabaseService`、`PlaybackQueueState` 在窗口开放交互前恢复播放模式和音量，后续队列恢复保留期间的调整。
- `LibraryQueries` 按需构建专辑和艺术家索引，恢复播放队列时只准备所需的曲目索引。

## 2026-12-04 缩短主窗口与播放引擎启动等待

- `StartupCoordinator`、`MusicDatabaseService` 在数据库初始化期间预读已有设置，窗口仍使用原有主题、输出及浏览配置。
- `StartupCoordinator`、`WebDavSourcesViewModel` 并行准备远程来源和 Last.fm，将缓存占用统计移到主窗口就绪后的后台。
- `StartupCoordinator`、`IpcService` 将输出设备识别和校正确认与许可查询及播放状态恢复并行，首曲仍等待播放依赖就绪。
- `MusicDatabaseService` 在首次显示曲库前恢复排序，本地启动扫描完成时复用未变化的曲目行。
- `MusicDatabaseService.RemoteSync`、`AppViewModel` 发布账户同步快照后只更新歌单标题和受影响的详情，避免再次刷新收藏和歌曲列表。

## 2026-12-04 添加专辑与艺术家封面操作

- `AlbumPage`、`ArtistPage` 采用播放列表式的封面悬停样式，显示播放和更多按钮，也可用键盘聚焦或触控长按调出。
- `MusicGroupGridCardControl` 将原右键菜单中的收藏、加入播放列表、专辑属性和可用的 USB 操作移到更多按钮。

## 2026-12-04 对齐任务栏歌词的音量按钮交互

- `DesktopLyricsWindow` 的音量按钮悬停时显示当前音量，滚轮按主播放栏的 5 点步长调节，单击仍可切换静音。
- `DesktopLyricsWindow` 的输出设备按钮使用系统 Headphone3 图标。

## 2026-12-04 改进任务栏歌词锁定与缩放

- `DesktopLyricsWindow` 在锁定时悬停歌词列显示解锁按钮，解锁后显示可拖动的歌词边框。
- `TaskbarDesktopLyricsHost` 将缩放限制在任务栏范围内，拖动边缘时保留对侧位置。

## 2026-12-04 收紧歌曲时长与队列按钮间距

- `MusicListRowControl` 右对齐时长并缩小与队列按钮的间距，分钟和小时格式按当前字体共用列宽，队列按钮保留 32 DIP 命中区域。

## 2026-12-04 将歌曲设备状态移至封面

- `MusicListRowControl` 移除独立的 USB/MTP 设备状态列，在封面右下角显示匹配图标，保留整块封面的播放入口。

## 2026-12-04 保持启动同步时的歌曲列表稳定

- `WebDavLibraryService`、`MusicDatabaseService.WebDav` 跳过未发生曲库变化的启动扫描结果。多个远程来源有变化时合并成一次曲库更新。
- `LibraryProjectionService` 复用未变化的歌曲行，少量增删和重排逐项更新，大规模变化合并为一次列表更新。
- `WebDavSourcesControl` 将远程来源卡片左侧的云按钮改为装饰图标，保留扫描和更多操作。

## 2026-12-03 将 DTS 解码限制为经典 Core

- `Libraries/FFmpeg/x64` 将 DTS-CD 和带兼容 Core 的 DTS 音轨解码为 Core PCM。拒绝 DTS Express 与无 Core 的 DTS-HD，包括 PCM 标记的 WAV 载体。
- `AudioConverters/FFmpegAudioConverter.cs` 验证输入采样格式后才打开目标文件，拒绝扩展音轨时不会创建空文件或覆盖已有文件。

## 2026-12-03 修复 DTS WAV 播放噪音

- `Libraries/FFmpeg/x64` 将 WAV 内的 DTS-CD 码流解码为 PCM，恢复立体声下混和 5.1 声道播放。

## 2026-12-03 调整歌曲列表密度

- `MusicListRowControl` 将歌曲行最小高度设为 60 DIP，封面为 52 DIP，正文为 14 DIP。加入播放队列和打开文件位置使用 32 DIP 按钮及 16 DIP 图标。
- `MusicGroupDetailControl` 在歌曲窗格过窄时允许横向滚动，保留盘轨号、时长及尾部操作。
- `PlaylistDetailControl` 同步将不可用歌曲行的最小高度设为 60 DIP。

## 2026-12-03 修正首次导入与封面过渡

- `AppViewModel`、`FolderViewModel` 在空曲库导入首批歌曲后立即加载目录，扫描结束时统一更新剩余歌曲。
- `DesktopLyricsWindow`、`CoverPresentationService` 在任务栏重新显示时使用属于当前歌曲的封面，封面尚未就绪时显示音符。
- `CoverFadeTransition`、`FadingCoverPresenter` 平滑过渡封面色彩和透明区域，避免不透明封面切换时露出背景。系统关闭动画或封面控件尚未获得尺寸时直接换图，省去动画资源。

## 2026-12-03 完善空曲库提示和报告、封面切换

- `EmptyLibraryControl` 由音乐库和文件夹浏览共用，支持点击添加或拖入文件夹。库中有歌时保留空目录及筛选结果的浏览界面。
- `DesktopLyricsWindow` 隐藏时取消封面请求并清理图片，重新显示时按当前曲目恢复，保留封面之上的悬停遮罩与播放图标。
- `FadeImageBehavior`、`MusicCoverControl` 共用封面淡出与释放逻辑。首页保留原位换批，回收的封面卡片停止加载并释放图片。
- `ListeningReportPage`、`ListeningReportViewModel` 在查询新时段时显示不挤动内容的进度，保留旧报告并暂停导出，最新结果就绪后按系统动画设置淡入。
- `StatsPage` 收紧听歌报告入口的上下间距。

## 2026-12-03 首页推荐封面统一使用 FadeImageBehavior

- `MusicCoverControl` 的右侧拼贴和歌曲卡片使用 `FadeImageBehavior` 在新图加载完成后淡出旧图，左侧主轮播继续滑入。
- `RecommendationShelf` 在换批时复用同一位置的卡片，使每张卡片从自己上一批的封面过渡到新封面。

## 2026-12-03 修正任务栏封面播放图标的悬停层级

- `DesktopLyricsWindow`、`TaskbarCoverPlayPauseButtonStyle` 将悬停和按压遮罩放在封面与播放／暂停图标之间，切歌渐变期间图标也保持清晰。

## 2026-12-03 修正听歌报告导航与时段切换

- `ListeningReportPage` 将“统计 › 听歌报告”的分隔符与标题文字垂直对齐。
- `ListeningReportViewModel` 切换年份、月份或刷新时保留当前报告，最新查询完成后再更新内容或空状态，加载期间暂停导出。

## 2026-12-03 首页换一批时渐变更换推荐封面

- `HomePage`、`HomeCarouselTile` 的歌曲卡片和右侧拼贴在新封面就绪后原地渐变，左侧主轮播沿用滑入和旧图淡出。三处都遵循系统动画设置。

## 2026-12-03 任务栏歌词切歌时渐变更换封面

- `DesktopLyricsWindow` 复用播放栏的 `FadeImageBehavior`，新封面就绪后用一秒淡出旧封面。无封面时显示原有音符，悬停播放按钮仍在最上层。

## 2026-12-03 调整播放设置与远程歌单管理的滚动区域

- `SettingsDialog.xaml` 保留原对话框尺寸和三列布局，常规、歌词和空间效果页可独立滚动至底部。
- `RemotePlaylistSettingsDialogContent` 固定顶部模式选择，已配对歌单由列表滚动，其他模式的表单可独立滚动至底部。矮窗口用两列显示模式，悬停可查看完整名称。

## 2026-12-03 封面悬停高亮即时切换

- `AlbumPage`、`ArtistPage`、`PlayListPage` 的封面悬停高亮随指针移入和移出立即切换。歌单封面遮罩、播放和更多按钮也在悬停或键盘聚焦时立即显示。

## 2026-12-03 固定首页推荐的收听查询截止时刻

- `HomeViewModel`、`HomeListeningQuery` 以刷新受理时刻为截止，筛选此前完成的收听。兼容没有结束时间的旧记录，下一次刷新再使用后来结算的收听。

## 2026-12-03 修正首页推荐刷新的收听时序

- `HomeViewModel` 按刷新开始时的历史版本计算推荐。刷新途中结算的收听留到下次换批或进入首页后应用，失败或取消的刷新会保留待更新历史。

## 2026-12-03 修复曲库交互、统计和歌单共享的边界情况

- `CoverGridItemHover`、`PlayListPage` 在容器回收时重置悬停效果和歌单快捷操作。
- `FolderBrowsePage`、`FolderTreeMotion` 在页面或动效初始化失败时撤销订阅并释放动效资源。
- `TrackBadges` 提高浅色和深色主题下音质徽标的文字对比度。
- `StatsViewModel` 按公历日期读取年度热图，切换统计范围时复用未变化的网格和月标签。`PlaybackStatsService` 在新增播放记录入库后通知刷新。
- `JellyfinProvider.Sync` 保留歌单所有者的改名和删除权限，覆盖所有者同时出现在共享名单的情况。

## 2026-12-02 优化任务栏设备选择与曲库页面反馈

- `DesktopLyricsWindow`、`OutputDeviceControl` 的任务栏设备选择面板按内容调整宽度。设备名称保持单行，超出可视宽度时可横向滚动。
- `AlbumPage`、`ArtistPage`、`PlayListPage` 共用圆角悬停反馈。歌单的播放及更多操作在悬停或键盘聚焦时淡入。
- `HomePage` 的空曲库添加音乐文件夹按钮使用统一主按钮样式和较大字号。
- `StatsPage`、`StatsViewModel` 在全年没有播放记录时显示简洁提示，全年有记录时保留热度图。

## 2026-12-02 为歌单来源图标添加文字

- `PlaylistDetailControl.xaml` 在来源图标右侧显示「本地」或「远程」，悬停可查看具体来源。

## 2026-12-02 调整统计页听歌报告导航

- `StatsPage` 在时间范围上方显示带图标、说明和右箭头的听歌报告卡片，点击后向左滑入报告。
- `ListeningReportPage` 用“统计 › 听歌报告”面包屑显示当前位置，点击“统计”或使用返回键可向右滑回原来的浏览位置。

## 2026-12-02 调整歌单详情页的来源图标

- `PlaylistDetailControl.xaml` 将来源图标移到曲目统计下方，替换「播放列表」文字，标题独占首行。

## 2026-12-02 将 Jellyfin 同步新建的歌单设为私有

- `JellyfinProvider.Sync.cs` 创建歌单时显式发送 `IsPublic: false`。已有歌单沿用各自的共享设置。

## 2026-12-02 统一曲目音质徽标

- `TrackBadges`、`SourceAudioFormat` 将高解析度徽标改为 `HR`，其余已确认的无损 PCM 显示 `SQ`，悬停提示和辅助功能名称使用本地化音质标签。

## 2026-12-02 改善任务栏歌词输出设备浮层布局

- `OutputDeviceControl` 将任务栏的输出设备标题和下拉框放在同一行，减轻下拉框底色，并区分实际设备与格式参数的文字样式。
- `OutputDeviceText` 将实际设备、输出模式与传输类型、混音或载波等参数按行展示。

## 2026-12-02 修复启动页异常后主窗口无法拖动

- `MainPage` 先注册标题栏拖动区域，再打开默认页。默认页加载失败时记录异常并尝试首页，导航菜单仍可使用。均衡器、音频设置和新建歌单对话框首次打开时创建。
- `FolderTreeAnimations`、`FolderTreeMotion` 将目录行透明度和缩放改为固定时长。入场等待 30 毫秒后播放 167 毫秒，退场立即播放 50 毫秒。系统无法创建动画时仍可浏览目录。

## 2026-12-01 缩小音质徽标并修复 WAV 位深显示

- `TrackBadges`、`MainPage`、`BindUtils` 将曲目列表、底部播放栏和播放详情的音质徽标字号各缩小 1 DIP。
- `SourceAudioFormat` 在 CD、HQ、DSD 之外优先简写三字符内的整数采样率，例如 16 位 / 48 kHz 无损 FLAC 显示 `48k`。其余沿用位深短标。
- `WaveSourceFormat`、`ToolUtils`、`MusicDatabaseService.WaveMetadata` 根据 WAV 文件头读取编码和有效位深。播放缺少明确编码信息的旧本地曲目时补读源文件。

## 2026-12-01 恢复音质徽标与播放信息布局

- `TrackBadges`、`MainPage`、`MusicListRowControl` 恢复原有暖橙色、字号和留白。音质徽标最多三个字符，`16b` 等标签的完整规格可悬停查看，也可由屏幕阅读器读出。
- `DesktopLyricsWindow` 将「显示主窗口」移至任务栏歌词悬停媒体区最左侧。有曲目时悬停或键盘聚焦可展开，无曲目时直接显示媒体区。
- `PlayingDetailPage` 为着色器背景下的音源规格保留独立行，避免与标题等信息重叠。播放详情与底部播放栏统一音源规格格式和音质徽标。
- `SettingsDialog` 的输出设备区域只保留设备选择，任务栏 DAC 弹层继续显示实际输出。

## 2026-12-01 任务栏歌词支持显示主窗口

- `DesktopLyricsWindow` 在媒体控件和歌词之间添加「显示主窗口」按钮，复用托盘恢复前台的命令，任务栏歌词锁定或无曲目时也可使用。

## 2026-12-01 优化音质徽标与任务栏音频输出弹层

- `DesktopLyricsWindow` 将音频输出弹层固定为 320 DIP，设备名和实际输出状态可换行，弹层高度随内容调整。
- `TrackBadges` 使用实底高对比样式并垂直居中标签。在 CD、HQ、DSD 之外，已确认的无损 PCM 按源位深和采样率显示 `16/48` 等标识。
- `GeneralSettingsControl` 和曲库扫描移除歌词类型标识、对应开关及额外的文件标签读取。自动逐字继续按歌词内容处理。

## 2026-12-01 音频来源、输出与音质徽标

- `MainPage`、`SourceAudioFormat` 在底部播放栏简写文件音源，码率按 kbps、Mbps、Gbps 自动进位。列表与播放栏显示 CD、HQ、DSD 徽标。
- `GeneralSettingsControl` 在外观设置中提供音质徽标开关。
- `OutputDeviceService`、`AudioPlayer` 将输出路径、设备和当前实际输出格式显示于音频输出设置。
- `DesktopLyricsWindow` 在任务栏桌面歌词控制区显示 DAC 入口，可查看当前输出状态。

## 2026-12-01 常规设置支持选择程序语言

- `GeneralSettingsControl`、`SettingsViewModel`、`Strings` 在「外观」的「程序字体」上方新增「程序语言」，默认选中「系统语言」，也可指定七种界面语言之一，重启后生效。
- `App.xaml.cs`、`ApplicationLanguagePreference` 在加载界面资源前按 Windows 首选语言顺序匹配，全部未命中时使用英语。

## 2026-12-01 本地与网络曲目混播过渡

- `PlaybackCoordinator`、`RemotePlaybackService` 将 WebDAV、Jellyfin、Navidrome 和飞牛音乐曲目接入无缝播放与淡入淡出，支持自然切歌及手动下一首。
- `PlaybackCoordinator`、`BassPlayerCommandService` 连点下一首按队列出现项推进。取消新切歌时恢复已接管的曲目，提前到达的短曲结束通知在交接确认后处理一次。
- `RemotePlaybackService`、`WebDavPlaybackBridge` 限制候播连接并及时中断取消的网络读取与 Range 探针。退出前等待在途候播和旧会话释放。
- `AudioPlayer` 限制候播缓冲，交接时立即继续解码，避免控制线程延迟造成静音。候播未及时就绪时，按既有流程切歌。
- `RemoteResourceVersion` 识别 WebDAV 目录与下载响应中同一 ETag 的引号差异，保持版本校验和缓存兼容。

## 2026-12-01 精简媒体服务同步设置

- `RemoteSyncViewModel`、`Strings` 精简「启用同步」和「同步状态」卡片，保留同步功能说明和当前状态。

## 2026-11-30 媒体服务歌单拉取与同步匹配

- `RemotePlaylistSettingsDialogContent`、`RemoteSyncViewModel` 在管理歌单中新增「从服务器拉取歌单」，支持拉取所选或全部。弹窗固定为 560 DIP，矮窗口内随可用高度缩减并可滚动。已配对歌单可按需检查可匹配的本地条目及服务端已有的曲目数。
- `RemoteSyncService`、`RemoteSyncStore` 拉取时允许导入已有和空歌单，保留同名本地歌单。可编辑歌单建立配对，只读歌单保存为本地副本并记录来源，以便重试去重。
- `RemoteSyncService.Playlists.cs` 在飞牛已配对歌单中归并可确认的本地镜像条目，保留原条目的位置与同步关联。
- `RemoteSyncViewModel`、`Strings` 在同步设置中明确说明歌曲收藏，并提示在 Navidrome 网页的歌曲列表使用心形筛选。
- `SongVersionStore.RemoteAliases.cs`、`LibraryDatabaseMigration.cs` 在 v15 识别带站点注记的 Navidrome 标题及署名不同的飞牛同一录音，恢复播放、收藏及歌单匹配。

## 2026-11-30 统一媒体服务同步与歌单管理

- `MusicDatabaseService.WebDav.cs`、`RemoteSyncStore` 在添加飞牛音乐、Jellyfin 和 Navidrome 连接时默认开启收藏、歌单及播放上报。已有连接保留原设置，WebDAV 继续同步曲库目录。
- `RemoteSyncService` 的「立即同步」处理当前连接已开启的项目，包括现有收藏和符合条件的本地旧歌单。「同步同名歌单」配对两端唯一的同名歌单并同步可处理的歌曲，重名歧义交由用户确认。
- `RemotePlaybackBridge`、`RemotePlaybackStore` 将三种服务统一为首次连续有效进度后上报，同一播放按远端账号去重，45 秒内仅在本次运行中投递。Navidrome 停止发送即时正在播放通知和跨启动补报。
- `RemotePlaylistSettingsDialogContent` 按实际配对关系显示两端歌单。可单独导入、发布或手动配对，也可解除配对并保留两端。双端删除按权限开放，确认时显示两端歌单名称。

## 2026-11-30 媒体服务同步自动选择曲目版本

- `RemoteTrackEligibility` 优先选择无损远端版本。多个无损版本依次比较采样率与位深，平手或全为有损时选曲库版本 ID 最小的一项。
- `RemoteSyncService`、`RemotePlaybackStore` 在收藏、歌单和播放上报中自动匹配版本，继续沿用适用的手动选择、实际播放版本及已有配对，从待处理列表和同步计数中排除旧的曲目待选项。

## 2026-11-30 合并媒体服务同步开关

- `RemoteSyncSettingsControl`、`RemoteSyncViewModel` 为每个连接提供一个开关，统一控制收藏、歌单及播放上报。已有连接保留原设置，部分开启的连接显示当前启用项。
- 同名歌单、其他歌单和同步待处理项并入媒体服务同步组。无连接时保留连接选择器和所有设置卡，操作置灰。

## 2026-11-30 修复媒体服务播放上报和歌单同步

- `RemotePlaybackService`、`RemotePlaybackBridge` 在停止或切歌前处理远程曲目的末尾进度，短曲自然播完也能上报。
- `RemoteSyncService`、`RemotePlaybackStore` 将播放投递与收藏、歌单同步分开，切换收藏或歌单开关会保留正在收听和待补报的播放记录。
- `JellyfinProvider` 后台只为需要同步的歌单查询详情。整单删除须确认所有成员对当前账号可见且均为音频。
- `FeiNiuProvider`、`RemoteSyncService` 允许删除本账号通过播放器创建、服务端未返回权限字段的歌单，继续尊重服务端的拒绝。飞牛的最近播放列表支持省略播放时间。
- `NavidromeProvider`、`LibraryDatabaseMigration` 在 v13 区分服务路径大小写。可归属的旧配对和待投递记录随账号迁移，无法归属的旧连接关闭同步，保留本地曲库。

## 2026-11-30 媒体服务同步

- `RemoteSyncSettingsControl`、`RemoteSyncViewModel` 在设置中统一飞牛音乐、Jellyfin 与 Navidrome 的连接选择、即时保存、状态和待处理项。Navidrome 与 Last.fm 同时上报时提示可能重复记录。
- `RemotePlaylistSettingsDialogContent` 复用同名待选与手动管理流程。可编辑但无删除权限的共享歌单禁用双端删除。
- `Services/RemoteSync`、`Services/RemoteSources` 支持按账号同步收藏、歌单和播放。Navidrome 写操作使用 POST，支持 14 天播放补报。Jellyfin 按达标时间实时上报。
- `LibraryDatabaseMigration` 将曲库升级至 v12，保留飞牛开关和配对数据。Jellyfin 与 Navidrome 的三项同步默认关闭。
- `Strings/*/Resources.resw`、`PlaylistPresentation` 补齐七种语言的同步文案、远程曲目占位及四种歌单来源的无障碍名称。

## 2026-11-30 托盘菜单单选项改用 RadioMenuFlyoutItem 并补齐菜单动效

- `NotifyIconControl` 将播放模式和桌面歌词模式子菜单项改为带独立 `GroupName` 的 `RadioMenuFlyoutItem`，避免重复点击已选项导致勾选标记消失。
- `ComboBoxNMenuFlyoutStyle` 新增 `RadioMenuFlyoutItem` 隐式样式，补齐与 `MenuFlyoutItem`、`ToggleMenuFlyoutItem` 一致的悬停位移与按压缩放动画及单选圆点指示。

## 2026-11-29 修复飞牛同步投递与歌单确认

- `FeiNiuPlaybackBridge`、`FeiNiuSyncService` 为播放上报单独唤醒相关连接，定时或手动同步继续核对收藏和歌单。
- `FeiNiuSyncService.Favorites` 将远端找不到的曲目保留为单项待处理，其他收藏继续同步。账号间移交收藏来源时清理同账号别名留下的版本记录。
- `FeiNiuSyncService` 在同账号的连接之间串行处理曲目版本选择和待处理操作。`FeiNiuSyncService.PlaylistCommands` 复核已确认的歌单后才提交两端删除。
- `FeiNiuSyncSettingsControl`、`FeiNiuSyncViewModel` 为同名候选显示可辨标识，离开同步页即关闭对话框并丢弃迟到的结果。确认配对时提示待确认的编辑权限及可能的添加操作。

## 2026-11-29 整理同步设置和歌单选择

- `SettingsPage` 将同步放在关于左侧，按飞牛音乐和 Last.fm 分组显示相关设置。
- `FeiNiuSyncSettingsControl` 显示当前选定的连接，只有一个连接时也可查看其名称。
- `FeiNiuPlaylistSettingsDialogContent` 和其他飞牛选择对话框在有选项时默认选择首项，固定下拉框的布局宽度。

## 2026-11-29 独立飞牛音乐设置和多连接同步

- `SettingsPage`、`FeiNiuSyncSettingsControl` 在设置中独立显示飞牛音乐。同步开关即时保存，待处理项按类型显示相应操作。
- `FeiNiuSyncService` 支持多个飞牛连接及一键同步同名歌单。唯一同名自动配对并按已确认权限同步，重名歧义待选。
- `LibraryDatabaseMigration` 将曲库升级到 v11。已有飞牛连接默认启用同步，原先显式保存的同步开关保留。
- `FeiNiuPlaybackBridge` 按连接核验真实曲目版本，同一播放会话对同一已验证的飞牛账号只上报一次。

## 2026-11-29 支持飞牛音乐收藏、歌单和播放同步

- `FeiNiuSyncService` 将收藏与可同步歌单关联到选定的飞牛账号，同组具有有效飞牛版本的歌曲可同步并上报实际播放。
- `FeiNiuSyncSettingsControl` 提供独立开关、写入前预览、歌单配对和待处理操作，存量用户的同步默认关闭。
- `PlayListPage`、`PlaylistDetailControl` 和歌单选择菜单显示持久化的本地或飞牛创建来源，同名的云端歌单不作为 M3U 自动合入目标。

## 2026-11-29 在系统任务栏显示播放进度

- `MainWindow`、`TaskbarHelper` 将当前曲目的进度同步到 Windows 任务栏应用图标，暂停时保留进度，停止或播完时清除。

## 2026-11-29 修复飞牛播放跳转和歌词缓存

- `FeiNiuProvider` 支持飞牛音频流的重定向，保留 Range 请求，跨源跳转时移除登录 Cookie。
- `LyricsRefreshService` 按来源保存在线匹配和飞牛歌词。飞牛成功返回空结果时使旧缓存失效，连接失败时可使用同一音源的缓存。
- `LibraryDatabaseMigration` 将曲库升级到 v9，备份存量曲库后建缓存表。歌词编辑器仍可读取已缓存的歌词。

## 2026-11-29 修复歌词优先级下拉框布局

- `LyricsSettingsControl` 统一格式和来源优先级卡片的右侧间距，并保持下拉框展开时的宽度。

## 2026-11-29 简化歌词来源优先级布局

- `LyricsSettingsControl` 将四个来源下拉框以箭头连接，沿用相邻格式优先级卡片的紧凑样式，空间不足时自动换行。

## 2026-11-29 保留已升级曲库的兼容性

- `LibraryDatabaseMigration` 保留 v8 曲库兼容性和既有数据。v7 曲库沿用统一流程备份后升级。

## 2026-11-29 飞牛音乐遵循歌词来源优先级

- 歌词设置支持排序歌词文件、数据库、在线匹配和飞牛音乐。默认按此顺序，存量设置保留原有的文件与数据库相对顺序。
- `LyricsRefreshService` 按设定查找歌词，在线匹配开关继续控制新请求。自动获取或翻译的歌词保留来源，避免覆盖其他来源及手动保存的歌词。
- `WebDavLibraryService` 按歌词文件格式优先级挑选飞牛返回的有效歌词。

## 2026-11-29 支持飞牛音乐音源

- `AddFolderPage`、`WebDavConnectionViewModel` 在音源管理中添加飞牛音乐，沿用测试连接、凭据保存及曲库同步。
- `FeiNiuProvider` 通过飞牛音乐 API 同步曲库和封面，支持在现有曲库中浏览和播放。
- `WebDavLibraryService` 读取飞牛音乐自带歌词，沿用播放器的歌词优先级与回退。
- `LyricsRefreshService` 保留用户已保存的歌词，远程歌词的自动翻译不会覆盖它。

## 2026-11-29 修复播放栏跳转后的曲库页签高亮

- `MusicBrowsePage.xaml.cs` 在曲库页重入及跨链接跳转时同步选择栏的高亮和当前页签。

## 2026-11-29 减少逐字歌词渲染开销

- `LyricsRenderCoordinator` 将 100% 缩放作为无缩放处理，在停用的歌词宿主中释放逐字遮罩、羽化和投影资源。
- `CanvasLyricsRenderer` 在歌词颜色或阴影强度变化时复用当前行和字形遮罩，关闭阴影时释放对应效果。
- `LyricsGlyphClusterCapture`、`LyricsLineRenderer` 复用字形边界和辉光、描边状态，减少切行和逐帧绘制开销。

## 2026-11-29 修复播放页歌词辉光在排版栏边缘被截断

- `LyricsRenderCoordinator` 让超出排版栏的辉光绘制到实际画布边缘。
- `PlaybackLyricsLayout` 为开启辉光、模糊或放大效果的独立歌词画布留出绘制空间，保留歌词位置、换行宽度和竖屏两侧的亚克力留边。
- `LyricsLineRenderer` 在设置关闭发光后停止绘制 SDR 逐字辉光。

## 2026-11-29 修复逐字歌词上浮时的笔画断裂

- `RenderLyricsLine` 按字体排版生成的字形簇缓存完整笔画，沿用每个歌词时间单元的播放进度。
- `LyricsLineRenderer` 让上浮、缩放、辉光和描边沿用完整字形，包括越出布局边界的笔画与附加符号。
- `CanvasLyricsRenderer` 让桌面歌词阴影随同一字形移动和缩放，字浮或辉光幅度设为 0 时关闭对应动效。

## 2026-11-28 优化播放页视差斜视的资源使用

- `PlayingDetailPage` 在隐藏、暂停或关闭视差时停掉相应回调，重新显示后恢复效果。
- `AnimatedTextBlock` 复用 HDR 标题的绘制缓存，`NowPlayingCanvas` 在场景资源重建或停用时释放投影资源。
- `PlaybackSpectrumRenderer` 在录制投影频谱时沿用目标画布 DPI，保持辉光宽度一致。

## 2026-11-28 扩展播放页视差斜视

- `Strings/*/Resources.resw` 将播放设置页签改为“空间效果”，同步七种语言。
- `PlayingDetailPage`、`NowPlayingCanvas` 将视差斜视扩展到播放页的 Win2D 封面、动画歌曲信息和歌词。已开启视差的用户继续使用原有角度或跟随指针设置。

## 2026-11-28 调整播放设置对话框布局

- `SettingsDialog.xaml` 将对话框加高 50 DIP，并对齐歌词页的下拉框、数字框、滑块和同排开关。
- `SettingsDialog.xaml` 将歌词空间效果页的扇形角度、X 轴和 Y 轴滑块与同排开关垂直居中对齐。

## 2026-11-28 中文界面优先匹配译文，QQ 逐字排首位

- `LyricsOnlineSearch` 在中文界面先选有可对齐中文译文的结果，同档优先逐字，找不到中文译文时回退到首个可用结果。原始查询顺序调整为 QQ 逐字、酷狗逐字、网易云逐行、LRCLIB。
- `LyricsParser` 复用播放时的对齐规则判断译文能否显示，排除错位和重复原文的候选。

## 2026-11-28 在线歌词优先匹配逐字版本

- `LyricsOnlineSearch` 按酷狗 KRC、QQ QRC、网易云逐行、LRCLIB 同步歌词依次回退，每个来源独立记录无结果和网络失败。
- `LrcService` 核对曲名、艺人、时长及版本标记，拒绝同名错版，并重新验证旧规则缓存的无结果。
- `Lyricify.Lyrics.Helper` 为 QQ 歌词接入移动搜索及桌面回退，网易云歌词优先新版搜索，请求头随单次请求发送。

## 2026-11-28 提高在线歌词匹配阈值

- `WebService/LrcService.cs` 将 QQ 音乐和网易云的逐行歌词门槛从 Low 提高到 Medium，QQ 逐字歌词从 Medium 提高到 PrettyHigh。

## 2026-11-28 本地化听歌报告总结图的播放器名称

- `ListeningReportPreviewDialog.xaml` 复用应用标题资源，在年度和月度报告的总结图预览及 PNG 中显示对应语言的完整播放器名称。

## 2026-11-28 简化校正曲线菜单文案

- `Resources.resw` 删除「编辑校正曲线」菜单项在七种语言中的尾随省略号。

## 2026-11-28 提升复古收音机预设响度

- `DspQuickPreset` 提高压缩阈值并加入 12 dB 补偿增益，保留原有窄频均衡曲线。
- `MusicDatabaseService` 加载时更新仍使用旧版默认参数的复古收音机预设，保留自定义参数。

## 2026-11-28 移除独立音乐厅开关

- `DspSettingsControl`、`DspSettingsViewModel` 移除独立开关，音乐厅混响可通过快速音效预设选择。

## 2026-11-28 播放栏新增升频和播放倍速

- `PlaybackMoreButton` 在两个播放栏的更多菜单里提供升频和倍速子菜单，沿用 DSP 设置的选项及可用条件。
- `DspSettingsViewModel` 同步已打开的倍速控件，保留旧设置中的自定义倍速。

## 2026-11-28 对齐播放栏更多菜单图标

- `PlaybackMoreButton` 将 DSP 开关状态移至普通菜单项的图标，给快速音效预设和校正曲线编辑补齐图标，四个入口共用一列。

## 2026-11-28 播放栏新增更多音效操作

- `MainPage`、`PlayingDetailPage` 将独立的均衡器按钮移入各自最右侧的更多菜单，并新增快速音效预设、校正曲线编辑和 DSP 总开关入口。

## 2026-11-28 微调整行歌词辉光时序

- `LyricsAnimator` 将整行辉光改为 500 ms 到峰、停留 200 ms、再用 1.5 秒淡出。

## 2026-11-28 对齐整行歌词辉光与切入淡入

- `LyricsAnimator` 让整行辉光与文字淡入随该行开始滚动时一同起步。辉光约 700 ms 到峰、停留 180 ms、再用 1.2 秒淡出。打断时从当前值收尾。

## 2026-11-28 放慢整行歌词辉光并平滑处理打断

- `LyricsAnimator`、`LyricsLineRenderer` 将整行辉光的上升和回落分别放慢至约 700 ms，快速切行、手动滚动和跳播时从当前亮度收尾。

## 2026-11-28 为整行歌词添加切入辉光

- `LyricsAnimator`、`LyricsLineRenderer` 在播放页逐字动画关闭或自动识别为整行歌词时，为新唱到的一行添加短暂辉光。辉光复用发光强度，HDR 亮度上限按纸白到有效峰值线性映射。

## 2026-11-28 调整 HDR 歌词辉光亮度

- `LyricsLineRenderer` 将活动歌词的发光强度 0–10 从参考白线性映射到有效峰值，峰值仍受显示器能力限制。
- `Resources.resw` 同步七种语言的设置说明。

## 2026-11-27 修复听歌报告导出后显存持续增长

- `ListeningReportPoster` 读取现有海报布局并用可释放的软件绘制资源生成 1080 × 1350 PNG。
- `ListeningReportViewModel` 在预览关闭后释放封面及静帧的软件位图，导出完成或取消时释放该次使用的副本。

## 2026-11-27 统一对话框与听歌报告标题

- `ContentDialogLayout` 为对话框上下预留 12 DIP，统一关闭按钮圆角。
- `ListeningReportPage` 对齐统计页的标题字号和边距。关闭预览时清理海报和导出视图引用。

## 2026-11-27 在听歌报告内预览总结图

- `ListeningReportPage`、`ListeningReportPreviewDialog` 从当前报告打开导出对话框，集中展示等比海报、着色器和保存操作。关闭后保留浏览位置与所选周期，PNG 以 1080 × 1350 像素导出。

## 2026-11-27 对齐听歌报告的歌曲和歌手榜

- `ListeningReportPage`、`ListeningReportPreviewPage` 随窗口宽度展开。歌曲榜只显示名次、歌名和播放次数，并与歌手榜对齐。榜首歌曲回顾移至榜单下方。

## 2026-11-27 丰富听歌报告并收紧布局

- `ListeningReportQuery`、`ListeningReportPage` 增加不同歌曲数、重复播放占比、最长连续听歌天数、播放最多的星期几和时段、榜首歌曲回顾、专辑榜与年度每月代表歌手。
- `ListeningReportPage` 限制内容宽度，缩小卡片间距并沿用统计页的卡片圆角。
- `ListeningReportPreviewPage` 让总结图适应窗口宽高，封面使用圆角，按原画幅渲染 PNG 并加入曲目数和常听时段。

## 2026-11-27 总结图预览支持独立选择着色器

- `ListeningReportPreviewPage`、`ListeningReportViewModel`：预览打开时读取设置中的着色器，可临时选择任一现有样式，串行生成最新静态背景并锁定保存中的选项。
- `ListeningReportPage`、`MainPage`：通过主导航进入预览与返回，使用随系统动画偏好启用的页面过渡，恢复报告与统计页的选择和滚动位置。

## 2026-11-27 统一听歌报告返回、卡片与总结图背景

- `StatsPage`、`ListeningReportPage`、`MainPage` 通过左侧导航返回，恢复统计和报告滚动。报告概览沿用原生卡片主题，导出预览使用连接动画。
- `ListeningReportViewModel`、`BackgroundShaderRenderer` 使用报告首位歌曲的封面渲染静态着色器背景，预览和 PNG 共用同一张背景。

## 2026-11-27 新增年度和月度听歌报告

- `StatsPage`、`ListeningReportPage`：统计页支持查看本期与历史自然周期报告，预览并保存 1080 × 1350 PNG。
- `ListeningReportQuery`、`ListeningReportImages`：以只读 SQLite 快照聚合现有播放历史，限制封面解码及导出缓存，保留旧库统计口径。
- `Strings/*/Resources.resw`：补齐七语言报告、统计口径与导出反馈。

## 2026-11-27 修复同步后正在播放的远程封面刷新

- `CoverPresentationService` 在曲库同步更新正在播放的远程曲目封面时，立即刷新播放界面和系统媒体缩略图。

## 2026-11-27 修复远程来源保存后关窗延迟

- `WebDavConnectionDialog` 在表单验证通过后立即关闭，未通过时在按钮上方显示原因。`WebDavSourcesViewModel` 后台保存，并在来源页显示保存进度或失败原因。
- `WebDavLibraryService` 在来源提交成功后登记后台扫描，保留 WebDAV 目录范围和禁用来源时停止其播放的行为。

## 2026-11-27 修复 Jellyfin 封面回填

- `WebDavLibraryService` 区分 Jellyfin 确认缺图和连接失败，优先使用服务器封面，并单独缓存在线匹配的结果。
- `ToolUtils`、`CoverPresentationService`、`MusicDetailsEditorFactory` 在 Jellyfin 确认缺图时按「自动封面匹配」设置复用现有匹配器，供曲库、详情和播放控件共用。
- `LibraryDatabaseMigration` v7 在备份后一次性更新已有 Jellyfin 的封面标识，复用服务器原图缓存，并按曲目区分匹配图和缩略图。`MusicDatabaseService` 在同步时保留手动设置的封面。

## 2026-11-27 修复发布版 Jellyfin 连接测试

- `JellyfinProvider` 显式发送 UTF-8 JSON 登录请求，修复本机增量注册 AppX 布局运行时无法加载 `System.Net.Http.Json` 导致的连接失败。
- `WebDavLibraryService` 在远程连接测试失败时记录协议、失败阶段、异常类型和状态码，便于区分客户端构建失败与服务端认证错误。

## 2026-11-27 支持 Jellyfin 和 Navidrome 音乐来源

- `AddFolderPage`、`WebDavConnectionDialog`、`WebDavSourcesViewModel` 支持添加和测试两个服务器来源、同步账号可访问的音乐并在曲库按来源浏览。已保存的服务器来源可更新名称、密码和扫描设置，服务器地址与账号固定。
- `WebDavLibraryService`、`MusicDatabaseService` 通过曲库统一迁移入口扩展远程索引，按来源和服务端曲目 ID 保持曲目标识，使用系统凭据库保存账号凭据。
- `RemotePlaybackService`、`RemoteReadSession` 播放服务器原始音频并根据源站 Range 支持启用定位，禁用正在播放的来源时结束该来源的播放。

## 2026-11-26 返回设置时恢复上次的子页

- `SettingsPage`、`SettingsViewModel` 在本次运行中记住离开时的子页，返回时同步恢复内容和标签高亮。首次进入显示「常规」。

## 2026-11-26 修复设置页重进时的标签高亮

- `SettingsPage` 在选择栏载入后恢复「常规」，从其他页面返回时标签高亮与内容同步。

## 2026-11-26 加强音乐厅混响并更新快速音效

- `DspSettingsControl`、`DspQuickPreset` 新增复古收音机、俱乐部和明亮通透，分别突出窄频段、中低频节奏与立体声宽度、高频细节。
- `DspQuickPreset` 移除夜间聆听、耳机自然声场。已保存的效果参数继续生效，原有两种组合显示为自定义。
- `ConcertHallReverb` 加强音乐厅的回响和衰减尾音。选择音乐厅场景会将立体声宽度设为 130%，单声道仍可使用混响。

## 2026-11-26 快速场景联动均衡器并添加音乐厅

- `DspSettingsControl`、`DspQuickPreset` 新增音乐厅、清晰人声和温暖低频，切换时实时应用各自的 10 段均衡曲线。回到原声或在均衡器选用个人设置后，恢复原有开关、频段和 Q 值。
- `EqualizerDialog`、`IpcService`、`AudioPreferences` 共用场景曲线，重启时恢复所选效果，个人预设和编辑保留。
- `PcmDspChain` 为单声道和立体声 PCM 添加音乐厅混响，支持独立开关与设备校正叠加。

## 2026-11-26 添加 DSP 快速音效预设

- `DspSettingsControl`、`DspSettingsViewModel`、`DspQuickPreset` 新增原声、夜间聆听、耳机自然声场和宽广声场，一次应用压缩、交叉馈送和立体声宽度，手动调整生效参数后显示自定义。
- 预设沿用现有 PCM 设置和保存路径，设备校正、均衡器和独立的真峰值限制器继续单独设置。

## 2026-11-25 缩短歌单详情打开等待

- `PlayListPage`、`PlaylistDetailControl` 用正常布局结果启动歌单封面连接动画，避免入场时强制布局，快速返回时保留有效的详情订阅。
- `AlbumCoverBehavior`、`CoverLoadQueue` 优先处理当前详情封面，直接写入已解码像素，离页时撤回该封面请求。

## 2026-11-25 缩短播放页 HDR 入场等待

- `PlayingDetailPage`、`NowPlayingCanvas` 在解码封面的同时按视口准备 HDR 交换链，完整首帧提交后沿用上滑动画，取消或退出时释放入场资源。
- `MainPage`、`LibraryProjectionService` 在 HDR 播放页入场时暂缓底层曲库列表和概览刷新，首帧就绪或取消后继续处理最新请求。

## 2026-11-25 推广曲库按需查询与旧投影释放

- `Services/LibraryBrowseCoordinator.cs`、专辑和艺术家页只在有前台详情请求时查询曲目，离页撤回待发布结果，跨页进入时按当前对象刷新。
- `ViewModel/Pages/FolderViewModel.cs` 收敛目录切换查询入口，空目录选择和离页不再产生多余的曲目查询。
- `Services/LibraryProjectionService.cs` 在整库换代时释放隐藏的歌曲、专辑、艺术家及目录结果，专辑和艺术家网格及字母索引同步解除旧分组，复用现有集合和缓冲池。
- `ViewModel/Pages/HomeViewModel.cs` 推荐输入失效时立即释放旧快照，首页保持原有的按需计算和卡片展示。

## 2026-11-25 按需准备歌曲投影并释放隐藏页旧列表

- `View/FavouritePlayListPage.xaml.cs`、`Services/LibraryBrowseCoordinator.cs` 去掉隐藏歌曲页的全量预填，同轮刷新先提交前台请求。歌曲页离开后撤回尚未发布的查询，快速返回时复用仍在途的计算。
- `ViewModel/AppViewModel.cs` 在整库快照替换时清空隐藏歌曲页的旧行引用，歌曲页可见时继续通过正常刷新更新列表。

## 2026-11-25 缩短歌曲页首次显示等待

- `View/FavouritePlayListPage.xaml.cs`、`Services/LibraryProjectionService.cs` 在最爱首帧后准备歌曲投影，首次切换复用已发布结果或在途请求。
- `View/SongListPage.xaml` 在首次等待歌曲时显示加载提示，首行完成布局、查询返回空结果或失败后收起。
- `View/Controls/MusicListRowControl.xaml` 配合 `Themes/Generic.xaml` 精简封面占位和三列滚动文字的布局层级，减少首屏和滚动时创建的视觉元素。

## 2026-11-23 缩短从最爱首次切换到歌曲的排序等待

- `View/FavouritePlayListPage.xaml.cs`、`Services/LibraryProjectionService.cs` 在最爱列表首帧后按需后台准备歌曲标题比较器，减少首次切到歌曲时的默认排序等待。

## 2026-11-23 减少歌曲列表恢复播放选中的耗时

- `Behaviors/PlaybackSelectionTracker.cs` 直接在歌曲页的托管投影中匹配正在播放的歌曲，减少首次打开歌曲页和切歌时的 WinRT 项目读取。

## 2026-11-23 缺失音频的封面回退

- `Utils/LocalCoverSource.cs` 跳过缺失音频的内嵌封面解析，继续查找目录封面并保留网络回退。音频恢复后可重新读取内嵌封面。

## 2026-11-23 缩小曲库歌曲列表的屏外缓冲

- `View/SongListPage.xaml`、`View/FavouritePlayListPage.xaml`、`View/Controls/PlaylistDetailControl.xaml`、`View/Controls/MusicGroupDetailControl.xaml` 将歌曲列表的屏外缓冲设为每侧一屏，减少预先创建的歌曲行和封面控件。

## 2026-11-23 调整播放页歌词边缘柔化

- `External/AnimatedWin2dControls/AnimatedWin2dControls/Controls/AnimatedLyricsLineControl/LyricsRenderCoordinator.cs` 根据歌词视口高度调整上下边缘的淡出宽度，并使用平滑渐变。中央歌词继续完整显示，边缘柔化开关沿用原有设置。

## 2026-11-23 曲库页签切换

- `View/MusicBrowsePage/MusicBrowsePage.xaml` 中的曲库歌曲、专辑、艺术家和收藏页签使用 SwitchPresenter 与 PopupThemeTransition。首次打开时创建各页，之后复用已有视图，离开时停止页签绑定并取消临时交互。曲库 WinUI 回归通过 97 项检查。
- `Controls/AutoScrollView.cs`、`Controls/RedirectVisualView.cs` 在首次挂接时创建合成资源。滚动文字仅在启用且内容超出可用宽度时挂接。
- `View/Controls/MusicListRowControl.xaml.cs` 在快速重入后检查实际挂接状态，避免上次卸载的迟到事件停止当前悬停滚动。

## 2026-11-23 播放页常规设置补齐输出选项

- `View/SubView/SettingsDialog.xaml` 常规页按现有 250×3 样式接入输出设备之后的输出设置：缓冲区大小、DSD 采样率与增益、DSD Dop、5.1 输出、Atmos 直通与输出设备、曲间过渡与交叉淡化时长、手动操作淡入淡出。常规页与歌词页同为六行，对话框固定高度不变。
- `View/SubView/SettingsDialog.xaml.cs`、`ViewModel/AppViewModel.Settings.cs` 注入曲间过渡视图模型，并新增 DSD 采样率下拉框索引，按索引双向绑定以显示并保存当前采样率。
- 许可证限制提示条与 5.1、Atmos 状态文本仍留在设置页输出分区；对话框内把许可说明放到对应开关的提示气泡，输出设置在设置页保持原样。
- Atmos 输出设备与交叉淡化时长始终占位，不可用时置灰，避免条件折叠在网格中留出空位。

## 2026-11-23 调整播放页歌词设置项顺序

- `View/SubView/SettingsDialog.xaml` 歌词页将歌词刷新率移到第 2 个位置、歌词边缘渐隐移到最后；两个滚动缓动项排在滑块组之前，八个滑块连续成组，控件、绑定与取值范围保持不变。

## 2026-11-23 固定播放页设置对话框高度

- `View/SubView/SettingsDialog.xaml` 以六行歌词页为基准固定分页内容高度，切换常规、歌词和歌词空间效果时不再改变对话框尺寸；歌曲信息对齐移至常规页最后单独一行，不再拉高同排字段。

## 2026-11-23 合并播放页设置页签

- `View/SubView/SettingsDialog.xaml` 将背景并入常规、逐字歌词并入歌词，保留歌词空间效果页；三个页面均维持原三列字段布局。
- `Strings/*/Resources.resw` 将空间页签改为“歌词空间效果”并同步各语言，移除不再使用的独立背景页签资源。

## 2026-11-23 修复播放页设置分页的构造异常

- `View/SubView/SettingsDialog.xaml`、`Strings/*/Resources.resw` 为三列字段标题改用独立 `PlaybackLyrics*` 资源名，避免普通 `TextBlock` 与共享卡片的 `.Header` 资源共用 `x:Uid` 时解析失败，导致对话框实例未创建。

## 2026-11-23 播放页设置按原三列布局分页

- `View/SubView/SettingsDialog.xaml` 保留原有 250×3 字段网格、控件样式和间距，仅用页签与 `SwitchPresenter` 拆分常规、歌词、逐字动效、空间动效和背景页面；特效参数按相同样式平铺，移除滚动区与对话框内的展开器。
- `Strings/*/Resources.resw` 补充新页签及平铺特效字段的本地化文本；共享歌词设置控件保持不变。

## 2026-11-23 减少曲库页面切换和歌单重访的重复工作

- `View/MainPage.xaml`、`View/FolderBrowsePage.xaml.cs`、`View/PlayListPage.xaml.cs` 在曲库外层预留四个缓存槽位，复用曲库、目录、歌单和设置页面。目录和歌单重入时恢复滚动初始位置。快速重入后，目录选择、方向键及歌单编辑仍可使用。
- `View/SettingsPage.xaml`、`View/SettingsPage.xaml.cs` 保持设置分区按需加载。再次进入设置时返回常规分区，各分区恢复默认展开和滚动位置。
- `ViewModel/Controls/PlaylistDetailViewModel.cs`、`Services/LibraryProjectionService.cs`、`Model/BulkObservableCollection.cs` 跳过内容与顺序等价的歌单发布，保留行实例。排序、歌曲版本或来源变化仍更新可见行。
- `Services/UiLayoutDiagnostics.cs` 移除页面加载时的递归追踪注册，保留显式诊断入口与异常时的有界快照。

## 2026-11-22 修复 HDR 着色器背景上的视差歌词缺字

- `LyricsLineRenderer.cs`、`RenderLyricsLine.cs` 为 HDR 主文缓存逐行保留绘制输入，修复开启指针视差后非当前行主文消失、译文仍显示的问题。
- `LyricsRenderCoordinator.Geometry.cs` 让扇形歌词切入当前行时立即开始平滑回正，流波中其他行的延迟继续推进。

## 2026-11-22 放宽播放页的歌词动效绘制范围

- `View/PlayingDetailPage.xaml`、`View/PlaybackLyricsLayout.cs` 保留歌词原有排版宽度和锚点，横屏扇形与视差可越过中线绘制。使用亚克力背景时为歌词分配局部透明表面，竖屏保留窗口两侧的亚克力边缘。
- `AdvanceLyricsCanvasControl.cs`、`LyricsRenderCoordinator.cs` 分开计算歌词排版范围、绘制边界和变换后的命中范围。歌词切为当前行的当帧恢复为水平，其他行的流波延迟继续推进。

## 2026-11-22 播放页歌词动效

- `View/PlayingDetailPage*`、`LyricsRenderCoordinator` 将横竖屏的歌词区域延伸至上下边界，背景画布与亚克力独立画布共用硬裁剪和可关闭的 16 DIP 上下羽化。扇形与视差叠加时按实际画面命中歌词行。
- `View/SubView/Settings/LyricsEffectsSettingsControl.xaml` 为普通歌词设置和播放页快捷设置提供视差斜视、扇形歌词、边缘渐隐开关及逐字动画策略。各选项会在重启后恢复。
- `Services/LyricsRefreshService.cs`、`DesktopLyrics/CanvasLyricsRenderer.cs` 区分真实逐字计时与估算计时。普通 LRC 在默认自动策略下按整行高亮，选择始终可恢复估算逐字动画。桌面 Win2D 歌词采用同一策略。

## 2026-11-22 扩展本地 CUE 分轨格式并修复跨曲过渡

- `Services/CueSheetReader.cs`、`External/AudioPlayer/Decode` 新增 PCM AIFF/AIFC、ALAC M4A、可定位 APE 和无损 PCM WavPack 整轨，按源采样计算每轨区间，并以实际编码和位深参与版本排序。格式不支持的新清单保留普通歌曲入口。
- `Services/PlaybackCoordinator*`、`External/AudioPlayer/Playback` 修复实验性 Atmos 开启时手动切入 PCM 子轨的淡化，以及子轨切到普通歌曲后旧进度覆盖新曲时钟的问题。
- `AudioConverters/FFmpegAudioConverter.cs`、`External/AudioAnalysisWorker` 让导出、音乐分析与声谱图使用与播放一致的区间；高精度 CUE 子轨导出 WAV 时保留整数或浮点样本。
- `Helper/UsbExport*`、`Helper/UsbWriterHelper.cs` 统一 USB 默认编码和文件冲突检查，ALAC 子轨可导出为 M4A，APE、AIFF/AIFC、WV 可导出为 FLAC，超过 24 位的子轨默认使用 WAV。

## 2026-11-22 本地 CUE 整轨专辑与目录封面

- `Services`、`Model/Music.cs` 支持把同目录 FLAC/WAV 镜像按外置 CUE 的轨序、标签和采样边界入库，保留曲目身份与旧整轨引用。
- `External/AudioPlayer`、`External/BassPlayerIpc.Shared`、`ViewModel` 按轨播放、定位与切换，显示单轨时长和版本来源。
- `Utils/LocalCoverSource.cs`、`Services/CoverPresentationService.cs` 为本地音乐读取同目录正面封面并在换图后刷新。
- `AudioConverters`、`External/AudioAnalysisWorker`、`Helper/UsbWriterHelper.cs` 按所选区间转码、分析及导出；CUE 子轨各自保存歌词和库内标签，禁止从子轨删除或改写整盘音源。
- `Utils/MusicPlaylistFile.cs` 在 M3U8 导出与重新导入时保留 CUE 轨号、时间范围和曲序。

## 2026-11-21 错开播放页切歌渲染并恢复歌词换场

- `LyricsLoader` 为全部播放歌词加载入口统一执行 500 ms 防抖；手动切歌、自动连播、交叉淡化预览、回退及同曲重载共用同一个可取消请求。
- `LyricsRenderCoordinator` 让旧歌词淡出、新歌词淡入，在淡入前分帧准备可见行的逐字效果和绘制缓存。
- `AdvanceLyricsCanvasControl` 直接在到期的合成帧绘制透明歌词，让亚克力背景下的歌词跟随目标帧率。

## 2026-11-21 恢复缓存页签的入场动画

- `MusicBrowsePage` 为歌曲、专辑、艺术家和最爱页签显式指定 WinUI 入场过渡，切回缓存页时也会播放。

## 2026-11-21 修复底部播放栏的默认封面主题

- `FadeImageBehavior` 在图片加载后按窗口实际主题选用默认封面，启动和运行中切换主题时都使用对应的明暗占位图。

## 2026-11-21 恢复曲库页签导航缓存

- 曲库恢复缓存歌曲、专辑、艺术家和最爱页。切换页签或从侧栏返回曲库时，由原页面保留滚动位置和缩放状态。
- 移除曲库的浏览位置快照与自动滚动，保留手动定位当前曲目。

## 2026-11-21 修复缺少封面时的切歌动画

- `ImageSwitcher`、`PlayingDetailPage` 在真实封面与默认封面之间切换时播放原有封面动画，覆盖 XAML、SDR 和 HDR 封面。

## 2026-11-21 统一曲库页签入场动画

- `MusicBrowsePage` 的歌曲、专辑、艺术家和收藏页签沿用设置页的入场动画，删去根据前后页签位置选择滑动方向的逻辑。

## 2026-11-21 固定播放页 HDR 说明

- 「封面与背景 → 播放页 HDR」固定说明 Windows HDR 和背景要求，开关、亮度和呈现状态变化时文案保持一致。

## 2026-11-21 用滑块调整交叉淡化时长

- 「通用 → 播放过渡」用滑块调整 300–3000 毫秒的交叉淡化时长，每步 100 毫秒，默认 1000 毫秒。
- 音频设置和播放进程按毫秒应用时长。旧配置按原值换算，超过 3000 毫秒的时长按 3000 毫秒恢复。

## 2026-11-21 修复 HDR 标题亮度、重进闪烁和转场掉帧

- `NowPlayingCanvas` 在静止和转场时都把标题绘入与歌词共用的 HDR 交换链。HDR 帧统一在后台提交，转场场景上限提高到 60 FPS。
- `AnimatedTextBlock`、`PlayingDetailPage` 等待 HDR 首帧时暂停独立标题时钟。重进同一首歌只重绘标题，换曲动画在排版或设备重建后沿用当前进度。

## 2026-11-20 修复播放页转场时背景和歌词定格

- `NowPlayingCanvas` 在 HDR 播放页上下滑期间继续更新着色器、歌词、标题和封面，以最多 30 帧每秒在后台提交转场画面。
- `NavigationService`、`PlayingDetailPage` 下滑时保留 HDR 和当前封面，页面隐藏后再停止绘制并释放资源。

## 2026-11-20 播放页上滑时同步播放歌曲标题动画

- `NowPlayingCanvas` 将 HDR 歌名、专辑和艺人的动画与背景帧分别绘制。切歌后重新进入播放页时，标题跟随页面上滑同时开始动画。

## 2026-11-20 修复进入播放页时左上角标题残留

- `MainPage` 在播放页入场开始时隐藏应用图标和标题，返回曲库或取消入场时恢复显示。

## 2026-11-20 修复版本管理误报未保存草稿

- `LyricsEditorViewModel` 识别歌词输入框回写时等价的换行符，打开已有多行歌词后可以直接拆分或移除缺失版本。实际歌词编辑仍需先保存。

## 2026-11-20 内置音频转换按曲库改动更新列表

- `AudioConverterService`、`MusicDatabaseService.Scanning` 先编码到同目录临时文件，成功后替换输出并入库。覆盖已有输出时保留曲目 ID，更新元数据。目标文件有待写标签时保留原文件及排队编辑。
- `AudioConversionViewModel` 在单曲或批量转换实际提交曲目后统一增量发布一次；全部跳过或失败时保留当前列表。

## 2026-11-20 修复监听中断、目录改名和缺失收藏的增量更新

- `LibraryWatcherService`、`MusicDatabaseService.Scanning` 在重新开启监听后补核对中断的变更。目录只改大小写时保留曲目 ID，移走含 emoji 的目录时正确标记下级曲目，批量删歌按文件路径索引查询。
- `MusicDatabaseService.Scanning` 在排队重扫时重新确认目录归属，防止已移除的曲库被重新导入。
- `MusicBrowsePage` 在只剩缺失收藏时继续显示收藏列表，其他浏览页沿用空库提示。

## 2026-11-20 修复切歌交接和暂停进度

- `PlaybackEngine`、`BassPlayerCommandService` 按播放实例和时间线识别曲终，避免迟到或重复的通知跳过当前曲目。
- `PlaybackCoordinator` 保留引擎已经完成的交接，避免重复起播。手动下一首按队列出现项跟踪，追加或移动其他歌曲时继续原选择。
- `CoverPresentationService`、`MusicBrowseViewModel` 在选曲提交或恢复时同步系统媒体时间线。交叠切歌保留已播放的位置，封面回滚保留暂停位置。

## 2026-11-20 文件夹监听按曲目变化更新列表

- `LibraryWatcherService`、`MusicDatabaseService.Scanning` 合并文件事件，核对受影响的目录，仅在曲目实际写入、恢复或确认缺失后发布变化。
- `LibraryProjectionService`、`FolderViewModel` 保留列表及未变化的行，逐项应用新增、移除与修改。专辑或艺术家的字母分组增删时重新绑定分组视图。本地缺失版本从浏览列表移出，保留其版本、收藏与歌单记录。

## 2026-11-20 恢复切歌时的封面动画并消除背景闪烁

- `CoverPresentationService` 在下一张封面准备好前保留当前画面，快速切歌只发布最新曲目的封面；无封面曲目等默认配色就绪后切换。
- `PlayingDetailPage`、`NowPlayingCanvas` 同时更新调色板和封面像素，恢复旋转网格着色器时首帧使用当前曲目的封面。

## 2026-11-20 手动切歌时立即更新播放界面

- 播放条、详情页、封面、歌词和队列高亮在点击本地下一首时立即切到目标曲目。连续点击按队列顺序前进，旧曲的进度和迟到的加载结果不会覆盖新选择。
- AudioPlayer 在自然交叉淡化开始后上报新曲进度。播放统计仍按实际交接结算；界面展示待播曲目期间暂停拖动定位。

## 2026-11-20 修正网络歌曲切换时的队列推进

- `PlaybackCoordinator`、`BassPlayerCommandService` 统一处理本地和 WebDAV 曲终。手动下一首仍在探测网络目标时，旧曲结束会等待这次选择，避免连续点击后播回较早的队列项。
- `AppViewModel`、`PlaybackCoordinator` 在主动停止后忽略迟到的曲终通知，重新播放后恢复自然推进。

## 2026-11-20 缩短交叉淡化并减少切歌时的预载开销

- `DspSettings`、`PlaybackTransitionsViewModel` 将交叉淡化设为默认 2 秒，可选 1–5 秒。旧配置保留范围内的时长，原来的 6–12 秒按 5 秒载入。
- `Session`、`PlaybackEngine` 在分配 PCM 环形缓冲和启动解码线程前检查过渡格式，播放结束或失败时释放未接手的预载曲目。
- `PlaybackCoordinator`、`IpcService` 在手动切歌后只用播放代次和令牌查询交接进度。旧预载的取消回执延迟时保留当前选曲意图，连续点选后取消也会校准当前曲目。

## 2026-11-20 手动下一首支持曲间过渡

- `BassPlayerCommandService`、`PlaybackCoordinator` 让播放按钮、媒体键和快捷键的「下一首」共用当前队列顺序和过渡设置。
- `GaplessSource`、`PlaybackEngine` 支持在曲中开始固定或智能交叉淡化。下一首尚未就绪时先准备音频，当前曲目继续播放。
- `Strings/*/Resources.resw` 将「无缝」更名为「普通无缝」，并说明连续专辑曲目自然播完和手动跳过时的不同过渡方式。

## 2026-11-20 播放器增加智能过渡

- `GeneralSettingsControl` 将曲间过渡移到「通用 → 播放过渡」，提供普通、无缝、固定交叉淡化和智能四种模式。旧配置保留原来的无缝和手动淡化偏好。
- `GaplessSource` 在兼容的本地 PCM 曲目之间混合音频，交叉淡化时长可设为 1–12 秒。智能模式保留同专辑同碟连续曲目及同曲循环的接缝，其他曲目按曲长和下一首开头的音量调整重叠。淡化途中取消预载或缓冲不足时，在 20 毫秒内平滑撤出下一首。
- `PlaybackCoordinator` 从启动恢复的曲目开始预载，并在取消预载与实际换曲同时发生时核对已播放的曲目和进度。

## 2026-11-19 平滑播放页频谱和呼吸

- `PlaybackSpectrumSignal` 参考「极光之环」，按频段取峰，对左右声道的接缝、时间和相邻频段做平滑。
- `PlaybackSpectrumRenderer` 以平均低频能量驱动小幅频谱呼吸，辉光分开绘制并保留全分辨率的频谱轮廓。
- `CoverBackgroundSettingsControl` 和播放页移除频谱视差倾斜及其指针输入。

## 2026-11-19 调整播放页频谱默认外观

- `PlaybackSpectrumOptions` 将默认不透明度设为 50%，默认开启辉光。新建配置及缺少对应字段的旧配置采用新默认值。

## 2026-11-19 播放页着色器画布增加频谱

- `NowPlayingCanvas` 在着色器和歌词之间绘制频谱，支持 SDR/HDR、顶部、底部和环绕封面。
- `CoverBackgroundSettingsControl` 在「封面和背景」提供频谱设置，默认关闭，仅在启用着色器背景时生效。
- `IpcService` 让播放页频谱和任务栏频谱共用音频进程的 FFT，分别管理请求。

## 2026-11-19 修复 HDR 副屏首次打开播放页时的闪烁

- `PlayingDetailPage.HdrEntrance.cs` 在首次入场时展开延迟加载的画布模板，再检查 HDR 面板。上一页持续显示到 HDR 首帧就绪，随后播放页按原动画上滑。
- `PlaybackHdrProbe` 按实际加载顺序测试冷启动，在 HDR 副屏逐帧检查旋转网格背景和上滑位置。
- 本机 HDR 副屏上，旧版在 HDR 就绪前开始显示页面。修复版三次冷启动都在 HDR 首帧就绪后上滑，其中一次超过 500 ms 响应阈值。GPU 回读的背景采样点在首帧和恢复绘制后均约为 1.592 scRGB。锁屏期间无法验证桌面最终合成画面。

## 2026-11-19 降低播放页封面内存占用

- `PlayingDetailPage`、`PlaybackSceneCover` 按封面布局和屏幕缩放分档解码。调整窗口大小时升级或缩小封面资源，并保留正在进行的换曲过渡。
- `ImageSwitcher` 在 Win2D 接管后释放隐藏的 XAML 图源，退出场景时用已解码的普通封面过渡到 XAML。

## 2026-11-19 统一着色器播放页的 SDR 和 HDR 封面合成

- `PlayingDetailPage`、`NowPlayingCanvas` 在着色器背景开启时将封面与背景画进同一帧，切换 SDR/HDR 时沿用封面布局和换曲动画。
- `PlaybackSceneCoverPresenter` 按绘制设备管理纹理，并为原生 HDR 封面提供 SDR 色调映射。场景画出封面后隐藏 XAML 预览并暂停其解码。

## 2026-11-19 默认启用播放页标题悬停滚动

- `CoverBackgroundSettingsControl` 移除 Win2D 动画文本悬停滚动开关。标题动画下拉框宽度统一为 300，与本页其他输入框对齐。
- `PlayingDetailPage` 对截断的歌名、专辑和艺人启用悬停滚动。升级后旧配置中的关闭值不再生效。

## 2026-11-19 恢复 HDR 播放页上滑并修正渲染与队列开销

- `NavigationService`、`PlayingDetailPage` 在完整 HDR 首帧就绪后，按原有 300 ms 缓动从底部滑入。合成器在滑入时移动完整首帧，结束后 Win2D 恢复连续绘制，避免录屏时交换链提交卡住窗口。上一页保持可见，播放页的曝光稳定。退场出错后也会复位并解除导航锁。
- `NowPlayingCanvas`、`AdvanceLyricsCanvasControl` 按设置帧率累计下一帧的时间，修正高刷新率下的少画和多画。
- `ImageBackgroundRenderer` 在同一图片请求收到新位图时更新 HDR 图像并释放旧 GPU 资源。静态标题和背景复用已有颜色参数。
- `RenderLyricsAuxiliaryLayer`、`RenderLyricsChar` 只在渲染模式或效果资源改变时设置效果精度，消除带注音、译文的逐字歌词每帧重复创建的 WinRT 对象。
- `ImageSwitcher`、`PlaybackSceneCover` 复用有效的封面显示缓存，修正只剩缓存时切回 SDR 丢图及竖屏缩放后的封面尺寸。`ImageHelper` 在 XAML 图源接收像素后及时释放解码位图。
- `PlaybackQueueState`、`PlaybackSelectionTracker` 按实际拖动索引移动队列出现项。重复歌曲保留各自的版本和来源，取消拖动不会重新计算无缝播放计划。
- `MainPage` 优先将返回操作交给当前播放页。`SettingsCoordinator` 释放已停止的偏好保存定时器，重新启动时恢复自动保存。

## 2026-11-19 修正 HDR 模糊裁切、封面换图节奏与播放页入场

- `AnimatedTextBlock` 移除 HDR 标题转场上的额外辉光。歌名、专辑和艺人按参考白绘制原版文字动画。
- `LyricsLineRenderer` 保留逐字歌词原有的模糊覆盖率，扩大发散边缘的绘制范围。发光强度 0、5、10 档的活动字芯最高分别为参考白的 1、1.5、2 倍，受有效峰值限制。
- `LyricsSettingsControl` 复用原发光强度和已有数值，移除过渡版本的两个 HDR 增益滑条。
- `PlaybackSceneCoverPresenter` 对淡入淡出、滑动和缩放采用与 XAML 相同的 350 毫秒缓动。
- `NavigationService`、`PlayingDetailPage` 在不透明 HDR 首帧就绪后切入播放页，消除每次入场先暗后亮的闪变。

## 2026-11-19 增强播放页 HDR 辉光，统一封面呈现并修正首帧

- `CoverBackgroundSettingsControl`、`PlaybackHdrColor` 将原发光强度接入标题和逐字歌词的 HDR 辉光。HDR 设置新增相对白点的辉光亮度增益和独立光晕强度，默认 +35% 和 150%。
- `AnimatedTextBlock`、`LyricsRenderCoordinator` 修正默认主题标题发灰，歌词悬停的亮色底纹绘制在文字下方。
- `PlayingDetailPage`、`PlaybackSceneCoverPresenter` 在着色器和图片背景下将封面、阴影及换曲过渡绘入同一 HDR 交换链。普通封面在线性空间提亮 10%，高光仍受有效峰值约束。
- `ImageSwitcher`、`PlayingDetailPage.Layout` 在首帧使用最终封面尺寸。`NowPlayingCanvas`、`NavigationService` 在页面转场与 HDR/SDR 首帧交接时保留已就绪的画面，修正双影和旧帧闪现。

## 2026-11-18 调整播放页文字辉光，移除简洁模式并回收 HDR 显存

- `AnimatedTextBlock`、`LyricsLineRenderer` 按实际字色呈现标题与逐字辉光。静止白字和已唱白字使用参考白，活动亮光最高为参考白的 115%，受有效峰值限制。
- `PlayingDetailPage`、播放设置和七种语言资源移除旧标题与简洁歌词开关。旧配置继续加载，Windows 关闭动画时标题直接更新。
- `NowPlayingCanvas` 在关闭 HDR 或退出播放页时释放独立 HDR 设备和关联缓存，再次进入时按当前显示器重建。

## 2026-11-18 修复播放页 HDR 跨屏切换，调整歌词与封面亮度

- `PlaybackHdrDisplay`、`NowPlayingCanvas` 根据窗口所在显示器切换 SDR/HDR，在目标 DPI 和尺寸重新呈现。
- `LyricsLineRenderer`、`AnimatedTextBlock` 将已唱字芯与标题统一到用户参考白点，换歌时标题维持纸白，辉光仅作小幅提亮。
- `HdrCoverToneMap` 对普通 SDR 封面采用受限的高光曲线，300/600 nit 设置下纯白映射为 360 nit，中间调沿用原曝光。

## 2026-11-18 修正播放页 HDR 的亮度层次、歌词和普通封面

- `CoverBackgroundSettingsControl`、`AppearancePreferencesState`：HDR 折叠项新增独立参考白点和峰值，默认 300/600 nit，已有峰值继续生效。
- `PlaybackSceneCover`、`PlayingDetailPage`：着色器 HDR 背景下普通封面也进入浮点场景，中间调跟随白点，亮部平滑扩展至峰值。
- `NowPlayingCanvas`：为 HDR 帧的 Direct2D 中间效果表面指定 FP16，修复按布局缩放时高光被截到 1.0 scRGB 的问题。
- `PlaybackShaderColor`、`LyricsLineRenderer`：修正背景渐变及已唱歌词高亮，保留辉光字芯。透明亚克力继续使用 SDR 前景。

## 2026-11-18 播放详情页支持 HDR 歌词与着色器背景

- `NowPlayingCanvas`、`PlayingDetailPage`：用同一条 Win2D FP16/scRGB 交换链绘制 ComputeSharp 背景、逐字高光和动态标题。透明材质使用桌面亚克力与 SDR 歌词，图片模式在 HDR 呈现失败后恢复窗口背景。
- `CoverBackgroundSettingsControl`、`PlaybackHdrDisplay`：新增默认关闭的 HDR 开关、峰值滑条和当前输出状态，普通白跟随窗口所在显示器。
- `ImageSwitcher`、`PqPngCover`：普通封面按 SDR 色彩管理显示，带全范围 BT.2020/PQ 标记的 PNG 从原图解码并在 HDR 场景中显示。
- `_tools/PlaybackHdrProbe`、`_tools/DrawPathProbe`：增加真实显示器浮点采样、封面及背景/歌词高光回归。

## 2026-11-18 当前播放列表支持拖拽排序

- `State/PlaybackQueueState.cs`：新增 `BeginReorder`/`EndReorder`，拖拽期间冻结兼容路径并按最终顺序重排；出现项身份、固定版本与来源保留，随机模式只调整遍历顺序，集合被替换或取消拖拽时安全退出。
- `View/MainPage.xaml`、`View/PlayingDetailPage.xaml`：两个队列弹层启用 `CanDragItems`/`CanReorderItems`/`AllowDrop`，接入拖拽开始、完成与弹层关闭兜底。
- `Behaviors/PlaybackSelectionTracker.cs`：拖拽期间不回写选择索引，避免与列表的实时重排互相拉扯。
- `_tools/SharedStateRegression`：新增顺序/随机模式拖拽、固定版本保留和取消拖拽回归。

## 2026-11-18 当前播放队列条目取消点击进入详情

- `View/MainPage.xaml`、`View/PlayingDetailPage.xaml`：TeachingTip 队列条目回退为纯文本，恢复整行单击选中与双击切歌；此前铺满整行的透明 `Button` 会被双击处理器判定为按钮命中而直接返回，只剩条目边距可触发播放。
- `View/MainPage.xaml.cs`、`View/PlayingDetailPage.xaml.cs`：移除 `QueueTitle_Click`，点击队列标题不再关闭当前弹层并跳转通用歌曲详情。

## 2026-11-16 修复统计页专辑和艺术家封面缺失

- `StatsViewModel`：历史歌曲 ID 失效时从完整曲库选取同专辑或同艺术家的现存歌曲；曲库加载、替换及离页重进时刷新封面引用，保留立即查询与历史统计口径。
- `Model/Stats/*PlayStat.cs`：封面歌曲属性发布变更通知，让现有 `x:Bind OneWay` 更新图片；歌曲移除后清除旧引用。
- `_tools/StatsCoverUiRegression`：用生产统计页、SQLite 查询、图片 Behavior 和解码队列验证晚到曲库、历史孤儿 ID、异步替换取消、独立图片所有权、空组及离页重进。
- 验证：只读核对本机 Top 5 艺术家/专辑，8 个失效历史 ID 均有带封面的现存同组歌曲；修改前剪裁回归复现缺图，修复后 18 项真实 WinUI 检查、共享状态回归及全新目录主程序 Release/x64 剪裁发布通过。未做完整播放器人工目测或在线封面下载验证。

## 2026-11-15 使用互斥量与命名管道恢复单实例激活

- `Program`、`SingleInstanceEndpoint`：参考 EhviewerDownloadReader，在 Host/XAML 创建前取得原命名互斥量并监听当前用户、当前会话的管道；后续进程收到投递确认后退出，连接失败不启动第二套 Host/音频进程；启动早期请求缓存后分批交给 UI，退出先关闭管道并排空监听，保存完成前继续持有互斥量。
- `ActivationFileResolver`、`MusicFileTypes`、`ToolUtils`、`OneShotPlaybackService`：保留 MSIX 文件关联和命令行文件播放，扩展名表独立于日志/DI，第二进程解析参数不会提前创建 Host；管道使用带长度上限的 UTF-8 路径，普通启动仅请求显示，不误播旧文件。
- `MainWindow`、`WindowActivationHelper`、`ShellService`、`TrayViewModel`：移除注册表 HWND 和 WM_COPYDATA/WM_SHOWME 转发，保留全局快捷键消息；二次启动、托盘及显示快捷键共用隐藏/最小化恢复与前台请求，系统拒绝时提示任务栏。
- 验证：全新目录 Release/x64 剪裁发布；后台回归使用与主程序相同的 Satori GC、ReadyToRun、COM 选项和剪裁，覆盖未打包及 AppX 包身份下连续/并发进程、启动排队、异常连接、退出和崩溃后的接管，以及原生窗口恢复。测试使用独立名称，替换最终前台调用，不启动音频或真实播放器，也未点击实际开始菜单；未做完整主程序交互验证。

## 2026-11-15 修复艺术家卡片的设备存在图标

- `ArtistHelper`、`Music`、`ArtistGridCardControl.xaml`：艺术家名称投影保留原歌曲引用，图标通过编译 `x:Bind OneWay` 跟随原歌曲的设备状态，覆盖已加载缓存、逐曲发送、分批扫描及切换设备；来源引用不参与 SQLite 或 JSON 持久化。
- 验证：按用户要求不执行构建或测试，仅核对卡片投影、属性通知和绑定调用链。

## 2026-11-15 修复 USB 审查发现的六项问题

- `UsbExportConflicts`、`UsbWriterHelper`、`UsbExportCoordinator`、`Strings/*/Resources.resw`：写入前预检原格式、转码回退及歌词目标路径，冲突项明确报错而不覆盖；核对已有台账的来源及目录归属，保留正常同源重发与同曲多格式原文件并存。
- `UsbDeviceMusic`、`LibraryDatabaseMigration`：数据库版本升至 4，通过统一备份迁移入口新增可空导出来源标记；已确认同源可改标签后重发，旧记录按完整元数据核对，空字段不再绕过冲突检查，外部改动后撤销过期来源证明。
- `UsbDeviceService`、`UsbStorageDevice`、`MusicBrowsePage.xaml`：相同设备 ID 同步新盘符、名称和容量，地址变化重建扫描会话且保留缓存；扫描使用独立地址快照，排队导出在发送屏障内重新确认当前设备地址。
- `UsbDeviceMusicPresence`：仅筛选受影响歌曲，匹配时保留其标题下的完整设备记录，避免同文件名事件把已有精确图标降级。
- `UsbExportPaths`、`UsbMusicScan`、`MusicDatabaseService.UsbStorage`：以设备相对路径比较台账，按当前扫描结果回写新盘符；完整扫描后清理 Music 内的失效记录及旧盘符重复行，界面缓存同步去重。
- `UsbDeviceService`：发现请求、延迟刷新标志与发送屏障统一在 UI 队列处理，消除发送结束与设备事件交错丢失刷新。
- `UsbPortableStorageWriter`、`UsbWriterHelper`：MTP 同步删除已清空的原文、翻译和注音侧车，磁盘与手机采用一致的空歌词清理语义；删除错误计入歌词失败。
- 验证：按用户要求不执行构建、测试或设备操作；仅完成源码调用链、七语资源键与 CRLF 格式检查。

## 2026-11-15 USB 缓存与增量扫描

- `UsbDeviceService`：选择设备先显示本地台账；每个连接独立记录扫描是否完成，发送抢占后自动补扫，失败逐步退避重试，设备状态更新可唤醒；选择切换和退出等待实际扫描结束并屏蔽过期回调。
- `UsbPortableMusicReader`、`UsbDiskMusicReader`、`UsbMusicScan`：仅核对根目录 Music，按路径、大小和修改时间复用标签；MTP 分页及基本属性预取，不支持预取时回退，磁盘串行读取新增或变化文件的标签；每 32 条或约 500ms 提交并刷新已完成批次。
- `MusicDatabaseService.UsbStorage`：已提交批次在中断后保留，重试从已提交台账继续；仅完整目录枚举成功后删除 Music 范围内的缺失记录，不删除范围外历史记录。
- `UsbDeviceMusic`、`LibraryDatabaseMigration`、`MusicDatabaseService`：新增大小、修改时间和标签状态缓存，数据库版本升至 3，沿统一入口备份并幂等增列；保留旧台账，首次扫描补齐指纹。
- `UsbPortableStorageWriter`、`UsbWriterHelper`、`UsbExportCoordinator`：成功复制时保存轻量指纹，补扫不重复读取已确认的导出标签；发送结束解除扫描屏障。
- `UsbDeviceMusicPresence`、`AppViewModel`：批量更新受影响歌曲，缺少标签时允许文件名候选而不标为完全一致；曲库晚加载或追加歌曲时立即应用现有设备状态。
- 验证：按用户要求不执行构建、测试或设备操作，仅完成源码调用链与格式检查；本次数据库升级及设备行为尚未经运行验证。

## 2026-11-15 修复 USB 批量发送与逐曲状态更新

- `UsbExportPaths`：统一处理目录末尾句点、空格、空目录名与 Windows 保留名，修复部分专辑在 MTP 创建目录时被拒绝的问题；台账使用相同目标路径，保留原始歌曲元数据。
- `UsbWriterHelper`、`UsbExportResult`、`UsbExportCoordinator`、`Strings/*/Resources.resw`：分开统计音频成功、未发送及歌词失败，展示失败歌曲和实际错误；只有全部文件与发送记录提交成功才显示 100%，取消后仍提交已发送记录。
- `UsbDeviceService`、`UsbDeviceMusicPresence`、`AppViewModel`：每首音频复制成功即在 UI 线程更新目标存储图标，只通知受影响标题，避免整批结束才刷新和已有图标反复重置；用户发送优先于后台扫描。
- `_tools/SharedStateRegression`、`_tools/UsbTransferRegression`、`_tools/UsbUiRegression`：覆盖异常目录名、部分失败分类、逐曲异步通知，以及真实手机批量回读与 WinUI 编译绑定。
- 验证：修复前四首复现两首失败仍报 100%；修复后真我 GT5 Pro 上 128 首音频 SHA256、384 份歌词及台账核对通过，剪裁 WinUI 实机回归确认逐曲绑定、音频/歌词失败分类及进度语义，共享状态回归与全新目录 Release/x64 主程序剪裁发布通过。尚未实测中途拔线和手机撤销 USB 授权。

## 2026-11-15 支持无盘符的安卓手机 USB 传输

- `UsbStorageDeviceReader`、`UsbStorageDevice`：同时发现可移动磁盘和 MTP 手机内部存储/SD 卡，不再用盘符过滤手机；设备下拉框与发送菜单显示手机及存储名称。
- `UsbWriterHelper`、`UsbPortableStorageWriter`、`UsbExportPaths`：通过 Windows 存储 API 发送手机音频及三类歌词；转码使用逐曲本地暂存，失败回退原格式并清理临时文件。
- `UsbDeviceService`、`UsbPortableMusicReader`、`MusicDatabaseService.UsbStorage`、`StartupCoordinator`：手机仅扫描 MUSIC 目录，完整扫描后提交台账；MTP 发现、扫描和发送共享串行通道，阻止过期扫描覆盖当前选择，退出等待在途扫描和枚举。
- `UsbExportCoordinator`、`MusicDatabaseService.UsbStorage`：成功发送按真实目标路径持久化台账，MTP 歌手/专辑字段为空时保留已确认信息；扫描快照及提交共用传输门，按文件路径保留同名歌曲和不同格式。
- `UsbExportCoordinator`、`Strings/*/Resources.resw`：部分失败显示七语重试提示；MTP 会话失效时停止整批，避免逐首重复等待驱动超时。
- `_tools/UsbTransferRegression`：链接真实 FFmpeg、MTP、歌词导出及隔离 SQLite，覆盖音频读回、MP3/AAC 转码与标签、覆盖、扫描/导出并发、排队取消、失败重试、台账重开和删除同步。
- 验证：真我 GT5 Pro 保持解锁后，普通 Release 及剪裁包身份完整实机回归、共享状态/磁盘导出回归通过；全新目录 Release/x64 主程序剪裁发布成功，真实发送菜单中的手机、原格式与转码入口可用，开发版已同步本次产物，用户手动验证正常。未做传输中拔线及多存储设备验证。

## 2026-11-14 播放列表重命名后立即同步详情标题

- `PlaylistDetailViewModel`、`PlaylistDetailControl.xaml`：详情保留当前展示的播放列表引用，标题通过 `x:Bind` 直接跟踪 `Name`，移除名称字符串快照，使重命名立即同步；关闭动画期间仍保留原歌单标题。
- 验证：按用户要求不继续构建或运行验证，仅完成绑定路径、名称通知和关闭过渡的静态检查。

## 2026-11-14 修复打开播放列表时闪退

- `View/Controls/MusicListRowControl.xaml(.cs)`：更新播放入口前先解除旧命令，再按匹配类型设置参数和现有命令，避免歌单模板初始化、回收时将 `Music` 传给要求 `PlayListMusicItem` 的命令。
- `_tools/HomeUiRegression`：新增 `--playlist-row`，使用真实 WinUI 按钮、生产数据项与强类型命令覆盖初始化顺序、重复歌曲的关系身份、固定版本、空行、命令可用性及卸载重载。
- 验证：修复前回归重现相同参数类型异常；修复后 15 项真实 WinUI 剪裁检查通过，全新目录 Release/x64 主程序剪裁发布成功；本机三个现有播放列表各打开两次，标题、歌曲行与返回流程正常，进程持续响应。已同步本次产物到开发版运行目录。

## 2026-11-14 首页悬浮面板保留推荐理由并修复切换时序

- `HomeSongPreview`、`HomePage`：恢复原封面比例与缩放策略，下方小卡片的面板最小宽度由 360 调至 280；保留第四行推荐理由和原有按钮布局。
- `HomePage`：切换曲目时旧面板暂时退出鼠标命中，忽略动画经过鼠标产生的旧面板进入事件；保留仍在目标卡片范围内的待打开请求，卡片内移动可补偿遗漏的进入事件，且不重置已有悬停延迟。
- `_tools/HomeUiRegression`：增加 `--hover-handoff`，覆盖悬停延迟、动画期间的进入/离开、目标取消和返回原卡片；同步恢复原比例断言。
- 验证：按用户要求不执行构建或运行验证。

## 2026-11-14 歌曲详情立即关闭并在后台保存数据库

- `MusicDetailsEditorViewModel`、`LyricsEditorViewModel`、`ApplicationTasks`：点击“保存到数据库”后固定标签、歌词与封面快照，立即请求关闭；后台写入不随面板关闭取消，应用退出仍等待已接受的写入完成。
- `MusicDetailsViewModel`、`HomePage.xaml.cs`：首页、曲库各子页面与独立属性窗口共用关闭请求；后台完成不再触发第二次关闭。
- `MusicDetailsEditorFactory`、`Strings/*/Resources.resw`：后台失败以系统通知显示歌曲名和原因，补齐七种语言提示；写入成功后刷新曲库及正在播放的歌词。
- 验证：按用户要求不执行构建或运行验证。

## 2026-11-14 修复曲库歌曲详情保存后未关闭

- `ViewModel/Controls/MusicDetailsViewModel.cs`：当前版本保存成功后向宿主发出关闭请求，使曲库各子页面和独立属性窗口沿用已有关闭流程；保存失败保留草稿，其他版本的迟到保存不关闭当前详情。
- `_tools/HomeUiRegression`：新增 `--details-save`，通过生产控件的编译绑定与隔离 SQLite 验证保存、失败重试、版本切换、返回原页和在途保存清理。

## 2026-11-12 统计页立即加载数据

- `ViewModel/StatsViewModel.cs`：移除 500 ms 防抖定时器，进入页面、切换统计范围和收到统计更新后立即请求加载；保留在途查询串行、取消、过期结果过滤与离页清理。
- `_tools/SharedStateRegression`：覆盖立即加载、后台更新回到 UI 线程、慢查询期间切换范围、离页重进、失败重试和退出等待。
- 验证：Release 回归、全新目录主程序 Release/x64 剪裁发布和真实 WinUI 调度队列下的剪裁回归均通过；查询时序使用可控测试替身，未在完整主程序中人工目测首屏效果。

## 2026-11-11 首页推荐换批、共用队列与主题栏目

- `HomeRecommendationService` 在候选截断前计入最近八批曝光，主推荐按相关度加权无放回抽样，并保留高匹配位置和歌手、专辑多样性约束。
- `HomeViewModel` 让轮播、侧卡和「为你推荐」共用最多 28 首的队列，详情可在同一队列播放指定版本。换批保留在播队列，推荐发布满半小时或跨日后回到首页会更新一批。
- `HomePage.xaml`、`Strings/*/Resources.resw` 新增「相似听感」和「好久没听」。每栏有至少 4 首符合条件的独立录音时显示，最多 12 首。
- 验证覆盖 226 项推荐回归和 40 项剪裁 WinUI 检查。7,281 首历史副本的 12 批主推荐覆盖从 151 首增至 288 首，留出指标见 `docs/RecommendationAlgorithmResearch.md`。

## 2026-11-11 缩短目录增删动画，保留原生让位

- `FolderTreeAnimations` 读取 Windows 原生 AddDelete 的缩放、透明度曲线，入场等待降为 30ms，增删动画的 Duration 缩短为一半。
- `FolderTreeMotion` 只管理增删效果及离场副本；`FolderBrowsePage.xaml` 保持原有 `RepositionThemeTransition IsStaggeringEnabled="True"`，让位时长和错峰不变，不添加自定义位移动画。
- `_tools/FolderBrowserUiRegression` 检查原生让位仍在、未被自定义 Translation 接管，且只有增删等待和时长缩短；覆盖快速反向、滚动回收与增删动画收尾。
- 验证：全新目录 Release/x64 主程序剪裁发布成功，自包含 link 剪裁后的真实 WinUI 回归 111 项通过；静态核对让位 XAML 与原版本完全一致。未做完整主程序人工目测或切换系统动画设置。

## 2026-11-11 对齐歌曲详情的版本操作按钮

- `View/Controls/MusicDetailControl.xaml` 将版本加载指示器移至说明文字旁，统一上下两组按钮的等宽双列布局，修正列分界和右边缘错位。
- 验证：全新目录 Release/x64 剪裁发布成功；隔离 WinUI 宿主加载本次剪裁后的主程序集，四种宽度、明暗主题及空闲/加载状态共 16 组按钮坐标检查通过。未覆盖完整主程序的曲库与播放交互。

## 2026-11-11 曲库升级后按标题、专辑和艺术家署名重新关联

- `SongVersionPolicy`、`SongVersionStore` 按库内标题和专辑匹配，接受完整艺术家署名集合的包含关系；短署名对应多种合作阵容时保留独立歌曲。
- `LibraryDatabaseMigration` 曲库版本升至 2，`SongVersionSchemaRecord` 升至 4。已有曲库先备份，再一次性重建候选索引，保留手动拆分和撤销例外。
- 验证：Release/x64 剪裁产物在旧曲库副本上将 Arsonist、Awaken、Beautiful & Lovely 分别归为一首两版，校验备份保留旧归属，再次启动未新增备份或合并记录。

## 2026-11-11 在首次改表前备份整个曲库

- `LibraryDatabaseMigration`、`MusicDatabaseService` 在旧库导入及大版本迁移前创建并校验独立 SQLite 快照，包含已提交的 WAL 数据。迁移中断后复用原快照，正常重启跳过备份。
- `SongVersionStore`、`LyricsRepository` 共用迁移入口。已有歌曲版本 v1～v3 的曲库首次使用本版时也会备份一次。
- 中英文 README 记录备份位置及恢复步骤；`AGENTS.md` 约定后续大范围结构调整或数据改写需要递增曲库迁移版本。
- 验证：Release/x64 剪裁产物在隔离旧库上完成异常退出续迁、热日志回滚和单文件恢复，未打开本机实际曲库。

## 2026-11-11 自动避开缺失版本，支持从歌曲详情移除缺失记录

- `SongVersionPolicy`、`PlaybackQueueState` 在曲库确认文件缺失后为自动歌曲和队列出现项选择同组版本，保留来源范围与固定版本约束。
- `MusicDatabaseService` 处理单个版本的删除、移除或首选变更时只回读同组记录，复用其他曲目的内存对象和 USB 匹配结果。
- `WebDavLibraryService` 在播放前核对远端文件的缺失记录，保留完整缓存的播放能力。
- `MusicDetailControl`、`MusicDetailsViewModel`、`SongVersionStore` 将缺失版本整行置灰，支持选中后移除，并保留同一首歌的收藏、歌词和歌单记录。

## 2026-11-11 恢复目录原生让位过渡并修复收起样式闪现

- `View/FolderBrowsePage.xaml`、`View/Controls/FolderTreeMotion.cs`：恢复 `RepositionThemeTransition IsStaggeringEnabled="True"`，删除自定义 Offset/让位动画，仅为增删保留短时淡入淡出。
- `View/FolderBrowsePage.xaml`：透明 ToggleButton 资源移至目录列表与离场副本的共同父级，修复收起时副本回退到默认选中/悬停/按下样式的闪现。
- `_tools/FolderBrowserUiRegression`：先复现离场副本样式失败，再检查其普通、选中、悬停和按下背景；新增原生错峰过渡保留、无并行 Composition Offset 的断言。
- 验证：全新目录 Release/x64 剪裁发布成功；剪裁后的真实 WinUI 回归 108 项通过，已复现并修正离场样式失败；主程序集不再包含自定义 Offset 动画。未做完整主程序人工目测。

## 2026-11-11 修正歌曲版本选择、归组与大曲库查询

- `SongVersionPolicy`、播放队列与入口保留文件、来源及歌单出现项；自动播放优先本地和完整缓存，同声道无损 PCM 优先高位深、高采样率。首页与切歌可使用同组可播文件。
- `SongVersionStore` 按真实文件标签维护索引；组内标签分歧暂停自动吸收，旧库文件名来源有歧义时等待读标签。v2 曲库升级前备份，手动候选按索引检索。
- `MusicDatabaseService` 在同一快照刷新曲库和歌单，专辑编辑推进标签修订；显式移除来源隐藏文件，重新导入本地文件复用原身份。

## 2026-11-11 加快目录列表增删动画并保留错峰

- `View/FolderBrowsePage.xaml`、`View/Controls/FolderTreeMotion.cs`：原生 AddDelete/Reposition 过渡改为 Composition；新增 120ms、删除 90ms、让位 140ms，保留 16ms 逐项错峰，累计延迟上限 96ms，参数集中可调。
- `View/FolderBrowsePage.xaml.cs`、动画辅助类：删除仅为可见行短暂保留模板，按批量通知前的位置淡出；反向展开、滚动、尺寸变化和卸载时清理动画与副本，遵循系统关闭动画设置。
- `_tools/FolderBrowserUiRegression`：补充真实容器错峰、删除逐帧淡出/叠亮及过渡后资源清理检查；保留选择、键盘、快速反向操作和滚动复用回归。
- 验证：全新目录 Release/x64 剪裁发布成功，剪裁后的真实 WinUI 回归 106 项通过；核对主程序剪裁程序集保留新增动画链。未做完整主程序人工目测。

## 2026-11-11 歌曲版本默认自动关联

- `SongVersionStore.Automatic.cs`、数据库初始化／扫描／导入／标签保存：标题、艺术家、专辑完整且规范化一致时自动归组，覆盖已有 v1 曲库；持久化索引和增量待办，避免扫描批次遍历全库。
- 歌词服务／版本存储：保留歌词冲突、明确清空、收藏、首选、歌单重复位置与条件恢复记录；拆分或撤销合并形成自动关联例外，重启不合回；升级前备份旧 v1 数据库，不改写音频文件。
- 曲库／详情／远程发布：增量列表按歌曲去重，批次发布前同步归属，干净歌词重读修订，未保存草稿保留；info 仍跟随所选版本。
- `_tools`、`docs/SongVersionManagementPlan.md` 第 17 节：新增自动关联、扫描／导入、事务失败重试、十万文件及真实 WinUI 剪裁回归。

## 2026-11-11 添加重复音频的歌曲版本管理

- `View/Controls/MusicDetailControl.xaml`、详情 ViewModel／宿主：新增置首的“版本”Pivot，支持选版、关联预览、首选、拆分及条件撤销；信息跟随版本，切换保留草稿。
- `Model/SongRecord.cs`、`Services/SongVersionStore.cs`、数据库／歌词服务：保留 Music.Id，备份复制旧库后独立建组；共享收藏和默认歌词，保留版本偏移、覆盖与恢复资料，不自动合并或改写音频文件。
- 播放协调器／队列、歌单／曲库投影：普通播放选首选可用版本，精确播放不换文件；保留重复出现项与实际播放历史，缺失文件只改变版本可用性。文件标签待写任务校验版本与文件状态。
- `Strings/*/Resources.resw`、`_tools`：补齐七种语言资源；新增真实 SQLite 与 WinUI 剪裁回归，并覆盖远程恢复、共享收藏、扫描和歌词所有者竞态。验证结果及未测项见 `docs/SongVersionManagementPlan.md` 第 16 节。
- 兼容性：旧文件一对一升级、旧库保留；默认自动选版，手动首选仅影响后续普通播放。未打开或迁移用户实际曲库。

## 2026-11-10 加固批量集合的输入、通知与派发边界
- `Model/BulkObservableCollection.cs`：派发失败显式结束任务；批量输入先验证/物化，修复自身别名、重叠 Span、异常枚举、null 删除与重复计数；采用标准区间插入和几何扩容，排序失败不改变原集合。
- `Model/BulkObservableCollection.cs`：单项与批量入口共用线程/重入守卫；保留现有 WinUI 底层批量修改后补发逐项通知的策略，事件读取已提交项，不再依赖可被回调修改的输入 List。
- `_tools/BulkCollectionRegression`：直接链接生产集合源码，覆盖 20 个边界场景，派发桩分别验证延后执行、拒绝与异常完成；此测试不替代真实 WinUI 回归。

## 2026-11-10 目录展开收起改为底层区间批量更新
- `Model/BulkObservableCollection.cs`、`ViewModel/Pages/FolderViewModel.cs`：可见后代先按前序收集，再一次完成底层 List 区间插入/删除，消除逐行 `Insert`/`RemoveAt` 的重复移位。实测 WinUI ListView 不同步多项目 Remove，因此保留有序单项目 Add/Remove 通知、选择恢复和现有原生过渡；通知次数不变。
- `_tools/FolderBrowserUiRegression`、`_tools/SharedStateRegression`：新增批量操作的通知顺序与索引用例，回归配置与当前 XAML 对齐。
- 验证：主工程 Debug/x64 构建 0 错误，全新目录 Release/x64 剪裁发布成功；FolderBrowserRegression 21 项、SharedStateRegression 及 FolderBrowserUiRegression 99 项全部通过。未做完整主程序人工操作验收。

## 2026-11-09 消除目录 chevron hover 并补充剪裁规则
- `View/FolderBrowsePage.xaml`：折叠/展开按钮的 `PointerOver`、`Pressed` 背景统一透明，展开态悬停前景不再变亮；显式使用 `DefaultToggleButtonStyle`，去掉隐式样式叠加的上浮和按压缩放。
- `View/FolderBrowsePage.xaml`、`Behaviors/SelectionChangedCommandBehavior.cs`：选择命令改为 Behavior 在事件内读取当前 `SelectedItem`，移除最后一处运行时 `Binding`，避免 `x:Bind FolderTree.SelectedItem` 在事件时序中传递旧值。
- `AGENTS.md`：新增发布剪裁约束，禁止新增反射式 `Binding`，要求 DataTemplate 使用节点命令入口，并以全新目录执行 Release 剪裁发布验证，禁止用旧 AppX/DLL 充当证据。
- `_tools/FolderBrowserUiRegression`：新增四种视觉状态透明背景及禁用隐式指针动画断言；选择、展开、键盘和命令绑定断言均通过。
- 验证：主工程 Debug/x64 构建 0 错误，全新目录 Release/x64 剪裁发布成功并确认选择 Behavior 与展开命令保留；FolderBrowserRegression 21 项及 SharedStateRegression 全通过。当前桌面隐私保护使原始截屏和 PrintWindow 均为全黑，完整像素回归未能完成，未将其记为通过。

## 2026-11-09 修复发布剪裁后目录无法展开
- `View/FolderBrowsePage.xaml`、`Model/FolderBrowserNode.cs`、`Services/FolderCommands.cs`：展开按钮不再通过 `ElementName` 的运行时 `Binding` 读取 ViewModel 命令，改为与 `Music.PlayCommand` 相同的节点 `x:Bind` 入口，由 `FolderCommands` 经 DI 调用当前 `FolderViewModel`；原写法在 Release AppX 中整条 `ToggleFolderCommand` 被裁掉，未剪裁的 Debug 因此表现正常。
- `_tools/FolderBrowserUiRegression`：执行生产 `FolderCommands` 并断言展开按钮绑定到该命令；目录与 SharedState 回归同步节点命令桩。
- 验证：主工程 Release/x64 构建 0 错误；反编译剪裁后的 AppX DLL，确认节点命令入口和 `ToggleFolder` 实现均保留；FolderBrowserUiRegression 96 项、FolderBrowserRegression 21 项及 SharedStateRegression 全部通过。未另做安装包人工点击验收。

## 2026-11-09 FolderBrowsePage 目录列表改为声明式 MVVM
- `View/FolderBrowsePage.xaml`、`View/FolderBrowsePage.xaml.cs`：移除 ListView 的选择、展开按钮、键盘和 ViewModel 属性通知事件处理，改为命令绑定与 Behaviors；页面 code-behind 只保留激活/停用生命周期，`SelectedItem` 继续单向绑定，保留隐藏选中项语义。
- `ViewModel/Pages/FolderViewModel.cs`：新增父子导航命令，左右键对应的展开、收起和选择判断统一归 ViewModel 所有。
- `Behaviors/KeyDownCommandBehavior.cs`、`Behaviors/ScrollSelectedItemIntoViewBehavior.cs`：新增通用键盘命令转发与选中项滚动 Behavior；只有命令实际执行才标记按键已处理，视图不复制目录业务状态。
- `_tools/FolderBrowserUiRegression`：接入真实 Behaviors，新增 13 项断言覆盖无关按键、叶子目录右键、父子选择、展开/收起与重复右键。
- 验证：主工程 Debug/x64 构建 0 错误；`_tools/FolderBrowserRegression` 21 项通过；FolderBrowserUiRegression 96 项通过。键盘用例直接驱动实际 XAML Behavior 实例，未另做人工按键验收。

## 2026-11-09 文件夹目录树改为扁平 ListView
- `Model/FolderBrowserNode.cs`、`Services/FolderBrowserIndex.cs`、`ViewModel/Pages/FolderViewModel.cs`：目录层级只保留 `Children`、`Depth` 与 `IsExpanded`；新增 ViewModel 所有的 `VisibleNodes` 前序扁平投影，展开插入可见后代、收起移除连续后代，整库重建一次生成全部展开分支；选中节点重新可见时才重新推送选择，不再依赖 TreeView 容器回写或布局修补。
- `View/FolderBrowsePage.xaml`、`View/FolderBrowsePage.xaml.cs`：官方 TreeView 改为虚拟化 `ListView` 与自定义缩进/目录行，使用原生增删和重排过渡；展开按钮提供 UIA 开关状态，保留透明 chevron 外观、整行选择、点击与左右方向键展开/收起。
- `View/Controls/TreeViewExpansionMotion.cs`：删除基于 TreeView 内部事件时序、隐式 `Visual.Offset` 和定时淡入窗口的动画补丁；同时移除 `VisibleChildren`/`HasUnrealizedChildren` 这套仅供 TreeView 使用的重复状态。
- `_tools/FolderBrowserUiRegression`：运行时同步 Windows App SDK 2.6.5，迁移到真实 ListView；83 项断言覆盖 UIA 展开、快速反向操作、展开后立即滚动、过渡中刷新、多分支重建、隐藏选择边界、深层缩进和最终像素绘制，失败时进程返回非零退出码。
- 验证：主工程 Debug/x64 构建 0 错误；`_tools/FolderBrowserRegression` 21 项通过；FolderBrowserUiRegression 83 项通过，并检查快速过渡、立即滚动与多分支重建截图。未执行完整主程序的人工键盘操作验收。

## 2026-11-08 排序增加发行年份升序/降序
- `ViewModel/AppViewModel.cs`：`SortOptions` 在「流派」之后新增 `YearASC` / `YearDESC` 两项（资源键 `SortOrderYearASC` / `SortOrderYearDESC`），音乐库页与文件夹页共用同一列表，无需改视图。
- `Services/LibraryProjectionService.cs`：`SongRow` 增加 `Year` 字段快照（后台比较器仍不读取可变 `Music` 属性）；新增 `CompareYear`——缺年份（`Year<=0`）无论升降序都排在末尾，同年内按专辑 → 光盘 → 音轨 → 标题 → Id/路径收尾，避免 `Array.Sort` 不稳定排序导致同年级曲目每次刷新换位；专辑/艺术家分组视图新增同语义的 `_songByYearAsc` / `_songByYearDesc`。
- `Strings/{zh-CN,en,de,es,ja,ru,tr}/Resources.resw`：补齐 `SortOrderYearASC` / `SortOrderYearDESC` 七语言文案。
- `_tools/SharedStateRegression`：`Music` 桩补 `Year`；新增年份排序断言，覆盖升序、降序、同年专辑内音轨顺序、缺年份置末与分组卡片顺序。
- 兼容性：排序标签参与投影查询键与 `SavePlayState.SortOrder` 持久化；不认识新标签的旧版本启动时会回落到默认排序，不影响存量库。
- 验证：主工程 Debug/x64 构建 0 错误；`_tools/SharedStateRegression` 新增断言全通过；未执行实机 UI 目视验证。

## 2026-11-07 修复目录树收起飞入并补上整批淡入
- `View/Controls/TreeViewExpansionMotion.cs`：重写过渡驱动。收起时把隐式 `Visual.Offset` 动画也挂到了即将被移除的子树行上，这些容器进入容器池后被复用重摆放，残留动画让它们从旧坐标补间，即「收起后行从左上方飞入」（子项越多、视口下方没有同级项时必然复现）。现在在 `TreeViewItem.IsExpanded` 变更回调（早于框架延迟的节点同步与项目增删）识别即将离场的子树行：既不挂新动画，也摘除它们可能残留的动画；存留行照常补间，仍在 180+80ms 后统一摘除。
- 同一文件：补上用户要求的整批淡入。容器内容变更/`Loaded` 时先把视觉透明度置 0 再补间到 1，首帧不会露全亮；窗口由扁平列表的插入事件打开（滚动虚拟化只实现容器、不插入条目，不会误淡入），450ms 后关闭。
- `View/FolderBrowsePage.xaml`、`View/FolderBrowsePage.xaml.cs`、`ViewModel/Pages/FolderViewModel.cs`：`IsExpanded` 绑定改 `OneWay`。根节点重建时框架会把容器复位为折叠，`TwoWay` 会把这个复位当成用户意图写回刚恢复的模型（实测同一节点 6ms 后被打回 `false`），导致选中项容器永不实现、选择无法恢复。用户意图改由 `Expanding`/`Collapsed` 事件经 `ExpandFolder`/`CollapseFolder` 写入 ViewModel；页面在布局循环里从根到选中节点逐层核对容器展开态，补上重建后容器滞后于模型的一轮。
- `_tools/FolderBrowserUiRegression`：收起断言改为「存留行挂补间」「被移除行不带走残留动画」「补间到期摘除」；淡入断言用后一行验证整批淡入 + 回退断言防止「先亮后暗」，首行首帧可能仍是展开前的旧帧（对比展开前该位置亮度仅差 0.6），不计入回退。
- 验证：主工程 Debug/x64 构建 0 错误；FolderBrowserUiRegression 75 项断言全通过。`TreeView.ItemContainerTransitions`、显式 `Translation` 补间等替代方案均实测无效（原生过渡被 TreeView 绕过，布局完成时容器已在最终位置、显式方案测不到位移），故保留隐式动画路线。

## 2026-11-07 文件夹页目录树展开收起过渡
- `View/Controls/TreeViewExpansionMotion.cs`：目录树展开/收起的布局过渡。展开前后给所有行面板的已生成行挂 `Visual.Offset` 隐式动画（180ms），让它们在子行插入/移除时平滑让位或收拢；180+80ms 后统一摘除，避免复用行遗留动画影响滚动。
- **新行不做行级动画**。逐行阶梯淡入已移除：总时长会随行数增长（展开 3 个和 30 个目录观感不一致）。改成「整批同时」的过程中试过四种实现，全部被 TreeView 的容器机制否决：
  1. `Composition` 在 `Expanding`/`LayoutUpdated` 里设 `Visual.Opacity`：行容器首帧由框架绘制，回调拿到的视觉还没接入渲染树，设进去的 0 被忽略 → 先露一帧全亮再暗下去，就是「闪一下」。
  2. XAML `Storyboard` 驱动内容元素 `Opacity`：同样晚一步，且绑定值恢复会覆盖动画。
  3. `TreeView.ItemContainerTransitions` 挂 `EntranceThemeTransition`：入场能生效，但会让树重建时的选择恢复用例超时（`CheckSiblingSelectionAsync`），放弃。
  4. 内容元素默认 `Opacity="0"` + 行 `Loaded` 时按节点状态淡入：绑定求值晚于首帧、容器复用时 `Loaded` 不再触发，最终会让行永久不可见（复现了最严重的回归），已回退。
- 结论：TreeView 的行容器首帧与复用时机都在框架内部，外部无法安全干预。想要真正的逐行入场必须替换 `TreeViewItem` 的容器模板，本轮不做。
- `_tools/FolderBrowserUiRegression`：新增「行出现后不得先亮后暗」「过渡结束后行必须画满」两项像素断言（只统计位置已稳定的帧，避免把父行当成子行）。
- 验证：主工程 Debug/x64 构建通过；FolderBrowserUiRegression 75 项全通过（连续三次一致）。收起方向仍只有剩余行的收拢补间——WinUI 在 `Collapsed` 之前就同步移除子行，同帧设回 `IsExpanded` 也不会恢复容器（实测 `collapsed` 触发、`expanding` 不触发、`ContainerFromItem` 仍为 null）。

## 2026-11-06 移除无效发布配置并补齐随包许可证全文
- `WinUIMusicPlayer.csproj`：删除 `<PublishProfile>win-$(Platform).pubxml</PublishProfile>` 并补充原因注释。仓库 `.gitignore` 忽略 `*.pubxml`、csproj 哈希输入注释亦说明 pubxml 不经命令行使用，主工程发布走 MSIX 单项目打包与 `dotnet publish -o`；该属性只持续产生 NETSDK1198 警告且无实际作用。
- `WinUIMusicPlayer.csproj`：随包分发 `LICENSE`（AGPL-3.0 全文）、`Libraries/FFmpeg/x64/LICENSE.txt`（LGPL-2.1 全文）与 `BUILD_INFO.txt`（源码版本、构建脚本与许可标识），统一 `Link` 到 `Licenses` 并同时设置 `CopyToOutputDirectory` 与 `CopyToPublishDirectory`，与既有 WavPack/DevWinUI 许可项写法一致；未分发含本地绝对路径的 `BUILD.md`。
- 兼容性：新增项仅影响输出/发布包内容，不改变构建行为；`PublishProfile` 移除后仍可通过命令行 `-p:PublishProfile=` 显式指定本地 pubxml。
- 验证：按用户要求未执行构建、回归或 MSIX 打包验证；改动为 csproj 声明级，未触碰源码、Legal 文案与 Player 产物。

## 2026-11-06 移除 ARM64 平台声明并修订日志上报披露
- `WinUIMusicPlayer.csproj`：`<Platforms>` 收窄为 x64，删除 4 个重复的 Debug|ARM64 / Release|ARM64 配置块并补充原因注释；交付链原本只产 x64，ARM64 构建会把 x64 NativeAOT 子进程与缺失的原生 DLL 静默打进包。
- `Legal/legal.en.json`、`Legal/legal.zh-CN.json`、`policy.md`：隐私政策第 3 节改为如实披露 WER 自动诊断报告（异常详情、当日日志、不含堆内存的小型转储、会话 10 份上限、上传由 Windows 错误报告设置决定）、本地转储保留与主动反馈边界；两份应用内协议版本同步至 2026-11-06.1。
- `Services/AgreementAcceptanceStore.cs`：`CurrentVersion` 同步至 2026-11-06.1，保证两个 LegalBundle 的版本校验一致。
- 验证：主工程 Debug/x64 构建通过（0 错误）；两份 Legal JSON 与 csproj XML 解析通过；7 语言资源与源码哈希未改动。未执行 ARM64 / Release / MSIX 打包与实机协议弹窗验证。
- 兼容性：协议版本变更后，存量用户下次启动会重新显示用户协议；历史 ARM64 包不再有对应构建配置，后续仅提供 x64 包。

## 2026-11-05 亚克力默认参数对齐 WinUI
- `Helper/CustomAcrylicSystemBackdrop.cs`：新增 UseSystemDefaults 与 ApplySystemDefaults，按主题应用 WinUI DesktopAcrylicBackdrop 默认参数（浅色 #FCFCFC / TintOpacity 0 / LuminosityOpacity 0.85，深色 #2C2C2C / 0.15 / 0.96）；UpdateProperties 等扩展入口保留。
- `Helper/ThemeStyleHelper.cs`：「亚克力」档改用默认参数并随主题更新；「透明亚克力」保持 0/0.4 不变，切到自定义或回退样式时关闭默认模式，避免后续主题变更覆盖参数。
- 验证：主工程 Debug/x64 构建通过；FontUiRegression 224 项通过；浅色默认值由 WinAppSDK 2.6.5 运行时实测，深色值取自 WinUI 主题资源，未在深色系统实测。

## 2026-11-05 云母默认参数对齐 WinUI
- `Helper/CustomMicaSystemBackdrop.cs`：保留 TintColor/TintOpacity/MicaKind 及 UpdateProperties 扩展入口，默认值改为 WinUI 标准：浅色 #FFF3F3F3（原 #DCFFFFFF）、TintOpacity 0.5（原 1.0）；暗色保持 #FF202020。
- 行为变化：Mica 默认外观恢复 WinUI 标准，比旧版更透明；设置自定义 tint 后控制器不再自动跟随主题，仍由 UpdateUiColor 按 ActualTheme 手动重设。
- 验证：主工程 Debug/x64 构建通过；FontUiRegression 224 项通过（含 Mica 回退、主题切换与重连清理）；未做真实窗口的目视比对。

## 2026-11-04 取消设置页缓存以减少页面保留
- `View/SettingsPage.xaml.cs`：禁用页面缓存，移除缓存返回时重置分区的逻辑；保留各分区按需创建，每次进入只创建常规设置并刷新输出设备。
- `_tools/SettingsNavigationUiRegression`：调整源码断言，覆盖重复进入、导航历史均创建新页面且只加载常规分区；移除不适用于当前无缓存版本的计时说明。
- 验证：按用户要求未执行构建、回归或重新计时；下方 21–23 ms 为此前启用缓存版本的历史结果。

## 2026-11-04 加快设置页进入与重复导航
- `View/SettingsPage.xaml`：六个分区改为按选中项首次加载模板，避免进入常规设置时连带创建音效、歌词、封面等隐藏分区；已访问分区复用控件。
- `View/SettingsPage.xaml.cs`：启用受 Frame 缓存容量约束的页面缓存，重复进入保留常规默认分区及输出设备刷新；分区离开仍触发卸载清理。
- `_tools/SettingsNavigationUiRegression`：使用生产页面及真实 WinUI 导航检查按需创建、分区复用、加载/卸载、导航历史与缓存驱逐；分区内容和输出服务使用替身，字体及 PCM 绑定由既有回归覆盖。
- 性能：本机 Debug、真实设置控件、隔离播放与数据库启动的临时计时中，重复导航并布局由约 170–183 ms 降至 21–23 ms；不代表完整 MSIX 应用端到端耗时。
- 验证：主工程 Debug/x64 构建、31 项设置导航、224 项字体及外观/PCM 回归通过；字体回归工程同步 Windows App SDK 2.6.5，修复既有依赖降级导致的构建失败。

## 2026-11-04 修复歌曲列表双击选错曲目
- `SongListPage`、`MusicGroupDetailControl`、`PlaylistDetailControl`及对应ViewModel：从双击来源行捕获曲目，替换队列前固定播放参数，避免播放选择同步回写后重新播放旧歌；同类菜单后备入口同步固定参数。
- `FavouritePlayListPage`、`MainPage`、`PlayingDetailPage`：双击读取来源行及队列索引，不依赖当前SelectedItem/SelectedIndex，保留按钮独立交互和队列重复条目语义。
- `_tools/ManualLocationUiRegression`：补充同步队列通知导致选中项回写的播放回归用例；按用户要求未构建或运行测试。

## 2026-11-04 推荐批次持久化与临时降权7天过期
- `HomeRecommendationState`、`RecommendationStateRepository`、`MusicDatabaseService.Recommendations.cs`：SQLite保存下一批次、最近三批歌曲ID和原始UTC曝光时间，重启继续换批；曝光7天后失效，过期记录不占名额，固定降权不受影响。
- `HomeViewModel`：只持久化实际展示结果，同批次重算不续期；合并写入并在退出时等待提交，读取失败不覆盖旧状态，确认空曲库后清空曝光。
- `_tools/HomeRecommendationRegression/StatePersistenceRegression.cs`：增加SQLite重连、跨启动去重、过期边界、坏数据和取消用例；按用户要求未构建或运行测试。

## 2026-11-04 修复动效缓存长期保留 Compositor
- `Helper/Animations/Composition.cs`：缓存改用 ConditionalWeakTable 关联 Compositor，允许包含反向引用的不可达缓存对象图回收；保留同一 Compositor 内的缓存复用和并发语义，不改动画键、参数或调用入口。
- `Helper/Animations/Composition.cs`：使用静态工厂和 GetOrAdd 参数重载，避免缓存命中时创建捕获闭包。
- `_tools/FolderBrowserUiRegression/CompositionCacheChecks.cs`：新增真实 Compositor/动画回归，覆盖跨所有者隔离、并发复用、失败重试、动效参数、反向引用回收及热缓存分配。
- 验证：主工程 Debug/x64 构建、真实 WinUI 回归 49 项通过；20 组已释放所有者及缓存值在旧实现下全部存活，修复后全部可回收。复用工厂委托的 10 万次热缓存命中测得托管分配 0 字节，此结果不含调用方创建委托或新动画的成本。

## 2026-11-04 修复快速切回目录后歌曲列表为空
- `Services/LibraryProjectionService.cs`：统一清空歌曲投影和使查询缓存失效，避免缓存命中已清空的集合。
- `ViewModel/Pages/FolderViewModel.cs`：目录切换通过投影服务清空旧歌曲，保留异步加载期间禁止操作旧目录歌曲的行为。
- `_tools/SharedStateRegression`：链接生产目录 ViewModel、索引和投影服务，覆盖快速 A→B→A、等待共享计算时切回、缓存复用及 UI 上下文通知。
- 验证：新增回归在修复前失败、修复后通过；共享状态回归、37 项 WinUI 检查和主工程 Debug/x64 构建通过。WinUI 检查使用隔离数据库和歌曲控件替身，未验证真实曲库播放。

## 2026-11-04 修复目录选择错位并支持拖动分栏
- `View/FolderBrowsePage.xaml.cs`：单选事件读取本次 AddedItems，避免 WinUI 更新 SelectedItem 之前读到上一次选择，修复树高亮与右侧目录/歌曲不一致；目录刷新后在容器布局完成时恢复当前高亮，并在离页时解绑。
- `View/FolderBrowsePage.xaml`、`ViewModel/Pages/FolderViewModel.cs`：加入 GridSplitter，左右列可拖动调整；设置两侧最小宽度，并在会话内保留分栏比例。
- `WinUIMusicPlayer.csproj`、`Strings/*/Resources.resw`：引用与现有 Toolkit 同版本的 Sizers，补齐七语言分隔条提示。
- 验证：主工程 Debug/x64 构建和 37 项 WinUI 检查通过，覆盖原生行选择、刷新高亮、实际分隔条拖动处理/宽度限制/比例保留；真实鼠标命中与捕获受执行桌面限制未验证。

## 2026-11-04 恢复导航返回按钮并修复音乐来源页加载
- `View/MainPage.LibraryNavigation.cs`：撤销文件夹页对外壳返回按钮的隐藏，恢复导航栏常驻显示；目录树仍不需要页内回退按钮。
- `Style/BtnStyle.xaml`：移除本轮 DropDownButton 动效样式新增、但无法解析的 `DefaultDropDownButtonStyle` 引用，保留控件默认模板及上浮/按压动效，修复 AddFolderPage 的 XAML 加载异常。
- `_tools/FolderBrowserUiRegression`：加入生产 AddFolderPage/XAML 的页面加载、默认模板和添加来源菜单展开回归；修复前复现与日志一致的资源缺失异常。
- 验证：21 项 WinUI 检查通过，包含上述页面加载与菜单展开；测试隔离数据库和远程来源子控件。

## 2026-11-04 文件夹页改为固定左右分栏
- `View/FolderBrowsePage.xaml(.cs)`：左侧 TreeView 始终显示，右侧仅展示所选目录的歌曲；移除面包屑、上一级按钮和重复子目录列表，窄窗口仍保留左右布局。
- `ViewModel/Pages/FolderViewModel.cs`、`View/MainPage.LibraryNavigation.cs`：树选择直接切换歌曲，恢复上次目录或默认选中首个根目录；文件夹浏览隐藏外壳返回键，歌曲详情仍可返回。
- `Strings/*/Resources.resw`：七语言空态提示改为从左侧选取目录，统计仅显示歌曲数，删除不再使用的导航文案。
- 验证：18 项真实 WinUI 布局/会话检查、七语言资源匹配和 CRLF 检查通过；宽窄窗口均保留目录树。UI 检查使用示例库与歌曲控件替身。

## 2026-11-04 全局按钮 Fluent 上浮/按压缩放动效
- `Style/BtnStyle.xaml`：SimpleHoverButtonStyle、PlayHoverButtonStyle 的悬停箭头由自绘 Path 改为 FontIcon（&#xE70E;/&#xE768;），三者连同 CircularButtonStyle 补 PointerOverOffset=-1、PointerDownScale=0.85；新增 Button/HyperlinkButton/ToggleButton/DropDownButton 隐式动效样式（BasedOn Default*Style，目标 ContentPresenter/RootGrid）覆盖全项目默认样式按钮，另加 FluentAccentButtonStyle。
- `Style/FloatingCommandStyle.xaml`：FloatingLocateButtonStyle 模板组挂动效（目标 Surface）。
- `View/MainPage.xaml`：播放信息区艺术家/专辑按钮显式挂 DefaultButtonStyle 退出隐式动效（按需求排除，导航为原生 NavigationView 不涉及）。
- `View/SubView/EqualizerDialog.xaml`、`ConvolutionCurveDialog.xaml`：EqIconButtonStyle、CurveIconButtonStyle 补动效。
- 8 处 `AccentButtonStyle` 引用替换为 `FluentAccentButtonStyle`（PlayListPage×2、MusicBrowsePage、FolderBrowsePage、MusicGroupDetailControl、PlaylistDetailControl、AddPlayListDialog、EqualizerDialog）。
- `View/SubView/WebDavSourcesControl.xaml`：2 处 SubtleButtonStyle 按钮内联挂动效（外部样式模板根未知，目标按默认模板 ContentPresenter，未命中则静默无动效）。
- 兼容性：隐式样式仅作用于未显式指定 Style 的按钮；ContentDialog/TeachingTip 等系统模板内按钮不受影响。构建通过；按用户要求未做运行时验证。

## 2026-11-04 独立文件夹浏览与层级导航
- `View/FolderBrowsePage.xaml(.cs)`、`ViewModel/Pages/FolderViewModel.cs`：以按需展开的目录树、面包屑、子目录列表和当前目录歌曲替换 SemanticZoom 封面网格，支持逐级返回、窄窗口浏览及离页保留目录。
- `Model/FolderLocation.cs`、`Services/FolderBrowserIndex.cs`、曲库投影：按来源与完整路径识别目录，区分同名本地目录及 WebDAV 路径大小写，不在浏览时扫描磁盘或服务器。
- `View/MainPage*`、曲库页与设置、`Strings/*/Resources.resw`：新增侧栏独立文件夹入口和七语言文案；旧“启动进入曲库文件夹”设置迁移到独立入口，歌曲操作复用现有 MVVM 控件。
- 验证：Debug/x64 构建、21 项目录逻辑、17 项真实 WinUI 布局/会话检查和共享投影回归通过；UI 检查使用数据库/歌曲控件替身，完整导航与实际播放未验证，详情见 `_tools/FolderBrowserRegression/README.md`。

## 2026-11-04 设置页字体列表按界面语言显示本地化字体名
- `Utils/ToolUtils.cs`：`GetSystemFontsInternal` 改传候选 locale 列表（原始名、去脚本紧凑名、地区限定名、父级名）：DWrite 字体名表按 BCP-47 精确匹配，`zh-Hans-CN`（App 启动同步自 `ApplicationLanguages.Languages`）和 `ja` 等中性形式匹配不到 `zh-CN`/`ja-JP` 条目会整体回退英文；新增 `BuildLocaleCandidates` 生成候选；列表排序改为按 `DisplayName` 当前文化比较（中文名按拼音序归位）。zh 界面恢复「微软雅黑/宋体」，ja 界面恢复「游ゴシック/メイリオ」，es/ru/de/tr/en 无字体译名维持原名。
- 验证：独立探针程序对 Win2D 1.4.0 实测各 locale 形式的显示名（zh-Hans-CN 回退英文、zh-CN/ja-JP 命中），并对全部应用语言端到端跑过候选生成逻辑；未在应用内重新部署验证（用户自行确认修改生效）。

## 2026-11-03 降低Instrumental版本推荐权重
- `Services/Recommendations/RecommendationFeatures.cs`、`HomeRecommendationService.cs`：标题含Instrumental（忽略大小写）的歌曲展示权重乘0.25，作用于各推荐栏目及有界召回，并与既有降权叠加；保留训练偏好和候选不足时的推荐资格。
- `_tools/HomeRecommendationRegression/InstrumentalRegression.cs`：补充大小写、来源召回、随机回退、常听、探索、训练保留及纯伴奏曲库用例；按用户要求未构建或运行测试。

## 2026-11-03 最近常听加入近期展示降权
- `Services/Recommendations/HomeRecommendationService.cs`：最近常听复用最近三批0.15/0.35/0.6曝光降权，同录音版本共享；保留有效收听基础评分、收藏/歌单不额外降权和小曲库复用资格。
- `_tools/HomeRecommendationRegression/BatchVariationRegression.cs`：补充常听连续换批、相同输入可复现、单首常听保留和同录音版本降权用例；按用户要求未构建或运行测试。

## 2026-11-03 修复换一批推荐高度重复
- `Services/Recommendations/HomeRecommendationService.cs`：批次随机值参与相近分数选择；最近三批曝光按0.15/0.35/0.6衰减展示分，同录音版本共享衰减；不足时保留复用资格，常听与偏好训练不降权。
- `ViewModel/Pages/HomeViewModel.cs`：传递已发布批次快照，后台重算沿用同一批次的曝光输入，失败或取消不消耗曝光历史。
- `_tools/HomeRecommendationRegression/BatchVariationRegression.cs`：新增不同来源分数的连续批次重合率、可复现性、小曲库、同录音版本和常听隔离回归；最终改动按用户要求未继续构建或运行验证。

## 2026-11-03 频谱不透明开关
- `ViewModel/Controls/SpectrogramViewModel.cs`、`View/Controls/SpectrogramControl.xaml`、`Strings/*/Resources.resw`：低响度透明仍默认启用，ToggleButton 改为未选中=透明、选中=不透明，并同步七语言提示。
- `View/Controls/MusicDetailControl.xaml(.cs)`：四个歌曲操作移出标题滚动区，固定为左栏底栏；紧凑/高 DPI 等效尺寸下长标题只挤压可滚动内容，不再裁剪按钮，操作栏继续参与协调进入动画。
- `_tools/HomeUiRegression`：覆盖开关反向绑定及 760×420 长标题布局中最右侧按钮和固定底栏的几何可见性。

## 2026-11-03 频谱透明默认启用与可见缩放提示
- `ViewModel/Controls/SpectrogramViewModel.cs`、`View/Controls/SpectrogramControl.xaml`：低响度透明模式改为默认启用，ToggleButton 点击后关闭；技术信息下方直接显示滚轮时间缩放、Shift+滚轮频率缩放和拖动平移说明。
- `Strings/*/Resources.resw`、`_tools/HomeUiRegression`：补齐七语言可见提示，覆盖默认启用、反向关闭及提示文本回归；DPI/长标题左侧按钮布局按需求暂未修改。

## 2026-11-03 频谱二维缩放与低响度透明模式
- `View/Controls/SpectrogramControl.xaml(.cs)`：频谱右缘与上方按钮组对齐；滚轮缩放时间轴、Shift+滚轮缩放频率轴，拖动支持二维平移，频率刻度和悬停读数随视口更新；新增低响度透明切换，-120 dBFS 及以下全透明、至 0 dBFS 线性恢复不透明。
- `ViewModel/Controls/SpectrogramViewModel.cs`、`Strings/*/Resources.resw`：增加独立纵向视口、透明度状态及七语言交互提示，重置同时恢复两个坐标轴。
- `_tools/HomeUiRegression`：新增右缘几何、纵向锚点/平移/重置、透明度像素和真实 ToggleButton 双向绑定回归。

## 2026-11-03 取消跨流派栏的未听硬限制
- `Services/Recommendations/HomeRecommendationService.cs`：换个流派听听允许已听歌曲，已听权重乘0.5，并与收藏/歌单的0.1系数叠加；常听不降权。
- `_tools/HomeRecommendationRegression`、`_tools/HomeUiRegression`：新增全曲库已听、播放次数与历史不同步、未听优先及第三栏真实可见性回归；完整232首快照3个批次的第三栏由0首恢复至20首。
- `docs/RecommendationAlgorithmResearch.md`、`docs/HomeRecommendationsPlan.md`：补记此次漏测的完整快照场景与最新栏目/留出结果。

## 2026-11-03 TF-IDF与音频近邻推荐、收藏软降权
- `ContentKnnProfile`、`NeighborScoring`、`AudioNeighborProfile`：艺术家/流派TF-IDF与声学余弦item-kNN替换原元数据权重和8中心聚类，共用64种子/5近邻的有界加权求和。
- `HomeRecommendationService`、`RecommendationRankFusion`：来源内召回后等权RRF融合，缺失来源不进入零分均值；收藏/歌单及同名副本保留资格并乘0.1，常听与训练偏好不降权。
- `_tools/HomeRecommendationRegression`、`AudioAnalysisRegression`、`HomeUiRegression`：新增手算向量、融合、软降权及真实SQLite/WinUI回归，保留旧版基线和可复现留出评估工具。
- `docs/RecommendationAlgorithmResearch.md`：新增开源调研、参数、失败候选、分组/时间留出结果和局限；小样本改善不等同在线效果，时间留出新曲仍未召回。

## 2026-11-03 修复最近常听与跨流派推荐回退
- `Services/Recommendations/HomeRecommendationService.cs`：最近常听允许收藏/歌单歌曲并按有效收听排序；恢复独立的跨流派探索候选与配额，主推荐继续排除已收录歌曲及同名副本。
- `ViewModel/Pages/HomeViewModel.cs`、`View/HomePage.xaml`：仅有常听时仍展示首页，隐藏空主推荐，保留共享播放命令。
- `_tools/HomeRecommendationRegression`、`_tools/HomeUiRegression`：修正旧回归的栏目预期，增加收藏回听、探索配额、去重及真实WinUI绑定检查。
- `docs/HomeRecommendationsPlan.md`：列明实际向量、输入参数、固定权重和质量验证局限，补充implicit/LightFM/SAR及内容近邻方案调研。

## 2026-11-02 推荐排除收藏、歌单及同名副本
- `HomeRecommendationService`：最爱和播放列表继续作为偏好样本，轮播、侧卡、主推荐、探索与常听统一排除已收录歌曲及同名副本（去首尾空白、忽略大小写，不依赖歌手、路径或专辑）。
- `HomeRecommendationService`：排除发生在候选池截断前，栏目配额按可推荐候选计算；没有新候选时不回填已收录歌曲，其余候选保留风格相关性、歌手/专辑多样性与批次随机扰动。
- `HomeViewModel`、`HomePage`、全部语言资源：区分“暂无新的推荐”和“来源不可用”，代码取词使用独立资源键。
- 按用户要求未继续运行构建、测试或额外验证；此前融合版本的验证数据在 `docs/HomeRecommendationsPlan.md` 中保留并标注。

## 2026-11-02 修复频谱 MP3 尾标签兼容与详情退出保留
- `External/AudioAnalysisWorker/SpectrogramDecoder.cs`、`Player/AudioAnalysisWorker.exe`：对解码无效包进行有界恢复并正确排空，兼容被 MP3 demuxer 当作音频包的 Lyrics3 尾标签；保留有效音频结果，I/O 与其他解码错误仍报告失败，已重新发布 worker。
- `View/Controls/MusicDetailControl.xaml(.cs)`、`SpectrogramControl.xaml(.cs)`：退出/替换上下文时停止全部嵌套 x:Bind 监听，显式清空频谱子上下文和原生按钮命令；卸载释放图形资源，重新加载恢复命令绑定。
- `View/Controls/SpectrogramControl.xaml.cs`：色阶高端改为红色，拉开中高强度色差；高对比度模式继续使用灰阶。
- `_tools/SpectrogramRegression`、`_tools/HomeUiRegression`：增加合成 Lyrics3 尾标签回归及真实列表标题入口的内存探针；RIVER.mp3 在三种 FFT 分辨率下通过。18 次详情进出后，原先保留的 18 个频谱 VM 降为 0，控件/Canvas/位图弱引用均回收；结果缓存按既定上限保留，采样 GC/Trim 仅用于探针。

## 2026-11-02 以最爱和用户歌单重建风格推荐
- `RecommendationEvidence`、`HomeViewModel`、`MusicDatabaseService*`：最爱与用户歌单去重成员共用明确正向偏好，持久化后通知；刷新/重进首页应用，保持当前卡片与播放队列稳定。
- `AudioPreferenceScorer`、`AudioTasteProfile`：三遍流式校准后从最多64个正向样本拟合最多8个兴趣中心，避免不同喜欢风格互相冲淡，沿用已有音频特征缓存。
- `HomeRecommendationService`：元数据、音频与社区两级融合；相关性优先约束歌手/专辑多样性，移除同流派累计大额扣分和主推荐固定随机插入，探索优先未听的相近风格。
- `CommunitySeedQuery`、`LastFmRecommendationService`：从有效收听/最爱/歌单选8位不同歌手并拆分合唱，保留16次请求上界；偏好变化清除旧缓存，拒绝在途旧偏好结果，增加无敏感信息的刷新日志。
- `_tools/HomeRecommendationRegression`、`AudioAnalysisRegression`、`LastFmRecommendationRegression`、`HomeUiRegression`：覆盖偏好类型、多兴趣、歌单去重与增删、缺失/异常信号、并发失效及退出解绑；对照场景、结果和限制见 `docs/HomeRecommendationsPlan.md`。

## 2026-11-02 歌曲详情声谱图
- `View/Controls/MusicDetailControl.xaml(.cs)`、`SpectrogramControl.xaml(.cs)`：新增频谱页签，Win2D 按需绘制整曲声谱、刻度和强度色阶，Composition 跟随共享播放状态移动游标；支持缩放、平移、悬停读数、双击跳转及声道/分辨率/强度设置，不提供图片导出。
- `ViewModel/Controls/SpectrogramViewModel.cs`、详情宿主与编辑工厂：按页签可见性启动/取消，状态和命令留在 ViewModel；详情对象与播放对象分离，关闭排空实际任务并拒绝迟到结果。
- `Services/SpectrogramService.cs`、`Services/AudioAnalysis/SpectrogramWorkerClient.cs`：原采样率只读分析，完整远程缓存租约、文件版本校验和最多 16 MiB 结果缓存，取消后等待子进程真实退出再释放输入。
- `External/AudioAnalysisWorker`、`Services/AudioAnalysis/Core/Spectrogram*.cs`、`Player/AudioAnalysisWorker.exe`：同一 exe 新增独立 `--spectrogram` 模式，逐窗 Hann STFT 与时间列功率平均，左右声道在频域合并，保留原推荐分析协议；已重新发布 worker。
- `Strings/*/Resources.resw`、`_tools/SpectrogramRegression`、`_tools/HomeUiRegression`：七种语言本地化；覆盖原生高频/反相/静音、旧协议、缓存、取消及真实 WinUI 绑定、绘图与生命周期回归。
- 验证：主项目 Debug x64、原生及频谱 UI 专项通过；额外首页整套 UI 回归在预览翻页检查失败，未包含本次改动的 HEAD 基线同样复现。音频设备输出、跨屏 DPI 与系统高对比度切换未实测。

## 2026-11-02 修复专辑曲目表头裁切与列错位
- `View/Controls/AlbumDetailControl.xaml`：表头移入曲目列表共用滚动视口，统一表头与行的列宽及内边距，清除行容器默认偏移；编号和时长列加宽，所有表头支持本地化长文本换行。
- `_tools/HomeUiRegression`：新增真实 WinUI 曲目布局回归（`--album-track-layout`），覆盖七种语言、浅/深色、640/900/1200 DIP、单曲/长列表/空列表与滚动到底。

## 2026-11-02 专辑属性窗口现代化重设计
- `View/Controls/AlbumDetailControl.xaml(.cs)`（新增）：专辑属性布局：280px 封面 hero（紧凑 240/堆叠 112，断点同歌曲窗口 810/540/760）、「专辑信息/曲目」双页签（专辑名/专辑艺术家/流派/年份 + 只读曲目列表，多艺术家逐曲可见）、底部写入文件/保存到数据库、InfoBar 错误反馈；确认弹窗改用 `ConfirmFlyout.Text`，修复原 `SaveConfirm` 键早已缺失导致的空白确认文本。
- `View/SubView/AlbumDetailWindow.xaml(.cs)`：窗口薄壳化（标题栏+忙碌环+Esc 关窗，默认 900×675，最小 640×560），编辑会话改由工厂创建；删除窗口内封面会话、文件选择器与保存流程。
- `ViewModel/Controls/AlbumDetailsViewModel.cs`（新增）：专辑级编辑会话：草稿只在保存成功后发布到全部曲目（取消不再污染内存）、只写用户改动的字段、封面仅在更换后重嵌（此前每次保存都重写全部曲目封面）、远程专辑字段只读且两个保存入口真实禁用、单曲占用不中断其余曲目并保留窗口重试。
- `Services/MusicDatabaseService.Album.cs`、`Services/AlbumTagEdit.cs`（新增）：专辑标签批量写入（`AudioFileWriteGate` + 独占探测 + 全量可选标签回读入库）与仅数据库保存（可选标签只更新已读取曲目，未读旧条目保持懒读）；写入批次开始后跑完，关窗由退出屏障排空。
- `Services/IMusicDetailsEditorFactory.cs`、`Services/MusicDetailsEditorFactory.cs`：新增 `CreateAlbum` 复用编辑宿主的封面/选择器边界。
- `Services/WindowArtworkSession.cs`：删除（最后一个消费者迁移到编辑宿主路径）。
- `Style/BtnStyle.xaml`、`View/Controls/MusicDetailControl.xaml`：`PrimarySaveStyle` 收编到应用级字典，两个详情控件共用。
- `Strings/*/Resources.resw`：新增 `AlbumDetailsInfoTab`、`AlbumDetailsTracksTab`、`AlbumDetailsWriteFailed`，删除 `AlbumDetailWindow.Title` 等 8 个孤儿键。
- `_tools/HomeUiRegression`：删除封面会话专项检查，新增专辑会话回归（草稿隔离、变更字段传播、可选标签懒读门槛、部分失败重试、关闭排空）。
- 行为变化：保存只写改动字段（此前无条件重写全部曲目的专辑名/年份/封面）；远程专辑保存不再静默无效；部分文件失败保留窗口可重试（此前报错后直接关窗）。

## 2026-11-02 详情布局阈值 810/540，属性窗口 900×675
- `View/Controls/MusicDetailControl.xaml.cs`：紧凑/堆叠宽度断点 900→810，矮窗口高度断点 640→540（极窄堆叠 760 不变）。
- `View/SubView/MusicDetailsWindow.xaml.cs`：默认窗口尺寸 960×720→900×675，低于主窗口最小尺寸且保持完整布局。

## 2026-11-02 降低详情布局紧凑阈值
- `View/Controls/MusicDetailControl.xaml.cs`：紧凑/堆叠的宽度断点 960→900（同步保持堆叠⊆紧凑），默认 960×720 属性窗口（控件约 944 宽）不再进入紧凑模式；高度 640 与极窄 760 断点不变。

## 2026-11-02 属性窗口按窗口形态微调详情布局
- `View/Controls/MusicDetailControl.xaml.cs`：新增 `ShowHeader` 属性，供独立窗口关闭内建标题行。
- `View/SubView/MusicDetailsWindow.xaml(.cs)`：标题“歌曲属性”回到应用标题栏（维持原 16px Caption 字号）并旁挂忙碌指示环；默认尺寸收敛为主窗口最小尺寸 960×720，内容与标题栏间距收紧为控件自身内边距。

## 2026-11-02 属性窗口复用页内详情布局统一 UI
- `View/SubView/MusicDetailsWindow.xaml(.cs)`：内容改为宿主 `MusicDetailControl`，标签/歌词/文件页签、封面菜单、播放收藏入队和底部保存按钮与页内详情层完全一致；标签/歌词/封面/保存全部走 `IMusicDetailsEditorFactory` + `MusicDetailsViewModel`，删除窗口内重复的编辑器装配、封面会话、选择器与保存流程。默认尺寸 1000×760（≥960 触发完整并排布局），最小 640×560，支持 Esc 关窗；保存完成或曲目移出曲库时自动关窗。

## 2026-11-02 修复阴影属性更新中断呼吸动画
- `Controls/CompositionShadow.cs`：按变更属性更新合成阴影，颜色、偏移和透明度变化不再中断呼吸动画，也不覆盖调用方设置的其他原生值。
- `_tools/LocalControlsUiRegression/Program.cs`：增加呼吸中属性更新、异步取色和原生值保留回归；嵌套卸载测试分别等待内外层的 Unloaded，不修改生产卸载逻辑。

## 2026-11-02 完整移植 DevWinUI 滚动与阴影控件并移除包依赖
- `Controls/AutoScrollView.cs`、`RedirectVisualView.cs`、`CompositionShadow*.cs`、`Themes/Generic.xaml`：从 DevWinUI 10.8.0 完整移植两个控件及必要辅助实现，保留滚动、字形阴影、圆角/圆形裁剪、呼吸动画和图像边缘取色；补齐卸载/重载、换模板及迟到异步结果清理。
- `View/*`、`DesktopLyrics/TextBlockLyricsRenderer.cs`、`App.xaml`、`WinUIMusicPlayer.csproj`：改用本地控件并移除 DevWinUI 包与无用命名空间，保持已有绑定、悬停交互和页面布局。
- `Libraries/DevWinUI`、`README*`：记录固定来源、完整 API 与本地调整，保留并随输出分发 MIT 许可。
- `_tools/LocalControlsUiRegression`、`HomeUiRegression`、`ManualLocationUiRegression`：增加真实合成控件回归，移除回归工程中的 DevWinUI 包和同名适配器。
- 验证：主项目构建、38 项控件 UI 回归、19 项实际列表行集成通过；首页全量预览收起断言及导航夹具缺少适配器在 HEAD 基线同样失败，详见 `Libraries/DevWinUI/README.md`。

## 2026-11-02 修复 Windows 10 云母样式变透明
- `ThemeStyleHelper`、`SolidColorSystemBackdrop`：云母不受支持时改为跟随窗口明暗主题的不透明底色，保留已保存的云母选择；样式切换和关闭时释放画刷并解绑主题事件。
- `_tools/FontUiRegression`：使用真实 WinUI 窗口和合成画刷覆盖不支持云母、主题切换、透明样式切换、重连及关闭清理；Windows 10 实机显示待验收。

## 2026-11-02 组件级布局诊断、分析设置及统一缓存
- `UiLayoutDiagnostics`、`App`、页面/轮播控件：布局异常记录当前页面、组件类型与名称、父级路径、最近256条尺寸/测量记录及有界可视树；后台落盘，限流并保留20份；开启原生布局追踪供调试器和转储分析。
- `FeaturedCarousel`、`HomeHeroCard`、`HomeCarouselTile`：按父级测量约束更新响应式布局，跳过重复尺寸计算，固定拼贴列宽，移除 SizeChanged 中反写标题布局的反馈路径；原报告的偶发异常尚未复现。
- `AudioAnalysisSettingsControl`、`GeneralSettingsControl`、全部语言资源：分析开关移至通用→高级，说明音色/节奏特征如何改善推荐，展开后显示输入范围、资源策略与实时进度。
- `AnalysisRepository`、`LoudnessScanner`、设置 IPC：特征缓存和响度缓存统一到设置→关于的缓存根目录下 `Analysis/Features.db`、`Analysis/Loudness`；旧主库特征按需迁移，开关与曲库保留；更换根目录按需重建，旧目录文件保留。
- `CacheSizeCalculator`：缓存总量包含分析子目录；`AudioAnalysisWorker.csproj` 使用项目图标；重新发布两个独立程序。`PlayerIpcService` 启动失败输出完整异常栈。
- 验证、路径与限制见 `docs/HomeRecommendationsPlan.md`；原生追踪输出到调试器/转储，组件日志标记近期变化候选，不自动认定根因。

## 2026-11-02 校准 DSP 后台分析、推荐去重与 Last.fm 增强
- `Services/AudioAnalysis`、`External/AudioAnalysisWorker`、`Player/AudioAnalysisWorker.exe`：独立校准 DSP 默认路线，FIR/FFT/频谱 SIMD、固定缓冲；仅分析本地和完整有效 WebDAV 缓存，有界队列、10% CPU 占空比、取消等待及空闲/批次结束退出。
- `RemoteAudioCache`、`MusicDatabaseService.Analysis`：完整缓存只读租约、文件版本校验及原始特征持久化；缓存 LRU 时间戳不触发重新分析。
- `HomeRecommendationService`、`HomeViewModel`、`HomePage`：轮播、侧卡和三栏共享去重，各自独立集合与播放队列，融合校准音频及社区相似信号；小曲库减少展示项。
- `LastFmService.Recommendations`、`LastFmRecommendationService`：后台有界相似艺术家/歌曲缓存，复用身份取消和网络请求槽；断开或关闭后立即排除社区信号，首页不等待网络。
- `AudioAnalysisSettingsControl`、`AnalysisSettingsViewModel`、全部语言资源：可展开分析开关及已完成/已发现/排队/失败和当前曲目进度，合并 UI 通知并解绑订阅。
- 兼容性：分析开关新增缺省开启，存量安装首次升级同样启用，可在通用设置关闭；不修改 AudioPlayer 播放实现或 IPC。通用独立实现。
- 验证与资源边界见 `docs/HomeRecommendationsPlan.md`；完整 Last.fm 测试的2050条持久提交等待预算调整为60秒，原始提交在当前磁盘同样超过原15秒预算。

## 2026-11-02 修复许可恢复、试用到期及来源命令回归
- `AppViewModel.OutputPreferences`、`MusicDatabaseService`：启动恢复直接写入共享偏好，受限时拒绝修改 DSD、5.1、Atmos 的开启和关闭值；许可覆盖仅用于 IPC，不写回已保存偏好。
- `LicenseService`：按已知期限在本地结束试用，查询失败和迟到的过期缓存不能延长试用；已确认完整版在查询失败时继续保留。
- `SettingsSnapshotFactory.Audio`、`_tools/LicenseRegression`：直接验证生产 ViewModel、快照捕获和文件保存，覆盖全部开关组合、异步许可查询、受限保存与购买恢复，以及到期边界和缓存时序。
- `_tools/MusicMetadataRegression`、`HomeUiRegression`、`WebDavTreeUiRegression`：补齐 `OpenSourceCommand` 适配器，新增来源按钮绑定与复用回归。
- `WinUIMusicPlayer.csproj`：默认文件扫描排除回归工程与产物，避免运行 UI 回归后其资源混入主包造成冲突。
- 兼容性：保留磁盘上仍存在的偏好；旧版本已经覆盖写盘的值无法自动还原。

## 2026-11-01 Store 状态未知时保留购买入口，许可卡片移至音频可视化下方
- `Services/LicenseService.cs`：`CanPurchase` 改为除已购完整版外均为 true——查询失败（StoreUnavailable）时发起购买会顺带强制刷新许可，账户已有许可或购买成功即恢复完整版；通用设置/DSP 横幅购买按钮随同恢复显示。
- `View/SubView/Settings/AboutSettingsControl.xaml`：许可状态卡片移至音频可视化卡片下方。
- `ViewModel/AppViewModel.License.cs`：购买入口注释同步。
- `_tools/LicenseRegression`：Store 不可用断言改为受限且可购买。

## 2026-11-01 许可判定改为按包身份查询，自建包继承已购许可
- `Services/LicenseService.cs`：初始判定不再按包签名类型短路——仓库 manifest 即 Store 发布者，所有自建包与商店版同 PFN，许可随账户判定；旁加载包一律查询商店，查询失败仍 fail-closed 受限。已购机器上安装的开发者签名包启动即完整版，不再需要点击购买触发刷新。
- `_tools/LicenseRegression`：开发者签名包断言改为"忽略文件并查询商店"；新增旁加载包继承已购许可的断言。
- `docs/LicensePolicy.md`：补充许可按 PFN+账户判定、与签名渠道无关的说明。

## 2026-11-01 license.debug 作为未签名自建包的完整版入口
- `Services/LicenseService.cs`：许可覆盖文件在 Release 下仅对未签名包（`Add-AppxPackage -Register` 布局）生效，作为开发者自用后门；DEBUG 行为不变（任意包可模拟 full/trial/expired）；开发者/企业签名与 Store 签名包均不读取该文件；新增内部 `LicenseOverrideReader` 测试注入点避免回归依赖真实文档目录。
- `_tools/LicenseRegression`：新增未签名包文件解锁、开发者签名与 Store 签名包忽略文件的断言，`PackageSignatureKind` 桩补 `None`。
- `docs/LicensePolicy.md`：补充覆盖文件适用范围说明。

## 2026-11-01 关于页许可卡片常显并展示当前许可状态
- `View/SubView/Settings/AboutSettingsControl.xaml`：许可卡片任何许可状态下常显，标题改用 `LicenseStatusHeader`，购买按钮仅在试用/许可非活跃时出现。
- `ViewModel/AppViewModel.License.cs`：`LicenseDescription` 覆盖全部四种许可状态（完整版/试用剩余天数/许可非活跃/无法确认许可）。
- `View/SubView/Settings/GeneralSettingsControl.xaml`、`DspSettingsControl.xaml`：购买按钮统一按可购买状态显隐，Store 状态未知时隐藏，避免可见但不可用。
- `ViewModel/Controls/DspSettingsViewModel.cs`：新增 `PurchaseVisible`（受限且可购买），许可迁移不改变 `LicenseRestricted` 时独立通知按钮可见性。
- `Services/LicenseService.cs`：`CanPurchase` 收回为仅试用/许可非活跃（Store 状态未知时商店购买无法完成）。
- `Strings/*/Resources.resw`：新增 `LicenseStatusHeader`、`LicenseFull`、`LicenseUnavailable` 七语言资源。

## 2026-11-01 非 Store 渠道与许可查询失败改为受限（fail-closed）
- `Services/LicenseService.cs`：`StoreUnavailable`（非 Store 渠道、首次查询失败）纳入 `IsRestricted`，与许可非活跃共用 `LicensePolicy` 清单；`CanPurchase` 保持仅试用/许可非活跃（Store 状态未知时购买无法完成，不提供购买入口）；日志与注释同步 fail-closed 语义。
- `_tools/LicenseRegression`：首次查询失败与非 Store 包断言翻转为受限且不可购买，并补充受限时高级输出门控生效的断言。
- `README.md`、`README.en.md`、`docs/LicensePolicy.md`：移除"非 Store 渠道不受限"描述，改为同样按未授权处理。
- 兼容性：非 Store 渠道（含源码自构建）存量用户将开始受限，完整版功能需 Microsoft Store 版本；DEBUG 构建可用 `Documents\OriginalSoundPlayer\license.debug` 本地覆盖。

## 2026-11-01 列表来源图标改为打开位置操作
- `MusicListRowControl`、`Music`、`MusicCommands`：来源图标改为按钮，仅本地曲目可用（`CanEditFile` 置灰，远程曲目不打开任何内容），点击在资源管理器定位文件，缺失时 InfoBar 提示。
- `BindUtils`：删除动作文案函数，提示与无障碍名称直接复用 `FlyoutOpenLocationItem` 资源。
- `ToolUtils`：`OpenFileInExplorer` 返回是否成功，文件缺失记录日志；右键菜单"打开文件位置"对远程曲目置灰。
- 右键菜单"打开文件位置"收敛到同一入口：`SongListViewModel`、`FavouritePlayListViewModel`、`MusicGroupDetailViewModel`、`PlaylistDetailViewModel` 删除各自的 `Process.Start` 拷贝改为转发统一命令。
- `Strings/*/Resources.resw`：新增 `OpenLocationFileMissing` 七语言资源。

## 2026-11-01 精简设置页 5.1 与 Atmos 说明
- `Strings/*/Resources.resw`：缩短七种语言的 5.1 与 Atmos 描述，保留输出行为、格式限制和音量提示。

## 2026-11-01 设置页 5.1 与 Atmos 文案调整
- `Strings/*/Resources.resw`：移除常规页 5.1 和 Atmos 项标题中的实验性标注，保留功能说明。

## 2026-10-31 修复高 DPI 缩放循环与三项 P2 问题
- FeaturedCarousel：16:9 行高和主列分配改用父级测量宽度，避免将 DPI 舍入的 ActualWidth 反写布局及图片固有尺寸干扰主列；修复边框缩放 LayoutCycleException、画面停滞与缺图后进入动画中止。
- MainPage.LibraryNavigation：跨链导航先关闭页内歌曲详情、取消待显示请求和旧返回回调，再由目标页更新返回状态，覆盖主 Frame 已在曲库的情况。
- WindowArtworkSession：原始封面字节读取移到后台，BitmapImage 创建和发布留在 UI；关闭取消请求，等待真实读取结束并阻止迟到结果发布。
- PlaybackSelectionTracker：合并连续条目变化的选择匹配，播放变化仍立即同步；离树解绑、排队复查读取最新状态，不增加自动滚动。
- 验证：独立 WinUI/lvt 夹具补齐生产 PMV2 DPI 清单与运行时设置；失败基线、原生回归、构建、分配测量范围和独立审查见 _tools/HomeUiRegression/UniversalDetailsReport.md 最新记录。

## 2026-10-31 首页主轮播与右侧拼贴统一 16:9
- FeaturedCarousel：主图与右侧上大、下两小的卡片均改为 16:9，把行列间距计入分配并保持整组等高；兼容右侧 0–3 张卡片，沿用 Star 测量与原有箭头外伸空间。
- HomeHeroCard、HomeCarouselTile：保留封面居中填充裁切，按实际高度收紧小卡标题与主图说明，避免横向卡片中的文字溢出。
- 验证：主项目 x64 Debug 构建 0 错误；后台整体专项 405 项、四图必加载的补强矩阵 288 项通过，三轮诊断 GC 与前台违规 0；独立子代理审查了今天 6 个提交与本轮改动，发现的 3 项既有提交问题及证据范围见 _tools/HomeUiRegression/UniversalDetailsReport.md 最新记录。

## 2026-10-31 修复悬浮退出明暗脉冲与禁用定位按钮穿透
- HomeSongPreview：移除退出时作用于整个实心面板的 Opacity 动画；封面保持不透明地沿原位移/缩放收回，正文仍由裁切收起，保留 200ms 时长、展开外观和阴影，完成后再隐藏。
- FloatingCommandStyle 与歌曲、最爱、分组详情、歌单详情及两个队列入口：为定位按钮增加独立透明命中面，按钮禁用时阻止指针命中下层列表；保留禁用语义、44px 尺寸、16px 边距与原样式。
- 验证：新增真实合成帧像素失败/通过对照，后台首页/lvt 165 项、列表/lvt 159 项通过，前台违规 0；主项目 x64 Debug 构建 0 错误。证据和限制见 _tools/HomeUiRegression/UniversalDetailsReport.md 最新补充。

## 2026-10-31 修复封面重载与详情切换闪烁
- MusicCoverControl：忽略控件重新 Loaded 后迟到的旧 Unloaded 清理，避免缩略图和圆角同时消失；真正离树仍清理图片、订阅和合成资源。
- CoverLoadQueue：取消继续按取消传播；缩略图写入独立临时文件，完整关闭后再替换缓存，取消或发布失败不留下半截成品、不破坏旧缓存。
- HomeSongPreview、HomePage：退出后保持透明再等待下次展开初始化，移除末帧全尺寸复位；滚动与横向翻页使用原有退出动画。
- MusicDetailsPresenter、ConnectedAnimationScope：进入与返回先等待目标布局经过两次渲染回调，再在同一 UI 回调启动封面和标题连接动画并交接内容；来源保留启用状态，仅阻止交互，避免整树 Disabled/Normal 样式闪烁，快速取消与离页移除渲染等待。
- MusicDetailControl：标签 TextBox 加载中使用只读保护草稿，保持启用样式；远程歌曲仍只读，正常加载后恢复编辑。
- 验证：主项目 x64 Debug 构建 0 错误；后台原生/lvt 专项 163 项及三轮诊断 GC 通过，前台违规 0；详情见 _tools/HomeUiRegression/UniversalDetailsReport.md 本轮追加记录。

## 2026-10-31 页内通用歌曲详情、双向连接动画与轮播裁切修复
- MusicDetailControl、MusicDetailsPanel、MusicDetailsPresenter 与主页面：复用首页属性布局，在当前页面内部临时显示详情；不替换 MainFrame.Content，不导航、不重建来源页或列表，关闭释放详情会话；跨页面缓存策略保持禁用。
- MusicListRowControl 与列表入口：歌曲名改为按钮，封面和标题均支持进入 Gravity、返回 Direct 连接动画；返回保留原列表实例、滚动位置与选择，不叠加 Frame 过渡，也不额外抑制普通导航动画。
- MusicCommands、MusicBrowseViewModel：详情播放保留来源队列，队列入口转发重复条目标识；未完成读取可以取消，已接受写入由退出屏障等待真实完成。
- PlaybackSelectionTracker：播放、切歌、待播恢复和集合更新时同步当前歌曲选择；不自动滚动或聚焦，手动定位保持独立，卸载解绑订阅。
- MusicDetailControl、MusicDetailsWindow、ConvolutionCurveDialog、AboutSettingsControl：11 处 Compact NumberBox 改为 Inline，适当加宽偏移与缓存上限输入，保持数值规则及 MVVM 绑定。
- FeaturedCarousel、HomePage：预留溢出绘制空间并把箭头放在独立覆盖层，保持封面尺寸、位置、圆角和箭头原有向外 10 DIP 的外观；在受裁切边界内仍可完整显示和命中，未把按钮移入封面。
- 验证：主项目与后台原生/lvt、SQLite、GC 的结果及范围见 _tools/HomeUiRegression/UniversalDetailsReport.md；没有操作用户前台窗口。

## 2026-10-31 禁用缓存后恢复曲库浏览位置
- State/BrowseState、BrowsePagePosition：新增会话内纯值快照，按五个页签分别保存条目标识、视口偏移和 SemanticZoom 状态，不持有页面、集合或数据项。
- BrowsePositionKeeper 与歌曲/最爱/专辑/艺术家/文件夹页：页面重建后恢复列表、分组网格、缩略索引及当前分组详情列表；保留原有详情进入状态和全部缓存禁用策略。
- ListViewCentering：手动定位优先取消同一列表的恢复，用户滚动、按键或主动 SemanticZoom 切换也会终止旧恢复；不同查询/分组隔离快照，数据重排按标识恢复，缺失条目回退到有效位置。
- 验证：主项目 x64 Debug 构建 0 错误；后台原生/lvt 回归通过，66 个离页实例全部回收、前台违规 0；范围与数据见 _tools/ManualLocationUiRegression/BrowsePositionReport.md。

## 2026-10-31 修复点击后圆角丢失并试用禁用导航缓存
- MusicCoverControl：圆角裁切移到私有内容层，避免官方连接动画清除根 Visual.Clip 后封面永久变方；保留进入和返回动画。
- MainWindow.xaml、MainPage.xaml、MusicBrowsePage.xaml：全部四个 Frame 显式设置 CacheSize=0；曲库、歌曲、收藏、专辑、艺术家和文件夹页改为 NavigationCacheMode.Disabled，主壳与播放详情也显式 Disabled。
- 本轮页面返回会重建，ViewModel 中的页签、排序、筛选状态保留，纯视图滚动位置回到顶部；播放详情仍由 DI 单例持有，不将导航缓存禁用等同于销毁单例。
- 验证：点击中间两首歌往返后圆角保留，54 项首页/lvt 检查、105 项列表导航检查及完整首页回归通过；独立无 UIA 回收实验确认离页页面可回收，但短场景 Private Bytes 未下降。详细数据与限制见 _tools/ManualLocationUiRegression/NavigationCacheReport.md。

## 2026-10-31 首页动画、悬浮定位与第二批离页清理
- `FloatingCommandStyle.xaml` 与列表/详情/播放队列：定位按钮改为列表右下角 44px 自定义圆形悬浮按钮，保留原命令、手动居中和无障碍名称。
- `MusicCoverControl`、`StoreCarouselImageMotion`：缺图占位与正常封面共用进入动画，明暗主题使用实心占位色；封面统一 8px 合成裁切，动画完成释放上一张图片。
- `HomeSongPreview`、`HomePage`：移除三栏共用悬浮面板中的第四行推荐描述；属性共享动画完成或取消后再清理预览源，并提供辅助技术 Invoke 入口。
- `HomePage`、`FeaturedCarousel`：卸载时解绑 DispatcherQueueTimer.Tick，重载时对称恢复；修复仅 Stop 后仍保留整个首页的 WinRT 回调引用。
- 四个分组/歌单页面与 `ConnectedAnimationScope`：显式拥有并取消连接动画，离页、覆盖请求和无效目标不再执行过期刷新。
- 两个旧属性窗口与 `WindowArtworkSession`：关闭取消封面读取，屏蔽迟到结果，清理图片/字节/绑定；已接受的写入或封面导出保留原快照。
- `StatsViewModel`、`PlaybackStatsService`、`AddFolderViewModel`、`MusicDatabaseService.Scanning`：只读查询间检查取消，合并重复文件夹刷新；等待在途 SQLite 查询结束，保留扫描及已接受写入。
- `AboutSettingsControl`：重入恢复悬停订阅，离页停止滚动并关闭对话框。
- 验证：主项目 x64 Debug 构建 0 错误；完整首页 184 项、定位 103 项及新增原生 UI/lvt/SQLite 回归通过。31 页内存对照确认 Tick 解绑后全部回收，数据、显存计数限制与未覆盖场景见 `_tools/HomeUiRegression/PolishReport.md`。

## 2026-10-30 手动居中定位与浏览页面引用清理
- 歌曲、收藏、专辑/艺术家/文件夹详情、歌单详情和当前播放队列：取消进入页面与切歌时的自动定位，新增手动定位当前歌曲按钮，按当前筛选结果定位并居中显示，离页取消未完成定位。
- `MusicBrowseViewModel`、歌曲/收藏与详情 ViewModel：移除对子页面与 SelectorBarItem 的长期引用，详情订阅使用成对 Activate/Dispose，页签保存字符串标识，导航经不缓存子页面的边界转发；保留 Frame 与官方动画。
- `HomePage.xaml.cs`：显式使用 `NavigationCacheMode.Disabled`；其他页面的缓存策略保持现状。
- 播放队列按实际条目索引定位，支持同一首歌重复入队和待播放选择；定位期间更换数据源、离页或重复请求会取消旧操作。
- `Strings/*/Resources.resw`：补齐七语言定位按钮提示与无障碍名称。
- 验证：主项目 x64 Debug 构建 0 错误；独立 WinUI/lvt 后台回归 93 项通过，非首尾样本居中偏差 0 DIP，前台违规 0；七语言资源、XML、CRLF 检查通过。范围与盲区见 `_tools/ManualLocationUiRegression/README.md`。

## 2026-10-30 收紧首页歌词间距与平铺标签字段
- `HomeMusicDetailControl.xaml`：歌词工具栏和状态/错误提示改用同一 StackPanel，移除空提示行前后的固定 RowSpacing，提示折叠时不再留出额外间距。
- `HomeMusicDetailControl*`：移除“创作与发行”折叠容器及上方分隔线，作曲、作词、指挥和目录编号按两行直接展示，保持默认输入框和原有编辑绑定。
- `_tools/HomeUiRegression/Program.cs`：移除已删除折叠容器的定位，等待原生页签动画稳定后采集标签和歌词截图。
- 验证：主项目 x64 Debug 构建通过（0 错误），184 项原生首页回归通过；已检查标签平铺与歌词收紧间距的实际渲染截图，XAML/CRLF 检查通过。

## 2026-10-30 修复首页属性封面取消与无图误报
- `MusicDetailsEditorFactory.cs`：初始封面读取和在线匹配透传编辑会话的取消令牌，返回页面时取消可取消的下游 I/O，继续等待实际任务与不可取消边界收尾。
- `MusicDetailsEditorViewModel.cs`、`IMusicDetailsEditorFactory.cs`：初始读取的 null/空数组视为正常无图；非空坏图、主动查找无结果和选择空文件仍保留错误提示。
- `_tools/HomeUiRegression`：编译实际编辑器工厂，对齐无图/解码适配契约；新增 null/空数组、坏图/重试、在线空结果保留已有封面，以及真实宿主令牌传播和取消后等待清理的检查。
- 验证：新增回归在修复前检出空数组误报；修复后 184 项原生首页检查通过，主项目 x64 Debug 与 AOT/裁剪分析器编译通过（0 错误），七语言资源与 CRLF 检查通过。完整 NativeAOT 发布未重跑，沿用独立审查记录的工具链限制。

## 2026-10-30 首页属性小窗口布局与编辑区对齐
- `HomeMusicDetailControl.xaml`：标签与歌词输入恢复系统默认 TextBox 外观；统一根布局留白，移除内外层 PivotItem 的累积边距，并让页签标题、歌词工具栏、编辑框及保存区共用对齐边界。
- `HomeMusicDetailControl.xaml.cs`：矮窗在宽度足够时使用紧凑侧栏，极窄窗保留封面标题横排；页签按剩余视口约束尺寸，表单滚动与固定保存区分别占用空间，减少最小窗口下的裁切。
- 按用户要求，本次未构建、运行回归或进行 UI 自动化验证。

## 2026-10-30 首页属性编辑视觉重设计
- `HomeMusicDetailControl.xaml`：改为左侧封面与歌曲信息、右侧歌曲/歌词/文件三个工作区；移除纵向大表单卡片，常用标签采用轻量下划线输入，创作与发行字段折叠收纳，歌词编辑区随可用高度展开。
- 封面操作和歌词辅助操作分别收进各自工具菜单，文件参数与路径使用只读信息布局；保存区固定在底部，以强调色突出数据库保存，继续使用已有悬停/按压动画。
- `HomeMusicDetailControl.xaml.cs`：窄窗切为 112px 方形封面与紧凑标题区，切换曲目时复位工作区、滚动与折叠状态，并收起新增菜单；草稿、保存命令和 Connected Animation 数据入口继续复用。
- `Strings/*/Resources.resw`、`_tools/HomeUiRegression/Program.cs`：补齐七语言工作区/菜单标签，并同步既有夹具的控件定位。按用户要求，本次未构建、运行回归或进行 UI 自动化验证，交由用户验收。

## 2026-10-30 首页属性编辑与导航样式对齐
- `HomeMusicDetailControl*`：移除整页不透明底色及重复返回箭头，使用窗口背景与主导航返回；保留现有卡片/方形封面布局，补齐与 MusicDetailsWindow 对应的标签编辑、歌词偏移、原文/翻译/注音、读取/刷新/导出/旧版恢复、封面操作、文件信息及两种保存入口。
- `MusicDetailsEditorViewModel.cs`、`MusicDetailsEditorFactory.cs`、`HomeViewModel.cs`：复用 MusicMetadataEditorViewModel、LyricsEditorViewModel 和现有保存/文件写入队列；编辑草稿独立，保存期间有新输入时保留编辑器，保存失败可重试，导航立即取消活动并在动画后释放图片，退出等待真实在途任务。
- `LyricsEditorViewModel.cs`：提供已接受操作的等待边界，避免被拒绝的重复命令覆盖 ExecutionTask 后使编辑会话过早结束；未改变歌词解析与保存规则。
- `HomePage*`、`App.xaml.cs`、`Strings/*/Resources.resw`：接入编辑器生命周期与保存后共享动画返回，编辑依赖延迟到打开属性时创建；移除旧返回文案，补齐七语言工具提示和辅助功能名称。
- `_tools/HomeUiRegression`：173 项原生回归通过，新增透明背景像素、真实编译双向编辑、SQLite 保存/失败/冲突、歌词和封面导出、远程限制、加载重试、重复命令守卫和取消等待检查；42 项文件元数据检查与既有歌词 UI 回归通过。此前的 x64 Debug 构建、七语言和 CRLF 检查通过；最后一轮 SDK/RID 还原构建按用户要求停止，最终验收由用户自行完成。网络提供方、选择器和曲库通知使用适配边界，未使用个人曲库或真实音频设备进行人工验收。

## 2026-10-30 首页歌曲属性控件与共享封面导航
- `HomeMusicDetailControl*`：新增页内歌曲属性界面，展示方形封面、艺术家/专辑、推荐理由、标签、音频参数和路径；复用播放、收藏、入队及歌单菜单，错误反馈直接显示在详情中，支持窄窗堆叠。
- `HomeSongItem.cs`、`HomePage*`、`MainPage.xaml.cs`：三栏及三张拼贴点击、Enter/空格或辅助技术 Invoke 进入属性；悬停预览空白处也可进入。封面正向使用 Connected Animation、返回使用 Direct 配置，接入详情返回键、Escape 和全局返回入口。
- `HomeViewModel.cs`：集中管理属性曲目与返回状态；过渡完成再释放封面，隐藏浏览区禁用输入并暂停轮播，返回恢复滚动和对应焦点；曲目移除、离页及过期回调安全收尾，正常刷新保留规范曲目与原栏目播放快照。
- `Style/BtnStyle.xaml`、`HomeSongPreview.xaml`：提取共享 HomeSongActionButtonStyle，预览和属性界面保持相同的紧凑按钮外观及动画。`Strings/*/Resources.resw` 补齐七语言栏目、返回和辅助功能文案。
- `_tools/HomeUiRegression`：149 项原生回归通过，覆盖真实双向 Connected Animation、原生 Invoke/命令、菜单与失败反馈、快速返回/卸载取消、窄窗布局、封面释放与滚动恢复；x64 Debug 构建和七语言资源/CRLF 检查通过。未进行个人曲库及真实鼠标/触摸设备的人工验收。

## 2026-10-30 修正首页滚动跳跃、详情宽度与操作按钮
- `RecommendationShelf*`：使用 ScrollView + ItemsRepeater 保留虚拟化，禁用栏目滚轮和手势平移；删除手动滚轮位移转发，由页面原生垂直滚动。按钮连点累加目标，外部焦点滚入后从实际位置继续翻页。
- `HomePage*`：详情浮层移入页面滚动祖先，按可见视口定位；禁止详情按钮重复 BringIntoView，滚动收起时聚焦视口，键盘展开等待原卡片滚入稳定，避免页面被拉回。
- `HomeSongPreview*`：详情按原封面加宽 48px、至少 360px，窄窗约束在视口；四个操作按钮改用基于 MenuButtonStyle 的独立样式，恢复主题背景/描边、增大内边距并改为 6px 紧凑排列。
- `_tools/HomeUiRegression`：125 项原生回归通过，覆盖宽窄详情、按钮外观和动画、焦点滚动、虚拟化与快速分页；x64 Debug 构建、资源及 CRLF 检查通过。真实滚轮终验因 Computer Use 应用授权超时未执行，触摸板硬件行为尚待设备验收。

## 2026-10-30 首页卡片统一详情操作与歌单菜单
- `CarouselArtworkShadow.cs`：图片彩色阴影收窄为 8px 模糊、4px 下移与 12px 渐隐边界，外缘归零，避免依赖大 margin 才能遮住硬裁切；按反馈移除按钮动态投影尝试，未引入长阴影着色器依赖。
- `HomePage*`、`FeaturedCarousel*`、`HomeCarouselTile*`、`RecommendationShelf*`：移除三栏及三张拼贴的 Button 包装、整卡播放和悬停播放遮罩；拼贴保持原比例和叠字，按实际封面尺寸展开共享动画详情，播放仅由详情按钮触发。
- `HomeSongPreview*`、`HomeViewModel.cs`：新增添加到播放列表的 MenuFlyout；菜单打开时保留详情，固定曲目/歌单标识，串行处理连续添加并观察失败，退出等待已接受的写入完成。
- 首页操作按钮复用 `MenuButtonStyle`；轮播箭头在继承相同按压/悬停动画的同时保留亚克力外观与淡出。`Strings/*/Resources.resw` 补齐七语言空歌单与写入失败文案。
- `_tools/HomeUiRegression`：116 项原生回归通过，覆盖无 Invoke 卡片、三张拼贴详情、真实菜单和按钮动画、紧凑阴影及卸载、歌单快照/连续写入/失败重试/退出等待；x64 Debug 构建、七语言资源和 CRLF 检查通过。歌单目录与写入边界使用适配桩及真实 SQLite，未用个人曲库做端到端验收。

## 2026-10-30 补齐卡片退出、轮播箭头淡出与倒计时圆盘
- `HomeSongPreview*`、`HomePage*`：退出采用 200ms 缩回、裁切和淡出，等待 CompositionScopedBatch 实际完成再清空封面；移向相邻卡片先退出旧卡，重入取消过期完成回调，Escape 同样收起。
- `FeaturedCarousel*`、`CarouselLighting.cs`：箭头采用半透明亚克力、细描边和 200ms 原生透明度过渡；仅键盘焦点保持显示，修复鼠标点击后移出仍常驻；导航材质不参与封面聚光。
- `CarouselCountdown.cs`：左下角增加 20px 扇形倒计时圆盘，与自动轮播共用剩余时间，悬停/键盘聚焦暂停、移出续跑、手动换页重置、关闭自动轮播或卸载时停止。
- `_tools/HomeUiRegression`：99 项原生回归通过，新增退出完成/重入/相邻卡交接、鼠标焦点移出、亚克力及倒计时暂停续跑；x64 Debug 构建和七语言资源/CRLF 静态检查通过。完整实鼠标滚轮输入与视觉轨迹终验仍未执行。

## 2026-10-30 首页轮播图片投影与悬浮详情
- `View/Controls/CarouselArtworkShadow.cs`、`CarouselLighting.cs`：以实时图片表面重建彩色模糊投影，独立宿主保留模糊边缘；增加斜向指针光照，卸载释放表面、光源和效果资源。
- `FeaturedCarousel*`、`HomeHeroCard*`、`HomeCarouselTile*`：保留既有专辑封面比例与窄窗同排；三张拼贴增加标题，大卡左侧居中、小卡底部叠字；修复循环首尾翻页的动画方向。
- `RecommendationShelf*`、`HomePage*`：三栏隐藏横向滚动条，改用有边界禁用状态的圆形左右按钮；滚轮在内层默认处理前截获，只滚动页面，仍支持原生触摸平移。
- `HomeSongPreview*`、`HomeViewModel.cs`：共享详情覆盖层从原封面展开，艺术家、专辑、推荐理由和播放/收藏/入队命令移入面板，外部只显示封面与歌名；支持悬停容错、键盘聚焦/Escape、滚动/刷新/离页收起。
- `Strings/*/Resources.resw`：补齐七语言栏目分页按钮的辅助功能名称与提示。
- `_tools/HomeUiRegression`：88 项原生回归通过，覆盖详情命令、双向分页与边界、专辑比例、真实合成光源、图片阴影资源和卸载重入；主项目 x64 Debug 构建通过。Computer Use 被用户 Escape 停止，真实滚轮输入与完整动画轨迹的人工验收未完成。
- `docs/HomeRecommendationsPlan.md`：记录本机 Store 22609.1401.8.0 XBF 证据与实现边界；光源角度、模糊量和详情动画时序为项目调校值，未声称恢复 Store 原生实现。

## 2026-10-29 首页轮播 5 张自动滚动与封面加载线程修复
- `View/Controls/MusicCoverControl.xaml.cs`：修复封面管线工作线程写 `ImageHash` 时 `PropertyChanged` 同步回调 UI 抛 RPC_E_WRONG_THREAD (0x8001010E)、导致首页封面整链路加载失败的问题；`MetadataChanged` 在订阅边界封送回控件线程执行。无封面占位音符随卡片尺寸等比缩放，轮播拼贴大卡不再是空灰块配小图标。
- `View/Controls/FeaturedCarousel.xaml.cs`：补齐 DevWinUI 原版 `AutoShuffle`/`ShuffleDuration` 走马灯：默认 5 秒自动翻页，悬停暂停并保留剩余时间（一次性尾段恢复），手动翻页、换源或卸载时停表，属性可关。
- `ViewModel/Pages/HomeViewModel.cs`：轮播主题最多 5 张（精选/常听/探索 + 精选、常听各再取一位，从该曲起播同栏目队列），自动跳过已用作封面的曲目避免重复封面页。
- `View/Controls/HomeHeroCard.xaml(.cs)`：遮罩对齐原版形状（左 40% 宽、50% 不透明、0.28→0.4 线性淡出）后，颜色改为跟应用主题整套适配：浅色主题浅色遮罩 + 主题深色文字、深色主题深色遮罩 + 白色文字，卡片底色同步跟随，不再取封面边缘色（亮封面下叠字不可读）；播放按钮沿用压暗封面色调。
- `Services/Recommendations/HomeRecommendationService.cs`：三栏各 12→20 首，探索位注入点扩至第 15 位。
- `_tools/HomeUiRegression`：78 项通过，新增后台写 ImageHash 不再同步进 UI、五张主题去重、自动轮播/悬停暂停、大卡无封面占位、遮罩主题中性等回归。
- `_tools/HomeRecommendationRegression`：栏目数量断言 12→20，33 项通过（含 10 万曲目 148ms 规模测试）。

## 2026-10-29 修复全局字体刷新覆盖窗口主题
- `ApplicationFontService.cs`：在 `XamlRoot.Content` 刷新字体资源，避免 WinUIEx 把内层 WindowContent 恢复的 Default 写回外层，覆盖启动时保存的浅/深主题；保留内层继承状态。
- `_tools/FontUiRegression`：改用真实 WindowContent 包装层，修复前复现仅调用一次 SetAppTheme 后 Light 被 Loaded 改为 Default；修复后 207 项原生检查通过，覆盖浅/深/跟随系统、Mica/亚克力、即时换字体及重新挂接。
- 清理此前追加启动主题恢复的替代方案；完整播放器关闭重启待验证。

## 2026-10-29 首页歌曲封面统一播放入口
- `View/HomePage.xaml`：推荐、常听、流派探索的整张封面改为播放按钮；参考任务栏封面增加悬停压暗与居中播放图标，键盘聚焦同样显示，移除下方重复播放按钮，保留收藏和加入队列。
- `ViewModel/Pages/HomeViewModel.cs`、`View/HomePage.xaml.cs`：移除首页不再使用的属性命令、事件和窗口转发，播放继续复用栏目快照与现有可用条件。
- `_tools/HomeUiRegression`：71 项通过，覆盖各栏目封面播放、无重复入口、悬停/键盘图标、未就绪禁用与底部按钮滚动间距；主项目完整构建被另一会话的中间 DLL 占用问题阻塞，按用户要求不处理该构建问题。

## 2026-10-29 修正首页拼贴点击行为
- `View/HomePage.xaml`：三图拼贴点击改为从对应歌曲开始播放当前推荐栏目队列，复用现有播放命令与可用条件，修复错误打开音乐属性窗口的行为。
- `_tools/HomeUiRegression`：61 项通过，新增三个拼贴按钮的原生 UIA 点击回归，确认对应歌曲、推荐队列和未触发属性事件；x64 构建通过。

## 2026-10-29 移植 DevWinUI 轮播原版动效并保持拼贴同排
- `View/Controls/HomeHeroCard*`：按 DevWinUI 10.8.0 `RunTextAnimation` 移植整组文字/按钮动效：700ms、横移 100→0、透明度 0→1、缩放 0.8→1；移除逐项延迟和自定义 easing。
- `StoreCarouselImageMotion.cs`、`MusicCoverControl*`：移植 ImageFrame 的整幅 SlideLeft/SlideRight 与旧图淡出，包括首次进入；保留现有封面读取/解码/缓存链路，主视图保持单实例，当前/旧图最多各保留一张，快速切换和卸载释放自有源及动画。
- `FeaturedCarousel*`、`HomePage*`：翻页按钮还原直接显隐；主图和三图拼贴在窄窗仍然同排、一起缩小，不再换行放大，紧凑文字按可用尺寸收敛；固定首页标题行保持。
- `Libraries/DevWinUI/LICENSE-StoreCarousel.txt`：补充图片与文字动画的准确源码引用，保留 MIT 许可。
- `_tools/HomeUiRegression`：58 项通过，覆盖正反滑入与旧图保留、真实合成动画挂接、同封面文字更新、整组 700ms 线性动效、清空释放及窄窗同排；x64 构建通过，独立合成轨迹的交互式验收限制见方案文档。

## 2026-10-28 首页封面比例、固定标题与轮播光效
- `View/HomePage.xaml`：首页标题与换一批固定在滚动区域上方，加载、空库和离线占位保留独立内容区。
- `View/Controls/FeaturedCarousel*`、`MusicCoverControl.xaml`：主图约 1.22:1，拼贴随宽度保持接近方形的矩形比例；封面显式居中裁切，窄窗保留主图与下方拼贴。
- `View/Controls/CarouselLighting.cs`：自实现区域环境光、合成线程跟随的悬停聚光和按压扩散光；卸载解除目标与事件并释放光源及动画，重入可恢复。
- `View/Controls/HomeHeroCard*`、`FeaturedCarousel*`：标题、说明和播放按钮依次滑入、淡入及轻微缩放，图片独立过渡；翻页按钮淡入缩放，隐藏时不拦截指针，关闭系统动画时直接显示文本最终状态。
- `_tools/HomeUiRegression`：54 项通过，新增封面中心色带像素检查、固定标题几何检查、文本/按钮动画状态与光源生命周期检查；窗口快照验证悬停光照，原生控制器验证扩散动画已挂接，完整合成轨迹仍需交互式窗口确认；x64 构建通过。

## 2026-10-28 首页 Store 轮播外观与交互修正
- `View/Controls/FeaturedCarousel*`、`HomeHeroCard*`：按 DevWinUI StoreCarousel 实现满幅叠字主图、三图拼贴、圆点分页、悬停翻页与切换动效；窄窗拼贴移至下方，首页不依赖 DevWinUI 控件。
- `Utils/CoverLoadQueue.cs`、`MusicCoverControl*`：沿用现有原图读取、WIC 与像素缓存，支持轮播大图尺寸及像素边缘取色；消费者独立拥有图片源，极端竖图解码最长边限制为 2048px。
- `ViewModel/Pages/HomeViewModel.cs`：播放、收藏和历史结算引起的推荐更新延后至换一批或重进首页应用，避免卡片/封面刷新及滚动位置丢失；相同内容复用栏目对象。
- `View/HomePage.xaml`、`Strings/*/Resources.resw`：横向栏按钮下留出滚动条间距，爱心改为红色，加号提示“加入当前播放队列”；换一批改为无边框主题强调色按钮。
- `Libraries/DevWinUI/LICENSE-StoreCarousel.txt`、`WinUIMusicPlayer.csproj`：保留 StoreCarousel 布局参考来源与 MIT 许可，并随构建和发布输出。
- `_tools/HomeUiRegression`：41 项原生检查覆盖实际 WIC/缓存、Store 布局、播放稳定性和滚动条间距；x64 构建与推荐内核回归通过。截图使用合成封面，个人曲库和真实 WebDAV 未做端到端验收。

## 2026-10-28 首页与本地音乐推荐
- `View/HomePage*`、`ViewModel/Pages/HomeViewModel.cs`：新增一级首页、精选主题、推荐/常听/流派探索栏目、空库拖放导入、加载/离线/失败重试状态；播放显式使用栏目快照，刷新不改正在播放的队列。
- `View/Controls/FeaturedCarousel*`、`HomeHeroCard*`、`MusicCoverControl*`：自实现轻量轮播、相邻主题预览与窄窗折叠；支持集合替换、方向键、离页重载，封面复用现有队列并取消/释放，不依赖 DevWinUI StoreCarousel。
- `Services/Recommendations/*`、`MusicDatabaseService.Recommendations.cs`、`Model/Recommendations/*`：本地标签与收藏/有效收听推荐，90 天历史聚合、时间衰减、艺术家/专辑/流派多样性、探索配额和冷启动；缺流派不丢歌，不把未收听当负反馈。
- `MainPage*`、`SaveSettings.cs`、`GeneralPreferencesState.cs`、`GeneralSettingsControl.xaml`：首页接入导航和默认入口设置；新配置默认首页，旧有效入口及旧配置缺字段时的文件夹默认均保持；首页搜索提交进入音乐库，导航选中不再依赖固定索引。
- `Strings/*/Resources.resw`：补齐七语言首页文案及辅助功能名称，代码取词使用独立资源键。
- `_tools/HomeRecommendationRegression`、`_tools/HomeUiRegression`、`_tools/SettingsPersistenceRegression`：推荐 33 项与真实 WinUI 26 项通过；x64 构建、现有播放导航（含原生 UI）、文件夹扫描和设置回归通过。现有 LifecycleRegression 的旧桩契约缺失，未通过编译；个人曲库、实际音频设备和真实 WebDAV 仍需端到端验收。

## 2026-10-27 属性窗口标签区重排与标签样式统一
- `View/SubView/MusicDetailsWindow.xaml`：标题|艺术家一行两列，专辑|专辑艺术家|流派一行三列，作曲|作词|指挥|目录号一行四列，信息区 5 行缩至 3 行；六个可选标签由 TextBox Header 改为与其余字段一致的 12px/70% TextBlock 标签，TextBox 改用 `MusicTag*Input` Uid 仅承载占位符。
- `Strings/*/Resources.resw`：`MusicTag*.Header` 改名 `MusicTag*.Text`（标签），`MusicTag*.PlaceholderText` 改名 `MusicTag*Input.PlaceholderText`（七语言，值不变）。
- `_tools/MusicMetadataUiRegression`：`prepare_fixture.py` 适配新结构（按 MusicTag Uid 定位两个网格包入 `OptionalTags` StackPanel、仅 TextBox 命名 `*Input`），并修复 72853f2b 遗留的 `FileInfoSection` 仍按 StackPanel 查找导致的生成失败；`Program.cs` 对应改类型；重新生成 `MetadataPanel.xaml`。
- 验证：夹具生成脚本重跑通过；UI 回归按指示未重跑。

## 2026-10-27 属性窗口信息区紧凑化
- `View/SubView/MusicDetailsWindow.xaml`：移除"其他音乐信息"Expander，六项可选标签改为常显 3 列网格；最后目录/路径/创建时间/修改时间由会换行的 TextBlock 改为默认样式 `IsReadOnly` TextBox（单行不换行、可复制、不可编辑），维持 2×2 网格；整体列间距 14→10、区块间距 10→8。
- `ViewModel/Controls/MusicMetadataEditorViewModel.cs`：删除仅服务于折叠状态的 `IsAdditionalExpanded`。
- `Strings/*/Resources.resw`：删除不再使用的 `MusicAdditionalTags.Header`（七语言）。
- `_tools/MusicMetadataRegression`、`_tools/MusicMetadataUiRegression`：适配无展开态断言；UI 夹具改为提取常显标签网格与文件信息区，新增 300 字符路径单行不换行与只读断言。
- 验证：中间版本经元数据回归 42/42、UI 回归与 lvt 可见窗口几何实测（拦下样式未 `BasedOn` 丢模板、网格漏 `RowDefinitions` 两行重叠两个缺陷）；最终改默认样式后按指示未重跑回归。

## 2026-10-27 文件夹重扫接入标题栏进度指示
- `ViewModel/Pages/AddFolderViewModel.cs`、`Services/MusicDatabaseService.Scanning.cs`：重新扫描（含文件夹卡片入口）在标题栏进度指示器注册"正在重新扫描"条目；分母取扫描根现有歌曲行数（新增 `CountSongsInFolderAsync` 计数查询），百分比整数前进封顶 99、完成后移除，外部导入对账与空扫描根保持不定进度；复用 `LibraryRescanning` 键与既有七语言资源，无新增字符串。
- `_tools/FolderScanRegression`：链接生产 ProgressCenter，断言重扫期间条目激活且为确定进度、完成后移除；全套回归通过。

## 2026-10-27 修复歌曲属性窗口持续显示等待状态
- `View/SubView/MusicDetailsWindow.xaml`：等待层和编辑区可见性改用 OneWay 绑定，响应标签补读结束及保存后的状态变化，修复新增标签后打开属性始终显示“正在处理保存”的回归。
- `_tools/MusicMetadataUiRegression`：加入旧库不重扫、真实标签补读与 WinUI 可见性切换回归，覆盖保存失败与重试时的状态恢复。

## 2026-10-26 减少 IR 准备分配与暂停留存
- `PreparedCorrectionCache`：文件 IR 按内容、采样率、声道和布局复用只读系数，LRU 同时限制四套与 16 MiB；完整响应频谱按自动前级/旧版自动余量需要生成，缓存仅弱持有分析结果。
- `ConvolutionTier`：单声道 IR 跨输出声道共享只读系数，保留各声道独立历史与 FFT 工作区；准备过程补充取消检查。
- `PcmEffects`、`GaplessSource`、`PlaybackEngine`：暂停后在现有渲染屏障内清除已关闭的卷积引用，停用时清空缓存并阻止迟到任务重新填充；过期暂停淡出不再改写新一轮淡出状态。
- `ImpulseResponse`：内容哈希与 WAV 解析使用同一只读文件句柄，保留原有路径 API，新增可取消流读取/重采样入口；DSP 默认值与 IPC 协议不变。
- 验证：完整播放回归 360/360、发布版协议及真实共享输出通过；本机 96 kHz 长 IR 的 60 次切歌分配率 12.69→5.55 MiB/s，无缝播放工作集采样峰值 86.09→62.77 MiB；48 kHz 暂停关闭 DSP 后诊断 GC 托管堆 7.87→1.31 MiB，已重新发布 `Player/AudioPlayer.exe`。数字含采样/IPC 开销，不代表全部设备或格式；ASIO 本次未复测。

## 2026-10-26 压限器接入共用峰值上限
- `DynamicsProcessor`：采样峰值保护改用共用上限，默认仍为 −1 dB；旧的非默认上限现在同时影响压限器，IPC 字段与版本不变。
- `DspSettingsControl`、ViewModel 与七语言资源：压限器移至峰值保护区域，三项任一启用即可编辑上限，并说明采样峰值与 True Peak 的区别。
- 播放回归 354/354、真实 WinUI 编译绑定、七语言资源及 CRLF 检查通过；覆盖仅开启压限器、修改上限、关闭后保留数值及即时降低峰值，重新发布 `Player/AudioPlayer.exe`。

## 2026-10-26 统一 DSP 峰值上限并补齐参数联动
- `DspSettingsViewModel.Pcm`、`DspSettingsControl.xaml`：响度标准化与 True Peak 共用可输入的峰值上限，任一功能启用即可编辑；重采样目标随模式启用并区分目标/整数倍上限，Crossfeed 强度/截止频率统一双声道限制并显示自定义档位。
- `LoudnessMeter`、`PcmEffects`：固定响度增益改用保存的峰值上限；保留默认 −1 dBTP、旧配置字段和 v7 协议，非默认旧上限现在也影响响度标准化；重新发布 `Player/AudioPlayer.exe`。
- `PcmEffects`、`Session`、`PlaybackEngine.Gapless`：限幅缓冲按需创建；关闭 DSP/卷积取消在途准备并在音频线程退休渲染引用；无缝接管收敛到已转移滤波器，释放重复工作区并保留历史。
- `FrameEventSubscription`：解绑失败或所有者回收后，原生 handler 在下一次源线程回调自行撤销，不强持有事件源；永久失败时节流重试，保留在途回调屏障和 HRESULT 语义。
- `_tools/FrameAbiRegression`、界面与播放回归：覆盖失败恢复、真实 Rendering/Update/Draw 孤立 handler 回收、绘制会话引用计数、生产编译绑定与共享上限。
- `_tools/DrawPathProbe --lifetime`、音频设备探针：5 分钟真实绘制和每 3 秒资源重建，补充自然 GC、进程内存/句柄及外部 GPU 计数；实际 WASAPI 共享、独占及兼容回退分别记录；已连接 FiiO ASIO 的 44.1/96/176.4 kHz 换率、一分钟切歌和长 IR/True Peak 无缝交接通过且未回退，模拟端峰值仍需外部设备测量。

- 独立内存复测：48 kHz 双声道默认构造分配 25,912→17,288 B；96 kHz 六声道长 IR 无缝交接额外数组留存 37.1 MiB→0，500 个退休实例可回收；数字为标准 .NET 对象/数组测量，不等同于进程工作集降幅。
- 验证：完整播放回归 353/353、真实帧 ABI 59 项及生产 PCM 编译绑定通过；Release x64 使用 `AppxSymbolPackageEnabled=false` 构建通过（本机 MSIX PDB 符号打包任务仍报参数错误）。

## 2026-10-26 音乐可选标签与排序
- 字段范围：专辑艺术家、流派、作曲者、作词者、指挥、目录编号；发行方因 ATL 7.18 的 WMA 直接写入无法读回而剔除，不引入扩展标签或自行适配。
- `Model/Music.cs`、`Utils/AudioMetadataTags.cs`、`Services/MusicDatabaseService*`：补齐六项 ATL 直接标签的读取、持久化、旧库迁移和版本化延迟回写；缺失标签为空，存量曲目按需补读，不在启动时扫描全库。
- `View/SubView/MusicDetailsWindow*`、`ViewModel/Controls/MusicMetadataEditorViewModel.cs`：属性窗口新增默认按内容展开的可选标签区域，草稿在保存成功后发布，关闭不提交标签编辑。
- `Services/LibraryProjectionService.cs`、`ViewModel/AppViewModel.cs`、`Strings/*/Resources.resw`：新增字段参与搜索；新增专辑艺术家和流派排序，缺失专辑艺术家回退曲目艺术家，缺失流派排后并稳定排序。
- `_tools/MusicMetadataRegression`、`_tools/FolderScanRegression`、`_tools/SharedStateRegression`：增加实际标签往返、迁移、队列保留、稀疏字段搜索和排序回归。

## 2026-10-26 按采集结果减少 Draw 与指针投影分配
- `Interop/CanvasDrawContext.cs`、`FrameEventSubscription.cs`：Draw、DrawingSession、layer 和中间目标会话改用作用域化原始 ABI；保留原生 HRESULT、主会话 EndDraw 所有权、在途回调屏障和弱所有者，保留原托管绘制 API 的兼容入口。
- `NowPlayingCanvas`、高级歌词控件、桌面歌词及背景/歌词渲染器：接入同一绘制桥接；临时卸载解绑 Update/Draw，重载恢复，最终关闭排空回调后释放资源，保留页面缓存和 MVVM。
- `PointerPointScope.cs`、`LyricsRenderCoordinator.cs`、`ValueTransition.cs`：位置和滚轮快照不创建 PointerPoint/Properties RCW；保留坐标、Handled、悬停、滚轮与 seek 入口，泛型相等比较消除过渡启动装箱，索引遍历消除每帧 IList 枚举器装箱。
- `RenderLyricsChar.cs`：字符裁剪/模糊效果首次绘制时创建、随后复用；缓存退休时仅释放已创建资源，并允许设备/布局重建后重新创建。
- `_tools/DrawPathProbe`、帧 ABI 回归：新增真实 WinUI/Win2D 精确线程分配计数、EventPipe 分配栈、96/144 DPI 像素对照、缓存重建和真实 Draw 自行解绑；指针使用 C# SendInput 自动驱动并逐事件核对正负滚轮和位置，不依赖 Computer Use。
- 测量：标准 .NET 11 RC2 隔离宿主三轮稳定歌词场景，Draw+Update 约 952 B/帧降至 0 B/帧，旋转背景 1536→96 B/次；40 行歌词冷重建约 1.94→1.23–1.24 MB/次。原始指针 getter 重放及最终移动/滚轮回调体测得 0 B，不包含框架派发事件参数；首次资源创建、换行等仍有分配。扫描已有有界管线与真实 FFmpeg/SQLite 回归通过，本次不改扫描生产逻辑。
- 验证：主程序 Debug/Release x64（含裁剪）0 错误，仍有项目/分析器/裁剪警告；ABI 两种配置各 47 项、完整歌词原生渲染、文字 87 项、原生像素/缓存及自动指针回归通过。文字测试依赖与生产对齐，并等待最终静态 Draw 后再检查临时卸载缓存身份。
- 边界：数据仅指上述场景的托管分配，不等于原生/GPU 零分配；宿主不替代完整播放器 SatoriGC 发布进程，未做自然 Gen2/STW、长时间播放与 ARM64 测量。

## 2026-10-26 修正整数 PCM 输出并补齐播放内核 DSP
- `AudioPlayer/Interop`：统一有符号 PCM 缩放、偶数舍入、饱和；整数/浮点输出的非有限值统一静音，24-bit 出口不再预先钳位而掩盖异常输入；增加默认关闭的 TPDF，覆盖 WASAPI/ASIO 有效位与打包格式。
- `AudioPlayer/Decode`、`Playback`：增加普通 PCM 采样率策略、独立四倍 True Peak 估计/5ms 前瞻保护、长 IR 分级卷积和 1–8 声道逐曲响度（含后中置环绕权重）；处理曲尾、seek、无缝历史及可闻进度。DSD 路径、十段 EQ 和既有输出开关边界保持现状。
- `BassPlayerIpc.Shared`、现有 DSP 设置页：设置 v7、管道 v4；新增重采样/保护/抖动与 Crossfeed 连续强度、截止频率，保留旧设置读取及默认旁路；更新七语言资源。
- `TruePeakLimiter`：前瞻窗口内用 1ms 线性下降代替硬切增益，避免突发峰值到达前自行产生插值过冲；回归覆盖三个采样率和三类频率的脉冲叠加。
- `_tools/PlaybackSwitchRegression`：增加 16 项真实解码/输出及 DSP 数学、生命周期、兼容和分配回归，并支持真实 NativeAOT 进程的无声卡 IPC 冒烟。发布时同步更新 `Player/AudioPlayer.exe`。
- 兼容性：主程序和播放内核需同时更新；有限插值峰值估计不构成系统混音或任意 DAC 模拟输出的绝对峰值保证。

## 2026-10-26 更新本地 CsWinRT 并修正固定 pressure 配对
- `D:/code/classLib/cswinrt/CsWinRT/src/WinRT.Runtime/ObjectReference.cs`：固定 `GC_PRESSURE_BASE` 的 Add/Remove 成对禁用，修正旧包只禁用 Add、Dispose 仍执行 Remove 的不匹配；其他按类型大小计量的 pressure 保持原样。
- `WinUIMusicPlayer.csproj` 及 11 个回归项目：统一引用 `2.3.2-prerelease.261026.1-nogcpressure`；包基于最新源码 `c28d756` 构建并发布到 `D:/nugetLocal`，保留上游 AssemblyVersion `2.3.1.0`。
- 包内容：重新构建 runtime、源生成器、投影工具及 x86/x64 原生宿主；托管 runtime 为 AnyCPU，本机缺少 ARM64 编译器，未提供 ARM64 原生 WinRT.Host。
- 验证：三个 runtime 目标构建 0 警告/0 错误；新旧 nupkg 的 IL 确认旧包只剩 Remove、新包固定 Add/Remove 均不存在，嵌入源码与 net8/net9 二进制均已核对；12 个引用的实际还原版本、XML 与 CRLF 检查通过。
- 验证：主程序 Debug/Release x64（含裁剪）构建通过、仍有分析器/项目/裁剪警告；新包下 ABI Debug/Release 各 29 项、歌词原生渲染 141 帧、外观 Composition 和字体 99 项回归通过，测试输出 runtime 哈希均与新包一致。外观图片加载在沙箱内失败，相同二进制在沙箱外通过。
- 性能边界：本次修正未配对的 Remove，没有进一步减少旧包已经禁用的固定 Add；未做自然 GC/Gen2/STW 对照采集，不宣称停顿进一步下降。

## 2026-10-26 帧事件改用原始 ABI 订阅
- `Interop/FrameEventSubscription.cs`：用源生成 COM 委托直接接收 Rendering/Win2D Update 指针，仅传递帧时间值；集中管理 token、源引用、异常 HRESULT、重复/回调内解绑及在途回调屏障。
- `SharedAnimationClock.cs`：改用 ABI Rendering，保留 Stopwatch 和 100ms delta 上限；最后一项注销时解绑，分发期间注销不再移动活动项索引。
- `NowPlayingCanvas`、`AdvanceLyricsCanvasControl`、`LyricsRenderCoordinator`、`CanvasLyricsRenderer`：生产 Update 改用 ABI，复用现有协调器、状态和 MVVM；临时卸载解绑、重载恢复，保留原帧率、暂停和 Draw 行为。
- `CanvasLyricsRenderer`：关闭与 Update/Draw/设备资源重建共用屏障，排空回调后显式释放行与阴影资源并拆卸画布。
- `_tools/FrameAbiRegression`、歌词/文字渲染回归：覆盖真实 WinUI/Win2D timing/线程对照、暂停/恢复、重订阅、跨线程与回调内解绑、失败/迟到回调、回调目标释放及宿主重载/关闭；文字回归分别断言临时卸载保留缓存和最终关闭释放资源。
- 验证：主程序 Debug/Release x64 构建通过（含 Release 裁剪）；ABI 回归 Debug/Release 各 29 项、文字回归 87 项及完整歌词原生渲染回归通过，新增桥接无构建/裁剪警告。预热后各 10000 次桥接 Invoke 的当前线程托管分配为 0B；未做完整播放器长时间 Gen2/STW 采集。
- 兼容性：按本次要求保留现有 CsWinRT pressure 补丁；Draw 与其他 WinRT 链路继续使用现有投影，不把此变更等同于全绘制链零分配或 Gen2 停顿已消除。

## 2026-10-26 修复后台恢复后当前行翻译/发音持续模糊
- `LyricsAnimator.cs`：当前值仍为 0、旧目标非零且无新延迟时，显式取消陈旧模糊过渡；保留首行字浮依赖的同值 `Start` 语义及正常模糊回零动画。
- `_tools/LyricsRenderRegression/MotionChecks`：新增“暂停发布→零时间 Draw→跨行恢复”回归，验证恢复后的当前行模糊值和目标均归零。
- 验证：新增回归在旧逻辑上稳定失败、修复后通过；完整 Win2D 歌词回归与主程序 x64 构建通过，未做托盘长时间人工复现。

## 2026-10-25 统计页时间范围新增全部时间
- `StatsViewModel`、`StatsPage`：时间范围下拉在“过去一年”与“自定义”之间新增“全部时间”；总时长、曲目数、活跃天数、时段分布与 Top 歌曲/歌手/专辑覆盖全部历史记录（查询起点为 UTC 纪元下限）。
- `StatsViewModel`：全部时间时热度图仍固定展示最近一年，但改为直接从快照每日计数筛选年度区间，不再重复查库。
- 七语言资源：新增 `StatsRangeAllTime`。
- `_tools/SharedStateRegression`：桩记录每次快照查询范围；新增全部时间下限、覆盖今天与热度图零重复查询回归。
- 验证：核心回归全部通过（含新增全部时间断言）、Debug x64 构建 0 错误（184 个既有警告）、七语言资源键与 CRLF 检查通过。

## 2026-10-23 修复 Last.fm 收藏上报审查中的三项 P2
- `LastFmService`：退避等待不再切换发送轮次，持续失败的收藏或听歌请求不会饿死另一类队列；保留现有生产退避时长。
- `MusicDatabaseService`、`FavouritePlayListViewModel`、收藏服务/存储：收藏变更和拖动排序进入同一写入序列；排序仅更新仍在收藏中的歌曲的 Order，避免旧快照覆盖新顺序或误写其他字段。
- `LastFmFavoriteStore`、收藏服务：每批最多 512 行独立事务并释放服务门；限制导入 ID 上界，取消/退出不再等待整库事务；仅暂存导入期间实际修改的歌曲键，防止跨批重复文件覆盖新的取消收藏。
- 设置 ViewModel/XAML、七语言资源：新增“取消导入”，显示已提交批次进度；取消后已入队的收藏继续上报，保留空结果折叠及控件默认高度。
- `_tools/LastFmRegression/FavoriteFixRegression.cs`、裁剪/AOT 与 WinUI 回归：覆盖失败轮次公平性、慢授权排序、跨批并发及重复文件、取消重启与解绑中断。
- 验证：742 项核心、43 项真实 WinUI、重新发布的裁剪/NativeAOT 各 1155 项检查及 Debug x64 构建通过，新增核心无裁剪/AOT 警告；未访问真实账号。10 万首短元数据实测每批最多 512 行，读库/入队/收藏保存等待约 0.9/6.3/10.1ms；分批提交总耗时约 8s，保留取消能力。

## 2026-10-23 增加 Last.fm 收藏单向上报
- `MusicCommands`、`MusicDatabaseService`、`LastFmFavoriteStore`：本地收藏/取消收藏与按歌曲合并的上报队列在同一 SQLite 事务中保存；仅更新收藏与排序列，保留本地统计和列表顺序。
- `LastFmService`、`LastFmApiClient`：收藏与听歌记录共用串行网络通道，离线及重启后继续；按账号和应用隔离，解绑清队列。未确认的请求重试前核对远端状态，旧确认不能删除新操作；关闭上报暂停发送并保留最新收藏操作。
- `LastFmSettingsViewModel`、设置 XAML 与七语言资源：新增默认收起的“收藏上报”及手动上报现有收藏入口；历史和收藏结果为空时折叠，不占空白高度。
- `_tools/LastFmRegression`、`LastFmAotRegression`、`LastFmUiRegression`：增加离线、连接重开、响应丢失、换号竞态、会话失效、连续切换、事务回滚、分批导入与结果显隐回归。
- 验证：718 项核心回归、38 项真实 WinUI 检查、Last.fm 核心裁剪/NativeAOT 各 1131 项检查与 Debug x64 构建通过；新增代码无裁剪/AOT 警告，主程序保留既有警告。使用隔离数据库与模拟 HTTP，未向真实账号写入收藏。

## 2026-10-23 修复缓存对话框重开后的字体残留
- `DialogHelper`：统一显示入口在显示前及首次打开后更新标准模板的标题/内容呈现器字体，修复切换程序字体后复用 ContentDialog 标题仍保留旧字体；保留实例、输入内容及显式字体，不累积事件订阅。
- `AboutSettingsControl`：缓存的第三方组件对话框也使用统一显示入口。
- `_tools/FontUiRegression`：增加同一实例在浅/深/跟随系统主题下反复换字体重开、局部文字样式继承、图标/显式字体与输入内容保留回归。
- 验证：新增回归修复前确认标题保留 Consolas、资源已为 Arial；修复后 99 项真实 WinUI 检查通过。

## 2026-10-23 增加桌面歌词独立字体开关
- `LyricsSettingsControl.xaml`、偏好/ViewModel 与七种语言资源：桌面歌词字体旁新增独立开关，默认关闭；关闭时跟随程序字体并置灰下拉框，开启后恢复独立选择，悬浮和任务栏模式共用同一状态。
- `DesktopLyricsViewModel`、设置恢复/快照：通过现有样式通知即时更新有效字体；分别保存独立选择与开关，切换程序字体不覆盖原有桌面歌词字体。存量配置缺失开关时默认跟随程序字体。
- 验证：66 项真实 WinUI 字体检查（含生产桌面歌词 ViewModel、两种模式样式通知、选择保留和 JSON 恢复）、Debug x64 构建、七语言资源键与 CRLF 检查通过；未人工验收实际任务栏嵌入显示。

## 2026-10-23 增加程序字体与独立歌词字体开关
- `CustomFontStyle.xaml`、`ApplicationFontService`、窗口根节点与播放详情动画文字：程序字体默认 Segoe UI，统一普通文字与 WinUI 排版样式，切换时刷新已打开窗口，保留图标及显式字体。
- `GeneralSettingsControl`、`LyricsSettingsControl`、`SettingsDialog`、偏好与七种语言资源：外观设置新增程序字体；独立歌词字体默认关闭，关闭时歌词跟随程序字体且下拉框置灰，开启后使用原有选择。
- `SaveSettings`、设置恢复/快照：分别保存程序字体、歌词字体与开关，保留旧 `GlobalFont` 作为歌词选择；缺失或已卸载字体回退 Segoe UI，桌面歌词继续使用其已有独立字体。
- `_tools/FontUiRegression`：41 项真实 WinUI 检查覆盖编译绑定、浅/深/跟随系统主题、独立字体保留及多窗口卸载；设置持久化回归、Debug x64 构建与七种语言资源键/CRLF 检查通过。未做完整播放器人工字形及高对比度验收。

## 2026-10-23 修复 Last.fm 真实上报成功后误报存储失败
- `LastFmApiClient`：兼容真实服务端数字及数字字符串形式的成功数量、拒绝码与错误码；畸形/矛盾响应保留队列并归类响应错误，失败分支释放 JSON 文档。
- `_tools/LastFmRegression/ApiResponseRegression.cs`、`_tools/LastFmAotRegression`：新增 82 种响应、574 项断言，覆盖生产工作者和真实 SQLite 的成功确认、拒绝、配额、授权失效及重启持久化；修复前同一矩阵 132 处失败。
- 真实联调：读取 Windows 已保存会话，先核对已存在记录再补报其余记录；原有 25 条逐条在远端确认各仅一条，本地队列归零，凭据和本地播放统计保持不变。
- 真实注册包：备份原 AppX 后发布 Release 修复；lvt 验证连接/重试与正常提示。随后 569 条原有本地历史补报完成，594 个历史成功标记与远端原始秒数逐一对应且各唯一（其中 4 条远端元数据不同）。
- 验证：675 项核心、30 项真实 WinUI、裁剪/NativeAOT 各 1088 项检查、Debug/Release 构建及独立复审通过，保留项目既有警告。

## 2026-10-23 修复 Last.fm 历史补报去重与持久化开销
- `LastFmStore`、`LastFmModels`：SQLite 事务保存队列、源记录分配与成功标记；长期标记增量写入、500 键分批查询，队列序列化放后台，旧 JSON 一次性迁移并保留备份，后续启动不加载全部长期标记。
- `LastFmService`、`LastFmHistory`：区分改写时间和真实播放，保存失败后的明确确认在解绑/换号前提交，跨天重连保留分配并准确核对；分页请求释放共享网络槽，修复夏令时重复午夜分配。
- `LastFmSettingsViewModel`、七种语言资源：旧版缺失映射的模糊命中暂缓并单独提示，保留现有 MVVM 与自动行高；不更改本地统计。
- `_tools/LastFmRegression`、`_tools/LastFmAotRegression`、`_tools/LastFmUiRegression`、`docs/LastFm.md`：补充故障注入、账号/重启、迁移与性能回归，裁剪及 NativeAOT 真实发布验证；真实 Last.fm 账号联调未执行。
- 验证：101 项核心、30 项真实 WinUI（Runtime Async）、裁剪/NativeAOT 各 514 项检查通过，Debug x64 构建通过；独立功能、性能和 AOT 复审完成，性能复审发现的 UI 同步序列化已修复并复核。

## 2026-10-23 允许按导入当天补报更早的 Last.fm 历史
- `LastFmSettingsControl.xaml`、`LastFmSettingsViewModel`、七种语言资源：新增默认关闭的“允许按导入当天补报更早历史”开关；仅对手动导入生效，显示改用当天时间的数量，保持默认控件高度。
- `Services/LastFm`：超过 14 天的合格记录分配导入当天已过去且未占用的秒数，保留本地原始统计及队列原始时间；增加跨天持久、按账号隔离的源记录去重标记，原子保存、离线重启和同账号重连不重新生成时间。
- `_tools/LastFmRegression/OldHistoryRegression.cs`、`_tools/LastFmUiRegression`、`docs/LastFm.md`：覆盖默认关闭、重复歌曲、原始数据不变、去重/账号隔离、写入失败、当天时间耗尽/DST 及真实编译绑定；未使用真实 Last.fm 账号联调。
- 验证：77 项核心、30 项真实 WinUI 回归、七种语言取词及格式占位符检查、CRLF 检查和 Debug x64 构建通过（0 错误，保留项目既有警告）。

## 2026-10-23 增加 Last.fm 本地历史补报入口
- `Services/LastFm`、`App.xaml.cs`：手动读取原有本地播放历史，按原时间补报最近 14 天的达标记录；核对远端历史、队列和账号指纹，保留本地统计及现有队列顺序，支持取消、容量提示与原子提交。
- `LastFmSettingsViewModel`、`LastFmSettingsControl.xaml`、七种语言资源：新增“本地播放历史 → 补报本地历史”入口及结果计数；账号操作区域改为默认 Expander，保留控件自动高度，不修改全局样式。
- `_tools/LastFmRegression`、`_tools/LastFmUiRegression`、`docs/LastFm.md`：补充真实 SQLite/HTTP 导入、分页、去重、取消、失败与并发回归及使用说明；历史不会在启动、授权或队列重试时自动上传。
- 验证：61 项核心、25 项真实 WinUI 回归、七种语言资源键与 CRLF 检查及 Debug x64 构建通过；未使用真实 Last.fm 账号联调。

## 2026-10-23 修复首行和末词的歌词浮动效果丢失
- `LyricsAnimator.cs`：流波效果因播放时钟校正而重置时，同步恢复仍在高亮中的行的浮动入场，避免首行索引未变化导致浮动不再启动。
- `LyricsAnimator.cs`：末尾长音节仅保持发光和缩放重音，浮动继续按逐字时间上浮，修复 `repetition`、`mess` 等末词不浮起。
- `_tools/LyricsRenderRegression/FirstLineFloatChecks.cs`：增加真实 Win2D 首帧后时钟校正、保留协调器切歌、零秒/延迟首行、同一行双向定位和暂停回归，并保留常规滚动对照。
- `_tools/LyricsRenderRegression/FinalWordFloatChecks.cs`、`FlowWaveWordExitChecks.cs`：通过用户 LRC 样例验证末词逐字上浮、末字动作及发光/缩放保持，并更新完整歌曲的退场回归预期。
- 验证：Debug x64 主项目构建、16 组首行场景、4 组样例末词场景和完整原生渲染回归通过；未做完整播放器详情页切歌的人工观感验收。

## 2026-10-23 接入 Last.fm 授权与离线听歌记录
- `Services/LastFm`、`LastFmSettingsViewModel`、常规设置与七种语言资源：支持用户自备应用凭据、浏览器授权/本地解绑、正在播放、达标上报及持久化离线补报；凭据与 Session Key 使用 Windows PasswordVault。
- `PlaybackCoordinator`、`RemotePlaybackService`、启动/退出协调器：复用实际播放确认与状态，隔离定位、暂停、缓冲、无缝重复和 WebDAV 恢复；保留现有本地统计口径，不修改音频引擎与 IPC。
- `_tools/LastFmRegression`、`_tools/LastFmUiRegression`、`docs/LastFm.md`：增加网络/磁盘/生命周期回归、真实 WinUI 编译绑定和配置说明。默认关闭，授权成功后启用；解绑或更换应用凭据会清空待补报记录。
- 验证：41 项 Last.fm 核心、15 项真实 WinUI 检查、84 项导航与 35 项 WebDAV 集成检查通过；七种语言资源键匹配、Debug x64 构建通过（0 错误，仍有项目既有警告）。未使用真实 Last.fm 账号联调，未做真实设备/WebDAV 服务器长时间试听与高对比度人工验收。

## 2026-10-23 修复首次播放等待解码库冷加载
- `External/AudioPlayer/Decode/DecoderRuntime.cs`、`PlayerIpcService.cs`：启动时后台加载 FFmpeg 的四个原生库，与主界面初始化并行；解码依赖就绪后开放 IPC，避免已连接后的首次播放承担冷加载；提前监控客户端，启动中退出等待加载收尾且不发布就绪。
- `_tools/PlaybackSwitchRegression/StartupTests.cs`、`_tools/AudioPlayerSmokeTest/StartupTimingProbe.cs`：增加真实跨进程慢加载、失败、启动中退出回归，以及立即播放和连接后首次播放计时。
- `Player/AudioPlayer.exe`：重新发布 win-x64 Release NativeAOT 产物。
- 验证：332 项完整回归及真实 WASAPI 共享输出的定位、暂停恢复通过；三种首次播放场景确认约 42～48ms、进度推进约 340～389ms。未清空系统文件缓存，未做重启电脑后的磁盘冷启动及 WinUI 点击验证。

## 2026-10-21 开启 Runtime Async 编译
- `WinUIMusicPlayer.csproj`：新增 `<Features>$(Features);runtime-async=on</Features>`，应用自身 async 方法改由运行时驱动状态机（.NET 11 preview 特性；运行时侧默认启用，BCL 已采用该模型）。
- 验证：Debug x64 构建与 Release 发布（裁剪 + R2R + Satori 运行时包）均通过，产物中 `AsyncTaskMethodBuilder` 引用清零、async 状态机类型消失（残留 `d__` 为 yield 迭代器，不在覆盖范围）；`artifacts/runtime-async-smoke` 语义冒烟（同步/真异步完成、异常传播、try/catch/finally、循环 await、ConfigureAwait、WhenAll、上下文回发）全部通过。未做真机 UI 运行验证。

## 2026-10-21 搜索框支持原始文件名检索
- `Services/LibraryProjectionService.cs`：全部搜索匹配（歌曲列表、专辑/艺人/文件夹分组页、歌单映射、增量入列）新增原始文件名维度，按最后路径段（含扩展名）匹配；本地路径切片零分配，WebDAV 远程路径百分号解码后再匹配；`SongRow` 增加构造期 `Path` 快照，后台匹配不读可变属性。
- `Services/MusicDatabaseService.cs`：歌单内存过滤复用 `MusicMatchesSearch`，与全局搜索口径一致。
- `_tools/SharedStateRegression`：新增文件名检索回归（大小写、远程 URL 编码、目录段边界）；补上工具缺失的 `Model/DesktopLyricsMode.cs` 源引用（既有编译破损）。

## 2026-10-16 优化升频处理与资源管理
- `External/AudioPlayer/AudioEnhancement`：优化处理状态与工作缓冲区组织，保持音频输出一致，完善中文注释。
- `Coefficients/Assets/dsp-tables.json`、`_tools/PackDspTables.py`：统一系数表配置和资源生成流程，增加资源一致性校验。
- `Player/AudioPlayer.exe`：更新 NativeAOT 播放器，通过升频、定位、暂停恢复及输出一致性回归。

## 2026-10-15 升频并入 DSP 音效
- `DspSettingsControl`、语言资源：频谱增强更名为升频，移入音效页并缩短说明，复用原音频偏好。
- `PlaybackEngine`：升频受 DSP 总开关控制，切换时保进度重建并取消旧预加载；关闭时停止增强计算，保留歌曲范围选项。
- `Player/AudioPlayer.exe`：更新 NativeAOT 播放器。

## 2026-10-15 实时 PCM 频谱增强
- `External/AudioPlayer/AudioEnhancement`：增加 SIMD 频谱增强处理，在解码线程补偿延迟、排空尾部并在定位时重置信号历史。
- `External/AudioPlayer/Decode`、`Playback`：按源编码筛选；跳过 DSD/DoP/Atmos/多声道及 >48 kHz 源，共享输出按设备混音率（最高 192 kHz 的整数约数），独占/ASIO 请求源率 2 倍。
- `GeneralSettingsControl`、音频偏好和 IPC：新增关闭/仅有损/有损及低采样率无损设置，默认关闭，持久化并在当前位置重建播放。
- `PcmDecoder.ConvertOut`：仅在真正 EOF 时冲洗重采样尾部，修复低采样率转换提前冲洗导致的帧丢失。
- `Player/AudioPlayer.exe`：保持 NativeAOT 单文件发布，执行 AOT 性能、分配及实际输出回归。

# 功能变更记录

新条目加在最上方。

## 2026-10-14 移除 WorkingSetCompressor 工作集清理设置

- `Helper/WorkingSetCompressor.cs`：清空为占位注释；底层 `EmptyWorkingSet` / `SetProcessWorkingSetSizeEx` 仅把工作集页移入分页文件，并不会真正释放私有内存，运行时无效。
- `MainWindow.xaml.cs`、`View/MainPage.xaml.cs`：移除隐藏/关闭到托盘时按 `IsTrimOnHideEnabled` 触发的 `WorkingSetCompressor.TrimSelfAsync()`。
- `ViewModel/Pages/MusicBrowseViewModel.cs`：移除 `OnTrackStarted → TrimMemory` 路径与 `MemoryTrimThreshold` 阈值。
- `Services/SettingsActions.cs`、`ViewModel/AppViewModel.Settings.cs`：移除 `TrimNow` 命令及其暴露入口 `TrimNowCommand`。
- `State/GeneralPreferencesState.cs`、`State/PreferencesState.cs`、`Model/AppSettings.cs`、`Model/SaveSettings.cs`、`Services/SettingsCoordinator.cs`、`Services/SettingsSnapshotFactory.cs`、`Services/MusicDatabaseService.cs`：移除 `IsTrimOnHideEnabled` / `IsTrimAfterPlaybackEnabled` 字段、case 分支、持久化键与恢复赋值。
- `View/SubView/Settings/GeneralSettingsControl.xaml`：移除“隐藏窗口时释放内存”、“播放后自动释放内存”两个 `SettingsCard` 与“立即释放内存”入口卡。
- `Strings/{zh-CN,en,ja,de,es,ru,tr}/Resources.resw`：移除 `TrimOnHide(.Text|.Description)`、`TrimAfterPlayback(.Text|.Description)`、`TrimNow(.Content)`、`TrimNowLabel(.Text)` 共 6 条资源。
- 验证：`dotnet build` 报告 0 编译错误；构建退出码非零由 `MSBuild 服务器不可用` 与项目内重复 `PublishWithSatoriGC.Runtime.win-x64` 包引用引起，与本次改动无关。

## 2026-10-11 设置页桌面歌词模式切换入口

- `View/SubView/Settings/LyricsSettingsControl.xaml`：在桌面歌词段顶部新增模式选择卡，复用现有 `DesktopLyricsViewModel.Mode` 与 `EnumToStringConverter`，避免与托盘重复实现同一状态。

## 2026-10-11 保留播放资源修复并恢复托管 PCM 环

- `External/AudioPlayer/Interop/WasapiInterop.cs`：在成功、失败和异常路径释放设备名称的原生 `PROPVARIANT`。
- `External/AudioPlayer/Playback/LoudnessScanner.cs`：将扫描取消令牌传给 HTTP 解码器，中断阻塞打开并及时释放扫描锁和解码资源。
- `_tools/PlaybackSwitchRegression`：补齐 FFT 测试依赖，增加环样本等价、并发释放和真实 HTTP 响度取消回归。
- `_tools/AudioPlayerMemoryProbe`、`_tools/AudioPlayerSmokeTest/Program.cs`：支持长歌曲、可配置次数/间隔的真实切歌，记录 GC 暂停、实际延迟模式和 GC 类型，确认每次新会话推进。
- `Player/AudioPlayer.exe`：重新发布 win-x64 Release NativeAOT 产物，使用标准 GC、Interactive。

验证：本地 PCM 原生化试验已撤回，保留 P2 修复。326 项完整回归、16 项 HTTP/DSD 回归及发布 EXE 的切歌/无缝/FFT 检查通过；托管环 Interactive / SustainedLowLatency 各 200 次切歌通过，累计暂停 9.672 / 9.553ms、最长观察段 0.809 / 0.610ms。单次对照不证明稳定收益，详见 `_tools/AudioPlayerMemoryProbe/README.md`。

## 2026-10-10 独立播放进程启用 Satori GC
- `External/AudioPlayer/AudioPlayer.csproj`：添加 `PublishWithSatoriGC` SDK（`11.0.0-satori.37965325036.1`），NativeAOT 发布使用 Satori GC。
- `Player/AudioPlayer.exe`：重新发布 win-x64 Release 产物，供主程序打包部署。
验证：NativeAOT 发布、真实 WASAPI 共享输出冒烟测试及网络播放集成回归通过；未执行 ASIO/独占输出及长时间性能对比。

## 2026-10-09 修复播放封面原生资源持续增长
- `Helper/ImageHelper.cs`：文件、字节和默认封面统一解码为可显式释放的 `SoftwareBitmapSource`，取消或失败时释放临时 `SoftwareBitmap`。
- `Helper/ImageHelper.cs`：解码取消统一抛出 `OperationCanceledException`；最长边/固定宽缩放显式计算宽高，并按未旋转原始像素应用（与 WIC 及展示缓存语义一致，EXIF 旋转封面不被拉伸），字节路径恢复与缩略缓存一致的固定宽解码（窄图不上采样）。
- `Controls/ImageSwitcher.xaml.cs`、`Behaviors/FadeImageBehavior.cs`、`Behaviors/AlbumCoverBehavior.cs`：补齐切换、取消、卸载和异常路径的图片源所有权转移与释放。
- `Utils/CoverLoadQueue.cs`：修复创建者取消时残留 waiter 阻止共享请求取消的问题，并释放竞争失败的请求。
- `_tools/SmtcCoverUiRegression/Program.cs`：增加图片源类型、快速切歌、卸载和弱引用回收回归检查，并恢复最长边/固定宽限尺寸解码断言。

## 2026-10-08 修复长时间播放时封面资源持续增长
- `Controls/ImageSwitcher.xaml.cs`：切换、取消、卸载和动画结束时显式释放不再被控件持有的封面图片源。
- `Helper/ImageHelper.cs`、`Behaviors/FadeImageBehavior.cs`：解码失败或取消时清理临时图片源引用，释放可关闭的 WinRT 图片源。
- `Utils/CoverLoadQueue.cs`：封面解码队列改为有界并支持消费者取消，移除永久字符串驻留的缓存键。
- `Services/CoverPresentationService.cs`：过期或取消的系统媒体封面更新主动清空待发布的原图字节。

## 2026-10-07 任务栏音量图标支持点击静音
- `DesktopLyrics/DesktopLyricsWindow.xaml`：`TaskbarVolumeIcon` 外层套上按钮，命令复用 MainPage 音量弹层内静音按钮的 `VolumeSliderIconButtonChangedCommand`，尺寸样式对齐相邻切歌按钮，点击任务栏音量图标即可切换静音。

## 2026-10-07 任务栏封面图移入播放/暂停按钮
- `DesktopLyrics/DesktopLyricsWindow.xaml`：`TaskbarCoverImage` 移入 `TaskbarCoverPlayPauseButton` 内容，封面与播放图标同层，成为按钮实际内容。
- `Style/BtnStyle.xaml`：`TaskbarCoverPlayPauseButtonStyle` 模板在 `ContentPresenter` 之上新增 `StateOverlay` 状态层，PointerOver/Pressed/Disabled 压暗背景改画在该层，保持封面悬浮压暗与禁用置灰效果；封面随之获得按压缩放反馈。

## 2026-10-07 修复播放会话与 ASIO 输出退役时序
- `External/AudioPlayer/Playback/Session.cs`、`GaplessPreloader.cs`：会话清理等待解码线程完成后再继续无缝预载，避免旧会话资源与新会话重叠。
- `External/AudioPlayer/Interop/AsioHost.cs`：ASIO 初始化或回调超时后转入后台退役，等待驱动安全返回再释放驱动、回调表和隐藏窗口。
- `_tools/PlaybackSwitchRegression/Program.cs`、`ReviewFixTests.cs`：增加可单独运行的 ASIO 超时退役回归验证。

## 2026-10-06 修正深色主题封面按钮对比度
- `Style/BtnStyle.xaml`：深色主题任务栏封面按钮改用深色悬停背景和白色前景，避免出现亮底暗图标。

## 2026-10-06 最终确定任务栏封面按钮明暗映射
- `Style/BtnStyle.xaml`：Light 主题使用暗色悬停背景与白色前景，Dark 主题使用亮色悬停背景与黑色前景。

## 2026-10-06 修正任务栏封面按钮明暗主题映射
- `Style/BtnStyle.xaml`：交换任务栏封面按钮 Light/Dark 主题的悬停、按下和前景画刷，深色主题改用暗色叠层。

## 2026-10-06 修正切歌按钮可用状态回显
- `Services/PlaybackCommands.cs`、`DesktopLyrics/DesktopLyricsWindow.xaml`、`View/MainPage.xaml`：新增可通知的 `CanSwitch` 状态，任务栏和 MainPage 的上一首/下一首按钮显式绑定共享状态，并与命令执行守卫保持一致。

## 2026-10-06 统一任务栏媒体按钮样式与切歌命令状态
- `Style/BtnStyle.xaml`：新增 `TaskbarCoverPlayPauseButtonStyle`，任务栏封面按钮悬停状态与普通菜单按钮采用相反明暗方向，并保留主题资源适配。
- `DesktopLyrics/DesktopLyricsWindow.xaml`、`.xaml.cs`：频谱画布统一为 40×32，柱条水平居中；任务栏上一首/下一首改由共享命令的 `CanExecute` 驱动。
- `View/MainPage.xaml`：上一首/下一首移除重复的列表启用条件，与任务栏复用相同命令可用状态。

## 2026-10-06 修复任务栏频谱位置和幅度
- `DesktopLyrics/DesktopLyricsWindow.xaml.cs`：任务栏频谱柱条改为贴画布底部向上绘制，动态幅度加倍，恢复正确的底部视觉位置。

## 2026-10-06 修复任务栏控件绑定、单声道频谱显示与 FFT 生命周期
- `DesktopLyrics/DesktopLyricsWindow.xaml`、`.xaml.cs`：任务栏窗口显式初始化和关闭 `x:Bind` 跟踪，恢复播放、切歌按钮命令、音量双向滑块和图标状态；音量图标改为纯状态图标，不再额外弹出按钮。
- `DesktopLyrics/DesktopLyricsWindow.xaml.cs`：任务栏仅将双声道 FFT 快照合并为单声道频带绘制，并固定在中线以上显示，保留传输层双声道数据；封面播放按钮保持透明命中区域，仅悬停显示图标。
- `External/AudioPlayer/Playback/FftAnalyzer.cs`：FFT 工作数组和唤醒句柄改为启用时创建、停用时等待工作线程退出后释放；关闭桌面歌词或切换悬浮窗后不再持续生成 FFT。
- `External/BassPlayerIpc.Shared/PipeStateServer.cs`、`PipeStateClient.cs`、`Services/IpcService.cs`：FFT 管道缓存改为按需分配，停用时清除最新快照和大帧缓冲。
- `_tools/PlaybackSwitchRegression/FftTests.cs`、`_tools/AudioPlayerSmokeTest/Program.cs`：增加 FFT 停用释放、发布者收尾和真实管道启停回归入口。
- `AGENTS.md`：补充跨页面 MVVM、非激活窗口绑定初始化、AudioPlayer 发布和任务栏控件风格约定。
- 验证：共享协议、AudioPlayer 构建、AudioPlayer NativeAOT 发布和 FFT 生命周期回归通过；当前环境主 WinUI 构建未能完成 ResolvePackageAssets/MSIX 阶段，需在目标 Windows 环境复核。

## 2026-10-06 按 MainPage 统一任务栏音量交互并同步播放端
- `DesktopLyrics/DesktopLyricsWindow.xaml`、`.xaml.cs`：任务栏播放、上一首、下一首和音量控件改为命令/绑定驱动；音量滑杆复用 MainPage 的 `TwoWay` MVVM 绑定、静音/恢复命令和滚轮调节行为；歌曲信息悬停控制条固定为与封面相同的高度。
- `Player/AudioPlayer.exe`：发布包含 FFT 命令与双声道 FFT 输出的 NativeAOT 播放端，避免运行时继续使用旧播放进程导致频谱无数据。
- 验证：AudioPlayer NativeAOT 发布、XAML 结构与事件处理器静态检查通过；主 WinUI 构建仍受当前 SDK Workload resolver 环境限制。

## 2026-10-06 修复任务栏媒体控件交互与频谱刷新
- `DesktopLyrics/DesktopLyricsWindow.xaml`、`.xaml.cs`：封面播放按钮改为封面同尺寸、默认隐藏、移入显示且全状态透明；音量滑杆复用 `AppViewModel.Volume` 的 MVVM 双向绑定与现有播放器音量命令，并按实际状态回显。
- `DesktopLyrics/DesktopLyricsWindow.xaml.cs`：任务栏频谱在任务栏可见且选中本地曲目时保持请求，暂停时不产生新的 PCM FFT 帧；隐藏或关闭任务栏歌词时停止请求和界面刷新计时器。
- 验证：XAML 事件处理器与结构静态检查、共享协议/AudioPlayer/回归工具构建及 FFT 回归通过；主 WinUI 构建仍受当前 SDK Workload resolver 环境限制。

## 2026-10-06 重设计桌面歌词任务栏媒体控制布局
- `DesktopLyrics/DesktopLyricsWindow.xaml`、`.xaml.cs`：播放/暂停按钮集成到封面，上一首/下一首与音量滑杆在歌曲信息悬停时显示，原控制按钮区域改为双声道频谱可视化。
- `DesktopLyrics/TaskbarDesktopLyricsHost.cs`：同步任务栏媒体列宽度与新的封面、歌曲信息、频谱布局。
- 频谱效果在任务栏歌词可见且选中本地曲目时请求 FFT；暂停时不产生新的 PCM 帧，隐藏或关闭任务栏歌词时自动停用。
- 验证：XAML XML 结构检查通过；主 WinUI 构建受当前 SDK Workload resolver 环境限制，待 Windows 实机验收任务栏、DPI 与悬停交互。

## 2026-10-06 增加 AudioPlayer 双声道 FFT 数据通道
- `AudioPlayer`：从最终 PCM 渲染块异步计算双声道 FFT；DoP、Native DSD 和 Atmos IEC 61937 直通标记为不可用，不影响音频渲染线程。
- `BassPlayerIpc.Shared`、`IpcService`：复用状态管道传输可丢弃的最新 FFT 快照，并提供未来频谱效果可调用的启停接口。
- `_tools/PlaybackSwitchRegression/FftTests.cs`：增加双声道频点、元数据和关闭状态回归验证。
- 验证：共享协议、AudioPlayer、PlaybackSwitchRegression 构建通过；FFT 回归通过。

## 2026-10-06 修复普通歌词切换后点击跳转失效
- `Controls/Lyrics/LyricsControl.xaml`、`Controls/Lyrics/LyricsControl.xaml.cs`：按 `SimpleLyricsControl` 实例的加载/卸载重新绑定点击事件，避免切换高级逐字歌词后普通歌词重建时丢失跳转事件。

## 2026-10-06 改为复用 Win2D 画布并按激活状态惰性创建资源
- `PlayingDetailPage`：`NowPlayingCanvas`、动画文本和歌词宿主按需首次激活创建，后续通过激活属性暂停/隐藏渲染，避免开关设置时反复创建 `CanvasAnimatedControl`。
- `LyricsControl`、`AdvanceLyricsCanvasControl`：歌词宿主与高级歌词画布改为单实例，停用时隐藏并解绑总线和共享动画时钟，重新启用时恢复。
- `NowPlayingCanvas`、`AnimatedTextBlock`：背景着色器、图片解码、文本布局和画刷在控件首次激活且设备资源就绪后创建，真正关闭宿主时统一释放。
- `NowPlayingCanvas`：统一背景绘制、更新、替换和释放的生命周期锁，避免渲染回调持有旧原生对象时并发释放。
- 验证：AnimatedWin2dControls 项目构建通过（0 个错误）；待使用新构建运行进程复测工作集、私有内存、句柄和线程基线。

## 2026-10-06 修复着色器背景反复切换导致内存持续上升
- `ImageBackgroundRenderer`：将图片解码收敛为单一可取消后台循环，切换或卸载时取消在途 WinRT 操作并在其结束后释放同步资源，避免旧解码任务长期持有像素缓冲区。
- `ImageBackgroundRenderer`、`NowPlayingCanvas`：为图片位图和效果的绘制、设备重建与释放建立互斥生命周期，避免交换链切换期间并发释放原生资源。
- `NowPlayingCanvas`：复用图片背景和旋转网格渲染器，避免 `D2D1ResourceTextureManager` 仅能依靠终结器回收时因反复创建造成原生资源堆积；背景停用时停止解码，宿主关闭时统一释放缓存实例。
- 验证：`dotnet build WinUIMusicPlayer.csproj --no-restore -c Debug -p:Platform=x64`（0 个错误）。

## 2026-10-06 修复 Win2D 动画文本块开关与资源释放
- `PlayingDetailPage`：动画文本块的 `x:Load` 与普通文本替代视图的可见性改为 `OneWay`，开关切换即时更新；动态创建后重新应用当前文字特效。
- `AnimatedTextBlock`：卸载时解除画布事件、移除 Win2D 画布并释放文本布局、画刷和格式资源，避免反复切换留下原生资源。
- `CoverBackgroundSettingsControl`：移除动画文本与着色器背景开关已过时的“重启应用生效”说明。

## 2026-10-06 修复着色器切换与高级歌词即时生效
- `NowPlayingCanvas`、`PlayingDetailPage`：交换链重建或动态加载后重新应用当前曲目的调色板和封面，避免切换着色器后首曲目颜色/图像失真。
- `NowPlayingCanvas`、`AdvanceLyricsCanvasControl`、`LyricsRenderCoordinator`、`SimpleLyricsControl`：将 x:Load 卸载改为可复用的资源释放，保留最终关闭路径，避免重载后状态和原生资源失配。
- `LyricsControl`：高级逐字歌词与普通歌词的 x:Load 绑定统一为 OneWay，关闭背景图片时切换高级歌词立即更新。
- `LyricsSettingsControl`、`SettingsDialog`：移除“重启应用生效”提示。

## 2026-10-06 修复图片背景与高级逐字歌词的交换链冲突
- `PlayingDetailPage`、`NowPlayingCanvas`：保留 `MainWindow` 图片层持续渲染，补齐动态 Win2D 画布的歌词区域初始化，并统一无图模式的 OneWay 切换与资源释放。
- `NowPlayingCanvas`、`ImageBackgroundRenderer`：将图片背景作为全窗口背景渲染器，与高级歌词在同一个 `CanvasAnimatedControl` 交换链中绘制，避免把整窗图片错误裁剪到歌词区域。
- `PlayingDetailPage`、`BindUtils`：关闭着色器且启用高级逐字歌词并设置图片时，启用统一画布绘制图片与歌词；`MainWindow` 图片层持续保留，由统一画布覆盖详情页内容。
- `Strings/*/Resources.resw`：补充图片背景与高级逐字歌词组合时的行为说明。
- `CustomMicaSystemBackdrop`、`CustomAcrylicSystemBackdrop`、`ThemeStyleHelper`：补充系统支持检查、主题/窗口事件解绑和激活状态同步，不支持时回退透明材质，避免切换主题或窗口重建后残留旧控制器。

## 2026-10-05 任务栏歌词媒体按钮恢复默认按钮视觉
- `DesktopLyricsWindow`：将悬浮按钮专用的 Button 主题资源覆写（深/浅底色与悬停前景）从窗口根 `Grid.Resources` 收窄到 `ControlPanel.Resources`，任务栏媒体按钮不再继承覆写，恢复系统默认悬停/按下样式。

## 2026-10-04 重组桌面歌词自动隐藏设置并修复任务栏锁定图标
- `LyricsSettingsControl`：将桌面歌词自动隐藏改为 `SettingsExpander`，分别承载悬浮和任务栏模式两个 `SettingsCard`。
- `DesktopLyricsWindow`：任务栏子窗口不再依赖未触发的窗口级 `x:Bind` 初始化锁定 Glyph，改为随锁定状态显式刷新图标。

## 2026-10-04 分离桌面歌词的翻译与发音设置
- `LyricsPreferencesState`、`AppViewModel`、`DesktopLyricsViewModel`：新增独立的桌面歌词发音开关，桌面歌词翻译和发音只消费桌面歌词设置，普通歌词设置不再串联影响。
- `LyricsSettingsControl`、各语言 `Resources.resw`：新增桌面歌词发音显示开关。

## 2026-10-04 固定任务栏媒体区并支持自定义歌词宽度
- `DesktopLyricsWindow`、`LyricsSettingsControl`：固定任务栏左侧封面和媒体控件列宽，新增任务栏歌词宽度 NumberBox（240–2400 像素）。
- `TaskbarDesktopLyricsHost`、设置持久化：按歌词宽度计算默认任务栏边界，设置修改后立即调整已打开的任务栏歌词并保留用户解锁后的布局。
- 各语言 `Resources.resw`：补充任务栏歌词宽度设置的标题和说明。

## 2026-10-04 修复任务栏歌词交互与分模式显示
- `DesktopLyricsWindow`：任务栏模式改用静态歌词渲染，补齐封面异步加载，保持透明背景和紧凑高度；翻译／发音开关实时刷新并按行数压缩字号。
- `DesktopLyricsWindow`、`TaskbarDesktopLyricsHost`：播放控件显式转发到共享 `PlaybackCommands`，任务栏模式解锁后支持拖动、边缘缩放和相对位置/尺寸持久化，兼容任务栏居中布局。
- `DesktopLyricsViewModel`、设置持久化与播放详情设置页：悬浮和任务栏模式分别保存“播放详情页隐藏桌面歌词”开关，旧版单开关设置首次读取时迁移到两种模式。

## 2026-10-04 修复任务栏播放控件导致启动失败
- `DesktopLyricsWindow`：移除会被 WinUI 当作普通属性解析的 `x:Uid` 提示绑定，改为初始化后设置本地化 `ToolTipService.ToolTip`，避免创建桌面歌词窗口时崩溃。
- 各语言 `Resources.resw`：将播放控件提示改为无属性后缀资源键，并完成全语言校验。

## 2026-10-04 完善任务栏歌词媒体控件
- `DesktopLyricsWindow`：任务栏模式新增封面、曲名/艺术家/专辑信息和上一首／播放暂停／下一首控制组，复用现有封面加载队列与 `PlaybackCommands`。
- `DesktopLyricsWindow`：根据翻译、发音开关的实际行数自动压缩任务栏歌词字号，确保辅助歌词仍能同时显示。
- `TaskbarDesktopLyricsHost`：取消整窗鼠标穿透，保留歌词托管同时允许任务栏媒体控制交互。
- 各语言 `Resources.resw`：补充任务栏播放控件的本地化提示文本。

## 2026-10-04 重构桌面歌词宿主并接入任务栏模式

- `DesktopLyrics`：新增宿主接口与悬浮／任务栏模式，任务栏模式复用现有歌词渲染器并跟随 Explorer 重建；为后续壁纸宿主保留模式契约，不引入频谱和系统指标模块。
- `TrayViewModel`、`NotifyIconControl`、各语言资源：托盘菜单新增桌面歌词模式切换，并持久化当前模式。

## 2026-10-04 修复桌面歌词未接入发音轨

- `DesktopLyricsStyle`、桌面歌词两个渲染器：接入现有发音歌词快照与显示开关，桌面歌词按“发音、原文、翻译”顺序渲染，并随播放页发音开关即时更新。

## 2026-10-03 修复播放页翻译/发音切换时歌词滚动晃动

- `LyricsRenderCoordinator`：副行翻译／发音展开或收起期间锁定当前歌词的视口锚点，避免布局重算与滚动缓动同时追逐造成上下晃动；用户手动滚动时保留原有行为。
- `_tools/LyricsRenderRegression/MotionChecks.cs`：增加切换副行期间当前歌词锚点偏移回归断言。

## 2026-10-03 修复混合语言歌词开关按行生效

- `LyricsRomanizer`、`LyricsRefreshService`：发音生成和已有发音轨展示均按每行语言开关过滤，混合歌词不再被整首歌词的语言设置错误地短路或放行。
- `_tools/LyricsUnificationRegression/Program.cs`：增加生成发音轨与已有发音轨的混合语言开关回归用例。

## 2026-10-03 修复高级逐字歌词副行收起后透明度未重算

- `RenderLyricsLine`、`LyricsRenderCoordinator`、`LyricsAnimator`：副行翻译/发音的显示过渡期间持续按最新行位置重算透明度距离，副行收起后新进入可视区域的非当前行不再保持错误的透明状态。
- `_tools/LyricsRenderRegression/MotionChecks.cs`：增加翻译和发音同时关闭后可视行数量及非当前行透明度的回归断言。

## 2026-10-03 修复高级逐字歌词重绘后浮动效果丢失

- `RenderLyricsLine`、`LyricsLayoutManager`、`LyricsRenderCoordinator`、`CanvasLyricsRenderer`：重建逐字布局时按字符索引保留启用中的浮动过渡状态；窗口尺寸或高级歌词设置触发重绘后，当前字形继续保持浮动，关闭浮动时仍从零开始。
- `_tools/LyricsRenderRegression/FlowWaveWordExitChecks.cs`：增加播放中重排后浮动偏移保持的回归断言。

## 2026-10-03 混合语言歌词按行选择发音引擎

- `LyricsRomanizer`：整首语言仅作为无标记汉字行的默认值；每行独立识别假名、韩文和汉字，英语、数字、标点行不再生成重复发音，混合非拉丁脚本的单行交由用户发音轨处理。
- `_tools/LyricsUnificationRegression/Program.cs`：增加中、日、韩与拉丁文字混搭的音译回归用例。

## 2026-10-03 移植本地歌词音译引擎

- `LyricsRomanizer`：移植 lyric-romanizer 的整首脚本路由思路，接入本地普通话、粤语、日语和韩语音译；日语使用 IPADIC 读取汉字，缺少词典时保留可用的假名转换。
- `LyricsRefreshService`：用户发音轨优先；缺失时仅为当前显示快照生成发音，不写入数据库、一次性缓存或侧车文件。
- `WinUIMusicPlayer.csproj`、回归工具和第三方依赖说明：加入本地音译所需的 csharp-pinyin、csharp-kana 与 LibNMeCab/IPADIC。

## 2026-10-03 标签不明确时按歌词脚本判断发音语言

- `LyricsLanguagePolicy`、`LyricsRefreshService`：明确语言标签优先；缺少或不支持标签时按假名、韩文和汉字脚本判断，汉字无法确认粤语时默认普通话，只有 `yue` 标签启用粤语发音。
- `LyricsSettingsControl`、各语言资源：更新发音语言设置说明。

## 2026-10-03 按明确歌词语言控制用户发音轨

- `LyricsSettingsControl`、偏好状态与设置持久化：增加普通话、粤语、日语、韩语发音开关。
- `LyricsLanguagePolicy`、`LyricsRefreshService`：仅使用 TTML 明确语言标签；无标签或泛化 `zh` 不识别、不自动补取，避免把普通话和粤语混淆。
- `LrcService`、`LyricsOnlineSearch`、`LyricsRefreshService`：移除网易云在线音译和自动补取；发音只来自用户提供的 TTML 或独立发音 LRC，自动生成的预览结果不写入数据库。

## 2026-10-03 完善发音歌词分层与 TTML 导入

- `RenderLyricsLine`、`RenderLyricsAuxiliaryLayer`、`LyricsLayoutManager`：发音、原文、译文拆为独立渲染层，发音位于原文上方并按原文字号的 60% 显示，切换时同步过渡副行高度。
- `SimpleLyricsControl`：普通歌词按发音、原文、译文顺序布局，译文和发音隐藏时动画收缩行高。
- `LyricsParser.Ttml`：TTML transliteration 元数据和正文 `x-roman` 辅助轨独立导入 `PronunciationLrc`，即使存在外部译文也保留，并按源语言筛选发音轨。
- `CanvasLyricsRenderer`：桌面歌词的文本边界和阴影包含独立发音层。

## 2026-10-02 修复播放页翻译/发音开关文字垂直不居中

- `PlayingDetailPage`：译/音 两个文字开关按钮的 TextBlock 加 `TextLineBounds="Tight"`，行框改按字墨迹计算，ContentPresenter 居中的即为墨迹本身；修复 CJK 字形因行框上方空隙在按钮内偏低约 2px、与旁边齿轮/时钟图标不对齐的问题（实测与图标中心偏差从约 2 逻辑像素降到 1 物理像素内），对其他语言的 T/A 字母同样适用。

## 2026-10-02 增加发音歌词轨与显示开关

- `LyricsDocument`、歌词解析／存储／文件读取：支持独立的 `_Pronunciation.lrc` 逐行 LRC，按时间戳与原文对齐，并为旧数据库追加可空发音列。
- `MusicDetailsWindow`、普通／高级歌词控件：新增发音编辑页签和发音显示，翻译与发音可分别隐藏。
- `LyricsSettingsControl`、当前播放页底部播放栏：新增翻译／发音开关，状态持久化并即时同步到歌词渲染器；主界面播放栏不显示无歌词上下文的按钮。
- TTML transliteration 元数据：按正文行时间导入 `PronunciationLrc`；播放栏仅在当前播放页保留开关，普通／高级歌词轨道增加淡入淡出，发音字号为原文 60%。
- 普通与高级歌词切换翻译／发音时同步动画收缩或展开副行高度，后续歌词行随布局平滑移动，不再只淡出文字而保留空行。
- 修复高级歌词副行高度动画期间沿用旧 Win2D 文本缓存坐标导致主歌词被裁掉或只剩空白背景的问题；改用行级平移保持缓存稳定。
- `LyricScrollMotion`：FlowWave 保留未启动行的错峰等待；已有运动的行在重新排队时继续当前运动，避免错峰目标替换造成确定性停顿。

## 2026-10-01 优化 AnimatedTextBlock 循环间距分配

- `External/AnimatedWin2dControls/.../AnimatedTextBlock`：每个文本段布局准备只测量一次空格宽度，移除每行的拼接字符串和字符区域数组分配。

## 2026-10-01 修复 AnimatedTextBlock 循环间距未生效

- `External/AnimatedWin2dControls/.../AnimatedTextBlock`：显式使用尾部空格的布局宽度计算循环距离，修复重复文本仍然贴连的问题。

## 2026-10-01 调整 AnimatedTextBlock 循环间距

- `External/AnimatedWin2dControls/.../AnimatedTextBlock`：循环副本之间增加一个空格宽度，避免首尾文字贴连。

## 2026-10-01 改为 AnimatedTextBlock 单向循环滚动

- `External/AnimatedWin2dControls/.../AnimatedTextBlock`：悬停文字改为单向首尾相接滚动，使用相邻文本副本消除循环边界空白和反向回弹。
- `_tools/AnimatedTextRegression`：增加单向运动和完整文本宽度循环回归检查。

## 2026-10-01 修复 AnimatedTextBlock 悬停滚动启动延迟

- `External/AnimatedWin2dControls/.../AnimatedTextBlock`：鼠标进入后立即开始首段滚动，保留到达两端后的短暂停留。
- `_tools/AnimatedTextRegression`：增加悬停进入后首个时钟帧的即时滚动回归检查。

## 2026-10-01 修复播放页无歌词占位符缺失

- `LyricsLoader`：无歌词时生成一行仅用于展示的提示歌词，复用普通与高级歌词行的字体、字号和渲染效果。
- `LyricsPresentationService`：同步空歌词快照，避免新建歌词控件保留旧内容。

## 2026-10-01 清理歌曲属性中的大模型状态控件

- `MusicDetailsWindow.xaml`：移除翻译状态区域的固定高度容器和进度环，恢复歌词导出结果与编辑错误的原有文本布局。

## 2026-10-01 移除未发布的大模型歌词翻译界面

- `LyricsSettingsControl`、`MusicDetailsWindow`：移除设置入口、歌曲属性手动翻译按钮及相关对话框。
- `LlmTranslationService`：保留服务层总开关，确保旧配置不会触发 API 请求；默认配置继续保持关闭。

## 2026-10-01 修复手动大模型翻译后的保存状态

- `LyricsEditorViewModel`、`MusicDetailsWindow`：提交成功后不再因延迟绑定通知误报冲突；大模型翻译期间禁用保存操作，并显示可能耗时较长的提示。
- `LyricsEditorViewModel`：翻译期间若用户修改原文，丢弃过期结果，避免覆盖用户草稿。
- `MusicDetailsWindow`：将手动大模型翻译按钮移入歌词操作按钮组，与刷新按钮放在同一处。

## 2026-10-01 恢复歌词空状态提示

- `LyricsControl`：将“暂无歌词，请欣赏音乐”提示放在歌词容器根层，兼容普通和高级歌词渲染路径，并在歌词加载后自动隐藏。

## 2026-10-01 增加手动大模型歌词翻译

- `MusicDetailsWindow`、`LyricsEditorViewModel`：增加单图标手动翻译按钮，结果回填当前歌词草稿并复用现有保存流程。
- `LlmTranslationService`：自动和手动翻译统一记录一条 `Information` 触发日志；手动翻译允许覆盖译文并立即重试。

## 2026-10-01 自动识别大模型协议

- `LlmSettingsDialog`、`LlmSettingsViewModel`：移除协议下拉框，依据 API 地址自动选择 Anthropic 或 OpenAI 兼容协议。
- `LlmTranslationService`：保存和请求前重新归一化旧配置，避免 `/anthropic` 地址继续走 OpenAI 路径。

## 2026-10-01 修复大模型请求体序列化失败

- `Model/LlmSettings.cs`、`LlmTranslationService`：OpenAI 与 Anthropic 请求改用 System.Text.Json 源生成 DTO，兼容发布版禁用反射序列化的配置。

## 2026-10-01 修复大模型配置对话框和 Anthropic 兼容端点

- `LlmTranslationService`：Anthropic 兼容地址自动补齐 `/v1`，改进错误信息、空配置归一化，并将原文规范化为 LRC 后再翻译。
- `LyricsSettingsControl`、`LlmSettingsDialog`：设置页改为独立对话框，移除不可用的厂商模型列表请求，模型改为手工填写；保留清除系统密钥入口。
- `App.xaml.cs`：注册 `ILlmTranslationService`，使播放时自动翻译链实际接入服务。

## 2026-10-01 接入大模型歌词翻译

- `LlmTranslationService`、`Llm.json`：新增 OpenAI 兼容与 Anthropic 协议配置、思考强度和目标语言；API 密钥仅保存到 Windows PasswordVault，并提供清除密钥操作。
- `LyricsRefreshService`、`LyricsExporter`：播放加载歌词时自动翻译缺失的 LRC，先发布原文，成功后按数据库 revision 写回并生成 `_Translated.lrc` 侧车文件。
- `LyricsSettingsControl`、`LlmSettingsViewModel`、`Strings/*/Resources.resw`：新增歌词翻译设置界面。

## 2026-10-01 修复歌词边界进度和播放列表排序保存

- `BaseRenderLyrics.cs`：零时长逐字字符在起点边界返回确定的 0/1 进度，避免 NaN 进入 Win2D 裁剪。
- `PlayListViewModel.cs`、`PlayListPage.xaml`：连续拖拽排序合并并保存最后一次顺序，保存或其他歌单操作进行中时禁用继续拖拽。
- `_tools/LyricsRenderRegression`：补充零时长字符边界回归。

## 2026-10-01 对齐播放列表操作栏

- `PlayListPage.xaml`、`PlayListViewModel`：将编辑模式按钮和空状态可见性改为绑定状态，并统一操作栏按钮高度。
- `ToolUtils`、`AlbumPage`、`ArtistPage`、`FolderBrowsePage`、`PlayListPage`：复用带条件匹配的公共视觉树查询，移除页面内重复实现。

## 2026-10-01 调整播放列表悬浮操作

- `PlayListPage.xaml.cs`：编辑模式隐藏卡片上的全部悬浮按钮，普通模式恢复播放和更多按钮。

## 2026-10-01 修复播放列表页导航崩溃

- `PlayListPage.xaml.cs`：避免在 `SelectionMode=None` 时清空 `GridView.SelectedItems`，修复首次打开播放列表页触发 `0x8000FFFF` 的问题。

## 2026-10-01 播放列表编辑模式与批量管理

- `PlayListPage`、`PlayListViewModel`：新增编辑模式，保留悬浮播放按钮；编辑模式下支持多选、全选、批量删除和拖拽排序，普通模式点击卡片仍进入歌单详情。
- `PlayList`、`MusicDatabaseService`：为播放列表增加持久化排序字段，兼容已有数据库并以事务保存批量删除与排序结果。
- `Strings/*/Resources.resw`：补充编辑模式、批量删除和二次确认文本。

## 2026-10-01 修复发光退场后末字再次骤暗

- `LyricsAnimator.cs`、`RenderLyricsChar.cs`、`LyricsLineRenderer.cs`：记录视觉退场开始时的实际发光量，退场时同步降低发光层透明度与模糊半径，避免半径归零时叠加一份普通高亮字形，再切换为非当前行而骤暗；沿用已有曲线、逐字时间及退场状态清理。
- `_tools/LyricsRenderRegression`：加入完整《Paint It Black》旁挂夹具，真实 Win2D 对六处 black 的末字和前字做交接帧像素检查，覆盖明／暗文字及 4／8ms 采样；首次复现末字 alpha 总量下降约 48%，前字约 1%。
- 验证：六处交接像素及既有原生回归、主程序 Debug x64 构建通过（0 错误）；固定采样下首处末字变化由 48.13% 降至约 0.93%。完整播放器随真实音频的人工验收尚未执行。

## 2026-09-30 修复流波切句时末字重音突变

- `LyricsAnimator.cs`、`RenderLyricsLine.cs`：流波末尾长音节在已有 300ms 留白内保持视觉重音，切句后从当前状态沿同一行的传播延迟及退场时长回落；音乐索引、逐字填充与源时间不延长，真实长空档正常收尾，跳转／重排清理残留状态。
- `LyricsRenderCoordinator.cs`、`LyricsLineRenderer.cs`：独立保存视觉退场状态，末字退出完成前继续逐字绘制并随行模糊，复用现有原生效果，避免先变成普通高亮再切行；既有流波曲线和位移时序不改动。
- `_tools/LyricsRenderRegression/FlowWaveWordExitChecks.cs`：真实 Win2D 覆盖无留白／300ms 留白、长空档、共享退场、暂停、双向跳转、重排及完整样例 brave；常规样式提前收尾、桌面高光、短句与资源生命周期回归继续通过。
- 验证：修复前原生复现发光 4.999901→0、旧行全亮静止并等待 143ms；修复后原生回归、BetterLyrics 运动基线与 Debug x64 构建通过（0 错误）；完整播放器随真实音频的人工观感验收尚未执行。

## 2026-09-30 统一歌词优先级卡片布局

- `LyricsSettingsControl.xaml`：移除文件／来源优先级下拉框上方的序号标题，控件垂直居中并以箭头表示从左到右的优先顺序，消除标题造成的额外卡片高度；保留无障碍名称与原有交换逻辑。
- 验证：刷新生产 XAML 夹具后，真实 WinUI 编译绑定、顺序恢复／交换回归及主程序 Debug x64 构建通过（0 错误）。

## 2026-09-30 跳过逐字歌词中的空字与空行

- `LyricsParser.cs`、`LyricsParser.Ttml.cs`：忽略 QRC／KRC 空字标签和各逐字格式整行纯空白内容，避免空行触发切句或占用来源优先级；保留有效正文中的空格、词间停顿及有正文的零时长字，原文不改写。
- `_tools/LyricsUnificationRegression`、`LyricsRenderRegression`：覆盖重复空时间戳、逐字中间空字组、纯空白行、来源回退及真实 Win2D 切句／暂停／回拖，普通 LRC 空行继续沿用旧版忽略行为。
- 验证：修复前 13 项空字／空行断言失败；修复后 245 项核心回归、原生渲染回归及 Debug x64 构建通过（0 错误）；完整播放器随真实音频的人工验收尚未执行。

## 2026-09-30 恢复逐字歌词重构前的播放计时

- `LyricsRefreshService.cs`：恢复已有格式统一的 300ms 逐字提前量、分词音节边界、展示补尾和未知时长兜底，为末字重音动画保留回落时间；TTML 保留显式时间与重叠，源文件及数据库原文不改写。
- `LyricsParser.cs`：增强 LRC 缺少闭合标签的末字恢复零时长，避免补到下一句后改变原有播放节奏。
- `_tools/LyricsUnificationRegression`、`LyricsRenderRegression`：加入完整《The Story of Us》及执行重构前代码得到的 62 行冻结基线，真实 Win2D 验证 brave 在 157681ms 切句前完成填充、缩放／发光／字浮回落和回拖。
- `docs/LyricsRefactorBehaviorAudit.md`、`LyricsUnificationPlan.md`：逐项记录重构前后播放、来源、翻译、迁移、保存、导出、统计及生命周期差异，明确旧格式展示兼容与 TTML 源时间的边界。
- 验证：修复前 10 项播放兼容断言失败；修复后 202 项核心、29 项提供方／加载／封面回归、主界面与桌面原生回归及 Debug x64 构建通过（0 错误）；完整播放器随真实音频的人工验收尚未执行。

## 2026-09-30 歌词文件与来源优先级组合设置

- `LyricsSettingsControl.xaml`、`SettingsViewModel.cs`：文件顺序改为四个优先级下拉框，选择已占用格式时交换两项；新增文件／数据库的两个来源优先级下拉框，统一由偏好状态驱动。
- `LyricsPreferencesState.cs`、`PreferencesState.cs`、`AppSettings.cs`、`SaveSettings.cs`、设置保存／恢复服务：持久化来源顺序，保留旧文件排序及默认文件优先行为。
- `LyricsRefreshService.cs`：按来源顺序使用有效歌词，无效或缺失时回退；数据库优先命中时跳过本地／WebDAV 文件读取，一次性播放使用已保存缓存；保留用户清空与在线搜索取消规则。
- 七种语言资源、`_tools/LyricsUiRegression`、`LyricsUnificationRegression`、`SettingsPersistenceRegression`：补充本地化、编译绑定、实际文件／SQLite 回退和设置兼容性检查。
- 验证：120 项歌词核心回归、真实 WinUI 下拉框绑定／交换、设置 JSON 往返、七种语言资源检查及 Debug x64 构建通过（0 错误）；完整播放器设置页目视验收和真实 WebDAV 服务器验证尚未执行。

## 2026-09-30 修复句间空档中歌词高光提前消失

- `LyricsRefreshService.cs`、`LyricLine.cs`：派生独立的展示高光终点，空档保持到下一次入句，末行保持到歌曲结束；原文、实际行尾及逐字时间不变，保留同起点多行和合法重叠。
- `RenderLyricsLine.cs`、`LyricsAnimator.cs`、`LyricsSynchronizer.cs`、`LyricsRenderCoordinator.cs`、`CanvasLyricsRenderer.cs`：主界面和桌面歌词统一使用展示边界控制高光，修复空档内回拖仍保留其他行的问题；逐字进度沿用真实时间，短句流波处理不变。
- `_tools/LyricsUnificationRegression`、`LyricsRenderRegression`：覆盖真实文件／SQLite 迁移投影和《Unchained》长空档，真实 Win2D 像素及桌面窗口验证切句、暂停、拖动和重叠。
- 验证：修复前 83.675 秒的原生高光断言失败；修复后 92 项歌词回归、主界面／桌面原生渲染、流波／短句回归和 Debug x64 构建通过（0 错误）；完整播放器随音频的人工验收尚未执行。

## 2026-09-30 逐字歌词流波节奏对齐 BetterLyrics

- `LyricScrollMotion.cs`、`LyricScrollTiming.cs`、`LyricsRenderCoordinator.cs`：流波从可见区顶部逐行传播，等待新目标时保持位置并保存速度，起动延迟重新计时，对齐 BetterLyrics `dad48ab9`；保留短句削弱／关闭错峰和稳定弹簧响应。
- `LyricsAnimator.cs`、`ValueTransition.cs`：位移、缩放、模糊和透明度共用逐行时序，修正延迟帧位置及多段索引，避免初始透明行反复重启延迟；桌面单行歌词沿用原路径。
- `_tools/LyricsEasingRegression`、`LyricsRenderRegression`：覆盖延迟接续、首段等待、多段过渡、真实 Win2D 逐帧效果同步、短句与跳转／重排。
- 验证：与 `dad48ab9` 的真实运动类数值对照、CPU 回归、真实 Win2D 效果同步／生命周期回归及 Debug x64 构建通过（0 错误）；完整播放器的人工观感对比尚未执行。

## 2026-09-30 修复 CR 换行的 LRC 被合并为一行

- `Services/Lyrics/LyricsParser.cs`：格式检测与解析统一识别 CR、LF、CRLF；修复 CR 下的 offset 和 KRC 翻译元数据移除，旧缓存直接重新解析，LRC 原文保持不变。
- `_tools/LyricsUnificationRegression/LineEndingChecks.cs`：以完整 65 行样例覆盖四种换行、翻译与导出往返，验证真实本地歌词文件、JSON 缓存和 SQLite 旧文档的播放展示投影。
- 验证：修复前样例仅解析为 1 行，修复后 78 项回归及 Debug x64 构建通过（0 错误，1738 个警告）；两个历史 TTML 外部附件未提供，跳过其 4 项检查，完整播放详情页尚未实机目视验收。

## 2026-09-30 修复歌词审查发现的保存、恢复与清空问题

- `LyricsEditorViewModel.cs`、`LyricsRepository.cs`：元数据保存保留未修改的旧歌词、来源及诊断；恢复旧候选先显示原始文本，转换失败仍可编辑修复。
- `MusicDatabaseService.Metadata.cs`、`PendingMetadataWrite.cs`、`ToolUtils.cs`：无法解析且未修改的歌词不阻止标签写入，队列重启后仍保留文件已有歌词；显式清空继续清除标签。
- `LyricsCacheStore.cs`、`OneShotLyricsCache.cs`、`LyricsRefreshService.cs`、`OneShotPlaybackService.cs`：一次性缓存记录用户来源，清空后不再自动补回，入库后保留该意图；手动刷新与旧缓存兼容。
- `_tools/LyricsUiRegression`、`LyricsUnificationRegression`、`FolderScanRegression`：补充对应失败场景、真实 JSON／SQLite 往返与队列重启检查；`docs/LyricsUnificationPlan.md` 同步固定页签名称及修复边界。
- 验证：修复前新增 WinUI 场景稳定失败，修复后通过；49 项核心检查、扫描／标签队列回归、真实 ATL 标签保留／清空往返、七种语言资源检查与 Debug x64 构建通过（0 错误，389 个警告）。

## 2026-09-29 移除额外引入的压缩／加密歌词文件导入

- `LyricsFilePolicy.cs`、`WebDavLibraryService.cs`：移除 KRC 解密解压、十六进制 QRC 解密及自动识别入口，本地和 WebDAV 仅按文本读取歌词；在线提供方原有解码保持不变。
- `_tools/LyricsUnificationRegression`、`docs/LyricsUnificationPlan.md`：删除对应压缩／加密夹具和检查，更新功能范围说明。
- 验证：剩余 44 项歌词核心回归及 Debug x64 构建通过。

## 2026-09-29 修复快速切歌时歌词缓存释放竞态

- `LyricsLoader.cs`：恢复 500 ms 防抖，快速切歌仅加载最后一首；等待、在途请求和迟到缓存均受切歌／退出取消保护。
- `LyricsRenderCoordinator.cs`：UI 只提交最新托管快照，渲染帧边界统一替换歌词并回收旧 Win2D 缓存；绘制与关闭清理互斥，暂停重绘也能接收新歌词，清除旧歌曲的索引和滚动状态。
- `_tools/LyricsCoverRegression`、`_tools/LyricsRenderRegression`：补充防抖、迟到结果及真实 CanvasAnimatedControl 帧内资源存活、快速发布和关闭检查。
- 验证：修复前原生帧内缓存存活检查稳定失败；修复后 3 轮各 300 次发布、暂停重绘、空歌词和带待发布内容的关闭通过，加载／取消与滚动回归、Debug x64 构建通过。完整音频切歌及用户设备仍需实测。

## 2026-09-29 调整歌词编辑页签与恢复按钮布局

- `MusicDetailsWindow.xaml`、`LyricsEditorViewModel.cs`、七种语言资源：页签固定为“歌词／翻译”，移除标题的格式检测；空状态和错误消息折叠，恢复旧 LRC／KRC 与写入文件按钮放在同一底栏。
- 验证：Debug x64 构建、现有 WinUI 编译绑定与编辑冲突回归、七种语言资源键检查通过；完整音乐详情窗口的底栏尚未实机目视验收。

## 2026-09-29 统一歌词存储、迁移与 TTML 支持

- `Model/LyricsDocument.cs`、`Services/Lyrics/`：原文保留实际格式，翻译统一为独立逐行 LRC；不增加 Language、不推断同文件双轨 LRC。
- `LyricsRepository`、`MusicDatabaseService`、`OneShotLyricsCache`：新增版本化存储和条件保存；旧候选整对迁移，保留旧表、一致性备份与有界缓存恢复副本，支持后台续迁和编辑冲突诊断。
- `LyricsParser`、`LyricsRefreshService`、`WebDavLibraryService`：接入 issue #27 的行／词 TTML、独立译文和四种文件优先级；损坏文件回退，有效内容优先展示，自动搜词按提供方记录结果并可取消。
- `MusicDetailsWindow`、`LyricsEditorViewModel`、设置与七种语言资源：四个歌词内容区合并为两个，支持旧候选恢复和按格式导出；原文与 `_Translated.lrc` 分别保存，失败时回滚并保留备份。
- 扫描、标签队列、音频转换和 USB 导出统一使用新文档；标签与 USB 使用兼容 LRC，标签队列保留旧快照；播放次数移至已确认开始的播放路径，歌词重载不再计次。
- 验证：Debug x64 构建、47 项歌词核心检查、真实 SQLite／文件锁、网络取消／搜索状态、扫描／标签队列、播放导航／远程恢复、设置／共享状态回归通过；隔离 WinUI 编译绑定与 UI Automation 输入保存通过。TTML 附件实测 27 行原文／27 行翻译，逐词版保留 450 片段。
- 兼容性：默认顺序保持 KRC → QRC → LRC，并追加 TTML；旧版无法看到新版编辑，降级后旧行变化会报告冲突。未操作用户实际数据库；完整音乐库升级与真实设备播放仍需发布前验收。

## 2026-09-28 修复单曲播放列表曲终停播

- `PlaybackCommands.cs`、`BassPlayerCommandService.cs`、`PlaybackCoordinator.Gapless.cs`：列表循环和随机循环在队列仅有一首歌时允许自然结束后重新播放该曲，并为本地播放预载同一首歌；手动切歌及多曲候选规则保持原样。
- `_tools/PlaybackNavigationRegression/Program.cs`：覆盖两种模式的曲终续播、无缝切换和手动导航边界。
- 验证：播放导航及真实 WinUI Dispatcher 回归、Debug x64 与禁用 MSIX 打包的 Release x64 构建通过；标准 Release 打包因本机缺少 `mspdbcmf.exe` 未完成。

## 2026-09-27 关于页版权年份改为动态

- `AboutSettingsControl.xaml`、`AboutSettingsControl.xaml.cs`：两处 `© 2026 Sennpei Studio` 硬编码改为 `x:Bind` 函数绑定，运行时取 `DateTime.Now.Year`，跨年无需发版更新。

## 2026-09-27 合并关于页缓存设置并统计缓存总量

- `AboutSettingsControl.xaml`：WebDAV 播放缓存并入同一个“缓存”展开卡片，移除独立控件和重复路径；保留位置、播放缓存开关/上限及两种清理入口。
- `CacheSizeCalculator.cs`、`WebDavSourcesViewModel.cs`：汇总当前缓存位置的网络封面、封面子目录及 WebDAV 子目录（含未完成下载），按容量显示 B/KiB/MiB/GiB；后台串行统计，换目录丢弃旧结果，清理后刷新。
- `Strings/*/Resources.resw`：七种语言区分封面与播放缓存清理按钮；用户原始音乐文件不计入，已有清理范围保持不变。
- 验证：x64 构建、缓存计数/目录切换/清理刷新/退出回归及七种语言资源键静态检查通过。

## 2026-09-27 修复封面缓存失败时丢失可用封面

- `ImageSwitcher.xaml.cs`、`ImageHelper.cs`：展示缓存生成或解码失败时直接读取原图，按 EXIF 方向限制最长边 1536px，取消不触发兜底。
- `CoverPresentationService.cs`、`SystemMediaControlsService.cs`：展示缓存失败保留原图，文件不可用时使用已取得的封面字节；正常热缓存仍只传路径，兜底沿用切歌取消与退出屏障。
- `_tools/SmtcCoverRegression`、`_tools/SmtcCoverUiRegression`：增加缓存发布/替换失败、原图写入及打开失败、限尺寸解码、字节兜底、取消与退出回归。
- 验证：主项目 x64 构建、真实 WIC/SMTC 与 WinUI 控件/展示管线回归通过；未进行完整播放器及系统媒体面板的人工视觉验证。

## 2026-09-27 SMTC 与详情页共享高分辨率封面

- `PlaybackCoverImage.cs`、`ImageSwitcher.xaml.cs`、`ImageHelper.cs`：详情页与 SMTC 共用高分辨率封面文件，大图按比例限制最长边 1536px，小图不放大；串行生成并原子发布缓存，直接从文件流解码。
- `CoverPresentationService.cs`、`SystemMediaControlsService.cs`、`ReadOnlyMappedStream.cs`：热缓存避免读取原图大数组；SMTC 克隆共享文件页，UI 队列只保留路径，清空缓存不破坏在途读取，退出等待全部更新并释放流。
- `ToolUtils.cs`、`WebDavLibraryService.cs`：高分辨率缓存纳入启动保留、远程容量裁剪和清理。
- 验证：真实 WIC/SMTC 与 ImageSwitcher 回归通过，覆盖 JPEG 方向、PNG 透明度、取消、快速切歌、删除缓存和退出；1536px 噪声测试图热提交的托管分配约 7.42MB → 40KB/次，10 次文件流提交无 GC，仅代表此路径；完整系统媒体面板外观与整机 GC 停顿未测。

## 2026-09-27 修复 1.2.9.0 以来审查问题并优化无缝预载

- `PlaybackEngine.Gapless.cs`、`GaplessPreloader.cs`：按剩余实际播放时间 10 秒延迟创建待播会话，未知时长提前准备；单个工作任务合并过期计划，统一迟到会话与退出清理，PCM 环容量不变。
- `PlaybackEngine.cs`：普通 DSP、设备校正及试听更新当前与待播会话，避免重复销毁/解码/分配；倍速、seek、暂停、输出重建及关闭无缝仍使准备失效。
- `PlaybackQueueState.cs`、`PlaybackCoordinator.Gapless.cs`、IPC：队列版本缓存候选，已确认计划不轮询重发；提交失败退避，取消回执确认曲目身份后再替换，保护手动选曲及迟到通知。
- `FFmpegAudioConverter.cs`：重采样器重建失败释放新原生上下文；`WebDavRegression.csproj` 改用完整共享 IPC 项目，修复回归工具缺失依赖。
- `TempoProcessor.cs`：明确输入帧、输出帧及搜索窗口命名；`Player/AudioPlayer.exe` 同步 NativeAOT 产物，存量偏好保持不变。
- 验证：317/317 播放回归、导航/远程/WebDAV TLS 回归、真实 WinUI 调度及主程序构建；NativeAOT 在真实 WASAPI 共享输出通过 0.25× / 5× 无缝衔接、暂停恢复与退出。未实测 ASIO/独占硬件及完整主界面交互。

## 2026-09-27 修复展开图片背景设置时闪退

- `GeneralSettingsControl.xaml`：将背景错误 InfoBar 移到 SettingsExpander.Items 外，避免展开时应用 SettingsCard 样式导致 COMException；无错误时隐藏提示。
- `_tools/AppearanceUiRegression`：直接提取生产 XAML，在真实 WinUI/Toolkit 模板中复现原异常并验证展开、反复折叠/展开及错误提示显示/隐藏；主程序构建通过。

## 2026-09-27 主窗口图片背景与倍速默认选择

- `MainWindow.xaml`、`Controls/WindowBackgroundImage.cs`：新增铺满窗口的自定义图片背景与 0–100 模糊；按需读取、限制解码尺寸，换图/清除/退出释放合成资源，缺失或损坏图片回退原窗口材质，高对比度下隐藏图片。
- `GeneralSettingsControl.xaml`、`AppViewModel.WindowBackground.cs`、设置状态/保存链路、`Strings/*`：常规设置新增选择/清除图片和模糊滑块/数值输入；保存路径与模糊值，旧设置保持原背景，默认模糊 20；补齐七种语言独立资源键。
- `DspSettingsViewModel.Playback.cs`：绑定初始化直接读取已保存倍速，恢复偏好期间忽略临时选择写回；无设置时默认选中 1×，保留已有档位和旧自定义倍速。
- 验证：主程序构建、真实 WinUI 倍速绑定/图片合成与生命周期回归、设置持久化及七种语言资源检查；完整设置页、图片选择对话框与系统高对比度切换未做人工验证。

## 2026-09-27 固定倍速档位

- `DspSettingsControl.xaml`、`DspSettingsViewModel.Playback.cs`：倍速改为不可编辑下拉框，提供 0.25、0.5、0.75、1、1.5、2、3、4、5×；避免显示浮点尾数，旧自定义倍速保留至用户重新选择。
- `DspSettings.cs`、`PlaybackSnapshots.cs`、`RemotePlaybackService.cs`、`TempoProcessor.cs`：播放与遥测范围扩展为 0.25–5×，调整分析缓冲容量；同步七种语言说明及播放端产物。
- 验证：主程序与 NativeAOT 构建通过；九档真实解码时长、音调和 seek 重置通过；0.25× / 5× 的真实 WASAPI 无缝切歌、暂停恢复通过，七种语言取词键静态检查通过。设置页外观未做人工验证。

## 2026-09-27 无缝播放、保调倍速与动态压限

- `External/AudioPlayer/Playback`：预载下一首兼容本地 PCM，在同一输出回调内无停顿衔接；取消、暂停、seek、格式回退与退出保留明确的会话所有权。
- `Services/PlaybackCoordinator.Gapless.cs`、IPC：按真实队列及循环模式预载，带身份的切歌通知/进度同步曲目、歌词和统计；取消确认处理已经开始的切歌，手动选曲优先。
- `TempoProcessor.cs`、`DynamicsProcessor.cs`：加入 0.5–2× 保调倍速、声道联动软拐点压缩、补偿增益及 −1 dBFS 采样峰值限幅；进度与网络遥测按原曲时间计量。
- `DspSettingsViewModel`、`DspSettingsControl.xaml`、`Strings/*`：新增设置并保存偏好，补齐七种语言的独立资源键；旧配置默认 1×、压限关闭、无缝开启。不能 seek 的网络流与位流不启用倍速。
- `Player/AudioPlayer.exe`、共享协议：NativeAOT 产物同步更新；管道握手 v3，主程序与播放端须一同部署，DSP 设置兼容旧版本。
- 验证：313 项播放回归通过，另通过偏好持久化、远程恢复、真实 WinUI 调度及 NativeAOT + WASAPI 共享输出测试；九个新增取词键覆盖七种语言。尚未实测 ASIO/独占硬件及设置页视觉布局。

## 2026-09-27 AudioPlayer IPC 统一为持久 Named Pipe

- `External/BassPlayerIpc.Shared`：移除命令、进度、DSP 和设备校正的 MMF/信号量实现；统一版本化分帧、实例握手、有序确认、有界队列与取消/迟到响应的缓冲所有权。
- `External/AudioPlayer/PlayerIpcService.cs`、`StreamingServer.cs`、`Services/IpcService.cs`：常规命令与流媒体控制独立执行，进度/DSP 推送到本地缓存；关键通知保序，断开及退出等待在途 I/O 后释放资源。
- `External/BassPlayerIpc.Shared/Streaming.cs`、`Services/RemotePlaybackService.cs`：流媒体控制复用持久连接，分离状态查询、准备、seek/refresh 与播放控制；会话停止时关闭连接，不自动重放失败命令。
- `Player/AudioPlayer.exe`、播放端说明文档：更新 NativeAOT 分发产物；主程序与播放端必须同时更新，不兼容旧 MMF 传输，存量音频设置保持原格式。
- `_tools/PlaybackSwitchRegression`、`AudioPlayerSmokeTest`、`RemotePlaybackRegression`：迁移 IPC 用例并覆盖分帧、超时/取消、队列背压、跨进程快照与断开退出；305 项播放回归、远程恢复回归、真实 NativeAOT HTTP/DSF 集成及 WASAPI 共享输出冒烟通过。未执行 WinUI 交互、ASIO/独占硬件验证。

## 2026-09-26 旋转网格背景模糊随窗口尺寸缩放

- `External/AnimatedWin2dControls/AnimatedWin2dControls/Renderer/Background/RotatingMeshBackgroundRenderer.cs`：模糊半径按画布面积的平方根（几何平均边长）同比缩放，以 1920×1080 时的原有效果为基准，避免小窗口过度模糊；横竖屏同面积下模糊强度一致，按宽度缩放会导致竖屏相对失准。裁切、网格和其他渲染参数保持不变。

## 2026-09-26 修复 OpenList 网盘歌曲误报变化及保存来源卡顿

- `Services/WebDav/WebDavTransport.cs`、`RemoteResourceVersion.cs`、`HttpRangeReadStream.cs`、`RemoteReadSession.cs`：区分 DAV 目录与重定向下载资源的版本，修复播放、标签及封面读取误报“远程文件已变化”；在同一读取中继续校验下载 ETag、修改时间和长度，缺 ETag 不再误判 Range 不支持。
- `Services/WebDav/RemoteReadSession.cs`：下载版本无法对应目录强版本时停止自动缓存补全且不发布音频磁盘缓存，保留有界内存播放及定位，避免把直链数据错误归入目录版本缓存。
- `Services/WebDavLibraryService.Sources.cs`、`WebDavLibraryService.cs`：凭据和数据库保存移到后台；新增来源由扫描批次发布曲目，省去保存时整库刷新；通知回到 UI 线程，退出等待在途保存且抑制迟到通知。
- `_tools/WebDavRegression`、`_tools/WebDavSaveUiRegression`：增加重定向版本/长度/Range 回归及真实 WinUI 凭据保存、UI 心跳、失败和退出收尾验证；真实 OpenList 目录 77 首元信息全部通过，抽样验证标签、封面、音频字节及实际 AudioPlayer 解码和定位。

## 2026-09-25 播放进度条右侧改显剩余时间

- `Services/PlaybackProgressService.cs`：滑块右侧文本由总时长改为剩余时间（总时长 − 当前进度，倒数归零），`curMs` 越过 `totalMs` 时钳到 0；SMTC 时间线仍上报总时长。
- `State/PlaybackState.cs`、`ViewModel/AppViewModel.cs`：`TotalTimeText` 更名 `RemainingTimeText`，初始值不变。
- `View/MainPage.xaml`、`View/PlayingDetailPage.xaml`：`PlayTimeTextBlock`/`PlayTimeTextBlockPlayingDetail` 绑定改指 `RemainingTimeText`。

## 2026-09-25 修复来源探活误停播放及待播期间暂停失效

- `ViewModel/Pages/WebDavSourcesViewModel.cs`：来源状态通知只更新来源展示，播放服务继续负责真实断流的停止与自动恢复，完整缓存播放不再被探活失败打断。
- `Services/PlaybackCommands.cs`：播放栏切换按钮实际请求暂停时取消待播选择，避免迟到的 WebDAV 探活再次启动歌曲。
- `_tools/PlaybackNavigationRegression`：覆盖来源通知、断流后自动切歌及探活期间暂停的交互回归。

## 2026-09-25 修正播放进度条滑块端点裁切

- `Style/SilderDictionary.xaml`：移除滑块负边距，使其留在 Slider 行程内；将轨道与已播放段对齐到滑块中心，修正两端显示。

## 2026-09-25 修正 WebDAV 续播时进度条短暂归零

- `Services/PlaybackCoordinator.cs`、`Services/BassPlayerCommandService.cs`：断流后的队列恢复耗尽时保留当前进度和失败状态，停止播放器时不清空进度条。
- `Services/RemotePlaybackService.cs`、`ViewModel/Pages/WebDavSourcesViewModel.cs`：来源离线导致会话停止后继续向进度轮询提供最后位置，续播会话接管后再切换快照；明确停止仍清除保留状态。
- `_tools/PlaybackNavigationRegression`、`_tools/RemotePlaybackRegression`：验证恢复耗尽、来源停止与显式停止时的进度行为。

## 2026-09-25 修复 WebDAV 断流后播放从头开始

- `Services/RemotePlaybackService.cs`、`Services/PlaybackCoordinator.cs`、播放命令入口：保留断流前最后一次解码进度，连接恢复后点击播放恢复同一首的当前位置；主动重新选曲仍从头开始。
- `External/BassPlayerIpc.Shared/Streaming.cs`、`External/AudioPlayer/Playback/PlaybackEngine.Streaming.cs`、`Player/AudioPlayer.exe`：准备远程流时携带起播位置，在解码器就绪前完成定位，并同步更新发布用播放器。
- `_tools/RemotePlaybackRegression`、`_tools/StreamingRegression`：覆盖断网、重连、恢复进度和主动选曲语义。

## 2026-09-25 修正播放进度条两侧时间文字对齐

- `View/MainPage.xaml`、`View/PlayingDetailPage.xaml`：移除时间文字的 6 px 下边距，使其与紧凑进度条的轨道垂直居中。

## 2026-09-25 收紧播放进度条垂直占位

- `Style/SilderDictionary.xaml`、`View/MainPage.xaml`：播放进度条模板高度从 44 px 收至 24 px，并收紧主播放栏最小高度，缩小两处进度条下方的留白。

## 2026-09-25 修正播放进度条外观并撤回不准确的缓冲显示

- `Style/SilderDictionary.xaml`、`View/MainPage.xaml`、`View/PlayingDetailPage.xaml`：恢复 HyPlayer 的 12 px 圆形滑块和中性色轨道，对齐两侧时间文字。
- `Services/RemotePlaybackService.cs`、`State/PlaybackState.cs`、`ViewModel/AppViewModel.cs`：撤回以解码器待播帧绘制的缓冲亮段；断网后解码仍可能消耗已下载字节，现有链路缺少可靠的下载字节到播放时间映射，避免误示网络缓冲。

## 2026-09-25 播放进度条移植 HyPlayer 布局并显示网络缓冲

- `View/MainPage.xaml`、`View/PlayingDetailPage.xaml`、`Style/SilderDictionary.xaml`：进度条采用已播时间、强调色滑块、总时长的三段布局；轨道叠加低亮度的网络缓冲进度。
- `State/PlaybackState.cs`、`ViewModel/AppViewModel.cs`、`Services/PlaybackProgressService.cs`、`Services/RemotePlaybackService.cs`：从远程状态的当前位置与已解码时长计算缓冲终点，按会话代次发布到 UI；选曲、失败和停止时清除旧缓冲。

## 2026-09-25 新增土耳其语界面

- `Strings/tr/Resources.resw`：新增土耳其语资源 783 条，键集合与 en 完全一致，占位符逐条校验无差异。
- `App.xaml.cs`：系统语言检测链新增 `tr` 分支，系统语言为土耳其语时自动切换应用语言。

## 2026-09-25 协议同意记录迁至文档目录

- `Services/AgreementAcceptanceStore.cs`：`agreement.json` 从本地应用数据目录（MSIX 下被虚拟化重定向，部分用户环境无法读写）迁至 `Documents\OriginalSoundPlayer\Agreement`，与数据库/设置同根；不回退读取旧位置，升级后存量用户需重新确认一次协议。
- `Legal/legal.zh-CN.json`、`Legal/legal.en.json`：隐私文档中的存储位置声明同步更新。

## 2026-09-25 WebDAV 扫描无可见变更不再整库重建；本地来源行图标对齐

- `Services/MusicDatabaseService.WebDav.cs`：目录批次提交返回可见新增数（新插入 + 缺失复现）；目录/来源收尾标记返回本次转入缺失的行数（`Missing` 条件收紧为仅 0→1）。
- `Services/WebDavLibraryService.cs`：目录阶段结束的整库重载改为仅在存在可见增删时执行，服务端无变化时不再重建曲目列表（消除启动自动扫描结束时的一次闪烁）。
- `View/AddFolderPage.xaml`：本地文件夹行的重扫/移除按钮改为 34×34、图标字号 16、面板 Spacing 2，与 WebDAV 来源行一致。

## 2026-09-25 消除 WebDAV 启动扫描列表闪烁并常驻来源曲目数

- `Services/WebDavLibraryService.cs`：扫描批次发布不再逐批 `NotifySongsSourceChanged`（原先每个目录/每 64 首/每 16 条元数据整表 Reset 曲目列表，启动自动扫描期间持续闪烁），新增曲目沿用本地扫描的增量追加口径；元数据阶段实际写入后收敛一次排序与各页投影。
- `Services/MusicDatabaseService.WebDav.cs`：新增按来源统计可见远程曲目数（`Missing = 0`）的查询。
- `ViewModel/Pages/WebDavSourcesViewModel.cs`、`View/SubView/WebDavSourcesControl.xaml`：WebDAV 来源行常驻显示曲目数（与本地文件夹行同款式、复用 `FolderNumberOfSongs` 文案），加载时填充、扫描结束（完成/失败/取消）后刷新。

## 2026-09-24 分离 WebDAV 选中状态、缓存可播放性与断流恢复

- `PlaybackState.cs`、`PlaybackCoordinator.cs`、列表 ViewModel：待播行立即选中，实际播放信息延后提交；连续切歌取消旧等待，停止取消待播，旧结果不会覆盖新选择。
- `WebDavLibraryService.Availability.cs`、`WebDavAvailability.cs`：完整缓存优先于来源探活；来源失败后按单调时钟暂缓自动重试 15 秒，直接点选可立即重试，迟到探活不能抹掉新的断流状态。
- `RemoteReadSession.cs`、`RemotePlaybackService.cs`：缓存读取不取凭据、不联网；源端读失败发布来源状态并触发有界队列恢复，文件/解码错误不误报整台服务离线；当前会话与待播探测独立取消。
- `Music.cs`、`BindUtils.cs`、列表行和播放页：缓存歌曲在来源离线时保留 CloudDownload 图标、正常透明度和播放控制；停止按钮在离线状态仍可用。
- `_tools/PlaybackNavigationUiRegression`、`RemotePlaybackRegression`、`WebDavRegression`：验证真实 WinUI ListView 即时选中、实际读取链路断流恢复、离线缓存、缓存清除、重试期限和会话取消边界；播放协议端为可控测试端，未替代真实 NAS 与音频设备验证。

## 2026-09-24 修复 WebDAV 切歌探活并标记完整音频缓存

- `PlaybackCoordinator.cs`、`PlaybackCommands.cs`、`BassPlayerCommandService.cs`：上下首重新确认 WebDAV 实际在线状态；失败继续按队列方向寻找下一首，同次请求不重复探测失败来源，全部不可用时有界结束。
- `MusicCommands.cs`、`WebDavLibraryService.cs`：探活期间保留切歌入口，再按上下首从正在探测的歌曲继续，新选择立即取消旧选择的等待；共享探活不会被旧调用方取消而误报在线。
- `PlaybackCoordinator.cs`、`RemotePlaybackService.cs`：远程凭据、准备及缓存会话收尾在后台执行，避免同步磁盘操作拖住 UI；停止代次同步登记，迟到停止不覆盖新选曲。
- `RemoteAudioCache.cs`、`WebDavLibraryService.cs`、`Music.cs`、列表行及播放栏：完整落盘的当前版本音频显示 CloudDownload（EBD3），缓存清理、目录更换和版本变化同步更新；新增六语言提示词。
- `_tools/PlaybackNavigationRegression`、`PlaybackNavigationUiRegression`、`WebDavRegression`：增加失联/恢复、连续失败、取消、UI 调度和完整缓存状态回归。

## 2026-09-24 放开离线曲目手动播放并弱化列表行

- `Services/MusicCommands.cs`、`Services/PlaybackCommands.cs`、`View/MainPage.xaml`、`View/PlayingDetailPage.xaml`：手动播放按钮允许离线 WebDAV 曲目进入播放前探活流程，探活失败后仍停止播放；其它传输控制继续遵循在线状态守卫。
- `View/Controls/MusicListRowControl.xaml`、`Utils/BindUtils.cs`：离线歌曲行降低透明度但保留播放点击入口。
- `Utils/ToolUtils.cs`：右键“播放”保留为可用，转换、歌词、打开位置和 USB 等需要读取内容的操作继续置灰。

## 2026-09-24 抽取音乐列表/网格模板并同步 WebDAV 探活信息

- `View/Controls/MusicListRowControl.xaml`、列表页：将普通列表行、分组详情行和播放列表行抽成可配置行控件，保留外层 `ListView` 虚拟化与选择/右键行为。
- `View/Controls/*GridCardControl.xaml`、专辑/艺术家/文件夹页：按页面分别抽取 GridView 卡片模板，保留外层 `GridView` 的虚拟化和语义缩放。
- `ViewModel/Pages/WebDavSourcesViewModel.cs`：来源管理页在加载和探活状态变化时刷新 WebDAV 信息，离线状态不再只更新播放守卫而遗漏来源卡片。

## 2026-09-24 独立探测 WebDAV 在线状态并同步右键菜单

- `Services/WebDav/WebDavTransport.cs`、`WebDavLibraryService.cs`：使用 `PROPFIND Depth:0` 轻量探活，启动检查所有启用来源并按前台播放状态自适应轮询；在线状态不再依赖目录扫描结果。
- `Model/MenuModel.cs`、`Extensions/MenuFlyoutExtensions.cs`、`Utils/ToolUtils.cs`、各列表/网格 ViewModel：WebDAV 离线时将播放、转换、歌词、资源打开和 USB 发送等需要读取内容的右键操作置灰。
- `Services/PlaybackCoordinator.cs`、`ViewModel/Pages/WebDavBrowserViewModel.cs`：播放和 WebDAV 浏览前执行在线检查，避免探活状态过期后绕过离线守卫。

## 2026-09-24 标记离线 WebDAV 曲目并禁止播放

- `Services/WebDavLibraryService.cs`、`Model/Music.cs`：启动扫描失败时发布来源离线状态，同步到曲目运行时状态；恢复连接后清除。
- `View/*`、`Utils/BindUtils.cs`：离线来源标识改用 `F384`，列表播放入口和当前播放控制同步置灰。
- `Services/PlaybackCoordinator.cs`、`PlaybackCommands.cs`、`BassPlayerCommandService.cs`：在播放协调器、手动切歌和自动切歌路径统一跳过离线曲目。

## 2026-09-24 合并本地与 WebDAV 的同名专辑

- `Services/LibraryProjectionService.cs`、`ViewModel/Pages/AlbumViewModel.cs`、`MusicGroupDetailViewModel.cs`：本地与 WebDAV 同名专辑只显示一张卡片，进入详情后跨来源显示所有歌曲；不同来源的同名曲目也保留。
- `Services/LibraryQueries.cs`、`_tools/SharedStateRegression`：专辑歌曲数按来源分别计数，并增加跨来源专辑投影、详情和同名曲目回归检查。

## 2026-09-24 修复 WebDAV 网络源响度偏低

- `External/AudioPlayer/Playback/Session.cs`、`PcmEffects.cs`、`LoudnessScanner.cs`：WebDAV HTTP 会话纳入与本地文件相同的 EBU R128 后台响度分析；分析完成前使用中性增益，避免原先固定 −12 dB 保守衰减导致网络歌曲整体偏低。
- `External/BassPlayerIpc.Shared/Streaming.cs`、`Services/RemotePlaybackService.cs`：传递远程文件长度和 ETag 作为响度缓存版本，文件更新后自动重新分析；后台分析不阻塞首次播放，慢速网络仍可先播放。

## 2026-09-23 修复切歌时封面与 Win2D 资源持续累积

- `Controls/ImageSwitcher`、`PlayingDetailPage.xaml`：隐藏详情页时取消封面读取，原图解码宽度限制为 1536，过渡完成后释放上一张图源，并保留快速恢复所需的当前图像。
- `CoverLoadQueue`、`AlbumCoverBehavior`、`FadeImageBehavior`：缩略图任务共享像素数据而非共享 `SoftwareBitmapSource`，各控件独立释放 WinRT 图像源；取消或替换时及时回收资源。
- `CoverPresentationService`、`SystemMediaControlsService`、`ToolUtils`：切歌时取消过期封面/媒体控制任务及原图读取，避免大封面被旧任务链延迟持有。
- `LyricsRenderCoordinator`、`AlbumArtControl`、`NowPlayingCanvas`：连续换词时立即释放被覆盖的 Win2D 待销毁行，修复丢弃池化帧和卸载时的 Win2D 视觉树引用，关停时完整清理文本布局、几何和缓存效果。

## 2026-09-23 修复 WebDAV DSF 采样率显示为八分之一

- `Services/WebDav/RemoteMetadataProbe.cs`：将 FFmpeg 对 DSF/DFF 暴露的 DSD 字节率换算为实际 DSD 采样率，并按一位样本写入元数据。
- `Services/MusicDatabaseService.WebDav.cs`：后续元数据扫描自动重读旧版本已保存的八分之一采样率。
- `_tools/WebDavRegression`：增加 DSF 64/128/256 回归检查，覆盖采样率、位深、时长和有界读取。

## 2026-09-23 精简 WebDAV 来源卡片操作

- `View/SubView/WebDavSourcesControl.xaml/.cs`：移除无用的“歌曲”跳转按钮；来源图标由纯装饰 Border 改为与 AddFolderPage `OpenFolderButton` 同款的可点击按钮，直接打开 WebDAV 目录浏览，操作行不再保留重复的浏览按钮；清理不再使用的 using。
- `Strings/*/Resources.resw`：删除全部语言中不再使用的 `WebDavSongsAction` 资源。

## 2026-09-23 修复 WebDAV 目录选择、曲库范围和来源回退

- `WebDavConnectionDialog.xaml/.cs`、`WebDavConnectionViewModel.cs`、`WebDavTreeItem.cs`：模型管理父子级联与部分选中，懒加载子目录继承选择；扫描根独立保存，勾选所有子目录不会意外扩大到父目录，取消父目录清空子树，取消单个子目录保留其余范围。
- `MusicDatabaseService.WebDav.cs`、`MusicDatabaseService.cs`、`WebDavLibraryService.cs`：保存来源时立即排除范围外的旧索引，曲库读取过滤缺失曲目并刷新当前视图；重新扫描纳入的歌曲复用原 ID，保留收藏和歌单映射。
- `WebDavSourcesViewModel.cs`：当前来源被移除且 ComboBox 清空选项后，选择和过滤器统一回退到“全部来源”；移除其他来源保留当前选择。
- `_tools/WebDavTreeUiRegression`：链接生产对话框、ViewModel、SQLite 方法，覆盖真实复选框点击、级联与保存、范围缩小及重载、曲目身份保留和真实 ComboBox 删除回退。已被扩大并保存的旧配置仍需重新选择原目录。

## 2026-09-23 修复升级后播放列表卡片封面为空

- `Model/PlayList.cs`、`View/PlayListPage.xaml`：封面绑定改为可通知的 `CoverMusic`，修复界面先于歌曲映射加载时，按不变 ID 取图后不再刷新的问题；该属性不写入数据库，无需重建歌单。
- `Services/PlaylistSummaryProjection.cs`、`ViewModel/AppViewModel.cs`、`Services/MusicDatabaseService.cs`：在 UI 线程随音乐库、歌单成员和顺序更新封面及数量，单次遍历成员选择默认排序的首曲；删除后读取最新成员，移除详情页重复查询。
- `_tools/PlaylistCoverRegression`：链接真实页面 XAML、图片行为和投影，覆盖延迟加载、同数量排序、移除曲目、新建/空歌单及通知；1.2.5.0 原始 XAML 复现失败，修复后通过。主程序 x64 Release 构建 0 错误。

## 2026-09-23 修复本地 FLAC 曲尾错误导致播放停住

- `External/AudioPlayer/Decode/PcmDecoder.cs`：有限次恢复无效编码帧并继续读取到真实 EOF，修复曲尾错误导致不发结束通知、自动切歌及 seek 失效；真实 I/O 失败仍保留失败语义。
- `Player/AudioPlayer.exe`：更新 NativeAOT 播放器产物。
- `_tools/PlaybackSwitchRegression`、`_tools/AudioPlayerSmokeTest`：新增自行生成的曲尾损坏 FLAC、完整解码及 EOF 后 seek、DirectSound 淡入淡出和原生结束通知验证；用户文件完整播放 292.667 秒通过，播放回归 295/295、网络回归 50 项通过。
- `docs/PlaybackEndInvestigation.md`：记录复现证据及 1.2.2.0 以来播放改动的目的，定位回归来源为 `636f4844` 的共用解码错误处理。

## 2026-09-23 修复 WebDAV 树节点显示类型名

- `WebDavBrowserDialog`、`WebDavConnectionDialog`：模板按实际的 `TreeViewNode` 类型读取 `Content` 中的数据并创建名称和图标，修复控件类型名直出和折叠后复用视图引发的异常。
- `_tools/WebDavTreeUiRegression`：链接生产 XAML 和节点模型，运行真实 WinUI 对话框验证显示、多选和展开行为。

## 2026-09-23 WebDAV 目录对话框改为多选树

- `WebDavConnectionDialog`、`WebDavConnectionViewModel`、`WebDavTreeItem`：按展开加载多层目录，恢复已保存的深层音乐根目录，并对父子重复选择去重。
- `WebDavBrowserDialog`、`WebDavBrowserViewModel`：按展开浏览远端目录，勾选多首已入库歌曲后按选择顺序建立播放队列；六种语言资源同步更新。
- `WebDavConnectionDialog`、`WebDavBrowserDialog`：通过节点映射关联目录数据，将 `SelectedNodes` 的勾选变化同步到 ViewModel。
- `_tools/WebDavRegression`：增加目录树深层选择、保存与恢复回归。
- `docs/WebDAV接入设计方案.md`：同步目录树与多选播放交互说明。

## 2026-09-23 修复短曲目偶发结束后不自动切歌

- `Services/BassPlayerCommandService.cs`、`Services/AutoAdvanceGate.cs`：自动切歌执行中保留一次新的结束请求，待当前选曲与界面状态完成后继续处理；执行异常记录日志，不让单飞状态卡住。
- `_tools/AutoAdvanceRegression`：覆盖在途切歌期间再次结束、重复结束合并和退出清理。

## 2026-09-22 卷积曲线预设改存用户文档目录

- `Services/CurvePresetService.cs`：`ConvolutionCurves.json` 由 MSIX LocalState 改存 `Documents\OriginalSoundPlayer\Settings`（与 Settings.json、AudioCorrections.json 同目录），卸载重装/重新部署不再丢失预设；Documents 不可用时回退 LocalState。不做旧位置迁移。
- `External/AudioPlayer/DSP.md`：同步预设存储位置说明。

## 2026-09-22 WebDAV 大 DSF 的内存、定位、位流与封面修复

- `AudioPlayer/Playback/AudioRingMemory.cs`、`Ring.cs`、`Session.cs`：网络 PCM/DoP/Native DSD 大环缓冲由会话独占的原生内存承载，停止时在读写锁内释放；拒绝迟到读写、唤醒等待生产者，避免每次切歌的多 MB LOH 分配等待 GC。未增加生产环境强制 GC。
- `Decode/FfmpegHttpInput.cs`、`DsdRawReader.cs`、`PlaybackEngine.Streaming.cs`、`Streaming.cs`、`RemotePlaybackService.cs`：远程 DSF/DFF 按输出设置选择 Native DSD/DoP，匿名桥接 URL 通过扩展名提示保留格式；共用超时、取消、预缓冲/欠载恢复及定位能力，保持 Native → DoP → PCM 设备回退。
- `build/ffmpeg-dsf-seek.patch`、`Libraries/FFmpeg/x64/avformat-63.dll`：从现有 FFmpeg 源码重编译，DSF 按固定块直接定位并使用样本数计算时长，不再为了建立索引遍历未播放音频；构建脚本自动检查/应用补丁。
- `Reader/AudioCoverReader.cs`、`Services/WebDavLibraryService.cs`：按 DSF 头部偏移读取尾部 ID3/APIC；对旧 DSF 空封面缓存做有界重试，复用原图缓存。
- `_tools/PlaybackSwitchRegression`、`_tools/StreamingRegression`：新增大文件定位、精确包位置/EOF、DSD 模式、取消、原生缓冲释放与正式 NativeAOT 连续切换回归；`Player/AudioPlayer.exe` 已更新。
- 验证：NAS 的 1,534,642,268 字节 DSF 封面读取成功；跳到 80% 并预缓冲约 77–78 ms、传输约 5.8–6.2 MB。真实 FiiO ASIO 的 DSD256 Native 和 DSD64 DoP 输出成功；此设备拒绝 DSD256 DoP 所需的 705.6 kHz。测量范围、命令与硬件边界见 `docs/WebDAV接入设计方案.md` 第 15 节。
- 构建：NativeAOT 与主程序 x64 Release 通过；本机缺少符号转换工具，主程序验证通过命令行关闭符号包和包签名（未更改项目发布默认值），现有平台/裁剪等警告保留。

## 2026-09-22 WebDAV 按来源确认 NAS 自签名证书

- `Services/WebDav/WebDavCertificates.cs`、`WebDavTransport.cs`：HTTPS 失败提供证书信息和 SHA-256 指纹；确认后仅放行指定来源地址的同一张有效证书，证书变化需重新确认，过期证书继续拒绝。连接池按信任状态隔离，不修改系统信任或放开其他来源。
- `Model/WebDavSource.cs`、`Services/WebDavLibraryService.cs`：保存来源时持久化证书地址与指纹，目录同步、元数据、封面和播放共用；已有来源默认无证书例外。
- `WebDavConnectionViewModel.cs`、`WebDavConnectionDialog.xaml`、`Utils/WebDavText.cs`、六种语言资源：增加证书详情、确认重连及忘记入口，区分证书未受信任、证书变化与其他 TLS 错误；修改连接信息或关闭窗口会取消测试并拒绝迟到结果。
- `_tools/WebDavRegression`：增加真实 TLS 目录/Range、证书与连接池隔离、过期、来源保存恢复、SQLite 迁移和表单取消回归。NAS 实测为 fnOS 自签名证书且名称不包含访问 IP；固定该证书后 TLS 成功进入 HTTP 认证层，无密码测试返回预期 401。
- 验证：50 项回归、六种语言资源键及格式占位符检查、Release 构建通过；现有编译/裁剪警告仍在。未替换当前运行实例，WinUI 证书确认交互需在新构建验证。

## 2026-09-22 统一 WebDAV 缓存位置并修复播放详情原图

- `Services/WebDavLibraryService.cs`、`Services/WebDav/WebDavCachePaths.cs`、`RemoteAudioCache.cs`：统一使用原有可配置缓存根目录，远程音频和原图分别写入 `WebDav/Audio`、`WebDav/Covers`；缩略图继续共用 `Cache`。取消独立 WebDAV 路径配置，升级及换目录按需重建，旧缓存保留、不批量搬运。
- `Controls/ImageSwitcher.xaml.cs`、`Behaviors/FadeImageBehavior.cs`、`Utils/ToolUtils.cs`、`Helper/PlaybackCoverCache.cs`：展示与取图按同一标识读取同一份远程原图；临时文件完整发布后才刷新封面，不重复保存原图、不重复请求网络。
- `Services/CoverPresentationService.cs`、`SettingsActions.cs`、`ViewModel/Pages/WebDavSourcesViewModel.cs`、关于页及六种语言资源：统一入口更改目录，WebDAV 位置只读展示；切换后刷新封面和缓存占用，清理封面包含远程原图，下载音频仍独立清理。
- `RemoteAudioCache.cs`：换目录使旧写入失效，提交时再次核对代次；旧目录的预留不占用新目录额度，清理新目录不删除旧目录仍在读取的音频。
- `_tools/LyricsCoverRegression`、`_tools/WebDavRegression`：增加同目录原图解析、完整发布、命中、并发、取消/失败、空封面，以及跨目录额度、提交和活动读取回归。
- 验证：歌词/封面 27 项、WebDAV 核心 31 项通过，六种语言设置资源检查通过；x64 安装包构建通过。当前运行中的 Release 实例未替换，统一缓存位置及大封面需使用新构建验证界面。

## 2026-09-22 WebDAV 音乐来源、网络播放与可选缓存

- `Services/WebDav`、`WebDavLibraryService`、`MusicDatabaseService.WebDav`：只读目录同步、稳定来源索引、分批补全标签；FLAC 使用 ATL Stream 跳过封面，其余格式使用有界 FFmpeg 探测，封面优先复用自研读取器。
- `RemotePlaybackService`、`PlaybackCoordinator`、`IpcService`：连接现有 StreamingClient，主程序管理鉴权与 loopback 桥接、暂停/定位/切换和资源收尾；完整音频缓存可复用，自动下载默认关闭、10 GiB 上限。
- `View/AddFolderPage`、`WebDavSourcesControl`：统一音乐来源标题、添加菜单及本地/WebDAV 卡片样式；音乐库增加来源筛选，歌曲/收藏/歌单/分组列表增加来源图标列。
- `View/MainPage`、`View/SubView/Settings/AboutSettingsControl`：网络标识放到播放栏歌曲信息与音频格式同一行，状态以提示显示；缓存设置放到关于页的可展开卡片，不增加独立设置分类。
- `Model/Music`、相关详情/转换/导出入口：远程文件只读，收藏、歌单、统计继续使用统一 Music.Id；本地扫描不清理远程记录，相同专辑名按来源区分。
- `Strings/*/Resources.resw`：新增界面与错误信息覆盖六种语言，程序取词采用独立资源键。
- `Player/AudioPlayer.exe`、`TrimmerRoots.xml`、项目文件：更新 NativeAOT 播放器，避免远程结束重复走旧通知；保留 SQLite 模型与命名管道依赖供裁剪后的应用使用。
- 验证：x64 安装包构建成功；OpenList 实际 224 首元数据通过；WebDAV 核心 22 项、网络播放器 39 项、本地切换 281 项、共享曲库和歌词封面回归通过；实际界面验证来源添加、扫描、播放/暂停和约 33 MiB 缓存落盘。NAS、广域网与近 100 GB 长时间负载尚未验证，性能测量范围见设计文档第 14 节。

## 2026-09-21 移除 Atmos / 5.1 状态卡的“恢复普通播放”按钮

- `View/SubView/Settings/GeneralSettingsControl.xaml`：删除 Atmos 直通与 5.1 环绕状态提示条上的按钮及随之失去意义的 `ContentAlignment="Right"`，状态文本保留，关闭功能直接用各卡片自身的 toggle。
- `ViewModel/AppViewModel.Atmos.cs`、`ViewModel/AppViewModel.Surround.cs`：删除 `UseOrdinaryPlaybackCommand` / `UseOrdinarySurroundPlaybackCommand`，实现只是把对应开关设为 false，与 toggle 完全等价；同步移除不再使用的 `CommunityToolkit.Mvvm.Input` using。
- `Strings/*/Resources.resw`：移除 6 种语言的 `AtmosUseOrdinary`、`SurroundUseOrdinary` 资源键。

## 2026-09-21 AudioPlayer 网络播放基础

- `External/AudioPlayer`、`External/BassPlayerIpc.Shared/Streaming.cs`：参考 Plugins 最后提交 df6f9d99，加入 HTTP(S) 描述符、鉴权请求头、独立管道客户端、异步准备、播放/暂停、Range 定位、URL 刷新及缓存状态，为 WebDAV GET 播放准备接口。
- `Playback/Session.cs`、`Playback/Ring.cs`、`Decode/PcmDecoder.cs`：有界预缓冲和断流恢复、原生 I/O 超时取消、失败与自然结束分离；网络源不触发本地响度扫描，退出阻止新请求并等待准备任务收尾。
- `Playback/PlaybackEngine.Streaming.cs`：补齐停止时恢复计划失效、在途准备并发上限、seek ID 同步及越界拒绝；刷新保留位置和暂停意图。
- `Libraries/FFmpeg/x64`、`build/ffmpeg-network.sh`：使用 Plugins 四个 DLL；实测同为 9.0.1，编解码器/封装器/解封装器列表相同，输入协议新增 httpproxy；更新构建来源与 SHA-256。
- `Player/AudioPlayer.exe`：更新 NativeAOT 发布产物；`External/AudioPlayer/README.md` 补充接入示例和能力边界。暂不包含 WebDAV UI、目录浏览或账号管理。
- 验证：主程序 x64 构建及播放器 NativeAOT 发布成功；本地播放回归 281/281，网络集成 39/39；真实 AOT 进程网络集成覆盖 HTTP、Range、鉴权头描述符、401、截断、重试、超时、TLS 不可信证书拒绝、实际设备播放、暂停刷新、自然结束与打开期间退出；未验证真实 WebDAV 服务和 HTTP 代理服务器。

## 2026-09-21 FFmpeg DLL 换为支持网络播放的最小化构建

- `Libraries/FFmpeg/x64/*.dll`：基于同一 n9.0.1 源码（commit bf1b838f）重编，去掉 `--disable-network`，协议在 file 基础上新增 http/https/tcp/tls，TLS 用 Windows 原生 SChannel；demuxer/decoder/encoder/muxer/parser 清单与原版完全一致（schannel 会自动带入 dtls/udp，为 configure 上游行为）。
- `Libraries/FFmpeg/build-audio-net.sh`：新增网络版构建脚本，与原 `build-audio.sh` 仅上述三处差异；`Libraries/FFmpeg/x64/BUILD_INFO.txt` 更新工具链（MSYS2 UCRT64 gcc 16.2.0，D:\code\msys64）、SHA256 与验证记录。
- 验证：PlaybackSwitchRegression 281/281；本地 HTTP（E-AC-3 5.1 M4A）与公网 HTTPS MP3 实际经 libavformat 打开解码，旧 DLL 对 http:// 正确拒绝。License 不变（LGPL-2.1+，schannel 为系统组件）。

## 2026-09-21 退出时取消在途歌词请求

- `Services/LyricsLoader.cs`、`Services/LyricsRefreshService.cs`：将应用停止令牌与切歌取消合并；每次解析在实际结束后释放自身 CTS，取消后停止后续搜词，不再让退出等待完整网络超时与回退链路。
- `WebService/LrcService.cs`、`External/Lyricify.Lyrics.Helper`：网易云/QQ 搜索、歌词下载和 HTTP 读写贯通取消；保留原调用重载，取消不触发备用搜索，释放请求内容和响应。
- `_tools/LyricsCoverRegression`：新增挂起请求取消、退出等待实际清理、取消后重试，以及网易云新搜索和两家歌词下载的取消回归。

## 2026-09-20 更新对话框警告精简并补充系统美化软件不兼容

- `Strings/*/Resources.resw`：`RtssWarningTitle` 放宽为覆盖 FPS 监控与系统美化两类注入软件；`RtssWarningBody` 精简为一段，保留「桌面歌词＋着色器背景」与 DXGI 挂钩冲突的触发条件，并补充 Windhawk、StartAllBack 等注入式系统美化软件同样可能导致崩溃，均建议关闭或将本程序加入排除列表。全部 6 种语言同步，键名与 XAML/GetString 未变。

## 2026-09-20 歌词 Helper 迁移到可剪裁的 System.Text.Json

- `External/Lyricify.Lyrics.Helper`：移除 Newtonsoft.Json，使用源生成 JSON 元数据迁移各提供商、KRC/YRC/Spotify/Musixmatch；兼容数字字符串、布尔值、请求转义与浮点输出，Musixmatch 使用可释放的 JsonDocument。
- `WinUIMusicPlayer.csproj`：移除 Lyricify.Lyrics.Helper 的 TrimmerRootAssembly；库启用剪裁分析，外部自定义 DTO 可传入 JsonTypeInfo。
- `_tools/LyricsJsonRegression`：保存迁移前 191 个模型、请求载荷及解析/生成器输出基线，禁用反射并验证全剪裁发布；公共 ToJson 缩进参数改为 bool，未指定类型的 JSON 对象改为 JsonElement，其他兼容边界与测量见其 README。

## 2026-09-20 修复外部导入重开、文件夹显示与并发创建

- `Services/OneShotPlaybackService.cs`：每次显式打开重新解析库内身份，移除后重开和失败后重试不再复用旧结果；通过文件夹 ViewModel 统一发布导入状态。
- `ViewModel/Pages/AddFolderViewModel.cs`：导入歌曲按 Id 去重发布，同步数据库中的文件夹行、计数与空状态，首次导入立即显示虚拟文件夹。
- `Services/MusicDatabaseService.ExternalImports.cs`：从数据库主文件移出外部导入方法供真实代码回归复用；虚拟文件夹查询与创建在同一事务中完成，避免并发查空后重复插入。
- `_tools/FolderScanRegression`：编译生产解析与导入代码，覆盖移除后同路径重开、失败后重试、首次发布、重复发布计数和 30 轮并发创建；平台桩不替代真实 WinUI 文件激活与派发验证。

## 2026-09-20 修复双击导入后歌曲/专辑/艺术家列表与播放队列不刷新

- `Services/OneShotPlaybackService.cs`：入库与播放派发存在竞速——派发时另行按路径查库，而解析任务内的入库写仍在飞行，查空即误入一次性分支（`PlayMusic` 只换当前曲：不发布 SongsSource/页面投影、不建文件夹队列）；歌曲/专辑/艺术家列表要等重启后的全量加载才正确。修复：删除派发时查库，分支一律以 await 后的解析结果 Id 判定（Id>0=库内行，统一发布+`PlayMusicWithFolderQueue`）；固定盘先查库再解析元数据（库内已有文件免重复解析）；发布路径改为顺序等待扫描批发布完成（SongsSource/ListSongs/文件夹计数）后触发 `NotifySongsSourceChanged`，当前页投影按库版本重建、导入即时按序可见。
- 验证：主工程构建 0 错误；FolderScanRegression（含外部导入场景）与 LifecycleRegression 全部通过；OneShot 派发竞速需真机复测（首装双击导入立即出现在歌曲/专辑/艺术家页且进入当前播放队列、连续导入多首逐一可见）。

## 2026-09-20 双击打开的外部文件入库为库内条目（外部导入虚拟文件夹）

- `Services/OneShotPlaybackService.cs`：解析阶段判定位置——固定本地盘且库内无同路径行时经 `AddExternalFileAsync` 入库并返回库内权威行，播放、统计、歌词、当前曲存档均为标准库内语义；可移动盘/网络盘/UNC 及入库失败回退原一次性播放（Id=0 不写库不统计，`OneShotLyricsCache` 继续服务）；引擎首推探询拿到的即库内行，保留省一次恢复曲加载的优化；首次入库条目经扫描批发布路径增量进 SongsSource/文件夹计数。
- `Services/MusicDatabaseService.cs`：新增 `WhenInitialized`（早于 Host 启动的一次性解析在入库前等待）与 `AddExternalFileAsync`（确保虚拟行存在 + 复用提交批核心，事务内同路径查重防并发扫描/转换重复落库，失败按路径回查）；`Initialize` 失败以异常完成信号。
- `Services/MusicDatabaseService.Scanning.cs`：外部导入虚拟文件夹（`Folder.Type="external"` 哨兵行）管理——归属按路径现算（不在任何本地扫描根内的行），`GetFoldersWithSongCountsAsync` 现算虚拟行计数，`CheckFolderBeforeAdd` 重叠判定排除虚拟行；`RescanFolder`/`RemoveFolder` 对虚拟行改为存在性对账/按归属移除；新增 `ReconcileExternalImportsAsync`（盘根不可达整组保留、确认缺失行连同歌词删除）。
- `Services/InitialFileScan.cs`、`AutoRescanService.cs`、`LibraryWatcherService.cs`：枚举/监视跳过虚拟哨兵行；启动扫描末尾统一执行外部导入对账。
- `Services/LibraryPath.cs`：新增 `IsFixedLocalDrive`（可移动/网络/UNC/光驱/无法判定返回 false，与 UsbDeviceMusic 设备音乐体系保持边界）。
- `Model/Folder.cs`：`Type` 常量（`TypeLocal` 保持存量字面量、`TypeExternal`）、哨兵路径常量、`IsExternalImport`/`CanOpenInExplorer` 派生属性。
- `ViewModel/Pages/AddFolderViewModel.cs`、`Services/FolderCommands.cs`、`View/AddFolderPage.xaml`：`ApplyBatchAsync` 改 internal 并同步虚拟行计数；虚拟行显示名在展示层注入资源（库内不固化本地化文本）、隐藏"打开所在位置"；移除确认按类型区分文案。
- `Strings/*/Resources.resw`（六语言）：新增 `ExternalImportsFolderName`、`RemoveExternalImportsTitle`。
- 行为：从资源管理器双击固定盘音乐文件 = 入库 + 按文件夹页语义播放（同文件夹入队列）；所在目录之后加入扫描不重复（归属移交扫描根）、移除扫描根随路径删除、文件从磁盘删除由启动对账清理；多选文件仍只取第一个；U 盘/网络路径双击维持不入库的一次性播放。
- `_tools/FolderScanRegression`：新增外部导入回归（归属现算/移交、扫描根加入去重与移除、对账删除/保留、虚拟行移除）；`Program.cs` 末尾目录清理加句柄晚释放重试兜底，消除偶发非零退出。`_tools/LifecycleRegression`：桩 `Folder` 补 `IsExternalImport` 对齐生产模型。

## 2026-09-20 悬停滚动开关默认关闭并更名

- `State/AppearancePreferencesState.cs`、`Model/SaveSettings.cs`：`IsHoverScrollEnabled` 默认值由开改为关；设置文件中已保存该键的用户不受影响，仅新装机或无该键的存档默认关闭。控件侧 `AnimatedTextBlock.IsHoverScrollEnabled` 本就默认关，保持一致。
- `Strings/*/Resources.resw`（六语言）：`AnimatedTextHoverScroll` 显示名改为「Win2d动画文本悬停滚动」，作用域由标题表达——AutoScrollView 包裹的普通 TextBlock（回退路径与各列表页）的悬停滚动是默认常开、不受此开关控制的既有行为，避免名称误导；描述保持一句行为说明不变。
- `_tools/SettingsPersistenceRegression/Program.cs`：默认值断言改为默认关闭，改为验证显式开启值可往返保存；已运行通过。
- 范围说明：该开关唯一运行时消费点是 `View/PlayingDetailPage.xaml` 的 `AnimatedTextBlock` 绑定；同页 Win2D 文本关闭时的 `AutoScrollView` 回退路径及各列表页的悬停滚动不受它控制（既有行为，未改动）。

## 2026-09-20 继续迁移窗口、队列与展示生命周期

- `State/`、`Services/HotKeyService.cs`、`ShellService.cs`、`OutputDeviceService.cs`：共享快捷键、窗口和设备状态；原生注册、枚举与解绑移出 AppViewModel，退出等待枚举结束并屏蔽迟到结果。
- `Services/SettingsCoordinator.cs`、`SettingsSnapshotFactory.cs`、`SettingsActions.cs`：设置效果和保存快照解除 AppViewModel 反向依赖，目录操作由设置命令服务承担；保留旧绑定名称和默认值。
- `State/PlaybackQueueState.cs`、`Services/PlaybackCoordinator.cs`、`Model/SavePlayState.cs`：为重复歌曲建立独立条目身份，统一前后切歌及队列双击入口；保存随机顺序与游标，旧文件或不匹配的存档安全回退；库刷新批量保留条目身份。
- `Services/LibraryBrowseCoordinator.cs`、`LibraryProjectionService.cs`：迁移库展示集合与刷新调度；UI 捕获字段快照，后台执行列表搜索/排序，每个目标合并请求、全局串行计算，停止后不发布结果，池数组可靠清空归还。
- `Services/CoverPresentationService.cs`、`LyricsLoader.cs`、`LibraryTrackActions.cs`：封面、歌词展示及网络歌词任务移出根/浏览 VM，并纳入任务屏障；菜单打开时才准备歌单和 USB 子项，不再预先创建所有页面 VM。
- `Services/EditorSessions.cs`、DSP/卷积/频响 VM、`SystemMediaControlsService.cs`：退出等待编辑器提交、导入/预设操作与频响计算；SMTC 只提交当前版本元数据，显式持有并释放封面原生流。
- 验证：七组回归通过（播放切换 281/281）；本轮新增共享快捷键、重复条目恢复、编辑器等待/失败隔离、查询合并/停止发布回归。用户已通过上一轮人工验收；本轮 WinUI 菜单、设置即时退出、真实设备/SMTC 和 Release GC 对照仍需验收。

## 2026-09-20 动画文本空字形回调修复

- `External/AnimatedWin2dControls/AnimatedWin2dControls/Controls/AnimatedTextBlock/Internals/ShapedText.cs`：跳过 `null` 和空字形数组，修复切换文本时 `DrawGlyphRun` 访问 `glyphs.Length` 引发的空引用异常。

## 2026-09-20 共享状态迁移与异步收尾

- `State/`、`ViewModel/AppViewModel*.cs`：新增单例 `AppState`，迁移播放进度/队列、浏览状态、输出状态及 71 个分域偏好；旧绑定通过同一实例转发通知，保留默认值与现有布局。
- `Services/PlaybackCoordinator.cs`、`PlaybackProgressService.cs`、`ApplicationTasks.cs`、`ShutdownCoordinator.cs`：提取选曲用例与进度轮询，拒绝退出后的播放，等待在途任务，退出步骤记录名称与耗时。
- `Services/SettingsCoordinator.cs`、`SettingsSaveQueue.cs`、`SettingsSnapshotFactory.cs`：分离偏好副作用和持久化快照，合并设置写入及异常观察任务；退出提交防抖期间的最终值。
- `DesktopLyrics/DesktopLyricsViewModel.cs`：桌面歌词公共开关使用共享状态，修复托盘/快捷键与设置页逐字开关不同步。
- `State/PlaybackQueueState.cs`、`Services/LibraryQueries.cs`、`LibraryProjectionService.cs`：随机追加同时更新规范队列和播放顺序；库索引按版本重建，过滤/分组缓存查询键并延后隐藏页刷新，引用池数组归还时清空。
- `ViewModel/StatsViewModel.cs`：慢查询期间保留最新筛选请求，拒绝旧结果，离页停订阅和刷新；查询发布保持 UI 上下文。
- `Services/UsbExportCoordinator.cs`、`Helper/UsbWriterHelper.cs`：USB 操作独立身份和退出屏障，只登记成功复制/转换的实际格式；取消在当前文件实际完成后停止下一项。
- 详情页 VM 改用可等待命令，快照化删除/重排输入，离页解绑；文件夹 VM 构造不查库，激活加载并等待进行中操作收尾。
- `_tools/SharedStateRegression`：覆盖共享通知、随机追加、合并写盘/失败重试、停止屏障、真实文件复制及统计页异步竞态。WinUI 实机交互和 Release GC/延迟测量尚未执行；完整迁移状态见 `docs/ServiceRefactoringPlan.md`。

## 2026-09-20 文件夹兼容回退与退出异常隔离

- `Services/FolderAccessService.cs`、`ViewModel/Pages/AddFolderViewModel.cs`、`App.xaml.cs`：提取文件夹平台交互服务，按路径打开目录并补 Explorer 回退；选择器 COM/不支持异常时回退 HWND 绑定的 WinRT 选择器，取消不重复弹窗。
- `Services/AppLifecycle.cs`、`Services/ShutdownCoordinator.cs`：退出时隔离取消及状态订阅者异常，继续保存与清理，避免停留在 Stopping 而不再执行收尾。
- `_tools/LifecycleRegression`、`_tools/FolderScanRegression`：新增退出失败与选择器回退回归；修正播放意图测试的引擎就绪前置条件。
- `TODO.md`、`docs/ServiceRefactoringPlan.md`：记录分阶段重构方案及验收边界；第 3 项已于 2026-09-20 经用户确认验收，原生退出崩溃仍待定位。

## 2026-09-19 5.1 自动独占与输出状态布局调整

- `External/AudioPlayer/Playback/PlaybackEngine.Surround.cs`、`PlaybackEngine.cs`、`Decode/PcmDecoder.cs`：共享偏好下仅兼容 5.1 PCM 曲目自动切独占，保留音量和静音；ASIO 保持原模式，失败在同设备回退普通 PCM，设备变化暂停，普通曲目恢复原输出偏好；Atmos 优先且回退不触发二次独占。
- `External/AudioPlayer/Interop/WasapiInterop.cs`：Atmos 与 5.1 共用稳定端点解析，显式设备失效时不改用默认扬声器。
- `External/BassPlayerIpc.Shared`、`Services/IpcService.Atmos.cs`、`ViewModel/AppViewModel.Surround.cs`：发布 5.1 实际状态并复用统一失败系统通知；DSP 状态邮箱升级为 v8，主程序与 `Player/AudioPlayer.exe` 配套更新。
- `View/SubView/Settings/GeneralSettingsControl.xaml`、`ViewModel/AppViewModel.Atmos.cs`、`Strings/*/Resources.resw`：去掉 Atmos 状态文案的强制换行，状态文字与操作按钮左右排列，窄窗口自然折行；增加 5.1 状态与关闭入口，补齐六种语言。
- 验证：播放回归包含自动切换、音量/静音、暂停保进度、同设备回退、无效端点、ASIO 及 Atmos 组合；WinUI 构建与资源键静态校验。真实六声道出声、通知横幅及新布局实机视觉尚未验证。

## 2026-09-19 Atmos 自动独占直通与统一系统通知

- `External/AudioPlayer/Playback/PlaybackEngine.Atmos.cs`、`PlaybackEngine.cs`、`Interop/WasapiOutput.cs`：兼容曲目临时使用 WASAPI 独占，保留普通输出偏好；固定目标端点协商格式，失败保进度回退同设备 PCM，断开设备暂停，避免重复抢占；能力查询与初始化共用超时及资源收尾。
- `External/BassPlayerIpc.Shared`、`Services/IpcService.Atmos.cs`、`ViewModel/AppViewModel.Atmos.cs`、`View/SubView/Settings/GeneralSettingsControl.xaml`：新增可选 Atmos 专用设备、实际状态和恢复普通播放入口；ASIO 需明确指定设备，旧配置沿用当前输出；六种语言补齐独立资源键。
- `Services/NotificationService.cs`、`App.xaml.cs`、`Services/MusicDatabaseService.Metadata.cs`：统一系统通知单例入口，失败通知区分 PCM 回退和停止，30 秒同类去重、有界缓存和异常隔离，退出后拒绝迟到通知。
- `Player/AudioPlayer.exe`：同步发布更新后的 AOT 播放端；DSP 状态邮箱升级，主程序与播放端须配套更新，旧设置载荷仍可读取。
- 验证：主程序构建、播放切换回归、通知网关并发/失败/退出测试、设置持久化、元数据通知回归和 Release 许可门控；真实 HDMI 功放、系统通知横幅及界面设备交互仍需实机验证。

## 2026-09-19 合并动画文字、增加悬停设置并修复混排动画收尾偏移

- `View/SubView/Settings/CoverBackgroundSettingsControl.xaml`、`ViewModel/AppViewModel.Settings.cs`、`Model/SaveSettings.cs`、`Services/MusicDatabaseService.cs`：在 Win2D 动画文本块下增加悬停滚动开关，即时生效并持久化；旧配置默认开启，保持原页面行为，六种语言补齐独立资源键。
- `View/PlayingDetailPage.xaml(.cs)`、`Utils/BindUtils.cs`：标题与两行专辑/艺术家改为一个 AnimatedTextBlock，保留字号、字重、透明度及固定行高；整组内容一次更新，统一推进动画效果。
- `External/AnimatedWin2dControls/.../AnimatedTextBlock`：新增不可变 Document/Paragraph 输入，共用 Canvas 和动画进度；各截断行独立悬停滚动，切换动画优先，格式变动和卸载释放缓存。
- `External/AnimatedWin2dControls/.../AnimatedTextBlock/Internals`、`Effects`：逐字效果复用完整排版的字形、回退字体和基线，统一静态/动画的像素对齐；修复重复 Stay/Move 操作，保留段落偏移和彩色符号绘制。
- `_tools/AnimatedTextRegression`、`_tools/SettingsPersistenceRegression`：增加单 Canvas、多样式、八种效果、混排末帧图像对比、DPI/RTL/截断/emoji、开关绑定及设置兼容性回归。

## 2026-09-19 修复动画文字在 x:Load 初始化时消失

- `View/PlayingDetailPage.xaml`：字号改为带正值回退的常规 Binding，避免 x:Load 创建控件时生成的 x:Bind setter 写入默认 0，触发 WinUI 参数错误并阻止控件进入可视树；保留 ViewModel 字号联动与固定行高。
- `_tools/AnimatedTextRegression/LayoutRegressionPage.xaml(.cs)`：新增真实编译 XAML 的嵌套 Grid、x:Load、绑定和 Loaded 字号更新用例，验证控件进入可视树、非零尺寸与绘制完成。

## 2026-09-19 修复跨字体切换导致文字动画中断和布局抖动

- `External/AnimatedWin2dControls/.../AnimatedTextBlock`：文本过渡中尺寸变化时重建动画布局，不再直接切入 Idle；新增 `LineHeight`，默认 0 保留自然行高，正值固定行高与基线。
- `View/PlayingDetailPage.xaml(.cs)`：动画文字字号统一绑定 ViewModel，并按字号的 1.4 倍向上取整设置行高，稳定中英文切换及两行专辑/艺术家信息的布局。
- `_tools/AnimatedTextRegression`：复现“祝融 → All In My Head”自然行高 31 → 32 DIP 导致动画中断；补充固定行高、基线与跨行数的 Fade/Default/Wipe 回归。

## 2026-09-19 修复 AnimatedTextBlock 两行信息的悬停滚动

- `External/AnimatedWin2dControls/.../AnimatedTextBlock`：支持专辑与艺术家在同一控件内显式换行；截断行按各自长度滚动，短行保留对齐与基线，切换动画仍优先，复位时统一释放各行布局。
- `_tools/AnimatedTextRegression`：补充 CRLF/LF、单行溢出/双行溢出、空行、对齐、RTL 和两行切换动画的真实 WinUI 回归。

## 2026-09-19 AnimatedTextBlock 自动测量与悬停滚动

- `External/AnimatedWin2dControls/.../AnimatedTextBlock`：按 Win2D 文字布局测量自身尺寸，统一依赖属性变更处理，恢复卸载后重新加载的资源与事件。
- `External/AnimatedWin2dControls/.../AnimatedTextBlock`：新增 `IsHoverScrollEnabled`（默认关闭），单行横排文字实际截断时悬停往返滚动；切换动画优先，移出、文字/格式/尺寸变化及卸载时复位。
- `View/PlayingDetailPage.xaml`：启用动画文字悬停滚动，普通文字分支改为 Collapsed，不再用透明文字撑高。

## 2026-09-18 外部文件路径匹配库内条目时直接按库内曲目播放

- `Services/MusicDatabaseService.cs`：新增 `FindMusicByPathAsync`——按路径 NOCASE 匹配库内条目（走 `IX_Music_Path_NoCase` 索引）返回完整 Music；数据库在引擎就绪前必已初始化，无需新增启动顺序
- `Services/OneShotPlaybackService.cs`：播放派发时先按路径查库——命中则播放库内条目（优先取 SongsSource 实例与库内列表/收藏同源，索引未同步时退回数据库行实例），统计、歌词、当前曲存档均为标准库内语义；未命中才等待外部解析走一次性播放（Id=0、不写库不统计）；查询失败按未命中回退
- `ViewModel/Pages/MusicBrowseViewModel.cs`：新增 `PlayMusicWithFolderQueue`——库内命中时播放队列替换为同文件夹曲目（`LastLevelFolderPath` 聚合，语义与文件夹页播放一致，沿用库内顺序），从匹配曲目开始；随机播放模式经 `SequentialPlayingList` 赋值自动洗牌；同文件夹条目尚未同步进 SongsSource 时不替换队列仅替换当前曲
- `Services/LyricsRefreshService.cs`：一次性分支只服务纯外部文件（本地 → 内嵌 → OneShotLyricsCache → 在线搜索），移除按路径取库内歌词阶段（匹配文件已改走标准库内链路，该阶段不可达）
- 行为：匹配文件从资源管理器打开 = 按文件夹页语义播放库内对应曲目（队列换为同文件夹歌曲、曲终接续文件夹顺序）；纯外部文件行为不变

## 2026-09-18 修复连续切换一次性外部文件时迟到歌词覆盖当前曲目

- `ViewModel/AppViewModel.cs`：歌词迟到守卫从按 `Music.Id` 匹配改为递增票据（`Interlocked`/`Volatile`）——一次性外部曲目 Id 均为 0，按 Id 匹配会放过上一首的迟到结果，覆盖正在播放曲目的 `UILyrics`

## 2026-09-18 文件关联一次性播放：系统"打开方式"入口直接播放外部文件

- `Package.appxmanifest`：新增 `windows.fileTypeAssociation`，注册 15 种音频扩展名（与 `ToolUtils.MusicExtensions` 一致），应用出现在系统"打开方式"候选
- `Services/OneShotPlaybackService.cs`（新增）：一次性播放唯一状态源——`CaptureActivationPath` 最早捕获激活文件（MSIX 文件激活 + unpackaged 命令行回退），后台解析出未入库 Music（Id=0）仅替换 `CurrentPlayingMusic` 播放并携带内嵌歌词；引擎就绪采用生命周期/就绪属性事件驱动派发（无固定延时），迟到回调按请求代差丢弃；失败 Toast 提示
- `Services/LyricsRefreshService.cs`：未入库曲目（Id=0）歌词链路补全——文件旁本地歌词 → 内嵌歌词 → KRC/LRC 在线搜索，全部不查询/写入数据库、不递增播放计数；在线搜索仍受"自动获取歌词"设置与熔断器约束；`Model/Music.cs` 新增 `[Ignore] EmbeddedLyrics` 内存字段承载
- `Services/OneShotLyricsCache.cs`（新增）+ `Helper/AppJsonSerializerContextHelper.cs`：外部文件独立歌词缓存——按路径 SHA-256 哈希存 JSON（`LocalFolder/OneShotLyricsCache`，与数据库无关），命中免在线搜索、搜到即写回；明文路径校验防哈希碰撞、临时文件原子替换、300 条上限按最后写入时间淘汰，读写失败静默不影响播放
- `App.xaml.cs`：`OnLaunched` 最早期捕获激活路径；第二实例带路径转发，第一实例立即 `Begin` 解析（与 Host/IPC/数据库初始化并行）；DI 注册服务
- `Helper/SingleInstanceHelper.cs`：`ActivateExistingInstance` 增加 `filePath` 参数，经 `WM_COPYDATA`（魔数 + UTF-16 路径）同步转发给现有实例主窗口
- `MainWindow.xaml.cs`：`NewWindowProc` 新增 `WM_COPYDATA` 分支——WndProc 内同步拷贝负载（SendMessage 语义要求）后转 UI 线程 `PlayNow`
- `Services/StartupCoordinator.cs`：引擎轨首推前探询一次性文件，解析已完成则内核直接加载外部文件（省一次恢复曲加载）；注册服务清理
- `Services/BassPlayerCommandService.cs`：`AutoPlayNextTrack` 列表循环分支补空队列守卫——一次性曲目曲终按现有 `index=-1→nextIndex=0` 语义从播放队列第一首继续；队列空时结束播放防取模零异常
- `Services/PlaybackStatsService.cs`：`StartSession` 跳过未入库曲目（Id≤0），不产生统计孤儿记录
- `Services/PlaybackStatePersistence.cs`：`LastPlayedMusicId` 仅在当前曲已入库（Id>0）时写入，一次性曲目不破坏下次启动的当前曲恢复
- `Strings/*/Resources.resw` ×6：新增 `OneShotOpenFailedTitle`/`OneShotOpenFailedContent`
- 行为：外部文件不入库、不入播放列表、不写统计；歌词为内存态（本地/内嵌/在线，不落库）；单曲循环仍重播该文件；手动"下一首"进入队列播放；多选文件只播第一个
- 兼容：无数据库/设置结构变化；MSIX 部署后"打开方式"候选生效需重装/更新部署包

## 2026-09-18 评审回修：扫描变更判定计入 UPDATE，播放命令恢复退出守卫

- `Services/MusicDatabaseService.Scanning.cs`：`CommitScanBatchAsync` 返回新增行与 UPDATE 命中行数，`RescanFolderCoreAsync` 一并计入变更数——修复既有文件仅元数据更新（外部改标签/重写）被误判"无变更"、启动后 UI 不刷新且 `UpdateTime` 已前移导致后续启动不再补偿的问题
- `Services/PlaybackCommands.cs`：`CanPlay` 恢复 `_lifecycle.IsReady` 守卫——`IsPlaybackEngineReady` 只在置位时包含 Ready，退出转 Stopping 后不复位，此前退出窗口期播放命令仍可达后端；统一成员缩进
- `_tools/FolderScanRegression/RegressionSuite.cs`：修正断言（插入时已保存精确文件时间，紧邻扫描本就无变更），新增"文件时间戳变化→报告有变更"正向用例
- `_tools/LifecycleRegression/Program.cs`、`Stubs.cs`：Ready 后置 `IsPlaybackEngineReady`（对齐引擎轨置位时机），桩属性改为可通知
- `docs/ApplicationLifecycle.md`、`docs/LegalAndStartup.md`：启动文档同步"音频进程与 IPC 先于协议拉起"新语义；历史验证记录标注改序时间点，改序后实机复验未执行
- 兼容：仅修改变更判定与命令守卫，无数据库结构/设置迁移；两个回归套件实跑全绿、主工程构建 0 错误

## 2026-09-18 全局进度指示：进度环统一收归 MainPage 标题栏，支持多操作并发显示

- `ViewModel/ProgressCenter.cs`：新增全局进行中任务中心（`Begin`/`Report`/`Complete` 按 Key 管理条目，非 UI 线程调用自动转派 DispatcherQueue）；多操作横排并列、各自显示百分比，**不做跨操作加权平均**（新操作加入会使平均值倒退，观感等同进度回退），仅"恰好一个操作且其上报百分比"时进度环用确定进度并显示独立百分比元素，否则不定进度
- `View/MainPage.xaml`：标题栏 AppTitle 旁的任务指示器改为绑定 ProgressCenter——环 + 百分比 + 操作文本横排，承接原 MusicBrowsePage 顶栏环的全部功能（任何页面与播放详情页均可见）
- `View/MusicBrowsePage/MusicBrowsePage.xaml`：移除顶栏传输进度环、百分比文本与常隐的"正在传输"TextBlock
- `ViewModel/AppViewModel.cs`：移除 `ProcessRingVisibility`/`ProcessRingPercent(Text)` 与标题栏任务派生属性（`IsTitleBarTask*`/`TitleBarTaskText`/`LibraryScanPercent*`/`IsLibraryScanning`/`IsLibraryLoading`/`IsIpcConnecting`），新增 `Progress` 中心；`TransmitFileToUsb` 改注册 `UsbTransmitting` 条目
- `Services/StartupCoordinator.cs`：IPC 连接、库加载、启动扫描注册到 ProgressCenter（扫描百分比经 `Report` 上报，单调保护移入中心）
- `Services/LibraryWatcherService.cs`：文件监视重扫注册 `LibraryRescanning` 条目；不再手工 `TryEnqueue` 切换可见性（修复：重扫期间百分比残留上一轮传输值、并发操作互相隐藏进度环）
- `ViewModel/Pages/MusicBrowseViewModel.cs`：移除 `ShowTransmission`/`HideTransmission`
- `Strings/*/Resources.resw` ×6：新增 `ProgressConnecting`/`ProgressLoadingLibrary`/`ProgressScanning`/`ProgressRescanning`/`ProgressTransmitting`；删除 `TitleBarTask*` 与 `Transmitting.Text`
- `_tools/LifecycleRegression/Stubs.cs`：桩同步（`ProgressCenter`/`ToolUtils.GetString` 空桩，移除 `ProcessRingVisibility`）

## 2026-09-18 启动扫描无变更不再刷新页面

- `Services/InitialFileScan.cs`：`InitialScan`/`Deduplication` 改返回 `bool`（本轮是否产生数据库变更）；目录扫描中途失败按有变更保守处理
- `Services/StartupCoordinator.cs`：`ScanLibraryAsync` 仅在扫描有变更（或失败可能已提交批次）时调用 `RefreshSongsSourceAsync`——数据未变时列表不再被 Reset 二次重置，消除启动"闪两次"；完成日志附带变更结果
- `_tools/FolderScanRegression/RegressionSuite.cs`：补断言——重试扫描（有提交）返回 true、随后无变更扫描返回 false
- 兼容：`ScanChangedFolderAsync` 既有返回值（新增/更新/删除计数）透传，无数据库结构变化

## 2026-09-18 移除启动 LoadingGrid：主界面即刻显示

- `MainWindow.xaml(.cs)`：删除 LoadingGrid 过渡层；`ShowMainPage()` 只注入 MainPage
- `Services/StartupCoordinator.cs`：`ShowMainPage()` 提前到窗口内容加载后（用户协议之前，首装弹窗覆盖在主界面之上）；新增 `IsLibraryLoading` 指示（库任务创建前置 true、主轨 WhenAll 后置 false）；版本更新弹窗从 `StartAsync` 末尾移至 `EnableInteraction` 后台弹出（不再阻塞交互启用，关闭后才记录已读版本）
- `ViewModel/AppViewModel.cs`：新增 `IsLibraryLoading`，标题栏任务指示器扩为三态（连接音频引擎/扫描音乐库/加载音乐库）；`NotifySongsSourceChanged` 在未 Ready 时改刷当前页（`RefreshDataSource`）——主界面先行显示后缓存库到达需补刷视图，成本与首次导航相同
- `Strings/*/Resources.resw` ×6：新增 `TitleBarTaskLoadingLibrary`；删除仅 LoadingGrid 使用的 `LoadingText.Text`
- 行为变更：启动无全屏 Loading 过渡，列表数据到达后流入（空库占位防闪逻辑不变）；版本弹窗与后台扫描指示器可能同时出现

## 2026-09-18 启动提速：IPC 连接前置、主界面不再等待播放引擎

- `Services/StartupCoordinator.cs`：AudioPlayer.exe 拉起与 IPC 连移到 `StartAsync` 最前（用户协议之前），与数据库初始化、协议阅读并行；主轨 `Task.WhenAll` 只等许可 + 缓存库，LoadingGrid 不再等 IPC；新增引擎并行轨（等 IPC+许可+缓存库后 `InitializeMusic` 首推），`RetryStartupCorrectionsAsync` 移至引擎轨完成后触发
- `Services/IpcService.cs`：新增 `IsConnected`；重试循环检测退出（Dispose）时静默返回，协议被拒绝不再触发 20 秒失败路径
- `ViewModel/AppViewModel.cs`：新增 `IsPlaybackEngineReady`（Ready + IPC 连接 + 首推完成，由 StartupCoordinator 统一刷新）、`IsIpcConnecting`、`IsTitleBarTaskActive/Text/Indeterminate`
- `Services/PlaybackCommands.cs`：`CanPlay` 改判 `IsPlaybackEngineReady`，并订阅其变化刷新全部命令可用性（SMTC/任务栏随 CanExecuteChanged 联动置灰）
- `ViewModel/Pages/MusicBrowseViewModel.cs`：`PlayMusic` 入口在引擎未就绪时直接返回（双击列表等无按钮入口）
- `Utils/BindUtils.cs`、`View/MainPage.xaml`、`View/PlayingDetailPage.xaml`：新增 `IsPlaybackEntryEnabled`/`IsSwitchEntryEnabled`，主界面与播放详情页播放控制按钮在引擎就绪前置灰；AppTitleBar ProgressRing 改为通用任务指示器，显示当前任务（连接音频引擎/扫描音乐库）+ 扫描百分比
- `Strings/*/Resources.resw` ×6：新增独立键 `TitleBarTaskConnecting`、`TitleBarTaskScanning`
- 行为变更：协议确认前即拉起 AudioPlayer.exe（拒绝协议或启动失败时由 ShutdownCoordinator 清理）；Ready 不再隐含 IPC 已连接，窗口可先显示、按钮置灰至引擎就绪

## 2026-09-18 Win2D 封面移除、动画文本块转正

- `View/PlayingDetailPage.xaml(.cs)`：移除 `aic:AlbumArtControl`、`xmlns:aic`、`CoverCacheBasePath` 赋值与 Dispose；经典 `ImageSwitcher` 封面改为始终加载（原与 Win2D 封面按开关联斥）
- `Model/SaveSettings.cs`、`ViewModel/AppViewModel.Settings.cs`、`Services/MusicDatabaseService.cs`：移除 `IsWin2dCoverImageControlEnable` 定义与读写；`IsWin2dAnimatedText` 默认 `true`
- `View/SubView/Settings/CoverBackgroundSettingsControl.xaml`、`Strings/*/Resources.resw` ×6：删除"Win2d封面"卡片与 `Win2dCover.Text`；`Win2dAnimatedTitle.Text` 去掉"（实验性）"
- `External/AnimatedWin2dControls` 实现按约定保留，仅主程序不再引用
- 兼容：旧 Settings.json 残留键被 System.Text.Json 默认跳过，下次保存自然消失；曾开启 Win2D 封面的用户回到经典封面

## 2026-09-18 逐字歌词默认启用

- `Model/SaveSettings.cs`、`Model/AppSettings.cs`、`ViewModel/AppViewModel.Settings.cs`：`EnableAdvancedLyricsEffect`（主界面逐字特效）、`IsDesktopLyricsKaraokeEnabled`（桌面歌词逐字渲染器）默认 `false` → `true`
- `DesktopLyrics/DesktopLyricsViewModel.cs`：同步"默认关"注释
- 语义：仅对全新安装生效；存量用户 Settings.json 中显式保存的值优先生效，不做强制迁移
