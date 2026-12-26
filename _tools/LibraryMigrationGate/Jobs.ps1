# Msix.ps1 -JobsOnly 使用同一份隔离库还原两个执行端的起点。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

function Wait-LibraryJob([string]$route,[string]$jobId,[string]$state='succeeded') {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 110
        try { $result = (Invoke-Query $route @('jobs','get',$jobId)).jobs }
        catch { if ($_.Exception.Message -match 'owner_busy') { continue }; throw }
        if ($result.job.state -eq $state) { return $result }
        if ($result.job.state -notin 'queued','running','canceling') { break }
    } while ($clock.Elapsed.TotalSeconds -lt 25)
    throw "Expected $jobId $state, got $($result | ConvertTo-Json -Compress -Depth 10)"
}

function Test-ManagedCopy([string]$route) {
    $accepted = Invoke-Query $route @('library','backup','--label','fixture','--request-id',"backup.$route")
    $jobId = $accepted.jobs.jobId
    Assert-Fixture ($jobId -cmatch '^[0-9a-f]{32}$' -and $accepted.receiptState -eq 'committed') 'Missing durable receipt'
    $done = Wait-LibraryJob $route $jobId
    Assert-Fixture ($done.job.executor -eq $route -and $done.job.completed -eq 1 -and $done.items[0].backupId -eq $jobId) 'Worker did not commit a backup'
    $again = Invoke-Query $route @('library','backup','--label','fixture','--request-id',"backup.$route")
    $saved = Invoke-Query $route @('request','status',"backup.$route")
    Assert-Fixture ($again.jobs.jobId -eq $jobId -and $saved.jobs.jobId -eq $jobId) 'Backup replay lost identity'
    $null = Invoke-Query $route @('library','backup','--request-id',"backup.$route") 'request_reused'
    $dir = Join-Path (Split-Path $db) "ManualBackups\$jobId"
    $manifest = Get-Content -LiteralPath "$dir\manifest.json" -Raw | ConvertFrom-Json
    Assert-Fixture ($manifest.digest -eq (Get-FileHash -LiteralPath "$dir\library.db").Hash -and
        $manifest.version -eq 30 -and $manifest.musicCount -ge 3 -and $manifest.songCount -ge 1 -and
        !(Test-Path "$dir\library.db-*") -and $manifest.externalDependencies -contains 'audio') 'Backup verification mismatch'
    $summary = (Invoke-Query $route @('library','backups','--kind','all')).jobs
    Assert-Fixture (($summary.backups | Where-Object backupId -EQ $jobId).status -eq 'verified' -and
        ($summary | ConvertTo-Json -Compress) -notmatch 'digest|fixture|[A-Z]:|library.db') 'Backup listing leaked a secret'
    Write-Host "PASS $route independent verified main database, replay and receipt"
}

Set-PlayerState '1' '1'
$null = Invoke-Query 'online' @('library','backup','--request-id','denied') 'access_denied'
$null = Invoke-Query 'online' @('jobs','list') 'access_denied'
Set-PlayerState '2' '2'
$mcp = Start-FixtureProcess $cli @('mcp','--access','write')
try {
    $tools = Initialize-McpSession
    Assert-McpCatalog $tools 'write'
    $sources = (Invoke-McpTool 'maintenance_sources').maintenance
    Assert-Fixture ($sources.snapshot -eq $false) 'Incorrect live source snapshot'
    $null = Invoke-McpTool 'maintenance_cache_stats'
    $null = Invoke-McpTool 'maintenance_cache_trim' @{scope='cli-audio';dryRun=$true}
    $accept = Invoke-McpTool 'library_doctor' @{scope='full';checks=@('version','files');limit=1;asJob=$true;requestId='check.full'}
} finally { Stop-McpSession }
$doctor = Wait-LibraryJob 'online' $accept.jobs.jobId
Assert-Fixture ($doctor.items.Count -gt 1 -and $doctor.items[0].doctor.checks.Count -gt 0) 'Persistent doctor did not page'
$page = (Invoke-Query 'online' @('jobs','get',$doctor.jobId,'--limit','1')).jobs
$next = (Invoke-Query 'online' @('jobs','get',$doctor.jobId,'--cursor',$page.cursor)).jobs
Assert-Fixture ($page.items.Count -eq 1 -and $next.items[0].sequence -eq 2) 'Incorrect item cursor'
$null = Invoke-Query 'online' @('jobs','list','--cursor',$page.cursor) 'invalid_cursor'
$pageFault = "$local\job.page"
[IO.File]::WriteAllText($pageFault,'test')
try {
    $body = @('library','doctor','--scope','full','--checks','version,files','--limit','1','--as-job','--request-id','pages.fault')
    $job = (Invoke-Query 'online' $body).jobs.jobId
    $stalled = Wait-LibraryJob 'online' $job 'paused'
    Assert-Fixture ($stalled.job.committedPosition -eq 1 -and $stalled.items.Count -eq 1) 'Doctor did not stop between pages'
} finally { Remove-Item -LiteralPath $pageFault }
Set-PlayerState '3' '3'
Set-PlayerState '2' '2'
$null = Invoke-Query 'online' @('jobs','resume',$job,'--version',$stalled.job.version,'--request-id','restart.pages')
$continued = Wait-LibraryJob 'online' $job
Assert-Fixture ($continued.job.completed -eq $doctor.job.completed -and $continued.items.Count -eq $doctor.items.Count -and
    ($continued.items.sequence -join ',') -eq ($doctor.items.sequence -join ',')) 'Task lost or replayed pages after renewal'
Test-ManagedCopy 'online'
foreach ($fault in 'full','lost') {
    $flag = "$local\job.$fault"
    [IO.File]::WriteAllText($flag,'test')
    try {
        $job = (Invoke-Query 'online' @('library','backup','--request-id',"fault.$fault")).jobs.jobId
        $paused = (Wait-LibraryJob 'online' $job 'paused').job
        Assert-Fixture ($paused.resumable -and $paused.error -eq $(if ($fault -eq 'full') {'storage_full'} else {'storage_error'})) 'Fault did not pause job'
    } finally { Remove-Item -LiteralPath $flag }
    if ($fault -eq 'full') {
        $leftover = [IO.Directory]::CreateDirectory((Join-Path (Split-Path $db) "ManualBackups\.$job.tmp")).FullName
        [IO.File]::WriteAllText((Join-Path $leftover 'library.db'),'incomplete')
    }
    $null = Invoke-Query 'online' @('jobs','resume',$job,'--version','1','--request-id',"stale.$fault") 'state_conflict'
    $null = Invoke-Query 'online' @('jobs','resume',$job,'--version',$paused.version,'--request-id',"resume.$fault")
    $null = Wait-LibraryJob 'online' $job
    if ($fault -eq 'full') { Assert-Fixture (!(Test-Path -LiteralPath $leftover)) 'Stale private copy retained' }
}
$flag = "$local\job.wait"
[IO.File]::WriteAllText($flag,'test')
try {
    $job = (Invoke-Query 'online' @('library','backup','--request-id','cancel.batch')).jobs.jobId
    $null = Wait-LibraryJob 'online' $job 'running'
    $cancel = (Invoke-Query 'online' @('jobs','cancel',$job,'--request-id','cancel.action')).jobs.job
    Assert-Fixture ($cancel.state -eq 'canceling') 'Stop did not enter canceling'
    Set-PlayerState 'job-expire' '2'
    $null = Invoke-Query 'online' @('jobs','resume',$job,'--version',$cancel.version,'--request-id','invalid.resume') 'state_conflict'
} finally { Remove-Item -LiteralPath $flag }
$null = Wait-LibraryJob 'online' $job 'canceled'
Assert-Fixture (!(Test-Path -LiteralPath (Join-Path (Split-Path $db) "ManualBackups\$job"))) 'Canceled job published a copy'
Set-PlayerState 'audio-lease' '2'
$onlineRemote = "$local\MusicCoverCache\WebDav\Audio"
$managedAudio = Join-Path $onlineRemote (('E'*64)+'.audio')
$foreignAudio = Join-Path $onlineRemote 'music.audio'
[IO.File]::WriteAllText($managedAudio,'sample')
[IO.File]::WriteAllText($foreignAudio,'foreign')
$null = Invoke-Query 'online' @('maintenance','cache-trim','--scope','audio')
Assert-Fixture (!(Test-Path $managedAudio) -and (Test-Path $foreignAudio)) 'Remote cache scope ignored'
Set-PlayerState 'audio-release' '2'
Remove-Item -LiteralPath $foreignAudio
Set-PlayerState 'audio-move' '2'
$newRoot = [IO.Directory]::CreateDirectory("$local\ChangedCache\WebDav\Audio").FullName
$moved = Join-Path $newRoot (('F'*64)+'.audio')
[IO.File]::WriteAllText($moved,'moved')
$null = Invoke-Query 'online' @('maintenance','cache-trim','--scope','all') 'owner_busy'
Assert-Fixture (Test-Path $moved) 'Changed cache policy was not rejected'
Set-PlayerState 'stop' 'closed'
$proc.Dispose()
$proc = $null
$offline = (Invoke-Query 'offline' @('maintenance','sources')).maintenance
Assert-Fixture ($offline.snapshot -and $offline.localFolders.Count -eq $sources.localFolders.Count) 'Source snapshot mismatch'
$rootCache = "$local\MusicCoverCache"
$cache = [IO.Directory]::CreateDirectory("$rootCache\CliAudio").FullName
$remote = [IO.Directory]::CreateDirectory("$rootCache\WebDav\Audio").FullName
$tracked = Join-Path $cache (('A'*64)+'.mp3')
$held = Join-Path $cache (('B'*64)+'.mp3')
$foreign = Join-Path $cache 'other.mp3'
foreach ($file in $tracked,$held,$foreign,"$remote\file.audio") { [IO.File]::WriteAllBytes($file,[byte[]](1..12)) }
$lock = [IO.File]::Open($held,'Open','Read','Read')
try {
    $stats = (Invoke-Query 'offline' @('maintenance','cache-stats')).maintenance.cacheStats
    Assert-Fixture ($stats.remoteAudioIncludedInWebDav -and $stats.remoteAudioBytes -eq 12 -and $stats.webDavBytes -ge 12 -and
        $stats.totalBytes -eq $stats.legacyCoverBytes+$stats.cacheBytes+$stats.webDavBytes+$stats.analysisBytes+$stats.cliAudioBytes) 'Double-counted audio'
    $null = Invoke-Query 'offline' @('maintenance','cache-trim','--scope','all') 'online_required'
    $argsTrim = @('maintenance','cache-trim','--scope','cli-audio')
    $preview = (Invoke-Query 'offline' ($argsTrim + @('--dry-run'))).maintenance.cacheTrim
    Assert-Fixture ($preview.estimatedBytes -eq 12 -and $preview.skipped -eq 1 -and (Test-Path $tracked)) 'Preview changed cache'
    $trim = (Invoke-Query 'offline' $argsTrim).maintenance.cacheTrim
    Assert-Fixture ($trim.deleted -eq 1 -and $trim.skipped -eq 1 -and $trim.reclaimedBytes -eq 12 -and
        !(Test-Path $tracked) -and (Test-Path $held) -and (Test-Path $foreign)) 'Unsafe CLI cache trim'
} finally { $lock.Dispose() }
Test-ManagedCopy 'offline'
$first = (Invoke-Query 'offline' @('jobs','list','--kind','backup','--limit','1')).jobs
$rest = (Invoke-Query 'offline' @('jobs','list','--kind','backup','--cursor',$first.cursor)).jobs
Assert-Fixture ($rest.entries.Count -ge 3 -and $rest.entries.jobId -notcontains $first.entries[0].jobId) 'Job cursor overlap'
$copy = (Invoke-Query 'offline' @('library','backups','--limit','1')).jobs.backups[0]
[IO.File]::AppendAllText((Join-Path (Split-Path $db) "ManualBackups\$($copy.backupId)\library.db"),'damage')
$changed = (Invoke-Query 'offline' @('library','backups')).jobs.backups | Where-Object backupId -EQ $copy.backupId
Assert-Fixture ($changed.status -eq 'changed') 'Corrupted copy still verified'
Write-Host 'PASS native job process, paged diagnostics after MCP EOF, simulated disk-full and interrupted receipt, cancellation, source snapshots and exclusive cache trim'
