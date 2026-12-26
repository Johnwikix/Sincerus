# Msix.ps1 -CatalogScale 或 -DiscoveryScale。仅此可选压力场景用 Python 3 标准库 sqlite3 扩充已关闭的临时夹具。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

$media = Split-Path -Parent $db
Copy-Item -LiteralPath "$layout\blank.flac" -Destination "$media\scale-1320.flac"
Set-PlayerState '2' '2'
Set-PlayerState 'scale-seed' '2'
function Measure-CatalogRead([string]$mode, [string]$group, [string]$action) {
    $samples = [Collections.Generic.List[double]]::new()
    $options = @($group,$action,'--limit','10')
    if ($group -eq 'playlists') { $options += @('--name','Scale','--genre','Blues') }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $first = Invoke-Query $mode $options
    $cold = $watch.ElapsedMilliseconds
    if ($group -eq 'albums') {
        $collection = $first.catalog.albums | Where-Object name -EQ 'Collection'
        Assert-Fixture ($collection.versionCount -eq $size) "Expected $size album members"
    }
    if ($group -eq 'playlists') {
        Assert-Fixture ($first.dryRun -and $first.smart.matchedCount -eq $size -and $first.smart.selectedCount -eq 10) 'Rule match count'
    }
    if ($group -eq 'recommend') {
        Assert-Fixture ($first.discovery.isColdStart -and $first.discovery.items.Count -gt 0 -and
            $first.discovery.items.Count -le 10) 'Cold start recommendation size'
    }
    for ($i = 0; $i -lt 10; $i++) {
        $watch.Restart()
        $null = Invoke-Query $mode $options
        $samples.Add($watch.Elapsed.TotalMilliseconds)
    }
    $values = @($samples | Sort-Object)
    $p50 = [Math]::Round($values[4],1)
    $p95 = [Math]::Round($values[9],1)
    Write-Host "$size synthetic tracks + 10 seed tracks, $mode $group $action, CLI first $cold ms, repeated n=10 P50 $p50 P95 $p95 ms"
}

foreach ($size in 30000,100000) {
    if ($size -eq 100000) {
        Assert-Fixture (!$proc -and !(Test-Path "$db-*")) 'Active fixture not closed'
        $expand = @"
import pathlib, sqlite3, sys
path=pathlib.Path(sys.argv[1]).resolve()
assert path.name=='MusicDatabase.song-v1.db' and path.parents[2].name.startswith('Sincerus.LibraryTest.')
db=sqlite3.connect(path.as_uri()+'?mode=rw',uri=True)
assert db.execute('SELECT COUNT(*) FROM Music').fetchone()[0]==30010
with db:
    db.execute('''WITH RECURSIVE seq(n) AS (VALUES(31000) UNION ALL SELECT n+1 FROM seq WHERE n<100999)
      INSERT INTO Song(Id,Title,Artist,Album,Revision,PreferredMusicId,LyricsSourceMusicId,IsFavorite,FavoriteOrder)
      SELECT n,'Scale','Artist','Collection',1,n,n,0,0 FROM seq''')
    db.execute('''INSERT INTO Music(Id,SongId,Title,TitleFromFileName,Author,Album,Path,Duration,MetadataRevision,SourceId,
      IsMissing,IsDetached,IsCueContainer,CueTrackNo,AdditionalMetadataRead,Year,Genre,Composer,TrackNumber,IsFavorite,[Order],LyricsOffsetMs)
      SELECT Id,Id,'Scale',0,'Artist','Collection',? || Id || '.flac',60000000,1,0,0,0,0,0,1,2001,'Blues','',1,0,0,0 FROM Song WHERE Id>=31000''',
      (str(path.parent/'scale-'),))
    db.execute('DELETE FROM SongAutoLinkDirty WHERE SongId>=31000')
assert db.execute('SELECT COUNT(*) FROM Music').fetchone()[0]==100010
db.close()
"@
        $expand | python -X utf8 - $db
        Assert-Fixture ($LASTEXITCODE -eq 0) 'Could not expand closed test fixture'
        Remove-Item -LiteralPath $marker
        $proc = Start-FixtureProcess $player @()
        Wait-PlayerState '2'
    }
    foreach ($mode in 'online','offline') {
        if ($mode -eq 'offline') {
            $proc.Refresh()
            Write-Host "Player test host peak working set $($proc.PeakWorkingSet64) bytes"
            Set-PlayerState 'stop' 'closed'
            $proc.Dispose()
            $proc = $null
        }
        if ($DiscoveryScale) {
            Measure-CatalogRead $mode 'playlists' 'generate'
            Measure-CatalogRead $mode 'recommend' 'personal'
        } else {
            Measure-CatalogRead $mode 'albums' 'list'
            Measure-CatalogRead $mode 'library' 'doctor'
        }
    }
}
