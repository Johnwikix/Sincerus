# Sincerus 音乐来源插件开发指南

Sincerus 支持以「文件夹即插件」的方式扩展网络音乐来源，与社区着色器背景插件保持一致的放置与热重载体验。

## 1. 安装与热重载

1. 打开播放器的「音乐来源」页，点击右上角「添加来源」→「打开来源插件目录」（默认路径为 `%USERPROFILE%\Documents\OriginalSoundPlayer\SourcePlugins\`）。
2. 将插件文件夹直接放入该目录（支持直接解压出的一层嵌套目录），无需重启应用，300ms 防抖后自动扫描加载。
3. 官方参考示例见 [`docs/SourcePluginSamples/openlist/`](./SourcePluginSamples/openlist/)。

## 2. 目录结构与限额

```text
SourcePlugins/
  openlist/
    manifest.json   # 清单文件（<= 128 KiB）
    source.js       # ES Module 入口脚本（每个 .js/.mjs <= 512 KiB）
```

- 最多加载 64 个插件目录；单插件最多 32 个文件、16 个子目录、总大小不超过 4 MiB。
- 禁止符号链接 / Junction 与目录穿越；仅允许插件内部相对路径 `import`（如 `import { helper } from "./util.js"`）。

## 3. `manifest.json`（Schema v1）

关键字段：

- `schemaVersion`：必须为 `1`。
- `id`：全局唯一标识，匹配 `^[a-z0-9][a-z0-9._-]{2,63}$`，不得以 `builtin:` 开头。
- `catalogMode`：
  - `"catalog"`：媒体服务器型，导出 `enumerateCatalog` 分页返回结构化曲目。
  - `"tree"`：目录树/网盘型，导出 `listDirectory` 分页返回目录项，支持目录树勾选、Range 元数据探测与同目录侧车歌词（`.lrc`/`.ttml`）。
  - `"ondemand"`：二期预留（在线搜索/电台），当前版本会标记为暂未启用。
- `permissions`：
  - `usesUserBaseUri`：是否允许访问用户配置的服务器地址。
  - `allowPrivateNetwork`：是否允许访问局域网 / `127.0.0.1`（自建服务设为 `true`，纯公网服务必须设为 `false`）。
  - `hosts`：固定允许访问的域名白名单（支持精确域名与单级通配符 `*.example.com`）。
  - `allowCrossOriginMediaRedirects`：是否允许媒体流 302 跳转至其他域名（跨源重定向自动剥离 `Authorization` 与 `Cookie`）。
  - `allowedMediaHeaders`：允许附带到音频/封面直链请求的非认证请求头白名单（如 `Referer`、`User-Agent`）。
- `capabilities`：`certificatePinning`、`covers`、`coverFallbackToOnlineMatch`、`perTrackCoverKey`、`lyrics`、`sidecarLyrics`、`rangeMetadataProbe`。
- `configFields`：最多 16 项，支持 `url`、`text`、`secret`、`toggle`、`choice`、`number`，支持 `required`、`immutableAfterCreate` 与 `visibleWhen` 条件显隐。

## 4. 脚本沙箱与宿主 API（Jint 4）

插件运行在进程内 Jint 4 严格沙箱中：

- 禁用 CLR 互操作、`eval`、`new Function` 与文件系统访问。
- 单次调用限额：最多 500,000 条语句、累计纯 JS CPU 时间 5 秒（不含 HTTP 网络等待）、递归深度 64、正则超时 250ms、单次托管分配 32 MiB、最多 10 次 HTTP 子请求。
- 连续 3 次超时/超内存或进程级崩溃探针触发时，自动写入 `.state/quarantine.json` 隔离；修改插件文件导致内容哈希变化后自动解除隔离。

### 导出函数签名

```js
export async function authenticate(ctx, input)        // 返回 { accountId, token, expiresAt?, state? }
export async function probe(ctx, input)               // 轻量探活，失败可调用 ctx.fail("AuthenticationFailed")
export async function listDirectory(ctx, input)       // tree 模式：{ entries: [...], nextCursor }
export async function enumerateCatalog(ctx, input)    // catalog 模式：{ tracks: [...], nextCursor }
export async function resolveStream(ctx, input)       // 返回 { url, method?, headers?, canSeek?, length?, etag?, modified?, expiresAt?, expiresInSeconds?, followRedirects? }
export async function resolveCover(ctx, input)        // 可选：返回 { url, headers?, followRedirects? } 或 null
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
