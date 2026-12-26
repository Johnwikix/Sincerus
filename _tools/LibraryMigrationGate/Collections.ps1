# Msix.ps1 -CollectionsOnly 使用同一份隔离库还原两个执行端的起点。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

Set-PlayerState '2' '2'
Set-PlayerState 'seed-snapshots' '2'
Set-PlayerState 'collection-fault' '2'
$closeCollections = {
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
}
$openCollections = {
    if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '2'
}
. $closeCollections
$base = [IO.File]::ReadAllBytes($db)
$baseline = @{}
$playlistFile = Join-Path $root '中文歌单.m3u8'
$favoritesFile = Join-Path $root '喜爱.m3u8'
$importFile = Join-Path $root '导入.m3u8'
[IO.File]::WriteAllText($importFile, "#EXTM3U" + [Environment]::NewLine + (Join-Path (Split-Path $db) "track3.flac") + [Environment]::NewLine + "missing.flac")
$sample = @('playlists','create','--name','  中文  ','--music-ids','1,2,99999')
function Confirm-Write([string[]]$arguments, [string]$receipt, [string]$field) {
    $call = $arguments + @('--request-id',$receipt)
    $result = Invoke-Query $route $call
    $retry = Invoke-Query $route $call
    $saved = Invoke-Query $route @('request','status',$receipt)
    if ($arguments[1] -ne 'export-m3u8') {
        Assert-Fixture ($result.publication -eq 'next_start' -and $saved.publication -eq 'next_start' -and
            $retry.publication -eq 'next_start') 'Windowless host reported UI publication'
    }
    $data = $result.$field | ConvertTo-Json -Compress -Depth 32
    Assert-Fixture ($result.requestId -ceq $receipt -and $result.receiptState -eq 'committed' -and
        $result.expiresAt -gt [DateTimeOffset]::UtcNow.AddDays(29).ToUnixTimeSeconds() -and
        $result.revision -cmatch '^[A-F0-9]{64}$' -and $data -ceq ($retry.$field | ConvertTo-Json -Compress -Depth 32) -and
        $data -ceq ($saved.$field | ConvertTo-Json -Compress -Depth 32)) "Receipt mismatch for $route $arguments"
    if ($route -eq 'online') { $baseline[$receipt] = $result.revision + $data }
    else { Assert-Fixture ($baseline[$receipt] -ceq ($result.revision + $data)) "Route mismatch for $receipt" }
    return $result.$field
}

foreach ($route in 'online','offline') {
    if ($route -eq 'online') { . $openCollections }
    else {
        Assert-Fixture (!$proc -and !(Test-Path "$db-*")) 'Owner still active'
        [IO.File]::WriteAllBytes($db,$base)
    }
    $all = Invoke-Query $route @('playlists','list')
    if ($route -eq 'offline') { $hash = Get-FixtureHashes }
    $preview = Invoke-Query $route ($sample + @('--dry-run'))
    Assert-Fixture ($preview.dryRun -and $all.revision -ceq $preview.revision -and
        (Invoke-Query $route @('playlists','list')).playlist.totalPlaylists -eq 1 -and ($route -eq 'online' -or (Get-FixtureHashes) -ceq $hash)) 'Preview wrote data'
    $null = Invoke-Query $route ($sample + @('--request-id','collection.fault')) 'constraint_failed'
    $null = Invoke-Query $route @('request','status','collection.fault') 'request_not_found'
    Assert-Fixture ((Invoke-Query $route @('playlists','list')).revision -ceq $all.revision) 'Failed receipt left partial changes'
    $createdList = Confirm-Write ($sample + @('--if-revision',$preview.revision)) 'collection.create' 'playlist'
    $number = "$($createdList.playlist.id)"
    Assert-Fixture ($createdList.playlist.name -ceq '中文' -and $createdList.addedEntryIds.Count -eq 2 -and
        $createdList.invalidMusicIds[0] -eq 99999) 'Create lost skipped items'
    $null = Invoke-Query $route ($sample + @('--if-revision',$preview.revision)) 'state_conflict'
    $null = Invoke-Query $route @('favorites','add','--music-ids','1','--request-id','collection.create') 'request_reused'
    $null = Invoke-Query $route @('batch','pause','absent','--version','1','--request-id','collection.create') 'request_reused'
    $null = Confirm-Write @('playlists','rename',$number,'--name','改名') 'collection.rename' 'playlist'
    $null = Confirm-Write @('playlists','reorder','--playlist-ids',$number) 'collection.order' 'playlist'
    $added = Confirm-Write @('playlists','add-tracks',$number,'--music-ids','2,3','--position','0') 'collection.add' 'playlist'
    Assert-Fixture ($added.addedEntryIds.Count -eq 1 -and $added.skippedMusicIds.Count -eq 1) 'Song deduplication'
    $null = Confirm-Write @('playlists','reorder-tracks',$number,'--entry-ids',"$($createdList.addedEntryIds[1])") 'collection.entries' 'playlist'
    $null = Confirm-Write @('playlists','remove-tracks',$number,'--music-ids','3') 'collection.remove' 'playlist'
    $exportCall = @('playlists','export-m3u8',$number,'--output',$playlistFile,'--overwrite')
    [IO.File]::WriteAllText($playlistFile,'original')
    $filePlan = Invoke-Query $route ($exportCall + @('--dry-run'))
    Assert-Fixture ([IO.File]::ReadAllText($playlistFile) -ceq 'original') 'Export preview wrote file'
    [IO.File]::WriteAllText($playlistFile,'replaced')
    $null = Invoke-Query $route ($exportCall + @('--if-revision',$filePlan.revision)) 'state_conflict'
    Assert-Fixture ([IO.File]::ReadAllText($playlistFile) -ceq 'replaced') 'Overwrote replaced file'
    Remove-Item -LiteralPath $playlistFile
    $written = Confirm-Write $exportCall 'collection.output' 'playlist'
    Assert-Fixture ($written.export.writtenBytes -eq (Get-Item $playlistFile).Length) 'Export size mismatch'
    [IO.File]::WriteAllText($playlistFile,'later')
    $null = Invoke-Query $route ($exportCall + @('--request-id','collection.output'))
    Assert-Fixture ([IO.File]::ReadAllText($playlistFile) -ceq 'later') 'Retry overwrote changed file'
    $importPreview = Invoke-Query $route @('playlists','import-m3u8','--path',$importFile,'--dry-run')
    $alias = Join-Path $root '同内容.m3u8'
    Copy-Item -LiteralPath $importFile -Destination $alias -Force
    $null = Invoke-Query $route @('playlists','import-m3u8','--path',$alias,'--if-revision',$importPreview.revision) 'state_conflict'
    $import = Confirm-Write @('playlists','import-m3u8','--path',$importFile) 'collection.import' 'playlist'
    Assert-Fixture ($import.import.entryCount -eq 2 -and $import.import.unavailableCount -eq 1) "Import lost unresolved item $($import | ConvertTo-Json -Compress)"
    $null = Invoke-Query $route @('favorites','export-m3u8','--output',$importFile,'--overwrite') 'access_denied'
    $relative = Join-Path (Split-Path $db) 'relative.m3u8'
    Assert-Fixture (Test-Path -LiteralPath (Join-Path (Split-Path $relative) 'track3.flac')) 'Relative media missing'
    [IO.File]::WriteAllLines($relative, [string[]]@('#EXTM3U','track3.flac'))
    $relativePreview = Invoke-Query $route @('playlists','import-m3u8','--name','relative','--input',$relative,'--dry-run')
    Assert-Fixture ($relativePreview.playlist.import.entryCount -eq 1 -and $relativePreview.playlist.import.unavailableCount -eq 0) 'Relative input path'
    $null = Confirm-Write @('playlists','delete',$number) 'collection.delete' 'playlist'
    $null = Confirm-Write @('favorites','add','--music-ids','2,3') 'favorite.add' 'favorites'
    $null = Confirm-Write @('favorites','reorder','--music-ids','2') 'favorite.order' 'favorites'
    $null = Confirm-Write @('favorites','export-m3u8','--output',$favoritesFile) 'favorite.output' 'favorites'
    $null = Confirm-Write @('favorites','remove','--music-ids','3') 'favorite.remove' 'favorites'
    $preview = Invoke-Query $route @('favorites','import-m3u8','--path',$favoritesFile)
    Assert-Fixture ($preview.dryRun -and $preview.favorites.import.newCount -eq 1) 'Favorite preview'
    $null = Confirm-Write @('favorites','import-m3u8','--path',$favoritesFile,'--apply','--if-revision',$preview.revision) 'favorite.import' 'favorites'
    $null = Confirm-Write @('versions','set-preferred','101','--clear') 'version.clear' 'versions'
    $null = Confirm-Write @('versions','set-preferred','--music-id','1','--preferred-music-id','1') 'version.set' 'versions'
    Remove-Item -LiteralPath $favoritesFile
    if ($route -eq 'online') { . $closeCollections }
}
. $openCollections
Assert-Fixture ((Invoke-Query 'online' @('request','status','collection.create')).playlist.playlist.id -eq $number -and
    (Invoke-Query 'online' @('favorites','list')).favorites.total -eq 3 -and
    (Invoke-Query 'online' @('versions','get','101')).versions.group.preferredMusicId -eq 1) 'Restart projection'
Set-PlayerState 'collection-output-fault' '2'
$lostOutput = @('playlists','export-m3u8','51','--output',$playlistFile,'--overwrite','--request-id','collection.lost-output')
$null = Invoke-Query 'online' $lostOutput 'outcome_unknown'
$writtenHash = (Get-FileHash $playlistFile).Hash
Set-PlayerState 'collection-output-recover' '2'
$found = Invoke-Query 'online' @('request','status','collection.lost-output')
Assert-Fixture ($found.receiptState -eq 'committed' -and (Get-FileHash $playlistFile).Hash -eq $writtenHash) 'File receipt reconciliation'
[IO.File]::WriteAllText($playlistFile,'later edit')
$null = Invoke-Query 'online' $lostOutput
Assert-Fixture ([IO.File]::ReadAllText($playlistFile) -ceq 'later edit') 'Failed to protect newer output'
$hardLink = Join-Path $root 'linked.m3u8'
$null = New-Item -ItemType HardLink -Path $hardLink -Target $playlistFile
$null = Invoke-Query 'online' @('playlists','import-m3u8','--input',$hardLink,'--name','test') 'unsupported_location'
$null = Invoke-Query 'online' @('favorites','export-m3u8','--output',$hardLink,'--overwrite') 'unsupported_location'
Remove-Item -LiteralPath $hardLink
$mcp = Start-FixtureProcess $cli @('mcp','--access','write')
try {
    $null = Initialize-McpSession
    $plan = Invoke-McpTool 'playlists_create' @{name='断管';dryRun=$true}
    Set-PlayerState 'collection-crash' '2'
    $null = Invoke-McpTool 'playlists_create' @{name='断管';requestId='pipe.lost';ifRevision=$plan.revision} 'outcome_unknown'
    Assert-Fixture ($proc.WaitForExit(5000) -and $proc.ExitCode -eq 89) 'Missing postcommit crash'
    $proc.Dispose()
    $proc = $null
    $replay = Invoke-McpTool 'playlists_create' @{name='断管';requestId='pipe.lost';ifRevision=$plan.revision}
    Assert-Fixture ($replay.route -eq 'offline' -and (Invoke-McpTool 'playlists_list' @{search='断管'}).playlist.totalPlaylists -eq 1) 'Repeated create'
    . $openCollections
    Set-PlayerState '1' '1'
    $null = Invoke-McpTool 'request_status' @{requestId='pipe.lost'} 'access_denied'
    $null = Invoke-McpTool 'playlists_create' @{name='拒绝';dryRun=$true} 'access_denied'
}
finally { Stop-McpSession }
Write-Host 'PASS 15 collection actions on identical online/offline fixtures, guarded writes, receipt rollback, export protection, restart and disconnect'
