# 互联网档案馆 · 公有领域录音

把整个 `archive-audio` 目录复制到“音乐来源 → 添加来源 → 打开来源插件目录”打开的位置。在“添加来源”中选择“互联网档案馆 · 公有领域录音”，测试并保存。无需密钥。该来源独立于 LX，使用 [Internet Archive](https://archive.org/details/audio) 的在线索引和文件标识，不会把归档 ID 交给酷我。

## 试用

在“发现”选择这个来源。在“单曲”键入 `Azill` 查看联想，搜索 `Azillanet` 查找自然环境录音。选择 `Thunder and rain` 对应的[雷雨声录音](https://archive.org/details/aporee_41035_46829)可测试网络播放。用“艺术家”搜索 `Felix BLUME`，或在“专辑”搜索 `Azillanet` 后打开详情。检索词仅用于说明，在线索引的结果可能变化。

## 检索与播放范围

- [高级搜索](https://archive.org/advancedsearch.php)检索归档标题与创建者。“艺术家”对应创建者，“专辑”对应一条归档，“单曲”列出匹配归档内的 MP3 文件。索引不涵盖归档内所有单独文件名，录音还包括环境声、朗读等。联想根据输入前缀实时查询及去重。
- 每批最多请求四条归档的[文件元数据](https://archive.org/developers/metadata.html)，每条归档可包含多个录音。分页游标同时保存归档页码与该批内文件偏移量。取消由宿主传递给在途 HTTP。
- 使用归档标识和文件 SHA-1 组成曲目 ID。播放时重新核对元数据，只接受明确标注 Public Domain Mark 1.0 或 CC0 1.0 的公开录音，文件变更、私有或许可不符时拒绝解析。标注由归档提供者填写，使用前仍请核对条目详情。
- 仅访问 `archive.org`、`*.archive.org` 和分发节点 `*.us.archive.org`、`*.ca.archive.org`。媒体请求由宿主检查每一跳，不允许任意域名和私网跳转。
