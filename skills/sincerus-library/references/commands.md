# Sincerus 接口速查

MCP 读取 `structuredContent` 或同内容的 JSON 文本。CLI 输出 UTF-8 JSON（无参数或 `--help` 输出用法）。下表的参数名用于 MCP，CLI 改为双短横线加连字符形式，例如 `musicId` 对应 `--music-id`。所有调用可用 `mode` 选择 `auto`、`online`、`offline`，默认自动交接。传给 Shell 的数据用独立参数或标准输入。

播放器「设置 → 常规 → 曲库命令行访问」采用持续有效的三档权限：**数据库只读**（默认）、**数据库读写操作**（含原词导出、`lyrics audio-export` 音频路径导出及全部仅数据库修改/撤销/`library compact` 写入，拦截 `writeFile: true`）、**允许写入文件**（额外允许本地 FLAC / MP3 音频标签与同目录 `.lrc` / `_Translated.lrc` / `_Pronunciation.lrc` 歌词文件写回，覆盖时保留 `.bak` 原件）。单次授权配额 50,000 项 / 256 MiB。

| MCP | CLI 子命令 | 参数 |
| --- | --- | --- |
| library_status | library status | 无 |
| library_compact | library compact | 可选 dryRun（默认只读检查）、archiveExpired、pruneOrphans、vacuum（写入需二档及以上） |
| tracks_list | tracks list | 可选 search（匹配标题/艺术家/专辑/路径）、missing 逗号分隔、limit、cursor |
| lyrics_missing | lyrics missing | target、可选 limit、cursor |
| lyrics_export | lyrics export | musicId、target（已有译文时也返回 taskId，供显式覆盖或写文件使用） |
| lyrics_original_missing | lyrics original-missing | 可选 limit、cursor（只读可调用，不暴露路径，自动过滤已标记 `instrumental` 的曲目） |
| lyrics_audio_export | lyrics audio-export | musicId、可选 target（默认 zh-CN，须与预览及暂存相同）、prepare（auto\|always\|none，默认 auto；二档及以上，返回音频绝对路径、格式、时长、大小、taskId、发音设置 `pronunciationEnabled`/`pronunciationLanguages`，以及触发转码时的 preparedAudioPath/preparedFormat/preparedSizeBytes/transcoded；已标纯音乐时返回 state=`instrumental`） |
| batch_preview | batch preview | items、target |
| batch_stage | batch stage | batchId、frame、items、target |
| batch_seal | batch seal B | frames、planHash、提交设置 |
| batch_list | batch list | 可选 offset、limit，结果在 batch.batches |
| batch_show | batch show B | 可选 offset、limit |
| batch_status | batch status B | 无额外参数 |
| batch_apply | batch apply B | planHash |
| batch_resume | batch resume B | version、planHash |
| batch_pause / batch_cancel | batch pause B / batch cancel B | version |
| batch_undo_plan | batch undo-plan B | 可选 offset、onlyMusicId、onlyFields、提交设置 |
| batch_undo | batch undo B | planHash 取预演的 batch.undoHash、相同筛选及提交设置 |
| request_status | request status R | MCP 传 requestId |
| settings_list | settings list | 仅在线，一档及以上。可选 category（`general`\|`appearance`\|`lyrics`\|`desktopLyrics`\|`audio`\|`dsp`） |
| settings_get | settings get | 仅在线，一档及以上。CLI `<key>` 或 `--keys k1,k2`；MCP 传 keys 数组 |
| settings_set | settings set | 仅在线，二档及以上（默认允许）。CLI `<key> <value>` 或 `--input <file\|->`（JSON 对象），可选 `--dry-run`；MCP 传 values 对象、可选 dryRun |
| settings_reset | settings reset | 仅在线，二档及以上（默认允许）。CLI `<key>`、`--keys k1,k2` 或 `--category <cat>`（三选一），可选 `--dry-run`；MCP 传 keys 或 category（二选一）、可选 dryRun |

`B` 在 MCP 中是 `batchId`，`R` 是写请求的 `requestId`。每个批次写操作都传不同的稳定 `requestId`，限 1 至 80 个英文字母、数字、点、下划线或连字符。可用 GUID。保留完整摘要，避免调整原请求的字段顺序。批次头在 `batch.batch`，结果在 `batch.items`。提交设置为 `chunkSize`（1 到 16）、`commitMode`（默认 `chunked`，单块可选 `atomic`）、`onConflict`（默认 `pause`，部分恢复用 `skip-conflicts`，不能配合原子模式）。主动取消只停止尚未执行的部分。

## 建议格式

MCP 的 `items` 是对象数组。CLI 使用 `--input -`，标准输入每行一个 JSON 对象。以下仅展示结构，使用实际任务和证据替换。每个版本只提交一组字段、每种目标语言一份译轨。

```jsonl
{"musicId":17,"metadataRevision":7,"taskId":"来自 tracks list 的 track.taskId","fields":{"composer":"甲","year":"2004"},"evidence":"用户提供的该版唱片内页"}
{"musicId":29,"taskId":"来自 lyrics export 的 task.taskId","lines":[{"id":1,"text":"晨光"},{"id":2,"text":"开门"}]}
{"musicId":31,"taskId":"来自 lyrics audio-export 的 audio.taskId","lyrics":"[00:01.00]朝の光\n[00:05.00]扉を開けて","translation":"[00:01.00]晨光\n[00:05.00]开门","pronunciation":"[00:01.00]asa no hikari\n[00:05.00]tobira wo akete","evidence":"本地音频识别生成","writeFile":false}
{"musicId":32,"taskId":"来自 lyrics audio-export 的 audio.taskId","instrumental":true,"evidence":"本地音频实听确认为纯音乐"}
```

标签建议从 `data.items[].track` 取 ID、修订和摘要。补缺和普通纠正使用 `year,trackNumber,diskNumber,albumArtist,genre,composer,lyricist,conductor,catalogNumber`，所有值均为非空字符串，最长 256 字符。数字不含前导零，年份 1000 至 9999，曲序和碟序 1 至 9999。证据不超过 512 字符。译文从 `data.items[0].task.lines` 取原始唯一行号，文本非空且不含控制字符或左方括号；可额外传 `intent: "correct"` 覆盖已有译文，或在三档下传 `writeFile: true` 写入 `<stem>_Translated.lrc`。原词提案从 `lyrics audio-export` 的 `data.items[0].audio.taskId` 取任务摘要（`--prepare always` 可在小于 12 MiB 的 MP3 上也转码为更小的单声道 24 kHz 64 kbps MP3 以便识别），`lyrics` 需为合法 LRC/增强 LRC 且**仅放原语言正文（禁止混写译文或发音）**。若上下文已明确目标语言（如 `zh-CN`）且识别曲目为非目标语言，优先在同一提案中附带独立 `translation` 字段（时间戳须与 `lyrics` 对齐，容差 100 毫秒；错位返回 `translation_misaligned`），避免写入后立刻进入 `lyrics_missing`。`pronunciation` 为可选发音 LRC：**仅当** `audio.pronunciationEnabled` 为 `true` 且歌曲语言在 `audio.pronunciationLanguages` 内时才填写（时间戳须与 `lyrics` 对齐，容差 100 毫秒；否则分别返回 `pronunciation_not_needed` 或 `pronunciation_misaligned`）。预览成功返回 `would_write_lyrics`（含 `lyricsEdit.includesPronunciation` 与三档下的 `lyricsEdit.pronunciationFile`；`instrumental: true` 返回 `would_mark_instrumental`）；也支持 `intent: "correct"` 及三档 `writeFile: true`（导出 `<stem>.lrc`、可选 `<stem>_Translated.lrc` 与可选 `<stem>_Pronunciation.lrc`）。只改原词也须保持已有译文侧车可对齐。`translation_dependency` 表示本次原词改动会清除其他译文，请先核对并按授权处理依赖批次。确认无人声且用户授权打标时可提交 `instrumental: true`（仅写库，禁止同时传 `lyrics`/`translation`/`pronunciation`/`writeFile: true`）；后续若需改写为真实原词可传 `intent: "correct"`，撤销时同样使用 `onlyFields: "lyrics"`。导出、预览和暂存使用相同目标语言，例如 `zh-CN`。开启写权限后重新取基线。

## 纠正、分组与文件写回

```jsonl
{"musicId":17,"metadataRevision":8,"taskId":"来自 tracks list","intent":"correct","fields":{"year":"2006"},"evidence":"对应版本内页"}
{"musicId":19,"metadataRevision":3,"taskId":"来自 tracks list","intent":"regroup","fields":{"artist":"甲 / 乙"},"evidence":"专辑署名"}
{"musicId":22,"metadataRevision":4,"taskId":"来自 tracks list","intent":"correct","writeFile":true,"fields":{"genre":"Jazz"},"evidence":"已核实且用户明确要求写入文件"}
```

只读权限可不带 `taskId` 预演普通补缺，结果只判断库内值。实际暂存和高级预演都需要二档及以上权限下获取的任务号，并核对真实文件。每项使用自己的来源，标签从 `tracks_list` 取 `track.taskId`，译文从 `lyrics_export` 取 `task.taskId`。

`intent` 默认 `fill`。`regroup` 至少带一个分组字段，可用 `targetSongId` 指定兼容组，0 表示独立分组。通常省略并先核对 `edit.group`。不直接修改排除规则。未读曲目用 `readTags: true` 申请同时核对并导入完整六项。

- 二档「数据库读写操作」下，仅改数据库的 `correct`、`regroup`、`readTags` 直接执行并保留撤销记录；`writeFile: true` 返回 `file_write_disabled`。
- 三档「允许写入文件」下，支持本地 FLAC 或 MP3（512 MiB 内、常规非共享非链接文件），始终在同目录保留 `.bak` 原件用于撤销恢复。预演成功为 `would_edit`。
- 若历史遗留批次返回 `batch.approval=required` 或 `approval_required`，请用户在「设置 → 常规 → 曲库命令行访问 → 待审批的文件批次」下拉列表中审阅。

`batch.recovery=recovery_required` 表示业务提交已成功，文件清理待完成。可用 `request_status` 核对回执，等待播放器重开恢复，勿重新写入。`batch.recovery=cleanup_pending` 表示撤销已完成且曲库可用，播放器下次启动将重试核验 `.undo` 临时文件。检查原回执或子批次状态，不要再次撤销或手工删除文件。

撤销筛选中 `onlyFields` 是以逗号分隔的字段名，原词用 `lyrics`，译文用 `translation`。CLI 对应 `--only-music-id` 与 `--only-fields`。含文件或改组的计划每次推进一首，继续执行前重新核对状态。`file_changed`、`backup_changed`、`backup_missing`、`group_changed`、`ownership_changed` 均应保留后续修改并告知用户。

设置命令常见返回码：`online_required`（退出码 `4`，自动路由找不到播放器或传入了 `--mode offline`；显式 `--mode online` 找不到播放器时返回 `not_ready`）、`unknown_setting`（退出码 `2`，键不在白名单中）、`license_required`（退出码 `3`，对应 DSP 项受许可限制）。`settings set`/`reset` 会先全量校验，在 UI 线程依次应用后立即刷盘。设置命令不使用批次回执，写入响应丢失或保存失败时请先用 `settings get` 复核（`general.language` 返回 `restartRequired: true`）。

## PowerShell 7 示例

下例假定已从查询构造 `$items`，恰好包含一组标签和一份译文，目标及证据已核实，用户授权写入这一帧。每块 1 项，两次提交。PowerShell 5.1 与 7 在通过 `--input -` 管道传中文/日文 JSONL 前，都必须同时设置 `$OutputEncoding` 与 `[Console]::OutputEncoding` 为无 BOM 的 UTF-8。先查看预览并逐项确认 `would_fill` 或 `would_translate`，再执行暂存；执行 `batch apply` 前通过 `batch show` 核对非 ASCII 歌词和证据未出现乱码。示例各段独立检查输出，出错时停止。

```powershell
$cli = 'sincerus-cli.exe'
$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
& $cli library status
& $cli library compact --dry-run
& $cli settings list --category dsp
& $cli settings get appearance.theme
& $cli settings set dsp.targetLufs -14 --dry-run
& $cli settings reset --category dsp --dry-run
& $cli tracks list --search "专辑或目录关键词" --missing composer,year --limit 20
& $cli lyrics missing --target zh-CN
& $cli lyrics export --music-id 29 --target zh-CN
$lines = $items | ForEach-Object { ConvertTo-Json -InputObject $_ -Depth 10 -Compress }
$lines | & $cli batch preview --target zh-CN --input -
```

```powershell
$b = [guid]::NewGuid().ToString('N')
$stage = $lines | & $cli batch stage --batch-id $b --request-id "$b.f0" --frame 0 --target zh-CN --input - | ConvertFrom-Json
if ($stage.code -ne 'ok') { throw $stage.code }
$seal = & $cli batch seal $b --frames 1 --chunk-size 1 --plan-hash $stage.batch.batch.planHash --request-id "$b.seal" | ConvertFrom-Json
if ($seal.code -ne 'ok') { throw $seal.code }
& $cli batch show $b
```

```powershell
$applied = & $cli batch apply $b --plan-hash $seal.batch.batch.planHash --request-id "$b.apply" | ConvertFrom-Json
if ($applied.code -ne 'ok') { throw $applied.code }
$p = $applied.batch.batch
if ($p.state -eq 'applying') {
    & $cli batch resume $b --version $p.version --plan-hash $p.planHash --request-id "$b.next1"
}
& $cli batch status $b
```

提交后重新查询标签。`lyrics export` 对已存在的译文仅返回 `translation_present`，逐行文本需核对 `batch show` 的已封存建议和实际写入回执。CLI 译文独立写入 `LyricsTranslation` 表，播放时自动合成显示，并在歌曲信息/歌词页给出提示。只有用户授权撤销时才继续下面的步骤。

`batch show` 的 offset 按已返回的提案数推进。`batch undo-plan` 的 offset 按已查看的不同 ordinal 数推进，直到父批次的 next。这里衡量的是已执行提案数，一条提案可能有多个字段。撤销子批次仍按原 ordinal 显示，顺序反转。

```powershell
$review = & $cli batch undo-plan $b --chunk-size 1 | ConvertFrom-Json
if ($review.code -ne 'ok') { throw $review.code }
$review.batch.items
$more = & $cli batch undo-plan $b --chunk-size 1 --offset 1 | ConvertFrom-Json
if ($more.code -ne 'ok' -or $more.batch.undoHash -ne $review.batch.undoHash) { throw '请重新预演' }
$more.batch.items
```

核对两页均为 `eligible` 后发起撤销。若已部分提交、更多块或发生冲突，按实际进度调整，禁止照搬固定页数或不断重试同一块。

```powershell
$undo = & $cli batch undo $b --chunk-size 1 --plan-hash $review.batch.undoHash --request-id "$b.undo" | ConvertFrom-Json
if ($undo.code -ne 'ok') { throw $undo.code }
$child = $undo.batch.batch
if ($child.state -eq 'applying') {
    & $cli batch resume $child.batchId --version $child.version --plan-hash $child.planHash --request-id "$b.undo1"
}
& $cli batch show $child.batchId
& $cli batch status $b
```
