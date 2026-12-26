#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Publish,
    [Parameter(Mandatory)] [string]$ScratchRoot,
    [Parameter(Mandatory)] [string]$MakeAppx,
    [switch]$AgentSession,
    [switch]$EditsOnly,
    [switch]$SnapshotsOnly,
    [switch]$CatalogScale,
    [switch]$DiscoveryScale,
    [switch]$CatalogOnly,
    [switch]$ArtOnly,
    [switch]$ControlOnly,
    [switch]$LyricOnly,
    [switch]$ScanOnly,
    [switch]$TransferOnly,
    [switch]$ProvidersOnly,
    [switch]$RemoteOnly,
    [switch]$SavedOnly,
    [switch]$SmartOnly,
    [switch]$DiscoveryOnly,
    [switch]$JobsOnly,
    [switch]$CollectionsOnly,
    [switch]$Scale
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = (Resolve-Path "$PSScriptRoot\..\..").Path
$Publish = (Resolve-Path -LiteralPath $Publish).Path
if (-not [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes("$Publish\Sincerus.dll")).Contains('LibraryMsixHost')) {
    throw 'Requires an isolated -p:LibraryMsixTest=true publication.'
}
$id = [Guid]::NewGuid().ToString('N').Substring(0,12)
$name = "Sincerus.LibraryTest.$id"
$root = [IO.Directory]::CreateDirectory((Join-Path $ScratchRoot $name)).FullName
$layout = [IO.Directory]::CreateDirectory("$root\layout").FullName
$cli = "sincerus-query-$id.exe"
$player = "sincerus-host-$id.exe"
$aliases = "$env:LOCALAPPDATA\Microsoft\WindowsApps"
$proc = $null
$package = $null
$registered = $false
$documents = [Environment]::GetFolderPath([Environment+SpecialFolder]::MyDocuments)
if (-not $documents -or $documents -match '(?i)onedrive' -or
    [IO.DriveInfo]::new([IO.Path]::GetPathRoot($documents)).DriveType -ne 'Fixed') {
    throw 'The integration test requires a local, unsynced Documents directory.'
}
$testDocuments = Join-Path $documents $name
$created = $false

function Assert-Fixture($ok, [string]$message) {
    if (-not $ok) { throw $message }
}

function Start-FixtureProcess([string]$alias, [string[]]$arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $aliases $alias))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $root
    $start.RedirectStandardInput = $true
    $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    return [Diagnostics.Process]::Start($start)
}

function Invoke-Query([string]$mode, [string[]]$arguments, [string]$code = 'ok') {
    $client = Start-FixtureProcess $cli ($arguments + @('--mode',$mode,'--json'))
    try {
        $output = $client.StandardOutput.ReadToEndAsync()
        $errors = $client.StandardError.ReadToEndAsync()
        if (-not $client.WaitForExit(35000)) {
            $client.Kill()
            throw 'CLI timeout'
        }
        $json = $output.Result
        if (-not $json) { throw "CLI exited $($client.ExitCode) $($errors.Result)" }
        $result = ConvertFrom-Json -InputObject $json -Depth 32
        Assert-Fixture ($result.code -eq $code -and (($client.ExitCode -eq 0) -eq ($code -eq 'ok'))) "$mode $arguments expected $code got $json"
        if ($code -eq 'ok' -and $mode -ne 'auto') {
            Assert-Fixture ($result.route -eq $mode) "Wrong route $json"
        }
        return $result
    }
    finally { $client.Dispose() }
}

function Wait-PlayerState([string]$expected) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 45) {
        if (Test-Path -LiteralPath $marker) {
            try { $value = [IO.File]::ReadAllText($marker) }
            catch [IO.IOException] { Start-Sleep -Milliseconds 40; continue }
            if ($value) {
                Assert-Fixture ($value -eq $expected) "Expected $expected, got $value"
                return
            }
        }
        if ($proc.HasExited) { throw "Player exited $($proc.ExitCode) $($proc.StandardError.ReadToEnd())" }
        Start-Sleep -Milliseconds 60
    }
    throw "Player timeout at $expected in $local"
}

function Set-PlayerState([string]$request, [string]$expected) {
    Remove-Item -LiteralPath $marker
    [IO.File]::WriteAllText("$local\request.tmp", $request)
    [IO.File]::Move("$local\request.tmp", "$local\request.txt")
    Wait-PlayerState $expected
    if ($request -eq 'stop') { Assert-Fixture ($proc.WaitForExit(5000) -and $proc.ExitCode -eq 0) 'Player shutdown failed' }
}

function Get-FixtureHashes {
    $files = @(Get-Item -LiteralPath $db) + @(Get-ChildItem "$local\LlmTranslationCache" -File) +
        @(Get-ChildItem -LiteralPath $local -File | Where-Object Name -Like 'track*')
    # 在线核对时允许 SQLite 保持原有写句柄，仍逐字节核对主库和媒体文件。
    $hashes = foreach ($file in $files) {
        $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        try { (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
        finally { $stream.Dispose() }
    }
    return $hashes -join ','
}

try {
    Assert-Fixture (-not (Get-AppxPackage -Name $name)) 'Package name collision'
    $null = New-Item -Path $testDocuments -ItemType Directory
    $created = $true
    Copy-Item -Path "$Publish\*" -Destination $layout -Recurse
    & ffmpeg.exe -nostdin -v error -f lavfi -i 'anullsrc=r=44100:cl=stereo' -t 1 "$layout\blank.flac"
    if ($LASTEXITCODE) { throw 'Cannot create the empty-tag FLAC fixture' }
    # WinUI 通过包标识查询资源。保留发布产物中的 XBF 和资源，仅将隔离副本的索引名改为测试包名。
    $makePri = Join-Path (Split-Path $MakeAppx) 'makepri.exe'
    @"
<resources targetOsVersion="10.0.0" majorVersion="1"><index root="\" startIndexAt="resources.pri">
<default><qualifier name="Language" value="en"/></default>
<indexer-config type="PRI"/></index></resources>
"@ | Set-Content "$root\fixture-pri.xml" -Encoding utf8
    & $makePri new /pr $Publish /in $name /cf "$root\fixture-pri.xml" /of "$layout\resources.pri" /o *> "$root\pri.log"
    if ($LASTEXITCODE) { throw (Get-Content "$root\pri.log" -Tail 8 | Out-String) }
    [xml]$manifest = Get-Content "$repo\Package.appxmanifest" -Raw
    $extension = $manifest.SelectSingleNode("//*[@Category='windows.appExecutionAlias']")
    Assert-Fixture ($extension.Executable -eq 'Sincerus.Cli.exe') 'Missing application alias'
    $queryExtension = $extension.OuterXml.Replace('sincerus-cli.exe', $cli)
    $hostExtension = $extension.OuterXml.Replace('sincerus-cli.exe', $player).Replace('Sincerus.Cli.exe','Sincerus.exe')
    Copy-Item "$repo\Assets\Square150x150Logo.scale-100.png" "$layout\fixture.png"
    @"
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
 xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
 xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
 xmlns:desktop4="http://schemas.microsoft.com/appx/manifest/desktop/windows10/4"
 xmlns:uap5="http://schemas.microsoft.com/appx/manifest/uap/windows10/5" IgnorableNamespaces="uap rescap desktop4 uap5">
 <Identity Name="$name" Version="1.0.0.0" Publisher="CN=Sincerus Library Test" ProcessorArchitecture="x64"/>
 <Properties><DisplayName>$name</DisplayName><PublisherDisplayName>Library Test</PublisherDisplayName><Logo>fixture.png</Logo></Properties>
 <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.19041.0" MaxVersionTested="10.0.26100.0"/></Dependencies>
 <Resources><Resource Language="en-us"/></Resources>
 <Applications><Application Id="App" desktop4:SupportsMultipleInstances="true" Executable="Sincerus.exe" EntryPoint="Windows.FullTrustApplication">
 <uap:VisualElements DisplayName="$name" Description="$name" Square150x150Logo="fixture.png" Square44x44Logo="fixture.png" BackgroundColor="transparent" AppListEntry="none"/>
 <Extensions>$queryExtension</Extensions>
 </Application>
 <Application Id="Host" desktop4:SupportsMultipleInstances="true" Executable="Sincerus.exe" EntryPoint="Windows.FullTrustApplication">
 <uap:VisualElements DisplayName="Test host" Description="$name" Square150x150Logo="fixture.png" Square44x44Logo="fixture.png" BackgroundColor="transparent" AppListEntry="none"/>
 <Extensions>$hostExtension</Extensions>
 </Application></Applications>
 <Capabilities><rescap:Capability Name="runFullTrust"/></Capabilities>
</Package>
"@ | Set-Content "$layout\AppxManifest.xml" -Encoding utf8
    & $MakeAppx pack /d $layout /p "$root\fixture.msix" /o /nc /l *> "$root\pack.log"
    if ($LASTEXITCODE) { throw (Get-Content "$root\pack.log" -Tail 12 | Out-String) }
    & $MakeAppx unpack /p "$root\fixture.msix" /d "$root\install" /o *> "$root\unpack.log"
    if ($LASTEXITCODE) { throw (Get-Content "$root\unpack.log" -Tail 12 | Out-String) }
    Add-AppxPackage -Register "$root\install\AppxManifest.xml" -DisableDevelopmentMode:$false
    $registered = $true
    $package = Get-AppxPackage -Name $name
    Assert-Fixture ($package.Name -eq $name) 'Package not registered'
    Write-Host "Registered $($package.PackageFullName)"
    $local = "$env:LOCALAPPDATA\Packages\$($package.PackageFamilyName)\LocalState"
    $marker = "$local\state.txt"
    $db = "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db"
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '1'
    Assert-Fixture (Test-Path -LiteralPath $db) 'Wrong packaged library location'
    $status = @('library','status')
    $export = @('lyrics','export','--music-id','1','--target','zh-CN')
    Assert-Fixture ((Invoke-Query 'online' $status).data.access -eq 1) 'Expected default tier 1 read-only access'
    $null = Invoke-Query 'online' $export 'access_denied'
    $dryCompact = (Invoke-Query 'online' @('library','compact','--dry-run')).compact
    Assert-Fixture ($dryCompact.dryRun -and $dryCompact.pageSize -gt 0) 'Read-only compact dry-run failed'
    $null = Invoke-Query 'online' @('library','compact','--vacuum') 'access_denied'
    $null = Invoke-Query 'online' @('library','compact','--dry-run','--vacuum') 'invalid_arguments'
    $found = (Invoke-Query 'online' @('tracks','list','--search','歌曲 3')).data.items
    Assert-Fixture ($found.Count -eq 1 -and $found[0].track.musicId -eq 3) 'Track search failed'
    Assert-Fixture ((Invoke-Query 'online' @('tracks','list','--search','%')).data.items.Count -eq 0) 'Search wildcard was not escaped'
    $null = Invoke-Query 'online' @('tracks','list','--search','   ') 'invalid_arguments'
    Set-PlayerState '0' '0'
    $null = Invoke-Query 'auto' $status 'access_denied'
    $probe = Start-FixtureProcess $cli @('library','probe')
    try {
        Assert-Fixture ($probe.WaitForExit(8000) -and $probe.ExitCode -eq 3 -and
            ($probe.StandardOutput.ReadToEnd() | ConvertFrom-Json).code -eq 'access_denied') 'Unauthorised owner probe'
    } finally { $probe.Dispose() }
    $public = (Invoke-Query 'offline' @('capabilities','--command','playlists get')).capabilities
    Assert-Fixture ($public.commands.Count -eq 1 -and $null -eq $public.commands[0].availableNow -and
        -not $public.PSObject.Properties['effectiveTier']) 'Unregistered discovery exposed grant information'
    if ($CatalogScale -or $DiscoveryScale) {
        . "$PSScriptRoot\CatalogScale.ps1"
        return
    }
    if ($CatalogOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Catalog.ps1"
        return
    }
    if ($ControlOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Control.ps1"
        return
    }
    if ($LyricOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Lyric.ps1"
        return
    }
    if ($ScanOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Scan.ps1"
        return
    }
    if ($TransferOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Transfer.ps1"
        return
    }
    if ($ProvidersOnly) {
        . "$PSScriptRoot\Providers.ps1"
        return
    }
    if ($RemoteOnly) {
        . "$PSScriptRoot\Remote.ps1"
        return
    }
    if ($SavedOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Saved.ps1"
        return
    }
    if ($SmartOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Smart.ps1"
        return
    }
    if ($DiscoveryOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Discovery.ps1"
        return
    }
    if ($ArtOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Art.ps1"
        return
    }
    if ($JobsOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Jobs.ps1"
        return
    }
    if ($CollectionsOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Collections.ps1"
        return
    }
    if ($SnapshotsOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Snapshots.ps1"
        return
    }
    if ($Scale) {
        . "$PSScriptRoot\Scale.ps1"
        return
    }
    if ($EditsOnly) {
        . "$PSScriptRoot\Mcp.ps1"
        . "$PSScriptRoot\Edits.ps1"
        return
    }
    if ($AgentSession) {
        # 独立 Agent 只收到此临时包的别名和随包 Skill。播放器退出后无人持有曲库。
        Set-PlayerState '3' '3'
        Set-PlayerState 'stop' 'closed'
        $proc.Dispose()
        $proc = $null
        $entry = (Resolve-Path -LiteralPath "$root\install\skills\sincerus-library\SKILL.md").Path
        $session = @{ cli=(Join-Path $aliases $cli); skill=$entry; finish="$root\complete" }
        $session | ConvertTo-Json | Set-Content -LiteralPath "$root\agent-session.json" -Encoding utf8
        Write-Host "Agent session $root\agent-session.json"
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath $session.finish)) {
            if ($timer.Elapsed.TotalMinutes -ge 15) { throw 'Agent session timed out' }
            Start-Sleep -Milliseconds 500
        }
        return
    }
    Set-PlayerState '1' '1'
    $null = Invoke-Query 'online' $export 'access_denied'
    $null = Invoke-Query 'online' $status
    Set-PlayerState '2' '2'
    $null = Invoke-Query 'offline' $status 'owner_busy'
    Assert-Fixture ((Invoke-Query 'auto' $status).route -eq 'online') 'Auto missed the player'
    $first = Invoke-Query 'online' @('tracks','list','--limit','2')
    Set-PlayerState 'policy' '2'
    $null = Invoke-Query 'online' @('tracks','list','--cursor',$first.data.cursor,'--limit','2') 'invalid_cursor'
    Set-PlayerState 'policy' '2'
    $one = Invoke-Query 'online' $export
    Assert-Fixture ($one.data.items[0].state -eq 'missing') ("Unexpected shared lyric state " + ($one | ConvertTo-Json -Depth 10 -Compress))
    $task = $one.data.items[0].task
    Assert-Fixture ($task.lines.Count -eq 2 -and $task.lines[0].text -eq 'Morning sun') 'Duplicate lines not collapsed'
    $preview = "$root\preview.jsonl"
    @(
        '{"musicId":1,"metadataRevision":7,"fields":{"year":"2020"},"evidence":"fixture"}'
        ('{"musicId":1,"taskId":"' + $task.taskId + '","lines":[{"id":1,"text":"晨光"},{"id":2,"text":"开门"}]}')
        '{"musicId":1,"metadataRevision":6,"fields":{"year":"2019"},"evidence":"fixture"}'
        ('{"musicId":1,"taskId":"' + $task.taskId + '","lines":[{"id":1,"text":"重复"},{"id":1,"text":"重复"}]}')
    ) | Set-Content -LiteralPath $preview -Encoding utf8
    $cases = [ordered]@{
        status = $status
        page = @('tracks','list','--limit','2')
        fields = @('tracks','list','--missing','composer,lyricist,year')
        missing = @('lyrics','missing','--target','zh-CN')
        shared = $export
        preview = @('batch','preview','--input',$preview)
    }
    foreach ($i in 2..10) { $cases["export$i"] = @('lyrics','export','--music-id',"$i") }
    $online = @{}
    foreach ($key in $cases.Keys) {
        $online[$key] = (Invoke-Query 'online' $cases[$key]).data
        if ($key -like 'export*') { Write-Host "$key $($online[$key].items[0].state)" }
    }
    $cases.next = @('tracks','list','--limit','2','--cursor',$online.page.cursor)
    $online.next = (Invoke-Query 'online' $cases.next).data
    Assert-Fixture (($online.page.items.track.musicId -join ',') -eq '1,2' -and ($online.next.items.track.musicId -join ',') -eq '3,4') 'Incorrect cursor'
    Assert-Fixture (($online.missing.items.track.musicId -join ',') -eq '1,2,3,6') "Unexpected candidates $($online.missing.items.track.musicId)"
    Assert-Fixture ($online.fields.items.Count -eq 9 -and $online.fields.items[5].state -eq 'needs_tag_read') 'Unread or remote tracks'
    Assert-Fixture ($online.shared.items[0].task.ownerKind -eq 'song' -and $online.export2.items[0].task.ownerKind -eq 'version') 'Lyrics ownership'
    Assert-Fixture ($online.export3.items[0].task.lines[0].text -eq 'Local sidecar') 'Sidecar priority'
    Assert-Fixture ($online.export8.items[0].state -eq 'source_unknown' -and $online.export7.items[0].state -eq 'translation_present') 'Cache output'
    Assert-Fixture (($online.preview.items.state -join ',') -eq 'would_fill,would_translate,revision_conflict,invalid_proposal') 'Invalid preview'
    $access = "$local\LibraryAutomation\access.json"
    $changed = "$root\source.jsonl"
    $fileTask = $online.export3.items[0].task.taskId
    ('{"musicId":3,"taskId":"' + $fileTask + '","lines":[{"id":1,"text":"本地"}]}') | Set-Content -LiteralPath $changed -Encoding utf8
    $sidecar = "$local\track3.lrc"
    $original = [IO.File]::ReadAllBytes($sidecar)
    [IO.File]::WriteAllText($sidecar, '[00:02.00]Local sidecar')
    $stale = Invoke-Query 'online' @('batch','preview','--input',$changed)
    Assert-Fixture ($stale.data.items[0].state -eq 'source_changed') 'Changed timeline accepted a stale task'
    [IO.File]::WriteAllBytes($sidecar, $original)
    $grant = Get-Content $access -Raw | ConvertFrom-Json
    Assert-Fixture ($online.status.location -eq 'documents' -and $online.status.schema -eq $grant.schema -and
        $online.status.songSchema -eq $grant.songSchema) 'Wrong registered schema or candidate'
    Assert-Fixture ($grant.packageFamily -eq $package.PackageFamilyName -and $grant.libraryId -eq $online.status.libraryId) 'Registration mismatch'
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
    $before = Get-FixtureHashes
    $null = Invoke-Query 'online' $status 'not_ready'
    Assert-Fixture ((Invoke-Query 'auto' $status).route -eq 'offline') 'Auto missed offline library'
    foreach ($key in $cases.Keys) {
        $offline = (Invoke-Query 'offline' $cases[$key]).data
        Assert-Fixture (($offline | ConvertTo-Json -Depth 32 -Compress) -ceq ($online[$key] | ConvertTo-Json -Depth 32 -Compress)) "Different data $key"
    }
    Assert-Fixture ($before -ceq (Get-FixtureHashes)) 'Library, cache or fixture files changed'
    Assert-Fixture (-not (Test-Path "$db-*")) 'Unexpected SQLite journal'
    Write-Host "PASS $($cases.Count) online/offline pairs, library $($grant.libraryId), instance $($grant.instanceId), task $($task.taskId)"
    # 切换测试库目录到联接，再以损坏文件替换同名数据库。两种情况都必须在 SQLite 打开前拒绝。
    $parent = Split-Path -Parent $db
    $savedDirectory = Join-Path (Split-Path -Parent $parent) 'fixture-saved'
    Assert-Fixture ($parent.StartsWith("$testDocuments\") -and !(Test-Path $savedDirectory)) 'Unexpected fixture paths'
    Move-Item -LiteralPath $parent -Destination $savedDirectory
    try {
        $link = New-Item -ItemType Junction -Path $parent -Target $savedDirectory
        try { $null = Invoke-Query 'offline' $status 'unsupported_location' }
        finally { $link.Delete() }
    } finally { Move-Item -LiteralPath $savedDirectory -Destination $parent }
    Move-Item -LiteralPath $db -Destination "$db.original"
    try {
        [IO.File]::WriteAllText($db, 'not a database')
        $null = Invoke-Query 'offline' $status 'access_denied'
        Assert-Fixture ([IO.File]::ReadAllText($db) -ceq 'not a database') 'Unregistered DB opened for migration'
    } finally {
        if (Test-Path -LiteralPath $db) { Remove-Item -LiteralPath $db }
        Move-Item -LiteralPath "$db.original" -Destination $db
    }
    Write-Host 'PASS disabled probe, junction parent rejection and substituted DB rejected before SQLite'
    Copy-Item -LiteralPath $db -Destination "$local\MusicDatabase.song-v1.db"
    $null = Invoke-Query 'offline' $status 'ambiguous_library'
    Remove-Item -LiteralPath "$local\MusicDatabase.song-v1.db"
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '2'
    $reopened = (Invoke-Query 'online' $export).data
    Assert-Fixture ($reopened.items[0].task.taskId -eq $task.taskId) ("Task changed after reopen " + (@($online.shared,$reopened) | ConvertTo-Json -Depth 32 -Compress))
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
    # 副本移动到 LocalState 不能继承文档目录原库的授权。播放器重开并明确授权后再核对回退路径。
    Copy-Item -LiteralPath $db -Destination "$local\MusicDatabase.song-v1.db"
    Remove-Item -LiteralPath $db
    $null = Invoke-Query 'offline' $status 'access_denied'
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '1'
    $null = Invoke-Query 'online' $export 'access_denied'
    Set-PlayerState '2' '2'
    $fallback = (Invoke-Query 'online' $export).data
    Assert-Fixture ($fallback.location -eq 'local') 'Expected LocalState'
    Assert-Fixture ($fallback.instanceId -ne $grant.instanceId -and $fallback.libraryId -eq $grant.libraryId) 'Clone identity mismatch'
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
    $again = (Invoke-Query 'offline' $export).data
    Assert-Fixture (($fallback | ConvertTo-Json -Depth 32 -Compress) -ceq ($again | ConvertTo-Json -Depth 32 -Compress)) 'Fallback export mismatch'
    Write-Host 'PASS Documents and LocalState fallback, clone requires a new grant and instance'
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '2'
    # 同一活动库分两个输入帧、两个提交块和两个逆序补偿块。
    Set-PlayerState '1' '1'
    $null = Invoke-Query 'online' @('batch','status','B1') 'access_denied'
    Set-PlayerState '3' '3'
    $writeGrant = (Invoke-Query 'online' $status).data
    Assert-Fixture ($writeGrant.access -eq 3 -and $writeGrant.allowFileWrites -and $writeGrant.writeUntil -gt [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()) 'Missing persistent write grant'
    $track = (Invoke-Query 'online' @('tracks','list','--limit','1')).data.items[0].track
    $meta = @{musicId=1;metadataRevision=$track.metadataRevision;taskId=$track.taskId;evidence='fixture';
        fields=@{composer='甲';lyricist='丙';genre='Jazz';conductor='指挥'}}
    $lyrics = @{}
    foreach ($index in 1..3) {
        $baseline = (Invoke-Query 'online' @('lyrics','export','--music-id',"$index")).data.items[0].task
        $translated = @(@{id=1;text='晨光'})
        if ($index -eq 1) { $translated += @{id=2;text='开门'} }
        $lyrics[$index] = @{musicId=$index;taskId=$baseline.taskId;lines=$translated}
    }
    $frame0 = "$root\0.jsonl"
    $frame1 = "$root\1.jsonl"
    @($meta,$lyrics[2]) | ForEach-Object { $_ | ConvertTo-Json -Depth 10 -Compress } | Set-Content $frame0 -Encoding utf8
    @($lyrics[1],$lyrics[3]) | ForEach-Object { $_ | ConvertTo-Json -Depth 10 -Compress } | Set-Content $frame1 -Encoding utf8
    $filesBefore = ((Get-ChildItem -LiteralPath $local -Filter 'track*' -File | Get-FileHash).Hash -join ',')
    $stage = @('batch','stage','--input',$frame0,'--batch-id','B1','--request-id','frame0')
    $first = (Invoke-Query 'online' $stage).batch
    $repeat = (Invoke-Query 'online' $stage).batch
    Assert-Fixture ($first.batch.version -eq $repeat.batch.version -and $first.batch.count -eq 2) 'Frame replay appended twice'
    $null = Invoke-Query 'online' @('batch','stage','--input',$frame1,'--batch-id','B1','--request-id','frame0') 'request_reused'
    $null = Invoke-Query 'online' @('batch','stage','--input',$frame0,'--batch-id','B1','--frame','1') 'duplicate_target'
    $second = (Invoke-Query 'online' @('batch','stage','--input',$frame1,'--batch-id','B1','--frame','1')).batch.batch
    $null = Invoke-Query 'online' @('batch','seal','B1','--frames','2','--plan-hash',$second.planHash,'--chunk-size','2','--commit-mode','atomic') 'atomic_limit'
    $sealed = (Invoke-Query 'online' @('batch','seal','B1','--frames','2','--plan-hash',$second.planHash,'--chunk-size','2')).batch.batch
    $show = Invoke-Query 'online' @('batch','show','B1')
    Assert-Fixture ($show.batch.items.Count -eq 4 -and $sealed.state -eq 'sealed') 'Staged plan incomplete'
    $apply = @('batch','apply','B1','--plan-hash',$sealed.planHash,'--request-id','apply1')
    Set-PlayerState 'open-editor' '3'
    $null = Invoke-Query 'online' $apply 'editor_busy'
    Set-PlayerState 'close-editor' '3'
    foreach ($fault in 'fault-log','fault') {
        Set-PlayerState $fault '3'
        $null = Invoke-Query 'online' $apply 'constraint_failed'
        $null = Invoke-Query 'online' @('request','status','apply1') 'request_not_found'
        $unchanged = (Invoke-Query 'online' @('tracks','list','--limit','1')).data.items[0].track
        Assert-Fixture ($unchanged.fields.composer -eq '' -and $unchanged.metadataRevision -eq 7) "$fault did not roll back business data"
        Set-PlayerState 'recover' '3'
    }
    $applied = (Invoke-Query 'online' $apply).batch.batch
    Assert-Fixture ($applied.next -eq 2 -and $applied.changed -eq 5 -and $applied.state -eq 'applying') 'Incorrect first commit'
    $paused = (Invoke-Query 'online' @('batch','pause','B1','--version',"$($applied.version)")).batch.batch
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
    $replay = (Invoke-Query 'offline' $apply).batch.batch
    $receipt = (Invoke-Query 'offline' @('request','status','apply1')).batch.batch
    Assert-Fixture ($replay.version -eq $applied.version -and $receipt.next -eq 2) 'Replay changed cursor or receipt'
    $null = Invoke-Query 'offline' @('batch','resume','B1','--version',"$($applied.version)",'--plan-hash',$sealed.planHash) 'state_conflict'
    $resume = @('batch','resume','B1','--version',"$($paused.version)",'--plan-hash',$sealed.planHash,'--request-id','apply2')
    $complete = (Invoke-Query 'offline' $resume).batch.batch
    Assert-Fixture ($complete.state -eq 'completed' -and $complete.changed -eq 7) 'Offline resume failed'
    foreach ($index in 1..3) {
        $check = Invoke-Query 'offline' @('lyrics','export','--music-id',"$index")
        Assert-Fixture ($check.data.items[0].state -eq 'translation_present') 'Accepted language missing'
    }
    Write-Host 'PASS stage, duplicate detection, active editor, rollback on receipt failure, online apply -> offline retry/resume (7 changes)'
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '3'
    Set-PlayerState 'check-applied' '3'
    $undoOptions = @('--on-conflict','skip-conflicts','--chunk-size','2')
    $earlyUndo = (Invoke-Query 'online' (@('batch','undo-plan','B1') + $undoOptions)).batch
    Set-PlayerState 'edit' '3'
    $undoPlan = (Invoke-Query 'online' (@('batch','undo-plan','B1') + $undoOptions)).batch
    $secondPage = (Invoke-Query 'online' (@('batch','undo-plan','B1','--offset','2') + $undoOptions)).batch
    Assert-Fixture ($secondPage.undoHash -eq $undoPlan.undoHash -and
        @($secondPage.items | Where-Object State -EQ 'ownership_changed').Count -eq 3) 'Manual ownership was lost'
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
    $undoArgs = @('batch','undo','B1','--plan-hash',$earlyUndo.undoHash,'--request-id','reverse1') + $undoOptions
    $undo = (Invoke-Query 'offline' $undoArgs).batch.batch
    Assert-Fixture ($undo.changed -eq 2 -and $undo.next -eq 2) 'Unexpected reverse order or count'
    $history = (Invoke-Query 'offline' @('batch','show',$undo.batchId)).batch.items
    Assert-Fixture ($history.Count -eq 4 -and $history[0].ordinal -eq 3 -and $history[0].state -eq 'translation=restored' -and
        $history[2].state -eq 'pending' -and $history[3].ordinal -eq 0) 'Reverse history shows forward results'
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '3'
    $sameUndo = (Invoke-Query 'online' $undoArgs).batch.batch
    Assert-Fixture ($sameUndo.batchId -eq $undo.batchId) 'Undo replay created a second compensation'
    $undoResume = @('batch','resume',$undo.batchId,'--version',"$($undo.version)",'--plan-hash',$undo.planHash,'--request-id','reverse2')
    Set-PlayerState 'fault' '3'
    $null = Invoke-Query 'online' $undoResume 'constraint_failed'
    $null = Invoke-Query 'online' @('request','status','reverse2') 'request_not_found'
    $partial = (Invoke-Query 'online' @('batch','status','B1')).batch.batch
    Assert-Fixture ($partial.restored -eq 2) 'Undo rollback moved parent progress'
    Set-PlayerState 'recover' '3'
    $reversed = (Invoke-Query 'online' $undoResume).batch.batch
    Assert-Fixture ($reversed.changed -eq 3 -and $reversed.conflicts -eq 4 -and $reversed.state -eq 'completed_with_conflicts') 'Partial undo count'
    $null = Invoke-Query 'online' $undoResume
    $history = (Invoke-Query 'online' @('batch','show',$undo.batchId,'--offset','2')).batch.items
    Assert-Fixture ($history.Count -eq 2 -and $history[1].state -match 'lyricist=restored' -and
        $history[1].state -match 'composer=ownership_changed') 'Missing reverse history conflicts'
    Set-PlayerState 'check-undo' '3'
    $after = (Invoke-Query 'online' @('batch','status','B1')).batch.batch
    Assert-Fixture ($after.restored -eq 3 -and $after.changed -eq 7) 'Parent recovery progress'
    $filesAfter = ((Get-ChildItem -LiteralPath $local -Filter 'track*' -File | Get-FileHash).Hash -join ',')
    Assert-Fixture ($filesBefore -ceq $filesAfter) 'Library-only batch wrote files'
    Write-Host 'PASS offline undo -> online resume, 3 restored, 4 manual changes preserved, ABA, NULL, favorite, queue, scan and playback projection'
    # 小批原子模式不因另一批抢先补全某一首就提交剩余项。
    $rows = (Invoke-Query 'online' @('tracks','list')).data.items
    $atomic = "$root\atomic.jsonl"
    $winner = "$root\winner.jsonl"
    $inputRows = foreach ($index in 3,4) {
        $target = $rows[$index].track
        @{musicId=$target.musicId;taskId=$target.taskId;metadataRevision=$target.metadataRevision;
            evidence='fixture';fields=@{year='2001'}} | ConvertTo-Json -Compress
    }
    $inputRows | Set-Content $atomic -Encoding utf8
    $inputRows[0] | Set-Content $winner -Encoding utf8
    $null = Invoke-Query 'online' @('batch','stage','--batch-id','atomic','--input',$atomic)
    $all = (Invoke-Query 'online' @('batch','seal','atomic','--commit-mode','atomic')).batch.batch
    $null = Invoke-Query 'online' @('batch','stage','--batch-id','winner','--input',$winner)
    $single = (Invoke-Query 'online' @('batch','seal','winner','--commit-mode','atomic')).batch.batch
    $winnerArgs = @('batch','apply','winner','--plan-hash',$single.planHash,'--request-id','lost')
    Set-PlayerState 'lose-reply' '3'
    $null = Invoke-Query 'online' $winnerArgs 'outcome_unknown'
    Assert-Fixture ($proc.WaitForExit(5000) -and $proc.ExitCode -eq 86) 'Expected player exit after commit'
    $proc.Dispose()
    $proc = $null
    $lost = (Invoke-Query 'offline' @('request','status','lost')).batch.batch
    $recovered = (Invoke-Query 'offline' $winnerArgs).batch.batch
    Assert-Fixture ($lost.changed -eq 1 -and $lost.version -eq $recovered.version) 'Lost ACK recovery failed'
    Write-Host 'PASS player exit after commit before reply, offline receipt and retry'
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '3'
    $blocked = (Invoke-Query 'online' @('batch','apply','atomic','--plan-hash',$all.planHash)).batch.batch
    $rows = (Invoke-Query 'online' @('tracks','list')).data.items
    Assert-Fixture ($blocked.state -eq 'paused' -and $blocked.changed -eq 0 -and $blocked.next -eq 0 -and
        $rows[3].track.fields.year -eq '2001' -and $rows[4].track.fields.year -eq '') 'Atomic conflict wrote another item'
    $null = Invoke-Query 'online' @('batch','cancel','atomic','--version',"$($blocked.version)")
    $previewUndo = (Invoke-Query 'online' @('batch','undo-plan','winner','--commit-mode','atomic')).batch
    $null = Invoke-Query 'online' @('batch','undo','winner','--commit-mode','atomic','--plan-hash',$previewUndo.undoHash)
    $null = Invoke-Query 'online' @('batch','undo-plan','winner') 'already_undone'
    $rows = (Invoke-Query 'online' @('tracks','list')).data.items
    Assert-Fixture ($rows[3].track.fields.year -eq '') 'Atomic undo did not restore a numeric field'
    Write-Host 'PASS atomic conflict pause, cancel, numeric restoration, repeated undo blocked'

    # 撤回授权后旧计划不可继续，重新授权后仅能补偿已经提交的前缀。
    $inputRows = foreach ($index in 3,4) {
        $target = $rows[$index].track
        @{musicId=$target.musicId;taskId=$target.taskId;metadataRevision=$target.metadataRevision;
            evidence='fixture';fields=@{year='1998'}} | ConvertTo-Json -Compress
    }
    $inputRows | Set-Content $atomic -Encoding utf8
    $null = Invoke-Query 'online' @('batch','stage','--batch-id','prefix','--input',$atomic)
    $sealed = (Invoke-Query 'online' @('batch','seal','prefix','--chunk-size','1')).batch.batch
    $partial = (Invoke-Query 'online' @('batch','apply','prefix','--plan-hash',$sealed.planHash)).batch.batch
    Set-PlayerState 'write-ack' '3'
    $pending = @('batch','resume','prefix','--plan-hash',$sealed.planHash,'--version',"$($partial.version)")
    Set-PlayerState '1' '1'
    $null = Invoke-Query 'online' $pending 'access_denied'
    Set-PlayerState '3' '3'
    $null = Invoke-Query 'online' $pending 'grant_changed'
    $null = Invoke-Query 'online' @('batch','cancel','prefix','--version',"$($partial.version)")
    $previewUndo = (Invoke-Query 'online' @('batch','undo-plan','prefix')).batch
    $child = (Invoke-Query 'online' @('batch','undo','prefix','--plan-hash',$previewUndo.undoHash)).batch.batch
    $history = (Invoke-Query 'online' @('batch','show',$child.batchId)).batch.items
    Assert-Fixture ($child.changed -eq 1 -and $history.Count -eq 1 -and $history[0].ordinal -eq 0 -and
        $history[0].state -eq 'year=restored') 'Undo included uncommitted suffix'

    # 仅变更隔离包的合成音频，验证授权后查询到的物理身份参与封存和执行。
    $target = (Invoke-Query 'online' @('tracks','list')).data.items[4].track
    @{musicId=$target.musicId;taskId=$target.taskId;metadataRevision=$target.metadataRevision;
        evidence='fixture';fields=@{year='1999'}} | ConvertTo-Json -Compress | Set-Content $winner -Encoding utf8
    $null = Invoke-Query 'online' @('batch','stage','--batch-id','replaced','--input',$winner)
    $sealed = (Invoke-Query 'online' @('batch','seal','replaced')).batch.batch
    [IO.File]::AppendAllText("$local\track5.flac",'-changed')
    $blocked = (Invoke-Query 'online' @('batch','apply','replaced','--plan-hash',$sealed.planHash)).batch
    Assert-Fixture ($blocked.batch.state -eq 'paused' -and $blocked.batch.changed -eq 0 -and
        $blocked.items[0].state -eq 'target_changed') 'Stale file identity allowed'
    $null = Invoke-Query 'online' @('batch','stage','--batch-id','stale','--input',$winner) 'source_changed'
    Write-Host 'PASS player write acknowledgement, revocation, renewal, undo committed prefix only, stale media guard'
    Set-PlayerState 'seed-compact' '3'
    $compactPreview = (Invoke-Query 'online' @('library','compact','--dry-run')).compact
    Assert-Fixture ($compactPreview.dryRun -and $compactPreview.expiredBatches -ge 1 -and $compactPreview.orphanRows -eq 1 -and
        $compactPreview.orphanBreakdown.AutomaticLyrics -eq 1) 'Compact preview missed candidates or misclassified protected lyrics'
    $compactDone = (Invoke-Query 'online' @('library','compact','--archive-expired','--prune-orphans','--vacuum')).compact
    Assert-Fixture (-not $compactDone.dryRun -and $compactDone.archivedBatches -ge 1 -and $compactDone.prunedRows -eq 1 -and $compactDone.vacuumed) 'Online compact failed'
    Set-PlayerState 'check-compact' '3'
    Set-PlayerState 'stop' 'closed'
    $proc.Dispose()
    $proc = $null
    $offlineCompact = (Invoke-Query 'offline' @('library','compact','--vacuum')).compact
    Assert-Fixture (-not $offlineCompact.dryRun -and $offlineCompact.vacuumed) 'Offline compact vacuum failed'
    Remove-Item -LiteralPath $marker
    $proc = Start-FixtureProcess $player @()
    Wait-PlayerState '3'
    Write-Host 'PASS online and offline library compact (dry-run, archive-expired, safe orphan prune, protected lyrics, vacuum)'
    . "$PSScriptRoot\Mcp.ps1"
    $null = Invoke-Query 'online' @('request','status','apply1') 'access_denied'
    . "$PSScriptRoot\Edits.ps1"
    Set-PlayerState '0' '0'
    Set-PlayerState 'stop' 'closed'
    $null = Invoke-Query 'offline' $status 'access_denied'
    Write-Host 'PASS disabled, read-only, revocation, busy, ambiguity, cache and stable reopen'
}
finally {
    if ($null -ne $proc) {
        if (-not $proc.HasExited) {
            try { Set-PlayerState 'stop' 'closed' } catch { if (-not $proc.HasExited) { $proc.Kill() } }
        }
        $proc.Dispose()
    }
    if ($registered) {
        $installed = Get-AppxPackage -Name $name
        if ($installed -and $installed.Name -eq $name -and $installed.InstallLocation -eq "$root\install") {
            Remove-AppxPackage -Package $installed.PackageFullName
        }
        Assert-Fixture (-not (Get-AppxPackage -Name $name)) "Test package still registered $name"
    }
    if ($created -and (Resolve-Path -LiteralPath $testDocuments).Path -eq (Join-Path $documents $name) -and
        $name -match '^Sincerus\.LibraryTest\.[0-9a-f]{12}$' -and
        -not ((Get-Item -LiteralPath $testDocuments).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $testDocuments -Recurse -Force
    }
    $resolved = (Resolve-Path -LiteralPath $root).Path
    if ($resolved -eq (Join-Path (Resolve-Path -LiteralPath $ScratchRoot).Path $name) -and $name -match '^Sincerus\.LibraryTest\.[0-9a-f]{12}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
