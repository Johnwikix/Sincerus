# LX · Wikimedia Commons

这是一个可直接安装的 Sincerus 点播插件。它用原创 LX 脚本解析维基共享资源的公开录音，无需账号、密钥或本机服务。搜索只查随包目录中的三条记录，插件不包含音频文件。

## 试听

1. 在播放器的「音乐来源 → 添加来源 → 打开来源插件目录」打开目标目录，复制整个 `lx-commons` 文件夹。复制后应有 `SourcePlugins\lx-commons\manifest.json`，同层保留全部三个 JS 文件。
2. 重新打开「添加来源」，选择 **LX · Wikimedia Commons**，名称填 `LX Commons`。核对下方两个公网域名，点击「测试连接」，通过后保存。
3. 在「发现」页选择该来源，搜索 `Apollo`，点击 **Apollo 11** 试听。搜索 `Bach` 或 `巴赫` 可找到大提琴录音。

测试连接只检查 LX 离线注册和目录。播放时才会向 `commons.wikimedia.org` 查询文件信息，从 `upload.wikimedia.org` 读取音频。如果能搜到但播放失败，先确认两个域名都可访问，再检查下表对应的文件页面是否仍可用。

## 收录内容

| 搜索词 | 录音与出处 | 文件页标注 |
| --- | --- | --- |
| `Apollo 11`、`登月` | [Neil Armstrong 登月通话，约 24 秒](https://commons.wikimedia.org/wiki/File:Armstrong_Small_Step.ogg) | NASA，美国公有领域 |
| `Apollo 13`、`Houston` | [阿波罗 13 号与地面通话，约 17 秒](https://commons.wikimedia.org/wiki/File:Apollo13-wehaveaproblem_edit_1.ogg) | NASA，美国公有领域 |
| `Bach`、`BWV 1007` | [巴赫第一大提琴组曲前奏曲，Chris 演奏，Fopseh 发布，约 2 分 35 秒](https://commons.wikimedia.org/wiki/File:Bach_Cello_Suite_1_Prelude_%28BWV_1007%29_Played_by_Chris.ogg) | [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/) |

## 实现

- [tracks.js](./tracks.js) 保存标题、演出者、专辑、时长及 `commons_<文件页面 ID>`。搜索和曲目恢复均在本地完成。
- [reviewed.js](./reviewed.js) 通过 `globalThis.lx` 注册 `inited` 和 `request`。收到 `musicUrl` 时，用 `lx.request` 按页面 ID 查询 [MediaWiki imageinfo](https://www.mediawiki.org/wiki/API:Imageinfo)。只接受标注为 `Public domain` 或 `CC0` 且来自指定上传域名的 Ogg 文件。
- [adapter.js](./adapter.js) 基于仓库的 [LX 转换工具](../../../_tools/LxSource/Import-LxSource.ps1) 生成。此包使用固定插件 ID `lx.commons`，补充时长和媒体请求的 User-Agent，并移除独立解析器入口及对外部解析器的 LX 标识提示。`kw` 和 `128k` 只用于适配 LX 事件，插件不访问酷我，播放原始文件且不声明固定码率。
