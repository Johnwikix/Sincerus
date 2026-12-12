# 耳机频响数据

离线库取自 [AutoEq 固定版本](https://github.com/jaakkopasanen/AutoEq/tree/7ae0f56d53074872b028649617a22bbb4232feb7)，随应用附上该项目的 MIT 许可。运行时无需联网。

## 覆盖范围

- 共 4,796 份测量，其中入耳 2,822 份，头戴 1,871 份，平头耳塞 103 份。不同耳垫、滤嘴、模式可能各有记录。
- 包含 oratory1990、Super Review、Innerfidelity、Rtings 等 22 个来源。按生成脚本的来源顺序选择同名记录，优先保留原有 oratory1990 测量。同名判断忽略大小写及多余空白。
- 共 40 条目标，包括不同年份的 Harman、无低频增强版、oratory1990、AutoEq、扩散场、JM-1、LMG 和特定测量体系的目标。每份测量提供 2 至 11 条目标，合计 36,849 种组合。
- 匹配规则以该版本的 [测量兼容表](https://github.com/jaakkopasanen/AutoEq/blob/7ae0f56d53074872b028649617a22bbb4232feb7/webapp/data/targets.json) 为基础，按来源、佩戴方式与测量设备分组。组内补充对应体系的年份和低频变体。HMS II.3 使用来源专属目标，5128 单独分组。

## 生成和校验

在本项目根目录运行 `python _tools/build_headphone_catalog.py <AutoEq 检出目录>`。上游有仅大小写不同的目录，如 `Rtings` 和 `rtings`，完整检出建议使用区分大小写的文件系统。生成器读取 `measurements`、`targets` 和 `webapp/data/targets.json`。运行 `_tools/CurvePresetRegression` 可遍历全部兼容组合并检查曲线约束。

`Headphones.tsv` 的前五列分别为记录类型、兼容组、名称、来源和佩戴方式。其余 61 列为 20 Hz 至 20 kHz 的频响，按 1/6 倍频程窗口平均，以 1 kHz 为 0 dB。

## 编辑与播放

选择耳机和目标时，图中叠加实测和目标作为参考。应用校正后，用目标减实测生成 23 个可继续编辑的控制点，增益限制在 −12 至 +6 dB。8 kHz 以上校正逐渐减弱，16 kHz 起不补偿。三段调音以 80 Hz、1 kHz、8 kHz 为锚点，直接修改当前曲线。手动调节范围为 ±12 dB。

实线显示耳机测量、经典预设和工作曲线叠加后的预估频响，不含前级增益。输出预览包含当前配置的实际滤波响应和前级增益。耳机实测仅供显示和生成校正，播放时不会再次叠加实测。关闭编辑器后保存的是控制点，耳机型号和目标的选择仅用于本次对比。
