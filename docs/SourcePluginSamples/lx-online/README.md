# LX · 酷我音乐（杰翔）

把整个 `lx-online` 目录复制到播放器“音乐来源 → 添加来源 → 打开来源插件目录”打开的位置。回到“添加来源”，选择“LX · 酷我音乐（杰翔）”，测试连接并保存。进入“发现”，选择该来源和“单曲 / 专辑 / 艺术家”，输入关键词获取联想，提交后打开歌曲或集合。无需密钥、额外脚本、目录文件或本地服务。

## 数据与权限

- [kuwo.js](./kuwo.js) 访问酷我公开网页目录。`www.kuwo.cn/search/searchMusicBykeyWord` 按 `ft=music/artist/album` 分页查询。联想采用当前类型的实时查询结果，按名称去重。搜索按零基页码请求，详情按一基页码请求，游标保留页大小。协议参考[公开客户端接口表](https://github.com/hhym/mygo-music-kuwo-plugin#接口表2026-11-17-实测)。
- `wapi.kuwo.cn/api/www/` 下的 `artist/artistInfo`、`artist/artistMusic`、`album/albumInfo`、`music/musicInfo` 按平台 ID 请求详情。曲目 ID 保存为 `kw:<数字 RID>`，`extraMeta.lx` 传递同一来源和 RID。专辑和艺人按各自的数字 ID 打开。
- [source.js](./source.js) 注册 [LX 事件](https://lxmusic.toside.cn/desktop/custom-source)，仅在播放时按相同 RID 发起 `musicUrl`。仅接收酷我域内的媒体链接，升级到 HTTPS。宿主限制为 `*.kuwo.cn`、`*.kwcdn.kuwo.cn` 单级子域，不开放私网、任意跨域重定向和用户凭据。取消或切换查询时由宿主取消在途 HTTP。
- 连接测试用“音乐”向检索接口请求一条数据，只检查检索响应，不存储或返回为用户搜索结果。断网、TLS 失败、无效 JSON 或响应结构异常会报错。搜索可用不保证每首录音都能播放。仅用于平台和权利人允许匿名播放的内容。插件自身不在多个平台间切换。若用户还启用了其他解析器或全局搜索来源，播放器可按现有回退策略尝试它们。

## 上游与变更

[jiexiang.js](./jiexiang.js) 改编自 [pdone/lx-music-source 的 jiexiang/latest.js](https://github.com/pdone/lx-music-source/blob/d078706ccc26956d9141044c6e5195ba8e833958/jiexiang/latest.js)，版本 2.4.8，提交 `d078706ccc26956d9141044c6e5195ba8e833958`。原文件 SHA-256 为 `088BB5D6DAF0B416C01E90FE6BA011936F141EE90F11FE7AED0FD3C5B00EF563`。文件头标明 MIT，保留[作者仓库](https://github.com/baiji6/molanyinyueyuan)的[许可全文](./LICENSE-JieXiang.txt)。

- [上游第 107–119 行](https://github.com/pdone/lx-music-source/blob/d078706ccc26956d9141044c6e5195ba8e833958/jiexiang/latest.js#L107-L119) 的 `httpFetch` 通过宿主代理获取 JSON。
- [第 1056–1073 行](https://github.com/pdone/lx-music-source/blob/d078706ccc26956d9141044c6e5195ba8e833958/jiexiang/latest.js#L1056-L1073) 的 `KW_BACKENDS[0].fetch` 保留酷我 `nmobi.kuwo.cn` 匿名 GET、RID 和码率参数、`url/surl` 选取。缩减到 128k、320k MP3，改用插件自己的 User-Agent。
- [第 1574–1584 行](https://github.com/pdone/lx-music-source/blob/d078706ccc26956d9141044c6e5195ba8e833958/jiexiang/latest.js#L1574-L1584) 的链接升级逻辑限于上述域名。[第 1767–1801 行](https://github.com/pdone/lx-music-source/blob/d078706ccc26956d9141044c6e5195ba8e833958/jiexiang/latest.js#L1767-L1801) 的 `on(request)` 和 `send(inited)` 只注册 `kw`。
- 移除其他平台、凭据、聚合回退、远程更新及跨调用缓存。更新时请重新审阅并核对固定版本，勿直接覆盖为上游整份脚本。

酷我网页接口可能随时变化。当前验证环境在访问酷我时 TLS 握手中断。已按公开接口结构验证本地数据映射与取链请求，尚未确认在线响应或实际播放。
