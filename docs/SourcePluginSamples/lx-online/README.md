# LX · 酷我音乐（杰翔）

这份洛雪点播示例使用 v3 包和 [UI v1 布局](./ui.json)。酷我公开目录提供检索和浏览，杰翔的酷我分支负责按曲目 ID 请求播放地址。无需客户端密钥或本地服务。

## 安装

1. 使用支持 v3 的 Sincerus 1.5.0 或更高版本。打开“音乐来源 → 添加来源 → 打开来源插件目录”，复制整个 `lx-online` 文件夹。升级前将旧目录备份到扫描目录外。两版共用 `sincerus.lx.kuwo` 和 `kw:<RID>` 标识，不要同时安装。
2. 选择“LX · 酷我音乐（杰翔）”，核对权限、测试并保存。已有该来源时可直接使用原配置。
3. 打开“发现”，从“全部在线源”切换到该来源，点击标题栏四格按钮“使用来源布局”。再点一次可恢复默认布局。全源搜索仍使用原生界面。

## 体验路线

| 入口 | 布局与操作 |
| --- | --- |
| 首页 | 本地化标题、行内搜索框。浏览热门歌单、酷我新歌榜、人气歌手、排行榜、银幕原声和听见自然 |
| 查看更多 | 每个分区单独进入列表，按上游游标分页。返回后继续浏览原分区 |
| 搜索 | 紧凑搜索框沿用首页的单曲、歌单、专辑、艺术家顺序。输入关键词可见同类联想。单曲排列为列表，其余为网格 |
| 歌手 | 展示头像、地区、作品数、专辑数和简介。点击专辑可浏览该歌手的发行列表 |
| 专辑、歌单 | 专辑展示发行日期、语言、厂牌和简介，可从歌手名返回歌手页。歌单展示封面、作者和曲目列表。可全部播放或将已加载曲目排到下一首。打开来源歌单不会导入个人库 |
| 单曲 | 按页面调整收藏、下一首、加入歌单、打开专辑的操作顺序。窄屏及次要操作可在更多菜单找到 |

搜索和详情共用播放器的单行动作、封面缓存和鼠标缩放。VIP 标识来自上游的会员收费和收听限制信息，限免曲目不显示。在线收藏依赖账号授权，本示例只提供本地收藏和歌单。

## 数据和权限

- [kuwo.js](./kuwo.js) 使用 `www.kuwo.cn/search/searchMusicBykeyWord` 查询四类目录。自然声和原声分区分别检索“白噪音”和“电影原声”。联想按类型匹配和去重，搜索从第 0 页开始。
- `wapi.kuwo.cn/api/www/` 提供热门歌单、歌手目录及详情。目录和详情从第 1 页开始。`artist/artistInfo` 是歌手目录，`artist/artist` 按 ID 查歌手。翻页保留初始页长。首页并行发出六次请求，单个分区不可用时保留其余内容。排行榜使用榜单目录的 `sourceid`，歌手专辑和榜单曲目都支持分页。
- [source.js](./source.js) 在解析播放地址及手动下载时均通过 `musicUrl` 播放接口取链（支持 `320k` 与 `128k`，缺省或不支持更高档位时自动回退到最好可用音质）。域名限于 `*.kuwo.cn` 和 `*.kwcdn.kuwo.cn` 单级子域。媒体地址升级到 HTTPS，不开放私网或任意跨域跳转。播放与下载受地区、授权和上游可用性限制，目录可见不保证每首歌或每档音质可用。
- 下载按 320k、128k 顺序协商。br、bitrate（bps 或 kbps）或 format（如 128kmp3）明确表示较低码率时返回 null，由宿主重新请求下一档。格式支持 mp3、flac、m4a、aac，缺省时从 URL 后缀推断。未知格式、矛盾字段及非预期升档会报错。`kuwo.js` 同步提取 `trackNumber`、`year` 和专辑艺术家，下载时由宿主自动补齐并写入音频标签与内嵌封面。
- 仅明确不可播或仅能试听的歌曲会被跳过。网络、服务和响应格式错误会中止当前尝试。可在播放器日志中按 `SourcePlugin[sincerus.lx.kuwo]` 查阅错误分类。
- 连接测试只检索一条记录。开发者可运行 `SourcePluginRegression --samples` 做离线回归，或显式指定 `--lx-catalog` 联网检查真实目录。后者不发起媒体请求。两个命令均可加 `--repo-root <仓库目录>`。

## 上游与变更

[jiexiang.js](./jiexiang.js) 改编自 [pdone/lx-music-source 的 jiexiang/latest.js](https://github.com/pdone/lx-music-source/blob/d078706ccc26956d9141044c6e5195ba8e833958/jiexiang/latest.js)，版本 2.4.8，提交 `d078706ccc26956d9141044c6e5195ba8e833958`。原文件 SHA-256 为 `088BB5D6DAF0B416C01E90FE6BA011936F141EE90F11FE7AED0FD3C5B00EF563`。文件头标明 MIT，保留[作者仓库](https://github.com/baiji6/molanyinyueyuan)的[许可全文](./LICENSE-JieXiang.txt)。

- [上游第 107–119 行](https://github.com/pdone/lx-music-source/blob/d078706ccc26956d9141044c6e5195ba8e833958/jiexiang/latest.js#L107-L119) 的 `httpFetch` 通过宿主代理获取 JSON。
- [第 1056–1073 行](https://github.com/pdone/lx-music-source/blob/d078706ccc26956d9141044c6e5195ba8e833958/jiexiang/latest.js#L1056-L1073) 的 `KW_BACKENDS[0].fetch` 保留酷我 `nmobi.kuwo.cn` 匿名 GET、RID 和码率参数、`url/surl` 选取。缩减到 128k、320k MP3，改用插件自己的 User-Agent。
- [第 1574–1584 行](https://github.com/pdone/lx-music-source/blob/d078706ccc26956d9141044c6e5195ba8e833958/jiexiang/latest.js#L1574-L1584) 的链接升级逻辑限于上述域名。[第 1767–1801 行](https://github.com/pdone/lx-music-source/blob/d078706ccc26956d9141044c6e5195ba8e833958/jiexiang/latest.js#L1767-L1801) 的 `on(request)` 和 `send(inited)` 只注册 `kw`。
- 移除其他平台、凭据、聚合回退、远程更新及跨调用缓存。更新时请重新审阅并核对固定版本，勿直接覆盖为上游整份脚本。
