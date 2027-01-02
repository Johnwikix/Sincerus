# 只由 Msix.ps1 -ScanOnly 启动，所有音频和库均位于本轮隔离包目录。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

function Wait-ScanResult([string]$mode,[string]$jobId,[string]$state='succeeded') {
    Assert-Fixture ($jobId -cmatch '^[0-9a-f]{32}$') 'Missing job'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 180
        try { $result = (Invoke-Query $mode @('jobs','get',$jobId)).jobs }
        catch { if ($_.Exception.Message -match 'owner_busy') { continue }; throw }
        if ($result.job.state -eq $state) { return $result }
        if ($result.job.state -notin 'queued','running','canceling') { break }
    } while ($clock.Elapsed.TotalSeconds -lt 55)
    throw "Expected $jobId $state, got $($result | ConvertTo-Json -Compress -Depth 10)"
}
$openScan = {
    if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '2'
}
$closeScan = {
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
}
$scan = @('maintenance','scan-trigger','--folder-id','611')
$importRoot = Join-Path (Split-Path $db) 'TaskImport'
$cue = Join-Path (Split-Path $db) 'TaskMedia\Disk\album.cue'
$upload = @('playlists','import-m3u8','--path',"$importRoot\list.m3u8")
Set-PlayerState '1' '1'
$null = Invoke-Query 'online' $scan 'access_denied'
Set-PlayerState '2' '2'
Set-PlayerState 'scan-seed' '2'
. $closeScan
$original = [IO.File]::ReadAllBytes($db)
$firstSheet = [IO.File]::ReadAllText($cue)
foreach ($mode in 'online','offline') {
    if ($mode -eq 'online') { . $openScan }
    else {
        Assert-Fixture (!$proc -and !(Test-Path "$db-*")) 'Cannot restore an open fixture'
        [IO.File]::WriteAllBytes($db,$original)
        [IO.File]::WriteAllText($cue,$firstSheet)
        Remove-Item -LiteralPath "$importRoot\later.wav"
    }
    $null = Invoke-Query $mode @('maintenance','scan-trigger','--folder-id','614') 'access_denied'
    $null = Invoke-Query $mode @('maintenance','scan-trigger','--folder-id','615') 'not_found'
    $preview = Invoke-Query $mode ($upload + @('--dry-run'))
    Assert-Fixture ($preview.playlist.import.entryCount -eq 6 -and $preview.playlist.import.unavailableCount -eq 1) "Incomplete preview $mode $($preview | ConvertTo-Json -Depth 6)"
    $request = $upload + @('--request-id','media.import','--if-revision',$preview.revision)
    $import = (Invoke-Query $mode $request).playlist.import
    $again = (Invoke-Query $mode $request).playlist.import
    Assert-Fixture ($import.status -eq 'imported' -and $again.playlistId -eq $import.playlistId) 'Import replay duplicated playlist'
    $fetch = @('playlists','get',"$($import.playlistId)")
    $tracks = (Invoke-Query $mode $fetch).playlist.tracks
    Assert-Fixture ($tracks[1].requestedMusicId -eq 4 -and $tracks[4].requestedMusicId -eq 10 -and
        $tracks[2].cueTrackNo -eq 1 -and $tracks[3].cueTrackNo -eq 2) "Pinned versions lost $($tracks | ConvertTo-Json -Compress)"
    Copy-Item -LiteralPath "$importRoot\new.wav" -Destination "$importRoot\later.wav"
    $healed = (Invoke-Query $mode $upload).playlist.import
    $after = (Invoke-Query $mode $fetch).playlist.tracks
    Assert-Fixture ($healed.status -eq 'updated' -and $healed.unavailableCount -eq 0 -and
        $tracks[5].entryId -eq $after[5].entryId -and $after[5].requestedMusicId -gt 0) 'Unresolved entry was not repaired'
    # 旧指纹必须重新核对 CUE 实际边界。仅校验同一轨号会错误接受第二个区间。
    $stalePath = Join-Path $importRoot 'stale.m3u8'
    [IO.File]::AppendAllText("$importRoot\album.cue",[Environment]::NewLine)
    [IO.File]::WriteAllLines($stalePath,[string[]]@('#EXTM3U','#OSP-CUE:2|album.cue',
        '#EXTVLCOPT:start-time=2','album.wav','#OSP-CUE:2|album.cue','#EXTVLCOPT:start-time=3','album.wav'))
    $stale = (Invoke-Query $mode @('playlists','import-m3u8','--path',$stalePath)).playlist.import
    Assert-Fixture ($stale.entryCount -eq 2 -and $stale.unavailableCount -eq 1) 'Stale CUE fingerprint bypassed exact time verification'
    $cache = Get-ChildItem -LiteralPath "$local\MusicCoverCache\WebDav\Audio" -File -Filter '*.audio' | Where-Object Length -EQ 3
    Assert-Fixture (@($cache).Count -eq 1) 'Expected one isolated cache file'
    [IO.File]::WriteAllBytes($cache.FullName,[byte[]]@(1,2))
    try {
        $short = (Invoke-Query $mode @('playlists','import-m3u8','--input',"$importRoot\list.m3u8",'--name','truncated')).playlist.import
        Assert-Fixture ($short.unavailableCount -eq 1) 'Truncated remote cache was accepted'
    }
    finally { [IO.File]::WriteAllBytes($cache.FullName,[byte[]]@(1,2,3)) }
    $accepted = Invoke-Query $mode ($scan + @('--request-id','media.first'))
    $job = Wait-ScanResult $mode $accepted.jobs.jobId
    Assert-Fixture ($accepted.maintenance.scanTrigger.queued -and $job.items[0].data.added -eq 1 -and
        $job.items[0].data.cueChanges -gt 0) "Initial scan $($job | ConvertTo-Json -Depth 8)"
    $replay = Invoke-Query $mode ($scan + @('--request-id','media.first'))
    Assert-Fixture ($replay.jobs.jobId -eq $accepted.jobs.jobId) 'Replayed scan created another job'
    $mcp = Start-FixtureProcess $cli @('mcp','--access','write')
    try {
        $tools = Initialize-McpSession
        Assert-Fixture ($tools.name -contains 'maintenance_scan_trigger' -and $tools.name -contains 'analysis_retry') 'Missing MCP scan tools'
        $again = Invoke-McpTool 'maintenance_scan_trigger' @{mode=$mode;folderId=611;requestId='media.first'}
        Assert-Fixture ($again.jobs.jobId -eq $job.jobId) 'MCP and CLI did not share the scan receipt'
        $again = Invoke-McpTool 'playlists_import_m3u8' @{mode=$mode;path="$importRoot\list.m3u8";requestId='media.import';ifRevision=$preview.revision}
        Assert-Fixture ($again.playlist.import.playlistId -eq $import.playlistId) 'MCP and CLI did not share the import receipt'
    }
    finally { Stop-McpSession }
    $second = Wait-ScanResult $mode (Invoke-Query $mode $scan).jobs.jobId
    Assert-Fixture ($second.items[0].data.added -eq 0 -and $second.items[0].data.updated -eq 0 -and
        $second.items[0].data.cueChanges -eq 0) 'Unmodified directory was rewritten'
    [IO.File]::WriteAllText($cue,$firstSheet.Replace('00:02:00','00:03:00'))
    $all = Invoke-Query $mode @('maintenance','scan-trigger','--scope','local')
    $partial = Wait-ScanResult $mode $all.jobs.jobId 'partial'
    Assert-Fixture ($partial.items.Count -eq 2 -and $partial.job.failed -eq 1 -and
        ($partial.items | Where-Object { $_.data.folderId -eq 611 }).data.cueChanges -gt 0) 'Nested roots, CUE resplit or disconnected drive'
    # 在事务外停住一次真实读标签，分别模拟文件被替换、用户取消，不能提交旧值。
    $race = Join-Path (Split-Path $db) 'TaskMedia\race.wav'
    $waiting = Join-Path $local 'scan.wait'
    $ready = Join-Path $local 'scan.prepared'
    Copy-Item -LiteralPath "$importRoot\new.wav" -Destination $race
    try {
        foreach ($scenario in 'changed','cancel') {
            [IO.File]::WriteAllText($waiting,'hold')
            try {
                $jobId = (Invoke-Query $mode $scan).jobs.jobId
                $clock = [Diagnostics.Stopwatch]::StartNew()
                while (!(Test-Path -LiteralPath $ready) -and $clock.Elapsed.TotalSeconds -lt 12) {
                    Start-Sleep -Milliseconds 100
                }
                Assert-Fixture (Test-Path -LiteralPath $ready) 'Scanner never reached precommit barrier'
                if ($scenario -eq 'changed') {
                    [IO.File]::SetLastWriteTimeUtc($race,[DateTime]::UtcNow.AddMinutes(-5))
                    Remove-Item -LiteralPath $waiting
                    $raceResult = Wait-ScanResult $mode $jobId 'partial'
                    Assert-Fixture ($raceResult.items[0].data.failed -eq 1 -and $raceResult.items[0].data.added -eq 0) 'Raced scan committed stale metadata'
                } else {
                    $null = Invoke-Query $mode @('jobs','cancel',$jobId,'--request-id',"scan.cancel.$mode")
                    $null = Wait-ScanResult $mode $jobId 'canceled'
                }
            } finally {
                foreach ($flag in $waiting,$ready) {
                    if (Test-Path -LiteralPath $flag) { Remove-Item -LiteralPath $flag }
                }
            }
        }
    } finally { Remove-Item -LiteralPath $race }
    if ($mode -eq 'online') {
        Set-PlayerState 'scan-check' '2'
        . $closeScan
    }
    Write-Host "PASS $mode M3U8 audio import, exact recovery, CUE expansion, complete cache, repeated scan and missing root"
}
. $openScan
Set-PlayerState 'scan-check' '2'
Set-PlayerState 'scan-retry' '2'
. $closeScan
$musicId = [IO.File]::ReadAllText("$local\scan-id.txt")
$check = @('analysis','get','--music-id',$musicId)
Assert-Fixture ((Invoke-Query offline $check).discovery.track.state -eq 'failed') 'Missing failure fixture'
$retry = @('analysis','retry','--request-id','media.retry')
$accepted = Invoke-Query offline $retry
$done = Wait-ScanResult offline $accepted.jobs.jobId
Assert-Fixture ($accepted.discovery.state -eq 'accepted' -and $done.items[0].data.completed -eq 1 -and
    (Invoke-Query offline $check).discovery.track.state -eq 'ready') 'No committed worker output'
Assert-Fixture ((Invoke-Query offline $retry).jobs.jobId -eq $accepted.jobs.jobId) 'Retry repeated committed work'
$mcp = Start-FixtureProcess $cli @('mcp','--access','write')
try {
    $null = Initialize-McpSession
    $same = Invoke-McpTool 'analysis_retry' @{mode='offline';requestId='media.retry'}
    Assert-Fixture ($same.jobs.jobId -eq $accepted.jobs.jobId) 'MCP and CLI did not share the analysis receipt'
}
finally { Stop-McpSession }
Assert-Fixture ((Invoke-Query offline @('analysis','retry','--request-id','media.empty')).discovery.state -eq 'no_failures') 'Spurious second round'
. $openScan
Assert-Fixture ((Invoke-Query online $retry).jobs.jobId -eq $accepted.jobs.jobId) 'Online receipt did not match offline retry'
Set-PlayerState 'scan-disable' '2'
. $closeScan
Assert-Fixture ((Invoke-Query offline @('analysis','retry','--request-id','media.disabled')).discovery.state -eq 'disabled') 'Retry enabled analysis'
Write-Host 'PASS offline analysis retry, real analysis worker, replay across restart, disabled and empty states'
