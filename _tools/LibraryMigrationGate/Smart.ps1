# 仅由 Msix.ps1 -SmartOnly 点入。使用随机包身份、测试主库和本次发布的 NativeAOT CLI。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

function Get-SmartApply([string[]]$arguments, [string]$request, $result) {
    $plan = $result.smart
    Assert-Fixture ($result.dryRun -and $plan.planHash -cmatch '^[A-F0-9]{64}$' -and
        $plan.planToken -and $plan.expiresAt -eq $plan.asOf + 900) "Invalid plan $request"
    return $arguments + @('--apply','--plan-hash',$plan.planHash,'--plan-token',$plan.planToken,'--request-id',$request)
}

function Confirm-SmartWrite([string]$mode, [string[]]$arguments, [string]$request) {
    $preview = Invoke-Query $mode $arguments
    $apply = Get-SmartApply $arguments $request $preview
    $result = Invoke-Query $mode $apply
    $again = Invoke-Query $mode $apply
    $saved = Invoke-Query $mode @('request','status',$request)
    $expected = $result.smart | ConvertTo-Json -Depth 20 -Compress
    Assert-Fixture ($result.receiptState -eq 'committed' -and $result.smart.asOf -eq $preview.smart.asOf -and
        ($again.smart | ConvertTo-Json -Depth 20 -Compress) -ceq $expected -and
        ($saved.smart | ConvertTo-Json -Depth 20 -Compress) -ceq $expected) "Lost receipt $request"
    return $result
}

function Wait-SmartTracks([int]$playlistId, [int]$count) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $page = (Invoke-Query 'online' @('playlists','get',"$playlistId")).playlist
        if ($page.totalTracks -eq $count) { return $page.tracks }
        Start-Sleep -Milliseconds 300
    } while ($timer.Elapsed.TotalSeconds -lt 18)
    throw "Automatic refresh timed out for $playlistId, expected $count entries, got $($page.totalTracks)"
}

$closeSmart = {
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
}
$openSmart = {
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '2'
}
Set-PlayerState '1' '1'
Set-PlayerState 'seed-snapshots' '1'
$generate = @('playlists','generate','--name','Smart','--favorite','true','--dynamic','--schedule','on-library-change')
$tierOne = Invoke-Query 'online' $generate
Assert-Fixture ($tierOne.smart.matchedCount -eq 1 -and $tierOne.smart.sample[0].musicId -eq 1) 'Favorite selection failed'
$apply = Get-SmartApply $generate 'smart.upgrade' $tierOne
$null = Invoke-Query 'online' $apply 'access_denied'
$mcp = Start-FixtureProcess $cli @('mcp')
try {
    $tools = Initialize-McpSession
    $tool = $tools | Where-Object name -eq 'playlists_generate'
    Assert-Fixture ($tool.annotations.readOnlyHint -and $tools.name -notcontains 'playlists_refresh' -and
        $tool.inputSchema.properties.PSObject.Properties.Name -notcontains 'apply') 'Read MCP exposed commit fields'
    $null = Invoke-McpRequest 'tools/call' @{name='playlists_generate';arguments=@{name='X';apply=$false}} -32602
    $read = Invoke-McpTool 'playlists_generate' @{name='MCP';sourceId=0;limit=2}
    Assert-Fixture ($read.smart.selectedCount -eq 2 -and $read.smart.truncatedCount -gt 0) 'Bad preview truncation'
} finally { Stop-McpSession }
Set-PlayerState '2' '2'
$null = Invoke-Query 'online' $apply 'plan_changed'
$stale = Get-SmartApply $generate 'smart.stale' (Invoke-Query 'online' $generate)
$null = Invoke-Query 'online' @('favorites','add','--music-ids','2')
$null = Invoke-Query 'online' $stale 'plan_changed'
$online = Invoke-Query 'online' $generate
. $closeSmart
$mcp = Start-FixtureProcess $cli @('mcp')
try {
    $null = Initialize-McpSession
    $null = Invoke-McpRequest 'tools/call' @{name='playlists_generate';arguments=@{name='X';mode='offline';apply=$true}} -32602
    $read = Invoke-McpTool 'playlists_generate' @{name='MCP';mode='offline';sourceId=0;limit=2}
    Assert-Fixture ($read.smart.selectedCount -eq 2 -and $read.dryRun) 'Read-only offline preview failed'
} finally { Stop-McpSession }
$before = Get-FixtureHashes
$offline = Invoke-Query 'offline' $generate
Assert-Fixture ((Get-FixtureHashes) -ceq $before -and
    ($online.smart.sample | ConvertTo-Json -Compress) -ceq ($offline.smart.sample | ConvertTo-Json -Compress)) 'Preview changed data or order'
$apply = Get-SmartApply $generate 'smart.cross' $online
$smartCreated = Invoke-Query 'offline' $apply
$smartId = $smartCreated.smart.playlistId
$null = Invoke-Query 'offline' @('favorites','add','--music-ids','3')
. $openSmart
$tracks = @(Wait-SmartTracks $smartId 3)
$entry = ($tracks | Where-Object musicId -eq 1).entryId
Assert-Fixture ((Invoke-Query 'online' $apply).smart.playlistId -eq $smartId) 'Cross-route replay created another playlist'
$null = Invoke-Query 'online' @('favorites','remove','--music-ids','2')
$tracks = @(Wait-SmartTracks $smartId 2)
Assert-Fixture (($tracks | Where-Object musicId -eq 1).entryId -eq $entry) 'Lost retained entry ID'
$rule = Join-Path $root 'smart.json'
$set = @('playlists','rule-set',"$smartId",'--input',$rule,'--schedule','manual')
[IO.File]::WriteAllText($rule,'{"version":1,"all":[{"field":"sql","op":"eq","value":"raw"}]}')
$null = Invoke-Query 'online' $set 'invalid_arguments'
[IO.File]::WriteAllText($rule,'{"version":1,"all":[{"field":"hasHistory","op":"eq","value":true}],"limit":50}')
$setResult = Confirm-SmartWrite 'online' $set 'smart.set'
Assert-Fixture ($setResult.smart.removedCount -eq 1 -and $setResult.smart.retainedCount -eq 1 -and
    $setResult.smart.ruleVersion -eq 2) 'Incorrect delta'
$refresh = @('playlists','refresh',"$smartId")
$get = @('playlists','rule-get',"$smartId")
$detach = @('playlists','rule-detach',"$smartId")
$unchanged = Confirm-SmartWrite 'online' $refresh 'smart.refresh.online'
Assert-Fixture (!$unchanged.smart.changed -and $unchanged.revision -ceq $setResult.revision) 'No-op changed revision'
$null = Confirm-SmartWrite 'online' @('playlists','generate','--name','Static','--source-id','0','--limit','2') 'smart.static'
. $closeSmart
$null = Confirm-SmartWrite 'offline' $refresh 'smart.refresh.offline'
$null = Confirm-SmartWrite 'offline' $set 'smart.set.offline'
$null = Invoke-Query 'offline' @('playlists','add-tracks',"$smartId",'--music-ids','4')
Assert-Fixture ((Invoke-Query 'offline' $get).smart.pauseReason -eq 'manual_edit') 'Manual edit was not protected'
$null = Invoke-Query 'offline' $refresh 'state_conflict'
$null = Confirm-SmartWrite 'offline' $detach 'smart.detach'
$null = Invoke-Query 'offline' $get 'not_found'
Assert-Fixture ((Invoke-Query 'offline' @('playlists','get',"$smartId")).playlist.totalTracks -eq 2) 'Detach removed tracks'
. $openSmart
$mcp = Start-FixtureProcess $cli @('mcp','--access','write')
try {
    $tools = Initialize-McpSession
    $p = Invoke-McpTool 'playlists_generate' @{name='MCP';dynamic=$true;limit=2}
    $w = Invoke-McpTool 'playlists_generate' @{name='MCP';dynamic=$true;limit=2;apply=$true;
        requestId='smart.mcp';planHash=$p.smart.planHash;planToken=$p.smart.planToken}
    $saved = Invoke-McpTool 'playlists_rule_get' @{playlistId=$w.smart.playlistId}
    Assert-Fixture ($saved.smart.schedule -eq 'manual') 'Wrong default schedule'
    $null = Confirm-SmartWrite 'online' @('playlists','rule-detach',"$($w.smart.playlistId)") 'smart.detach.online'
} finally { Stop-McpSession }
. $closeSmart
Write-Host 'Smart playlists passed CLI/MCP preview, plans, cross-route replay, restart, automatic refresh and manual protection.'
