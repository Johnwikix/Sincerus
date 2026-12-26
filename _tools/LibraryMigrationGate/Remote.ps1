# Only called after registration of an isolated test identity and creation of its private database.
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

Set-PlayerState '2' '2'
Set-PlayerState 'seed-remote' '2'
$issues = @('maintenance','sync-issues','--source-id','95','--limit','1')
$first = (Invoke-Query 'online' $issues).maintenance
Assert-Fixture ($first.syncIssues.Count -eq 1 -and $first.cursor -and $first.syncIssues[0].canRetry) 'First conflict page'
$online = (Invoke-Query 'online' @('maintenance','sync-status','--view','saved')).maintenance
Assert-Fixture ($online.snapshot -and $online.syncStatuses[0].conflicts -eq 2) 'Saved state during online access'
Set-PlayerState 'stop' 'closed'
$proc.Dispose()
$proc = $null
$source = (Invoke-Query 'offline' @('playlists','remote-list')).playlist
Assert-Fixture ($source.remoteSources[0].sourceId -eq 95) 'Missing sanitized source'
$saved = (Invoke-Query 'offline' @('maintenance','sync-status','--view','saved')).maintenance
Assert-Fixture ($saved.syncStatuses[0].PSObject.Properties.Name -notcontains 'isBusy' -and $saved.syncStatuses[0].conflicts -eq 2) 'Offline snapshot'
$second = (Invoke-Query 'offline' ($issues + @('--cursor',$first.cursor))).maintenance
Assert-Fixture ($second.syncIssues.Count -eq 1 -and $second.PSObject.Properties.Name -notcontains 'cursor' -and
    $second.syncIssues[0].issueId -ne $first.syncIssues[0].issueId) 'Second conflict page'
Assert-Fixture ((@($first,$saved,$source,$second) | ConvertTo-Json -Depth 24) -notmatch '127\.0\.0\.1|isolated-secret|private-test') 'Provider details leaked'
$null = Invoke-Query 'offline' @('maintenance','scan-trigger') 'invalid_arguments'
$null = Invoke-Query 'offline' @('maintenance','scan-trigger','--scope','all') 'network_required'
$null = Invoke-Query 'offline' @('playlists','remote-list','--source-id','95') 'network_required'
$null = Invoke-Query 'offline' @('playlists','remote-delete','1','--source-id','95','--remote-guid','fixture','--network','allow') 'plan_required'
$null = Invoke-Query 'offline' @('maintenance','sync-status') 'online_required'
$status = (Invoke-Query 'offline' @('maintenance','scan-status')).maintenance
Assert-Fixture ($status.snapshot -and $status.scanStatus.PSObject.Properties.Name -notcontains 'localBusy' -and $status.activeScans -eq 0) 'Fabricated scan state'
$resolve = @('maintenance','sync-resolve','--source-id','95','--issue-id',"$($second.syncIssues[0].issueId)",'--resolution','retry')
$null = Invoke-Query 'offline' $resolve 'state_conflict'
$null = Invoke-Query 'offline' ($resolve + @('--if-revision',('A'*64))) 'state_conflict'
$resolve += '--if-revision',$second.syncIssues[0].revision
$ack = (Invoke-Query 'offline' $resolve).maintenance
Assert-Fixture ($ack.resolutionState -eq 'accepted' -and $ack.issueResolved) 'Resolution acceptance'
$null = Invoke-Query 'offline' $resolve 'state_conflict'
$remaining = (Invoke-Query 'offline' $issues).maintenance
Assert-Fixture ($remaining.syncIssues.Count -eq 1 -and $remaining.PSObject.Properties.Name -notcontains 'cursor') 'Conflict was not resolved'
Write-Host 'PASS saved status, cross-route paging and redaction, revision-bound conflict resolution, offline network and delete guards'
