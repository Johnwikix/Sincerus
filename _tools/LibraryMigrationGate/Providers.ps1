# Only called by Msix.ps1 -ProvidersOnly with an isolated package and a new database.
if ($cli -ne "sincerus-query-$id.exe" -or $name -cnotmatch '^Sincerus\.LibraryTest\.[0-9a-f]{12}$' -or
    $package.Name -cne $name -or $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

function Wait-ProviderScan([string]$route, [string]$jobId, [string]$expected = 'succeeded') {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $result = $null
    do {
        Start-Sleep -Milliseconds 200
        try { $result = (Invoke-Query $route @('jobs','get',$jobId)).jobs }
        catch { if ($_.Exception.Message -match 'owner_busy') { continue }; throw }
        if ($result.job.state -eq $expected) { return $result.items }
        if ($result.job.state -notin 'queued','running','canceling') { break }
    } while ($timer.Elapsed.TotalSeconds -lt 45)
    throw "Scan failed $($result | ConvertTo-Json -Depth 12 -Compress)"
}

function Send-ProviderCommand([string]$command) {
    $server.StandardInput.WriteLine($command)
    $server.StandardInput.Flush()
    Assert-Fixture ($server.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).Result -ceq 'ready') "Server failed $command"
}

function Test-ProviderCancel([int]$davSourceId) {
    Send-ProviderCommand 'hold-dav'
    $scan = @('maintenance','scan-trigger','--source-id',"$davSourceId",'--network','allow')
    $jobId = (Invoke-Query 'offline' $scan).jobs.jobId
    Assert-Fixture ($server.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).Result -ceq 'enumerating') 'PROPFIND was not dispatched'
    $active = (Invoke-Query 'offline' @('jobs','get',$jobId)).jobs
    Assert-Fixture ($active.job.state -eq 'running' -and $active.items[0].stage -eq 'publishing') 'Expected active WebDAV request'
    $null = Invoke-Query 'offline' @('jobs','cancel',$jobId,'--request-id','provider.cancel')
    Assert-Fixture ($server.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(12)).Result -ceq 'disconnected') 'WebDAV cancellation did not close the request'
    $null = Wait-ProviderScan 'offline' $jobId 'canceled'
    Write-Host 'PASS jobs get and cancel while the worker held an active WebDAV request'
}

function Test-ProviderPlaylist([string]$route, $source, [string]$playlistId) {
    $kind = $source.kind
    $selection = @('--source-id',"$($source.sourceId)",'--network','allow')
    $list = @('playlists','remote-list') + $selection
    $view = (Invoke-Query $route $list).playlist
    $owned = $view.remotePlaylists | Where-Object name -CEQ "Import $kind"
    $shared = $view.remotePlaylists | Where-Object name -CEQ "Read only $kind"
    Assert-Fixture ($view.snapshotToken -and $view.accountKey.Length -eq 64 -and
        $owned.canPair -and $owned.canDelete -and !$shared.canPair -and !$shared.canDelete) "$kind playlist permissions"
    Assert-Fixture (($view | ConvertTo-Json -Depth 12) -notmatch '127\.0\.0\.1|fixture-session|listener|Sincerus\.LibraryTest') "$kind leaked account"
    $null = Invoke-Query $route (@('playlists','remote-bind',$playlistId,'--remote-guid',$shared.guid) + $selection) 'remote_forbidden'
    $pull = @('playlists','remote-pull','--remote-guids',"$($owned.guid),$($shared.guid)") + $selection
    $null = Invoke-Query $route ($pull + @('--account-key',('a'*64))) 'remote_account_changed'
    $pulled = (Invoke-Query $route ($pull + @('--account-key',$view.accountKey))).playlist
    Assert-Fixture ($pulled.pulledCount -eq 2 -and $pulled.skippedCount -eq 0) "$kind pull"
    $repeat = (Invoke-Query $route $pull).playlist
    Assert-Fixture ($repeat.pulledCount -eq 0 -and $repeat.skippedCount -eq 2) "$kind duplicate pull"
    $paired = (Invoke-Query $route $list).playlist.remoteLocalPlaylists |
        Where-Object { $_.PSObject.Properties['remoteGuid'] -and $_.remoteGuid -ceq $owned.guid }
    $tracks = (Invoke-Query $route @('playlists','get',"$($paired.id)")).playlist.tracks
    Assert-Fixture ($tracks.Count -eq 1 -and $tracks[0].musicId -gt 0) "$kind imported track"
    $pair = @("$($paired.id)",'--remote-guid',$owned.guid) + $selection
    $null = Invoke-Query $route (@('playlists','remote-detach') + $pair + @('--account-key',$view.accountKey))
    $null = Invoke-Query $route (@('playlists','remote-bind') + $pair + @('--chosen-name',"Renamed $kind"))
    $publish = (Invoke-Query $route (@('playlists','remote-publish',$playlistId) + $selection)).playlist
    Assert-Fixture ($publish.state -eq 'pending') "$kind publish should only record intent"
    $sync = @('playlists','remote-sync','--push') + $selection
    $pendingRename = (Invoke-Query $route $sync).playlist
    Assert-Fixture ($pendingRename.state -eq 'pending' -and $pendingRename.sync.outcome -eq 'Partial' -and
        !$pendingRename.conflictCount) "$kind rename awaiting confirmation"
    $done = (Invoke-Query $route $sync).playlist
    Assert-Fixture ($done.state -eq 'finished' -and $done.syncScope -contains 'playlists' -and
        $done.syncScope -contains 'favorites') "$kind sync scope"
    $fresh = (Invoke-Query $route $list).playlist
    $createdList = $fresh.remotePlaylists | Where-Object name -CEQ "Publish $kind"
    Assert-Fixture ($createdList.isBound -and $createdList.canDelete -and
        ($fresh.remotePlaylists | Where-Object guid -CEQ $owned.guid).name -ceq "Renamed $kind") "$kind push and rename"
    $delete = @('playlists','remote-delete',$playlistId,'--remote-guid',$createdList.guid,'--account-key',$fresh.accountKey) + $selection
    $null = Invoke-Query $route ($delete + @('--snapshot-token',$view.snapshotToken)) 'plan_changed'
    $delete += '--snapshot-token',$fresh.snapshotToken
    $preview = (Invoke-Query $route $delete).playlist
    Assert-Fixture ($preview.state -eq 'preview' -and $preview.remoteLocalPlaylists[0].id -eq $playlistId -and
        $preview.remotePlaylists[0].guid -ceq $createdList.guid) "$kind delete impact"
    $apply = $delete + @('--apply','--plan-hash',$preview.planHash,'--plan-token',$preview.planToken,'--request-id',"test.delete.$kind")
    $pending = (Invoke-Query $route $apply).playlist
    Assert-Fixture ($pending.state -eq 'pending') "$kind deletion intent"
    $null = Invoke-Query $route $sync
    $null = Invoke-Query $route $apply
    $after = (Invoke-Query $route $list).playlist
    Assert-Fixture ($after.remoteLocalPlaylists.id -notcontains [int]$playlistId -and
        $after.remotePlaylists.guid -notcontains $createdList.guid) "$kind pair remained after delete"
    Write-Host "PASS $route $kind isolated vault login, ACLs, account key, pull, detach, bind, publish, rename, sync and planned pair deletion"
    # Snapshot and plan tokens expire independently. Compare all playlist identities, relationships and tracks.
    return [ordered]@{
        account = $view.accountKey
        tracks = $tracks
        imported = $pulled.playlists
        published = $fresh.remotePlaylists
        sync = $done
        localAfter = $after.remoteLocalPlaylists
        remoteAfter = $after.remotePlaylists
    }
}

function Test-ProviderCommands([string]$route) {
    $sources = (Invoke-Query $route @('playlists','remote-list')).playlist.remoteSources
    Assert-Fixture ($sources.Count -eq 3 -and $sources.kind -notcontains 'WebDav') 'Expected three playlist providers'
    $scan = @('maintenance','scan-trigger','--scope','remote','--network','allow')
    $accepted = Invoke-Query $route $scan
    $items = @(Wait-ProviderScan $route $accepted.jobs.jobId)
    Assert-Fixture ($items.Count -eq 4 -and @($items | Where-Object { $_.data.scanFound -ne 1 }).Count -eq 0) 'Incomplete catalog scan'
    $dav = $items.data | Where-Object kind -CEQ 'WebDav'
    $null = Invoke-Query $route @('playlists','remote-list','--source-id',"$($dav.sourceId)",'--network','allow') 'remote_source_unavailable'
    $projection = [ordered]@{
        sources = $sources
        scans = $items.data | Select-Object sourceId,kind,scanPhase,scanFound,scanTagged
        jellyfin = Test-ProviderPlaylist $route ($sources | Where-Object kind -CEQ 'Jellyfin') '701'
        navidrome = Test-ProviderPlaylist $route ($sources | Where-Object kind -CEQ 'Navidrome') '702'
        feiniu = Test-ProviderPlaylist $route ($sources | Where-Object kind -CEQ 'FeiNiu') '703'
    }
    Assert-Fixture (@($items | Where-Object { $_.data.scanPhase -ne 'Completed' }).Count -eq 0) 'Scan did not complete'
    Write-Host "PASS $route all four packaged providers scanned over loopback"
    return ($projection | ConvertTo-Json -Depth 20 -Compress)
}

dotnet build "$repo\_tools\RemoteCatalogRegression" -c Release --artifacts-path "$root\peer" -p:NuGetAudit=false "-p:RestoreSources=$root" *> "$root\peer.log"
if ($LASTEXITCODE) { throw (Get-Content "$root\peer.log" -Tail 10 | Out-String) }
$peer = [Diagnostics.ProcessStartInfo]::new("$root\peer\bin\RemoteCatalogRegression\release\RemoteCatalogRegression.exe")
$peer.UseShellExecute = $false
$peer.CreateNoWindow = $true
$peer.WorkingDirectory = $root
$peer.RedirectStandardOutput = $true
$peer.RedirectStandardInput = $true
$peer.ArgumentList.Add('serve-providers')
$peer.ArgumentList.Add($name)
$server = [Diagnostics.Process]::Start($peer)
$cleanupVault = $false
try {
    $port = [int]$server.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(10)).Result
    Assert-Fixture ($port -gt 1023 -and $port -le 65535) 'No loopback port'
    Set-PlayerState '2' '2'
    $cleanupVault = $true
    Set-PlayerState "provider-fixture|$port" '2'
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
    $original = [IO.File]::ReadAllBytes($db)
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '2'
    $onlineProjection = Test-ProviderCommands 'online'
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
    Assert-Fixture (!(Test-Path "$db-*")) 'Cannot reset an open test database'
    [IO.File]::WriteAllBytes($db,$original)
    Send-ProviderCommand 'reset'
    $offlineProjection = Test-ProviderCommands 'offline'
    Assert-Fixture ($onlineProjection -ceq $offlineProjection) 'Provider results differed after restoring the original fixture'
    Write-Host 'PASS online and offline provider projections match'
    $davScan = ($offlineProjection | ConvertFrom-Json).scans | Where-Object kind -CEQ 'WebDav'
    Test-ProviderCancel $davScan.sourceId
}
finally {
    try {
        if ($cleanupVault) {
            if (!$proc -or $proc.HasExited) {
                if ($proc) { $proc.Dispose() }
                if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }
                $proc = Start-FixtureProcess $player @()
                Wait-PlayerState '2'
            }
            Set-PlayerState 'provider-fixture|0' '2'
            Write-Host 'PASS removed the four isolated test credentials'
        }
    }
    finally {
        if (!$server.HasExited) {
            $server.StandardInput.Close()
            if (!$server.WaitForExit(5000)) { $server.Kill(); $server.WaitForExit() }
        }
        $server.Dispose()
    }
}
