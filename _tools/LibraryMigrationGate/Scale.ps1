#Requires -Version 7.0
# 只由 Msix.ps1 -Scale 调用。所有媒体、回执、测试工具及日志均属于这次随机注册的包。
if ($cli -ne "sincerus-query-$id.exe" -or $name -notmatch '^Sincerus\.LibraryTest\.[0-9a-f]{12}$' -or
    $testDocuments -ne (Join-Path $documents $name) -or $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db") {
    throw 'Scale test requires an isolated package'
}
$media = Split-Path -Parent $db
foreach ($seconds in 6,8) {
    & ffmpeg.exe -nostdin -v error -f lavfi -i 'anullsrc=r=44100:cl=stereo' -t $seconds -metadata 'title=Scale' `
        -metadata 'artist=Artist' -metadata 'album=Collection' -metadata 'genre=Blues' -metadata 'date=2001' "$root\silent$seconds.flac"
    Assert-Fixture ($LASTEXITCODE -eq 0) 'Cannot create scale sample'
}
foreach ($number in 1000..1320) { Copy-Item -LiteralPath "$root\silent6.flac" -Destination "$media\scale-$number.flac" }
& dotnet publish "$repo\_tools\AudioPlayerSmokeTest\AudioPlayerSmokeTest.csproj" -c Release --artifacts-path "$root\build" `
    -o "$root\smoke" -m:1 -nr:false -p:UseSharedCompilation=false -p:NuGetAudit=false -p:RestoreIgnoreFailedSources=true *> "$root\build.log"
if ($LASTEXITCODE) { throw (Get-Content "$root\build.log" -Tail 12 | Out-String) }
Set-PlayerState '3' '3'
Set-PlayerState 'scale-seed' '3'
Set-PlayerState 'stop' 'closed'
$proc.Dispose()
$proc = $null
$sizeBefore = (Get-Item -LiteralPath $db).Length
$timer = [Diagnostics.Stopwatch]::StartNew()
Remove-Item -LiteralPath $marker
$proc = Start-FixtureProcess $player @()
Wait-PlayerState '3'
Write-Host "Reopen 30,010 tracks in $($timer.ElapsedMilliseconds) ms, before bytes $sizeBefore"

$measure = [Collections.Generic.List[object]]::new()
function Measure-ScaleRequest([string]$op, [string[]]$options) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $r = Invoke-Query 'online' $options
    $watch.Stop()
    $measure.Add([pscustomobject]@{op=$op; ms=$watch.Elapsed.TotalMilliseconds})
    if ($op -in 'apply','undo') { Assert-Fixture ($r.batch.publication -eq 'applied') 'Missing playback publication' }
    return $r
}
function Read-ScaleTracks([string]$expected) {
    $options = @('tracks','list','--limit','100')
    $count = 0
    while ($count -lt 320) {
        $page = (Measure-ScaleRequest 'list' $options).data
        foreach ($row in $page.items) {
            $track = $row.track
            if ($track.musicId -lt 1000 -or $track.musicId -ge 1320) { continue }
            Assert-Fixture ($track.musicId -eq (1000 + $count) -and $track.fields.genre -ceq $expected) "Unexpected track $($track.musicId)"
            $count++
            $track
        }
        Assert-Fixture ($count -eq 320 -or $page.cursor) 'Unexpected end of catalog'
        $options = @('tracks','list','--limit','100','--cursor',$page.cursor)
    }
}
function Get-ScanRevision {
    $item = (Invoke-Query 'online' @('lyrics','export','--music-id','1320')).data.items[0]
    Assert-Fixture ($item.track.musicId -eq 1320) 'Scan track missing'
    return [long]$item.track.metadataRevision
}
function Show-ScaleTimings([string]$label, [double[]]$values) {
    $v = @($values | Sort-Object)
    $percentiles = @(0.50,0.95,0.99 | ForEach-Object { [Math]::Round($v[([Math]::Ceiling($_ * $v.Count) - 1)],3) })
    Write-Host "scale $label n=$($v.Count) P50/P95/P99 ms $percentiles"
}

# 音频服务使用独立命名管道、静音样本和音量零。只在测试进程继承的环境中设置作用域。
$audioLog = "$root\audio.log"
$oldScope = $env:ORIGINALSOUND_IPC_SCOPE
try {
    $env:ORIGINALSOUND_IPC_SCOPE = "scale-$id"
    $smoke = Start-Process -PassThru -WindowStyle Hidden -FilePath "$root\smoke\AudioPlayerSmokeTest.exe" `
        -ArgumentList @("`"$Publish\AudioPlayer.exe`"","`"$root\silent6.flac`"",'5','--vol=0','--memory','--scenario=trackswitch', `
            '--switch-count=35','--switch-interval-ms=520',"`"--next=$root\silent8.flac`"",'--no-collect') `
        -WorkingDirectory $root -RedirectStandardOutput $audioLog -RedirectStandardError "$root\audio-error.log"
} finally { $env:ORIGINALSOUND_IPC_SCOPE = $oldScope }
try {
    Set-PlayerState 'scale-start' '3'
    $list = @(Read-ScaleTracks 'Blues')
    $stageBytes = 0
    for ($frame = 0; $frame -lt 20; $frame++) {
        $file = Join-Path $root "scale-$frame.jsonl"
        $list[($frame*16)..($frame*16+15)] | ForEach-Object {
            @{ musicId=$_.musicId; taskId=$_.taskId; metadataRevision=$_.metadataRevision; fields=@{genre='Edited'}
               intent='correct'; evidence='recording notes' } | ConvertTo-Json -Depth 10 -Compress
        } | Set-Content -LiteralPath $file -Encoding utf8
        $stageBytes += (Get-Item -LiteralPath $file).Length
        $stage = (Measure-ScaleRequest 'stage' @('batch','stage','--batch-id','scale','--input',$file,'--frame',"$frame")).batch.batch
    }
    $frozen = (Measure-ScaleRequest 'seal' @('batch','seal','scale','--frames','20','--plan-hash',$stage.planHash)).batch.batch
    Write-Host "scale frame payload bytes $stageBytes saved bytes $($frozen.bytes)"
    Set-PlayerState 'approve|scale|apply' '3'
    $run = (Measure-ScaleRequest 'apply' @('batch','apply','scale','--plan-hash',$frozen.planHash)).batch.batch
    foreach ($mode in 'apply','undo') {
        if ($mode -eq 'undo') {
            $plan = (Measure-ScaleRequest 'undo-plan' @('batch','undo-plan','scale')).batch
            Set-PlayerState 'approve|scale|undo' '3'
            $run = (Measure-ScaleRequest 'undo' @('batch','undo','scale','--plan-hash',$plan.undoHash)).batch.batch
        }
        # 只比较首块已提交、末块尚未请求的区间。预热、暂存和结果查询期间的切歌或扫描不能算入。
        $scanBefore = Get-ScanRevision
        $switchBefore = @(Select-String -Path $audioLog -Pattern 'memory-switch').Count
        $switchDelta = $scanDelta = 0
        while ($run.state -eq 'applying') {
            if ($run.next -eq 304) {
                $switchDelta = @(Select-String -Path $audioLog -Pattern 'memory-switch').Count - $switchBefore
                $scanDelta = (Get-ScanRevision) - $scanBefore
            }
            $previous = $run.next
            $run = (Measure-ScaleRequest $mode @('batch','resume',$run.batchId,'--version',"$($run.version)",'--plan-hash',$run.planHash)).batch.batch
            Assert-Fixture ($run.next -gt $previous) 'No progress'
        }
        Assert-Fixture ($run.state -eq 'completed' -and $run.changed -eq 320 -and $run.conflicts -eq 0) "Unexpected $mode state"
        Write-Host "$mode overlap switches $switchDelta scans $scanDelta"
        Assert-Fixture ($switchDelta -gt 0 -and $scanDelta -gt 0) "No concurrent switches or scans during $mode"
        $expected = if ($mode -eq 'apply') { 'Edited' } else { 'Blues' }
        $null = Read-ScaleTracks $expected
    }
    Set-PlayerState 'scale-stop' '3'
    $counters, $waits = Get-Content -LiteralPath "$local\scale.txt"
    $scans,$events,$tracks = $counters.Split(' ')
    $elapsed = @($waits.Split(' ') | ForEach-Object { [long]$_ / 10000.0 })
    Assert-Fixture ([int]$scans -gt 0 -and $events -eq '40' -and $tracks -eq '640' -and $elapsed.Count -eq 40) "Bad deltas $counters"
    Write-Host "scans $scans, publication callbacks $events, changed tracks $tracks"
    Show-ScaleTimings 'gate-wait' $elapsed
    foreach ($group in $measure | Group-Object op) { Show-ScaleTimings $group.Name $group.Group.ms }
    $proc.Refresh()
    Write-Host "host peak $($proc.PeakWorkingSet64)"
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
    $sizeAfter = (Get-Item -LiteralPath $db).Length
    Write-Host "after DB bytes $sizeAfter delta $($sizeAfter - $sizeBefore)"
    $seedHash = (Get-FileHash "$root\silent6.flac").Hash
    foreach ($number in 1000..1320) {
        Assert-Fixture ((Get-FileHash -LiteralPath "$media\scale-$number.flac").Hash -eq $seedHash) "Audio changed $number"
    }
    Assert-Fixture ($smoke.WaitForExit(45000)) 'Smoke test timeout'
    Assert-Fixture ($smoke.ExitCode -eq 0 -and
        @(Select-String -Path $audioLog -Pattern 'memory-switch').Count -eq 35 -and
        (Get-Content -LiteralPath $audioLog -Raw).Contains('PASS: memory scenario rendered')) 'Audio progress lost'
    Write-Host 'PASS 30,010 tracks, 320 corrections and reversals during concurrent scan, playback and switches'
}
finally {
    if (!$smoke.HasExited) { $smoke.Kill($true); $smoke.WaitForExit() }
    $smoke.Dispose()
}
