# Sincerus 音乐来源插件开发指南

Sincerus 支持以「文件夹即插件」的方式扩展网络音乐来源，与社区着色器背景插件保持一致的放置与热重载体验。

## 1. 安装与热重载

1. 打开播放器的「音乐来源」页，点击右上角「添加来源」→「打开来源插件目录」（默认路径为 `%USERPROFILE%\Documents\OriginalSoundPlayer\SourcePlugins\`）。
2. 将插件文件夹直接放入该目录（支持直接解压出的一层嵌套目录），无需重启应用，300ms 防抖后自动扫描加载。
3. 官方参考示例见：
   - 网盘/目录树（`tree`）：[`docs/SourcePluginSamples/openlist/`](./SourcePluginSamples/openlist/)
   - 全球直播电台（`ondemand` + `liveStreams`）：[`docs/SourcePluginSamples/radiobrowser/`](./SourcePluginSamples/radiobrowser/)
   - 酷我在线搜索与 LX 解析（单曲、歌手、专辑及输入联想）：[lx-online](./SourcePluginSamples/lx-online/)。这是独立的点播插件。直接导入其他 LX 脚本不会自动获得搜索能力。
   - 互联网档案馆公有领域录音（创作者、归档条目、录音及输入联想）：[archive-audio](./SourcePluginSamples/archive-audio/)
   - CC 在线点播曲库（`ondemand` + 搜索/专辑/歌单）：[`docs/SourcePluginSamples/jamendo/`](./SourcePluginSamples/jamendo/)
   - 独立元数据直链解析器（`resolver`）：[`docs/SourcePluginSamples/resolver-template/`](./SourcePluginSamples/resolver-template/)

## 2. 目录结构与限额

```text
SourcePlugins/
  openlist/
    manifest.json   # 清单文件（<= 128 KiB）
    source.js       # ES Module 入口脚本（每个 .js/.mjs <= 512 KiB）
```

- 最多加载 64 个插件目录；单插件最多 32 个文件、16 个子目录、总大小不超过 4 MiB。
- 禁止符号链接 / Junction 与目录穿越；仅允许插件内部相对路径 `import`（如 `import { helper } from "./util.js"`）。

## 3. `manifest.json`（Schema v1 / v2）

关键字段：

- `schemaVersion`：支持 `1` 与 `2`（二期在线发现与直链解析推荐使用 `2`）。
- `id`：全局唯一标识，匹配 `^[a-z0-9][a-z0-9._-]{2,63}$`，不得以 `builtin:` 开头。
- `catalogMode`：
  - `"catalog"`：媒体服务器型，导出 `enumerateCatalog` 分页返回结构化曲目。
  - `"tree"`：目录树/网盘型，导出 `listDirectory` 分页返回目录项，支持目录树勾选、Range 元数据探测与同目录侧车歌词（`.lrc`/`.ttml`）。
  - `"ondemand"`：非全量入库在线搜索/浏览/电台源。支持在独立「发现」页、全局联邦搜索和首页异步在线货架中试听，不强制写入曲库表（仅主动收藏/加歌单时按需单曲物化；电台独立收藏于 `PinnedRadioStation`）。
  - `"resolver"`：独立音频直链解析器（仅导出 `resolveByMetadata`），接收曲目元数据与期望音质返回可播音频流，用于配合元数据搜索源或首页 Last.fm 库外发现卡片实时换链播放，并支持按优先级多解析器自动回退。
- `permissions`：
  - `usesUserBaseUri`：是否允许访问用户配置的服务器地址。
  - `allowPrivateNetwork`：是否允许访问局域网 / `127.0.0.1`（自建服务设为 `true`，纯公网服务必须设为 `false`）。
  - `hosts`：固定允许访问的域名白名单（支持精确域名与单级通配符 `*.example.com`）。
  - `allowCrossOriginMediaRedirects`：是否允许媒体流 302 跳转至其他域名（跨源重定向自动剥离 `Authorization` 与 `Cookie`）。
  - `allowedMediaHeaders`：允许附带到音频/封面直链请求的非认证请求头白名单（如 `Referer`、`User-Agent`）。
- `capabilities`：`certificatePinning`、`covers`、`coverFallbackToOnlineMatch`、`perTrackCoverKey`、`lyrics`、`sidecarLyrics`、`rangeMetadataProbe`、`onDemand`（`suggest` / `searchTracks` / `searchAlbums` / `searchArtists` / `searchPlaylists` / `browse` / `liveStreams` / `urlResolver` / `qualities`）。
- `configFields`：最多 16 项，支持 `url`、`text`、`secret`、`toggle`、`choice`、`number`，支持 `required`、`immutableAfterCreate` 与 `visibleWhen` 条件显隐。

## 4. 脚本沙箱与宿主 API（Jint 4）

插件运行在进程内 Jint 4 严格沙箱中：

- 禁用 CLR 互操作、`eval`、`new Function` 与文件系统访问。
- 沙箱调用分双执行通道隔离（后台扫描通道 `Background` 与前台交互通道 `Interactive`，互不阻塞）：
  - 后台通道限额：最多 500,000 条语句、累计纯 JS CPU 时间 5 秒（不含 HTTP 网络等待）、单次托管分配 32 MiB。
  - 前台交互通道限额（`suggest` / `search` / `browse` / `getCollection` / `getTrack` / `resolveCover` / `resolveStream` / `resolveByMetadata`）：最多 250,000 条语句、累计纯 JS CPU 时间 8 秒（直链解析为 10 秒）、单次托管分配 24 MiB。
  - 公共约束：递归深度 64、正则超时 250ms、最多 10 次 HTTP 子请求；单页响应最多保留 24 个货架分区、200 条条目。
- 连续 3 次超时/超内存或进程级崩溃探针触发时，自动写入 `.state/quarantine.json` 隔离；修改插件文件导致内容哈希变化后自动解除隔离。

### 导出函数签名

```js
export async function authenticate(ctx, input)        // 返回 { accountId, token, expiresAt?, state? }（ondemand/resolver 可省略）
export async function probe(ctx, input)               // 轻量探活，失败可调用 ctx.fail("AuthenticationFailed")
export async function listDirectory(ctx, input)       // tree 模式：{ entries: [...], nextCursor }
export async function enumerateCatalog(ctx, input)    // catalog 模式：{ tracks: [...], nextCursor }
export async function browse(ctx, input)              // ondemand 模式：{ title?, sections?: [...], items?: [...], nextCursor? }（仅返回平铺 items + nextCursor 时，点击“查看更多”会传入 nodeId: "root"）
export async function suggest(ctx, input)             // 可选：input.query、input.kind、input.limit → { items: ["候选词", ...] }
export async function search(ctx, input)              // ondemand 模式：{ items: [...], nextCursor?, totalHint? }
export async function getCollection(ctx, input)       // ondemand 模式：{ meta, tracks: [...], nextCursor? }
export async function getTrack(ctx, input)            // ondemand 模式：单个 OnDemandItem 或 null
export async function resolveStream(ctx, input)       // 返回 { url, method?, headers?, canSeek?, length?, etag?, modified?, expiresAt?, expiresInSeconds?, followRedirects?, isLiveStream?, isHls?, quality? }（注：当前版本尚未实现 HLS/m3u8 播放，isHls: true 或 .m3u8 链接会被宿主明确拒绝并提示功能未就绪）
export async function resolveByMetadata(ctx, input)   // resolver 模式：按 input.resolverQuery { title, artist, album?, durationMs?, preferredQuality? } 返回同 resolveStream 或 null
export async function resolveCover(ctx, input)        // 可选：返回 { url, headers?, followRedirects? } 或 null（ondemand 也可直接把封面 URL 放在 coverId，仍经由 HostHttpProxy 白名单代理）
export async function readLyrics(ctx, input)          // 可选：返回 { candidates: ["[00:00.00]..."] }
```

### 在线联想、搜索与详情

- `catalogMode: "ondemand"` 的插件可在 `capabilities.onDemand` 中设置 `suggest: true`，同时声明至少一种搜索能力并导出 `suggest`。旧插件默认关闭，不会用常规搜索模拟输入联想。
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

本节适用于使用 LX 事件接口的脚本。播放器不自动运行裸 `.js`。先阅读代码，确认服务和媒体均已获得使用授权，再从仓库根目录用 PowerShell 7 运行 [Import-LxSource.ps1](../_tools/LxSource/Import-LxSource.ps1)。转换在本机完成，不联网、不执行输入脚本。工具生成标准 v2 插件目录，保留原有沙箱和网络限制。

### 5.1 用示例目录搜索并播放本机测试音调

1. 在第一个 PowerShell 窗口运行以下命令。服务仅监听本机，提供固定的 JSON 路由和仓库测试音调。按 Ctrl+C 停止。

```powershell
./_tools/LxSource/Serve-TestTone.ps1
```

2. 在第二个窗口运行以下命令。请先核对 [示例脚本](../_tools/LxSource/example/test-source.js) 和 [本地目录](../_tools/LxSource/example/tracks.json)。`-Reviewed` 表示你已经审阅输入。输出目录可按需改到“音乐来源 → 添加来源 → 打开来源插件目录”显示的位置。

```powershell
$root = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'OriginalSoundPlayer/SourcePlugins'
./_tools/LxSource/Import-LxSource.ps1 -Name local -ScriptPath './_tools/LxSource/example/test-source.js' -Catalog './_tools/LxSource/example/tracks.json' -UseOwnServer -OutputRoot $root -Reviewed
```

3. 在播放器的“音乐来源”中添加 `LX · local`，核对服务地址与私网权限，填入 `http://127.0.0.1:51947/`。测试连接并保存。打开“发现”页搜索 `Local tone`，或允许来源参与全局搜索后使用全局搜索。点击搜索结果播放。该示例的 `kw` 和 `test001` 只是本机测试标识。
4. 传入 `-Catalog` 会创建 `ondemand` 来源。搜索范围限于导入的 JSON 数组，支持 1–2,000 条记录，每条包含 `source`、字符串 `id`、`title`，可选 `artist` 和 `album`。目录和每个脚本都须满足 512 KiB 限额。平台代码支持 `kw`、`kg`、`tx`、`wy`、`mg`。ID 为 1–128 个 ASCII 字母、数字、短横线或下划线，组合键不能重复。

### 5.2 为已有搜索来源添加独立解析器

对于已审核的公网脚本，把以下路径和示例域名换成实际获准使用的脚本、接口和媒体域名。公网模式仅接受精确主机名，最多 32 个。请勿为解决公网连接问题启用私网权限。`-UseOwnServer` 供自建服务使用，只授权在界面填写的同源服务，不能和 `-AllowedHost` 同时使用。

```powershell
$root = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'OriginalSoundPlayer/SourcePlugins'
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
