# 仅在独立 MSIX 宿主执行。LIBRARY_MSIX_TEST 编译时完全替换设备枚举，不接触真实磁盘或手机。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

function Wait-TransferJob([string]$route,[string]$jobId,[string]$state='succeeded') {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $last = $null
    do {
        Start-Sleep -Milliseconds 180
        try { $last = (Invoke-Query $route @('jobs','get',$jobId)).jobs }
        catch { if ($_.Exception.Message -match 'owner_busy') { continue }; throw }
        if ($last.job.state -eq $state) { return $last }
        if ($last.job.state -notin 'queued','running','canceling') { break }
    } while ($clock.Elapsed.TotalSeconds -lt 35)
    throw "Expected $jobId $state, got $($last | ConvertTo-Json -Compress -Depth 12)"
}

function Get-TransferApply($preview,[string]$request) {
    $p = $preview.transfer
    Assert-Fixture ($preview.dryRun -and $p.planHash -cmatch '^[A-F0-9]{64}$' -and $p.planToken) "Invalid transfer preview $($p | ConvertTo-Json -Depth 12)"
    return @('--apply','--plan-hash',$p.planHash,'--plan-token',$p.planToken,'--request-id',$request)
}

$volume = [IO.Directory]::CreateDirectory("$(Split-Path $db)\TestVolume").FullName
$audio = "$testDocuments\converted.wav"
$convert = @('convert','--music-id','1','--format','wav','--output',$audio)
Set-PlayerState '1' '1'
$null = Invoke-Query online $convert 'access_denied'
$storages = (Invoke-Query online @('devices','list')).transfer.devices
Assert-Fixture ($storages.Count -eq 1 -and $storages[0].name -eq 'Fixture') 'Test package exposed a real device'
$disk = $storages[0].deviceId
Set-PlayerState '2' '2'
$preview = Invoke-Query online $convert
$null = Invoke-Query online ($convert + (Get-TransferApply $preview 'transfer.denied')) 'access_denied'
Assert-Fixture (!(Test-Path -LiteralPath $audio)) 'Preview changed output'
$null = Invoke-Query online @('convert','--music-id','1','--format','wav','--output',$audio,'--bitrate','320') 'invalid_arguments'
$missing = (Invoke-Query online @('convert','--music-ids','1,2,10','--format','flac','--output-dir',"$testDocuments\absent")).transfer
Assert-Fixture ($missing.unavailable -eq 3 -and $missing.items[2].reason -eq 'remote_unsupported' -and
    !(Test-Path -LiteralPath "$testDocuments\absent")) 'Missing parent or remote source not rejected'
Set-PlayerState '3' '3'
$active = Invoke-Query online $convert
$stale = $convert + (Get-TransferApply $active 'transfer.stale')
[IO.File]::WriteAllText($audio,'user file')
$null = Invoke-Query online $stale 'plan_changed'
Assert-Fixture ([IO.File]::ReadAllText($audio) -ceq 'user file') 'User file overwritten'
Remove-Item -LiteralPath $audio
$apply = $convert + (Get-TransferApply (Invoke-Query online $convert) 'transfer.online')
$jobId = (Invoke-Query online $apply).jobs.jobId
$done = Wait-TransferJob online $jobId
Assert-Fixture ($done.items[0].data.format -eq 'wav' -and $done.items[0].data.durationMs -eq 1000 -and
    $done.items[0].data.bytes -eq (Get-Item -LiteralPath $audio).Length) 'Online audio probe failed'
Assert-Fixture ((Invoke-Query online $apply).jobs.jobId -eq $jobId) 'Replay was not idempotent'
$send = @('--device-id',$disk,'--music-ids','1','--lyrics','original')
$onlinePreview = Invoke-Query online (@('devices','sync-preview') + $send)
Assert-Fixture ($onlinePreview.transfer.added -eq 1 -and !(Test-Path -LiteralPath "$volume\MUSIC")) 'Device preview wrote to disk'
Set-PlayerState 'stop' 'closed'
$proc.Dispose()
$proc = $null
$null = Invoke-Query offline @('devices','scan','--device-id',('mtp-' + ('A'*64)),'--request-id','transfer.mtp') 'online_required'
$before = Get-FixtureHashes
$offlinePreview = Invoke-Query offline (@('devices','sync-preview') + $send)
Assert-Fixture ($offlinePreview.transfer.planHash -ceq $onlinePreview.transfer.planHash -and
    $before -ceq (Get-FixtureHashes)) 'Snapshot drift'
$accept = @('devices','sync') + $send + (Get-TransferApply $onlinePreview 'transfer.send')
$fault = "$local\transfer.ledger"
[IO.File]::WriteAllText($fault,'simulate full disk')
try {
    $sendId = (Invoke-Query offline $accept).jobs.jobId
    $paused = Wait-TransferJob offline $sendId 'paused'
    Assert-Fixture ($paused.job.error -eq 'storage_full') 'Ledger fault not resumable'
} finally { Remove-Item -LiteralPath $fault }
$copy = "$volume\MUSIC\Artist\Album\track1.flac"
$stamp = (Get-Item -LiteralPath $copy).LastWriteTimeUtc.Ticks
Assert-Fixture ((Get-FileHash -LiteralPath $copy).Hash -eq (Get-FileHash -LiteralPath "$local\track1.flac").Hash -and
    (Test-Path -LiteralPath "$volume\MUSIC\Artist\Album\track1.lrc")) 'Audio or lyrics missing'
$null = Invoke-Query offline @('jobs','resume',$sendId,'--version',$paused.job.version,'--request-id','transfer.resume')
$done = Wait-TransferJob offline $sendId
Assert-Fixture ($done.items[0].data.ledger -eq 'recorded' -and (Get-Item -LiteralPath $copy).LastWriteTimeUtc.Ticks -eq $stamp) 'Ledger repair recopied audio'
$repeat = Invoke-Query offline (@('devices','sync-preview') + $send)
Assert-Fixture ($repeat.transfer.existing -eq 1 -and $repeat.transfer.added -eq 0) 'Device duplicate'
$again = (Invoke-Query offline (@('devices','sync') + $send + (Get-TransferApply $repeat 'transfer.repeat'))).jobs.jobId
Assert-Fixture ((Wait-TransferJob offline $again).job.skipped -eq 1) 'Repeated write'
$sidecar = "$volume\MUSIC\Artist\Album\track1.lrc"
Remove-Item -LiteralPath $sidecar
$patch = Invoke-Query offline (@('devices','sync-preview') + $send)
Assert-Fixture ($patch.transfer.added -eq 1 -and $patch.transfer.items[0].missingLyrics[0] -eq 'original') 'Missing sidecar not detected'
$fix = (Invoke-Query offline (@('devices','sync') + $send + (Get-TransferApply $patch 'transfer.missing'))).jobs.jobId
$repaired = Wait-TransferJob offline $fix
Assert-Fixture ($repaired.items[0].data.audio -eq 'existing' -and (Test-Path -LiteralPath $sidecar) -and
    (Get-Item -LiteralPath $copy).LastWriteTimeUtc.Ticks -eq $stamp) 'Lyrics repair recopied audio'
[IO.File]::WriteAllText($sidecar, 'user sidecar')
$conflict = Invoke-Query offline (@('devices','sync-preview') + $send)
Assert-Fixture ($conflict.transfer.conflicts -eq 1 -and [IO.File]::ReadAllText($sidecar) -ceq 'user sidecar') 'Sidecar conflict lost'
$scan = (Invoke-Query offline @('devices','scan','--device-id',$disk,'--request-id','transfer.scan')).jobs.jobId
Assert-Fixture ((Wait-TransferJob offline $scan).items[0].data.found -eq 1) 'Device scan incomplete'
$convert = @('convert','--music-ids','2,3','--format','flac','--output-dir',$testDocuments)
$batch = (Invoke-Query offline ($convert + (Get-TransferApply (Invoke-Query offline $convert) 'transfer.batch'))).jobs.jobId
Assert-Fixture ((Wait-TransferJob offline $batch).job.completed -eq 2) 'Offline conversion incomplete'
Write-Host 'PASS transfer permission, conversion, online/offline preview, non-overwrite, ledger recovery, duplicate and device scan'
