# 仅由 Msix.ps1 -DiscoveryOnly 在隔离包和临时曲库中点入。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

Set-PlayerState '1' '1'
$featurePath = Join-Path $local 'MusicCoverCache\Analysis\Features.db'
$unknown = (Invoke-Query 'online' @('analysis','missing')).discovery
Assert-Fixture ($unknown.state -eq 'cache_unavailable' -and -not (Test-Path -LiteralPath $featurePath)) 'Read initialized feature cache'
$cold = (Invoke-Query 'online' @('recommend','personal')).discovery
Assert-Fixture ($cold.isColdStart -and $cold.items.Count -gt 0) 'Missing cold-start exploration'
$retry = @('analysis','retry','--request-id','analysis.1')
$null = Invoke-Query 'online' $retry 'access_denied'
Set-PlayerState 'seed-discovery' '1'
$null = Invoke-Query 'online' @('recommend','explain','--music-id','3','--context-token',$cold.contextToken) 'context_changed'
Set-PlayerState '2' '2'
$once = Invoke-Query 'online' $retry
$again = Invoke-Query 'online' $retry
Assert-Fixture ($once.discovery.state -eq 'no_failures' -and $again.receiptState -eq 'committed' -and
    $again.expiresAt -eq $once.expiresAt) 'Retry receipt lost'

$expected = @{}
function Get-DiscoveryPage([string[]]$arguments) {
    $page = (Invoke-Query $route $arguments).discovery
    $payload = $page | Select-Object -Property * -ExcludeProperty cursor,asOf,contextToken | ConvertTo-Json -Compress -Depth 32
    $key = $arguments -join ' '
    if ($route -eq 'online') { $expected[$key] = $payload }
    elseif ($expected[$key] -cne $payload) {
        Write-Host "online $($expected[$key])"
        Write-Host "offline $payload"
        throw "Discovery mismatch at $key"
    }
    return $page
}

$mcp = Start-FixtureProcess $cli @('mcp')
try {
    $tools = Initialize-McpSession
    Assert-Fixture ($tools.name -notcontains 'analysis_retry') 'Read session exposed retry'
    $null = Invoke-McpRequest 'tools/call' @{name='recommend_personal';arguments=@{limit=101}} -32602
    $null = Invoke-McpRequest 'tools/call' @{name='analysis_get';arguments=@{musicId=1;requestId='bad'}} -32602
    foreach ($route in 'online','offline') {
        if ($route -eq 'offline') {
            Set-PlayerState 'stop' 'closed'
            $proc.Dispose()
            $proc = $null
            $replayed = Invoke-Query 'offline' $retry
            Assert-Fixture ($replayed.expiresAt -eq $once.expiresAt) 'Offline retry repeated a receipted online request'
            $receipt = Invoke-Query 'offline' @('request','status','analysis.1')
            Assert-Fixture ($receipt.discovery.state -eq 'no_failures') 'Missing live retry receipt after shutdown'
        }
        $baseline = Get-FixtureHashes
        $cacheHash = (Get-FileHash -LiteralPath $featurePath).Hash
        foreach ($case in @('1 ready','4 missing','5 stale','6 stale','7 failed','9 ready','10 unsupported')) {
            $number,$state = $case.Split(' ')
            $status = Get-DiscoveryPage @('analysis','get','--music-id',$number)
            Assert-Fixture ($status.enabled -and $status.track.state -eq $state) "Analysis state $number expected $state"
        }
        $first = Get-DiscoveryPage @('analysis','missing','--limit','3')
        if ($route -eq 'online') { $cursor = $first.cursor }
        $next = Get-DiscoveryPage @('analysis','missing','--limit','3','--cursor',$cursor)
        Assert-Fixture ($first.tracks.Count -eq 0 -and $next.missingCount -eq 1 -and $next.staleCount -eq 2) 'Lost sparse page'
        $null = Invoke-Query $route @('analysis','missing','--limit','2','--cursor',$cursor) 'invalid_cursor'
        $null = Invoke-Query $route @('recommend','similar','--music-id','5') 'analysis_missing'
        $tags = Get-DiscoveryPage @('recommend','similar','--music-id','5','--fallback','tags')
        Assert-Fixture ($tags.signalsUsed -contains 'tags' -and $tags.items.songId -notcontains 105) 'Undeclared fallback'
        $audio = Get-DiscoveryPage @('recommend','similar','--music-id','2')
        Assert-Fixture ($audio.items.Count -gt 0 -and $audio.items.songId -notcontains 101 -and
            $audio.items.musicId -notcontains 5 -and $audio.signalsUsed -contains 'audio') 'Seed versions or broken vectors'
        if ($route -eq 'online') { $proof = $audio.contextToken }
        $explain = Get-DiscoveryPage @('recommend','explain','--music-id','1','--context-token',$proof)
        Assert-Fixture ($explain.explanation.reason -eq 'same_song') 'Cross-route ranking explanation'
        $personal = Get-DiscoveryPage @('recommend','personal','--batch','3','--favorite','false')
        Assert-Fixture (-not $personal.isColdStart -and $personal.items.musicId -notcontains 3 -and
            $personal.shortfallReason -eq 'insufficient_candidates') 'Filtered preferences lost'
        $rediscover = Get-DiscoveryPage @('recommend','rediscover')
        Assert-Fixture ($rediscover.items.Count -eq 1 -and $rediscover.items[0].musicId -eq 3) 'Unheard song rediscovered'
        $check = Invoke-McpTool 'recommend_explain' @{musicId=3;contextToken=$rediscover.contextToken}
        Assert-Fixture ($check.route -eq $route -and $check.discovery.explanation.rank -eq 1) 'MCP handoff'
        Assert-Fixture ((Get-FixtureHashes) -ceq $baseline -and
            (Get-FileHash -LiteralPath $featurePath).Hash -ceq $cacheHash) 'Read changed library, audio or feature cache'
    }
    if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '2'
    Assert-Fixture ((Invoke-McpTool 'analysis_get' @{musicId=1}).route -eq 'online') 'Restart failed'
}
finally { Stop-McpSession }
Write-Host 'PASS 6 dual analysis/recommendation actions, retry receipt, CUE, cache, fallback and ranking replay'
