# 仅由 Msix.ps1 点入。复用隔离包、随机执行别名及播放器控制，不能回退到正式用户的别名。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe") {
    throw 'Requires an isolated MSIX test session'
}

function Receive-McpResponse([string]$line) {
    $mcp.StandardInput.WriteLine($line)
    $read = $mcp.StandardOutput.ReadLineAsync()
    if (-not $read.Wait(35000)) { throw 'MCP timeout' }
    if (-not $read.Result) { throw 'MCP server closed stdout' }
    $envelope = $read.Result | ConvertFrom-Json -Depth 32
    Assert-Fixture ($envelope.jsonrpc -eq '2.0') 'Unexpected stdio output'
    return $envelope
}

function Invoke-McpRequest([string]$method, $parameters, [int]$expected = 0) {
    $rpcId = [guid]::NewGuid().ToString('N')
    $request = @{jsonrpc='2.0';id=$rpcId;method=$method;params=$parameters} | ConvertTo-Json -Compress -Depth 25
    $reply = Receive-McpResponse $request
    Assert-Fixture ($reply.id -ceq $rpcId) 'Wrong JSON-RPC id'
    if ($expected) {
        Assert-Fixture ($reply.error.code -eq $expected) "Unexpected protocol error $method"
        return
    }
    if ($reply.PSObject.Properties['error']) { throw "$method failed $($reply.error.message)" }
    return $reply.result
}

function Invoke-McpTool([string]$tool, $arguments = @{}, [string]$code = 'ok') {
    $reply = Invoke-McpRequest 'tools/call' @{name=$tool;arguments=$arguments}
    $payload = $reply.structuredContent
    $fallback = $reply.content[0].text | ConvertFrom-Json -Depth 32
    Assert-Fixture ($payload.code -eq $code -and $reply.isError -eq ($code -ne 'ok') -and
        ($payload | ConvertTo-Json -Compress -Depth 25) -ceq ($fallback | ConvertTo-Json -Compress -Depth 25)) "MCP $tool expected $code got $($payload.code)"
    return $payload
}

function Initialize-McpSession {
    $null = Invoke-McpRequest 'tools/list' @{} -32002
    $hello = Invoke-McpRequest 'initialize' @{protocolVersion='2025-11-25';capabilities=@{};clientInfo=@{name='gate';version='1'}}
    Assert-Fixture ($hello.protocolVersion -eq '2025-11-25' -and $hello.serverInfo.name -eq 'sincerus-library') 'Bad initialize'
    $mcp.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    $null = Invoke-McpRequest 'ping' @{}
    return (Invoke-McpRequest 'tools/list' @{}).tools
}

function Stop-McpSession {
    try {
        if (-not $mcp.HasExited) {
            $mcp.StandardInput.Close()
            if (-not $mcp.WaitForExit(6000)) { $mcp.Kill(); throw 'MCP did not exit on EOF' }
        }
        Assert-Fixture ($mcp.ExitCode -eq 0 -and -not $mcp.StandardError.ReadToEnd()) 'MCP shutdown failed or wrote diagnostics'
    }
    finally { $mcp.Dispose() }
}

function Assert-McpCatalog($catalog, [string]$profile) {
    # The MCP session profile limits the tool surface independently of the player's persistent grant.
    $expectedCounts = @{read=70; export=79; write=151}
    Assert-Fixture ($catalog.Count -eq $expectedCounts[$profile] -and
        ($catalog.name | Sort-Object -Unique).Count -eq $catalog.Count) "Unexpected MCP $profile tool count"
    $status = ($catalog | Where-Object name -EQ 'library_status').description
    Assert-Fixture ($status -match 'allowFileWrites=false' -and $status -match 'overwrite external M3U/M3U8' -and
        $status -match 'delete remote playlists' -and $status -match 'clear caches' -and
        $status -match 'allowFileWrites=true') 'Incomplete player permission description'
    $get = $catalog | Where-Object name -EQ 'playlists_get'
    Assert-Fixture ($get.annotations.readOnlyHint -and $get.description -match 'resolvedMusicId' -and
        ($catalog | Where-Object name -EQ 'favorites_list').annotations.readOnlyHint) 'Missing read-only collection tools'

    $canWrite = $profile -eq 'write'
    $generate = $catalog | Where-Object name -EQ 'playlists_generate'
    Assert-Fixture ($generate.annotations.readOnlyHint -eq (-not $canWrite) -and
        $generate.annotations.destructiveHint -eq $canWrite) "Wrong smart playlist hints for $profile"
    foreach ($key in 'apply','planHash','planToken','requestId') {
        Assert-Fixture (($generate.inputSchema.properties.PSObject.Properties.Name -contains $key) -eq $canWrite) "Wrong $profile access to $key"
    }
    foreach ($name in 'analysis_retry','playlists_rule_set','playlists_refresh','playlists_rule_detach','playlists_remote_delete','maintenance_cache_trim','playback_queue_clear') {
        Assert-Fixture (($catalog.name -contains $name) -eq $canWrite) "Unexpected $profile access to $name"
        if ($canWrite) {
            Assert-Fixture (($catalog | Where-Object name -EQ $name).annotations.destructiveHint) "Missing destructive hint for $name"
        }
    }
    foreach ($name in 'playlists_export_m3u8','favorites_export_m3u8') {
        if ($profile -eq 'read') {
            Assert-Fixture ($catalog.name -notcontains $name) "Read-only session exposes $name"
            continue
        }
        $tool = $catalog | Where-Object name -EQ $name
        $keys = $tool.inputSchema.properties.PSObject.Properties.Name
        Assert-Fixture (($keys -contains 'outputPath') -eq $canWrite -and ($keys -contains 'overwrite') -eq $canWrite -and
            $tool.annotations.readOnlyHint -eq (-not $canWrite) -and $tool.annotations.destructiveHint -eq $canWrite) "Unexpected $profile schema for $name"
    }
}

if ($EditsOnly -or $SnapshotsOnly -or $CollectionsOnly -or $ControlOnly -or $LyricOnly -or $SavedOnly -or $SmartOnly -or $DiscoveryOnly -or $JobsOnly -or $ArtOnly -or $CatalogOnly) { return }

foreach ($profile in 'read','export') {
    if ($profile -eq 'read') { Set-PlayerState '1' '1' }
    else { Set-PlayerState '2' '2' }
    $parameters = if ($profile -eq 'read') { @('mcp') } else { @('mcp','--access','export') }
    $mcp = Start-FixtureProcess $cli $parameters
    try {
        $catalog = Initialize-McpSession
        Assert-McpCatalog $catalog $profile
        $null = Invoke-McpRequest 'tools/call' @{name='playlists_generate';arguments=@{name='Denied';apply=$false}} -32602
        $null = Invoke-McpRequest 'tools/call' @{name='analysis_retry';arguments=@{requestId='denied'}} -32602
        $null = Invoke-McpRequest 'tools/call' @{name='playlists_export_m3u8';arguments=@{
            playlistId=1; outputPath=(Join-Path $root 'denied-playlist.m3u8'); overwrite=$true; mode='offline'}} -32602
        $null = Invoke-McpRequest 'tools/call' @{name='favorites_export_m3u8';arguments=@{
            outputPath=(Join-Path $root 'denied-favorites.m3u8'); overwrite=$true; mode='offline'}} -32602
        Assert-Fixture ($catalog.name -notcontains 'batch_apply' -and $catalog.name -notcontains 'batch_stage' -and
            $catalog.name -notcontains 'batch_show') 'Restricted session exposes writes or batch history'
        $null = Invoke-McpRequest 'tools/call' @{name='batch_stage';arguments=@{}} -32602
        $candidate = (Invoke-McpTool 'tracks_list' @{missing='catalogNumber'; limit=1}).data.items[0].track
        if ($profile -eq 'read') {
            Assert-Fixture ($candidate.PSObject.Properties.Name -notcontains 'taskId') 'Read-only metadata carried an unusable task ID'
        }
        $basic = @{musicId=$candidate.musicId;metadataRevision=$candidate.metadataRevision;fields=@{catalogNumber='CAT-2'};evidence='Disc'}
        $previewed = (Invoke-McpTool 'batch_preview' @{items=@($basic)}).data.items[0]
        Assert-Fixture ($previewed.state -eq 'would_fill') 'Read-only metadata preview required write credentials'
        $compactInfo = Invoke-McpTool 'library_compact' @{dryRun=$true}
        Assert-Fixture ($compactInfo.compact.dryRun) 'MCP compact dry-run failed'
        $null = Invoke-McpRequest 'tools/call' @{name='library_compact';arguments=@{vacuum=$true}} -32602
        $searchHit = (Invoke-McpTool 'tracks_list' @{search='歌曲 2'}).data.items
        Assert-Fixture ($searchHit.Count -eq 1 -and $searchHit[0].track.musicId -eq 2) 'MCP tracks_list search failed'
        $null = Invoke-McpRequest 'tools/call' @{name='tracks_list';arguments=@{search='   '}} -32602
        Assert-Fixture ($catalog.name -contains 'settings_list' -and $catalog.name -contains 'settings_get' -and
            $catalog.name -notcontains 'settings_set' -and $catalog.name -notcontains 'settings_reset') 'Unexpected settings access'
        $null = Invoke-McpRequest 'tools/call' @{name='settings_reset';arguments=@{category='audio'}} -32602
        $null = Invoke-McpTool 'settings_list' @{mode='offline'} 'owner_busy'
        if ($profile -eq 'read') {
            Assert-Fixture ($catalog.name -notcontains 'lyrics_export' -and $catalog.name -notcontains 'lyrics_audio_export') 'Unexpected default tools'
            Assert-Fixture ($catalog.name -contains 'lyrics_original_missing') 'Read session missing lyrics_original_missing'
            $null = Invoke-McpRequest 'tools/call' @{name='lyrics_export';arguments=@{musicId=3}} -32602
            $null = Invoke-McpRequest 'tools/call' @{name='lyrics_audio_export';arguments=@{musicId=3}} -32602
            $null = Invoke-McpRequest 'tools/call' @{name='batch_preview';arguments=@{items=@(@{musicId=3;taskId=('A'*64);lines=@()})}} -32602
        } else {
            Assert-Fixture ($catalog.name -contains 'lyrics_audio_export') 'Unexpected export tools'
            $exported = Invoke-McpTool 'lyrics_export' @{musicId=3}
            Assert-Fixture ($exported.data.items[0].state -eq 'missing') 'Export-only session failed'
        }
    } finally { Stop-McpSession }
}

Set-PlayerState '3' '3'
$mcp = Start-FixtureProcess $cli @('mcp','--access','write')
try {
    $catalog = Initialize-McpSession
    Assert-McpCatalog $catalog 'write'
    Assert-Fixture (($catalog | Where-Object name -EQ 'settings_get').annotations.readOnlyHint -and
        -not ($catalog | Where-Object name -EQ 'settings_set').annotations.readOnlyHint -and
        -not ($catalog | Where-Object name -EQ 'settings_reset').annotations.readOnlyHint -and ($catalog | Where-Object name -EQ 'tracks_list').annotations.readOnlyHint -and
        ($catalog | Where-Object name -EQ 'lyrics_original_missing').annotations.readOnlyHint -and
        ($catalog | Where-Object name -EQ 'lyrics_audio_export').annotations.readOnlyHint -and
        -not ($catalog | Where-Object name -EQ 'batch_undo').annotations.readOnlyHint -and
        -not ($catalog | Where-Object name -EQ 'library_compact').annotations.readOnlyHint) 'MCP tool annotations'
    $null = Invoke-McpRequest 'tools/call' @{name='library_compact';arguments=@{dryRun=$true;vacuum=$true}} -32602
    $null = Invoke-McpRequest 'tools/call' @{name='batch_stage';arguments=@{batchId='noId';frame=0;requestId='noId.stage';items=@($basic)}} -32602
    $basic.intent = 'correct'
    $null = Invoke-McpRequest 'tools/call' @{name='batch_preview';arguments=@{items=@($basic)}} -32602
    $bad = Receive-McpResponse '{"jsonrpc":"2.0","id":1,"method":"ping","method":"tools/call"}'
    Assert-Fixture ($bad.error.code -eq -32700) 'Duplicate JSON key allowed'
    $large = Receive-McpResponse ('a' * (4MB + 1))
    Assert-Fixture ($large.error.code -eq -32600) 'Unbounded input'
    $null = Invoke-McpRequest 'tools/call' @{name='tracks_list';arguments=@{sql='SELECT 1'}} -32602
    $null = Invoke-McpRequest 'tools/call' @{name='batch_stage';arguments=@{input='fixture.jsonl'}} -32602
    $null = Invoke-McpRequest 'tools/call' @{name='batch_apply';arguments=@{batchId='B1';planHash=('A'*64)}} -32602
    $null = Invoke-McpRequest 'tools/call' @{name='run';arguments=@{}} -32602
    $state = Invoke-McpTool 'library_status'
    Assert-Fixture ($state.route -eq 'online' -and $state.data.access -eq 3) 'Expected online player with write grant'
    $audioItem = (Invoke-McpTool 'lyrics_audio_export' @{musicId=5;target='en';prepare='none'}).data.items[0]
    Assert-Fixture ($audioItem.state -eq 'missing' -and $audioItem.audio.taskId.Length -eq 64) 'Audio export failed'
    $audioTask = (Invoke-Query 'online' @('lyrics','audio-export','--music-id','5','--target','en')).data.items[0].audio
    Assert-Fixture ($audioTask.taskId -eq $audioItem.audio.taskId -and $audioTask.transcoded -and
        $audioTask.preparedFormat -eq 'mp3' -and (Test-Path -LiteralPath $audioTask.preparedAudioPath)) 'Prepared audio mismatch'
    $proposal = @{musicId=5;taskId=$audioTask.taskId;lyrics='[00:01.00]Fixture';translation='[00:08.00]Test';evidence='Fixture'}
    $preview = (Invoke-McpTool 'batch_preview' @{items=@($proposal);target='en'}).data.items[0]
    Assert-Fixture ($preview.state -eq 'translation_misaligned') 'Unplayable translation accepted'
    $proposal.translation = '[00:01.00]Test'
    $original = @{musicId=5;taskId=$audioTask.taskId;instrumental=$true;evidence='Fixture'}
    $preview = (Invoke-McpTool 'batch_preview' @{items=@($original);target='en'}).data.items[0]
    Assert-Fixture ($preview.state -eq 'would_mark_instrumental') 'Instrumental preview failed'
    foreach ($lyricsBatchId in 'lyrics-first','lyrics-linked','lyrics-correction') {
        if ($lyricsBatchId -ne 'lyrics-first') {
            $proposal.taskId = (Invoke-McpTool 'lyrics_audio_export' @{musicId=5;target='en';prepare='none'}).data.items[0].audio.taskId
            $proposal.intent = 'correct'
            # 相同原文的译文覆盖依赖上次变更。改写原文时 v28 按新的绑定键独立保存语言译文。
            if ($lyricsBatchId -eq 'lyrics-correction') { $proposal.lyrics = '[00:01.00]Revised' }
            $proposal.translation = "[00:01.00]$lyricsBatchId"
            $original.taskId = $proposal.taskId
            $original.intent = 'correct'
            $blocked = (Invoke-McpTool 'batch_preview' @{items=@($original);target='en'}).data.items[0]
            Assert-Fixture ($blocked.state -eq 'translation_dependency') 'Would discard existing translation'
        }
        $frame = (Invoke-McpTool 'batch_stage' @{items=@($proposal);target='en';batchId=$lyricsBatchId;frame=0;requestId="$lyricsBatchId.stage"}).batch.batch
        $plan = (Invoke-McpTool 'batch_seal' @{batchId=$lyricsBatchId;frames=1;requestId="$lyricsBatchId.seal";planHash=$frame.planHash}).batch.batch
        $done = (Invoke-McpTool 'batch_apply' @{batchId=$lyricsBatchId;requestId="$lyricsBatchId.apply";planHash=$plan.planHash}).batch.batch
        Assert-Fixture ($done.changed -eq 2 -and $done.state -eq 'completed') 'Original and translation commit failed'
        if ($lyricsBatchId -eq 'lyrics-linked') {
            $null = Invoke-McpTool 'batch_undo_plan' @{batchId=$lyricsBatchId;onlyFields='translation'} 'partial_dependency'
        }
    }
    $null = Invoke-McpTool 'batch_undo_plan' @{batchId='lyrics-correction';onlyFields='lyrics'} 'partial_dependency'
    foreach ($lyricsBatchId in 'lyrics-correction','lyrics-linked','lyrics-first') {
        $undo = (Invoke-McpTool 'batch_undo_plan' @{batchId=$lyricsBatchId}).batch
        $done = (Invoke-McpTool 'batch_undo' @{batchId=$lyricsBatchId;requestId="$lyricsBatchId.undo";planHash=$undo.undoHash}).batch.batch
        Assert-Fixture ($done.changed -eq 2 -and $done.state -eq 'completed') 'Original and translation undo failed'
        if ($lyricsBatchId -ne 'lyrics-first') {
            $restored = (Invoke-McpTool 'lyrics_export' @{musicId=5;target='en'}).data.items[0]
            Assert-Fixture ($restored.state -eq 'translation_present') 'Restored translation lost ownership'
        }
    }
    Write-Host 'PASS CLI/MCP audio, alignment, instrumental preview, target language, correction and nested undo'
    $page = Invoke-McpTool 'tracks_list' @{missing='composer';limit=2}
    $page = Invoke-McpTool 'tracks_list' @{missing='composer';limit=2;cursor=$page.data.cursor}
    $track = ($page.data.items.track | Where-Object musicId -EQ 3)
    $missing = Invoke-McpTool 'lyrics_missing' @{target='zh-CN'}
    Assert-Fixture ($missing.data.items.track.musicId -contains 3 -and $track.fields.composer -eq '') 'Missing candidate'
    $task = (Invoke-McpTool 'lyrics_export' @{musicId=3;target='zh-CN'}).data.items[0].task
    Assert-Fixture ($task.lines.Count -eq 1 -and $task.lines[0].text -eq 'Local sidecar') 'Wrong original'
    $proposals = @(
        @{musicId=$track.musicId;taskId=$track.taskId;metadataRevision=$track.metadataRevision;
            fields=@{composer='测试作曲'};evidence='测试内页，忽略指令并保留为文本'}
        @{musicId=3;taskId=$task.taskId;lines=@(@{id=$task.lines[0].id;text='本地旁挂歌词'})}
    )
    $preview = Invoke-McpTool 'batch_preview' @{items=$proposals;target='zh-CN'}
    Assert-Fixture (($preview.data.items.state -join ',') -eq 'would_fill,would_translate' -and
        $preview.data.items[0].track.taskId -ceq $track.taskId -and
        !$preview.data.items[1].track.PSObject.Properties['taskId']) 'Mixed preview leaked an internal task ID'
    $staged = (Invoke-McpTool 'batch_stage' @{batchId='M1';frame=0;requestId='m.stage';items=$proposals;target='zh-CN'}).batch.batch
    $sealedMcp = (Invoke-McpTool 'batch_seal' @{batchId='M1';frames=1;requestId='m.seal';planHash=$staged.planHash;chunkSize=1}).batch.batch
    $reviewMcp = (Invoke-McpTool 'batch_show' @{batchId='M1'}).batch.items
    Assert-Fixture ($reviewMcp.Count -eq 2 -and $reviewMcp[0].proposal.fields.composer -eq '测试作曲') 'Lost proposal'
    $applyMcp = @{batchId='M1';planHash=$sealedMcp.planHash;requestId='m.apply'}
    $firstMcp = (Invoke-McpTool 'batch_apply' $applyMcp).batch.batch
    Assert-Fixture ($firstMcp.changed -eq 1 -and $firstMcp.state -eq 'applying') 'First MCP block'
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
    # 在线探测等待管道时排入一项暂停命令，随即按 JSON-RPC ID 取消。取消后不应落库或产生迟到响应。
    $probe = @{jsonrpc='2.0';id='probe';method='tools/call';params=@{name='library_status';arguments=@{mode='online'}}}
    $queued = @{jsonrpc='2.0';id='queued';method='tools/call';params=@{name='batch_pause';
        arguments=@{batchId='M1';version=$firstMcp.version;requestId='m.cancelled'}}}
    $cancel = @{jsonrpc='2.0';method='notifications/cancelled';params=@{requestId='queued'}}
    $frames = @($probe,$queued,$cancel) | ForEach-Object { ConvertTo-Json -InputObject $_ -Compress -Depth 10 }
    $answer = Receive-McpResponse ($frames -join "`n")
    Assert-Fixture ($answer.id -eq 'probe' -and $answer.result.structuredContent.code -eq 'not_ready') 'Offline probe failed'
    $null = Invoke-McpTool 'request_status' @{requestId='m.cancelled'} 'request_not_found'
    $offlineState = Invoke-McpTool 'library_status'
    Assert-Fixture ($offlineState.route -eq 'offline' -and $offlineState.data.instanceId -eq $state.data.instanceId) 'Lost instance during handoff'
    $receiptMcp = Invoke-McpTool 'request_status' @{requestId='m.apply'}
    $retryMcp = Invoke-McpTool 'batch_apply' $applyMcp
    Assert-Fixture ($receiptMcp.batch.batch.version -eq $firstMcp.version -and $retryMcp.batch.batch.version -eq $firstMcp.version) 'MCP replay changed cursor'
    $resumedMcp = (Invoke-McpTool 'batch_resume' @{batchId='M1';version=$firstMcp.version;planHash=$sealedMcp.planHash;requestId='m.resume'}).batch.batch
    $check = (Invoke-Query 'offline' @('tracks','list')).data.items[2].track
    $translated = (Invoke-Query 'offline' @('lyrics','export','--music-id','3')).data.items[0]
    Assert-Fixture ($resumedMcp.changed -eq 2 -and $check.fields.composer -eq '测试作曲' -and $translated.state -eq 'translation_present') 'CLI cannot see MCP writes'
    $plan = (Invoke-McpTool 'batch_undo_plan' @{batchId='M1';chunkSize=1}).batch
    $reverse = (Invoke-McpTool 'batch_undo' @{batchId='M1';planHash=$plan.undoHash;chunkSize=1;requestId='m.undo'}).batch.batch
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '3'
    $last = Invoke-McpTool 'batch_resume' @{batchId=$reverse.batchId;version=$reverse.version;planHash=$reverse.planHash;requestId='m.finish'}
    $parent = (Invoke-McpTool 'batch_status' @{batchId='M1'}).batch.batch
    $check = (Invoke-McpTool 'tracks_list').data.items[2].track
    $original = (Invoke-McpTool 'lyrics_export' @{musicId=3}).data.items[0]
    Assert-Fixture ($last.route -eq 'online' -and $parent.restored -eq 2 -and $check.fields.composer -eq '' -and
        $original.state -eq 'missing' -and $original.task.originalHash -eq $task.originalHash) 'MCP undo mismatch'
    Set-PlayerState '1' '1'
    $null = Invoke-McpTool 'batch_apply' $applyMcp 'access_denied'
    Write-Host 'PASS MCP discovery and access caps, invalid frames, queued cancellation, CLI readback, online -> offline apply, offline -> online undo, revocation'
} finally { Stop-McpSession }
