# 仅允许从隔离 MSIX 实例执行，所有测试材料均在本次临时目录。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

function Get-LyricApply([string[]]$arguments, [string]$request, $preview) {
    $plan = $preview.lyric
    Assert-Fixture ($preview.dryRun -and $plan.state -eq 'ready' -and $plan.planHash -cmatch '^[A-F0-9]{64}$' -and
        $plan.planToken -and $plan.expiresAt -gt 0) "Bad preview for $request $($plan | ConvertTo-Json -Depth 15 -Compress)"
    return $arguments + @('--apply','--plan-hash',$plan.planHash,'--plan-token',$plan.planToken,'--request-id',$request)
}

function Confirm-LyricWrite([string]$mode, [string[]]$arguments, [string]$request) {
    $apply = Get-LyricApply $arguments $request (Invoke-Query $mode $arguments)
    $result = Invoke-Query $mode $apply
    $retry = Invoke-Query $mode $apply
    $saved = Invoke-Query $mode @('request','status',$request)
    Assert-Fixture ($result.lyric.batchId -and $result.lyric.batchId -eq $retry.lyric.batchId -and
        $saved.batch.batch.batchId -eq $result.lyric.batchId -and $saved.batch.batch.changed -gt 0) "Receipt $request"
    return $result.lyric.batchId
}

function Undo-LyricWrite([string]$mode, [string]$batchId, [string]$request) {
    $plan = Invoke-Query $mode @('batch','undo-plan',$batchId)
    Assert-Fixture ($plan.batch.items[0].state -eq 'eligible') "Undo denied $($plan | ConvertTo-Json -Depth 12 -Compress)"
    $result = Invoke-Query $mode @('batch','undo',$batchId,'--plan-hash',$plan.batch.undoHash,'--request-id',$request)
    Assert-Fixture ($result.batch.items[0].state -eq 'restored') "Undo failed $request"
}

Set-PlayerState '1' '1'
Set-PlayerState 'lyric-instrumental' '1'
$get = @('lyrics','get','--music-id','5')
$null = Invoke-Query online $get 'access_denied'
$source = Invoke-Query online @('lyrics','sources','--music-id','3')
Assert-Fixture ($source.lyric.source -eq 'file' -and ($source | ConvertTo-Json -Depth 15) -notmatch 'Local sidecar|track3\.flac') 'Source privacy'
$null = Invoke-Query online @('lyrics','translations','--music-id','4')
$null = Invoke-Query online @('lyrics','validate','--music-id','4','--target','zh-CN')
$page = Invoke-Query online @('lyrics','mismatched','--limit','2')
Assert-Fixture ($page.lyric.cursor.Length -gt 0) 'Missing cursor'
$null = Invoke-Query online @('lyrics','mismatched','--limit','2','--cursor',$page.lyric.cursor)
$null = Invoke-Query online @('lyrics','mismatched','--limit','3','--cursor',$page.lyric.cursor) 'invalid_cursor'
Set-PlayerState '2' '2'
$empty = Invoke-Query online $get
Assert-Fixture ($empty.lyric.state -eq 'no_match') 'Expected blank fixture'
$pure = Invoke-Query online @('lyrics','get','--music-id','6')
Assert-Fixture ($pure.lyric.state -eq 'instrumental') 'Instrumental decision lost'
$negative = Invoke-Query online @('lyrics','offset','--music-id','1','--ms','-2000')
Assert-Fixture ($negative.lyric.outOfBounds -gt 0 -and $negative.lyric.PSObject.Properties.Name -notcontains 'planToken') 'Unsafe shift was allowed'
$export = @('lyrics','export-lrc','--music-id','4','--layout','bilingual')
$online = Invoke-Query online $export
Assert-Fixture ($online.lyric.outputs[0].content -match 'Morning sun\n\[00:01.000\]朝阳') 'Bilingual timestamps'
$output = "$testDocuments\copy.lrc"
$null = Invoke-Query online ($export + @('--output',$output)) 'access_denied'
$inputFile = "$testDocuments\song.lrc"
$import = @('lyrics','import','--music-id','5','--input',$inputFile)
[IO.File]::WriteAllText($inputFile,'[00:01]A<00:02>B')
$rich = Invoke-Query online $import
Assert-Fixture ($rich.lyric.state -eq 'lossless_format_required' -and $rich.lyric.PSObject.Properties.Name -notcontains 'planHash') 'Rich lyrics accepted'
[IO.File]::WriteAllText($inputFile,"[00:01]春天来了")
$stale = Get-LyricApply $import 'lyrics.stale' (Invoke-Query online $import)
Set-PlayerState 'lyric-language' '2'
$null = Invoke-Query online $stale 'plan_changed'
$batchId = Confirm-LyricWrite online $import 'lyrics.original'
$romanize = @('lyrics','romanize','--music-id','5','--language','mandarin')
$romanized = Confirm-LyricWrite online $romanize 'lyrics.romanize'
Undo-LyricWrite online $romanized 'lyrics.romanize.undo'
Set-PlayerState 'lyric-manual' '2'
$protected = Invoke-Query online @('batch','undo-plan',$batchId)
Assert-Fixture ($protected.batch.items[0].state -eq 'ownership_changed') 'User takeover lost'
Set-PlayerState '3' '3'
# LocalState 可能启用 EFS，不能作为允许写回的普通文件。使用现有夹具将 1–3 号
# 音轨移至隔离文档库，复制同名歌词。附加的触发器仅匹配 collection.fault 请求。
Set-PlayerState 'collection-fault' '3'
$sidecar = Join-Path (Split-Path $db) 'track3.lrc'
[IO.File]::WriteAllBytes($sidecar, [IO.File]::ReadAllBytes("$local\track3.lrc"))
Set-PlayerState 'stop' 'closed'
$proc.Dispose()
$proc = $null
$before = Get-FixtureHashes
$offline = Invoke-Query offline $export
Assert-Fixture ($before -ceq (Get-FixtureHashes) -and
    $offline.lyric.outputs[0].content -ceq $online.lyric.outputs[0].content) 'On/off projection mismatch'
$file = Invoke-Query offline ($export + @('--output',$output,'--request-id','lyrics.copy'))
Assert-Fixture ($file.receiptState -eq 'committed' -and [IO.File]::ReadAllText($output) -ceq $offline.lyric.outputs[0].content) 'File receipt'
$move = @('lyrics','offset','--music-id','1','--ms','500')
$shifted = Confirm-LyricWrite offline $move 'lyrics.shift'
$check = Invoke-Query offline @('lyrics','get','--music-id','1')
Assert-Fixture ($check.lyric.lines[0].startMs -eq 1500 -and $check.lyric.ownerKind -eq 'version') 'Version shift'
Undo-LyricWrite offline $shifted 'lyrics.shift.undo'
$disk = @('lyrics','offset','--music-id','3','--ms','500','--write-file')
$staleFile = Get-LyricApply $disk 'lyrics.file-stale' (Invoke-Query offline $disk)
[IO.File]::WriteAllText($sidecar,'[00:01]Other')
$null = Invoke-Query offline $staleFile 'plan_changed'
$fileBatch = Confirm-LyricWrite offline $disk 'lyrics.file'
Undo-LyricWrite offline $fileBatch 'lyrics.file.undo'
Assert-Fixture ([IO.File]::ReadAllText($sidecar) -ceq '[00:01]Other') 'File compensation'
Write-Host 'PASS lyric snapshots, permission boundaries, source checks, shift, pronunciation, guarded batch undo and file recovery'
