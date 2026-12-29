# 音乐操作回归

P1 直接编入生产的身份解析、入库、收藏、歌单、操作队列、Last.fm 服务和同步存储。每次运行创建独立临时库，通过 `LibraryDatabaseMigration.OpenAsync` 初始化和重开，最后关闭连接并删除该库。默认无需账户、音频设备或联网。

## 运行

Windows x64、PowerShell 7、.NET 11，NuGet 全局缓存已包含项目依赖。下列命令在仓库根目录执行，测试也由 `LibraryMigrationGate -Check Source` 自动发现。

```powershell
$scratch = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("music-action-" + [guid]::NewGuid().ToString("N")))
try {
    dotnet build _tools/MusicActionRegression -c Release -p:Platform=x64 -m:1 -p:NuGetAudit=false --source "$env:USERPROFILE/.nuget/packages" --artifacts-path $scratch.FullName
    if ($LASTEXITCODE) { throw "构建失败" }
    dotnet run --project _tools/MusicActionRegression -c Release -p:Platform=x64 --artifacts-path $scratch.FullName --no-build --no-restore
    if ($LASTEXITCODE) { throw "回归失败" }
}
finally {
    if ($scratch -and $scratch.Name -match '^music-action-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $scratch.FullName -Recurse -Force
    }
}
```

### 可选的 M09 原生重播

在有可用输出设备的 Windows 桌面上，将上面 `try` 中的 `dotnet run` 和紧随的检查替换为以下几行。仅对测试播放器静音，原生解码使用独立命名管道与回环服务器。

```powershell
$bin = New-Item -ItemType Directory -Path (Join-Path $scratch.FullName 'native')
Copy-Item Player/AudioPlayer.exe, Libraries/FFmpeg/x64/*.dll, Libraries/WavPack/x64/wavpackdll.dll -Destination $bin.FullName
dotnet run --project _tools/MusicActionRegression -c Release -p:Platform=x64 --artifacts-path $scratch.FullName --no-build --no-restore -- --player (Join-Path $bin.FullName 'AudioPlayer.exe')
if ($LASTEXITCODE) { throw "重播回归失败" }
```

`ReplayChecks.cs` 重开隔离曲库，从已写入的歌单成员反查来源、版本和远端元数据。独立验证来源错配、取消和模拟 410 重试一次。之后由测试解析器返回本地实时生成的 8 秒 WAV 地址，复用 `ExpiringStreamOpener.ForStoredTrack`、`RemoteReadSession` 和 `WebDavPlaybackBridge`，核对范围读取、原生时长、位置推进、跳转、停止与退出。不连接真实音源或使用用户曲目。

P5 增加七组独立的 D06 来源包。每组使用同一个测试进程的随机 IPC 命名空间，依次启动和关闭播放器。重开后重新扫描原包，通过其 Jint `resolveStream` 校验保存的 ID、组别元数据和音质，再经 `HostHttpProxy` 读取本机动态端口的测试音。测试音频率按组从 330 Hz 至 510 Hz，每组递增 30 Hz。原有的 M09 解析器用例也保留。

退出码 0 表示所有断言通过。P0 的七项已知差距都改为强制断言，包括首次归并顺序、并发受理、置顶顺序、取消、派发失败重试和停用来源。任何异常或断言失败产生非零退出码。

## 回归范围

- `MusicIdentityChecks.cs`、`IdentityChecks.cs` 验证 M01–M04。双来源同 ID、二进制大小写、直播、授权变动、批量读取、归并、拆分、撤销和首选切换都经过真实曲库。十个收藏或入单请求通过生产写队列并发受理。混合入单核对逐项结果、置顶顺序、固定 CUE、同步占位、同曲历史重复项及缺少 SongId 的旧记录。
- `FailureChecks.cs`、`CoordinatorChecks.cs` 验证 M03–M05。临时触发器、事务中的取消和来源切换、阶段之间的取消均使用隔离库。用边界装饰器模拟写后确认丢失和派发失败，验证对账不重放、重复请求、写队列上限以及关闭时实际排空。不带 `--player` 时，M09、M10 仅复测内存队列与本地管理，不能证明跨页显示、音频桥、界面生命周期或物理播放。
- `DiscoveryMatrixChecks.cs` 与 `../SourcePluginRegression/DiscoveryMatrix.cs` 在默认流程中复测 D04、D06 的查询、身份、写入、队列、撤权和重开。旧版、聚合、平铺、有效布局、坏路由、无 UI、全局关闭共用一套操作断言。加载页面与布局选择在独立 WinUI 宿主验证。只复测服务端解析、权限和根列表续页时，可向 `SourcePluginRegression` 传入 `--matrix`。
- `SyncChecks.cs` 验证 M05–M06。真实 Last.fm 服务和存储、内存凭据保管库、始终返回离线的 HTTP 处理器。验证未授权、关闭、账户切换、单项取消方向、批量待发及失败回滚。远端回流按现有同步逻辑写入隔离数据库，检查陈旧快照不会回写或抹去远端归属。与真实服务器的交付不在本测试范围。
- `PerformanceChecks.cs` 预置一万收藏和一百歌单。每项预热 5 次、测 30 次，以最近秩报告耗时和全进程托管分配的 P95。额外一次启用 SQLite 跟踪，报告回调总数及含 SELECT 的消息数。身份初读与已订阅状态重读分别测 20、200 行，每组包含一个已入库版本，其余为未映射的同源曲目。初读必须恰好执行两次集合查询，重读不得执行 SQL。
- 写入基准分别统计已入库的收藏切换、首次在线入库收藏、单曲及 100 首入单。预热和正式测量都要求关系实际改变，按序核验一次 200 项入单，201 项整批拒绝。这些固定负载由服务层执行，实际可见状态、歌单选择器和 UI 线程查询由 `DiscoverUiRegression` 单独验收。
- `Adapters.cs`、`OfflineServices.cs` 只替代桌面依赖、界面派发、登录和外部网络。通知计数到达服务边界，耗时不包括 WinUI 绘制。窗口交互、跨入口收藏、选择器和读屏须通过独立 UI 宿主验收。
