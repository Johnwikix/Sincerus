# Sincerus 音乐来源插件开发指南

Sincerus 支持以「文件夹即插件」的方式扩展网络音乐来源，与社区着色器背景插件保持一致的放置与热重载体验。

## 1. 安装与热重载

1. 打开播放器的「音乐来源」页，点击右上角「添加来源」→「打开来源插件目录」（默认路径为 `%USERPROFILE%\Documents\OriginalSoundPlayer\Plugins\Sources\`）。
2. 将插件文件夹直接放入该目录（支持直接解压出的一层嵌套目录），无需重启应用，300ms 防抖后自动扫描加载。
3. 官方参考示例见：
   - 网盘/目录树（`tree`）：[`docs/SourcePluginSamples/openlist/`](./SourcePluginSamples/openlist/)
   - [LX · 酷我音乐（杰翔）](./SourcePluginSamples/lx-online/)（`ondemand`，包 v3）：六个首页分区、排行榜、四类检索与联想、分页和三类集合详情。布局由 [ui.json](./SourcePluginSamples/lx-online/ui.json) 声明。普通 LX 脚本单独导入时没有这些目录和布局能力。

升级时请在 `文档\OriginalSoundPlayer\Plugins\Sources` 安装当前清单格式的完整插件。播放器只监听这个目录。旧清单需按来源类型重新核对必需导出、权限和最低宿主版本。

## 2. 目录结构与限额

```text
Plugins/Sources/
  openlist/
    manifest.json   # 清单文件（<= 128 KiB）
    source.js       # ES Module 入口脚本（每个 .js/.mjs <= 512 KiB）
```

- `Plugins\Sources` 最多加载 64 个插件目录。单个插件最多包含 32 个文件和 16 个子目录，总大小不超过 4 MiB。
- 禁止符号链接 / Junction 与目录穿越；仅允许插件内部相对路径 `import`（如 `import { helper } from "./util.js"`）。

## 3. `manifest.json`（Schema 3）

关键字段：

- `schemaVersion` 固定为 `3`，`minHostVersion` 至少为 `1.5.0`。v1、v2 和未声明版本的包在加载脚本前被拒绝。可选的 [UI v1](#6-点播来源自定义发现页包-v3布局-v1) 是独立的布局格式。
- `id`：全局唯一标识，匹配 `^[a-z0-9][a-z0-9._-]{2,63}$`，不得以 `builtin:` 开头。
所有来源都须导出 `probe`。按 `catalogMode` 选择其余接口。

| 来源类型 | 必需导出（另加 `probe`） | 行为 |
| --- | --- | --- |
| `tree` 目录曲库 | `authenticate`、`listDirectory`、`resolveStream` | OpenList 等网盘逐目录分页，勾选目录后扫描入库。可按需探测标签、读取同目录歌词 |
| `catalog` 媒体曲库 | `authenticate`、`enumerateCatalog`、`resolveStream` | 按游标分页返回结构化曲目并扫描入库 |
| `ondemand` 点播或电台 | `resolveStream`，以及按能力声明的 `browse` 或 `search` | 在发现页浏览。单曲只在收藏或加入歌单时按需入库。电台须声明 `liveStreams`，返回 `kind: "radio"`，单独收藏和播放 |
| `resolver` 直链解析 | `resolveByMetadata` | 只解析元数据请求，不注册曲库或发现页 |

只有 `ondemand` 能声明自定义发现页。声明 `urlResolver` 还须导出 `resolveByMetadata`。插件执行前会检查权限批准记录，空批准值不能用于激活。

- `permissions`：
  - `usesUserBaseUri`：是否允许访问用户配置的服务器地址。
  - `allowPrivateNetwork`：是否允许访问局域网 / `127.0.0.1`（自建服务设为 `true`，纯公网服务必须设为 `false`）。
  - `hosts`：固定允许访问的域名白名单（支持精确域名与单级通配符 `*.example.com`）。
  - `allowCrossOriginMediaRedirects`：是否允许媒体流 302 跳转至其他域名（跨源重定向自动剥离 `Authorization` 与 `Cookie`）。
  - `allowedMediaHeaders`：允许附带到音频/封面直链请求的非认证请求头白名单（如 `Referer`、`User-Agent`）。
- `capabilities`：`certificatePinning`、`covers`、`coverFallbackToOnlineMatch`、`perTrackCoverKey`、`lyrics`、`sidecarLyrics`、`rangeMetadataProbe`、`download`、`onDemand`（`nativePlaylistPicker` / `suggest` / `searchTracks` / `searchAlbums` / `searchArtists` / `searchPlaylists` / `browse` / `liveStreams` / `urlResolver` / `qualities`）。
- `configFields`：最多 16 项，支持 `url`、`text`、`secret`、`toggle`、`choice`、`number`，支持 `required`、`immutableAfterCreate` 与 `visibleWhen` 条件显隐。

### 点播来源的账号与队列

- **换账号或服务器时请添加新来源。** 点播来源已有入库曲目或固定电台时，宿主禁止直接更改服务器地址、用户名及公开账号标识。公开字段名 `username`、`userId`、`account`、`accountId`、`login` 按不区分大小写识别。插件使用其他账号标识时，应声明 `immutableAfterCreate: true`。语言等普通偏好无需确认账号。
- **原账号更新凭据时**，若该来源已有上述记录，修改或清除原凭据前需要确认仍属同一账号。已保存的歌曲和个人关系保留。队列用来源版本摘要核对临时曲目归属，摘要不包含明文凭据。配置变化前的临时曲目可能需要从原来源重新选择。
- 点播插件的会话只接收当前清单声明的 `secret` 字段。更新后移除的字段不会再传给插件。当前清单没有任何密钥字段时，创建点播会话无需读取凭据库。
- 旧检查点没有来源摘要时，宿主只接受从未修改、无需用户服务器地址或账号、没有配置字段和用户配置且仍已授权的公开来源。无法核对的临时曲目不会拿新账号重新解析或写入。仍在启用来源中的队列项可保留原有顺序和身份，请切回原账号并重新选曲。
- 插件根目录不再允许列举时，宿主取消旧脚本任务。恢复访问权限后重新扫描并核对来源状态。

## 4. 脚本沙箱与宿主 API（Jint 4）

插件运行在进程内 Jint 4 严格沙箱中：

- 禁用 CLR 互操作、`eval`、`new Function` 与文件系统访问。
- 沙箱调用分双执行通道隔离（后台扫描通道 `Background` 与前台交互通道 `Interactive`，互不阻塞）：
  - 后台通道限额：最多 500,000 条语句、累计纯 JS CPU 时间 5 秒（不含 HTTP 网络等待）、单次托管分配 32 MiB。
  - 前台交互通道限额（`suggest` / `search` / `browse` / `getCollection` / `getTrack` / `resolveCover` / `resolveStream` / `resolveByMetadata`）：最多 250,000 条语句、累计纯 JS CPU 时间 8 秒（直链解析为 10 秒）、单次托管分配 24 MiB。
  - 公共约束：递归深度 64、正则超时 250ms、最多 10 次 HTTP 子请求；单次响应最多保留 24 个货架分区、200 条条目。单源搜索和详情在接近列表底部时通过 `nextCursor` 自动续页，累计条数不受单次响应上限限制。末页请省略游标，同一列表不得重复返回旧游标。
- 连续 3 次超时/超内存或进程级崩溃探针触发时，按脚本执行摘要写入 `.state/execution-v3/quarantine.json`。只修改 `ui.json` 不会让同一份故障脚本重新执行。

### 导出函数签名

```js
export async function authenticate(ctx, input)        // 返回 { accountId, token, expiresAt?, state? }（ondemand/resolver 可省略）
export async function probe(ctx, input)               // 轻量探活，失败可调用 ctx.fail("AuthenticationFailed")
export async function listDirectory(ctx, input)       // tree 模式：{ entries: [...], nextCursor }
export async function enumerateCatalog(ctx, input)    // catalog 模式：{ tracks: [...], nextCursor }
export async function browse(ctx, input)              // ondemand 模式：{ title?, sections?: [...], items?: [...], nextCursor? }（平铺根续页沿用原空节点、游标和页长）
export async function suggest(ctx, input)             // 可选：input.query、input.kind、input.limit → { items: ["候选词", ...] }
export async function search(ctx, input)              // ondemand 模式：{ items: [...], nextCursor?, totalHint? }
export async function getCollection(ctx, input)       // ondemand 模式：{ meta, tracks: [...], nextCursor? }
export async function getTrack(ctx, input)            // ondemand 模式：单个 OnDemandItem 或 null
export async function resolveStream(ctx, input)       // 返回 { url, method?, headers?, canSeek?, length?, etag?, modified?, expiresAt?, expiresInSeconds?, followRedirects?, isLiveStream?, isHls?, quality? }（注：当前版本尚未实现 HLS/m3u8 播放，isHls: true 或 .m3u8 链接会被宿主明确拒绝并提示功能未就绪）
export async function resolveByMetadata(ctx, input)   // resolver 模式：按 input.resolverQuery { title, artist, album?, durationMs?, preferredQuality? } 返回同 resolveStream 或 null
export async function resolveCover(ctx, input)        // 可选：返回 { url, headers?, followRedirects? } 或 null（ondemand 也可直接把封面 URL 放在 coverId，仍经由 HostHttpProxy 白名单代理）
export async function readLyrics(ctx, input)          // 可选：返回 { candidates: ["[00:00.00]..."] }
```

### 用户手动下载

`tree`、`catalog`、`ondemand` 来源可在清单中声明 `capabilities.download: true`，并同时导出以下两个函数。默认关闭。纯 `resolver` 或缺少任一导出的插件声明下载会被拒绝。两次调用均通过后台通道传入当前会话、`input.trackId`、`input.path` 和 `input.reason === "download"`。

- `getDownloadOptions(ctx, input)` 根据当前账号和单曲的下载权限，按从高到低返回可下载的档位，例如 `["lossless", "high", "standard"]`。最多 16 档，每档 1–24 个字符，无首尾空白或控制字符，忽略大小写去重。只有原文件时返回 `["original"]`，无权限时返回 `[]`。播放品质列表、试听和播放缓存均不能作为下载授权。
- `resolveDownload(ctx, input)` 重新核实下载权限，按 `input.preferredQuality` 返回完整音频文件的 GET 下载信息。例如 `{ id: input.trackId, quality: input.preferredQuality, extension: "flac", url, length }`。前两项必须与请求完全相符，扩展名应来自实际文件。可使用媒体请求允许的请求头和重定向。禁止返回直播、HLS、试听或其他歌曲。
- 仅当当前档不可用但仍允许尝试下一档时，显式返回 `null`。鉴权、授权、网络或数据错误必须抛出异常或调用 `ctx.fail(...)`，不能返回 `null`。宿主不会用播放接口或其他来源补全下载。
- [OpenList 示例](SourcePluginSamples/openlist/source.js) 通过 [OpenList 文件接口](https://github.com/OpenListTeam/OpenList/blob/main/server/handles/fsread.go) 校验文件访问权，只使用服务器为该文件返回的 `raw_url`。仅下载自己有权保存的文件。

宿主在 `Plugins/Sources/.state/downloads/plugin-<插件 ID>-v1/` 下保存该插件上次选择的目录和下载记录。下载记录按来源配置及曲目标识隔离，同一首歌多次下载时使用最近一次成功保存的文件。路径不会传给脚本，下载操作也不会写入播放器曲库。更新脚本时请保留 `.state`。清除这些记录不会删除已下载的音频文件。

播放时优先读取记录中的文件。文件丢失、大小或最后修改时间改变、账号配置不匹配时，回到原有的播放流程。没有记录的历史文件不会按名称推断。

### 播放错误、探活和日志

- `resolveStream` 可用 `ctx.fail("TrackUnavailable")` 表示已核实当前曲目没有完整播放权限或不可用。播放器在队列内跳过该曲目。不能只凭 VIP 标签推断权限。
- 登录、网络、服务和响应格式问题可用 `ctx.fail("PlaybackRequestFailed")` 停止本次点播，不跳过后续曲目，也不尝试其他解析器。旧宿主未声明该能力时，请沿用原有错误码。
- 宿主检查来源可用性时，`probe` 的 `input.reason` 为 `"availability"`。同时支持公开和账号内容的来源可只检查公共服务。添加或编辑来源时的连接测试仍应校验所填账号。
- `ctx.log` 提供 `info`、`warn` 和新版的 `debug`、`error`。每次调用插件至多记录 16 条，每条至多 256 字符。仅使用固定的事件名称和错误类别，禁止记录凭据、请求或响应正文、媒体 URL 等敏感数据。
- 日志文件位于系统文档目录的 `OriginalSoundPlayer\Logs`，按日期及大小滚动，主日志保留最近 30 个文件。每条记录包含时间、级别、来源类型和消息。默认级别为 Information。在启动播放器前可设置环境变量 `Logging__LogLevel__WinUIMusicPlayer.Services.SourcePlugins` 为 `Debug`，仅调整来源插件日志的详细程度。支持 Trace、Debug、Information、Warning、Error、Critical 和 None。

### 在线歌单选择器

需要在线歌单的点播来源在清单中声明 `capabilities.onDemand.nativePlaylistPicker: true`，并提供文本字段 `userId`、密钥字段 `pairingKey`、私网权限和主机 `127.0.0.1`。该协议使用正整数 ID。只有已配置账号的单曲操作提供在线入口。未声明时沿用本地歌单。

用户主动打开在线入口后，播放器通过名称为 `Sincerus.Playlist.v1.<插件 ID>` 的同用户 Windows 命名管道申请单曲票据，再向固定本机助手获取歌单。助手独立检查账户及歌单归属。取票和提交由播放器处理，脚本不接收票据或选择结果。用户在播放器内确认后才提交。连接失败可重试加载，写入不自动重试。

### 在线联想、搜索与详情

- 分类栏在提交搜索后显示，清空输入后隐藏。切换布局的按钮显示目标布局的图标。
- schema 3 的 `getCollection` 可在艺术家、专辑的 `meta.details` 中提供纯文本 `facts`（最多 512 个 UTF-16 代码单元）和 `description`（最多 4096 个）。专辑可提供 `artistId` 和 `artistName` 以打开歌手详情。歌手可提供 `albumsNode`、`videosNode`、`similarNode`，点击后由宿主将相应节点 ID 传给同来源的 `browse`，支持原有分页和返回操作。未提供的字段不产生入口。
- MV 目录用 `kind: "video", isPlayable: false` 返回资料。点击只显示封面、标题、副标题和时长。不要把视频放进 `tracks`，也无需提供媒体地址。

- `catalogMode: "ondemand"` 的插件可在 `capabilities.onDemand` 中设置 `suggest: true`，同时声明至少一种搜索能力并导出 `suggest`。未声明时默认关闭，不会用常规搜索模拟输入联想。
- 在「发现」页的搜索框或此页的主导航搜索框输入，停顿 250 毫秒后向选定且启用的来源请求联想。选择「全部来源」时，只向允许参与全局搜索且支持当前类别与联想的来源发送关键词。其他页面的主导航框保留手动在线搜索入口，输入时不发送联想请求。
- `query` 去掉首尾空格后须为 1 至 256 个 UTF-16 代码单元。`kind` 是当前搜索类别，如 `track`、`artist` 或 `album`。按 `limit` 返回字符串数组，宿主会去重并过滤空词、控制字符、过长候选和输入原词，最多展示 8 个候选。单源联想超时为 4 秒，失败不影响手动搜索。
- 用上下键选词后按 Enter，或单击候选词，按当前类别调用 `search`。歌手、专辑结果使用对应的 `kind`、来源内稳定的 `id` 和 `isPlayable: false`。点击右侧箭头时，宿主将 `kind` 和 `collectionId` 传给 `getCollection`。搜索和详情均通过 `cursor`、`pageSize` 和结果里的 `nextCursor` 翻页。点击单曲时，`resolveStream` 收到的 `trackId` 来自该单曲的 `id`。

### 凭据占位符安全机制

用户填写的 `secret` 字段保存在 Windows `PasswordVault`，**不会明文暴露给 JS 内存**。插件可通过以下方式安全使用凭据：

- `ctx.hasSecret("password")`：判断用户是否填写了该密钥字段。
- 在 `ctx.http.request(...)` 的 `url`、`headers`、`body` 以及 `ctx.crypto.*Secret(...)` 中使用占位符：
  - `{{secret:key}}`：原样替换（适用于请求头，如 `Authorization: Bearer {{secret:token}}`）。
  - `{{secretJson:key}}`：JSON 字符串内容转义后替换（适用于 JSON 请求体中的字符串字面量，防止引号/反斜杠破坏 JSON）。
  - `{{secretUri:key}}`：URI 编码后替换（适用于查询参数）。
- 占位符仅在请求目标命中用户服务器或 `permissions.hosts` 白名单时展开，绝不会发送到未授权主机或跨源重定向目标。

## 5. 通过本地工具导入 LX 脚本

本节适用于使用 LX 事件接口的脚本。播放器不自动运行裸 `.js`。先阅读代码，确认服务和媒体均已获得使用授权，再从仓库根目录用 PowerShell 7 运行 [Import-LxSource.ps1](../_tools/LxSource/Import-LxSource.ps1)。转换在本机完成，不联网、不执行输入脚本。工具生成统一的 schema 3 插件目录，保留原有沙箱和网络限制。

### 5.1 用示例目录搜索并播放本机测试音调

1. 在第一个 PowerShell 窗口运行以下命令。服务仅监听本机，提供固定的 JSON 路由和仓库测试音调。按 Ctrl+C 停止。

```powershell
./_tools/LxSource/Serve-TestTone.ps1
```

2. 在第二个窗口运行以下命令。请先核对 [示例脚本](../_tools/LxSource/example/test-source.js) 和 [本地目录](../_tools/LxSource/example/tracks.json)。`-Reviewed` 表示你已经审阅输入。输出目录可按需改到“音乐来源 → 添加来源 → 打开来源插件目录”显示的位置。

```powershell
$root = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'OriginalSoundPlayer/Plugins/Sources'
./_tools/LxSource/Import-LxSource.ps1 -Name local -ScriptPath './_tools/LxSource/example/test-source.js' -Catalog './_tools/LxSource/example/tracks.json' -UseOwnServer -OutputRoot $root -Reviewed
```

3. 在播放器的“音乐来源”中添加 `LX · local`，核对服务地址与私网权限，填入 `http://127.0.0.1:51947/`。测试连接并保存。打开“发现”页搜索 `Local tone`，或允许来源参与全局搜索后使用全局搜索。点击搜索结果播放。该示例的 `kw` 和 `test001` 只是本机测试标识。
4. 传入 `-Catalog` 会创建 `ondemand` 来源。搜索范围限于导入的 JSON 数组，支持 1–2,000 条记录，每条包含 `source`、字符串 `id`、`title`，可选 `artist` 和 `album`。目录和每个脚本都须满足 512 KiB 限额。平台代码支持 `kw`、`kg`、`tx`、`wy`、`mg`。ID 为 1–128 个 ASCII 字母、数字、短横线或下划线，组合键不能重复。

### 5.2 为已有搜索来源添加独立解析器

对于已审核的公网脚本，把以下路径和示例域名换成实际获准使用的脚本、接口和媒体域名。公网模式仅接受精确主机名，最多 32 个。请勿为解决公网连接问题启用私网权限。`-UseOwnServer` 供自建服务使用，只授权在界面填写的同源服务，不能和 `-AllowedHost` 同时使用。

```powershell
$root = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'OriginalSoundPlayer/Plugins/Sources'
./_tools/LxSource/Import-LxSource.ps1 -Name approved -ScriptPath './reviewed/latest.js' -AllowedHost @('api.example.org','media.example.org') -OutputRoot $root -Reviewed
```

省略 `-Catalog` 会创建 `resolver` 来源。添加并测试该来源后，已有在线搜索插件可在曲目 `extraMeta` 字符串中显式提供可与解析器共享的标识，例如 `JSON.stringify({ lx: { source: "kw", id: "test001" } })`。主来源解析失败并触发回退时，宿主会把这两个值传给 `resolverQuery.platformHint` 和 `externalIdHint`。缺标识时 LX 解析器返回无匹配，不按标题猜 ID。此模式本身不提供搜索。

静态转换成功只表示生成了目录。脚本、适配器或目录内容发生变化会产生新插件 ID，请重新添加来源并停用旧配置。工具不会覆盖已有目录。上游脚本内的硬编码凭据或敏感内容不会被自动移除，不应把这类文件提交或分享。

### 5.3 兼容范围与故障判断

- 连接测试只校验离线初始化。适配器要求 `inited` 声明支持 `musicUrl` 的平台并注册 `request` 处理器。初始化期间拒绝网络访问，等待异步注册最多约 1.5 秒。解析阶段使用 `ctx.http.request`，支持 GET、HEAD、POST 的文本和 JSON 回调。域名限制、请求上限、重定向限制和原生播放器格式限制仍生效。
- 支持有限的定时回调和 MD5，未实现完整 LX 工具库、浏览器 API、远程更新、动态代码编译和额外加密接口。`ctx.delay(ms)` 在单次调用内最多 32 次，总等待窗口约 10 秒，调用结束时取消尚未完成的延迟。脚本的单次取消操作抑制其回调，底层 HTTP 由宿主在整次调用结束或超时时取消。
- 核对 [pdone/lx-music-source 固定快照](https://github.com/pdone/lx-music-source/tree/d078706ccc26956d9141044c6e5195ba8e833958) 的 19 个 `latest.js`。17 个可静态转换，15 个在屏蔽所有网络和用户配置的隔离宿主中通过初始化。未测试这些外部服务的实际取链、媒体可用性或解码。

| 阶段 | 样本 | 结果 |
| --- | --- | --- |
| 离线初始化通过 | allinone、changqing、doubao、feichangdao、flower、grass、helloworld、huanyin、huibq、jiexiang、qdy、qingliang、suyin、xinghai、xinglan | 已注册目标事件和支持的平台 |
| 转换拒绝 | fish、hyw | 分别为脚本 686,153 字节超限、使用动态编译 |
| 初始化拒绝 | juhe、yuningxi | 前者依赖远端 `/init.conf`，后者触发 `PluginMemoryLimit` |

开发者可在独立目录上运行 `dotnet run --project ./_tools/SourcePluginRegression -c Release -- --lx-preflight <已审核的转换目录根路径>`。该模式使用生产扫描器、Jint 及拒绝全部网络目的地的权限，仅做初始化，任一失败时返回非零退出码。普通导入无需回归工程或 .NET SDK。

## 6. 点播来源自定义发现页（包 v3，布局 v1）

### 6.1 启用、切回和升级

最低要求是 **1.5.0 且包含当前清单协议的构建**。已有来源和新添加的来源均默认使用原生页。不同插件可以调整首页、搜索分类和详情操作的顺序。为保留你习惯的入口，只有你主动为某个来源选择定制布局后，该来源才会使用它。

1. 复制完整的 [lx-online](./SourcePluginSamples/lx-online/) 目录。已有旧版时，先将原目录备份到扫描目录外再替换。两版共用插件 ID 和曲目标识，不要并存。
2. 按第 1 节安装后，在“添加来源”中选中该插件，核对权限、测试并保存。打开“发现”，从“全部在线源”切到刚保存的单一来源。选择标题栏的四格图标“使用来源布局”。详情页同样有这个入口。来源需要处于启用、可用和已授权状态。
3. 再次点击四格图标“恢复默认布局”，只切换当前实例。右键打开菜单，选择“关闭所有来源布局”，可全局退回默认页。当前可用数据、搜索词和播放队列保留。全局关闭后，重新开启一个实例不会恢复其他实例。已安装宿主会在本地设置记住选择，无法打开本地设置时仅本次进程有效。

发现页和详情页共用右上角的来源选择器、刷新和布局按钮。支持多个搜索类别时，输入关键词后显示分类，清空输入后收起。横排卡片用左右按钮翻页，鼠标滚轮可继续上下浏览页面。

全源搜索使用统一布局。可在聚合结果中打开具体来源的详情，随后返回原搜索。定制页和默认页共享收藏、固定电台、下一首和歌单命令。加入歌单要在宿主选择或创建个人歌单，已有的独立同步设置继续生效。查看来源歌单不会自动导入，也不会修改来源上的歌单。

同一插件只保留一个安装目录。更新前将要保留的副本备份到扫描目录外。

### 6.2 文件和入口

在可工作的点播包中保留原有身份、入口模块、能力、配置和授权字段。以下是合入 `manifest.json` 的字段片段。

```json
{
  "schemaVersion": 3,
  "minHostVersion": "1.5.0",
  "catalogMode": "ondemand",
  "ui": { "version": 1, "entry": "ui.json" }
}
```

- 点播来源要求 `probe`、`resolveStream` 和至少一种浏览或搜索能力。声明的浏览、搜索、联想分别需要 `browse`、`search`、`suggest` 导出。搜索艺术家、专辑或歌单还需 `getCollection`。电台搜索需要 `liveStreams` 和 `search`。纯直链解析器不适用。
- 布局文件仅允许包根目录的 `ui.json`，UTF-8、最多 64 KiB、JSON 最大深度 12。与 `manifest.json` 的入口脚本分开。省略 `ui` 继续用默认页。布局不执行脚本，不支持远程界面、XAML、表达式、任意属性路径或按名字调用 JS 函数。
- 文件内容只含 `pages` 数组，1 至 6 页，页面 `id` 唯一，`blocks` 每页 1 至 12 个。组件 `id` 在页内唯一，匹配 `^[a-z][a-z0-9_-]{0,31}$`。严格区分字段和枚举的大小写，禁止重复键和未列出的字段。

以下完整的 `ui.json` 适用于支持单曲和专辑搜索及专辑详情的点播来源。其他页面保留默认布局。实际条目与游标由原有导出提供。

```json
{
  "pages": [
    {
      "id": "home", "data": "none",
      "blocks": [
        { "id": "title", "type": "heading", "text": { "default": "Explore", "zh-CN": "探索音乐" } },
        { "id": "find", "type": "searchBox", "variant": "centered", "order": ["album", "track"] }
      ]
    },
    {
      "id": "search", "data": "search",
      "blocks": [
        { "id": "find", "type": "searchBox" },
        { "id": "results", "type": "items", "bind": "items", "view": "list",
          "viewByKind": { "album": "grid" }, "onItem": "primary",
          "actions": ["favorite", "addToPlaylist", "queueNext", "openAlbum"] }
      ]
    },
    {
      "id": "album", "data": "collection",
      "blocks": [
        { "id": "album", "type": "entityHeader", "bind": "meta", "shape": "square" },
        { "id": "controls", "type": "actionBar", "actions": ["playAll", "queueAllNext"] },
        { "id": "songs", "type": "items", "bind": "tracks", "view": "list", "onItem": "primary" }
      ]
    }
  ]
}
```

### 6.3 路由、组件和动作

| 页面 id | data | 最后一块 | 触发的查询 |
|---|---|---|---|
| `home` | `none` | 不放内容块 | 仅显示搜索入口，首页无浏览请求 |
| `home` | `browse` | `sections` 绑定 `sections` | 首次 `browse` 的节点为空，分区的“查看更多”使用返回的 `moreNodeId`。平铺根展开复用已加载数据，续页保留空节点、原游标和页长 |
| `search` | `search` | `items` 绑定 `items` | `search` 接收提交词、分类和分页参数 |
| `node` | `browse` | `items` 绑定 `items` | `browse` 接收实际节点与分页参数 |
| `artist`、`album`、`playlist` | `collection` | `items` 绑定 `tracks` | `getCollection` 接收对应的 `kind`、真实 `collectionId` 和分页参数 |

所有组件都有 `id` 与 `type`。除 `home/none` 外，每页恰好一个内容块且放在最后。

| type | 其他字段与约束 |
|---|---|
| `heading` | 每页至多两个。必填 `text` 字典，含 `default`，至多 16 个语言值，每值不超过 120 个 UTF-16 代码单元。按当前区域、语言、默认值依次取词 |
| `searchBox` | 只在首页与搜索页，各至多一个。有搜索能力而未声明时由宿主补入。可选 `variant` 为 `compact`、`inline` 或 `centered`，仅 `home/none` 支持居中。可选 `order` 用 `track`、`artist`、`album`、`playlist`、`radio` 排序，跳过不支持的类别并补齐其余可用类别。搜索页未指定时沿用首页顺序 |
| `entityHeader` | 集合页至多一个，要求 `bind: "meta"`。可选 `shape` 为 `square` 或 `circle` |
| `actionBar` | 集合页至多一个，`actions` 从 `playAll`、`queueAllNext` 选一项或两项，顺序由声明决定。只作用于已加载曲目 |
| `items` | 必填对应 `bind`、`onItem: "primary"` 和 `view`（`list` 或 `grid`）。仅搜索页可用 `viewByKind` 为实际支持的分类改视图 |
| `sections` | 必填 `bind: "sections"`、`onItem: "primary"`、`onMore: "openNode"` 和 `view`，额外可选 `shelf` 视图。`overrides` 数组按唯一 `sectionId` 覆盖 `view` 和/或 `size`，分区 ID 与翻页节点 ID 分开传递 |

两类内容块都可选卡片 `size`，`small/medium/large` 分别为 128/160/192 DIP，默认中等。可选 `actions` 数组用 `openAlbum`、`queueNext`、`favorite`、`addToPlaylist` 安排操作，数组项不可重复。适用的收藏和加歌单入口即使未列出也可在宿主菜单使用。脚本无法读取个人歌单目录、目标 ID 或收藏状态。电台的收藏动作对应固定电台，不提供歌曲入单。

来源返回的 `id` 须非空、无首尾空白或空字符，至多 512 个 UTF-16 代码单元。保留大小写和平台原值。单曲与电台可播，实体与节点不可播。打开专辑要求合法的 `albumId` 和集合导出，宿主不会从显示名猜测 ID。不合法的条目会被过滤。

底部播放栏按原来源实例调用可选的 `getTrack(ctx, { trackId })`。单曲可返回 `albumId` 和 `artistLinks: [{ name: "歌手名", id: "歌手 ID" }]`（至多 32 人），ID 须可直接用于该来源的 `getCollection`。多人合作时按所选歌手名称匹配，缺失或同名歧义时优先在原来源按对应类型搜索。该查询不需要返回播放地址。

### 6.4 排查与运维

| 表现 | 检查 |
|---|---|
| 看不到布局入口 | 先确认支持 v3 的宿主、启用且通过权限审核的单一来源、清单中的 `ui`。聚合和未声明布局的来源使用默认页 |
| 某一页回到默认布局 | 检查该页路由、数据块顺序、绑定、枚举和能力。修正后重新加载插件或重新启用布局 |
| 整套布局不可用 | 检查 UTF-8、重复页面 ID、文件大小及结构预算。缺文件或不支持的 UI 版本可使用默认页。非法入口路径、缺少必需导出和脚本语法错误会阻止加载插件 |
| 权限变更或已隔离 | 回到来源管理核对权限和脚本。默认页不会绕过停用、授权或隔离。只改布局不会解除相同 v3 脚本的执行隔离 |

**紧急暂停统一编辑。** 仅供部署者排查。先正常退出所有宿主进程，让已受理操作完成。为下次进程设置环境变量 `SINCERUS_DISABLE_MUSIC_ACTION_WRITES=1`，或在宿主启动配置 `runtimeOptions.configProperties` 中设置 `"Sincerus.DisableMusicActionWrites": true`。确保实际启动进程继承配置，打包应用的系统激活不一定继承当前终端变量。该值在统一服务构造时只读取一次。新的收藏、固定电台和添加歌曲到歌单操作会被拒绝，其他浏览、播放、队列及布局选择仍可用。这不冻结整个数据库或已有后台同步。正常退出后移除变量并撤销该配置，再启动即可恢复。不会在同一进程启动旧写入通路。
