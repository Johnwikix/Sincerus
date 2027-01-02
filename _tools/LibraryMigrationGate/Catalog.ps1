# 由 Msix.ps1 -CatalogOnly 在隔离测试包中调用。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

Set-PlayerState '1' '1'
Set-PlayerState 'seed-catalog' '1'
$null = Invoke-Query 'online' @('tracks','get','--music-id','1','--include-path') 'access_denied'
$null = Invoke-Query 'online' @('library','doctor','--as-job','--request-id','diag.denied') 'access_denied'
Set-PlayerState '2' '2'
# 续读中的音源脱离曲库不应导致同一游标无限重发，也不能继续返回残缺的成功报告。
$scan = @('duplicates','list','--method','bytes','--limit','1','--include-grouped')
$pending = (Invoke-Query 'online' $scan).catalog
Set-PlayerState 'rebind-track|1|990001' '2'
$null = Invoke-Query 'online' ($scan + @('--cursor',$pending.cursor)) 'invalid_cursor'
Set-PlayerState 'rebind-track|1|101' '2'
$work = Join-Path $local 'LibraryAutomation\Checks'
Assert-Fixture (@(Get-ChildItem -LiteralPath $work -Filter '*.check').Count -eq 0) 'Stale byte session leaked'

# 残缺的旧文件头不能永久占满检查名额，也不能凭文件名删除。
$fragments = @()
try {
    foreach ($i in 1..16) {
        $path = Join-Path $work (([guid]::NewGuid()).ToString('N') + '.check')
        [IO.File]::Open($path, 'CreateNew').Dispose()
        $fragments += $path
    }
    $pending = (Invoke-Query 'online' $scan).catalog
    foreach ($path in $fragments) {
        Assert-Fixture ((Get-Item -LiteralPath $path).Length -eq 0) 'Unverified file modified'
    }
} finally {
    foreach ($path in $fragments) { Remove-Item -LiteralPath $path }
}
$sessionFiles = @(Get-ChildItem -LiteralPath $work -Filter '*.check')
Assert-Fixture ($sessionFiles.Count -eq 1) 'Missing isolated session'
$sessionData = [IO.File]::ReadAllBytes($sessionFiles[0].FullName)
$sessionData[-1] = $sessionData[-1] -bxor 1
[IO.File]::WriteAllBytes($sessionFiles[0].FullName, $sessionData)
$null = Invoke-Query 'online' ($scan + @('--cursor',$pending.cursor)) 'invalid_cursor'
Assert-Fixture (@(Get-ChildItem -LiteralPath $work -Filter '*.check').Count -eq 0) 'Corrupt byte session leaked'
$mcp = Start-FixtureProcess $cli @('mcp')
$expected = @{}
function Get-CatalogPage([string[]]$arguments) {
    $page = (Invoke-Query $route $arguments).catalog
    $key = $arguments -join ' '
    $payload = $page | Select-Object -Property * -ExcludeProperty cursor | ConvertTo-Json -Compress -Depth 32
    if ($route -eq 'online') { $expected[$key] = $payload }
    else { Assert-Fixture ($payload -ceq $expected[$key]) "Catalog mismatch at $key" }
    return $page
}
try {
    $tools = Initialize-McpSession
    Assert-Fixture (-not ($tools | Where-Object name -EQ 'tracks_get').inputSchema.properties.PSObject.Properties['includePath']) 'Read schema exposes path'
    $null = Invoke-McpRequest 'tools/call' @{name='tracks_get';arguments=@{musicId=1;includePath=$true}} -32602
    $null = Invoke-McpRequest 'tools/call' @{name='library_doctor';arguments=@{asJob=$true;requestId='bad'}} -32602
    foreach ($route in 'online','offline') {
        if ($route -eq 'offline') {
            Set-PlayerState 'stop' 'closed'
            $proc.Dispose()
            $proc = $null
            $baseline = Get-FixtureHashes
        }
        $item = (Get-CatalogPage @('tracks','get','--music-id','7')).track
        Assert-Fixture ($item.cueTrackNo -eq 1 -and $item.endSample -eq 44100 -and -not $item.PSObject.Properties['path']) 'Missing CUE bounds or exposed path'
        Assert-Fixture ((Get-CatalogPage @('tracks','get','--music-id','6')).track.tagState -eq 'not_loaded') 'Unread tags'
        Assert-Fixture ((Get-CatalogPage @('tracks','get','--music-id','1','--include-path')).track.path.EndsWith('catalog1.flac')) 'Validated path'
        $album = (Get-CatalogPage @('albums','list','--search','Tour')).albums[0]
        Assert-Fixture ($album.versionCount -eq 7 -and $album.songCount -eq 5 -and ($album.sourceIds -join ',') -eq '0,1' -and $album.multipleArtists) 'Album or source grouping'
        $detail = (Get-CatalogPage @('albums','get',$album.albumKey)).album
        Assert-Fixture ($detail.discs.Count -eq 2 -and $detail.discs[0].missingNumbers[0] -eq 2 -and $detail.discs[0].duplicateNumbers[0] -eq 1 -and
            $detail.discs[1].unknownTrackCount -eq 1 -and $detail.conflictingTags -contains 'year') 'Disc numbering'
        $all = Get-CatalogPage @('albums','tracks',$album.albumKey,'--all-versions')
        $chosen = Get-CatalogPage @('albums','tracks',$album.albumKey)
        Assert-Fixture ($all.total -eq 7 -and $chosen.total -eq 5 -and $chosen.tracks.musicId -contains 2 -and
            $chosen.tracks.musicId -notcontains 1) 'Stable preferred version'
        Assert-Fixture ($chosen.tracks.musicId -contains 11 -and $chosen.tracks.musicId -notcontains 10 -and
            (Get-CatalogPage @('albums','list','--search','Shadow')).total -eq 0 -and
            (Get-CatalogPage @('artists','list','--search','Other credit')).total -eq 0) 'Non-representative credit or album'
        Assert-Fixture ((Get-CatalogPage @('tracks','get','--music-id','5')).track.lyricsStatus -eq 'legacy') 'Shared V2 legacy lyrics'
        $artist = (Get-CatalogPage @('artists','list')).artists | Where-Object name -CEQ 'A'
        Assert-Fixture ($artist.songCount -eq 3 -and $artist.lastYear -eq 2023 -and $artist.canCustomize) 'Credit split or duplicate'
        Assert-Fixture (-not (Get-CatalogPage @('artists','get','--name','Unknown Artist')).artist.canCustomize) 'Unknown artist'
        Assert-Fixture ((Get-CatalogPage @('artists','albums',$artist.artistKey)).albums[0].matchedCount -eq 3) 'Matched songs'
        Assert-Fixture ((Get-CatalogPage @('artists','tracks',$artist.artistKey)).total -eq 3) 'Compilation leakage'
        $null = Invoke-Query $route @('artists','get',$album.albumKey) 'not_found'
        $null = Invoke-Query $route @('albums','get',$album.albumKey,'--source-id','0') 'not_found'
        $first = Get-CatalogPage @('artists','list','--limit','1')
        if ($route -eq 'online') { $cursor = $first.cursor }
        $next = Get-CatalogPage @('artists','list','--limit','1','--cursor',$cursor)
        Assert-Fixture ($next.artists[0].artistKey -ne $first.artists[0].artistKey) 'Continuation repeated first row'
        $null = Invoke-Query $route @('artists','list','--limit','1','--cursor',$cursor,'--search','A') 'invalid_cursor'
        $roots = Get-CatalogPage @('folders','list')
        $music = $roots.folders | Where-Object name -CEQ 'Music'
        $children = Get-CatalogPage @('folders','list','--parent',$music.folderKey)
        $rock = $children.folders | Where-Object name -CEQ 'Rock'
        $direct = Get-CatalogPage @('folders','tracks',$rock.folderKey)
        $tree = Get-CatalogPage @('folders','tracks',$rock.folderKey,'--recursive')
        Assert-Fixture ($rock.directCount -eq 4 -and $rock.recursiveCount -eq 5 -and $direct.total -eq 4 -and
            $tree.total -eq 5 -and $tree.tracks.musicId -notcontains 4 -and $tree.tracks.musicId -notcontains 9 -and
            ($roots.folders | Where-Object isExternal).directCount -eq 1) 'Folder prefix, CUE container or virtual root'
        Assert-Fixture ((Get-CatalogPage @('folders','tracks','--name','Rock')).candidateKeys.Count -eq 2) 'Ambiguous folder'
        Assert-Fixture ((Get-CatalogPage @('duplicates','list')).duplicates[0].memberCount -eq 3) 'Tag evidence'
        Assert-Fixture ((Get-CatalogPage @('duplicates','list','--method','bytes')).duplicates[0].confidence -eq 'byte_identical') 'File digest'
        Assert-Fixture ((Get-CatalogPage @('tracks','missing-files')).missingFiles[0].status -eq 'marked_missing') 'Indexed missing'
        Assert-Fixture ((Get-CatalogPage @('tracks','missing-files','--verify-local')).missingFiles[0].status -eq 'confirmed_missing') 'Verified missing'
        $options = @('duplicates','list','--method','bytes','--limit','1','--include-grouped')
        $chunk = (Invoke-Query $route $options).catalog
        Assert-Fixture ($chunk.cursor -and $chunk.duplicates.Count -eq 0) 'Large same-size file ran beyond a page'
        if ($route -eq 'offline') {
            $check = @(Get-ChildItem -LiteralPath $work -Filter '*.check')
            Assert-Fixture ($check.Count -eq 1) 'No active session to retry'
            $digest = (Get-FileHash -LiteralPath $check[0].FullName).Hash
            foreach ($point in 'open','final') {
                $interrupt = Join-Path $local "busy-check-$point"
                [IO.File]::Open($interrupt, 'CreateNew').Dispose()
                try {
                    $null = Invoke-Query $route ($options + @('--cursor',$chunk.cursor)) 'owner_busy'
                    Assert-Fixture ((Get-FileHash -LiteralPath $check[0].FullName).Hash -ceq $digest) "Lost progress at $point"
                } finally { Remove-Item -LiteralPath $interrupt }
            }
        }
        $chunks = 1
        $groups = @()
        while ($chunk.PSObject.Properties['cursor']) {
            if (++$chunks -gt 30) { throw 'Byte cursor did not make progress' }
            $chunk = (Invoke-Query $route ($options + @('--cursor',$chunk.cursor))).catalog
            $groups += $chunk.duplicates
        }
        Assert-Fixture ($groups.Count -eq 2 -and ($groups[0].members.musicId -join ',') -eq '1,2' -and
            ($groups[1].members.musicId -join ',') -eq '3,4,5') 'Lost or repeated cross-page byte matches'
        Assert-Fixture (@(Get-ChildItem -LiteralPath $work -Filter '*.check').Count -eq 0) 'Completed session leaked'
        $broken = Get-CatalogPage @('playlists','broken','--playlist-id','61')
        Assert-Fixture ($broken.total -eq 2 -and $broken.broken[0].entryId -eq 601 -and $broken.broken[0].requestedMusicId -eq 9901 -and
            $broken.broken[0].alternativeMusicId -gt 0) 'Pinned track changed or disappeared'
        $doctor = Get-CatalogPage @('library','doctor','--scope','full','--limit','2')
        Assert-Fixture ($doctor.health -eq 'warning' -and $doctor.checks.Count -eq 10 -and $doctor.cursor) 'Doctor severity or cursor'
        $report = Invoke-McpTool 'library_doctor' @{checks=@('metadata','playlists');mode=$route}
        Assert-Fixture ($report.catalog.checks.Count -eq 2 -and $report.catalog.health -eq 'warning') 'MCP checks filter'
        $redacted = Invoke-McpTool 'tracks_get' @{musicId=1}
        Assert-Fixture ($redacted.route -eq $route -and -not $redacted.catalog.track.PSObject.Properties['path']) 'MCP automatic handoff'
        if ($route -eq 'offline') { Assert-Fixture ((Get-FixtureHashes) -ceq $baseline) 'Read-only catalog mutated data' }
    }
    if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '2'
    Assert-Fixture ((Invoke-McpTool 'artists_get' @{artistKey=$artist.artistKey}).route -eq 'online') 'Failed restart'
    Set-PlayerState 'seed-missing-files' '2'
    $options = @('tracks','missing-files','--verify-local','--limit','200')
    $chunk = (Invoke-Query 'online' $options).catalog
    $null = Invoke-Query 'online' @('tracks','missing-files','--limit','200','--cursor',$chunk.cursor) 'invalid_cursor'
    $null = Invoke-Query 'online' ($scan + @('--cursor',$chunk.cursor)) 'invalid_cursor'
    $found = @($chunk.missingFiles)
    $pages = 1
    while ($chunk.PSObject.Properties['cursor']) {
        if (++$pages -gt 11) { throw 'Repeated path index page' }
        $chunk = (Invoke-Query 'online' ($options + @('--cursor',$chunk.cursor))).catalog
        $found += $chunk.missingFiles
    }
    $ids = @($found | ForEach-Object { $_.musicIds[0] })
    Assert-Fixture ($pages -eq 11 -and ($ids -join ',') -eq (@(6) + (1000..2999) -join ',') -and
        ($found | ConvertTo-Json -Depth 8 -Compress) -notmatch 'udio1200') 'Path leak, lost or repeated file'
    $cue = $found[201]
    $long = $found[451]
    Assert-Fixture ($cue.markedMissing -and ($cue.musicIds -join ',') -eq '1200,3100' -and
        ($cue.cueTrackNumbers -join ',') -eq '1,2' -and $long.truncated -and $long.markedMissing -and
        $long.musicIds.Count -eq 100 -and $long.cueTrackNumbers.Count -eq 100) 'CUE grouping or truncation'
    Assert-Fixture (@(Get-ChildItem -LiteralPath $work -Filter '*.check').Count -eq 0) 'Completed missing-files index leaked'
}
finally { Stop-McpSession }
Write-Host 'PASS 14 dual catalog actions, CUE, scoped identities, doctor, stable cursors and read-only MCP handoff'
