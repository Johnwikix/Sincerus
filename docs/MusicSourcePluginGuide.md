# Sincerus 音乐来源插件开发指南

Sincerus 支持以「文件夹即插件」的方式扩展网络音乐来源，与社区着色器背景插件保持一致的放置与热重载体验。

## 1. 安装与热重载

1. 打开播放器的「音乐来源」页，点击右上角「添加来源」→「打开来源插件目录」（默认路径为 `%USERPROFILE%\Documents\OriginalSoundPlayer\Plugins\Sources\`）。
2. 将插件文件夹直接放入该目录（支持直接解压出的一层嵌套目录），无需重启应用，300ms 防抖后自动扫描加载。
3. 官方参考示例与独立社区来源仓库见：
   - 网盘/目录树（`tree`）：[`docs/SourcePluginSamples/openlist/`](./SourcePluginSamples/openlist/)
   - [塞壬唱片（SincerusSiren）](https://github.com/Johnwikix/SincerusSiren)（`ondemand`，包 v3 + UI v1）：官方公开曲库浏览、搜索、联想、无损 WAV / MP3 播放、同步歌词、原文件下载与本地曲库时长匹配。
   - [LX · 酷我音乐（SincerusLX）](https://github.com/Johnwikix/SincerusLX)（`ondemand`，包 v3 + UI v1）：六个首页分区、排行榜、四类检索与联想、分页、三类集合详情与 `ui.json` 自定义布局。普通 LX 脚本单独导入时没有这些目录和布局能力。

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

- 常规来源使用 `schemaVersion: 3`，使用播放器内扫码账号的点播来源使用 `schemaVersion: 4`，`minHostVersion` 至少为 `1.5.0`。v1、v2 和未声明版本的包在加载脚本前被拒绝。可选的 [UI v1](#6-点播来源自定义发现页包-v3布局-v1) 是独立的布局格式。
- `id`：全局唯一标识，匹配 `^[a-z0-9][a-z0-9._-]{2,63}$`，不能含 `..`，不得与内置 ID 冲突，也不得使用 `builtin.`、`builtin:` 前缀或 Windows 保留名（CON、PRN、AUX、NUL、COM1–9、LPT1–9）。

所有来源都须导出 `probe`。按 `catalogMode` 选择其余接口。

| 来源类型 | 必需导出（另加 `probe`） | 行为 |
| --- | --- | --- |
| `tree` 目录曲库 | `authenticate`、`listDirectory`、`resolveStream` | OpenList 等网盘逐目录分页，勾选目录后扫描入库。可按需探测标签、读取同目录歌词 |
| `catalog` 媒体曲库 | `authenticate`、`enumerateCatalog`、`resolveStream` | 按游标分页返回结构化曲目并扫描入库 |
| `ondemand` 点播或电台 | `resolveStream`，以及按能力声明的 `browse` 或 `search` | 在发现页浏览。单曲只在收藏或加入歌单时按需入库。电台须声明 `liveStreams`，返回 `kind: "radio"`，单独收藏和播放 |
| `resolver` 直链解析 | `resolveByMetadata` | 只解析元数据请求，不注册曲库或发现页 |

`ondemand` 至少声明浏览、搜索或直播中的一种。声明 browse 就必须导出 browse，有任一搜索能力或未开启 browse 就必须导出 search（包括只有直播且没有浏览的来源）。启用艺术家、专辑或歌单搜索还必须导出 getCollection。开启 suggest 必须导出 suggest。`covers` 和 `lyrics` 对应 resolveCover 与 readLyrics，直接返回封面 URL 时可省略 resolveCover。

只有 `ondemand` 能声明自定义发现页。声明 `urlResolver` 还须导出 `resolveByMetadata`。插件执行前会检查权限批准记录，空批准值不能用于激活。

- `permissions`：
  - `usesUserBaseUri`：是否允许访问用户配置的服务器地址。
  - `allowPrivateNetwork`：是否允许访问局域网 / `127.0.0.1`（自建服务设为 `true`，纯公网服务必须设为 `false`）。
  - `hosts`：固定允许访问的域名白名单（支持精确域名与单级通配符 `*.example.com`）。
  - `allowCrossOriginMediaRedirects`：是否允许媒体流 302 跳转至其他域名（跨源重定向自动剥离 `Authorization` 与 `Cookie`）。
  - `allowedMediaHeaders`：允许附带到音频/封面直链请求的非认证请求头白名单（如 `Referer`、`User-Agent`）。
- `capabilities`：`certificatePinning`、`covers`、`coverFallbackToOnlineMatch`、`perTrackCoverKey`、`lyrics`、`sidecarLyrics`、`rangeMetadataProbe`、`download`、`onDemand`（`nativePlaylistPicker` / `suggest` / `searchTracks` / `searchAlbums` / `searchArtists` / `searchPlaylists` / `browse` / `liveStreams` / `urlResolver` / `qualities`）。
- `configFields`：最多 16 项，支持 `url`、`text`、`secret`、`toggle`、`choice`、`number`，支持 `required`、`immutableAfterCreate` 与 `visibleWhen` 条件显隐。

### 两份最小清单

公网检索示例需要在 `source.js` 中导出 `probe`、`search`、`resolveStream`。实际部署时将示例域名换成 API 和媒体服务器的域名。

```json
{
  "schemaVersion": 3, "minHostVersion": "1.5.0", "id": "example.public",
  "name": {"default": "Public search"}, "entry": "source.js", "catalogMode": "ondemand",
  "permissions": {"usesUserBaseUri": false, "hosts": ["api.example.com", "cdn.example.com"]},
  "capabilities": {"onDemand": {"searchTracks": true}}
}
```

自建目录示例需要导出 `probe`、`authenticate`、`listDirectory`、`resolveStream`。仅在确实要连接内网时申请私网权限。

```json
{
  "schemaVersion": 3, "minHostVersion": "1.5.0", "id": "example.tree",
  "name": {"default": "My server"}, "entry": "source.js", "catalogMode": "tree",
  "permissions": {"usesUserBaseUri": true, "allowPrivateNetwork": true},
  "configFields": [
    {"key": "baseUri", "type": "url", "required": true, "label": {"default": "Server"}},
    {"key": "password", "type": "secret", "label": {"default": "Password"}}
  ]
}
```

`name` 为语言代码到文本的字典，至少一项非空，建议提供 `default`。`description` 也用字典。`version` 缺省为 `1.0.0`。`author`、`license`、`homepage` 为可选字符串。`iconGlyph` 可用单字符或四位十六进制码位。`entry` 必须是包内相对路径，扩展名 `.js` 或 `.mjs`。`catalogMode` 缺省为 `catalog`。`permissions.usesUserBaseUri` 默认 true，其余权限开关默认 false。`hosts` 最多 32 项，不写协议、端口、路径。`allowedMediaHeaders` 最多 16 项，名称只用字母、数字、短横线，最长 64，不能控制 Host、连接、传输或代理头。

能力默认关闭。`searchTracks/Albums/Artists/Playlists` 分别启用对应搜索类型，`suggest` 依赖搜索。`resolver` 隐含 `urlResolver`，`tree/catalog` 不可开启它。`capabilities.deltaScan` 和 `capabilities.sync` 中的 `favorites/playlists/playback/playHistory` 均为预留布尔值，当前没有 JS 增量扫描或双向同步回调。宿主没有内置 OAuth 或扫码登录 UI。

### 配置表单

字段 `key` 匹配 `^[A-Za-z_][A-Za-z0-9_]{0,39}$`，忽略大小写后必须唯一。`label` 为本地化字典，缺省显示键名。`placeholder` 和 `default` 都写字符串。`required`、`immutableAfterCreate` 默认为 false，后者用于创建后不可编辑的身份字段。`visibleWhen` 引用另一个已声明的键，例如 `{"field":"mode","equals":"custom"}` 或 `{"field":"mode","in":["a","b"]}`。条件按字符串配置值判断，不能用显隐控制访问权限。

| type | 表单与 JS 取值 |
| --- | --- |
| url | 用户服务器用固定键 `baseUri`，从 `ctx.baseUri` 读地址，和 `usesUserBaseUri` 配套 |
| text | 普通字符串，例如 `ctx.config.username` |
| secret | 单独保管，不进入明文配置。用 `ctx.hasSecret("password")` 判断，按下文占位符传递 |
| toggle | 用字符串表示开关，比较 `String(ctx.config.enabled).toLowerCase() === "true"`，不要测试字符串真值 |
| choice | `options` 至少一个 `{"value":"a","label":{"default":"A"}}`，值非空且忽略大小写唯一。传递 value 字符串 |
| number | `min/max/step` 为有限数，max 大于 min，step 为正且默认 1。JS 收到数字字符串，检查是否缺省后再用 `Number` 转换 |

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

### ctx SDK

所有入口均可同步返回或返回 Promise，返回值必须能序列化为 JSON。每次调用使用传入的上下文，不能把引擎全局变量当持久状态。

| 成员 | 约定 |
| --- | --- |
| `ctx.config` | 本次来源公开配置的字符串字典，未填写的键可能不存在 |
| `ctx.baseUri`、`ctx.deviceId`、`ctx.locale` | 服务器地址（可空字符串）、设备标识、宿主语言，均为字符串 |
| `ctx.hasSecret(key)` | 返回布尔值，不返回密钥原文 |
| `await ctx.http.request(options)` | 返回 `{status:number, ok:boolean, url:string, headers:Record<string,string>, text:string}`。检查状态后自行 `JSON.parse(r.text)` |
| `await ctx.delay(ms)` | 有限毫秒数，每次导出最多 32 次，等待窗口约 10 秒，调用结束即取消未完成延迟 |
| `ctx.log.debug/info/warn/error(message)` | 传一个脱敏字符串，每次导出最多 16 条、每条 256 字符 |
| `ctx.fail(code)` | 立即抛出带码错误，仅第一个参数有效。见下方错误表 |

`options.url` 必填，建议用完整 HTTP(S) URL。`method` 默认 GET，支持 GET、HEAD、POST、PUT、PATCH、DELETE。`headers` 是字符串字典。除 GET/HEAD 外可传 UTF-8 字符串 `body`，JSON 请先 `JSON.stringify`。`contentType` 优先，其为空时再查找忽略大小写的 `headers["Content-Type"]`，只接受合法媒体类型，缺省 `application/json`。`timeoutMs` 默认 20000，限制到 1000–30000，外层取消仍优先。`followRedirects` 默认 true，最多 5 跳。301/302/303 改 GET，同源 307/308 保持方法并重建正文。跨源会剥离认证头和携带密钥占位符的请求头，307/308 如需重放含凭据占位符的正文则拒绝并报 InvalidRedirect。每跳重新校验目标，证书固定不会放宽最终 IP 检查。文本 API 接受 gzip、deflate，压缩数据和解压后数据分别不得超过 8 MiB。媒体、封面和文件传输固定 `Accept-Encoding: identity`，Range 始终表示原文件字节位置。

`ctx.crypto` 的同步方法均返回字符串。摘要与 HMAC 对 UTF-8 文本运算，返回十六进制。`md5(text)`、`sha256(text)`、`hmacSha256(key,text)`、`base64Encode(text)`、`base64Decode(base64)` 按字面处理。`md5Secret(text)`、`sha256Secret(text)`、`hmacSha256Secret(key,text)`、`base64EncodeSecret(text)` 会先展开凭据占位符，结果同样须保密。`randomHex(byteCount=16)` 取 1–128 字节。文本输入控制在 1 Mi 字符内。

没有 `ctx.storage`、`ctx.abort`、DOM、浏览器 fetch、WebCrypto、AES、RSA 或二进制 HTTP 响应接口。需要二进制文件时返回受限的媒体描述，由宿主读取。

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

### 输入和返回值速查

下表省略共同输入 `{config,baseUri,deviceId,locale,secretKeys,session?}`。`secretKeys` 只有名称，`session` 为认证返回的对象。问号表示可省略。时间戳用 ISO 8601 字符串，时长用毫秒，文件长度用字节，游标和 ID 都用字符串。首请求的可选值可能不存在，不能依赖空字符串。

| 导出 | input 的附加字段 | 返回与约束 |
| --- | --- | --- |
| authenticate | 无，不带旧 session | `{accountId?:string,token?:string,expiresAt?:string,state?:Record<string,string>}`。state 中不能放数字或嵌套对象。点播和解析器可省略整个导出 |
| probe | `reason?`，后台探活为 `"availability"` | 正常返回即成功，失败抛错。返回 false 不会标记失败 |
| enumerateCatalog | `cursor?,pageSize:200` | `{tracks:CatalogTrack[],nextCursor?}` |
| listDirectory | `path,cursor?,pageSize:200` | `{entries:TreeEntry[],nextCursor?}` |
| resolveStream | `trackId,path,reason,preferredQuality?,extraMeta?`，path 与 trackId 相同 | Media。`play` 起播，`expired` 续签，`file` 为没有 resolveFile 时的文件请求 |
| resolveFile | `trackId,path,reason:"file"` | Media。tree 的封面、侧车和文件读取，按 path 返回文件本身 |
| resolveCover | `coverId,trackId?` | Media 或 null。无此导出时可直接提供允许访问的封面 URL |
| readLyrics | `trackId` | `{candidates:string[]}`。只返回该曲的歌词文本，不能返回 URL |
| suggest | `query,kind,limit` | `{items:string[]}`。最多 20 条，去空、去重、过滤控制字符及超过 256 字符的候选 |
| search | `query,kind,cursor?,pageSize` | Page。kind 为 track、album、artist 或 playlist，pageSize 1–100 |
| browse | `nodeId?,cursor?,pageSize` | Page。首页无节点，后续用节点 ID，pageSize 1–100 |
| getCollection | `kind,collectionId,cursor?,pageSize` | `{meta?:OnDemandItem,tracks:OnDemandItem[],nextCursor?}`。1–200 条，tracks 只收 track。meta 如提供，kind 与 id 必须逐字匹配输入，否则 PluginInvalid |
| getTrack | `trackId` | 单个有效 track，id 必须精确匹配，查无结果返回 null |
| resolveByMetadata | `preferredQuality?,resolverQuery:{title,artist,album?,durationMs,preferredQuality?,platformHint?,externalIdHint?,isrcHint?}` | Media 或 null。提示值仅用于匹配，务必核实歌曲身份 |
| getDownloadOptions / resolveDownload | `trackId,path,reason:"download"`，后者另有 `preferredQuality` | 见下载协议 |

以下为字段定义，除标注的数字、布尔和数组外均为字符串。

```text
CatalogTrack = {id, title?, artist?, album?, albumId?, albumArtist?, genre?,
  trackNumber?:int, discNumber?:int, year?:int, durationMs?:number, extension?,
  length?:int64, coverId?, coverVersion?, bitRate?:int, sampleRate?:int,
  channels?:int, bitDepth?:int, codecId?, etag?, modifiedUtc?}
TreeEntry = {name, isDirectory:bool, id?, path?, length?:int64, etag?, modified?, coverHint?}
Media = {url, method?, headers?:Record<string,string>, canSeek?:bool, length?:int64,
  etag?, modified?, extension?, expiresAt?, expiresInSeconds?:number, followRedirects?:bool,
  isLiveStream?:bool, quality?, mimeType?, contentType?, isHls?:bool}
Page = {title?, items?:OnDemandItem[], sections?:OnDemandSection[], nextCursor?, totalHint?:int}
OnDemandSection = {id?, title?, style?, items:OnDemandItem[], moreNodeId?}
OnDemandItem = {id, kind, title?, subtitle?, artist?, artists?:string[], album?, albumId?, isrc?,
  albumArtist?, genre?, trackNumber?:int, discNumber?:int, year?:int,
  durationMs?:number, coverId?, coverUrl?, isPlayable?:bool, isLiveStream?:bool,
  qualities?:string[], badges?:string[], tags?:string[], bitRate?:int, codec?,
  homepageUrl?, extraMeta?, trackCount?:int, artistLinks?:{id,name}[], details?:object}
```

- 单曲可选填 `isrc`，接受 `USABC2600001` 或 `US-ABC-26-00001` 形式。请仅填写上游提供的录音标识，不要用平台歌曲 ID 或专辑编号代替。缺少此字段的插件仍可使用。宿主优先使用已有来源映射，对尚未入库的预览按录音标识或完整曲名、艺人、专辑与时长匹配。已知时长相差超过两秒、录音标识冲突或有多个同等候选时，宿主不会据此认定同一首歌。同一插件配置的不同来源实例相互隔离，都可以独立匹配本地文件。浏览匹配不创建曲库记录，也不发送平台收藏请求。
- 曲库 ID 非空，最长 1024。tree 根为 `/`，相对路径附加到父目录，省略 path 时使用 name，子目录路径以 `/` 结束。同目录各页路径要唯一。扫描用空字符串、null 或省略 nextCursor 表示末页，重复或纯空白游标报错。每次枚举最多 10000 页，第 10000 页仍有后续时整次枚举失败，避免误删未扫描的曲目。
- `lyrics:true` 对应来源自己的 `readLyrics`，包括未收藏的临时在线曲目，直播跳过搜索。每条 candidate 是独立、可解析的同步歌词（例如带时间戳的 LRC、KRC、QRC、TTML），按用户格式优先级选择，不把第二条当译文。`tree` 开启 `sidecarLyrics` 时，同目录 `Song.flac` 对应 `Song.lrc` 等，默认扩展名顺序 krc、qrc、lrc、ttml，译文和注音用 `Song_Translated.lrc`、`Song_Pronunciation.lrc` 等。目录封面识别 `cover.jpg`、`folder.jpg`、`cover.png`，忽略大小写。
- 点播 ID 非空且不超过 512 个 UTF-16 代码单元，无首尾空白或 NUL。track/radio 的 `isPlayable:false` 会过滤整项。radio 需要 liveStreams，只有 radio 可设 isLiveStream。artist/album/playlist 需要 getCollection，node/category 需要 browse，均不可标为可播放。video 必须显式不可播放并支持 browse。非法列表项跳过。artist 优先于 artists，coverId 优先于 coverUrl。普通文本截至 512，封面 2048，codec 32，extraMeta 是最多 4096 的字符串（对象先自行序列化，避免截断），qualities 最多 16×24、badges 8×24、tags 12×48。getTrack 的 artistLinks 最多 32 项。details 见下方详情约定。
- 仅支持 GET 单媒体流。method 缺省 GET，非空且不是 GET 会失败。默认 followRedirects 和 canSeek 为 true，实际拖动须通过 Range 验证。明确 false 即使有长度也不发 Range。直播忽略长度并禁用拖动。expiresAt 优先，备选 expiresInSeconds 须大于 0 且不超过 604800。HLS 和 DASH 均不支持。`isHls:true`、.m3u8 或 HLS MIME 会报 `PluginFeatureDeferred`。

### 用户手动下载

`tree`、`catalog`、`ondemand` 来源可在清单中声明 `capabilities.download: true`，并同时导出以下两个函数。默认关闭。纯 `resolver` 或缺少任一导出的插件声明下载会被拒绝。两次调用均通过后台通道传入当前会话、`input.trackId`、`input.path` 和 `input.reason === "download"`。

- `getDownloadOptions(ctx, input)` 按从高到低返回可下载的档位，例如 `["flac24bit", "flac", "320k", "128k"]`。最多 16 档，每档 1–24 个字符，无首尾空白或控制字符，忽略大小写后若有重复，整组报 `InvalidDirectoryResponse`，不会保留首项。只有原文件时返回 `["original"]`，不可下载时返回 `[]`。下载弹窗会默认选中与当前全局在线播放音质匹配的档位。
- `resolveDownload(ctx, input)` 按 `input.preferredQuality` 返回完整音频文件的 GET 下载信息。例如 `{ id: input.trackId, quality: input.preferredQuality, extension: "flac", url, length, tags? }`。前两项必须与请求完全相符，扩展名应来自实际文件。可选 `tags` 对象可提供 `title`、`artist`、`album`、`albumArtist`、`genre`、`trackNumber`、`discNumber`、`year`、`coverId`、`lyrics` 覆盖下载写入的音乐标签。可使用媒体请求允许的请求头和重定向。禁止返回直播、HLS、试听或其他歌曲。
- 仅当当前档不可用但仍允许尝试下一档时，显式返回 `null`。鉴权、授权、网络或数据错误必须抛出异常或调用 `ctx.fail(...)`，不能返回 `null`。
- [OpenList 示例](SourcePluginSamples/openlist/source.js) 通过 [OpenList 文件接口](https://github.com/OpenListTeam/OpenList/blob/main/server/handles/fsread.go) 校验文件访问权，只使用服务器为该文件返回的 `raw_url`。独立仓库中的 [SincerusLX](https://github.com/Johnwikix/SincerusLX) 与 [SincerusSiren](https://github.com/Johnwikix/SincerusSiren) 分别演示了点播来源按档位降级下载与 `original` 原文件下载。仅下载自己有权保存的文件。

返回 `undefined`（包括漏写 return）视为 `InvalidDirectoryResponse`，抛错也终止下载。仅 `null` 允许从选中档开始沿选项数组向后尝试。`id` 和 `quality` 均逐字符匹配，含大小写。允许的 15 种扩展名为 `mp3 flac m4a aac wav aiff aif ogg oga opus ape wv dsf dff wma`。每个描述仅能在原会话消费一次。已过期或打开时遇到 410/502/503/504 最多重新解析同档一次。

整文件 GET 不发 Range，必须 HTTP 200 且无 `Content-Range`。文件非空且最多 4 GiB，已知的声明长度、响应长度与实际字节数须一致。宿主读取文件头前 12 字节校验对应格式魔数，通过后才提交文件。对于 `ondemand` 来源（或显式返回 `resolveDownload.tags` 的下载），宿主在提交文件前会结合曲目信息、可选 `getTrack` / 专辑详情、封面及歌词在临时副本上写入音乐标签（标题、艺术家、专辑、专辑艺术家、流派、音轨号、碟号、年份、内嵌封面与歌词），仅写入非空字段并保留文件已有其他标签，失败或不支持的容器回退保留原音频文件；`tree` 目录来源（如 OpenList）未显式返回 `tags` 时保持原文件字节不变。返回流式页面、错误 JSON 或虚报格式都会失败。

宿主在 `Plugins/Sources/.state/downloads/plugin-<插件 ID>-v1/` 下保存该插件上次选择的目录和下载记录。下载记录按来源配置及曲目标识隔离，同一首歌多次下载时使用最近一次成功保存的文件。路径不会传给脚本，单独下载不会将文件加入播放器曲库。对于点播来源，宿主在下载记录旁暂存来源、曲目标识和播放所需的元数据。文件经扫描入库且路径、大小和修改时间匹配后，本地和在线版本共享播放器收藏，手动拆分的版本不会重新关联。旧记录在再次显示相应在线歌曲时核对。更新脚本时请保留 `.state`。清除这些记录不会删除已下载的音频文件。

播放时优先读取记录中的文件。文件丢失、大小或最后修改时间改变、账号配置不匹配时，回到原有的播放流程。没有记录的历史文件不会按名称推断。

### 在线音质和失败处理

全局偏好为 `auto / flac24bit / flac / 320k / 128k`，曲目显式偏好优先。`capabilities.onDemand.qualities` 最多 16 个非空标签，每个 1–24 字符，清单忽略大小写保留首项。请按从高到低声明。已知档按音质排序，自定义档保留声明位置，例如 `["ultra","320k","128k"]` 自动先试 ultra。指定档先精确匹配，再向下由高到低尝试，最后尝试其余可用档。无声明时自动不传偏好，指定档不可用后再试不传偏好。直播只解析一次。

返回 `quality` 应填写真实档位。起播成功后锁定实际档位，省略时使用成功候选。距到期不足约 30 秒或媒体返回 401/403/410 时只续签该档，不能换文件或改变已知长度，避免沿用错误的 Range 偏移。播放期间修改全局设置从下一曲生效。

| 结果或错误 | 宿主处理 |
| --- | --- |
| `TrackUnavailable` | 仅此错误触发同源下一档。普通点播各档都失败才按单曲不可播处理。元数据链可继续尝试其他解析器 |
| `PlaybackRequestFailed` | 停止本次播放请求，终止换档和跨源解析，不按单曲不可播跳歌 |
| `AuthenticationRequired / AuthenticationFailed` | 统一为 AuthenticationFailed。播放解析清会话后原档重试一次。若重试明确报 TrackUnavailable，仍尝试同源下一档 |
| `NotFound / ResourceMissing` | 统一为 ResourceMissing，不触发同源降档。正常非直播、非预取点播可转元数据链 |
| `ConnectionFailed / RequestFailed / SourceUnavailable` | 网络或来源失败，不做单档回退。宿主产生的这些错误在普通点播可转元数据链 |
| `InvalidAddress / InvalidDirectoryResponse / InvalidRedirect / TlsConnectionFailed / PluginHostBlocked` | 地址、数据、跳转、证书或网络策略失败，不以降档重试 |
| `PluginInvalid / PluginTimeout / PluginMemoryLimit / Cancelled` | 保留错误码，不降档。宿主取消令牌触发的取消会中止整个解析链 |
| 其他 JS 错误码或无代码异常 | 归一为 ConnectionFailed。不要自造 HTTP 数字错误码，检查响应后明确调用 fail |

元数据链对单个解析器的普通失败继续找下一来源，遇到 PlaybackRequestFailed、宿主取消或不支持的 HLS 则停止。`null` 和 `undefined` 在 authenticate 表示空会话，在 probe 均为正常完成，在目录枚举表示无效响应，在检索、浏览、联想和歌词表示无结果，在 getCollection 得到空曲目和默认元信息，在 getTrack 表示未找到，在 resolveStream/resolveFile/resolveCover 表示资源缺失，在 resolveByMetadata 表示本源未匹配。下载选项必须是数组，resolveDownload 仅显式 null 可降档。抛错不会当成空结果。

### 播放错误、探活和日志

- `resolveStream` 可用 `ctx.fail("TrackUnavailable")` 表示已核实当前曲目没有完整播放权限或不可用。播放器先尝试同来源的下一档，全部不可用后才按不可播曲目处理。不能只凭 VIP 标签推断权限。
- 登录、网络、服务和响应格式问题可用 `ctx.fail("PlaybackRequestFailed")` 停止本次点播，不跳过后续曲目，也不尝试其他解析器。旧宿主未声明该能力时，请沿用原有错误码。
- 宿主检查来源可用性时，`probe` 的 `input.reason` 为 `"availability"`。同时支持公开和账号内容的来源可只检查公共服务。添加或编辑来源时的连接测试仍应校验所填账号。
- `ctx.log` 提供 `info`、`warn` 和新版的 `debug`、`error`。每次调用插件至多记录 16 条，每条至多 256 字符。仅使用固定的事件名称和错误类别，禁止记录凭据、请求或响应正文、媒体 URL 等敏感数据。
- 日志文件位于系统文档目录的 `OriginalSoundPlayer\Logs`，按日期及大小滚动，主日志保留最近 30 个文件。每条记录包含时间、级别、来源类型和消息。默认级别为 Information。在启动播放器前可设置环境变量 `Logging__LogLevel__WinUIMusicPlayer.Services.SourcePlugins` 为 `Debug`，仅调整来源插件日志的详细程度。支持 Trace、Debug、Information、Warning、Error、Critical 和 None。

### 播放器内账号（清单 v4）

仅点播来源可以使用此协议。使用 `schemaVersion: 4`，保留 UI v1，声明 `account`，将 `usesUserBaseUri` 和 `allowPrivateNetwork` 设为 false。账号服务使用单一 HTTPS 公网域名和默认端口，`permissions.hosts` 必须包含完整域名。宿主根据声明计算权限摘要，新增账号能力或修改协议需要重新确认权限。旧播放器会在脚本执行前拒绝 v4 包。

账号声明的最小示意见下方。这里使用独立的模拟服务，实际接入需按服务提供的授权协议填写。身份字段必须在 `configFields` 中声明为非必填 `text`，由宿主填入并隐藏。修改账号绑定时应另建来源，避免本地收藏与播放队列串号。

```json
{
  "account": {
    "origin": "https://listener.example.invalid",
    "identityField": "listener", "cookie": "example",
    "code": "status", "success": 1, "expired": [17], "blocked": [18],
    "identityPath": "/me", "identityKeys": ["person.key", "other.key"],
    "qr": {
      "start": "/begin", "key": "key", "link": "/scan?k={key}", "poll": "/poll?k={key}",
      "waiting": 10, "confirm": 11, "accepted": 12, "expired": 13, "deviceCookie": "challenge"
    },
    "reads": [
      { "path": "/me", "fields": ["status", "person.key"] },
      { "path": "/picks", "cacheSeconds": 60, "fields": ["status", "items.name"] },
      { "path": "/owned", "queries": [{ "person": "identity", "limit": "range:1:30" }] }
    ]
  }
}
```

- 用户在来源编辑页主动发起扫码。宿主以 GET 请求 `start`，将返回的 `key` 字段值编码后替换 `link` 和 `poll` 中的 `{key}`，本地生成二维码，每两秒查询一次，两分钟过期。可选 `deviceCookie` 仅用于本次轮询。确认后宿主校验 `identityPath` 响应，首个身份字段必需，其他存在的字段必须一致。身份值支持 1–64 位 ASCII 字母、数字、下划线和短横线。二维码、响应头和登录凭据不会交给 JS。
- 登录与退出都需测试连接并保存。取消编辑不会改动保存的会话。宿主通过 Windows 凭据保管库保存凭据，并按来源、域名、Cookie 名和身份字段隔离。脚本从 `ctx.accountId` 获取账号标识，空字符串代表访客。手动 `probe` 应检查身份，后台可用性探测应使用公开接口。
- 登录后使用 `ctx.http.request({ account: true, method: "GET", url, followRedirects: false })` 调用 `reads`，不可传请求头或正文。公开检索与媒体下载仍走原接口。每项 `queries` 是一组完整且精确匹配的查询字段，省略时只接受无查询参数的请求。规则支持 `identity`、`id`、`range:最小值:最大值`、`one:选项1,选项2`、单项 `idArray` 和最多 30 项的 `objects:字段名`。
- `fields` 为返回给脚本的字段路径列表，数组自动逐项投影。需要保留状态码时应显式列入。`flatten` 可将仅含目标字段的对象数组压缩为标量数组。`cacheSeconds` 仅适用于无参数查询，最多 600 秒，每会话最多 8 项。起始间隔 `spacingMs` 默认 500 毫秒，受限响应冷却 `cooldownSeconds` 默认 60 秒。认证失败后清空该会话缓存。
- 静态封面可在顶层 `coverAssets` 声明键名到 SHA-256 十六进制摘要的映射。文件位于包内 `covers/<键名>.png`，最多 32 项，每项最大 512 KiB。通过 `coverId: "asset:键名"` 引用，按需校验并读取。
- 在线歌单写入必须同时声明 `capabilities.onDemand.nativePlaylistPicker` 和 `account.playlist`。下例展示所有字段。只有用户打开原生选择器才会读取候选目标。宿主根据 `owners` 核对归属，排除订阅歌单。用户确认后复核来源版本、账号及目标归属，通过同源表单 POST 提交。三分钟后失效，结果未知时不会自动重试。脚本无法指定写入目标或发起提交。

```json
{
  "playlist": {
    "track": "/track?id={track}", "tracks": "tracks", "artists": "artists",
    "list": "/lists?owner={user}&limit={limit}&offset={offset}", "items": "lists", "more": "more",
    "owners": ["owner", "creator.key"], "subscribed": "followed", "ids": ["key"], "name": "title",
    "add": "/lists/add", "form": {"item":"{track}", "target":"{playlist}"},
    "duplicate": 409, "receipts": ["result"], "successFlag": "accepted", "pageSize": 30
  }
}
```

### 在线歌单选择器（清单 v3 兼容协议）

需要在线歌单的点播来源在清单中声明 `capabilities.onDemand.nativePlaylistPicker: true`，并提供文本字段 `userId`、密钥字段 `pairingKey`、私网权限和主机 `127.0.0.1`。该协议使用正整数 ID。只有已配置账号的单曲操作提供在线入口。未声明时沿用本地歌单。

用户主动打开在线入口后，播放器通过名称为 `Sincerus.Playlist.v1.<插件 ID>` 的同用户 Windows 命名管道申请单曲票据，再向固定本机助手获取歌单。助手独立检查账户及歌单归属。取票和提交由播放器处理，脚本不接收票据或选择结果。用户在播放器内确认后才提交。连接失败可重试加载，写入不自动重试。

#### nativePlaylistPicker v1 线协议

1. 助手监听同一 Windows 用户的命名管道 `Sincerus.Playlist.v1.<pluginId>`。双向每帧均为 4 字节小端有符号长度，紧跟 1–1024 字节 UTF-8 JSON，长度不含前缀。握手限时 5 秒。请求形如 `{"userId":"42","pairingKey":"paired-secret","trackId":"9"}`。配对密钥非空且最多 512 字符。账号、曲目、歌单 ID 均为正整数的十进制字符串，仅 ASCII 数字、无前导零、最长 19 位且不超过 Int64 上限。
2. 成功响应为 `{"state":"ready","ticket":"0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF"}`。ticket 为 64 位大写十六进制字符串，示例值不能用于实际签发。助手应绑定账号与单曲。拒绝用 `{"state":"denied"}`，限流用 `blocked`，分别对应 AuthenticationFailed、PluginThrottled，其他失败为 ConnectionFailed。
3. HTTP 固定单端口 `http://127.0.0.1:17639`，无端口协商。以下均为空正文 POST，发送 `Origin: http://127.0.0.1:17639` 和 `X-Sincerus-Playlist: <ticket>`。不用代理、Cookie 或重定向。返回 HTTP 200，UTF-8 JSON 不超过 128 KiB，最大深度 6，键不能重复。
4. `/playlist/options?offset=0` 在 20 秒内返回 `{"state":"ready","title":"Song","artist":"Artist","playlists":[{"id":"7","name":"Favorites"}],"nextOffset":null}`。title 非空且最多 1024，artist 为字符串、最多 2048，name 非空且最多 512。每页最多 30 条，下一次只可用上次返回的 nextOffset，须递增且增量不超过 30，最大 100000。省略或 null 表示末页。失败状态为 denied、expired、blocked、failed。
5. 用户确认后仅对已列出的歌单调用 `/playlist/add?pid=7`，30 秒超时，发送前即消费票据。返回 `{"state":"added"}`，可用状态为 added、duplicate、blocked、expired、denied、failed。无法确认提交结果时宿主显示 unknown，不自动重试，以免重复写入。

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

1. 安装支持 UI v1 的点播插件包（如独立仓库中的 [SincerusSiren](https://github.com/Johnwikix/SincerusSiren) 或 [SincerusLX](https://github.com/Johnwikix/SincerusLX)）。已有旧版时，先将原目录备份到扫描目录外再替换。同 ID 插件不要并存。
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

### 6.4 数据预算和超时

首页优先展示非空 `sections`，没有分区才使用平铺 `items`。每页最多 24 个分区，每个 items 或 tracks 集合最多保留 200 项。自定义浏览首页另有总预算 `HomeItemBudget = 200`，各分区合计超限会使布局预览失败。`overrides` 按声明顺序将匹配分区排在前面，其余保留原顺序。请给分区稳定且唯一的 id，缺省生成 section 序号，style 默认 shelf。`moreNodeId` 是点击更多时交给 browse 的节点 ID，不能用展示标题代替。返回时按来源和分区 ID 记忆最多 16 个货架位置。底栏跳转到歌曲所属艺术家或专辑需同时导出 `getTrack` 与 `getCollection`，并提供有效的 artistLinks 或 albumId。

| 执行车道 | 每次语句 | JS 时间 | 托管分配 |
| --- | ---: | ---: | ---: |
| 后台默认，含扫描、文件、歌词、下载选项和下载解析 | 500000 | 5 秒 | 32 MiB |
| 交互查询与点播封面 | 250000 | 8 秒 | 24 MiB |
| 交互直链和元数据解析 | 250000 | 10 秒 | 24 MiB |

车道隔离与预算独立。点播和解析器的 authenticate、probe 走交互车道但使用默认执行限额。HTTP 等待仍计入外层墙钟时间。

| 链路 | 墙钟时间 |
| --- | --- |
| 单源发现页、浏览、搜索和详情请求 | 10 秒 |
| 聚合搜索每源、元数据链单源 | 8 秒，元数据链总计 20 秒 |
| 底栏获取播放实体 | 5 秒 |
| 搜索联想每源 | 4 秒 |
| 下载选项、下载读流空闲 | 各 30 秒，读流每次读取重新计时，并非整文件总时长 |

### 6.5 排查与运维

| 表现 | 检查 |
|---|---|
| 看不到布局入口 | 先确认支持 v3 的宿主、启用且通过权限审核的单一来源、清单中的 `ui`。聚合和未声明布局的来源使用默认页 |
| 某一页回到默认布局 | 检查该页路由、数据块顺序、绑定、枚举和能力。修正后重新加载插件或重新启用布局 |
| 整套布局不可用 | 检查 UTF-8、重复页面 ID、文件大小及结构预算。缺文件或不支持的 UI 版本可使用默认页。非法入口路径、缺少必需导出和脚本语法错误会阻止加载插件 |
| 权限变更或已隔离 | 回到来源管理核对权限和脚本。默认页不会绕过停用、授权或隔离。只改布局不会解除相同 v3 脚本的执行隔离 |

**紧急暂停统一编辑。** 仅供部署者排查。先正常退出所有宿主进程，让已受理操作完成。为下次进程设置环境变量 `SINCERUS_DISABLE_MUSIC_ACTION_WRITES=1`，或在宿主启动配置 `runtimeOptions.configProperties` 中设置 `"Sincerus.DisableMusicActionWrites": true`。确保实际启动进程继承配置，打包应用的系统激活不一定继承当前终端变量。该值在统一服务构造时只读取一次。新的收藏、固定电台和添加歌曲到歌单操作会被拒绝，其他浏览、播放、队列及布局选择仍可用。这不冻结整个数据库或已有后台同步。正常退出后移除变量并撤销该配置，再启动即可恢复。不会在同一进程启动旧写入通路。
