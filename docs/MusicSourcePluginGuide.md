# Sincerus 音乐来源插件开发指南

Sincerus 支持以「文件夹即插件」的方式扩展网络音乐来源，与社区着色器背景插件保持一致的放置与热重载体验。

## 1. 安装与热重载

1. 打开播放器的「音乐来源」页，点击右上角「添加来源」→「打开来源插件目录」（默认路径为 `%USERPROFILE%\Documents\OriginalSoundPlayer\SourcePlugins\`）。
2. 将插件文件夹直接放入该目录（支持直接解压出的一层嵌套目录），无需重启应用，300ms 防抖后自动扫描加载。
3. 官方参考示例见：
   - 网盘/目录树（`tree`）：[`docs/SourcePluginSamples/openlist/`](./SourcePluginSamples/openlist/)
   - 全球直播电台（`ondemand` + `liveStreams`）：[`docs/SourcePluginSamples/radiobrowser/`](./SourcePluginSamples/radiobrowser/)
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
- `capabilities`：`certificatePinning`、`covers`、`coverFallbackToOnlineMatch`、`perTrackCoverKey`、`lyrics`、`sidecarLyrics`、`rangeMetadataProbe`、`onDemand`（`searchTracks` / `searchAlbums` / `searchArtists` / `searchPlaylists` / `browse` / `liveStreams` / `urlResolver` / `qualities`）。
- `configFields`：最多 16 项，支持 `url`、`text`、`secret`、`toggle`、`choice`、`number`，支持 `required`、`immutableAfterCreate` 与 `visibleWhen` 条件显隐。

## 4. 脚本沙箱与宿主 API（Jint 4）

插件运行在进程内 Jint 4 严格沙箱中：

- 禁用 CLR 互操作、`eval`、`new Function` 与文件系统访问。
- 沙箱调用分双执行通道隔离（后台扫描通道 `Background` 与前台交互通道 `Interactive`，互不阻塞）：
  - 后台通道限额：最多 500,000 条语句、累计纯 JS CPU 时间 5 秒（不含 HTTP 网络等待）、单次托管分配 32 MiB。
  - 前台交互通道限额（`search` / `browse` / `getCollection` / `getTrack` / `resolveCover` / `resolveStream` / `resolveByMetadata`）：最多 250,000 条语句、累计纯 JS CPU 时间 8 秒（直链解析为 10 秒）、单次托管分配 24 MiB。
  - 公共约束：递归深度 64、正则超时 250ms、最多 10 次 HTTP 子请求；单页响应最多保留 24 个货架分区、200 条条目。
- 连续 3 次超时/超内存或进程级崩溃探针触发时，自动写入 `.state/quarantine.json` 隔离；修改插件文件导致内容哈希变化后自动解除隔离。

### 导出函数签名

```js
export async function authenticate(ctx, input)        // 返回 { accountId, token, expiresAt?, state? }（ondemand/resolver 可省略）
export async function probe(ctx, input)               // 轻量探活，失败可调用 ctx.fail("AuthenticationFailed")
export async function listDirectory(ctx, input)       // tree 模式：{ entries: [...], nextCursor }
export async function enumerateCatalog(ctx, input)    // catalog 模式：{ tracks: [...], nextCursor }
export async function browse(ctx, input)              // ondemand 模式：{ title?, sections?: [...], items?: [...], nextCursor? }（仅返回平铺 items + nextCursor 时，点击“查看更多”会传入 nodeId: "root"）
export async function search(ctx, input)              // ondemand 模式：{ items: [...], nextCursor?, totalHint? }
export async function getCollection(ctx, input)       // ondemand 模式：{ meta, tracks: [...], nextCursor? }
export async function getTrack(ctx, input)            // ondemand 模式：单个 OnDemandItem 或 null
export async function resolveStream(ctx, input)       // 返回 { url, method?, headers?, canSeek?, length?, etag?, modified?, expiresAt?, expiresInSeconds?, followRedirects?, isLiveStream?, isHls?, quality? }（注：当前版本尚未实现 HLS/m3u8 播放，isHls: true 或 .m3u8 链接会被宿主明确拒绝并提示功能未就绪）
export async function resolveByMetadata(ctx, input)   // resolver 模式：按 input.resolverQuery { title, artist, album?, durationMs?, preferredQuality? } 返回同 resolveStream 或 null
export async function resolveCover(ctx, input)        // 可选：返回 { url, headers?, followRedirects? } 或 null（ondemand 也可直接把封面 URL 放在 coverId，仍经由 HostHttpProxy 白名单代理）
export async function readLyrics(ctx, input)          // 可选：返回 { candidates: ["[00:00.00]..."] }
```

### 凭据占位符安全机制

用户填写的 `secret` 字段保存在 Windows `PasswordVault`，**不会明文暴露给 JS 内存**。插件可通过以下方式安全使用凭据：

- `ctx.hasSecret("password")`：判断用户是否填写了该密钥字段。
- 在 `ctx.http.request(...)` 的 `url`、`headers`、`body` 以及 `ctx.crypto.*Secret(...)` 中使用占位符：
  - `{{secret:key}}`：原样替换（适用于请求头，如 `Authorization: Bearer {{secret:token}}`）。
  - `{{secretJson:key}}`：JSON 字符串内容转义后替换（适用于 JSON 请求体中的字符串字面量，防止引号/反斜杠破坏 JSON）。
  - `{{secretUri:key}}`：URI 编码后替换（适用于查询参数）。
- 占位符仅在请求目标命中用户服务器或 `permissions.hosts` 白名单时展开，绝不会发送到未授权主机或跨源重定向目标。
