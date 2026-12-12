# 耳机频响数据

数据取自 [AutoEq 固定版本](https://github.com/jaakkopasanen/AutoEq/tree/7ae0f56d53074872b028649617a22bbb4232feb7)。测量来源为 oratory1990，见该版本的 `measurements/oratory1990/data`，包含 212 份入耳和 522 份头戴测量。不同耳垫或模式可有独立记录。目标来自同一版本的 `targets`，每类提供两条 Harman 目标和一条 oratory1990 目标。随应用提供 AutoEq 的 MIT 许可。

在仓库根目录运行 `python _tools/build_headphone_catalog.py <AutoEq 检出目录>` 生成 `Headphones.tsv`。原始频响按 1/6 倍频程窗口平均，以 1 kHz 为 0 dB。列头频率单位为 Hz，数值单位为 dB。第一列区分实测和目标，第二列用于匹配佩戴方式。

校正算法由本项目实现。编辑器在选定频点计算目标减实测，将增益限制在 −12 至 +6 dB，8 kHz 以上在对数频轴上逐步减弱，16 kHz 起不补偿。预览图中的频响不含个人均衡器和前级增益。应用后由播放器已有的最小相位 FIR、预设和设备绑定逻辑处理。
