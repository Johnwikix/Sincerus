# Dot-sourced by Msix.ps1 -ArtOnly. Exercise real Windows codecs, native CLI, both owners and request status.
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

function Get-ArtApply([string[]]$arguments, [string]$request, $plan) {
    Assert-Fixture ($plan.planHash -cmatch '^[0-9A-F]{64}$' -and $plan.planToken -and
        $plan.expiresAt -gt [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()) 'Invalid plan proof'
    return $arguments + @('--apply','--plan-hash',$plan.planHash,'--plan-token',$plan.planToken,'--request-id',$request)
}

function Confirm-ArtWrite([string[]]$arguments, [string]$request) {
    $plan = Invoke-Query $route $arguments
    Assert-Fixture ($plan.dryRun -and $plan.art.changed) "Missing preview $request"
    $apply = Get-ArtApply $arguments $request $plan.art
    $written = Invoke-Query $route $apply
    $retry = Invoke-Query $route $apply
    $saved = Invoke-Query $route @('request','status',$request)
    $result = $written.art | ConvertTo-Json -Depth 20 -Compress
    Assert-Fixture ($written.receiptState -eq 'committed' -and $written.publication -eq 'next_start' -and
        $result -ceq ($retry.art | ConvertTo-Json -Depth 20 -Compress) -and
        $result -ceq ($saved.art | ConvertTo-Json -Depth 20 -Compress)) "Lost receipt $request"
    return $written.art
}

function Confirm-ArtInterruption([string[]]$arguments, [string]$request, [string]$point) {
    $plan = (Invoke-Query 'offline' $arguments).art
    $apply = Get-ArtApply $arguments $request $plan
    [IO.File]::WriteAllText("$local\interrupt-art-$point", $request)
    $crash = Start-FixtureProcess $cli ($apply + @('--mode','offline','--json'))
    try {
        if (!$crash.WaitForExit(30000)) { $crash.Kill(); throw "Interrupt timeout $request" }
        Assert-Fixture ($crash.ExitCode -eq 89) "Interrupt did not fire $request $($crash.StandardOutput.ReadToEnd())"
    } finally { $crash.Dispose() }
    $written = Invoke-Query 'offline' $apply
    $again = Invoke-Query 'offline' $apply
    $saved = Invoke-Query 'offline' @('request','status',$request)
    $data = $written.art | ConvertTo-Json -Depth 20 -Compress
    Assert-Fixture ($written.art.changed -and $written.receiptState -eq 'committed' -and
        $data -ceq ($again.art | ConvertTo-Json -Depth 20 -Compress) -and
        $data -ceq ($saved.art | ConvertTo-Json -Depth 20 -Compress)) "Failed recovery $request"
    return $written.art
}

$source = Join-Path $root '封面.png'
Copy-Item -LiteralPath "$layout\fixture.png" -Destination $source
$sha = (Get-FileHash -LiteralPath $source).Hash
$audio = (Get-FileHash -LiteralPath "$local\track1.flac").Hash
$cache = Join-Path $local 'MusicCoverCache'
$get = @('covers','get','--music-id','1')
$set = @('covers','set','--music-id','1','--input',$source)
$reset = @('covers','reset','--music-id','1')
Set-PlayerState '1' '1'
$null = Invoke-Query 'online' $set 'access_denied'
$null = Invoke-Query 'online' ($get + '--export') 'access_denied'
$mcp = Start-FixtureProcess $cli @('mcp')
try {
    $tools = Initialize-McpSession
    Assert-Fixture ($tools.name -notcontains 'covers_set' -and
        ($tools | Where-Object name -EQ 'covers_get').inputSchema.properties.PSObject.Properties.Name -notcontains 'export') 'Read MCP exposed images'
    $null = Invoke-McpRequest 'tools/call' @{name='covers_get';arguments=@{musicId=1;export=$true}} -32602
} finally { Stop-McpSession }
Set-PlayerState '2' '2'
$fake = Join-Path $root 'wrong.jpg'
Copy-Item -LiteralPath $source -Destination $fake
$null = Invoke-Query 'online' @('covers','set','--music-id','1','--input',$fake) 'invalid_arguments'
$bad = Join-Path $root 'large.png'
$file = [IO.File]::Create($bad)
try { $file.SetLength(16777217) } finally { $file.Dispose() }
$null = Invoke-Query 'online' @('covers','set','--music-id','1','--input',$bad) 'too_large'
$null = Invoke-Query 'online' @('covers','set','--music-id','1','--input',$source,'--apply') 'invalid_arguments'
$null = Invoke-Query 'online' @('covers','get','--music-id','1','--input',$source) 'invalid_arguments'
$null = Invoke-Query 'online' @('covers','missing','--limit','201') 'invalid_arguments'
$null = Invoke-Query 'online' @('artists','image-reset','--artist','Various Artists') 'not_found'
$key = (Invoke-Query 'online' @('artists','list')).catalog.artists[0].artistKey
$artistGet = @('artists','image-get','--artist-key',$key)
$artistSet = @('artists','image-set','--artist','Artist','--input',$source)
$artistReset = @('artists','image-reset','--artist-key',$key)
$portraitKey = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes('ARTIST')))
$auto = [IO.Directory]::CreateDirectory("$cache\Cache\Artists").FullName
$portrait = "$cache\ManualCovers\Artists\$portraitKey.manual"
$manual = "$cache\ManualCovers\Songs\1-$sha.manual"
$versions = [IO.Directory]::CreateDirectory((Join-Path (Split-Path $db) 'VersionCovers')).FullName
Copy-Item -LiteralPath $source -Destination "$local\rescan.png"
Copy-Item -LiteralPath $source -Destination "$versions\1-$sha.bin"
$mcp = Start-FixtureProcess $cli @('mcp','--access','write')
try {
    $tools = Initialize-McpSession
    Assert-Fixture ($tools.name -contains 'artists_image_set' -and
        ($tools | Where-Object name -EQ 'covers_set').annotations.destructiveHint) 'Write tools not discoverable'
    foreach ($route in 'online','offline') {
        if ($route -eq 'offline') {
            Set-PlayerState 'stop' 'closed'
            $proc.Dispose()
            $proc = $null
        }
        $page = (Invoke-Query $route @('covers','missing','--limit','1')).art
        $null = Invoke-Query $route @('covers','missing','--limit','1','--cursor',$page.cursor)
        $null = Invoke-Query $route @('covers','missing','--limit','1','--cursor',$page.cursor,'--source-id','0') 'invalid_cursor'
        $null = Invoke-Query $route @('artists','image-missing')
        $plan = (Invoke-McpTool 'covers_set' @{mode=$route;musicId=1;input=$source}).art
        Assert-Fixture (!(Test-Path -LiteralPath $manual) -and $plan.changed) 'Preview wrote an original'
        $written = Confirm-ArtWrite $set "cover.$route"
        Assert-Fixture ($written.image.revision -ceq $sha -and $written.image.manual -and $written.image.format -eq 'png') 'Wrong cover'
        $null = Invoke-Query $route (Get-ArtApply $set "stale.$route" $plan) 'plan_changed'
        $null = Invoke-Query $route (Get-ArtApply $reset "cover.$route" $plan) 'request_reused'
        $exported = Invoke-McpTool 'covers_get' @{mode=$route;musicId=1;export=$true}
        $bytes = [Convert]::FromBase64String($exported.art.thumbnailPng)
        Assert-Fixture ($bytes.Length -le 524288 -and $bytes[0] -eq 137 -and
            ($exported | ConvertTo-Json -Depth 15) -notmatch 'ManualCovers|MusicCoverCache') 'Unsafe image export'
        $small = (Invoke-Query $route @('covers','missing','--min-edge','600')).art.items
        Assert-Fixture (($small | Where-Object musicId -EQ 1).status -eq 'too_small') 'Short edge check'
        $null = Confirm-ArtWrite @('covers','set','--music-id','2','--input',$source) "copy.$route"
        $dupes = (Invoke-Query $route @('covers','duplicates','--scope','tracks')).art.groups
        Assert-Fixture ($dupes[0].trackCount -eq 2 -and $dupes[0].digest -ceq $sha -and
            (Invoke-Query $route @('covers','duplicates')).art.groups.Count -eq 0) 'Duplicate grouping'
        $null = Confirm-ArtWrite @('covers','reset','--music-id','2') "copy.reset.$route"
        if ($route -eq 'online') { Set-PlayerState 'art-rescan' '2' }
        [IO.File]::WriteAllText($manual,'broken')
        Assert-Fixture ((Invoke-Query $route $get).art.image.status -eq 'decode_failed') 'Corrupt cover accepted'
        $restored = Confirm-ArtWrite $reset "cover.reset.$route"
        Assert-Fixture (!$restored.image.manual -and $restored.image.source -eq 'version' -and
            $restored.image.revision -ceq $sha -and !(Test-Path -LiteralPath $manual)) 'Reset lost the rescanned version'
        Assert-Fixture (!(Invoke-Query $route $reset).art.changed) 'No-op reset changed state'
        $null = Confirm-ArtWrite $artistSet "artist.$route"
        Assert-Fixture ((Invoke-Query $route $artistGet).art.image.manual) 'Artist key mismatch'
        $pending = (Invoke-Query $route $artistReset).art
        [IO.File]::WriteAllText($portrait,'changed')
        $null = Invoke-Query $route (Get-ArtApply $artistReset "artist.conflict.$route" $pending) 'plan_changed'
        if ($route -eq 'online') {
            Copy-Item -LiteralPath $source -Destination "$auto\$sha.bin"
            [IO.File]::WriteAllText("$auto\$portraitKey.json", (@{Name='Artist';Hash=$sha} | ConvertTo-Json))
        }
        $restored = Confirm-ArtWrite $artistReset "artist.reset.$route"
        Assert-Fixture ($restored.image.source -eq 'auto' -and $restored.image.revision -ceq $sha -and
            !(Test-Path -LiteralPath $portrait)) 'Reset removed automatic image'
    }
    # Nine different managed files of identical size and digest exceed the limit=1 probe budget.
    foreach ($num in 2..9) {
        $null = Confirm-ArtWrite @('covers','set','--music-id',"$num",'--input',$source) "bucket.$num"
    }
    $scan = @('covers','duplicates','--scope','tracks','--limit','1')
    $first = (Invoke-Query 'offline' $scan).art
    Assert-Fixture ($first.checkedFiles -le 8 -and $first.groups.Count -eq 0 -and $first.cursor) 'Unbounded bucket or early group'
    $last = (Invoke-Query 'offline' ($scan + @('--cursor',$first.cursor))).art
    Assert-Fixture ($last.groups.Count -eq 1 -and $last.groups[0].trackCount -eq 9 -and
        $last.groups[0].digest -ceq $sha -and $last.groups[0].albumCount -eq 1 -and
        $last.checkedFiles -le 8 -and !$last.PSObject.Properties['cursor']) 'Split duplicate bucket lost matches'
    $reused = Confirm-ArtInterruption $set 'cover.orphan' 'published'
    [IO.File]::WriteAllText($manual,'damaged in place')
    $repair = Confirm-ArtInterruption $set 'cover.repair' 'published'
    Assert-Fixture ($repair.image.metadataRevision -eq ($reused.image.metadataRevision + 1) -and
        (Get-FileHash -LiteralPath $manual).Hash -ceq $sha) 'Repair did not preserve the version identity'
    $null = Confirm-ArtWrite $reset 'cover.cleanup'
    [IO.File]::WriteAllText($manual,'unowned')
    $plan = (Invoke-Query 'offline' $set).art
    $null = Invoke-Query 'offline' (Get-ArtApply $set 'cover.unowned' $plan) 'file_exists'
    Assert-Fixture ([IO.File]::ReadAllText($manual) -ceq 'unowned') 'Overwrote an unrelated file'
    $null = Confirm-ArtInterruption $artistSet 'artist.intent' 'pending'
    $null = Confirm-ArtInterruption $artistReset 'artist.reset.intent' 'pending'
    $null = Confirm-ArtInterruption $artistSet 'artist.published' 'published'
    $null = Confirm-ArtInterruption $artistReset 'artist.reset.published' 'published'
} finally { Stop-McpSession }
Assert-Fixture ((Get-FileHash -LiteralPath "$local\track1.flac").Hash -ceq $audio -and
    (Get-FileHash -LiteralPath $source).Hash -ceq $sha) 'Modified a user original'
Write-Host 'Art dual-route, access, plans, byte checks, thumbnail, corrupt originals and receipt replay passed.'

# Distinct server keys do not predict content identity. All ten inputs have the same length.
# The scan must consume them exactly once across route handoff and five single-group pages.
if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }
$proc = Start-FixtureProcess $player @()
Wait-PlayerState '2'
Set-PlayerState 'art-remote' '2'
$remote = [IO.Directory]::CreateDirectory("$cache\WebDav\Covers").FullName
$expected = @{}
$sourceBytes = [IO.File]::ReadAllBytes($source)
foreach ($num in 1..10) {
    $key = $num.ToString('X64')
    [byte[]]$payload = $sourceBytes + [byte]($num % 5)
    [IO.File]::WriteAllBytes("$remote\$($key)_raw.bin",$payload)
    $expected[[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($payload))] = $true
}
$scan = @('covers','duplicates','--limit','1')
$first = (Invoke-Query 'online' $scan).art
Assert-Fixture ($first.checkedFiles -eq 8 -and $first.groups.Count -eq 0 -and $first.cursor) 'Remote scans must yield to paging'
$null = Invoke-Query 'online' ($scan + @('--cursor',$first.cursor,'--scope','tracks')) 'invalid_cursor'
Set-PlayerState 'stop' 'closed'
$proc.Dispose()
$proc = $null
$startHash = Get-FixtureHashes
$cursor = $first.cursor
$checkedFiles = $first.checkedFiles
$readBytes = $first.readBytes
$pages = 0
while ($cursor) {
    Assert-Fixture (++$pages -le 5) 'Remote scan did not advance'
    $page = (Invoke-Query 'offline' ($scan + @('--cursor',$cursor))).art
    Assert-Fixture ($page.groups.Count -eq 1) 'Unexpected results page'
    $group = $page.groups[0]
    Assert-Fixture ($expected.ContainsKey($group.digest) -and $group.trackCount -eq 2 -and
        $group.albumCount -eq 2 -and $group.musicIds[1] -eq ($group.musicIds[0] + 5)) 'Wrong remote image group'
    $expected.Remove($group.digest)
    $checkedFiles += $page.checkedFiles
    $readBytes += $page.readBytes
    $cursor = if ($page.PSObject.Properties['cursor']) { $page.cursor } else { $null }
}
Assert-Fixture (!$expected.Count -and $checkedFiles -eq 10 -and $readBytes -eq 10 * ($sourceBytes.Length + 1) -and
    $startHash -ceq (Get-FixtureHashes)) 'Remote scan lost matches, repeated I/O, or edited the library'
$null = Invoke-Query 'offline' ($scan + @('--cursor',$first.cursor)) 'invalid_cursor'
Assert-Fixture (@(Get-ChildItem -LiteralPath "$local\LibraryAutomation\Checks" -Filter '*.check').Count -eq 0) 'Leaked completed scan'
Write-Host 'PASS remote cover scan used ten reads for ten keys, five result pages, owner handoff and cursor invalidation'
