# Sincerus CLI 与 MCP 离线能力及功能扩展设计

**状态为待实现的设计提案。** 基线为 `c57f6baa0`。本文描述目标行为，示例中的新命令、参数、权限和返回字段尚未发布。当前可用接口以[现有命令表](../skills/sincerus-library/references/commands.md)和代码为准。曲库交接、批次补偿与迁移的历史背景见[原设计](Agent曲库自动化接口设计.md)。

[公共约定](#contract) · [离线查询](#p1) · [本地编辑](#p2) · [浏览与体检](#p3) · [推荐与规则](#p4) · [播放器与歌词](#p5) · [独立任务](#p6) · [兼容性与验收](#accept)

## 交付顺序

用户退出播放器后，仍可查库、整理、生成歌单、导出和检查结果。查询实时播放状态、控制设备或要求即时渲染时，调用者可用 `app start` 明确唤醒播放器。以下数字按 MCP 工具计数，CLI 的多个播放动作会合并为一个工具。

| 阶段 | 可独立验收的成果 | 依赖与验收重点 |
|---|---|---|
| [一](#p1) | 命令级路由、能力查询、10 个现有查询离线可用。按原有 83 个工具计，双模从 20 增至 30 | 同一套查询在两端返回一致结果 |
| [二](#p2) | 本地歌单和收藏的编辑、首选版本、M3U8 导入导出。再开放 15 个，原有双模累计 45 个 | 一期通过，写入、回执、同步意图可在同一事务提交 |
| [三](#p3) | 曲库浏览、体检、独立备份、封面与头像、来源和缓存快照 | 基于一期的查询和身份检查，写入依赖二期 |
| [四](#p4) | 分析结果、相似与个性化推荐、规则歌单 | 特征缓存只读访问和歌单事务可用 |
| [五](#p5) | 完整歌词管理、设置快照、输出与 DSP、着色器、应用启停 | 明确区分保存值、实时值和设备确认 |
| [六](#p6) | 转码、USB/MTP 传输、扫描、远程同步和可续做任务 | 长任务执行器、设备实测和账号隔离通过 |

一期和二期的数字只统计完整迁移的旧工具。新增工具、仅部分参数支持离线的工具不计入。长任务协议在[公共约定](#contract)先定义，三期开始按需实现，不让目录查询依赖后台服务。

<a id="contract"></a>

## 0. 公共约定

### 0.1 当前边界和改造位置

[Commands.ExecuteAsync](../External/Sincerus.Cli/Commands.cs#L68) 与 [McpServer](../External/Sincerus.Cli/McpServer.cs#L176) 共用入口。现状是 8 个命令组整体走管道，63 个工具只能在播放器运行时调用。CLI 另外提供只走离线探测的 `library probe`。当前 `--mode auto` 不负责启动本体。

| 层 | 改造内容 | 不承担的职责 |
|---|---|---|
| `External/Sincerus.Cli` | 参数、标准输入输出、激活请求、管道连接、离线租约、MCP 适配 | 直接拼业务 SQL、启动第二个播放引擎 |
| `Services/Automation` | 共享命令描述、参数校验、授权、查询、事务内修改、结果映射。沿用 [CLI 共享编译](../External/Sincerus.Cli/Sincerus.Cli.csproj#L26) | 引用 WinUI、窗口、ViewModel 或全局可变设置 |
| `Services/AutomationHost` | 使用本体已有连接、编辑互斥、运行态服务和 UI 调度。提交后发布变化 | 重写一份离线查询和版本选择规则 |
| 独立任务执行器 | 接收包内固定种类的任务，按块取得资源、执行和报告。只在有任务时存活 | 自选数据库路径、接受任意程序或命令行、常驻监听网络 |

共享入口建议为 `Describe(query) → Authorize(context) → Execute(context, token)`。描述按命令、动作和影响行为的参数生成，包含 `routes、minTier、mcpAccess、needsNetwork、needsEngine、mutates、supportsPreview、receiptKind、timeout`。例如 `playlists export-m3u8` 返回正文和写文件的权限不同，`settings set --dry-run` 仍要写授权。未知组合默认拒绝。CLI 帮助、MCP schema、工具注解和随包命令表从同一描述校验。宿主独立重新校验，不能信任调用端传来的判断。

### 0.2 选路和唤醒

本文用“**双模**”表示在线复用本体、退出后可独立执行，用“**实时**”表示必须有运行中的本体或引擎，用“**快照**”表示只能证明某次保存的事实。`route` 仍只取 `online/offline`，任务执行者另用 `executor` 表示。服务是否需要外网由 `needsNetwork` 单独表达。

1. 校验参数、包身份、帧大小，解析动作。`--mode online` 只连管道，端点不存在返回 `not_ready`。`--mode offline` 不连接本体管道，实时动作返回 `online_required`。两种强制模式都不抢占所有权。
2. `auto` 优先找已验证的同用户、同包、同会话管道。仅在**业务请求尚未发出且端点不可用**时，按动作尝试独立执行。仅实时动作未找到本体时返回 `online_required`。授权拒绝、身份不符、协议不兼容、业务错误直接返回。
3. 首版 `--launch` 只用于 `playback play/start`，与 `--mode offline` 冲突。先检查启动权限，按第 5.1 节等待就绪。已发送的写请求断开后不改道、不自动重发，回执未知返回 `outcome_unknown`。
4. 读取本地快照绝不探网、唤醒或补做扫描。新增独立联网操作必须明确指定远程动作及来源范围，且显式传 `--network allow`。此处 `offline` 仅指不需要播放器进程，网络许可默认关闭。沿用旧版的在线远程命令行为。MCP 每次调用重新检查身份、权限和执行者，不能在长会话里缓存授权。
5. 保留 `library status/compact`、`tracks list`、现有 `lyrics`、`batch`、`request status` 的语义与默认路由。`library probe` 继续只做离线诊断，不能用于判断播放器进程是否存在。

### 0.3 权限与数据暴露

| 本体档位 | 允许的目标行为 | MCP 最低访问级别 |
|---|---|---|
| 一档 | 查询、只读体检、诊断、已授权范围内的摘要。隐藏完整路径、账号、歌词正文和可还原内容的二进制 | `read` |
| 二档 | 导出受保护的正文、应用内数据编辑、应用管理、播放控制、受管缓存与本机自选图片。沿用现有 M3U8 外部文件例外 | 仅返回受保护内容用 `export`，修改或落盘用 `write` |
| 三档 | 媒体标签和歌词文件写入、新增的外部转码文件、设备传输 | `write` |

- 两道权限取交集。MCP 的 `write` 不提升本体档位。`library status` 的旧 `access` 与 UI 档位并非一一对应，当前有写权时返回 `access=3`，需结合 `allowFileWrites`。按 [Registration](../Services/Automation/Protocol.cs) 的实际授权、有效期和文件许可计算新增 `effectiveTier`。现有更严格的动作限制继续生效。
- 备份包含敏感信息，二档只允许在受管目录内创建备份，不能从 MCP 读取数据库文件或指定任意目标。`app start/quit`、外部写入和远程删除在帮助中明确副作用。应用内设置不可经 CLI 自行调高自动化权限。受许可证限制的动作共用本体检查，无法确认时拒绝执行。
- 新增文件输入只接受指定类型、受限大小的普通本地文件。校验规范路径、重解析点、文件身份与字节内容。输出拒绝路径穿越、重解析、覆盖源文件或硬链接别名。写前和最终替换前复核身份。日志只记录操作、计数、耗时、结果和不含凭据的标识。MCP 只读脱敏在序列化前覆盖嵌套对象、错误和历史回执。

### 0.4 数据、并发和资源所有权

- **在线**由 [LibraryAutomationHost](../Services/AutomationHost/LibraryAutomationHost.cs) 在现有连接中提供短事务。**离线**沿用 [LibraryOwnership](../Services/LibraryAccess/LibraryOwnership.cs) 的 `player.gate → .owner` 顺序和 [LibraryProbe](../External/Sincerus.Cli/LibraryProbe.cs) 的版本、日志和文件校验。库身份、物理文件、登记、授权代次、策略代次须匹配。未清理的文件操作按现有恢复规则阻断访问，保留查回执例外。升级或恢复交给播放器。
- 共享读取器接受调用方事务内的 `SQLitePCL.sqlite3`，使用参数化语句、明确列映射和源生成 JSON。宿主从连接借用句柄，CLI 使用离线事务句柄。共享方法不再开连接、不嵌套事务、不跨 `await` 保留语句、借用内存或句柄。取消注册须在归还连接前撤销。
- 一次读页内的总数、条目和代表版本来自同一快照。已有 `offset/limit` 保持兼容。新列表默认 `--limit 50`，范围 1–200，`--cursor` 绑定库实例、过滤条件、排序和末项唯一键，参数变化返回 `invalid_cursor`。跨页为实时续读，未承诺整库冻结。写计划必须重新固定目标集合。显式时间统一用带时区的 ISO 8601，时长字段标注单位，旧接口保持原单位。
- 快照复制只取必要字段。文件解码、网络、模型、等待设备和 stdout 均在事务外。返回受保护内容前复核授权，写入前复核源记录及版本。库被换走时丢弃快照。长查询支持 SQLite 进度回调。现有播放器取锁预算为 5 秒，离线执行发现启动竞争时在安全块边界让出，耗时查询可中断重试。禁止通过延长持锁时间覆盖整个任务。
- `songId` 标识逻辑歌曲，`musicId` 标识具体版本，`entryId` 标识歌单内一次出现，`queueEntryId` 仅在当前队列内有效。默认不重写或合并这些标识。UI 的选择、当前来源过滤器和未保存草稿不作为离线输入。
- 单帧沿用 4 MiB 上限，按最终 UTF-8 JSON 字节校验。结果超限先分页或改用受管导出，无法拆分时返回 `too_large`。不在 SQLite 事务中等待客户端接收数据。常规调用沿用 30 秒，已有扩展调用沿用 65 秒，耗时操作采用任务接口。

### 0.5 提交、撤销和重试

| 类型 | 调用约定 | 失败后如何确定结果 |
|---|---|---|
| 既有标签、歌词、改组 | 沿用 `batch preview/stage/seal/apply/resume/undo-plan/undo` 及原有配额 | `batch status` 和 `request status`。补偿前核验字段归属、文件与人工修改 |
| 小型本地关系修改 | 为既有动作增加可选 `--request-id`、`--if-revision` 和 `--dry-run`。旧调用不强制加参 | 有 ID 查回执，无 ID 重新读取目标。歌单、收藏、首选版本不自动获得 `batch undo` |
| 新增预演式修改 | 默认预演。实际调用携带 `--apply --plan-hash H --plan-token T --request-id R` 并重传同一组业务参数。表中用“计划”标记 | 基线变化返回 `plan_changed`，重新预演。同一请求不能替换计划 |
| 运行态控制 | 按引擎和 UI 确认区分已接受、已生效、未确认 | 查询实时状态，不盲目重发切歌、切换、清队列或退出 |
| 文件、设备、远程副作用 | 先记录意图和预期身份，再执行，最后记录核验结果 | 确认已完成则补回执，明确未做才续做，无法确认则保留待核对项 |

计划摘要包含操作版本、库实例、授权与策略代次、规范化参数、目标有序集合、旧值和文件身份。摘要不替代权限。建议计划有效期 15 分钟，`expiresAt` 明示到期时间。预演不写库、不联网拉取、不启动转码。服务返回的 `planToken` 携带固定时点和截止时间。应用时验证令牌来源、有效期和请求归属，再用同一时点重算候选和摘要。`--apply`、终端显示选项、执行路由和请求 ID 不参加业务参数比较，目标文件的编码格式、覆盖许可等影响副作用的参数必须参加。双模共用包内验证材料，不把凭据、文件路径或正文编码进令牌。MCP 参数对应 `planHash、planToken、requestId`。

新增回执按 `(instanceId, requestId)` 唯一，记录动作、规范化请求摘要、提交状态、结果标识和到期时间。先按当前授权查同请求回执，再校验计划是否仍新鲜，避免已提交重试被误判为冲突。相同 ID 不同请求返回 `request_reused`。沿用批次 ID 字符限制并检查跨类型重名。新回执保留至少 30 天，过期后客户端先对账。业务数据、同步意图和本地回执同事务。提交后 UI 发布失败返回 `publication=next_start`，不重复执行业务写入。

### 0.6 长任务和数据结构

| 新命令 | 行为与返回 |
|---|---|
| `jobs list [--kind K] [--state S]` | 分页返回任务摘要，按创建时间和 ID 倒序，只显示当前授权允许的任务 |
| `jobs get J [--cursor C]` | 返回执行者、状态、完成/失败/跳过计数、阶段、已提交位置、可恢复性和分页逐项结果 |
| `jobs cancel J --request-id R` | 提交停止请求，先进入 `canceling`。正在提交的单项收尾后才标记 `canceled`，已完成结果保留 |
| `jobs resume J --version V --request-id R` | 对 `paused/interrupted` 重新验证目标和权限，只续做未完成项。已取消任务需新建计划 |

持久任务至少需要二档和 MCP `write`，查询和控制还须满足原动作权限。耗时的一档诊断用 `--cursor` 分块续读，不创建持久任务。`queued → running → succeeded / partial / failed`，等待授权、冲突或设备时 `paused`。每次领取任务通过版本条件更新执行者和租约，使用递增执行代次拦截迟到回调。对外部不可重复动作，还需确认旧执行者退出和目标实际状态，不能仅凭租约超时重做。长任务写入持久记录后才能返回 `jobId`。CLI 退出或 MCP 断开不会取消已受理任务。显式取消可查询收尾状态。离线长任务由同包专用进程执行，不能让一次性 CLI 返回后丢失任务。

建议按首次需要引入以下表，名称为设计名。能复用既有数据时不建平行表。

| 表或存储 | 关键字段与约束 |
|---|---|
| `AutomationCommandReceipt` | 上述回执，按到期时间建索引，复用 `request status` 查询入口 |
| `AutomationJob / AutomationJobItem` | 任务主键、种类、状态、版本、授权代次、执行代次、心跳、计数。明细按任务和序号唯一，含源版本、目标指纹、阶段和结果，无凭据 |
| `AutomationSyncIntent` | 只补足原有同步表无法表达的离线意图。按服务、账号代次、对象、修订去重，含期望状态和投递状态 |
| `SmartPlaylistRule` | 歌单 ID 唯一、规则版本、JSON、上次物化摘要、上次执行时间、暂停原因。随歌单删除清理 |

一期无需改表。当前主库 v28、歌曲结构 v7。二期及后续有新表、索引或大规模重写时，由 [LibraryDatabaseMigration.OpenAsync](../Services/LibraryDatabaseMigration.cs) 按实际合入版本递增 `CurrentVersion`，标明来源版本，保留幂等检查，同步 `Wire.SupportedMain` 与旧库夹具。仅统一入口在全部成功后提交版本。离线端不建表、不补列、不跑迁移。

### 0.7 结果、帮助和发现

`capabilities [--command "playlists get"] [--available]` 为新增一档查询。MCP 名称 `capabilities`。只返回当前访问级别允许发现的动作。离线未登记或端点无法验证时，允许报告公开的静态支持范围，`availableNow=null`，不暴露库信息。`--available` 仅保留确认可调用的动作。示例为目标响应节选。

```json
{
  "code": "ok",
  "route": "offline",
  "protocol": 1,
  "capabilities": {
    "effectiveTier": 1,
    "commands": [
      {"command": "playlists get", "routes": ["online", "offline"], "availableNow": true, "minTier": 1},
      {"command": "playback status", "routes": ["online"], "availableNow": false, "reason": "online_required", "minTier": 1}
    ]
  }
}
```

现有顶层 `code、route、protocol` 和业务字段兼容旧调用者。新增可选字段使用源生成 DTO。旧端拒绝未知字段时按能力协商发送，禁止静默删掉写入前置条件以兼容旧端。若改变必填字段或协议含义，另起管道版本并保留旧协议适配。新 MCP 工具默认将命令中的空格和连字符换成下划线，参数用 camelCase，沿用旧工具别名。同名工具有预演和提交两种能力时，低权限 schema 移除提交参数，服务端再次拦截。CLI `--help` 在动作后标注双模、快照、实时、权限和副作用。工具描述同步 `readOnlyHint、destructiveHint、idempotentHint、openWorldHint`。

| 退出码 | 处理约定 |
|---|---|
| 0 | 成功或任务已受理。任务是否全部完成取决于 `state` 和逐项结果 |
| 2 / 3 | 参数或游标不合法 / 身份、权限、文件许可或许可证不足 |
| 4 | `owner_busy、not_ready、online_required、timeout` 等。先确认路由和是否已受理 |
| 5 | 版本、计划、目标冲突或部分控制已生效。返回可核对的事实 |
| 6 | 库需恢复、升级、协议等其他阻断。交由本体处理 |
| 7 / 8 | 写入结果不明，先查回执 / 存储、容量或报文大小错误 |

新错误需在 CLI 和 MCP 同步映射，`code` 保持机器可读。以下命令表沿用现有命令的参数细节，新增参数为提案。表中省略 `sincerus-cli.exe` 前缀，大写单字母代表参数值，斜线分隔可选值。

<a id="p1"></a>

## 1. 第一期 10 个离线查询

全部为一档双模，现有命令名、分页、列表顺序和空结果不变。离线通过共享查询直接生成 `stats、playlist、favorites、versions` 子对象。仅移除 [Commands.cs 的分组判断](../External/Sincerus.Cli/Commands.cs#L86) 会把这些动作送进错误的曲目读取器，必须先补齐离线分发和契约测试。

### 1.1 听歌统计

| 命令 | 数据口径与返回 | 验收重点 |
|---|---|---|
| `stats summary` | `--range` 支持 7d、30d、90d、365d、all，默认 30d。也可用 `--from/--to`。`--top-n` 默认 10，最多 50。返回时长、播放数、活跃天数、日/小时分布及三类榜单 | 固定时钟，跨日和夏令时结果一致。空库为零和空榜单 |
| `stats report --year Y [--month M]` | 2000–2100 年，月份 1–12。复用报告周期、活跃日、连续天数、时段、排行和逐月艺人，返回 `inProgress`。仅生成结构化数据 | 过去月份、当月、闰年。无需创建窗口、海报或封面 |
| `stats history [--from D] [--to D] [--music-id M]` | 按播放开始时间倒序，再按历史 ID 倒序。返回当时的标题、署名、专辑、版本、歌曲身份和播放时长。页长 1–200 | 改名、改组或原文件缺失后仍能读历史，时间相同的行不丢失 |
| `stats unplayed [--older-than-days N]` | 支持流派、年份区间和 `--include-remote`。无天数时需播放数为零且无历史。有天数时按该版本最后记录筛选，含无记录项。返回最后时间和规格 | 0 次但有历史、历史已清但计数非零、截止时刻、缺失版本 |
| `stats audio-profile [--include-remote]` | 按版本统计本地、远程、CUE、收藏、总时长、格式、音质、声道、流派、年代。排除已分离、缺失和整轨容器 | 同组多版本按版本计数，未知位深不推断为高解析度，DSD 分类一致 |

从 [PlaybackStatsService](../Services/PlaybackStatsService.cs#L246)、[ListeningReportQuery](../Services/ListeningReportQuery.cs) 和 [StatsAutomationService](../Services/AutomationHost/StatsAutomationService.cs) 提取查询和纯聚合。共享同一 `nowUtc/timeZone`，自然日按本地零点到次日零点处理，保留既有合格播放判定。查询不强制结束或补写当前会话。大表以 SQL 聚合或逐行累计，不能把完整历史投影进内存。

### 1.2 歌单、收藏和版本

| 命令 | 查询设计 | 验收重点 |
|---|---|---|
| `playlists list [--search S]` | `SortOrder, Id` 升序。返回 ID、名称、数量、来源、远程绑定摘要。列表和详情页长 1–500 | Unicode 搜索、同名不同 ID、空歌单和页尾。低权限无来源路径 |
| `playlists get P` | 返回摘要和有序条目。保留原始 `musicId`、固定版本 `requestedMusicId`、实际解析的 `resolvedMusicId`。不可用项保留位置且省略解析 ID | 首选变化只影响未固定条目，CUE 和未匹配 M3U8 不丢失。缺少歌单返回 `playlist_not_found` |
| `favorites list [--search S] [--include-remote]` | 按 `songId` 去重，`FavoriteOrder` 倒序、ID 升序。范围内首选版本优先，随后按缺失状态和版本 ID。页长 1–500 | 首选缺失、仅远程版本、同曲多个版本。与 `tracks list --favorite true` 的版本级过滤区分 |
| `versions list [--min-versions N] [--search S]` | 默认至少 2 个版本。排除已合并歌曲、分离版本和 CUE 容器，保留缺失成员。按版本数降序、歌曲 ID 升序 | 页长 1–200，验证搜索转义和首选版本显示 |
| `versions get S` 或 `versions get --music-id M` | 入口二选一，解析同一首歌。返回组、所有成员、缺失状态、首选标志、来源及格式 | 两种入口一致。不存在的标识返回 `not_found`，不可回退为模糊同名匹配 |

把 [AutomationCollectionReader](../Services/AutomationHost/AutomationCollectionReader.cs) 和 [VersionsAutomationService](../Services/AutomationHost/VersionsAutomationService.cs) 的查询下沉。移植 `SQLiteConnection` 的对象映射时保留现有搜索比较器、完整页检查和路径裁剪。以当前在线实现输出作为固定基线，避免两条路径共享同一个新错误。示例中的原始版本 11 已由首选版本 19 代替。

```json
{
  "code": "ok",
  "route": "offline",
  "playlist": {
    "action": "get",
    "tracks": [{"entryId": 7, "musicId": 11, "songId": 3, "resolvedMusicId": 19, "position": 0}]
  }
}
```

<a id="p2"></a>

## 2. 第二期 15 个本地编辑与传输动作

全部目标为二档双模。沿用原有参数和成功字段。新增可选的修订条件、回执和预演不改变旧脚本的默认执行方式。MCP 只有 `write` 才可修改关系和输出外部文件。

### 2.1 歌单编辑

复用 [MusicDatabaseService.PlaylistsAutomation](../Services/MusicDatabaseService.PlaylistsAutomation.cs) 与 [PlaylistAutomationService](../Services/AutomationHost/PlaylistAutomationService.cs) 的校验、绑定和顺序规则。新增 `revision` 可用有序条目身份、固定版本、名称、绑定和排序生成的不可见内部快照摘要表达，重排所有歌单另用集合修订。`--if-revision` 由事务内实际状态校验。

| 命令 | 事务和返回 |
|---|---|
| `playlists create --name N [--music-ids A,B] [--pin-cue-tracks]` | 名称去首尾空格，最长 256。创建、初始添加、同步意图和回执一次提交，修正当前先建后加的中断窗口。允许空歌单。返回歌单、已加条目和跳过/无效版本 |
| `playlists rename P --name N` | 按 ID 更新本地名称，保留来源和条目。已绑定时同步更新期望名称。返回新摘要 |
| `playlists delete P` | 删除本地歌单和从属条目，按原规则解除远程配对，保留音乐、原始 M3U8 和远端歌单。预演列出影响，返回移除数量 |
| `playlists reorder --playlist-ids A,B` | 指定 ID 依次置前，其他保持相对顺序。重复或不存在的目标整次拒绝，返回更新数和排序结果 |
| `playlists add-tracks P --music-ids A,B [--position N] [--pin-cue-tracks]` | 每次最多 500 个。零基位置，超出尾部按末尾处理。通常按歌去重，未关联项按版本去重，指定固定 CUE 时按固定版本处理。返回 `addedEntryIds、skippedMusicIds、invalidMusicIds` |
| `playlists remove-tracks P [--entry-ids A,B] [--music-ids C,D]` | 至少一种。条目 ID 精确定位，版本 ID 匹配原始、指定版本及未固定同歌项，两种条件取并集。删除前逐条记录远程移除意图。返回 `removedCount` |
| `playlists reorder-tracks P --entry-ids A,B` | 只能传该歌单内唯一条目 ID，指定项置前，未指定项顺序不变。只更新有变化的顺序，返回 `updatedCount` |

**共享验收**覆盖同名歌单、同曲不同版本、部分输入无效、批中故障、跨歌单 ID、重复请求和远程绑定。新增歌单如遇真正的事务错误整体回滚。按旧语义可跳过的输入在结果中逐类列明。模拟本体在离线写后启动，检查显示顺序、实际首选和待同步记录。

### 2.2 收藏和首选版本

| 命令 | 事务和返回 |
|---|---|
| `favorites add --music-ids A,B` | 最多 500 个版本，映射有效歌曲并去重。插入收藏顺序，更新 `Song.IsFavorite/FavoriteOrder/Revision` 及所有版本的投影。返回改变、跳过、无效 ID |
| `favorites remove --music-ids A,B` | 以歌曲为单位取消，清理顺序。已取消项跳过，保留历史、歌单及音频 |
| `favorites reorder --music-ids A,B` | 解析为已收藏的唯一歌曲，指定序列置前。同一逻辑歌曲的两个版本同时出现时拒绝。保存顺序不能产生新的喜爱/取消事件 |
| `versions set-preferred S --preferred-music-id M` | 支持用 `--music-id` 定位组，`--clear` 恢复自动。事务内验证未合并、同组、未分离且非容器。只改首选和修订，返回新组。当前播放不切歌，固定条目不改写 |

**同步是验收条件。** 从 [FavoritesAutomationService](../Services/AutomationHost/FavoritesAutomationService.cs)、[LastFmFavoriteStore](../Services/LastFm/LastFmFavoriteStore.cs)、[SongVersionStore](../Services/SongVersionStore.cs#L201) 抽取同事务操作。在线保留导入冲突观察、通知、当前曲目投影及推荐失效。离线写入与本地修订绑定的同步意图，不创建新账号。能确认已授权账号的按其稳定身份和代次登记，无法确认既有绑定时只记待核对，不向下一位登录用户投递。未启用同步的用户不新增历史待发送项。重启先核对账号、同步开关和本地最新修订，同对象后续操作覆盖旧期望。返回 `syncState=disabled/pending/needs_review`，不能把提交成功解释为远端已确认。

### 2.3 M3U8

| 命令 | 输入和结果 |
|---|---|
| `playlists export-m3u8 P [--output F] [--overwrite]` | 无目标返回 UTF-8 正文，有目标返回写入字节。保留顺序、可表达的 CUE 区间、未解析的文件项和扩展信息，报告跳过数量 |
| `playlists import-m3u8 --path F [--on-conflict skip]` | 默认跳过冲突，显式 `replace` 才替换。另支持 `--name N --input F [--base-dir D]` 或 stdin。返回导入模式、歌单 ID、条目数、不可用数和冲突原因 |
| `favorites export-m3u8 [--output F] [--overwrite]` | 按收藏顺序导出，沿用现有版本选择和可移植定位规则。返回总数、已写数和跳过数 |
| `favorites import-m3u8 --path F [--apply]` | 默认预演，分别计新增、已收藏、重复、无匹配、歧义和未核实远程项。应用时重新核对匹配，只添加确定项，不清空原收藏 |

返回正文要求 MCP `export` 或更高。写路径要求 `write`。扩展名限 `.m3u/.m3u8`，沿用既有文件大小限制和路径策略，相对项按来源目录或显式基目录解析，不请求播放列表中的 URL。共享 [歌单导入](../Services/MusicDatabaseService.M3u8.cs) 和 [收藏传输](../Services/FavoriteM3u8Transfer.cs) 的解析与匹配。先写同目录专属临时文件，完成后原子发布。覆盖前校验预演时的目标身份。文件发布后回执丢失时按文件摘要对账，禁止重试覆盖后来改动。验收含中文、相对路径、同名冲突、手动换源、目标被替换、磁盘满和导入后再次导出。

<a id="p3"></a>

## 3. 第三期 浏览、体检、备份和图片

### 3.1 单曲、专辑、艺术家与文件夹

新增一档双模查询。为对齐 UI，浏览默认覆盖已登记的全部来源。`--source-id 0` 限本地，正数限相应源。现有 `tracks list` 仍沿用本地默认值。聚合列表输出稳定排序和有范围的 `albumKey、artistKey、folderKey`。键是查找令牌，按库、实体种类和来源复核，不能用来读取任意路径。名称可作精确选择器，重名且无法消歧时只返回候选键。

| 命令 | 返回及业务规则 |
|---|---|
| `tracks get --music-id M` | 指定版本的身份、元数据修订、标题与署名、盘轨、扩展标签、来源、格式、时长、采样率、位深、声道、收藏、首选、可用性、CUE 区间、封面和歌词状态。未读标签标记 `not_loaded`，无隐式写回。二档 `--include-path` 仅返回已验证的本地路径 |
| `albums list [--search S] [--artist-key K]` | 沿用界面的精确专辑名分组，同名本地与远程合并。返回卡片键、名称、来源集合、歌曲数、版本数、封面状态和多署名标记 |
| `albums get K` | 分盘、曲目数、总时长、标签分歧、缺号和重号。盘轨未知单列，缺号只报告所见最小到最大轨号之间的空位，不推断真实发行曲目数 |
| `albums tracks K [--all-versions]` | 默认返回范围内每首歌的代表版本，按盘号、轨号、标题和 ID 排序，未知盘轨放后。展开版本时同时保留 `songId` |
| `artists list [--search S]` | 按已保存的署名分隔符拆分，单曲同名贡献一次。返回姓名、曲数、专辑数、头像状态。未知署名可浏览但不可改头像 |
| `artists get K` | 返回署名、专辑和参与曲目统计、已知发行年份范围、头像来源和可自定义标记 |
| `artists albums K` 与 `artists tracks K` | 前者返回参与过的专辑及命中曲数，后者只返回该艺人参与的歌曲。合辑不将所有曲目归属给一名艺人 |
| `folders list [--parent K]` | 无父键列根，有父键列直接子目录。返回来源、显示名、可展开性、直接与递归数量。仅浏览已索引目录，外部导入为虚拟根 |
| `folders tracks K [--recursive]` | 默认当前目录，显式递归才含子目录。按目录、文件名、CUE 轨号和 ID 稳定排序，不把容器重复显示 |

提取 [LibraryProjectionService](../Services/LibraryProjectionService.cs)、[LibraryQueries](../Services/LibraryQueries.cs)、[ArtistHelper](../Utils/ArtistHelper.cs) 的纯分组和选版逻辑，传入不可变设置。现有 [SongVersionPolicy](../Services/SongVersionPolicy.cs) 的部分重载受 `!SINCERUS_CLI` 限制，应抽成值类型输入，避免把完整 `Music` 和 UI 依赖拉进 CLI。文件夹复用 [LocalFolderQuery](../Services/LocalFolderQuery.cs) 与 [FolderBrowserIndex](../Services/FolderBrowserIndex.cs) 的本地和远程比较规则。大库按投影字段聚合，不逐行读取图片或生成完整 UI 树。

**验收**使用含合作署名、跨源同名专辑、多张碟、仅远程版本、重复轨号和 `Rock/Rock2` 相邻目录的夹具。对照界面与两条路由，切换分隔符后旧令牌要能重新验证或明确报失效。专辑分组和持久化版本归组的署名规则分别验证。

### 3.2 曲库体检

都是一档双模只读。默认使用索引，`--verify-local` 才探测本地文件。检查任务与业务修复分离。

| 命令 | 算法、输出及处置 |
|---|---|
| `duplicates list [--method tags]` | 默认查不同歌曲组间的疑似重复，按规范化标题及专辑分桶，再比较固定署名集合。返回成员、时长差、证据和置信类别。`--method bytes` 按本地文件大小预筛，再流式比对内容摘要，标记字节一致。`--include-grouped` 可含已有多版本。禁止仅按同名删歌或自动合并 |
| `tracks missing-files [--verify-local]` | 分开输出已标记缺失、确认不存在、磁盘未接入、无权限及检查中发生变化。远程不可达不视为文件删除。CUE 共用音源只检查一次，列出受影响分轨 |
| `playlists broken [--playlist-id P]` | 重用 `playlists get` 的解析规则找不可用项，列出 `entryId`、原始标识、原因和可选替代版本。固定版本丢失不能自动改选。临时断网不产生永久修复建议 |
| `library doctor [--scope quick]` | 快速模式汇总库版本、未完成文件操作、孤立引用、失效首选、缺失元数据、无效歌单条目及过期批次。`--scope full` 增加一致性检查及文件和缓存抽查，默认分块续读。二档可加 `--as-job --request-id R` 转为持久任务。`--checks` 可选择子集 |

返回 `health、checks[]、severity、affectedCount、samples、truncated、suggestedCommand`，每项区分 `ok/warning/error/unknown/skipped`。诊断完成且发现问题时仍为 `code=ok`，自动化按 `health` 判断。库未获准打开时只报告外层阻断原因，无内部明细。大桶限制样本数，极端同名数据按集合分组并分页，不展开全量两两组合。体检不触发修复。标签或改组使用既有 `batch preview`，已确认的失效条目按 `entryId` 精确移除。

### 3.3 备份

- `library backups [--kind manual]` 为一档双模。可选 `migration/all`，按创建时间降序列出不透明 ID、类型、版本、大小、验证时间和状态。只读级不返回物理文件名、摘要全文或路径。
- `library backup --request-id R [--label N]` 为二档双模，返回任务 ID。目标固定在独立的受管手动备份目录，标签仅作说明。与 [迁移前备份](../Services/LibraryDatabaseMigration.cs) 的文件名和自动保留策略隔离。空间不足即失败，不能覆盖已有成功备份。
- 使用 SQLite 一致性备份接口，涵盖已提交 WAL 数据。在线协调维护互斥，离线遵守所有权和干净库要求。写专属临时库，关闭连接后独立只读重开，检查完整性、版本、库身份及关键行数，记录摘要与清单，最后发布。无法在启动让出预算内完成时放弃未验证副本并重新排队，不能拼接不同快照。
- **范围为主数据库**。不含音频原件、独立封面、外置歌词、凭据保管库或分析缓存。清单标出外部依赖，备份文件视为敏感数据。恢复走既有隔离验证和重新授权流程，本期不提供覆盖活动库的命令。验收包括写入中备份、断电模拟、损坏副本、磁盘满和无伴随文件恢复。

### 3.4 曲目封面与艺术家头像

| 命令 | 权限及目标行为 |
|---|---|
| `covers get --music-id M` | 一档双模，返回生效来源、像素尺寸、编码格式、是否手动覆盖、修订和回退状态。无法确认尺寸时标记未知。二档 `--export` 可返回受限缩略图，禁止直接暴露缓存路径 |
| `covers missing [--source-id S]` | 一档，只列无有效来源项，区分未缓存、解码失败、未检查与确认缺失。`--min-edge 600` 另列短边不足的封面 |
| `covers duplicates [--scope albums]` | 一档，按已验证图片字节摘要分组，只报告跨专辑复用的候选。`--scope tracks` 可含同专辑复用，不能据此认定用错图 |
| `covers set --music-id M --input F` | 二档双模，计划。只改变该版本的显示覆盖。返回旧来源、尺寸、新来源和修订。不会修改内嵌标签或服务器图片 |
| `covers reset --music-id M` | 二档双模，计划。只移除手动覆盖，恢复最新可用的版本封面或默认来源，没有覆盖时返回 `changed=false` |
| `artists image-missing` 与 `artists image-get --artist-key K` | 一档双模，列出缺失、失败、暂缓获取、已禁用或不可自定义状态。仅用缓存，不发网络请求 |
| `artists image-set --artist-key K --input F` 与 `artists image-reset --artist-key K` | 二档双模，计划。也可用唯一的 `--artist N`。按艺人保存或清除自选图片，保留自动缓存。拒绝未知艺人和 `Various Artists` |

沿用 [ManualCoverStore](../Helper/ManualCoverStore.cs)、[曲目覆盖](../Services/MusicDatabaseService.ManualCovers.cs) 和 [ArtistImageService](../Services/ArtistImageService.cs) 的目录、身份和优先级。输入按实际解码类型白名单处理，首版 JPEG/PNG，编码最多 16 MiB、原图最多 6400 万像素，沿用 `CoverImageLimits`。MCP 使用受控文件参数，禁止把整图塞进 4 MiB 管道。尺寸检测分批执行，同一图片只解码一次。

曲目先保存独立新文件，再按版本、来源、文件身份、旧覆盖和元数据修订条件更新。失败清理本次未引用文件，提交后才回收无引用的旧覆盖。重置不清掉 `ImageHash`。头像以旧文件摘要和缓存根代次作基线，在专属目录原子替换，提交前后记恢复状态。在线通知相关缩略图失效，离线下次打开按实际文件加载。**内嵌封面写回另属三档**，首版不开放该参数。验收含超限图、伪扩展名、并发换图、原件损坏、重扫后重置和旧缩略图迟到。

### 3.5 音乐源和缓存

| 现有命令 | 目标模式和行为 |
|---|---|
| `maintenance sources` | 一档双模。返回本地目录摘要、歌曲数、来源类型与最后扫描时间。离线 `snapshot=true`，省略仅能从活动服务得到的进度 |
| `maintenance cache-stats` | 一档双模。按封面、WebDAV、音频、分析、CLI 音频分项，明确父子包含关系。总量不重复加远程音频，访问失败报告未计入范围 |
| `maintenance cache-trim --scope cli-audio` | 二档双模。新增 `--dry-run` 报可清理项和估计字节。清理前校验缓存根、占用与文件身份，返回前后大小、实际清理和跳过数 |
| `maintenance cache-trim --scope audio` 或 `all` | 在线走 [缓存服务](../Services/AutomationHost/MaintenanceAutomationService.cs#L308)。离线只有在能复用缓存索引和占用互斥时开放。`all` 延续音频与 CLI 音频两个范围，不扩大到封面、头像、分析库或用户文件 |

离线从验证过的缓存根读取，不能信任命令行指定根。占用信息不可靠时返回 `owner_busy`，整项要求无法满足时先拒绝，避免先删一部分再报不支持。验收覆盖目录切换、在播音频、识词临时文件被占用和重解析目录。

<a id="p4"></a>

## 4. 第四期 分析、推荐与智能歌单

### 4.1 音频特征

| 新命令 | 模式与权限 | 处理和结果 |
|---|---|---|
| `analysis get --music-id M` | 一档双模 | 返回 `ready/missing/stale/failed/unsupported/cache_unavailable`、特征版本、指纹是否匹配和可重试时间。区分未开启分析与无结果 |
| `analysis missing [--state S] [--source-id N]` | 一档双模 | 分页比对候选源和已提交记录，分列缺失、过期、失败。缓存不可访问时整项标记未知，不把整库列为缺失 |
| `analysis retry --request-id R` | 二档，先实时，六期支持独立任务 | 沿用一次手动重试一轮失败项的约束，固定本次失败集合截止点。未启用、已排队、无失败项各给出原因，不能隐式打开总开关 |
| `maintenance analysis-status` | 一档实时 | 返回现有执行者的进度和错误计数。无执行者时使用 `analysis missing` 查看持久化结果，不能凭缓存推断有任务正在运行 |

[AnalysisRepository](../Services/AudioAnalysis/AnalysisRepository.cs) 的正常初始化会创建目录、表并可能迁移旧数据。只读端按已验证的根和实际存储代际打开现有 `Analysis/Features.db` 或兼容旧记录，禁止走初始化代码。主库与缓存分别验证版本、源指纹、CUE 区间和缓存代次。根发生变化即丢弃混合结果。数据不完整或特征维度、有限性校验失败时不参与评分。当前向量供相似性计算，不能直接推断精确 BPM、调性、响度或曲风。

### 4.2 推荐

一档双模，默认只用本地已有信号，支持 `--limit 1..100`、`--source-id`、`--favorite true/false`、`--exclude-played-days N`。返回 `musicId、songId、rank、reason、evidence、signalsUsed、isColdStart、asOf、algorithmVersion`。结果不足时返回实际数量与原因，原始特征、其他账户标识和完整收听记录不输出。

| 新命令 | 生成规则与降级行为 |
|---|---|
| `recommend similar --music-id M` | 用种子版本的有效特征和同代校准后的候选向量计算余弦相似度。排除同歌所有版本，按歌曲保留最佳版本。缺失种子特征时默认返回 `analysis_missing`，显式 `--fallback tags` 才按艺人、专辑和流派召回，并注明信号改变 |
| `recommend personal [--batch N]` | 复用首页的行为、内容、音频邻居、可用的社区缓存和多样性策略。`batch` 默认 0。无偏好时按现有冷启动规则探索，关闭的信号源不启用 |
| `recommend rediscover [--older-than-days N]` | 只选有过有效收听且距离最后一次达到门槛的歌曲，默认 90 天，结合历史偏好和收藏排序。没有历史时返回空集合，未听过的歌交给 `stats unplayed` |
| `recommend explain --music-id M [--seed-music-id S]` | 固定参考时点和筛选，说明入选依据或被排除原因。无种子解释个性化信号，有种子解释相似性。支持带回上次的 `contextToken`，输入代次变化时返回 `context_changed`，不编造原排序 |

从 [HomeRecommendationService](../Services/Recommendations/HomeRecommendationService.cs) 抽取候选排序和多样性选择，保留首页现有每批 20 首的行为，CLI 可在同一候选集继续选取到请求上限。使用 [AudioPreferenceScorer](../Services/AudioAnalysis/AudioPreferenceScorer.cs) 的校准和 [AudioNeighborProfile](../Services/AudioAnalysis/AudioNeighborProfile.cs) 的偏好样本规则。单曲相似按页评分并维护有界候选，禁止构造全曲库两两矩阵。评分只表示排序依据。固定时间、版本、候选、批次和近期曝光输入时结果可重放。只读调用不写曝光、不推进首页批次、不改变当前队列、不补拉 Last.fm。

**验收**覆盖冷启动、仅标签、坏向量、远程缓存切换、种子是同曲另一版本、筛选后不足请求数和取消。比较同一快照的在线、离线结果及原因，检查调用前后首页曝光、历史、队列和数据库无变化。

### 4.3 规则预览、一次生成和动态更新

| 新命令 | 行为 |
|---|---|
| `playlists generate --name N [过滤参数]` | 默认一档只读预演。只读授权升级后须重新预演。可用 `--genre、--min-bit-depth、--not-played-days、--limit、--source-id、--favorite` 或 `--input` 规则文件。二档按计划创建普通歌单。`--dynamic` 显式保存规则 |
| `playlists rule-get P` | 一档，返回已保存的规则、版本、上次生成摘要、下次触发条件和暂停原因 |
| `playlists rule-set P --input F` | 二档计划。只支持已启用规则的本地歌单，先预演新增、移除、保留和顺序变化。默认遇到手动修改即暂停 |
| `playlists refresh P` | 二档计划，用固定时点重算差异。集合及顺序均未变则不更新修订，不发送同步事件 |
| `playlists rule-detach P` | 二档计划，删除规则并保留当前歌单、条目和顺序。不能删除音频或远端歌单 |

示例为“90 天没听过的高位深爵士”。`notPlayedDays` 包含从未播放的项。如果只要曾经听过的，增加 `hasHistory=true`。筛选先作用于具体版本，再按 `songId` 去重，代表版本必须仍满足全部条件。

```json
{
  "version": 1,
  "all": [
    {"field": "genre", "op": "contains", "value": "Jazz"},
    {"field": "bitDepth", "op": "gte", "value": 24},
    {"field": "notPlayedDays", "op": "gte", "value": 90}
  ],
  "orderBy": [{"field": "lastPlayed", "direction": "asc"}],
  "limit": 50
}
```

```powershell
sincerus-cli.exe playlists generate --name "久未播放的爵士" --genre Jazz --min-bit-depth 24 --not-played-days 90 --limit 50
```

规则首版只开放上表字段、`hasHistory`、`year` 和 `format`，排序另允许 `lastPlayed、title、artist、year`。条件限单层 `all` 或 `any`，最多 16 项，排序最多 3 项，条目上限 500。字符串用文字匹配，数字比较按字段类型检查，未知值默认不匹配，未播放排在最早，最终按 ID 消歧。拒绝原始 SQL、脚本、嵌套歌单依赖和未知字段。预演返回规范规则、命中数、截断数、有序版本样本、计划摘要和截止时间。`--input` 中的 `limit` 与命令行 `--limit` 不可重复指定，规则和快捷过滤参数互斥。

**动态歌单**首版限定本地未绑定歌单。保存时明确 `manual/on-library-change/daily`，默认手动。自动模式要求二档授权且仅在本体运行时执行，启动补做一次过期项，曲库变化合并触发，同一规则最多一项在途。仅自动维护自己生成的结果。手动编辑、绑定远端、授权降级或来源暂不可用时暂停并保留旧内容。差量写入尽量复用原 `entryId`。已播放队列不跟随物化变化。验收预演与应用间增删歌曲、跨午夜续做、刷新中退出、未变规则重复刷新和手动修改保护。

<a id="p5"></a>

## 5. 第五期 应用、歌词、设置及实时控制

### 5.1 播放器启停和控制

| 命令 | 权限、动作和确认 |
|---|---|
| `app status` | 一档，无副作用。返回 `stopped/starting/ready/stopping/unknown`、`automationReady、engineReady`。只凭管道连接失败无法区分启动、退出或跨会话占用，证据不足返回 `unknown` |
| `app start [--background] [--wait-ms N]` | 二档。激活同一安装包的固定应用入口，默认等待 15 秒，上限 60 秒。返回 `alreadyRunning、started、ready、requiresInteraction`。后台启动不抢焦点、不误播媒体，已有实例不改变窗口可见性 |
| `playback play --launch` 和 `playback start … --launch` | 二档。按需要后台启动，等本体、曲库和音频引擎分别就绪，再发送一次原动作。空队列、无可播项、设备失败单独报告。等待超时后不得留下迟到的播放请求 |
| `app quit [--wait-ms N]` | 二档实时管理。请求正常关闭，存在未保存编辑或不可中断提交时返回 `editor_busy/state_conflict`。先返回已受理，CLI 在管道外等待该实例退出和资源释放，超时报未确认。已确认退出时幂等成功。不强杀进程 |

应用状态和激活由本地控制入口处理，不要求业务管道已就绪。`app start` 和 `--launch` 在关闭状态先用短离线租约校验已有二档登记，释放租约后才激活。没有有效登记时由用户首次打开应用授权。已在启动中的本体只等待管道，不能重复激活。接入 [Program](../Program.cs)、单实例端点、启动协调器和 [ShutdownCoordinator](../Services/ShutdownCoordinator.cs)。新增固定的后台激活意图，普通文件激活和显示主窗语义保持兼容。用可验证的会话内实例标志区分启动期和退出期，状态查询不泄露进程详情。多个并发启动仅激活一个本体，各自的显式播放或暂停请求按接受顺序执行。后台初次显示不能依赖 `Activated` 完成必要初始化。若需要首次引导、许可证确认或恢复，返回 `requiresInteraction`，不绕过交互。退出命令不得在管道处理器里等待自身排空。

**现有播放接口均保持实时。** `playback status/queue-list` 一档，仅返回真实状态。其余为二档，均复用 [PlaybackAutomationService](../Services/AutomationHost/PlaybackAutomationService.cs) 和 `PlaybackCommands`，不独立读取上次队列充当当前状态。

| 现有动作 | 一致性要求 |
|---|---|
| `play/pause/toggle/next/previous` | 检查命令可用性，显式播放、暂停不丢失。切歌和 toggle 在断线后不自动重试 |
| `seek/volume/mode` | 毫秒进度裁到有效时长，音量 0–100，模式沿用现有枚举。禁止用数据库设置值假装引擎已应用 |
| `start` | 版本、歌单、专辑或艺人四选一。指定歌单条目时校验归属。精确版本使用 `resolvedMusicId`，不得切换到同名曲目 |
| `queue-add/remove/reorder/clear` | 加入使用版本 ID，移除和排序使用当前队列条目 ID。清空后暂停未确认保留 `queue_cleared_pause_unconfirmed` 及移除数。只核验或重试暂停 |

验收覆盖托盘隐藏、两个 CLI 同时启动、启动中退出、真实播放进程重连、缓冲中清队列、引擎超时和用户随后从文件管理器打开媒体。普通离线曲库查询不得创建窗口或音频子进程。

### 5.2 歌词读取、检查、导入和时间轴

复用 [歌词编辑器解析](../Services/Lyrics/LyricsEditorCoordinator.cs)、[歌词文档](../Model/LyricsDocument.cs)、[发音引擎](../Services/Lyrics/LyricsRomanizer.cs) 和现有批次。保留 `lyrics export` 用于生成翻译任务，新增 `export-lrc` 只负责导出已有内容。默认双模，使用当前策略下本地可验证的版本覆盖、共享原词、同名文件及缓存。遇到高优先级来源需联网但无缓存时返回 `resolution=partial` 和缺失来源，不能保证与联网播放完全一致。

| 新命令 | 权限和参数 | 输出与边界 |
|---|---|---|
| `lyrics get --music-id M` | 二档导出，`--target L`、`--view original/composed` | 返回格式、时间轴、有序行、可选词级时间、译文和发音、实际来源、归属和修订。无内容时区分纯音乐、无匹配、不可读 |
| `lyrics sources --music-id M` | 一档 | 按优先级列出可用性、选用原因、手动覆盖、来源变化和共享范围。不返回原文、完整路径和远端地址 |
| `lyrics translations --music-id M` | 一档 | 列语言、来源、当前绑定有效性、手动覆盖和抑制状态。绑定已过期的译文不混入有效正文 |
| `lyrics validate --music-id M` | 一档，`--target L` 可选 | 返回问题类型、行号、开始结束毫秒、严重性。检查解析失败、逆序、越界、错误字级区间、缺译和错位。合法合唱重叠只作提示 |
| `lyrics mismatched [--source-id S]` | 一档 | 批量检测时轴超出曲长、时长明显不符、原词变更后译文仍指旧绑定、可验证题名/署名冲突。列依据和待确认等级，不以语言、短歌词或长前奏单独判错 |
| `lyrics offset --music-id M --ms D` | 二档计划，`--scope all/original/translation/pronunciation`，默认 all | 有符号毫秒同步移动所选行和单词的起止时间。列越界数和受影响的关联轨。负时间、未知时基、破坏绑定或格式无法无损表达时拒绝提交，保留预演明细 |
| `lyrics export-lrc --music-id M [--target L]` | 二档导出正文，`--layout original/bilingual/separate`。三档才可 `--output F` | UTF-8 输出，同时间戳原文在前、译文在后。独立布局按轨返回，列出缺失轨和逐字信息损失。显式落盘只写受控 LRC，默认不覆盖 |
| `lyrics import --music-id M --input F` | 二档计划，`--track original/translation/pronunciation`，译文指定语言，`--intent fill/correct` | 按真实格式解析，首版提交可用 LRC 表示的记录。逐字、TTML、KRC、QRC 无法无损保存时只给预览和原因。已有人工值需显式纠正及当前基线 |
| `lyrics romanize --music-id M [--language L]` | 二档，默认只生成预览，存库走计划 | 按启用的普通话、粤语、日语、韩语和现有语言策略生成对齐发音。词典缺失、引擎不可用、已有人工音译、无需生成分别报告。离线包未包含相应词典时明确标记能力缺失 |

**提交规则。** 把导入、偏移和音译转换为有版本的批次提案。现有提案不能单独表示发音修改或富文本偏移时，扩展协议、预演、撤销快照和序列化后再开放。计划包含 `ownerKind/ownerId、revision、originalHash、sourceHash`、关联翻译语言及共享影响。复核编辑会话、行对齐和原件，应用后返回 `batchId`，同样支持限定撤销。默认写数据库，显式 `--write-file` 还需三档、同目录文件基线和可恢复备份。共享原词只改某个版本时优先生成版本覆盖，未经明确选择不得连带改其他版本。CUE 分轨只允许明确识别区间的读取，独立写回能力验证前拒绝共用音源写入。

验收含无歌词、纯音乐、双语同时间、逐字轨、负偏移、语言策略变化、人手编辑后撤销、切歌中提交和同目录文件被替换。预览不能生成正式文件，撤销不得覆盖期间的人工修改。

### 5.3 设置和背景着色器

| 现有命令 | 模式和详细约定 |
|---|---|
| `settings list [--category C]` | 一档双模。沿用 general、appearance、lyrics、desktopLyrics、audio、dsp。逐键返回类型、约束、默认值、是否可离线读取/写入、是否需重启及许可检查状态 |
| `settings get K` 或 `--keys A,B` | 一档双模，最多 64 键。在线默认为 live，离线为 saved。新增 `--view saved` 便于两端比较。未知键沿用 `unknown_setting`，不可用值给出原因，不能补造实时值 |
| `settings set K V` 或 `--input F` | 二档，每次至多 32 键。保留 `--dry-run`。首批离线白名单仅 `general.defaultEntry` 和 `general.defaultPlayList`。整组校验后一次写入，返回差异、`effectiveAt=next_start` 和新修订 |
| `settings reset` | 二档，以键、键列表或类别三选一。仅整批均支持离线时可离线执行。混合实时键拒绝全批并列明阻断键 |
| `shaders list/get` | 一档双模。离线仅显示内置描述、现有清单、保存参数和最后选择，`runtimeStatus=unknown`。静态枚举不执行插件，不编译、不触发 GPU 或目录监听 |
| `shaders diagnostics` | 一档。原动作实时。新增 `--static` 仅校验清单、资源边界、参数声明及已记录的隔离状态，不能宣称 GPU 编译成功 |
| `shaders reload/select/set-params/reset-params` | 二档实时。复用现有注册表和 UI 持久化，选择必须处于 Ready。参数按 Slider、Toggle、Choice 校验，整组失败不部分修改。不能通过离线改文件绕过隔离 |

将 [设置注册表](../Services/AutomationHost/SettingsAutomationService.cs) 的类型和约束抽为纯描述，分别提供实时读写委托、只读保存值映射和受限离线写入。常规设置与 [AudioSettings.json](../Services/MusicDatabaseService.AudioSettings.cs) 分开解析，避免调用带修复、迁移或写回的启动逻辑。文件缺失、旧格式和损坏分别处理，保留未知字段。离线写入需同一曲库所有权、配置文件身份和内容修订，在同目录准备新文件并验证后替换。显示语言、热键、监听、音频、许可、权限、账户和目录选择等不属于首批白名单。

验收先比保存值，再启动核实实际值。文件损坏时离线不会覆盖，未授权键不可枚举。静态着色器检查应在无图形上下文下通过，恶意或无效清单只产生诊断，已隔离插件仍不可选。

### 5.4 输出设备和 DSP

| 新命令 | 模式与权限 | 输入、输出及失败处理 |
|---|---|---|
| `output devices [--backend wasapi/asio]` | 一档实时 | 列出可用性、设备名、后端、默认标志、短期选择键及枚举代次。区分空列表、引擎未就绪、权限不足 |
| `output current` | 一档实时 | 分列请求的设置、实际设备、共享/独占/ASIO、传输类型、采样率、有效位深、容器位深、声道、混音格式和输出代次。未开流时无实际格式 |
| `output select --device-id K [--output-mode M]` | 二档实时，支持 `--dry-run` | 按最新枚举重解，检查后端、许可、设备可用性和切换影响。仅匹配新输出代次时报告已生效，失败返回当前实际设备和是否回退。设备消失不猜同名设备 |
| `output diagnostics` | 一档实时 | 返回音源、解码、DSP、重采样、客户端流与系统混音各段数据、证据来源和未知项。只在有确认数据时指出发生变化的环节 |
| `dsp presets` | 一档双模 | 列当前支持的快速音效和场景 EQ，含稳定 ID、名称、适用声道、能力要求和是否受限。离线选择仅代表保存值 |
| `dsp preset-apply --id K` | 二档实时 | 也接受唯一的 `--name N`。先预演对 EQ、声场和压限的具体差异。复用快速预设应用逻辑，设备能力或许可不足时整批拒绝 |
| `dsp correction-list [--device-id K]` | 一档双模 | 列命名曲线、已有 IR 引用是否可用、设备绑定和当前来源，隐藏文件路径。离线只读已保存配置 |
| `dsp correction-apply --id K [--device-id D]` | 二档实时 | 接受唯一名称。默认作用当前输出，指定设备则只更新该绑定。核对设备代次、预设修订、IR 有效性及未保存草稿。返回保存、应用或延后原因 |
| `dsp bypass --enabled true/false` | 二档实时 | 明确赋值，保留各模块设置。分别返回用户开关、实际旁路和原因。DoP、Native DSD 强制旁路时不得声称已启用处理 |

`--output-mode` 与全局 `--mode` 分开。设备键来自 [OutputDeviceService](../Services/OutputDeviceService.cs) 和 [引擎枚举](../Services/IpcService.OutputDevices.cs)，WASAPI 以端点身份校验，ASIO 不能持久依赖枚举下标。使用 [ConfirmedAudioOutput](../External/BassPlayerIpc.Shared/ConfirmedAudioOutput.cs) 与当前播放 ID、输出代次关联。以下诊断节选只说明已观测到的两种格式。若重采样状态未知，就不能断言具体由哪个环节导致。

```json
{
  "code": "ok",
  "route": "online",
  "output": {
    "source": {"sampleRate": 192000},
    "confirmedStream": {"sampleRate": 48000, "channels": 2},
    "sampleRateChanged": true,
    "changeStage": "unknown"
  }
}
```

写操作通过现有设置动作、[快速音效](../Model/DspQuickPreset.cs)、[设备校正](../ViewModel/Controls/DspSettingsViewModel.DeviceCorrections.cs) 和音频同步服务。所有 DSP 修改支持 `--dry-run`。确认模型为 `requested/saved/effective` 三个独立字段。若已持久化但引擎回执丢失，返回未确认并提示先查状态。验收覆盖无设备、同名设备、热插拔、独占失败、共享混音、ASIO、DoP/Native DSD、许可受限、引擎重连和用户同时拖动校正曲线。

<a id="p6"></a>

## 6. 第六期 转码、USB、扫描和远程同步

### 6.1 执行者和交接

以第 0.6 节为基础，新增同包无窗口任务进程。复用业务内核，按任务种类初始化必要依赖。只接受任务 ID，通过登记、任务版本、授权和身份重新读取参数。启动不连接播放引擎，不解析 WinUI 服务。任务进程没有任意命令执行入口。主程序仍持有在线曲库的唯一所有权。

1. **受理。** 校验目标、空间和权限，幂等登记任务，短事务写入明细基线。提交后启动或通知执行者，失败保留 `queued`。同一设备或来源只允许一个修改任务在途。队列设上限，满时返回 `owner_busy`，避免无限堆积。独立进程启动后无工作即退出。
2. **执行。** 取下一块，释放数据库事务后做 I/O。单个文件和设备的操作租约覆盖整个实际 I/O。文件系统互斥须跨进程生效，不能只依靠进程内的 `SemaphoreSlim`。重试前重验身份和前置条件。进度通知合并，逐项终态和最终结果不丢弃。
3. **本体启动。** 离线执行者发现 gate 被占用即停止领新块，关闭离线连接。已有转码可完成临时文件，但交接前不再最终发布。已提交到设备或服务器的动作留待核对。在线接管时先确认旧执行者释放对应资源，核验任务记录后续做。禁止新旧进程同时改一份目标。
4. **取消和关闭。** 取消等待不代表原生转换、MTP 或网络请求已停。先停止受理，向底层传递取消信号，在回调和句柄排空后释放依赖。旧代次不可更新当前状态。启动中退出保留可恢复任务。授权降级应停止新动作并保护不再有权查看的结果。
5. **故障。** 逐项阶段至少包含 `planned、prepared、publishing、verified、recorded`。最终发布前记录可核验的意图。无事务的外部系统在断连后可能已执行，先对账。不能确认时报告 `needs_review`，禁止自动覆盖或删除冲突文件。用户可以从 `jobs get` 定位到具体项。

### 6.2 音频转换

`convert` 是新增双模命令，MCP 为 `convert`。`--music-id M`、`--music-ids A,B`、`--playlist-id P` 三选一。单文件用 `--output F`，批量用 `--output-dir D`。二档和 MCP `export` 可预演，三档和 MCP `write` 才能按计划执行。预演不创建目录。目标父目录不存在、越权、同源、名称冲突或空间不足时逐项说明。首次实现不自动覆盖既有文件。

| 参数 | 设计 |
|---|---|
| `--format` | 必填，支持 wav、flac、alac、mp3、aac、ogg、opus。ALAC 和 AAC 使用 m4a，其余取相应扩展名 |
| `--bitrate` | 仅有损格式，单位 kbps，默认沿用当前 320。按编码器允许值校验，OGG 明示质量映射。无损格式带此参数时拒绝 |
| `--metadata` | 建议 `preserve/basic/none`，默认 preserve。预演列出容器无法携带的字段和歌词、封面处理结果 |
| `--on-conflict` | `fail/skip`，默认 fail。批内生成同名目标也参加冲突检查，不能依赖文件系统最后一次写入 |
| 结果 | 预演返回目标清单、容量估算和无法处理的版本。执行返回 `jobId`，逐项记录输出编码、大小、时长、元数据警告和失败阶段 |

从 [AudioConverterService](../Services/AudioConverterService.cs#L45) 抽出无窗口导出，传入 DSD 转 PCM 选项、元数据快照和取消接口，复用 [FFmpegAudioConverter](../AudioConverters/FFmpegAudioConverter.cs)。不使用识词的单声道临时音频作为源。首版限本地可读版本，远程条目明确列为不支持。CUE 按 `StartSample/EndSample/SampleRate` 精确截取。转码写同目录临时文件，关闭编码器后探测容器、声道和时长，再复核源、目标、权限后发布。中断时清理本次未发布文件。验收覆盖长路径、同源硬链接、编码失败、DSD、相邻 CUE 轨无越界、断电和取消后复跑。

### 6.3 USB 和 MTP

这里的 `deviceId` 是传输目标，和第 5.4 节的音频输出设备键不互通。同步方向固定为曲库向设备增量发送，不镜像删除设备内容。

| 新命令 | 权限、输入和返回 |
|---|---|
| `devices list` | 一档，只枚举已连接设备。返回临时键、名称、可移动磁盘或 MTP、存储区、可用空间和可用性。手机内存和 SD 卡分别列出，容量不可知返回未知 |
| `devices scan --device-id D` | 二档。只读设备媒体，更新应用的索引和存在性台账，返回任务 ID、已发现数和增量差异。拔出设备时保留上次完整索引 |
| `devices sync-preview --device-id D --playlist-id P` | 二档，MCP 需 `export`。也可改传 `--music-ids`。按目标实际文件、发送记录、源指纹和转换参数分别统计新增、已存在、冲突、未知、不可用和容量估算，返回计划 |
| `devices sync --device-id D --playlist-id P` | 三档，将预演与执行规范化为同一 `devices sync` 操作，以相同业务参数、`--apply`、计划和请求 ID 执行。只发新增项，音频、歌词、台账分别报告结果。设备离开或存储区改变时暂停，不按盘符猜测目标 |

传输参数支持 `--format original` 或第 6.2 节的格式、`--bitrate`、`--lyrics none/original/all` 与 `--fallback fail/original`。建议 CLI 默认使用原格式、无附加歌词，指定转码失败时报告失败。与界面的原格式回退策略不同，避免无人值守时写入计划之外的大文件。显式允许原件回退时将最坏容量纳入计划，CUE 禁止回退成整轨，原格式无法单独发送时要求选择分轨转换。路径由设备写入规则生成，用户数据不作删除、覆盖或任意重命名。

复用 [UsbExportCoordinator](../Services/UsbExportCoordinator.cs)、[UsbDeviceService](../Services/UsbDeviceService.cs) 和 [USB 台账](../Services/MusicDatabaseService.UsbStorage.cs)。抽离 Dispatcher 与界面进度通知。持有设备写互斥时暂停该设备扫描，释放后恢复。MTP 使用设备与存储区双重身份，复制后核验对象、长度及设备可用的指纹，再记台账。台账失败只补登记，歌词失败只补缺轨。普通磁盘先做双模，MTP 在无窗口枚举、权限和拔插实测通过前保留实时模式，并由 `capabilities` 标明。验收包括盘符复用、同名手机、SD 卡切换、容量未知、拔出重连、台账失败和两次重复发送。

### 6.4 曲库扫描

| 现有命令 | 目标行为 |
|---|---|
| `maintenance scan-status` | 一档。在线返回本体真实扫描进度。独立任务用 `jobs get` 查看，离线无活动任务不返回虚构的忙闲值 |
| `maintenance scan-trigger --folder-id F` | 二档双模，只扫描已登记的本地根。外部导入虚拟根和未授权目录拒绝。接受后保留原入队字段并增加任务 ID |
| `maintenance scan-trigger --scope local` | 二档双模。确定根目录集合后逐个执行，去除重复工作。单根失败独立列明，其他根能继续 |
| `maintenance scan-trigger --source-id S` 或 `--scope remote/all` | 二档，沿用在线行为。独立运行要求显式联网许可，所有选择器互斥。自动或强制离线执行时若未提供扫描范围，则要求显式选择，避免误启动远程服务 |

复用 [ScanPipeline](../Services/ScanPipeline.cs)、[AddFolderService](../Services/AddFolderService.cs) 和 [扫描事务](../Services/MusicDatabaseService.Scanning.cs)。枚举、标签读取、CUE 解析和入库分段，有界队列限制内存。按源和扫描代次合并并发请求。写入前核验路径、源修订和人工编辑归属。只有完整枚举且根身份仍一致时才认定旧文件缺失。断盘、权限错误、网络失败或取消不得批量标记缺失。离线不启动文件监听，重开本体按已提交结果刷新。验收同一目录扫两次、扫描中修改标签、扫描中退出、目录离线与 CUE 重新分轨。

### 6.5 远程歌单和同步

继续由 [RemoteSyncService](../Services/RemoteSync/RemoteSyncService.cs) 管理来源能力、账号、重试和冲突。独立任务只装载选定源的凭据与提供程序，不在 CLI 保存密码、令牌或 API 密钥，不新增账户注册路径。仅在已有身份和凭据可用、来源启用且协议能力支持时开放。交互登录、证书确认和新账号绑定仍交给本体。来源 ID、账号代次和远端 GUID 共同标识目标。

| 现有命令 | 模式、权限、参数与结果 |
|---|---|
| `playlists remote-list [--source-id S]` | 一档。无源时可离线读脱敏的来源摘要。选源后获取实时对照表、可配对及可编辑能力和不透明账号键。不得自动注册账号 |
| `playlists remote-pull --source-id S --remote-guids G1,G2` | 二档，最多 32 个。复核账号键、远端权限和版本。导入或更新配对，返回成功数量、跳过和冲突，不通过重名自动覆盖 |
| `playlists remote-publish P --source-id S` | 二档，登记发布意图。明确 `pending` 和实际已创建的区别。断线先检查已绑定对象，防止重复创建 |
| `playlists remote-bind P --source-id S --remote-guid G` | 二档。复核双方未被其他对象占用、源可配对。名称冲突显式 `--chosen-name`，返回更新后的绑定 |
| `playlists remote-detach P --source-id S` | 二档，可指定远端配对。只解除关系，不删除任一方。解绑后不得执行旧绑定残留的推送 |
| `playlists remote-delete P --source-id S --remote-guid G` | 二档。保留现有在线双端删除语义。独立执行前强制预演，基于此前 `remote-list` 返回的账号键和远端快照令牌，显示本地与远端影响。无快照时要求先显式查询，提交前在线复核对象和删除能力，变化则拒绝旧计划。无删除能力拒绝，结果未知先核对双方 |
| `playlists remote-sync --source-id S [--push]` | 二档。校验该源歌单同步开关。预先说明同一轮可能推进的收藏和播放上报。返回已排队、实际同步范围、成功和冲突摘要 |
| `maintenance sync-status [--source-id S]` | 一档。实时显示在途状态，离线仅以 `--view saved` 查看上次同步、待处理数和错误类别 |
| `maintenance sync-issues [--source-id S]` | 一档双模，分页读取已保存的冲突及 `canKeepLocal、canUseRemote、canRetry`，隐藏凭据及服务器原始错误正文 |
| `maintenance sync-resolve --source-id S --issue-id I --resolution R` | 二档，`keep-local/use-remote/retry` 仅在对应能力为真时执行。重新读取冲突修订，过期返回 `state_conflict`。接受决议与远端收敛分别报告 |

联网动作先提供现有实时模式，按提供程序逐个开放独立执行。尚未验证的提供程序返回 `online_required`。每源互斥，账号变化停止旧任务。显式返回鉴权、拒绝、不可达、限流、版本冲突或响应不明，重试遵循提供程序策略。验证 Jellyfin、Navidrome、飞牛音乐及仅支持扫描的源，包含只读远端歌单、远端已删除、同名配对、换号、发送后断线和多入口同步竞争。只在隔离账号及测试歌单上验证写操作。

<a id="accept"></a>

## 7. 跨阶段验收和兼容性

### 7.1 从当前命令到目标路由

下表固定基线，列名省略命令组前缀。`/` 分隔不同动作。现有 20 个双模工具继续按原协议工作，不能在抽取共享逻辑时丢失离线能力。

| 组 | 保持双模的现有动作 | 数量 |
|---|---|---:|
| library | status / compact | 2 |
| tracks | list | 1 |
| lyrics | missing / export / original-missing / audio-export | 4 |
| batch | preview / stage / seal / list / show / status / apply / resume / pause / cancel / undo-plan / undo | 12 |
| request | status | 1 |

| 目前仅在线的组 | 当前工具数 | 一期新增双模 | 二期新增双模 | 余下动作的设计位置 |
|---|---:|---:|---:|---|
| settings | 4 | 0 | 0 | 5.3 按键分级 |
| playlists | 18 | 2 | 9 | 6.5 的 7 个远程动作 |
| playback | 11 | 0 | 0 | 5.1 实时控制 |
| stats | 5 | 5 | 0 | 1.1 全部迁移 |
| favorites | 6 | 1 | 5 | 1.2、2.2 和 2.3 全部迁移 |
| versions | 3 | 2 | 1 | 1.2 和 2.2 全部迁移 |
| shaders | 7 | 0 | 0 | 5.3 静态和运行时分开 |
| maintenance | 9 | 0 | 0 | 3.5、4.1、6.4 和 6.5 |
| 合计 | 63 | 10 | 15 | 二期后余 38 个现有工具 |

### 7.2 一次完整的调用

场景为本体已退出，用户想整理最近三个月没听的爵士歌曲，检查后创建普通歌单，再明确启动播放。以下是设计中的调用顺序，ID 和摘要均为示例，未执行任何写操作。

1. `capabilities --command "playlists generate"` 确认支持独立预演和写入的权限要求。只读权限下可以查看候选，不能创建歌单。
2. `playlists generate --name "重温爵士" --genre Jazz --not-played-days 90 --limit 30 --mode offline` 返回排序样本、`matchedCount、selectedCount、planHash、planToken、expiresAt`。此时曲库没有新歌单。
3. 用户确认后，用原业务参数加 `--apply --plan-hash H --plan-token T --request-id jazz.001`。如在预演后才开启二档权限，须先用新授权重新预演。如果这时本体已启动，可将路由改回 `auto`。路由不参与业务摘要。相同目标在相同基线下只创建一个歌单。
4. 若收到 `outcome_unknown`，用 `request status jazz.001` 查询。已提交就取原歌单 ID，若 `plan_changed` 则重新预演并为新计划生成新 ID。未查到回执时先核对请求状态和目标，不能直接用新 ID 重新创建。
5. `playlists get 42` 检查条目和不可用数。仅在用户要求开始播放时执行 `playback start --playlist-id 42 --launch`，最后用 `playback status` 核对。

步骤 3 的 MCP 调用示例省略 JSON-RPC 外层。`requestId` 是幂等键，JSON-RPC 的请求序号只用于这次通信。

```json
{
  "name": "playlists_generate",
  "arguments": {
    "name": "重温爵士",
    "genre": "Jazz",
    "notPlayedDays": 90,
    "limit": 30,
    "apply": true,
    "planHash": "<preview.planHash>",
    "planToken": "<preview.planToken>",
    "requestId": "jazz.001",
    "mode": "auto"
  }
}
```

### 7.3 测试和发布要求

| 测试范围 | 可判定的通过条件 |
|---|---|
| 命令契约 | 从 MCP Catalog 和 CLI 解析器枚举动作。逐一测试合法组合、未知参数、无权限、参数上限、`--mode` 冲突、旧协议和响应超长。只读模式无法通过额外字段写入 |
| 读路径 | 隔离 MSIX 内同一夹具依次强制在线、退出后强制离线、自动交接，再启动。固定时钟与策略，对比原始业务字段及顺序，只忽略明确约定的路由和动态时间。只读前后曲库、音频、缓存及配置内容不变 |
| 写路径 | 两份相同夹具分别执行在线与离线写入，重开本体比对关系、修订、回执、UI 投影和远程意图。分别在准备后、提交前、提交后回包前中断，同请求至多产生一次本地变更 |
| 竞争与取消 | 两个 CLI、一个长期 MCP 和启动中的本体同时操作，覆盖授权降级、编辑器占用、断管、抢占、取消后迟到回调和关机。验证没有第二个数据库所有者、重复发送或失控子进程 |
| 性能与内存 | 空库、3 万和 10 万曲目、长历史和大量同名项，记录冷/热启动、首屏和后续页耗时、P50/P95、最长锁持有时间、分配、峰值工作集与取消延迟。对比当前基线。禁止逐项 N+1 读库、无界任务队列和全库图片解码 |
| 实机和账户 | 真实 Windows 播放器与音频子进程、WASAPI/ASIO、USB 磁盘、MTP 和隔离远端账号分别验证。未覆盖的提供程序、设备或后端在能力表明确标为未开放 |
| 发布 | Windows x64、PowerShell 7、.NET 11。新目录执行 NativeAOT CLI 和 Release/x64 剪裁、ReadyToRun 发布，验证新 DLL、CLI 别名和 MSIX 管道。迁移按项目约定运行门禁，核验独立恢复、失败续做、复用原备份和同代重开 |

优先扩展 [AutomationCollectionRegression](../_tools/AutomationCollectionRegression/Program.cs)、[LibraryMigrationGate](../_tools/LibraryMigrationGate/Run.ps1) 和[隔离 MSIX 脚本](../_tools/LibraryMigrationGate/Msix.ps1)。推荐、分析、歌词、文件扫描、USB 及远程功能分别复用对应的 `_tools` 回归工程。测试包使用独立身份和临时库，结束后清理本次进程、注册、输出和日志，保留必要的计数和结论。

每期发布同步更新 `--help`、MCP 工具描述、[随包命令参考](../skills/sincerus-library/references/commands.md)、中英文 README、引导示例和实际工具数量。功能落地时再写 `docs/Changelog.md`。如有界面调整，保持 MVVM、编译期绑定和七种语言的独立资源键检查。若某动作未通过离线等价验证，按动作关闭独立路由并在能力查询中说明，不影响已通过的其他命令。
