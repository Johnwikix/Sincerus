# Sincerus 接口速查

MCP 读取 `structuredContent` 或同内容的 JSON 文本。CLI 输出 UTF-8 JSON（无参数或 `--help` 输出用法）。下表的参数名用于 MCP，CLI 改为双短横线加连字符形式，例如 `musicId` 对应 `--music-id`。所有调用可用 `mode` 选择 `auto`、`online`、`offline`，默认自动交接。传给 Shell 的数据用独立参数或标准输入。

先运行 `sincerus-cli.exe capabilities --command "playlists get"` 或 `sincerus-cli.exe capabilities --available`。`read/export/write` 分别提供 70 / 79 / 151 个 MCP 工具，其中 126 个工具提供双模入口。适用限制见 onlineRequiredFor。`routes` 是支持的执行路径。`availableNow` 表示当前授权和路由是否可用，不保证目标、设备、授权许可或网络可用。未登记时只提供静态范围，`availableNow` 为 null。`library status` 的 `data.effectiveTier` 和 `capabilities.effectiveTier` 按本体授权计算，MCP 会话另有限制。仅显式请求 app start 或 playback play/start 的 --launch 才启动播放器，已发出的请求不会自动重发。

文件与图片查重、丢失文件分页检查可在包内 `LibraryAutomation/Checks` 临时目录保存加密的分页进度。每个会话最多 64 MiB，最多 16 个并发会话，6 小时后过期，由后续检查回收。续页请保持参数、库和授权不变。

播放器「设置 → 常规 → 命令行与 MCP 访问」采用持续有效的三档权限：**数据库只读**（默认）、**曲库与播放器管理**（可修改曲库、撤销更改、压缩数据库、导出原词和音频路径、导出或覆盖 M3U/M3U8 文件、删除远程歌单、控制播放、清理缓存和修改设置，拦截 `writeFile: true`）、**另可写入标签与歌词**（额外允许本地 FLAC / MP3 音频标签与同目录 `.lrc` / `_Translated.lrc` / `_Pronunciation.lrc` 歌词文件写回，覆盖时保留 `.bak` 原件）。单次授权配额 50,000 项 / 256 MiB。

智能歌单默认预演。`smart.planHash`、`smart.planToken` 和 `smart.expiresAt` 用于核对计划及截止时间。确认后在同一授权下保留原参数，追加 `--apply --plan-hash H --plan-token T --request-id R`。JSON 规则使用 `version=1`，单层 `all` 或 `any` 最多 16 条，`orderBy` 最多 3 条，`limit` 为 1–500。按版本筛选后，同歌只保留一个匹配版本。`daily` 以 UTC 零点为界。

```json
{"version":1,"all":[{"field":"genre","op":"contains","value":"Jazz"},{"field":"notPlayedDays","op":"gte","value":90}],"orderBy":[{"field":"lastPlayed","direction":"asc"}],"limit":50}
```

| MCP | CLI 子命令 | 参数 |
| --- | --- | --- |
| capabilities | capabilities | 双模，一档及以上。可选 command（如 "playlists get"）、available（CLI 用 --available）。只列出当前访问级别允许的动作 |
| library_status | library status | 无 |
| library_compact | library compact | 可选 dryRun（默认只读检查）、archiveExpired、pruneOrphans、vacuum（写入需二档及以上） |
| tracks_list | tracks list | 可选 search、missing、includeRemote、genre、artist、album、yearMin/yearMax、favorite、sourceId（0=仅本地）、format、minSampleRate、minBitDepth、limit、cursor（在线/离线双模） |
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
| batch_pause | batch pause B | version |
| batch_cancel | batch cancel B | version |
| batch_undo_plan | batch undo-plan B | 可选 offset、onlyMusicId、onlyFields、提交设置 |
| batch_undo | batch undo B | planHash 取预演的 batch.undoHash、相同筛选及提交设置 |
| request_status | request status R | MCP 传 requestId |
| settings_list | settings list | 双模，一档。可选 category（general、appearance、lyrics、desktopLyrics、audio、dsp）。返回约束、默认值、offlineRead、offlineWrite、restartRequired 和 licenseStatus |
| settings_get | settings get | 双模，一档。CLI `<key>` 或 --keys k1,k2，MCP 传 keys，最多 64 键。在线默认 live，离线默认 saved。--view saved 可在两端读取已保存值，缺失或不可用时看 unavailableReason |
| settings_set | settings set | 部分双模，二档。CLI `<key>` `<value>` 或 --input F（JSON 对象，- 表示 stdin），MCP 传 values，最多 32 键。先用 dryRun 预演，离线仅可写 general.defaultEntry 和 general.defaultPlayList |
| settings_reset | settings reset | 部分双模，二档。CLI `<key>`、--keys k1,k2、--category C 三选一。MCP 传 keys 或 category。可先用 dryRun。离线使用与 set 相同的白名单，混合请求整批拒绝并返回 blockingKeys |
| playlists_list | playlists list | 双模，一档及以上（隐藏本地 M3U8 来源路径）。可选 search、offset、limit（1..500） |
| playlists_get | playlists get \<playlistId\> | 双模，一档及以上（隐藏本地 M3U8 路径）。playlistId，可选 offset、limit（1..500） |
| playlists_create | playlists create | 双模，二档及以上，无批次撤销。name，可选 musicIds、pinCueTracks |
| playlists_rename | playlists rename \<playlistId\> | 双模，二档及以上，无批次撤销。playlistId、name |
| playlists_delete | playlists delete \<playlistId\> | 双模，二档及以上，无批次撤销。仅删本地并解绑远程 |
| playlists_reorder | playlists reorder | 双模，二档及以上，无批次撤销。playlistIds（置前，其余保持原序） |
| playlists_add_tracks | playlists add-tracks \<playlistId\> | 双模，二档及以上，无批次撤销。playlistId、musicIds，可选 position（0-based）、pinCueTracks |
| playlists_remove_tracks | playlists remove-tracks \<playlistId\> | 双模，二档及以上，无批次撤销。playlistId，entryIds 和/或 musicIds（至少其一） |
| playlists_reorder_tracks | playlists reorder-tracks \<playlistId\> | 双模，二档及以上，无批次撤销。playlistId、entryIds（置前，其余保持原序） |
| playlists_export_m3u8 | playlists export-m3u8 \<playlistId\> | 双模，二档及以上。默认返回 UTF-8 `#EXTM3U` 正文；可选 outputPath（限 `.m3u8`/`.m3u` 且无重解析点）、overwrite |
| playlists_import_m3u8 | playlists import-m3u8 | 双模，可扫描新媒体、恢复缺失项、展开独立 CUE 和核验远程完整缓存，不下载列表中的 URL。二档及以上，无批次撤销。文件模式（path + 可选 onConflict skip\|replace）或文本模式（name + content/CLI `--input` + 可选 baseDirectory）二选一 |
| playlists_remote_list | playlists remote-list | 双模，一档及以上。可选 sourceId（返回脱敏同步源摘要、不透明 `accountKey` 摘要与本地/远程歌单对照；并返回 snapshotToken，不自动注册账号） |
| playlists_remote_pull | playlists remote-pull | 双模，二档及以上，无批次撤销。sourceId、remoteGuids，可选 accountKey |
| playlists_remote_publish | playlists remote-publish \<playlistId\> | 双模，二档及以上，无批次撤销。playlistId、sourceId |
| playlists_remote_bind | playlists remote-bind \<playlistId\> | 双模，二档及以上，无批次撤销。playlistId、sourceId、remoteGuid，可选 chosenName |
| playlists_remote_detach | playlists remote-detach \<playlistId\> | 双模，二档及以上，无批次撤销。playlistId、sourceId，可选 remoteGuid、accountKey |
| playlists_remote_delete | playlists remote-delete \<playlistId\> | 双模，二档及以上，无批次撤销。playlistId、sourceId、remoteGuid，离线必须 network=allow、accountKey 和 snapshotToken。预演后再加 apply、planHash、planToken、requestId 登记意图。旧版在线无快照调用直接登记 |
| playlists_remote_sync | playlists remote-sync | 双模，二档及以上。sourceId（需开启歌单同步），可选 push（会触发该源同步周期，可能一并推进收藏/播放待同步项） |
| playback_status | playback status | 仅在线，一档及以上。返回播放状态、规格摘要（无路径）、进度、音量、模式与队列概要 |
| playback_queue_list | playback queue-list | 仅在线，一档及以上。可选 offset、limit（1..500） |
| playback_control | playback play\|pause\|toggle\|next\|previous | 仅在线，二档及以上。MCP 传 action。仅 play 可显式传 --launch（MCP launch=true）后台启动，与 --mode offline 冲突 |
| playback_seek | playback seek \<ms\> | 仅在线，二档及以上。positionMs（自动夹紧到时长） |
| playback_volume | playback volume \<0-100\> | 仅在线，二档及以上。volume |
| playback_mode | playback mode \<mode\> | 仅在线，二档及以上。playMode（`single`\|`list`\|`random`\|`repeat-off`\|`no-repeat`） |
| playback_start | playback start | 仅在线，二档及以上。`musicId`、`playlistId`（可选 `startEntryId`）、`album`、`artist` 四选一。可显式传 --launch（MCP launch=true）后台启动，与 --mode offline 冲突 |
| playback_queue_add | playback queue-add | 仅在线，二档及以上。`musicIds`，可选 `insertMode`（`next`\|`end`）或 0-based `position`（互斥） |
| playback_queue_remove | playback queue-remove | 仅在线，二档及以上。`queueEntryIds`（唯一正整数数组） |
| playback_queue_reorder | playback queue-reorder | 仅在线，二档及以上。`queueEntryIds`（置前，其余保持原序） |
| playback_queue_clear | playback queue-clear | 仅在线，二档及以上。清空当前队列并暂停播放，包括正在缓冲的曲目。`queue_cleared_pause_unconfirmed`（退出码 5）表示队列已清空、暂停未确认。`playback.removedCount` 是已清除的条数，`playback.status` 是回执时的状态。先查播放状态，必要时只重试暂停 |
| stats_summary | stats summary | 双模，一档及以上。可选 `range`（`7d`\|`30d`\|`90d`\|`365d`\|`all`）或 `from`/`to`（`YYYY-MM-DD`，互斥）、`topN`（1..50） |
| stats_report | stats report | 双模，一档及以上。`year`（2000..2100），可选 `month`（1..12） |
| stats_history | stats history | 双模，一档及以上。可选 `from`、`to`、`musicId`、`offset`、`limit`（1..200） |
| stats_unplayed | stats unplayed | 双模，一档及以上。可选 `olderThanDays`、`genre`、`yearMin`、`yearMax`、`includeRemote`、`offset`、`limit`（1..200） |
| stats_audio_profile | stats audio-profile | 双模，一档及以上。可选 `includeRemote`（按格式、音质档位、声道、流派、年代聚合） |
| favorites_list | favorites list | 双模，一档及以上。可选 `search`、`includeRemote`、`offset`、`limit`（1..500） |
| favorites_add | favorites add | 双模，二档及以上。`musicIds`（按 `SongId` 去重并同步 Last.fm/远程） |
| favorites_remove | favorites remove | 双模，二档及以上。`musicIds` |
| favorites_reorder | favorites reorder | 双模，二档及以上。`musicIds`（置前，其余保持原序） |
| favorites_export_m3u8 | favorites export-m3u8 | 双模，二档及以上。默认返回 `#EXTM3U` 正文；可选 `outputPath`（限 `.m3u8`/`.m3u` 且无重解析点）、`overwrite` |
| favorites_import_m3u8 | favorites import-m3u8 | 双模，二档及以上。`path`（默认仅预览，传 `apply: true` 应用） |
| versions_list | versions list | 双模，一档及以上。可选 `minVersions`（默认 2）、`search`、`offset`、`limit`（1..200） |
| versions_get | versions get \<songId\> | 双模，一档及以上。`songId` 或 `musicId` 二选一（隐藏本地路径） |
| versions_set_preferred | versions set-preferred \<songId\> | 双模，二档及以上。`songId` 或 `musicId` 二选一，`preferredMusicId` 或 `clear: true` 二选一 |
| shaders_list | shaders list | 双模，一档。列出内置与社区着色器，离线显示保存的选择和 runtimeStatus=unknown。在线二档可读取 rootDirectory |
| shaders_get | shaders get \<shaderId\> | 双模，一档。详情、选项与参数。离线使用保存的参数和声明的默认值 |
| shaders_diagnostics | shaders diagnostics | 默认实时，一档。--static（MCP static=true）在两端校验清单、资源边界、参数和已记录的隔离状态。静态 ManifestValid 不代表编译或 GPU 可用 |
| shaders_reload | shaders reload | 仅在线，二档及以上。强制全量重扫与重编译社区着色器插件 |
| shaders_select | shaders select \<shaderId\> | 仅在线，二档及以上。仅允许切换至 `Ready` 状态着色器（拒绝绕过 TDR 隔离） |
| shaders_set_params | shaders set-params \<shaderId\> | 仅在线，二档及以上。CLI `--param k=v` 或 `--input <file\|->`；MCP 传 `params` 数字映射 |
| shaders_reset_params | shaders reset-params [shaderId] | 仅在线，二档及以上。省略 `shaderId` 默认活动着色器；可选 `keys` 指定重置键 |
| tracks_get | tracks get | 双模，一档。musicId。二档和 MCP export 可加 includePath，仅返回已验证本地路径。tagState=not_loaded 表示扩展标签未读，lyricsStatus 仅反映数据库。浏览默认所有登记源，sourceId=0 限本地 |
| albums_list | albums list | 双模，一档。可选 search、artistKey、sourceId。按精确专辑名合并来源。以下列表及体检通过 limit（默认 50，1–200）、cursor 续读，保留原参数，直至 catalog.cursor 消失 |
| albums_get | albums get K | 双模，一档。albumKey 或精确 name。返回分盘统计、总时长毫秒及标签分歧。缺号仅计已观察区间，未知轨号单列 |
| albums_tracks | albums tracks K | 双模，一档。albumKey 或精确 name。按盘轨列代表版本，allVersions 展开版本。键绑定原来源范围，不能换源使用 |
| artists_list | artists list | 双模，一档。可选 search、sourceId。按已保存分隔符拆分，同曲署名去重。修改分隔符后重新获取 artistKey |
| artists_get | artists get K | 双模，一档。artistKey 或精确 name。返回参与统计、发行年份范围、头像状态和可定制性 |
| artists_albums | artists albums K | 双模，一档。artistKey 或精确 name。matchedCount 为该艺人参与的歌曲数 |
| artists_tracks | artists tracks K | 双模，一档。artistKey 或精确 name。仅返回署名命中的歌曲。CLI 精确名称用 --name N 代替 K |
| folders_list | folders list | 双模，一档。可选 sourceId，传 parent 目录键列直接子目录。不扫描磁盘，外部导入为虚拟根 |
| folders_tracks | folders tracks K | 双模，一档。folderKey 或精确 name，重名只返回 candidateKeys。recursive 包含子目录 |
| duplicates_list | duplicates list | 双模，一档。method=tags 比较规范化标题、专辑和固定署名集合。bytes 按大小筛选本地整文件后流式比对，不把共享音源的 CUE 分轨判作相同文件。includeGrouped 含同组版本。每组最多列 100 项，绝不自动合并。空页也需按 catalog.cursor 续读。bytes 与 covers_duplicates 在包内使用加密临时检查文件（每次最多 64 MiB，共 16 个会话）。完成后删除，未续读的会话 6 小时过期，后续检查回收。授权变化或候选身份失效时重新发起检查 |
| tracks_missing_files | tracks missing-files | 双模，一档。默认只看已标记文件，verifyLocal 明确探测本地音源，按共享路径合并 CUE 分轨。多页检查沿用 6 小时临时会话，空页也要按 catalog.cursor 续读 |
| playlists_broken | playlists broken | 双模，一档。可选 playlistId。按 entryId 报告不可用原因，alternativeMusicId 仅作候选，原固定版本保持不变 |
| library_doctor | library doctor | 双模，一档。scope=quick 检查 version、pending、orphans、preferred、metadata、playlists、expired。full 增加 integrity、files、cache，后两项分块读取。checks 接受上述子集（MCP 数组、CLI 逗号分隔）。检查每页 catalog.health 与 checks，发现问题仍返回 ok。二档与 MCP write 可加 asJob、requestId 持久执行 |
| covers_get | covers get | 双模，一档。musicId。二档和 MCP export 可加 export，返回最长边 256 像素的 PNG 缩略图 art.thumbnailPng（Base64） |
| covers_missing | covers missing | 双模，一档。可选 sourceId、minEdge、limit、cursor。区分未缓存、未检查、解码失败、确认缺失和短边不足。art.cursor 存在时继续翻页，包括空页 |
| covers_duplicates | covers duplicates | 双模，一档。可选 scope（albums 跨专辑，tracks 包含同专辑）、limit、cursor。按图片字节核验复用候选，每组最多列 24 个 musicId，计数含整组。首次固定版本和专辑清单，沿用 duplicates_list 的临时检查会话，6 小时内沿 art.cursor 依次续读，遇到空页也继续。每页最多核验 32 个图片键、读取 48 MiB，art.checkedFiles 和 art.readBytes 表示本页进度。扫描完成后再分组，结果页不重读图片。游标失效时重新开始 |
| covers_set | covers set | 双模，二档，默认预演。musicId、input（绝对本地 JPEG/PNG 路径，最多 16 MiB、6400 万像素）。仅改此版本显示，保留音频与服务器图片。原参数加 apply、art.planHash 对应的 planHash、planToken 和 requestId 提交 |
| covers_reset | covers reset | 双模，二档。musicId，预演和提交同 covers_set，仅清除手动覆盖 |
| artists_image_get | artists image-get | 双模，一档。artistKey，仅读取已有头像，不联网 |
| artists_image_missing | artists image-missing | 双模，一档。可选 limit、cursor。列出缺失、失败、暂缓获取、禁用或不可自定义的艺人。沿 art.cursor 继续 |
| artists_image_set | artists image-set | 双模，二档。artistKey 或唯一 artist，另传 input。图片限制、预演和提交同 covers_set，保留自动缓存 |
| artists_image_reset | artists image-reset | 双模，二档。artistKey 或唯一 artist。预演和提交同 covers_set，不允许修改未知艺人或 Various Artists |
| library_backups | library backups | 双模，一档。kind 为 manual、migration 或 all，默认 manual。返回 jobs.backups 摘要，verified 为创建时已核验且大小和时间未变，迁移备份标记 not_rechecked |
| library_backup | library backup | 双模，二档。必须提供 requestId，label 最多 120 字，作为清单说明。固定在独立受管目录生成主库副本，含敏感元数据。音频、独立图片、外部歌词、凭据及分析缓存另行保管。无覆盖恢复命令 |
| jobs_list | jobs list | 双模，二档，MCP write。按创建时间和 ID 倒序。可按 kind（doctor、backup、convert、devices-scan、devices-sync、scan-local、scan-remote、analysis-retry）和 state 过滤。与备份列表、任务明细共用 limit 1–200（默认 50）及 jobs.cursor 翻页 |
| jobs_get | jobs get J | 双模，二档，MCP write。jobId 来自 jobs.jobId。返回 jobs.job 的状态、版本、阶段和已提交位置，jobs.items 是逐项结果，包括体检、备份 ID、扫描和传输详情 |
| jobs_cancel | jobs cancel J | 双模，二档，MCP write。传 jobId、requestId，canceling 表示等待当前单元收尾。已完成项保留。取消、恢复和回执查询还须满足原任务所需档位 |
| jobs_resume | jobs resume J | 双模，二档，MCP write。传 jobId、version 和新 requestId。只恢复 paused 或 interrupted。体检恢复时先复核权限，按原凭据校验已提交位置后重新签发续页凭据 |
| analysis_get | analysis get | 双模，一档。musicId 查版本，discovery.enabled 与 track.state 分开。仅检查已提交特征，不打开分析开关。cache_unavailable 表示未知 |
| analysis_missing | analysis missing | 双模，一档。可选 state（missing、stale、failed、unsupported）、sourceId、limit（1–200，默认 50）、cursor。计数为本页已检查版本，空页也应按 discovery.cursor 续读 |
| analysis_retry | analysis retry | 双模，二档和 MCP write。必填 requestId。仅重试受理时已失败的版本一轮，返回 accepted、disabled、already_queued 或 no_failures。在线查 maintenance analysis-status。离线受理后按 jobs.jobId 查 jobs get，每页汇总完成数和失败、跳过的 musicId。远程版本仅使用完整缓存 |
| recommend_similar | recommend similar | 双模，一档。musicId 按校准余弦找相似版本，排除同歌。无种子特征返回 analysis_missing，仅显式 fallback=tags 时改按标签。推荐均支持 limit（1–100，默认 50）、sourceId、favorite、excludePlayedDays，不写曝光，不联网 |
| recommend_personal | recommend personal | 双模，一档。batch 默认 0。沿用首页候选和多样性规则，单独选择主列表。仅在线且当前账号内存缓存有效时使用社区数据。看 discovery.signalsUsed、signalsUnavailable 和 isColdStart |
| recommend_rediscover | recommend rediscover | 双模，一档。olderThanDays 默认 90，只重听曾有效播放的歌曲。无历史时为空 |
| recommend_explain | recommend explain | 双模，一档。musicId 指定待解释版本，可选 seedMusicId 解释相似性，否则解释个性化。可传 discovery.contextToken 复用上次排序的时点和筛选，输入变化返回 context_changed。score 为排序依据 |
| playlists_generate | playlists generate | 双模，一档预演，二档和 MCP write 可提交。name 必填，可组合 genre、minBitDepth、notPlayedDays、sourceId、favorite 或使用 input 指定本地 UTF-8 JSON 规则文件（≤64 KiB）。limit 1–500，默认 50，文件和参数只能指定一次。dynamic 保存规则，schedule 可选 manual（默认）、on-library-change、daily |
| playlists_rule_get | playlists rule-get | 双模，一档。playlistId。查看保存的规则、ruleVersion、materializedHash、lastRun、nextTrigger 和 pauseReason |
| playlists_rule_set | playlists rule-set | 双模，二档计划。playlistId、input，可选 schedule。仅修改已有动态歌单，保留仍匹配的 entryId。返回增减、保留、移位和版本替换数 |
| playlists_refresh | playlists refresh | 双模，二档计划。playlistId。按预演时点重算并差量更新，无条目变化时保持歌单修订。自动更新只在播放器运行且写授权有效时执行。手动编辑或远端绑定后暂停 |
| playlists_rule_detach | playlists rule-detach | 双模，二档计划。playlistId。删除规则，保留歌单、条目、音频和远端内容 |
| app_status | app status | 一档，仅读取状态、自动化及引擎就绪标记。证据不足时返回 unknown |
| app_start | app start | 二档，启动同包播放器。background 后台不抢焦点，waitMs 1–60000，默认 15000。已运行时不改变可见性 |
| app_quit | app quit | 二档，正常关闭并等待资源释放，waitMs 同上。编辑器占用时拒绝，超时核对 app status |
| output_devices | output devices | 一档实时，可选 backend=wasapi/asio。返回短期 deviceId、代次、名称及默认标志 |
| output_current | output current | 一档实时，分别返回请求配置、实际设备、传输、流及共享混音格式。未开流时无实际格式 |
| output_diagnostics | output diagnostics | 一档实时，列出采样率、证据来源和未知项 |
| output_select | output select | 二档实时，deviceId，可选 outputMode=shared/exclusive-event/exclusive-push/asio、dryRun。可能重开音频流 |
| dsp_presets | dsp presets | 一档双模，快速预设、场景均衡及适用声道，离线仅反映已保存值 |
| dsp_preset_apply | dsp preset-apply | 二档实时，id 或唯一 name，可选 dryRun，返回均衡、声场和压限变化 |
| dsp_correction_list | dsp correction-list | 一档双模，可选 deviceId，列出曲线、IR 可用性及绑定，隐藏文件路径 |
| dsp_correction_apply | dsp correction-apply | 二档实时，id 或唯一 name，可选 deviceId、dryRun。指定设备时仅更新绑定 |
| dsp_bypass | dsp bypass | 二档实时，enabled=true 旁路，同时保留模块偏好，可选 dryRun。位流可强制旁路 |
| lyrics_get | lyrics get | 二档 export，musicId，可选 target、view（original 或默认 composed）。返回有序毫秒时间轴，resolution=partial 表示缺少更高优先级来源 |
| lyrics_sources | lyrics sources | 一档，musicId。仅列本地可验证的来源、优先级、共享范围及缺失原因 |
| lyrics_translations | lyrics translations | 一档，musicId。仅列语言、来源、绑定有效性、手动覆盖和抑制状态 |
| lyrics_validate | lyrics validate | 一档，musicId，可选 target。按行检查时间、字级区间及译文对齐 |
| lyrics_mismatched | lyrics mismatched | 一档，可选 sourceId、limit（默认 50，最多 200）、cursor，空页有 cursor 时继续 |
| lyrics_offset | lyrics offset | 二档 write 计划，musicId、ms（有符号整数），可选 scope（默认 all、original、translation、pronunciation）、target、writeFile。越界或破坏对齐只预演 |
| lyrics_export_lrc | lyrics export-lrc | 二档 export，musicId，可选 target、layout（默认 original、bilingual、separate）。三档 write 可加 output（本地 .lrc）、overwrite、requestId，独立布局按轨输出，外部导出不支持批次撤销 |
| lyrics_import | lyrics import | 二档 write 计划，musicId、input（本地 LRC、TTML、KRC、QRC，最多 512 KiB）。可选 track（默认 original、translation 需 target、pronunciation）、intent（默认 fill，已有内容须 correct）、writeFile。只提交可无损保存的 LRC |
| lyrics_romanize | lyrics romanize | 二档 export 预演，musicId，可选 language（mandarin、cantonese、japanese、korean）。遵守发音开关和语言设置，保护已有发音。write 提交。歌词计划提交时重传原参数并加 apply、planHash、planToken、requestId，三档 writeFile 需在预演时指定，提交后按 lyric.batchId 撤销 |
| convert | convert | 双模。二档 export 预演，三档 write 执行。按 musicId 或 musicIds / playlistId 选择本地音频 |
| devices_list | devices list | 一档。列出传输设备，MTP 需本体在线 |
| devices_scan | devices scan | 二档 write。deviceId、requestId，更新设备索引 |
| devices_sync_preview | devices sync-preview | 二档 export。deviceId、musicIds 或 playlistId，返回增量传输计划 |
| devices_sync | devices sync | 三档 write。相同业务参数加 apply、planHash、planToken、requestId |
| maintenance_sources | maintenance sources | 双模，一档。脱敏目录、歌曲数、来源与最后扫描时间。离线 snapshot 为 true，省略活动扫描进度 |
| maintenance_scan_status | maintenance scan-status | 双模，一档。在线返回实时进度。离线显示活动任务数，不推断忙闲 |
| maintenance_scan_trigger | maintenance scan-trigger | 二档及以上，`folderId` 扫描已登记的本地根，`scope=local` 合并嵌套根。双模返回入队字段和 jobs.jobId，可传 requestId 去重。独立执行必须从 `scope`（`local`\|`remote`\|`all`）、`folderId`、`sourceId` 中选一，远程扫描在独立执行或携带 requestId 时需 `network=allow` 和受支持的来源 |
| maintenance_sync_status | maintenance sync-status | 双模，一档。可选 sourceId。离线须加 view=saved，只看上次记录 |
| maintenance_sync_issues | maintenance sync-issues | 双模，一档。可选 sourceId、limit（1..200）、cursor。返回各项 revision |
| maintenance_sync_resolve | maintenance sync-resolve | 双模，二档及以上。离线须加 ifRevision，accepted 表示已登记决议。另传 `sourceId`、`issueId`、`resolution`（`keep-local`\|`use-remote`\|`retry`） |
| maintenance_analysis_status | maintenance analysis-status | 仅在线，一档及以上。返回当前音频分析进度快照 |
| maintenance_cache_stats | maintenance cache-stats | 双模，一档。WebDAV 包含远程音频，总量只计一次，uncounted 给出未完整计入的范围 |
| maintenance_cache_trim | maintenance cache-trim | 部分双模，二档。cli-audio 可离线清理，支持 dryRun 预演和跳过占用项。audio 与 all 仅在线，all 只清远程和 CLI 音频。可选 `scope`（`audio`\|`cli-audio`\|`all`，默认 `all`） |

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

- 二档「曲库与播放器管理」下，仅改数据库的 `correct`、`regroup`、`readTags` 直接执行并保留撤销记录；`writeFile: true` 返回 `file_write_disabled`。
- 三档「另可写入标签与歌词」下，支持本地 FLAC 或 MP3（512 MiB 内、常规非共享非链接文件），始终在同目录保留 `.bak` 原件用于撤销恢复。预演成功为 `would_edit`。

`batch.recovery=recovery_required` 表示业务提交已成功，文件清理待完成。可用 `request_status` 核对回执，等待播放器重开恢复，勿重新写入。`batch.recovery=cleanup_pending` 表示撤销已完成且曲库可用，播放器下次启动将重试核验 `.undo` 临时文件。检查原回执或子批次状态，不要再次撤销或手工删除文件。

撤销筛选中 `onlyFields` 是以逗号分隔的字段名，原词用 `lyrics`，译文用 `translation`。CLI 对应 `--only-music-id` 与 `--only-fields`。含文件或改组的计划每次推进一首，继续执行前重新核对状态。`file_changed`、`backup_changed`、`backup_missing`、`group_changed`、`ownership_changed` 均应保留后续修改并告知用户。

设置命令不使用批次回执。在线修改会校验整组，在 UI 线程应用并刷盘。离线写入核对配置身份和内容后原子替换，保留未知字段，返回 revision 和 effectiveAt=next_start。响应丢失时用 settings get --view saved 复核。遇到 online_required 核对阻断键和视图，unknown_setting 表示该键不在白名单中，license_required 表示受限音频或 DSP 项需要许可。损坏的文件不得覆盖。

歌词修改先预演。确认共享范围、原文来源和翻译影响后，以同一参数带回 planHash、planToken、唯一 requestId 和 apply。用 batch undo-plan 检查可撤销项。写回同目录文件需要三档，已被修改的文件和共享音源不能强制覆盖。

## 播放列表、M3U8 与远程同步歌单

本地歌单、收藏、首选版本和 M3U8 支持在线与离线。`playlists import-m3u8` 可读取本地音频标签和内嵌歌词、展开 CUE 文件并重新核对分轨区间。找不到源或无法核实版本时保留未解析项。同一文件再次导入会尝试修复缺失项，并保留用户调整过的顺序。

- 在二档及以上用 MCP `write` 或 CLI 预演和修改。纯正文导出允许 MCP `export`。新增的三个参数均可选，旧调用保留原有默认行为。关系修改没有批次撤销。
- 传 `--dry-run`（`dryRun: true`）预演，`favorites import-m3u8` 仍默认为预演，应用时单独传 `--apply`。保留业务参数，用 `--if-revision`（`ifRevision`）传回预演的 `revision`。列表修订适用于建单和重排歌单，单个歌单编辑用 `playlists get`，收藏编辑用 `favorites list`，切换版本用 `versions get`。文件传输使用该操作自身的预演修订。冲突返回 `state_conflict`，需要重新读取。
- 实际写入传 `--request-id`（`requestId`）。ID 与批次共用 1 到 80 位字母、数字或 `._-`，每次新操作分配新 ID。同 ID 同参数会返回原回执，不同参数返回 `request_reused`。用 `request status ID` 查询，回执保留 30 天。没有 ID 时先读取目标。已提交的文件重试不会覆盖后续编辑，未确认的发布返回 `outcome_unknown`，请核对原文件。
- `publication=next_start` 表示已入库，待本体重新加载。收藏的 `syncState` 为 `disabled`、`pending` 或 `needs_review`，本地结果不代表远端已确认。

- **权限**：`playlists list`、`playlists get`、`playlists remote-list` 与 `tracks list --include-remote` 支持一档只读（但隐藏 `m3u8SourcePath`/`m3u8Path` 磁盘路径）；其余全部写操作与 `export-m3u8`（正文含曲目路径）均要求二档及以上。
- **顺序语义**：`playlists list` 按 `sortOrder` 升序返回；`playlists get` 按 0-based `position`（底层 `[Order]` 降序）返回。`reorder` / `reorder-tracks` 只需传入要置前的 ID 序列，其余项自动保持相对顺序跟在后面。
- `playlists get` 的 `musicId` 保留原始关联，`requestedMusicId` 表示固定版本。`resolvedMusicId` 对应当前显示和导出的版本。精确播放用 `playback start --music-id <resolvedMusicId>`。`isUnavailable=true` 时省略 `resolvedMusicId`，导出时保留已有的 M3U8 原条目。
- **添加与去重**：`add-tracks` 默认按 `SongId` 去重（跳过项在 `skippedMusicIds`，不存在/已解绑/CUE 容器在 `invalidMusicIds`）；对 CUE 分轨可传 `pinCueTracks: true` 固定版本。`position` 省略时追加至末尾。
- **M3U8 导入导出**：`export-m3u8` 不传 `--output` 时直接返回 `#EXTM3U` 正文；传 `--output` 时仅允许已存在且无重解析点父目录下的 `.m3u8`/`.m3u` 路径，覆盖需显式 `--overwrite`（否则返回 `file_exists`）。`import-m3u8` 文件模式（`--path`）复用增量导入与去重逻辑，文本模式（`--name` + `--input <file|->`）直接创建新歌单并可用 `--base-dir` 解析相对路径。
- 离线获取实时远程列表、拉取、绑定、删除、主动同步和远程扫描需要显式授权联网（CLI --network allow，MCP network=allow）。只使用已登记且启用的来源。发布只登记 pending 意图，解绑不会删除远程列表。同步返回 pending 且 outcome=Partial 时仍需稍后回读核对，遇到限流请等待后再查询。
- **远程联动与主动操作**：本地新建/重命名/删歌/增删曲目自动维护 `RemoteSync` 记录并通知同步服务。`delete` 仅删除本地歌单并解绑远程；需同步删除远端请调用 `remote-delete`（要求 `remoteGuid`）。远程常见返回码：`remote_auth_required`/`remote_forbidden`（退出码 `3`）、`remote_connection_failed` / `remote_rate_limited`（`4`）、`remote_account_changed`/`remote_source_unavailable`/`remote_rejected`/`playlist_not_found`/`file_exists`（`5`）、`invalid_m3u8`（`2`）。

```powershell
& $cli tracks list --include-remote --search "jazz" --limit 20
& $cli capabilities --available
& $cli playlists list
& $cli playlists create --name "深夜爵士" --music-ids 12,34,56
& $cli playlists get 5 --offset 0 --limit 100
& $cli playlists add-tracks 5 --music-ids 78 --position 0
& $cli playlists reorder-tracks 5 --entry-ids 104,101
& $cli playlists export-m3u8 5 --output "D:\Music\jazz.m3u8" --overwrite
& $cli playlists import-m3u8 --path "D:\Music\jazz.m3u8" --on-conflict replace
Get-Content -Raw -Encoding UTF8 "D:\Music\jazz.m3u8" | & $cli playlists import-m3u8 --name "导入测试" --input -
& $cli playlists remote-list
& $cli playlists remote-list --source-id 1
& $cli playlists remote-sync --source-id 1 --push
& $cli playback status
& $cli playback queue-list --limit 50
& $cli playback start --playlist-id 5
& $cli playback volume 35
& $cli playback mode random
& $cli stats summary --range 30d --top-n 10
& $cli stats report --year 2026 --month 12
& $cli stats unplayed --older-than-days 180 --genre "Jazz" --limit 30
& $cli stats audio-profile --include-remote
& $cli tracks list --genre "Jazz" --year-min 1950 --year-max 1970 --format flac --min-bit-depth 24
& $cli favorites list --limit 50
& $cli favorites add --music-ids 12,34
& $cli favorites export-m3u8 --output "D:\Music\favorites.m3u8" --overwrite
& $cli versions list --min-versions 2
& $cli versions get 15
& $cli versions set-preferred 15 --preferred-music-id 42
& $cli shaders list
& $cli shaders diagnostics
& $cli shaders reload
& $cli shaders select builtin:fluid
& $cli shaders set-params custom:my-shader --param speed=1.2 --param intensity=0.8
& $cli shaders reset-params custom:my-shader --keys speed
& $cli maintenance sources
& $cli maintenance scan-status
& $cli maintenance scan-trigger --scope local --mode offline --request-id scan.001
& $cli analysis retry --mode offline --request-id retry.001
& $cli jobs get <jobId>
& $cli maintenance scan-trigger --scope remote --mode online
& $cli maintenance sync-status
& $cli maintenance sync-issues
& $cli maintenance analysis-status
& $cli maintenance cache-stats
& $cli maintenance cache-trim --scope cli-audio
```

## PowerShell 7 示例

下例假定已从查询构造 `$items`，恰好包含一组标签和一份译文，目标及证据已核实，用户授权写入这一帧。每块 1 项，两次提交。PowerShell 5.1 与 7 在通过 `--input -` 管道传中文/日文 JSONL 前，都必须同时设置 `$OutputEncoding` 与 `[Console]::OutputEncoding` 为无 BOM 的 UTF-8。先查看预览并逐项确认 `would_fill` 或 `would_translate`，再执行暂存；执行 `batch apply` 前通过 `batch show` 核对非 ASCII 歌词和证据未出现乱码。示例各段独立检查输出，出错时停止。

```powershell
$cli = 'sincerus-cli.exe'
$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
& $cli library status
& $cli library compact --dry-run
& $cli settings list --category dsp
& $cli settings get appearance.theme --view saved
& $cli settings set general.defaultEntry Home --mode offline --dry-run
& $cli shaders diagnostics --static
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

### 转换与设备传输

- `convert` 传 `musicId + output`，或 `musicIds / playlistId + outputDir`。一次最多 500 个本地版本，目录须已存在。必填 `format=wav|flac|alac|mp3|aac|ogg|opus`，AAC/ALAC 输出 .m4a。有损格式默认 320 kbps，OGG 的 96/128/160/192/224/256/320 kbps 映射到质量 2/4/5/7/8/8/9。`metadata=preserve|basic|none` 默认 preserve，检查 warnings。默认同名失败，可选 `onConflict=skip`。二档 export 预演，三档 write 加计划参数创建外部文件。
- `devices_list` 一档，返回传输设备的 deviceId。可移动磁盘支持双模，MTP 只在本体在线时开放。MTP 设备与存储区共同确定目标，禁止用音频输出设备键代替。容量未知不执行新增写入。
- `devices_scan` 需要二档 write、deviceId 与 requestId，读取 MUSIC 并更新应用索引。`devices_sync_preview` 二档 export，传 deviceId 和 playlistId 或 musicIds。`devices_sync` 三档 write，携带相同业务参数及 apply、planHash、planToken、requestId。默认原件、无歌词、转码失败不回退。可传 format、bitrate、lyrics=none|original|all、fallback=fail|original。CUE 必须转换，不能回退整轨。仅发送新增文件，既有冲突文件不变。
- 实际执行后用 `jobs_get` 查询 jobs.jobId，逐项查看 audio、lyrics、ledger、warnings。设备离开时暂停，重连后用 jobs_resume 和最新版本恢复。needs_review 先核对目标内容。MTP 未经本轮真实设备拔插验收。
