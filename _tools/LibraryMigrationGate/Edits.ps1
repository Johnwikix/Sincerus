#Requires -Version 7.0
# Only dot-source from the isolated, random test package in Msix.ps1.
$ffmpeg = (Get-Command ffmpeg.exe -ErrorAction Stop).Source
$ffprobe = (Get-Command ffprobe.exe -ErrorAction Stop).Source
$cover = Join-Path $repo 'Assets\Square44x44Logo.targetsize-16.png'
foreach ($ext in 'flac','mp3') {
    & $ffmpeg -hide_banner -loglevel error -f lavfi -i 'sine=frequency=440:duration=2' -i $cover -map '0:a' -map '1:v' -c:v copy `
        -disposition:v attached_pic -metadata 'title=Old' -metadata 'artist=Artist' -metadata 'album=Collection' `
        -metadata 'date=2001' -metadata 'genre=Blues' -metadata 'comment=Keep this' -metadata 'lyrics=Keep these lyrics' `
        -metadata 'track=1/10' -metadata 'composer=Writer' "$root\seed.$ext"
    Assert-Fixture ($LASTEXITCODE -eq 0) 'Cannot generate audio fixture'
}
$media = Split-Path -Parent $db
foreach ($number in 11..26) {
    $ext = if ($number -eq 16) { 'mp3' } else { 'flac' }
    $directory = if ($number -eq 20) { $local } else { $media }
    $audio = if ($number -eq 21) { "$root\install\blank.flac" } else { "$root\seed.$ext" }
    Copy-Item -LiteralPath $audio -Destination "$directory\edit$number.$ext"
    [IO.File]::SetAttributes("$directory\edit$number.$ext", [IO.FileAttributes]::Normal)
}
$flac = "$media\edit11.flac"
$mp3 = "$media\edit16.mp3"
$flacHash = (Get-FileHash -LiteralPath $flac).Hash
$mp3Hash = (Get-FileHash -LiteralPath $mp3).Hash
Set-PlayerState '3' '3'
Set-PlayerState 'seed-edits' '3'

$openPlayer = {
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '3'
}
$closePlayer = {
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
}

function Get-EditTrack([int]$number, [string]$route = 'online') {
    $tracks = (Invoke-Query $route @('tracks','list','--limit','50')).data.items.track
    return $tracks | Where-Object musicId -EQ $number
}
function New-EditItem([int]$number, [hashtable]$values, [string]$intent = 'correct', [switch]$ToFile,
                      [switch]$ReadTags, [int]$destination = -1) {
    $current = Get-EditTrack $number
    $item = @{musicId=$number;taskId=$current.taskId;metadataRevision=$current.metadataRevision
        fields=$values;intent=$intent;evidence='Fixture booklet, page 1'}
    if ($ToFile) { $item.writeFile = $true }
    if ($ReadTags) { $item.readTags = $true }
    if ($destination -ge 0) { $item.targetSongId = $destination }
    return $item
}
function New-EditBatch([string]$batchId, [array]$items, [switch]$Offline, [switch]$Skip, [switch]$RequireApproval) {
    $file = Join-Path $root "$batchId.jsonl"
    $items | ForEach-Object { $_ | ConvertTo-Json -Depth 10 -Compress } | Set-Content -LiteralPath $file -Encoding utf8
    $preview = (Invoke-Query 'online' @('batch','preview','--input',$file)).data.items
    foreach ($proposal in $preview) {
        Assert-Fixture ($proposal.state -in 'would_edit','would_fill','would_translate') "$batchId preview $($proposal.state)"
    }
    $route = 'online'
    if ($Offline) {
        Set-PlayerState 'stop' 'closed'
        $route = 'offline'
        $check = (Invoke-Query 'offline' @('batch','preview','--input',$file)).data.items
        Assert-Fixture (($preview | ConvertTo-Json -Compress -Depth 20) -ceq ($check | ConvertTo-Json -Compress -Depth 20)) 'Offline plan mismatch'
    }
    $stage = (Invoke-Query $route @('batch','stage','--batch-id',$batchId,'--input',$file,'--request-id',"$batchId.stage")).batch.batch
    $options = @('batch','seal',$batchId,'--plan-hash',$stage.planHash,'--request-id',"$batchId.seal")
    if ($Skip) { $options += @('--on-conflict','skip-conflicts') }
    $plan = (Invoke-Query $route $options).batch.batch
    Assert-Fixture (-not $plan.requiresApproval) "$batchId unexpectedly required approval under three-tier policy"
    $applyArgs = @('batch','apply',$batchId,'--plan-hash',$plan.planHash,'--request-id',"$batchId.apply")
    if ($RequireApproval) {
        Set-PlayerState "mark-approval|$batchId" '3'
        $null = Invoke-Query 'online' $applyArgs 'approval_required'
        $null = Invoke-Query 'online' @('request','status',"$batchId.apply") 'request_not_found'
    }
    return $applyArgs
}
function Get-EditUndo([string]$batchId, [string[]]$options = @(), [string]$suffix = 'undo') {
    $plan = (Invoke-Query 'online' (@('batch','undo-plan',$batchId) + $options)).batch
    $reverse = @('batch','undo',$batchId,'--plan-hash',$plan.undoHash,'--request-id',"$batchId.$suffix") + $options
    if ($plan.approval -eq 'required') {
        $null = Invoke-Query 'online' $reverse 'approval_required'
        Set-PlayerState "approve|$batchId|undo" '3'
    }
    return $reverse
}
function Test-AudioTags([string]$path, [string]$genre, [string]$title = 'Old') {
    $probe = & $ffprobe -v error -show_entries 'format_tags:stream=codec_name' -of json $path | ConvertFrom-Json
    $tags = $probe.format.tags
    Assert-Fixture ($tags.genre -ceq $genre -and $tags.title -ceq $title -and $tags.comment -ceq 'Keep this' -and
        $tags.lyrics -ceq 'Keep these lyrics' -and $tags.track -eq '1/10' -and $tags.composer -eq 'Writer' -and
        $probe.streams.codec_name -contains 'png') "Wrong audio tags: $($tags | ConvertTo-Json)"
    $seed = "$root\seed$([IO.Path]::GetExtension($path))"
    $before = & $ffmpeg -v error -i $seed -map '0:a' -c:a copy -f hash -hash SHA256 -
    $after = & $ffmpeg -v error -i $path -map '0:a' -c:a copy -f hash -hash SHA256 -
    Assert-Fixture ($before -and $before -eq $after) 'Encoded audio changed'
}

# 二档允许数据库读写，必须提前拦截 writeFile: true 并返回 file_write_disabled（退出码 3）。
Set-PlayerState '2' '2'
$tier2File = New-EditItem 16 @{genre='Pop'} -ToFile
$tier2File | ConvertTo-Json -Depth 10 -Compress | Set-Content "$root\tier2-file.jsonl" -Encoding utf8
$tier2Preview = (Invoke-Query 'online' @('batch','preview','--input',"$root\tier2-file.jsonl")).data.items[0]
Assert-Fixture ($tier2Preview.state -eq 'file_write_disabled') 'Tier 2 preview allowed writeFile'
$stageProc = Start-FixtureProcess $cli @('batch','stage','--batch-id','deny-tier2','--input',"$root\tier2-file.jsonl",'--mode','online','--json')
try {
    $stageOut = $stageProc.StandardOutput.ReadToEndAsync()
    Assert-Fixture ($stageProc.WaitForExit(15000) -and $stageProc.ExitCode -eq 3 -and
        ($stageOut.Result | ConvertFrom-Json).code -eq 'file_write_disabled') 'Tier 2 stage did not reject writeFile with exit code 3'
} finally { $stageProc.Dispose() }
Set-PlayerState '3' '3'
Write-Host 'PASS tier 2 blocks writeFile in preview and stage with file_write_disabled (exit 3)'

if ((Get-Item -LiteralPath "$local\edit20.flac").Attributes -band [IO.FileAttributes]::Encrypted) {
    $encrypted = New-EditItem 20 @{genre='Pop'} -ToFile
    $encrypted | ConvertTo-Json -Depth 10 -Compress | Set-Content "$root\encrypted.jsonl"
    $null = Invoke-Query 'online' @('batch','stage','--batch-id','efs','--input',"$root\encrypted.jsonl") 'unsupported_attributes'
}
. "$PSScriptRoot\Consistency.ps1"

$privateEvidence = New-EditItem 11 @{year='2014'}
$privateEvidence.evidence = 'https://example.invalid/booklet?private=fixture'
$privateEvidence | ConvertTo-Json -Compress -Depth 10 | Set-Content "$root\evidence.jsonl"
. $closePlayer
$invalid = (Invoke-Query 'offline' @('batch','preview','--input',"$root\evidence.jsonl")).data.items[0]
Assert-Fixture ($invalid.state -eq 'invalid_proposal') 'Sensitive URL allowed'
. $openPlayer
$dupe = @((New-EditItem 11 @{title='Another'} 'regroup'), (New-EditItem 11 @{genre='Jazz'}))
$dupe | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 10 } | Set-Content "$root\dupe.jsonl"
$null = Invoke-Query 'online' @('batch','preview','--input',"$root\dupe.jsonl") 'duplicate_target'
$correction = New-EditItem 11 @{year='2014';genre='Jazz'}
$correction | ConvertTo-Json -Depth 10 -Compress | Set-Content "$root\correction.jsonl"
$normal = New-EditItem 11 @{genre='Jazz'} 'fill'
$normal | ConvertTo-Json -Depth 10 -Compress | Set-Content "$root\fill.jsonl"
$null = Invoke-Query 'online' @('batch','stage','--batch-id','deny','--input',"$root\fill.jsonl") 'already_present'
$applyArgs = New-EditBatch 'correct' @($correction) -Offline
$proc.Dispose()
. $openPlayer
Set-PlayerState 'mark-approval|correct' '3'
$null = Invoke-Query 'online' $applyArgs 'approval_required'
$null = Invoke-Query 'online' @('request','status','correct.apply') 'request_not_found'
Set-PlayerState 'approve|correct|apply' '3'
Set-PlayerState 'revoke|correct|apply' '3'
$null = Invoke-Query 'online' $applyArgs 'approval_required'
Set-PlayerState 'approve|correct|apply' '3'
$edited = (Invoke-Query 'online' $applyArgs).batch
Assert-Fixture ($edited.batch.changed -eq 2 -and (Get-FileHash $flac).Hash -eq $flacHash) 'Library-only correction wrote audio'
Set-PlayerState 'check-scan' '3'
$redo = New-EditBatch 'second' @((New-EditItem 11 @{year='2018'}))
$null = Invoke-Query 'online' $redo
$blockedPlan = (Invoke-Query 'online' @('batch','undo-plan','correct')).batch
Assert-Fixture ($blockedPlan.items.state -contains 'ownership_changed') 'Earlier correction could overwrite later correction'
$null = Invoke-Query 'online' (Get-EditUndo 'second')
$partial = Get-EditUndo 'correct' @('--only-music-id','11','--only-fields','year') 'year'
. $closePlayer
$half = (Invoke-Query 'offline' $partial).batch.batch
$edited = Get-EditTrack 11 'offline'
Assert-Fixture ($half.changed -eq 1 -and $edited.fields.year -eq '2001' -and $edited.fields.genre -eq 'Jazz') 'Scoped undo failed'
. $openPlayer
$null = Invoke-Query 'online' (Get-EditUndo 'correct' @('--only-fields','genre') 'genre')
Assert-Fixture ((Get-EditTrack 11).fields.genre -eq 'Blues') 'Second partial undo failed'
Write-Host 'PASS approval, revocation, offline plan parity, protected disk baseline, stacked corrections and field-scoped undo'

$read = New-EditItem 15 @{composer='Incorrect'} 'fill' -ReadTags
$read | ConvertTo-Json -Compress -Depth 10 | Set-Content "$root\read.jsonl"
$null = Invoke-Query 'online' @('batch','stage','--batch-id','read1','--input',"$root\read.jsonl") 'present_in_file'
$read = New-EditItem 15 @{conductor='Conductor'} 'fill' -ReadTags
$readArgs = New-EditBatch 'optional' @($read)
$receipt = (Invoke-Query 'online' $readArgs).batch
$edited = Get-EditTrack 15
Assert-Fixture ($receipt.batch.changed -eq 2 -and $edited.additionalMetadataRead -and $edited.fields.conductor -eq 'Conductor' -and
    $edited.fields.composer -eq 'Writer' -and $edited.fields.genre -eq 'Blues') 'Six-tag baseline was lost'
$null = Invoke-Query 'online' (Get-EditUndo 'optional')
Assert-Fixture (-not (Get-EditTrack 15).additionalMetadataRead) 'Unread baseline was not restored'
$again = New-EditBatch 'optional2' @((New-EditItem 15 @{conductor='Conductor'} 'fill' -ReadTags))
$null = Invoke-Query 'online' $again
Set-PlayerState 'baseline-aba' '3'
$keepBaseline = (Invoke-Query 'online' (Get-EditUndo 'optional2' @('--on-conflict','skip-conflicts'))).batch
$edited = Get-EditTrack 15
Assert-Fixture ($keepBaseline.items.state -contains 'baseline_in_use' -and $edited.additionalMetadataRead -and
    $edited.fields.conductor -eq '' -and $edited.fields.composer -ceq 'Writer') 'Optional baseline ABA lost'
Write-Host 'PASS on-disk presence blocks fill, approved full optional tag read, unread-state restoration and ABA guard'

# A group operation owns the source and destination. Neither order may slip through sealing.
foreach ($first in 11,12) {
    $nameOfBatch = "overlap$first"
    $combined = @((New-EditItem 11 @{title='Group'} 'regroup'),(New-EditItem 12 @{genre='Rock'}))
    if ($first -eq 12) { [array]::Reverse($combined) }
    $combined | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 10 } | Set-Content "$root\overlap.jsonl"
    $stage = (Invoke-Query 'online' @('batch','stage','--batch-id',$nameOfBatch,'--input',"$root\overlap.jsonl")).batch.batch
    $null = Invoke-Query 'online' @('batch','seal',$nameOfBatch,'--plan-hash',$stage.planHash) 'overlapping_dependencies'
    $null = Invoke-Query 'online' @('batch','cancel',$nameOfBatch,'--version',"$($stage.version)")
}
Write-Host 'PASS overlapping source and target proposals rejected in both orders'

$groupArgs = New-EditBatch 'merge' @((New-EditItem 11 @{title='Group'} 'regroup'))
$plan = (Invoke-Query 'online' @('batch','show','merge')).batch.items[0].edit.group
Assert-Fixture ($plan.action -eq 'merge' -and $plan.targetSongId -eq 112 -and $plan.movingEntries -eq 2 -and $plan.preserveLyrics) 'Wrong merge preview'
. $closePlayer
$merged = (Invoke-Query 'offline' $groupArgs).batch
Assert-Fixture ($merged.items[0].groupOperationId -gt 0 -and (Get-EditTrack 11 'offline').songId -eq 112) 'Merge not committed'
. $openPlayer
Set-PlayerState 'check-merge' '3'
Set-PlayerState 'check-scan' '3'
$back = (Invoke-Query 'online' (Get-EditUndo 'merge')).batch
Assert-Fixture ($back.items[0].groupOperationId -eq $merged.items[0].groupOperationId -and $back.batch.changed -eq 1) 'Wrong reverse operation'
Set-PlayerState 'check-restored' '3'
$splitArgs = New-EditBatch 'split' @((New-EditItem 13 @{title='New';artist='Artist / Other'} 'regroup' -destination 0))
Set-PlayerState 'queue-unrelated' '3'
$split = (Invoke-Query 'online' $splitArgs).batch
Set-PlayerState 'check-queue' '3'
Assert-Fixture ($split.batch.changed -eq 2 -and (Get-EditTrack 13).songId -ne 113 -and (Get-EditTrack 14).songId -eq 113) 'Bad split'
$null = Invoke-Query 'online' @('batch','undo-plan','split','--only-fields','artist') 'partial_dependency'
$inverse = (Invoke-Query 'online' @('batch','undo-plan','split')).batch.items[0].edit.restoreGroup
Assert-Fixture ($inverse.fromSongId -eq (Get-EditTrack 13).songId -and $inverse.toSongId -eq 113 -and
    $inverse.removeCreatedSong -and !$inverse.removeCreatedOverride) 'Wrong inverse group scope'
Set-PlayerState 'v25-split' '3'
$null = Invoke-Query 'online' @('batch','undo-plan','split') 'schema_upgraded'
Set-PlayerState 'restore-v28-split' '3'
$unsplit = Get-EditUndo 'split'
. $closePlayer
$null = Invoke-Query 'offline' $unsplit
Assert-Fixture ((Get-EditTrack 13 'offline').songId -eq 113) 'Bad split recovery'
. $openPlayer
$moveArgs = New-EditBatch 'move' @((New-EditItem 13 @{title='Group'} 'regroup' -destination 112))
$null = Invoke-Query 'online' $moveArgs
Assert-Fixture ((Get-EditTrack 13).songId -eq 112) 'Targeted move failed'
Set-PlayerState 'change-playlist' '3'
$blocked = (Invoke-Query 'online' (Get-EditUndo 'move' @('--on-conflict','skip-conflicts'))).batch
Assert-Fixture ($blocked.items[0].state -eq 'group_changed' -and $blocked.batch.changed -eq 0 -and
    (Get-EditTrack 13).title -ceq 'Group') 'Playlist edit overwritten by undo'
Write-Host 'PASS targeted offline merge, lyrics override, playlist duplicates, favorite and unrelated queue, split and protected later playlist edit'

$fileItem = New-EditItem 11 @{title='Single';genre='Jazz'} 'regroup' -ToFile
$fileArgs = New-EditBatch 'audio' @($fileItem) -RequireApproval
Set-PlayerState 'deny-files|audio|apply' '3'
$null = Invoke-Query 'online' $fileArgs 'approval_required'
Assert-Fixture ((Get-FileHash $flac).Hash -eq $flacHash) 'Changed before approval'
Set-PlayerState 'approve|audio|apply' '3'
Set-PlayerState 'fault' '3'
$null = Invoke-Query 'online' $fileArgs 'constraint_failed'
Assert-Fixture ((Get-FileHash $flac).Hash -eq $flacHash -and (Get-EditTrack 11).title -ceq 'Old') 'File remained after receipt rollback'
Set-PlayerState 'recover' '3'
Set-PlayerState 'crash-prepare' '3'
$null = Invoke-Query 'online' $fileArgs 'outcome_unknown'
Assert-Fixture ($proc.WaitForExit(5000) -and $proc.ExitCode -eq 88 -and (Get-FileHash $flac).Hash -eq $flacHash -and
    @(Get-ChildItem -LiteralPath $media -Filter '.sincerus-*' -File).Count -eq 0) 'Orphaned copy after preparation crash'
$proc.Dispose()
. $openPlayer
Set-PlayerState 'crash-replace' '3'
$null = Invoke-Query 'online' $fileArgs 'outcome_unknown'
Assert-Fixture ($proc.WaitForExit(5000) -and $proc.ExitCode -eq 87 -and (Get-FileHash $flac).Hash -ne $flacHash) 'Missed replacement crash'
$null = Invoke-Query 'offline' @('tracks','list') 'recovery_required'
$proc.Dispose()
. $openPlayer
Assert-Fixture ((Get-FileHash $flac).Hash -eq $flacHash -and (Get-EditTrack 11).title -ceq 'Old') 'Startup did not recover original'
$null = Invoke-Query 'online' @('request','status','audio.apply') 'request_not_found'
. $closePlayer
$saved = (Invoke-Query 'offline' $fileArgs).batch
Assert-Fixture ($saved.items[0].fileState -eq 'backed_up' -and $saved.batch.changed -eq 2 -and
    (Get-EditTrack 11 'offline').title -ceq 'Single') 'AOT file or group commit failed'
$writtenHash = (Get-FileHash $flac).Hash
Test-AudioTags $flac 'Jazz' 'Single'
$replay = (Invoke-Query 'offline' $fileArgs).batch
Assert-Fixture ($replay.batch.version -eq $saved.batch.version -and (Get-FileHash $flac).Hash -eq $writtenHash) 'File replayed'
. $openPlayer
$backups = @(Get-ChildItem -LiteralPath $media -Filter '.sincerus-*.bak' -File)
Assert-Fixture ($backups.Count -eq 1 -and (Get-FileHash $backups[0].FullName).Hash -eq $flacHash) 'Wrong file backup'
$backup = $backups[0].FullName
[IO.File]::Move($backup, "$backup.hidden")
$missing = (Invoke-Query 'online' @('batch','undo-plan','audio')).batch.items
Assert-Fixture ($missing[0].state -eq 'backup_missing') 'Missing backup ignored'
[IO.File]::Move("$backup.hidden", $backup)
$backupTime = [IO.File]::GetLastWriteTimeUtc($backup)
$bytes = [IO.File]::ReadAllBytes($backup)
$bytes[-1] = $bytes[-1] -bxor 1
[IO.File]::WriteAllBytes($backup, $bytes)
[IO.File]::SetLastWriteTimeUtc($backup, $backupTime)
$damaged = (Invoke-Query 'online' @('batch','undo-plan','audio')).batch.items
Assert-Fixture ($damaged[0].state -eq 'backup_changed' -and (Get-FileHash $flac).Hash -eq $writtenHash -and
    (Get-EditTrack 11).title -ceq 'Single') 'Damaged backup ignored'
$bytes[-1] = $bytes[-1] -bxor 1
[IO.File]::WriteAllBytes($backup, $bytes)
[IO.File]::SetLastWriteTimeUtc($backup, $backupTime)
Write-Host 'PASS missing and corrupted backups cannot restore any part of the item'
$restoreArgs = Get-EditUndo 'audio'
Set-PlayerState 'fault' '3'
$null = Invoke-Query 'online' $restoreArgs 'constraint_failed'
Assert-Fixture ((Get-FileHash $flac).Hash -eq $writtenHash -and (Get-EditTrack 11).title -ceq 'Single') 'Reversal was not rolled back'
Set-PlayerState 'recover' '3'
Set-PlayerState 'crash-replace' '3'
$null = Invoke-Query 'online' $restoreArgs 'outcome_unknown'
Assert-Fixture ($proc.WaitForExit(5000) -and $proc.ExitCode -eq 87 -and (Get-FileHash $flac).Hash -eq $flacHash) 'Missed reverse crash'
$proc.Dispose()
. $openPlayer
Assert-Fixture ((Get-FileHash $flac).Hash -eq $writtenHash -and (Get-FileHash $backup).Hash -eq $flacHash -and
    (Get-EditTrack 11).title -ceq 'Single') 'Rollback lost applied file or original backup after reverse crash'
$null = Invoke-Query 'online' @('request','status','audio.undo') 'request_not_found'
$restored = (Invoke-Query 'online' $restoreArgs).batch
Assert-Fixture ($restored.items[0].fileState -eq 'restored' -and (Get-FileHash $flac).Hash -eq $flacHash -and
    (Get-EditTrack 11).title -ceq 'Old') 'Original bytes or group not restored'
Assert-Fixture (@(Get-ChildItem -LiteralPath $media -Filter '.sincerus-*' -File).Count -eq 0) 'Orphan files after undo'
Write-Host 'PASS file consent, FLAC and regroup atomicity, receipt faults, exit during preparation, apply and undo exits before commit, startup recovery and exact original'

$mediaBatch = New-EditBatch 'multi' @((New-EditItem 16 @{genre='Pop'} -ToFile),(New-EditItem 17 @{genre='Folk'} -ToFile)) -RequireApproval
. $closePlayer
foreach ($reviewRun in 1..3) {
    $uiTest = Start-FixtureProcess $player @('--review-test')
    try {
        if (-not $uiTest.WaitForExit(35000)) { $uiTest.Kill(); throw 'WinUI approval test timed out' }
        $log = Get-Content "$local\review.log" -Raw -ErrorAction SilentlyContinue
        Assert-Fixture ($uiTest.ExitCode -eq 0) "Review run $reviewRun failed $($uiTest.ExitCode) $log $($uiTest.StandardError.ReadToEnd())"
    } finally { $uiTest.Dispose() }
    $afterDialog = (Invoke-Query 'offline' @('batch','status','multi')).batch
    Assert-Fixture ($afterDialog.approval -eq 'required' -and $afterDialog.batch.next -eq 0) 'Closing the dialog allowed file writes'
}
. $openPlayer
Write-Host 'PASS three WinUI approval launches, pre-show bindings, localized resources, paging, file consent and default cancel'
Set-PlayerState 'approve|multi|apply' '3'
$firstMedia = (Invoke-Query 'online' $mediaBatch).batch.batch
Assert-Fixture ($firstMedia.state -eq 'applying' -and $firstMedia.chunkSize -eq 1) 'File chunk size mismatch'
Test-AudioTags $mp3 'Pop'
. $closePlayer
$next = @('batch','resume','multi','--version',"$($firstMedia.version)",'--plan-hash',$firstMedia.planHash,'--request-id','multi.next')
$null = Invoke-Query 'offline' $next
. $openPlayer
$multiUndo = Get-EditUndo 'multi' @('--on-conflict','skip-conflicts')
$external = "$media\edit17.flac"
$timestamp = [IO.File]::GetLastWriteTimeUtc($external)
$data = [IO.File]::ReadAllBytes($external)
$data[-1] = $data[-1] -bxor 1
[IO.File]::WriteAllBytes($external,$data)
[IO.File]::SetLastWriteTimeUtc($external,$timestamp)
$externalHash = (Get-FileHash $external).Hash
$firstReverse = (Invoke-Query 'online' $multiUndo).batch
Assert-Fixture ($firstReverse.items[0].state -eq 'file_changed' -and (Get-FileHash $external).Hash -eq $externalHash) 'External edit lost'
Set-PlayerState 'revoke|multi|undo' '3'
$following = @('batch','resume',$firstReverse.batch.batchId,'--version',"$($firstReverse.batch.version)",
    '--plan-hash',$firstReverse.batch.planHash,'--request-id','multi.finish')
$null = Invoke-Query 'online' $following 'approval_required'
Set-PlayerState 'deny-files|multi|undo' '3'
Set-PlayerState 'approve|multi|undo' '3'
. $closePlayer
$lastReverse = (Invoke-Query 'offline' $following).batch.batch
Assert-Fixture ($lastReverse.changed -eq 1 -and $lastReverse.conflicts -eq 1 -and
    (Get-FileHash $mp3).Hash -eq $mp3Hash) 'MP3 undo failed'
. $openPlayer
Write-Host 'PASS MP3 ID3 lyrics and cover retained, multi-file resume and undo across modes, same-size same-time external change protected'

$mcp = Start-FixtureProcess $cli @('mcp','--access','write')
try {
    $null = Initialize-McpSession
    $item = New-EditItem 16 @{genre='Classical';year='2002'}
    $mcpPlan = (Invoke-McpTool 'batch_preview' @{items=@($item)}).data.items[0]
    Assert-Fixture ($mcpPlan.state -eq 'would_edit' -and -not $mcpPlan.edit.requiresApproval) 'Missing MCP correction plan'
    $staged = (Invoke-McpTool 'batch_stage' @{batchId='manual';frame=0;requestId='manual.stage';items=@($item)}).batch.batch
    $sealed = (Invoke-McpTool 'batch_seal' @{batchId='manual';frames=1;requestId='manual.seal';planHash=$staged.planHash}).batch.batch
    $apply = @{batchId='manual';planHash=$sealed.planHash;requestId='manual.apply'}
    $null = Invoke-McpRequest 'tools/call' @{name='batch_approve';arguments=@{batchId='manual'}} -32602
    $null = Invoke-McpTool 'batch_apply' $apply
    Set-PlayerState 'manual-genre' '3'
    $review = (Invoke-McpTool 'batch_undo_plan' @{batchId='manual';onConflict='skip-conflicts';onlyMusicId=16}).batch
    $result = (Invoke-McpTool 'batch_undo' @{batchId='manual';onConflict='skip-conflicts';onlyMusicId=16;
        planHash=$review.undoHash;requestId='manual.undo'}).batch
    $check = Get-EditTrack 16
    $batches = (Invoke-McpTool 'batch_list' @{limit=50}).batch.batches
    Assert-Fixture ($result.batch.conflicts -eq 1 -and $result.batch.changed -eq 1 -and $check.fields.genre -eq 'Manual' -and
        $check.fields.year -eq '2001' -and $batches.batchId -contains 'manual') 'MCP manual edit overwritten'
} finally { Stop-McpSession }
$oldBatch = New-EditBatch 'history' @((New-EditItem 18 @{year='2018'}))
$null = Invoke-Query 'online' $oldBatch
Set-PlayerState 'archive' '3'
. $closePlayer
. $openPlayer
$null = Invoke-Query 'online' $oldBatch 'history_expired'
$null = Invoke-Query 'online' @('batch','status','history') 'history_expired'
Assert-Fixture ((Get-EditTrack 18).fields.year -eq '2018') 'Active correction removed by archive'
$staleGrant = New-EditBatch 'old-grant' @((New-EditItem 19 @{year='2019'} -ToFile))
Set-PlayerState '1' '1'
Set-PlayerState '3' '3'
$null = Invoke-Query 'online' $staleGrant 'grant_changed'
Assert-Fixture ((Get-FileHash "$media\edit19.flac").Hash -eq $flacHash) 'Expired approval applied'
Write-Host 'PASS MCP correction and guarded undo, history discovery, expired receipts and stale grant rejection'
