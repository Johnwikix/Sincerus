# 播放列表总览与封面回归

Windows x64 的独立 WinUI 测试程序，不读取或修改用户音乐库、设置及封面缓存。测试窗口放在屏幕外，结果写到可执行文件同目录的 `result.txt`，失败时退出码为 1。

## 问题与范围

1.2.5.0 的卡片通过 `PlayListCoverMusicConverter(Id)` 读取歌曲映射，绑定只监听不变的 ID。`47bc32a6` 为提前显示主界面而调整了启动顺序，卡片可能在映射加载前完成首次绑定，后续数据到达没有对应属性通知。

测试直接编译生产 `PlayListPage.xaml` 及页面事件、`BrowseHost`、`PlayListViewModel`、排序与摘要投影、重排事务、资源和封面行为。使用真实 WinUI 控件、Dispatcher、WIC 和内存 SQLite。应用服务、筛选后的播放候选、文件选择、确认结果和播放器由适配器提供，详情使用生产 XAML 和夹具 ViewModel。宿主通过自动化对等方调用行及按钮，并在实际控件上重放拖放造成的集合修改。物理鼠标拖放、键盘导航、音频输出和完整应用集成仍需单独验证。

- 卡片和列表先显示，歌曲库与映射异步到达。验证封面更新、失效映射、缺失的 M3U8 曲目、详情页头、通知栏和悬停动画。
- 检查两种布局和四种排序、CJK 名称、同名与改名、筛选播放、菜单、全选、切换手排、确认删除、失败回滚、重试、外部更新与关闭时等待提交。
- 用 48 个歌单、16 万条关系检查切换不重扫摘要和手排的菜单刷新次数。另用 5000 个歌单检查合并改名、同 ID 替换和停止订阅。
- 通过 500 个歌单的真实滚动、布局切换、详情返回及导航缓存复用和过期，检查隐藏视图解绑、标题复用和退役清理。宽窄页面分别核对页头行距与数量布局。

## 构建与运行

在仓库根目录使用 PowerShell 7 和 .NET 11。将输出放在新的独立临时目录。

```powershell
$work = Join-Path $PWD ("artifacts/playlist-" + [Guid]::NewGuid().ToString("N"))
$out = Join-Path $work 'app'
$build = Join-Path $work 'build'
dotnet publish _tools/PlaylistCoverRegression/PlaylistCoverRegression.csproj -c Release -r win-x64 -p:Platform=x64 -p:PublishTrimmed=true -p:PublishReadyToRun=true --self-contained --artifacts-path $build -o $out
if ($LASTEXITCODE) { throw 'Publish failed' }
$exe = Join-Path $out 'PlaylistCoverRegression.exe'
$run = Start-Process -FilePath $exe -WorkingDirectory $out -WindowStyle Hidden -PassThru
if (-not $run.WaitForExit(60000)) { $run.Kill(); throw 'Test timed out' }
Get-Content (Join-Path $out 'result.txt')
if ($run.ExitCode -ne 0) { throw "Test failed with exit code $($run.ExitCode)" }
```

记录结果后，确认本次创建的 `$work` 不再使用并清理。若要复现 1.2.5.0 的历史封面问题，使用引入生产页面后置之前的宿主和对应 XAML 进行对照。当前页面和后置必须配套编译。
