#requires -Version 7.0
param([Parameter(Mandatory)][string]$Cli, [Parameter(Mandatory)][string]$Scratch)
# Run outside the package. Valid forms reach the identity check, and must never touch a library.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$hash = 'A' * 64
$examples = @(
    'convert --music-id 1 --output D:\song.m4a --format aac'
    'devices list'
    "devices scan --device-id disk-$hash --request-id dev.1"
    "devices sync-preview --device-id disk-$hash --playlist-id 42"
    "devices sync --device-id disk-$hash --playlist-id 42 --apply --plan-hash $hash --plan-token abc --request-id dev.2"
    'app status'
    'app start --background --wait-ms 60000'
    'app quit --wait-ms 15000'
    'output devices --backend asio'
    'output current'
    'output diagnostics'
    'output select --device-id K --output-mode exclusive-event --dry-run'
    'dsp presets'
    'dsp correction-list --device-id K'
    'dsp preset-apply --id wide --dry-run'
    'dsp correction-apply --name Custom --device-id K --dry-run'
    'dsp bypass --enabled false --dry-run'
    'lyrics get --music-id 1 --target zh-CN --view composed'
    'lyrics sources --music-id 1'
    'lyrics translations --music-id 1'
    'lyrics validate --music-id 1 --target zh-CN'
    'lyrics mismatched --source-id 0 --limit 200'
    'lyrics offset --music-id 1 --ms -50 --scope all'
    'lyrics export-lrc --music-id 1 --target zh-CN --layout bilingual'
    'lyrics import --music-id 1 --input C:\Music\track.lrc --intent correct'
    'lyrics romanize --music-id 1 --language mandarin'
    'analysis get --music-id 1'
    'analysis missing --source-id 0 --state stale --limit 200'
    'analysis retry --request-id retry.1'
    'recommend similar --music-id 1 --fallback tags --limit 100'
    'recommend personal --batch 0 --source-id 0 --exclude-played-days 1 --favorite false'
    'recommend rediscover --older-than-days 90'
    'recommend explain --music-id 2 --seed-music-id 1'
    'playlists generate --name Jazz --genre Jazz --min-bit-depth 24 --not-played-days 90 --limit 50 --dynamic --schedule daily'
    'playlists rule-get 1'
    'playlists rule-set 1 --input C:\Music\rule.json'
    'playlists refresh 1'
    'playlists rule-detach 1'
    'tracks get --music-id 1'
    'albums list --search Tour'
    'albums get K'
    'albums tracks K --all-versions'
    'artists list --source-id 0'
    'artists get K'
    'artists albums K'
    'artists tracks K'
    'folders list'
    'folders tracks K --recursive'
    'duplicates list --method tags'
    'tracks missing-files --verify-local'
    'playlists broken --playlist-id 1'
    'library doctor --scope full --checks metadata,files'
    'covers get --music-id 1'
    'covers missing --source-id 0 --min-edge 600 --limit 50'
    'covers duplicates --scope tracks'
    'covers set --music-id 1 --input C:\Images\cover.png'
    'covers reset --music-id 1'
    'artists image-missing --limit 20'
    'artists image-get --artist-key K'
    'artists image-set --artist Artist --input C:\Images\artist.jpg'
    'artists image-reset --artist-key K'
    'library backup --request-id B --label test'
    'library backups --kind manual'
    'jobs list --kind doctor --limit 50'
    'jobs get 11111111111111111111111111111111'
    'jobs cancel 11111111111111111111111111111111 --request-id C'
    'jobs resume 11111111111111111111111111111111 --version 1 --request-id V'
    'capabilities --available','library status','library compact --dry-run','tracks list --limit 100',
    'lyrics missing','lyrics export --music-id 1','lyrics original-missing','lyrics audio-export --music-id 1',
    'batch preview --input -','batch stage --batch-id B --request-id S --frame 0 --input -',
    "batch seal B --frames 1 --plan-hash $hash",'batch list','batch show B','batch status B',
    "batch apply B --plan-hash $hash","batch resume B --version 1 --plan-hash $hash",
    'batch pause B --version 1','batch cancel B --version 1','batch undo-plan B',"batch undo B --plan-hash $hash",
    'request status R','settings list','settings get general.language','settings set general.language en --dry-run',
    'settings reset general.language','playlists list --limit 500','playlists get 1 --limit 500','playlists create --name A',
    'playlists rename 1 --name A','playlists delete 1','playlists reorder --playlist-ids 1',
    'playlists add-tracks 1 --music-ids 1','playlists remove-tracks 1 --entry-ids 1',
    'playlists reorder-tracks 1 --entry-ids 1','playlists export-m3u8 1','playlists import-m3u8 --path C:\A.m3u',
    'playlists remote-list','playlists remote-pull --source-id 1 --remote-guids G',
    'playlists remote-publish 1 --source-id 1','playlists remote-bind 1 --source-id 1 --remote-guid G',
    'playlists remote-detach 1 --source-id 1','playlists remote-delete 1 --source-id 1 --remote-guid G',
    'playlists remote-sync --source-id 1','playback status','playback queue-list','playback play','playback pause',
    'playback toggle','playback next','playback previous','playback seek 100','playback volume 100','playback mode list',
    'playback start --music-id 1','playback queue-add --music-ids 1','playback queue-remove --queue-entry-ids 1',
    'playback queue-reorder --queue-entry-ids 1','playback queue-clear','stats summary --top-n 50',
    'stats report --year 2100 --month 12','stats history --limit 200','stats unplayed --limit 200',
    'stats audio-profile --include-remote','favorites list --limit 500','favorites add --music-ids 1',
    'favorites remove --music-ids 1','favorites reorder --music-ids 1','favorites export-m3u8',
    'favorites import-m3u8 --path C:\A.m3u','versions list --limit 200','versions get 101',
    'versions set-preferred 101 --clear','shaders list','shaders get A','shaders diagnostics','shaders reload',
    'shaders select A','shaders set-params A --param x=1','shaders reset-params A',
    'maintenance sources','maintenance scan-status','maintenance scan-trigger --scope local','maintenance sync-status',
    'maintenance sync-issues','maintenance sync-resolve --source-id 1 --issue-id 1 --resolution retry',
    'maintenance analysis-status','maintenance cache-stats','maintenance cache-trim'
)
$commands = @{}
$proposal = Join-Path $Scratch 'contract-preview.jsonl'
'{"musicId":1,"metadataRevision":1,"fields":{"year":"2020"},"evidence":"sample"}' | Set-Content -LiteralPath $proposal -Encoding utf8
foreach ($sample in $examples) {
    $arguments = $sample.Split(' ')
    $command = if ($arguments[0] -in 'capabilities','convert') { $arguments[0] } else { $arguments[0..1] -join ' ' }
    $name = if ($command -match '^playback (play|pause|toggle|next|previous)$') { 'playback_control' } else { $command -replace '[ -]','_' }
    $commands[$name] = 1
    if ($arguments[-1] -eq '-') { $arguments[-1] = $proposal }
    $response = & $Cli @arguments --mode offline
    if ($LASTEXITCODE -ne 3 -or ($response | ConvertFrom-Json).code -ne 'package_required') {
        throw "CLI failed to bind $sample ($response)"
    }
    $response = & $Cli @arguments --unknown 1
    if ($LASTEXITCODE -ne 2 -or ($response | ConvertFrom-Json).code -ne 'invalid_arguments') {
        throw "CLI accepted unknown option for $sample"
    }
}
$jsonFile = Join-Path $Scratch 'settings.json'
$shaderFile = Join-Path $Scratch 'shader.json'
[IO.File]::WriteAllText($jsonFile,'{"general.language":"en"}')
[IO.File]::WriteAllText($shaderFile,'{"x":1}')
foreach ($arguments in @(
    ,@('maintenance','scan-trigger','--scope','remote')
    ,@('maintenance','scan-trigger','--scope','remote','--network','allow','--request-id','scan.remote')
    ,@('settings','set','--input',$jsonFile,'--dry-run')
    ,@('shaders','set-params','A','--input',$shaderFile)
    ,@('playlists','create','--name','A','--dry-run','--if-revision',$hash)
    ,@('versions','set-preferred','101','--clear','--request-id','select.1')
    ,@('favorites','remove','--music-ids','1','--if-revision',$hash)
)) {
    $response = & $Cli @arguments --mode offline
    if ($LASTEXITCODE -ne 3 -or ($response | ConvertFrom-Json).code -ne 'package_required') {
        throw "CLI failed to bind $arguments ($response)"
    }
}
foreach ($arguments in @(
    ,@('maintenance','scan-trigger','--scope','remote','--request-id','scan.remote')
    ,@('maintenance','scan-trigger','--source-id','1','--request-id','scan.source')
    ,@('analysis','get','--music-id','0')
    ,@('settings','get','general.defaultEntry','--view','current')
    ,@('settings','list','--view','saved')
    ,@('shaders','get','A','--static')
    ,@('app','start','--wait-ms','60001')
    ,@('analysis','missing','--limit','201')
    ,@('analysis','retry')
    ,@('recommend','personal','--limit','101')
    ,@('recommend','similar','--music-id','1','--fallback','auto')
    ,@('recommend','explain','--music-id','1','--seed-music-id','2','--batch','0')
    ,@('playlists','generate','--name','P','--limit','501')
    ,@('playlists','generate','--name','P','--apply')
    ,@('playlists','generate','--name','P','--request-id','a')
    ,@('playlists','rule-get','1','--apply')
    ,@('favorites','list','--dry-run')
    ,@('versions','get','101','--request-id','read')
    ,@('playlists','remote-publish','1','--source-id','1','--dry-run')
    ,@('playlists','create','--name','A','--request-id','a/b')
    ,@('library','backup','--request-id','B','--output','C:\data.db')
    ,@('library','backups','--kind','unknown')
    ,@('jobs','list','--limit','201')
    ,@('library','doctor','--as-job')
    ,@('maintenance','cache-trim','--scope','all','--dry-run')
    ,@('favorites','remove','--music-ids','1','--if-revision','invalid')
    ,@('favorites','import-m3u8','--path','C:\A.m3u8','--apply','--dry-run')
    ,@('playlists','add-tracks','1','--music-ids',((1..501) -join ','))
)) {
    $response = & $Cli @arguments --mode offline
    if ($LASTEXITCODE -ne 2 -or ($response | ConvertFrom-Json).code -ne 'invalid_arguments') {
        throw "Unexpected option accepted for $arguments"
    }
}
$reference = Get-Content (Join-Path $PSScriptRoot '../../skills/sincerus-library/references/commands.md') -Raw
foreach ($name in $commands.Keys) {
    if (-not $reference.Contains("| $name |")) { throw "Missing command reference $name" }
}
if ($commands.Count -ne 151 -or $examples.Count -ne 155) { throw 'Update the command examples' }
$help = @{}
foreach ($line in (& $Cli --help)) {
    if ($line -match '^  sincerus-cli\.exe ([a-z]+) ([a-z0-9|-]+)') {
        $group = $Matches[1]
        foreach ($action in $Matches[2].Split('|')) { $help["$group $action"] = $line }
    }
    if ($line -match '^  sincerus-cli\.exe (capabilities|convert) ') { $help[$Matches[1]] = $line }
}
$handshake = @(
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}',
    '{"jsonrpc":"2.0","method":"notifications/initialized"}',
    '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
)
$results = $handshake | & $Cli mcp --access write
if ($LASTEXITCODE -ne 0 -or $results.Count -ne 2) { throw 'Expected initialization and tool catalog' }
$catalog = ($results[1] | ConvertFrom-Json -Depth 32).result.tools
if (Compare-Object @($commands.Keys) $catalog.name) { throw 'MCP and CLI actions differ' }
foreach ($tool in $catalog) {
    $command = if ($tool.name -eq 'playback_control') { 'playback play' } else {
        ($tool.name -replace '^([^_]+)_','$1 ') -replace '_','-'
    }
    if (-not $help.ContainsKey($command)) {
        throw "Missing CLI help for $command"
    }
    if ($tool.name -match '^(playlists_(?!remote|list|get|broken|generate|rule|refresh)|favorites_(?!list)|versions_set_preferred)') {
        foreach ($key in 'ifRevision','requestId','dryRun') {
            if (!$tool.inputSchema.properties.$key) { throw "Missing $key for $command" }
        }
        if ($tool.description -match 'Online-only') { throw "Outdated route for $command" }
    }
    if ($tool.inputSchema.additionalProperties -or -not $tool.inputSchema.properties.mode) {
        throw "Missing argument validation for $command"
    }
}
if (($catalog | Where-Object description -Match '\[dual').Count -ne 126) { throw 'Unexpected number of dual-mode tools' }
Write-Host "PASS $($examples.Count) CLI actions map to $($commands.Count) tools, validate unknown arguments, reject unpackaged access"
