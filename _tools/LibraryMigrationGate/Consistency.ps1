#Requires -Version 7.0
# 由 Edits.ps1 在一次性测试包中调用。所有数据都在该包的隔离目录。
$badFile = "$root\invalid.jsonl"
[IO.File]::WriteAllBytes($badFile, [byte[]](@([Text.Encoding]::UTF8.GetBytes('{"musicId":1,"fields":{"genre":"')) +
    @(0xff) + @([Text.Encoding]::UTF8.GetBytes('"}}'))))
$escaped = "$root\escaped.jsonl"
[IO.File]::WriteAllText($escaped, '{"musicId":1,"fields":{"genre":"' + ('歌' * 720000) + '"}}')
foreach ($route in 'online','offline') {
    if ($route -eq 'offline') { . $closePlayer }
    $null = Invoke-Query $route @('batch','preview','--input',$badFile) 'invalid_arguments'
    $null = Invoke-Query $route @('batch','preview','--input',$escaped) 'too_large'
}
. $openPlayer
Write-Host 'PASS both routes reject malformed UTF-8 and post-serialization frames over 4 MiB'

function Test-RefusedEdit([string]$testId, $candidate, [string]$reason) {
    $file = "$root\$testId.jsonl"
    $candidate | ConvertTo-Json -Compress -Depth 10 | Set-Content $file -Encoding utf8
    $result = (Invoke-Query 'online' @('batch','preview','--input',$file)).data.items[0]
    Assert-Fixture ($result.state -eq $reason) "$testId preview expected $reason got $($result.state)"
    $null = Invoke-Query 'online' @('batch','stage','--batch-id',$testId,'--input',$file) $reason
}
Test-RefusedEdit 'unsupported' (New-EditItem 16 @{catalogNumber='CAT-1'} -ToFile) 'unsupported_tag'
Test-RefusedEdit 'disk' (New-EditItem 24 @{composer='Incorrect'} 'fill') 'present_in_file'
$staleId = New-EditItem 24 @{conductor='Conductor'} 'fill'
$staleId.taskId = 'a' * 64
Test-RefusedEdit 'staleId' $staleId 'source_changed'
Set-PlayerState 'check-album-unread' '3'
Set-PlayerState 'stale-album' '3'
Assert-Fixture ((Get-FileHash "$media\edit24.flac").Hash -eq $flacHash -and (Get-FileHash $mp3).Hash -eq $mp3Hash) 'Preflight mutated a file'
Write-Host 'PASS disk tags, stale task, unread album protection, stale album snapshot and unsupported MP3 field are guarded before writes'

# v26 重绑定（含迁出再迁回同组）后，二次 correct + undo 不得通过 RestoresChangeId 复活旧批次的撤销权限。
$rebindB1 = New-EditBatch 'rebind-b1' @((New-EditItem 24 @{year='2010'}))
$null = Invoke-Query 'online' $rebindB1
Set-PlayerState 'rebind-track|24|122' '3'
Set-PlayerState 'rebind-track|24|124' '3'
$rebindB2 = New-EditBatch 'rebind-b2' @((New-EditItem 24 @{year='2012'}))
$null = Invoke-Query 'online' $rebindB2
$null = Invoke-Query 'online' (Get-EditUndo 'rebind-b2')
$blockedRebind = (Invoke-Query 'online' @('batch','undo-plan','rebind-b1')).batch
Assert-Fixture ($blockedRebind.items[0].state -eq 'ownership_changed') "Secondary correct+undo resurrected a rebound batch (got $($blockedRebind.items[0].state))"
$restoreYear24 = New-EditBatch 'rebind-reset' @((New-EditItem 24 @{year='2001'}))
$null = Invoke-Query 'online' $restoreYear24
Write-Host 'PASS v26 Automation_Rebind cannot be bypassed via secondary correct + undo'

$caseWrite = New-EditBatch 'case' @((New-EditItem 24 @{year='2011';composer='Library only'}))
$null = Invoke-Query 'online' $caseWrite
Set-PlayerState 'case-write' '3'
$tags = (& $ffprobe -v error -show_entries 'format_tags' -of json "$media\EDIT24.flac" | ConvertFrom-Json).format.tags
Assert-Fixture ($tags.genre -eq 'Jazz' -and $tags.composer -eq 'Writer' -and $tags.date -eq '2001') ("Wrong queued tags " + ($tags | ConvertTo-Json -Compress))
Write-Host 'PASS editor lock and cancellation, case-only rename and old empty baseline cannot leak or erase tags in a queued file write'

Set-PlayerState 'legacy-lyrics' '3'
Test-RefusedEdit 'legacy' (New-EditItem 19 @{title='Renamed'} 'regroup') 'needs_lyrics_read'
Test-RefusedEdit 'legacy-target' (New-EditItem 23 @{title='Title 19';album='Collection 19'} 'regroup' -destination 119) 'needs_lyrics_read'
Set-PlayerState 'read-legacy' '3'
Write-Host 'PASS legacy lyrics guard on renamed and destination groups'

Set-PlayerState 'cache-override' '3'
$uncached = (Invoke-Query 'online' @('lyrics','export','--music-id','7')).data.items[0]
Assert-Fixture ($uncached.task.taskId) 'Stale cache override suppressed export'
[IO.File]::WriteAllText("$media\edit26.lrc", '[00:00.00]A new dawn')
$task26 = (Invoke-Query 'online' @('lyrics','export','--music-id','26')).data.items[0].task
$lazyArgs = New-EditBatch 'lazy' @(@{musicId=26;taskId=$task26.taskId;lines=@(@{id=1;text='新的黎明'})}) -Offline
$null = Invoke-Query 'offline' $lazyArgs
$proc.Dispose()
. $openPlayer
Set-PlayerState 'lazy-lyrics' '3'
$accepted = (Invoke-Query 'online' @('lyrics','export','--music-id','26')).data.items[0]
Assert-Fixture ($accepted.state -eq 'translation_present') 'Lazy lyrics creation hid the accepted translation'
Set-PlayerState "cache-copy|$($task26.originalHash)" '3'
$removed = (Invoke-Query 'online' (Get-EditUndo 'lazy')).batch
Assert-Fixture ($removed.batch.changed -eq 1) 'Lazy lyrics creation blocked undo'
$cached = (Invoke-Query 'online' @('lyrics','export','--music-id','26')).data.items[0]
Assert-Fixture ($cached.state -eq 'translation_present') 'Undo removed a shared cache'
Write-Host 'PASS cache override source matching, file translation survives first play, undo preserves an independent shared cache'

$blank = New-EditItem 21 @{title='Restored';artist='Performer';album='Restored album'} 'regroup'
$displayArgs = New-EditBatch 'placeholders' @($blank)
$displayResult = (Invoke-Query 'online' $displayArgs).batch
Assert-Fixture ($displayResult.publication -eq 'applied' -and
    (Get-Content "$local\published.log" | Where-Object { $_ -like '21|Restored|*' })) 'Playback delta missing'
Set-PlayerState 'rescan-missing' '3'
$reverseScan = (Invoke-Query 'online' (Get-EditUndo 'placeholders')).batch
Assert-Fixture ($reverseScan.batch.changed -eq 3) ('Rescan blocked regroup undo ' + ($reverseScan | ConvertTo-Json -Depth 8 -Compress))
Write-Host 'PASS scan with missing tags, live playback delta, lazy shared lyrics and group reversal'

$excluded = New-EditBatch 'excluded' @((New-EditItem 22 @{genre='Soul'}),(New-EditItem 23 @{genre='Soul'})) -Skip -RequireApproval
Set-PlayerState 'approve|excluded|apply' '3'
Set-PlayerState 'missing' '3'
Set-PlayerState 'revoke|excluded|apply' '3'
$null = Invoke-Query 'online' $excluded 'approval_required'
Set-PlayerState 'approve|excluded|apply' '3'
Set-PlayerState 'available' '3'
$subset = (Invoke-Query 'online' $excluded).batch
Assert-Fixture ($subset.batch.changed -eq 1 -and $subset.items[0].state -eq 'target_changed' -and
    (Get-EditTrack 22).fields.genre -eq 'Blues') 'A restored target inherited excluded approval'
$null = Invoke-Query 'online' (Get-EditUndo 'excluded' @('--only-music-id','23'))
$pair = New-EditBatch 'pair' @((New-EditItem 22 @{year='2007'}),(New-EditItem 23 @{year='2007'}))
$null = Invoke-Query 'online' $pair
Set-PlayerState 'delete-target' '3'
$subset = (Invoke-Query 'online' (Get-EditUndo 'pair' @('--only-music-id','23'))).batch
Assert-Fixture ($subset.batch.changed -eq 1 -and $subset.batch.conflicts -eq 0 -and (Get-EditTrack 23).fields.year -eq '2001') 'Deleted target blocked partial undo'
Write-Host 'PASS revocation with unavailable track, excluded target stays excluded, deleted track does not block scoped undo'

function Wait-FixtureFile([string]$file) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $file)) {
        if ($watch.Elapsed.TotalSeconds -gt 10) { throw "Timed out waiting for $file" }
        Start-Sleep -Milliseconds 25
    }
}
$guardedApply = New-EditBatch 'cleanup' @((New-EditItem 25 @{genre='Funk'} -ToFile))
$sealedCleanup = (Invoke-Query 'online' @('batch','status','cleanup')).batch.batch
foreach ($reason in 'cancel','eof') {
    Set-PlayerState 'hold-gate' '3'
    $mcp = Start-FixtureProcess $cli @('mcp','--access','write')
    try {
        $null = Initialize-McpSession
        $running = @{jsonrpc='2.0';id='inflight';method='tools/call';params=@{name='batch_apply';arguments=@{
            mode='online';batchId='cleanup';planHash=$sealedCleanup.planHash;requestId="cleanup.$reason"}}}
        $mcp.StandardInput.WriteLine(($running | ConvertTo-Json -Depth 10 -Compress))
        Wait-FixtureFile "$local\waiting.txt"
        if ($reason -eq 'cancel') {
            $mcp.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"inflight"}}')
        } else { $mcp.StandardInput.Close() }
        Wait-FixtureFile "$local\waiting.txt.cancelled"
        if ($reason -eq 'cancel') { $null = Invoke-McpRequest 'ping' @{} }
    } finally {
        Set-PlayerState 'release-gate' '3'
        Stop-McpSession
    }
    $null = Invoke-Query 'online' @('request','status',"cleanup.$reason") 'request_not_found'
    Assert-Fixture ((Get-EditTrack 25).fields.genre -eq 'Blues' -and (Get-FileHash "$media\edit25.flac").Hash -eq $flacHash) 'Disconnected client committed'
}
Write-Host 'PASS in-flight MCP cancellation and EOF release the player gate without receipts or file writes'

Set-PlayerState 'try-rename' '3'
Set-PlayerState 'fault-cleanup' '3'
$unclean = (Invoke-Query 'online' $guardedApply).batch
Assert-Fixture ($unclean.batch.changed -eq 1 -and $unclean.recovery -eq 'recovery_required' -and
    $unclean.publication -eq 'applied' -and (Get-Content "$local\published.log" | Where-Object { $_ -like '25|*|Funk|*' })) 'Post-commit failure suppressed publication'
$known = (Invoke-Query 'online' @('request','status','cleanup.apply')).batch
Assert-Fixture ($known.recovery -eq 'recovery_required' -and $known.batch.changed -eq 1) 'Committed receipt hidden'
$null = Invoke-Query 'online' @('tracks','list') 'recovery_required'
Set-PlayerState 'recover' '3'
. $closePlayer
$known = (Invoke-Query 'offline' @('request','status','cleanup.apply')).batch
Assert-Fixture ($known.recovery -eq 'recovery_required' -and $known.batch.changed -eq 1) 'Committed offline receipt hidden'
. $openPlayer
Test-AudioTags "$media\edit25.flac" 'Funk'
$cleanUndo = Get-EditUndo 'cleanup'
Set-PlayerState 'try-rename' '3'
Set-PlayerState 'lock-undo' '3'
Set-PlayerState 'fault-cleanup' '3'
$committedUndo = (Invoke-Query 'online' $cleanUndo).batch
Assert-Fixture ($committedUndo.recovery -eq 'recovery_required' -and $committedUndo.batch.changed -eq 1) 'Missing undo receipt'
Set-PlayerState 'recover' '3'
. $closePlayer
$leftover = @(Get-ChildItem -LiteralPath $media -Filter '.sincerus-*.undo' -File)
Assert-Fixture ($leftover.Count -eq 1) 'Missing undo temporary file'
$locked = [IO.File]::Open($leftover[0].FullName,'Open','Read','None')
try {
    . $openPlayer
    $receipt = (Invoke-Query 'online' @('request','status','cleanup.undo')).batch
    $cleanupStatus = (Invoke-Query 'online' @('batch','status',$receipt.batch.batchId)).batch
    Assert-Fixture ($receipt.recovery -eq 'cleanup_pending' -and $cleanupStatus.recovery -eq 'cleanup_pending' -and
        (Get-EditTrack 25).fields.genre -eq 'Blues') 'Locked undo remnant blocked the library or hid the recovery state'
    Set-PlayerState 'queue-blocked' '3'
    . $closePlayer
} finally { $locked.Dispose() }
. $openPlayer
Assert-Fixture (Test-Path -LiteralPath $leftover[0].FullName) 'More than four pending files checked at startup'
. $closePlayer
. $openPlayer
Set-PlayerState 'clear-blocked' '3'
Assert-Fixture (!(Test-Path -LiteralPath $leftover[0].FullName)) 'Verified undo remnant not retried'
$finished = (Invoke-Query 'online' @('request','status','cleanup.undo')).batch
Assert-Fixture (!$finished.PSObject.Properties['recovery'] -and $finished.batch.changed -eq 1) 'Completed cleanup not reflected on receipt'
Write-Host 'PASS locked undo file leaves the committed library usable and is removed on the next successful verification'
Assert-Fixture ((Get-FileHash "$media\edit25.flac").Hash -eq $flacHash -and
    @(Get-Content "$local\rename.log").Count -eq 2) 'Preparation did not protect both original files'
Write-Host 'PASS source rename blocked during apply and undo, post-commit cleanup failure preserves publication and receipt, restart recovery'

# 已提交撤销的临时文件后来被修改，长度和修改时间仍相同。只可重试核验，不能按文件名删除。
$checkRemnant = New-EditBatch 'remnant' @((New-EditItem 25 @{genre='Soul'} -ToFile))
$null = Invoke-Query 'online' $checkRemnant
$undoRemnant = Get-EditUndo 'remnant'
Set-PlayerState 'lock-undo' '3'
$pendingRemnant = (Invoke-Query 'online' $undoRemnant).batch
Assert-Fixture ($pendingRemnant.recovery -eq 'cleanup_pending' -and $pendingRemnant.publication -eq 'applied') 'Undo remnant status missing'
. $closePlayer
$leftover = @(Get-ChildItem -LiteralPath $media -Filter '.sincerus-*.undo' -File)
Assert-Fixture ($leftover.Count -eq 1) 'No pending remnant'
$remnantPath = $leftover[0].FullName
$remnantTime = [IO.File]::GetLastWriteTimeUtc($remnantPath)
$remnantBytes = [IO.File]::ReadAllBytes($remnantPath)
$remnantBytes[-1] = $remnantBytes[-1] -bxor 1
[IO.File]::WriteAllBytes($remnantPath,$remnantBytes)
[IO.File]::SetLastWriteTimeUtc($remnantPath,$remnantTime)
$altered = (Get-FileHash -LiteralPath $remnantPath).Hash
. $openPlayer
$pendingRemnant = (Invoke-Query 'online' @('request','status','remnant.undo')).batch
Assert-Fixture ($pendingRemnant.recovery -eq 'cleanup_pending' -and (Get-FileHash -LiteralPath $remnantPath).Hash -eq $altered) 'Changed remnant deleted'
. $closePlayer
$remnantBytes[-1] = $remnantBytes[-1] -bxor 1
[IO.File]::WriteAllBytes($remnantPath,$remnantBytes)
[IO.File]::SetLastWriteTimeUtc($remnantPath,$remnantTime)
. $openPlayer
Assert-Fixture (!(Test-Path -LiteralPath $remnantPath) -and (Get-FileHash "$media\edit25.flac").Hash -eq $flacHash) 'Verified cleanup or original bytes missing'
Write-Host 'PASS cleanup preserves a modified undo remnant with the same size and time, then removes the verified copy'
