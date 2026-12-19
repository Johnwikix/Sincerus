#requires -Version 7.0
param(
    [Parameter(Mandatory)] [string] $Fixture,
    [Parameter(Mandatory)] [string] $Publish,
    [Parameter(Mandatory)] [string] $Cli,
    [Parameter(Mandatory)] [int] $Generation
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$work = Join-Path $Fixture ('handoff-' + [Guid]::NewGuid().ToString('N'))
$preferred = [IO.Directory]::CreateDirectory((Join-Path $work 'preferred')).FullName
$local = [IO.Directory]::CreateDirectory((Join-Path $work 'fallback')).FullName
$active = Join-Path $preferred 'MusicDatabase.song-v1.db'
$gate = Join-Path $local 'LibraryAutomation/player.gate'
$dotnet = (Get-Command dotnet -CommandType Application -TotalCount 1).Source
Copy-Item -LiteralPath (Join-Path $Fixture 'preferred/MusicDatabase.song-v1.db') -Destination $active

function Start-ProbeProcess([string] $file, [string[]] $arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($file)
    $start.WorkingDirectory = $work
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    [Diagnostics.Process]::Start($start)
}

function Stop-ProbeProcess([Diagnostics.Process] $child) {
    if (-not $child) { return }
    try {
        if (-not $child.HasExited) { $child.Kill() }
        if (-not $child.WaitForExit(10000)) { throw "Test process did not exit: $($child.Id)" }
    }
    finally { $child.Dispose() }
}

function Wait-ProbeSignal([Diagnostics.Process] $child, [string] $signal) {
    do {
        $line = $child.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(15)).GetAwaiter().GetResult()
        if ($null -eq $line) { throw "Probe exited before $signal" }
    } until ($line -eq $signal)
}

function Assert-Offline([int] $expected, [string] $code, [string] $source = 'unresolved') {
    $json = & $Cli library probe
    $exit = $LASTEXITCODE
    $result = $json | ConvertFrom-Json
    if ($exit -ne $expected -or $result.code -ne $code) { throw "Unexpected probe $exit $json, expected $code" }
    if ($exit -eq 0 -and ($result.schema -ne $Generation -or $result.source -ne $source)) {
        throw "Unexpected AOT row mapping $json"
    }
}

function Wait-PlayerGate {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.ElapsedMilliseconds -lt 4000) {
        try { [IO.File]::Open($gate, 'Open', 'ReadWrite', 'None').Dispose() }
        catch [IO.IOException] {
            if (($_.Exception.HResult -band 0xffff) -eq 32) { return }
            throw
        }
        Start-Sleep -Milliseconds 20
    }
    throw 'Player failed to obtain priority over the next CLI.'
}

$reader = $null
$player = $null
$playerArgs = @('exec', '--runtimeconfig', (Join-Path $Publish 'Sincerus.runtimeconfig.json'),
    '--depsfile', (Join-Path $Publish 'Sincerus.deps.json'), (Join-Path $Publish 'PublishedLibraryMigration.dll'),
    $work, "$Generation", '--player')
Push-Location -LiteralPath $work
try {
    $peStream = [IO.File]::OpenRead($Cli)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($peStream)
        try { if ($pe.HasMetadata -or $pe.PEHeaders.CoffHeader.Machine -ne 'Amd64') { throw 'Expected a native x64 CLI.' } }
        finally { $pe.Dispose() }
    }
    finally { $peStream.Dispose() }
    $hash = (Get-FileHash -LiteralPath $active).Hash
    Assert-Offline 0 'ok'
    if ((Get-FileHash -LiteralPath $active).Hash -ne $hash) { throw 'Probe changed the database.' }
    $other = Join-Path $local 'MusicDatabase.song-v1.db'
    Copy-Item -LiteralPath $active -Destination $other
    Assert-Offline 6 'ambiguous_library'
    [IO.File]::Move($other, "$other.saved")
    Write-Host 'PASS NativeAOT x64, read-only published fixture and ambiguous candidates'

    foreach ($case in 'clean-wal', 'shared', 'automatic', 'version', 'newer', 'incomplete') {
        Push-Location -LiteralPath (Join-Path $Fixture $case)
        try {
            $path = Join-Path (Get-Location) 'preferred/MusicDatabase.song-v1.db'
            $before = (Get-FileHash -LiteralPath $path).Hash
            switch ($case) {
                'clean-wal' {
                    Assert-Offline 0 'ok'
                    Assert-Offline 0 'ok'
                    if ([IO.File]::Exists("$path-shm") -or [IO.File]::Exists("$path-wal")) { throw 'Probe created WAL sidecars.' }
                }
                'newer' { Assert-Offline 6 'client_outdated' }
                'incomplete' { Assert-Offline 6 'migration_incomplete' }
                default { Assert-Offline 0 'ok' $case }
            }
            if ((Get-FileHash -LiteralPath $path).Hash -ne $before) { throw "Changed $case fixture" }
        }
        finally { Pop-Location }
    }
    [IO.File]::Move($active, $other)
    Assert-Offline 0 'ok'
    [IO.File]::Move($other, "$other.fallback")
    Assert-Offline 6 'library_missing'
    [IO.File]::WriteAllText("$active-wal", 'fixture')
    Assert-Offline 6 'recovery_required'
    [IO.File]::Move("$active-wal", "$active-wal.saved")
    Copy-Item -LiteralPath (Join-Path $Fixture 'preferred/MusicDatabase.db') -Destination $active
    Assert-Offline 6 'upgrade_required'
    [IO.File]::Move($active, "$active.old")
    [IO.File]::Move("$other.fallback", $active)
    Write-Host 'PASS source selection, fallback, missing, orphan WAL, older, newer and incomplete databases'

    $reader = Start-ProbeProcess $Cli @('library', 'probe', '--hold')
    Wait-ProbeSignal $reader 'OFFLINE_HELD'
    Assert-Offline 4 'owner_busy'
    $player = Start-ProbeProcess $dotnet $playerArgs
    Wait-PlayerGate
    Assert-Offline 4 'owner_busy'
    $reader.StandardInput.WriteLine('release')
    if (-not $reader.WaitForExit(5000) -or $reader.ExitCode -ne 0) { throw 'Offline release failed.' }
    Wait-ProbeSignal $player 'PLAYER_READY'
    Assert-Offline 4 'owner_busy'
    [IO.File]::WriteAllText((Join-Path $work 'close'), '')
    Wait-ProbeSignal $player 'PLAYER_CLOSED'
    # The process is deliberately still alive: release must be due to CloseAsync, not OS cleanup.
    Assert-Offline 0 'ok'
    if ($player.HasExited) { throw 'Player unexpectedly terminated before the handoff.' }
    [IO.File]::WriteAllText((Join-Path $work 'exit'), '')
    if (-not $player.WaitForExit(5000) -or $player.ExitCode -ne 0) { throw 'Player exit failed.' }
    Write-Host 'PASS offline block -> pending player -> open player -> closed player -> offline'
    $player.Dispose()
    $player = $null
    $reader.Dispose()
    $reader = $null
    [IO.File]::Move((Join-Path $work 'close'), (Join-Path $work 'closed'))
    $player = Start-ProbeProcess $dotnet $playerArgs
    Wait-ProbeSignal $player 'PLAYER_READY'
    Assert-Offline 4 'owner_busy'
    Stop-ProbeProcess $player
    $player = $null
    Assert-Offline 0 'ok'
    $reader = Start-ProbeProcess $Cli @('library', 'probe', '--hold')
    Wait-ProbeSignal $reader 'OFFLINE_HELD'
    Stop-ProbeProcess $reader
    $reader = $null
    Assert-Offline 0 'ok'
    Write-Host 'PASS forced player and CLI exit release handles without deleting stale lock files'
}
finally {
    try { Stop-ProbeProcess $reader }
    finally {
        try { Stop-ProbeProcess $player }
        finally { Pop-Location }
    }
}
