# 插件目录与自动歌词来源

在 **设置 → 常规 → 高级 → 插件目录 → 打开插件目录** 创建并打开「文档」下的 `OriginalSoundPlayer\Plugins`。系统重定向了「文档」时以打开的实际位置为准。每个插件放在对应类别的独立子文件夹中。

| 子目录 | 内容 | 说明 |
| --- | --- | --- |
| `Sources` | 音乐来源 | [音乐来源指南](MusicSourcePluginGuide.md) · [OpenList](SourcePluginSamples/openlist) · [SincerusSiren](https://github.com/Johnwikix/SincerusSiren) · [SincerusLX](https://github.com/Johnwikix/SincerusLX) |
| `Shaders` | 背景着色器 | [着色器指南](ShaderBackgroundPluginGuide.md) · [五个示例](ShaderPluginSamples) |
| `Lyrics` | 自动匹配和手动搜索的在线歌词来源 | [清单示例](LyricsPluginSamples/lrclib-get/manifest.json) |
| `Audio` | 耳机型号、目标曲线、均衡器和快速音效预设 | [音效开发指南与验证方法](AudioPluginGuide.md) · [全部音效示例](AudioPluginSamples/) |

音乐来源和背景着色器支持热加载。歌词和音效插件按需读取，增删或修改文件后请重启应用。

## 从旧版升级

播放器和命令行只从上述分类目录读取插件。旧目录不再参与扫描、监听或同 ID 回退，原有文件不会自动迁移或删除。

音乐来源只接受当前 schema 3（含扫码账号协议的来源使用 schema 4）。使用 [OpenList 曲库包](SourcePluginSamples/openlist/) 或独立点播插件仓库（如 [SincerusSiren](https://github.com/Johnwikix/SincerusSiren)、[SincerusLX](https://github.com/Johnwikix/SincerusLX)）的当前版本，其他来源按[音乐来源指南](MusicSourcePluginGuide.md)核对其模式和接口。将插件文件夹安装到「文档」下 `OriginalSoundPlayer` 的对应位置。保留插件文件夹内的清单、脚本和资源，不要把旧根目录整体套在新目录里。

| 插件类型 | 原位置 | 新位置示例 |
| --- | --- | --- |
| 音乐来源 | `SourcePlugins\openlist` | `Plugins\Sources\openlist` |
| 背景着色器 | `ShaderBackgrounds\aurora-palette` | `Plugins\Shaders\aurora-palette` |

`Sources` 和 `Shaders` 下的 `.state` 由播放器管理。旧目录中的隔离记录和运行探针不会生效，请勿将 `.state` 当成插件复制。曾被隔离的插件请先确认故障已修复。

## 安装音效示例

单独体验一类音效时，可直接选择 [耳机测量](AudioPluginSamples/headphone/)、[目标曲线](AudioPluginSamples/target/)、[个人均衡器](AudioPluginSamples/equalizer/) 或 [快速音效](AudioPluginSamples/quick/)。[Studio 综合示例](AudioPluginSamples/studio/) 在一个包中提供全部四类数据，可以与四个独立示例同时安装。

将选中的整个文件夹复制到 `Plugins\Audio` 下并重启播放器。例如，快速音效示例的清单路径是 `Plugins\Audio\quick\manifest.json`。各项验证步骤见[音效开发指南](AudioPluginGuide.md)。

## 添加自动歌词来源

1. 复制 [lrclib-get 文件夹](LyricsPluginSamples/lrclib-get) 到 `Plugins\Lyrics`，得到 `Plugins\Lyrics\lrclib-get\manifest.json`。示例使用 [LRCLIB 单曲接口](https://lrclib.net/docs.txt)，与内置 LRCLIB 搜索使用不同接口。
2. 重启后打开 **设置 → 歌词 → 在线歌词来源顺序**，核对插件名称及访问域名，再打开对应开关。第三方来源默认关闭。清单的任何字节变化都需要重新启用。
3. 用上下箭头调整顺序。可同时停用不需要的内置或外部来源。顺序和开关自动保存，下次实际发起搜索时生效。
4. 打开 **自动歌词匹配**。如需先联网搜索，在同页 **歌词来源优先级** 中将「在线匹配」移到歌词文件和数据库之前。用一首尚无自动匹配缓存的歌曲验证，或在歌曲详情中手动重新搜索。

单独验证示例时，可暂时只启用 **LRCLIB · Get**（`lrclib.net`），选一首标题、歌手、专辑和时长完整的歌曲手动搜索。示例只读取 `syncedLyrics`，接口只返回纯文本或没有对应版本时不会显示歌词。验证后恢复其他来源的开关。

### 匹配与回退

- 外层顺序仍由「歌词文件、数据库、在线匹配、飞牛音乐」决定。插件只参与「在线匹配」。文件格式顺序独立配置。
- 在线默认依次检索 QQ 音乐逐字、酷狗音乐逐字、网易云音乐逐行、LRCLIB。非中文界面采用首个有效结果。中文界面优先采用带对齐中文译文的首个结果，全部没有中文译文时回退到首个有效原文。
- 已有自动歌词缓存继续复用。已明确清空、已标为纯音乐的歌曲不会自动联网补回。关闭自动匹配后仍能手动检索已启用的来源。
- 单个来源有 6 秒时间预算。出错或超时继续尝试其他来源，连续 3 次自动请求失败后暂停该来源 10 分钟。切歌和关闭自动匹配可取消在途自动检索。
- 收到 HTTP 429 或 503 并带有有效的 `Retry-After` 时，自动和手动搜索都会暂时跳过同域名的歌词插件。等待期间跳过的请求不再计入连续失败次数。
- HTTP 404、204 或返回空歌词表示明确无结果，按歌曲元数据、来源 ID 和清单哈希缓存。网络故障、无效 JSON、缺少指定原文字段或歌词解析失败均保留重试机会。手动搜索跳过无结果缓存。

## 编写声明式歌词插件

每个文件夹只需一个 UTF-8 `manifest.json`，上限 16 KiB。先按目录名确定性排序，再取前 32 个子目录，跳过重解析点。相同 ID 取扫描范围内按文件夹名排序的首个有效清单。无效插件单独跳过并记录日志。

| 字段 | 规则 |
| --- | --- |
| `schemaVersion` | 数字 `1` |
| `id` | 稳定 ID，1–64 个小写英文字母、数字、点、下划线或连字符，首字符为字母或数字。内部加 `plugin.` 前缀，避免覆盖内置来源。 |
| `name` | 显示名称，最长 80 字符 |
| `endpoint` | 公开 HTTPS 单曲 GET 地址。必须使用含点的域名和默认端口，不含凭据、查询串或片段。不接受 IP 地址和 localhost。 |
| `query` | 参数名到歌曲字段的映射，最多 8 项，必须包含 `title`。其他可选值为 `artist`、`album`、`durationSeconds`（四舍五入至整数秒）。值由程序编码。 |
| `lyrics` | 成功响应 JSON 对象中的同步原文字符串路径，例如 `data.lines`。服务端应完成曲目匹配并返回单首歌曲。 |
| `translation` | 可省略或显式写 `"translation": null` 的同步译文字符串路径，例如 `data.translation`。路径按点分隔，最多 8 层，仅支持对象字段。 |

请求会保留值为空的参数（例如 `artist=`），各项元信息在 URL 转义前最多 1024 个字符，超限时不发请求。成功响应的顶层必须是 JSON 对象，不支持从数组选第一首。响应最大深度 32，不允许重复键。HTTP 204、404 或空白歌词表示无结果。

原文沿用播放器解析器，可返回带时间戳的 LRC、增强 LRC、解码后的 QRC / KRC 或 TTML。请求通过现有网络代理发往清单指定的公开域名，禁用重定向，支持 gzip 和 deflate，传输体及解压后正文分别限制为 8 MiB，原文和译文各不超过 524288 字符。插件不能执行脚本或自定义请求头，无法读取歌曲文件路径、账号和凭据。请仅启用信任的域名。
