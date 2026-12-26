# 仅供 Msix.ps1 -SnapshotsOnly 点入。测试包与数据库必须由当前测试会话创建。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe") {
    throw 'Requires an isolated MSIX test session'
}

$cases = @(
    @{ tool='playlists_list'; field='playlist'; cli=@('playlists','list'); mcp=@{} }
    @{ tool='playlists_get'; field='playlist'; cli=@('playlists','get','51'); mcp=@{playlistId=51} }
    @{ tool='favorites_list'; field='favorites'; cli=@('favorites','list'); mcp=@{} }
    @{ tool='versions_list'; field='versions'; cli=@('versions','list','--min-versions','1'); mcp=@{minVersions=1} }
    @{ tool='versions_get'; field='versions'; cli=@('versions','get','101'); mcp=@{songId=101} }
    @{ tool='stats_summary'; field='stats'; cli=@('stats','summary','--from','2020-01-01','--to','2020-01-10'); mcp=@{from='2020-01-01';to='2020-01-10'} }
    @{ tool='stats_history'; field='stats'; cli=@('stats','history'); mcp=@{} }
    @{ tool='stats_report'; field='stats'; cli=@('stats','report','--year','2020'); mcp=@{year=2020} }
    @{ tool='stats_unplayed'; field='stats'; cli=@('stats','unplayed'); mcp=@{} }
    @{ tool='stats_audio_profile'; field='stats'; cli=@('stats','audio-profile'); mcp=@{} }
)

function Assert-Snapshot($case, $reply, $route) {
    $field = $case.field
    $data = $reply.$field | ConvertTo-Json -Depth 32 -Compress
    Assert-Fixture ($reply.route -eq $route -and $reply.protocol -eq 1 -and $data -and
        $data -ceq $case.expected) "Different $route data for $($case.tool)"
}

Set-PlayerState '1' '1'
Set-PlayerState 'seed-snapshots' '1'
$mcp = Start-FixtureProcess $cli @('mcp')
try {
    $catalog = Initialize-McpSession
    Assert-McpCatalog $catalog 'read'
    $actions = (Invoke-McpTool 'capabilities').capabilities
    Assert-Fixture ($actions.effectiveTier -eq 1 -and $actions.commands.Count -eq 69 -and
        $actions.commands.command -notcontains 'playlists create') 'Read-only capabilities'
    $null = Invoke-McpRequest 'tools/call' @{name='capabilities';arguments=@{access=3}} -32602
    $null = Invoke-McpRequest 'tools/call' @{name='playlists_get';arguments=@{playlistId=51;name='x'}} -32602
    $null = Invoke-McpRequest 'tools/call' @{name='stats_history';arguments=@{limit=201}} -32602
    $null = Invoke-Query 'offline' @('playlists','get','51') 'owner_busy'
    $null = Invoke-Query 'offline' @('playlists','create','--name','test') 'access_denied'
    $null = Invoke-Query 'online' @('playlists','create','--name','test') 'access_denied'
    $null = Invoke-Query 'auto' @('capabilities','--command','unknown') 'invalid_arguments'
    $null = Invoke-Query 'auto' @('stats','history','--mode','offline') 'invalid_arguments'
    foreach ($case in $cases) {
        $field = $case.field
        $payload = (Invoke-Query 'online' $case.cli).$field
        switch ($case.tool) {
            'favorites_list' { Assert-Fixture ($payload.items[0].songId -eq 101) 'Missing favorite' }
            'stats_summary' { Assert-Fixture ($payload.summary.tracksPlayedCount -eq 1) 'Summary count' }
            'stats_report' { Assert-Fixture ($payload.report.playCount -eq 1) 'Report count' }
            'stats_history' { Assert-Fixture ($payload.history[0].title -eq '原始标题') 'Historical title' }
            'playlists_get' { Assert-Fixture ($payload.tracks[0].resolvedMusicId -eq 1) 'Playlist representative' }
        }
        $case.expected = $payload | ConvertTo-Json -Depth 32 -Compress
        Assert-Snapshot $case (Invoke-McpTool $case.tool $case.mcp) 'online'
    }
    Set-PlayerState '2' '2'
    Assert-Fixture ((Invoke-McpTool 'library_status').data.effectiveTier -eq 2) 'Tier 2 status'
    Assert-Fixture ((Invoke-McpTool 'capabilities').capabilities.commands.Count -eq 69) 'MCP ceiling'
    $track = (Invoke-McpTool 'tracks_list' @{limit=1}).data.items[0].track
    $proposal = @{musicId=$track.musicId;taskId=$track.taskId;metadataRevision=$track.metadataRevision;fields=@{year='2024'};evidence='test'}
    $preview = (Invoke-McpTool 'batch_preview' @{items=@($proposal)}).data.items[0]
    Assert-Fixture ($preview.state -eq 'would_fill') 'Tier 2 basic preview with taskId under MCP read'
    $generate = (Invoke-Query 'online' @('capabilities','--command','playlists generate')).capabilities.commands[0]
    Assert-Fixture ($generate.minTier -eq 1 -and $generate.writeTier -eq 2 -and $generate.writeMcpAccess -eq 'write' -and
        $generate.supportsPreview -and $generate.receiptKind -eq 'plan' -and $generate.routes -contains 'offline') 'Incorrect smart playlist permissions'
    $retry = (Invoke-Query 'online' @('capabilities','--command','analysis retry')).capabilities.commands[0]
    Assert-Fixture ($retry.minTier -eq 2 -and $retry.mutates -and $retry.receiptKind -eq 'analysis' -and $retry.routes.Count -eq 1 -and
        $retry.routes[0] -eq 'online') 'Incorrect analysis retry route'
    $null = Invoke-Query 'offline' @('analysis','retry','--request-id','denied') 'online_required'
    $bind = (Invoke-Query 'online' @('capabilities','--command','playlists remote-bind')).capabilities.commands[0]
    Assert-Fixture ($bind.needsNetwork -and $bind.mutates -and $bind.minTier -eq 2) 'Remote binding must disclose network access'
    Set-PlayerState '3' '3'
    Assert-Fixture ((Invoke-Query 'online' $status).data.effectiveTier -eq 3) 'Tier 3 status'
    Set-PlayerState '1' '1'
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
    $before = Get-FixtureHashes
    $actions = (Invoke-McpTool 'capabilities').capabilities
    Assert-Fixture ($actions.effectiveTier -eq 1 -and ($actions.commands | Where-Object command -EQ 'playback status').reason -eq 'online_required') 'Offline discovery'
    $available = (Invoke-Query 'offline' @('capabilities','--available')).capabilities.commands
    Assert-Fixture ($available.Count -eq 59 -and $available.command -contains 'playlists get' -and
        $available.command -notcontains 'playback status') 'Available filter'
    $null = Invoke-Query 'auto' @('playback','status') 'online_required'
    $null = Invoke-Query 'online' @('stats','history') 'not_ready'
    $null = Invoke-Query 'offline' @('playlists','get','9999') 'playlist_not_found'
    $null = Invoke-Query 'offline' @('versions','get','9999') 'not_found'
    foreach ($case in $cases) {
        Assert-Snapshot $case (Invoke-Query 'offline' $case.cli) 'offline'
        Assert-Snapshot $case (Invoke-McpTool $case.tool $case.mcp) 'offline'
    }
    Assert-Fixture ($before -ceq (Get-FixtureHashes) -and -not (Test-Path "$db-*")) 'Read-only files changed'
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '1'
    foreach ($case in $cases) { Assert-Snapshot $case (Invoke-McpTool $case.tool $case.mcp) 'online' }
    Write-Host 'PASS 10 CLI/MCP snapshots, tier changes, static and live discovery, offline handoff and restart'
}
finally { Stop-McpSession }

foreach ($profile in 'export','write') {
    $mcp = Start-FixtureProcess $cli @('mcp','--access',$profile)
    try { Assert-McpCatalog (Initialize-McpSession) $profile }
    finally { Stop-McpSession }
}
