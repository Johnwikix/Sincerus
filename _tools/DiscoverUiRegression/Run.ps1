#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Published,
    [Parameter(Mandatory)] [string] $ScratchRoot,
    [Parameter(Mandatory)] [string] $Evidence,
    [string[]] $RestoreArguments = @(),
    [ValidateSet('Internal','OptIn')]
    [string] $Phase = 'Internal'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

# Internal Publish gate step. Its parent owns and cleans ScratchRoot, including failed builds.
$pub = (Resolve-Path -LiteralPath $Published).ProviderPath
$scratch = Join-Path (Resolve-Path -LiteralPath $ScratchRoot).ProviderPath 'discover-ui'
$out = [IO.Path]::GetFullPath($Evidence, (Get-Location).ProviderPath)
foreach ($path in $scratch, $out) {
    if (Test-Path -LiteralPath $path) { throw "Expected a new directory, got $path." }
    [void](New-Item -ItemType Directory -Path $path)
}
$runtime = [IO.Directory]::CreateDirectory((Join-Path $scratch 'app')).FullName
$project = [IO.Directory]::CreateDirectory((Join-Path $scratch 'project')).FullName
$checks = 'Sincerus.dll', 'resources.pri'
# WinUI embeds XBF files in resources.pri. Compare its payload byte-for-byte to this build.
$reference = Join-Path (Split-Path -Parent $pub) 'build/bin/WinUIMusicPlayer/release_win-x64'
$viewHashes = & (Join-Path $PSScriptRoot 'PublishedViews.ps1') -Published $pub
foreach ($file in $checks) {
    if (-not (Test-Path -LiteralPath (Join-Path $pub $file) -PathType Leaf)) { throw "Missing published $file." }
}

# Compile against this build's pre-link metadata (the linked image references private runtime types).
# Sincerus.dll is not copied from this reference directory. Only the published binary is loaded.
Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object Extension -In '.csproj', '.cs' |
    Copy-Item -Destination $project
$buildArgs = @('build', "$project/DiscoverUiRegression.csproj", '-c', 'Release', '-p:Platform=x64',
    "-p:Pub=$reference", '-m:1', '-nr:false', '-p:UseSharedCompilation=false', '-v:minimal')
& dotnet @buildArgs @RestoreArguments
if ($LASTEXITCODE -ne 0) { throw "Discover UI test host build failed ($LASTEXITCODE)." }
$stage = Join-Path $project 'bin/x64/Release/net11.0-windows10.0.26100.0/win-x64'

# The unpackaged harness uses its own full WinAppSDK projection and shared .NET runtime.
# Load application resources and other private dependencies only from this gate's published output.
$shared = Get-ChildItem "$env:ProgramFiles/dotnet/shared/Microsoft.NETCore.App" -Directory -Filter '11.*' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
foreach ($file in Get-ChildItem -LiteralPath $pub -File) {
    if ($file.Extension -notin '.pri', '.xbf', '.dll') { continue }
    if ($file.Name -match '^(mscor|netstandard|coreclr|clrjit|hostfxr|hostpolicy)') { continue }
    if ($file.Name -like 'System.*' -and (Test-Path -LiteralPath (Join-Path $shared.FullName $file.Name))) { continue }
    Copy-Item -LiteralPath $file.FullName -Destination $runtime
}
foreach ($name in 'Assets','View','Style','Themes','Controls','Resources','Strings','AnimatedWin2dControls','Behaviors') {
    $directory = Join-Path $pub $name
    if (Test-Path -LiteralPath $directory) { Copy-Item -LiteralPath $directory -Destination $runtime -Recurse }
}
foreach ($file in Get-ChildItem -LiteralPath $stage) {
    if ($file.Name -eq 'Sincerus.dll') { continue }
    if ($file.Extension -ne '.dll' -and (Test-Path -LiteralPath (Join-Path $runtime $file.Name))) { continue }
    Copy-Item -LiteralPath $file.FullName -Destination $runtime -Recurse -Force
}
$hashes = foreach ($file in $checks) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $pub $file)).Hash
    if ((Get-FileHash -LiteralPath (Join-Path $runtime $file)).Hash -ne $hash) { throw "Stale $file" }
    "$hash  $file"
}
$hashes += $viewHashes
$hashes | Set-Content -LiteralPath "$out/SHA256.txt"

$chain = [guid]::NewGuid().ToString('N')
function Invoke-WindowCheck([string] $directory, [string] $mode) {
    $oldChain = $env:DISCOVER_UI_CHAIN
    $oldPhase = $env:DISCOVER_UI_PHASE
    $oldBlock = $env:SINCERUS_DISABLE_MUSIC_ACTION_WRITES
    Write-Host "Run Discover UI regression. Evidence $directory"
    $previous = $env:DISCOVER_UI_EVIDENCE
    $previousMode = $env:DISCOVER_UI_SCENARIO
    $process = $null
    try {
        $env:DISCOVER_UI_EVIDENCE = $directory
        $env:DISCOVER_UI_SCENARIO = $mode
        $env:DISCOVER_UI_PHASE = $Phase
        $env:DISCOVER_UI_CHAIN = $chain
        $env:SINCERUS_DISABLE_MUSIC_ACTION_WRITES = if ($mode -eq 'matrix-restore-blocked') { '1' } else { $null }
        $process = Start-Process -FilePath "$runtime/DiscoverUiRegression.exe" -WorkingDirectory $runtime -WindowStyle Hidden -PassThru
        if (-not $process.WaitForExit(180000)) { throw 'Discover UI regression timed out.' }
        $log = Get-Content -LiteralPath "$directory/run.log"
        $log | ForEach-Object { Write-Host $_ }
        if ($process.ExitCode -ne 0 -or $log -notcontains 'PASS DiscoverUiRegression') {
            throw "Discover UI regression failed ($($process.ExitCode)). See $directory/run.log"
        }
    }
    finally {
        $env:DISCOVER_UI_EVIDENCE = $previous
        $env:DISCOVER_UI_SCENARIO = $previousMode
        $env:DISCOVER_UI_PHASE = $oldPhase
        $env:DISCOVER_UI_CHAIN = $oldChain
        $env:SINCERUS_DISABLE_MUSIC_ACTION_WRITES = $oldBlock
        if ($null -ne $process) {
            try {
                if (-not $process.HasExited) {
                    $process.Kill($true)
                    $process.WaitForExit()
                }
            }
            finally {
                $process.Dispose()
            }
        }
    }
}

# The production MainPage contributes its own subscriptions. Isolate it from the lifetime samples.
if ($Phase -eq 'Internal') {
    $cost = [IO.Directory]::CreateDirectory((Join-Path $out 'cost')).FullName
    Invoke-WindowCheck $cost 'matrix-cost'
    foreach ($startup in 'setup','blocked','removed','v2','recovery') {
        $directory = [IO.Directory]::CreateDirectory((Join-Path $out "restart-$startup")).FullName
        Invoke-WindowCheck $directory "matrix-restore-$startup"
    }
}
Invoke-WindowCheck $out 'library'
$mainWindow = [IO.Directory]::CreateDirectory((Join-Path $out 'main-window')).FullName
Invoke-WindowCheck $mainWindow 'shell'
$routes = [IO.Directory]::CreateDirectory((Join-Path $out 'routes')).FullName
Invoke-WindowCheck $routes 'routes'
$layout = [IO.Directory]::CreateDirectory((Join-Path $out 'layout')).FullName
Invoke-WindowCheck $layout 'layout'
foreach ($variant in 'legacy', 'aggregate', 'flat', 'active', 'bad', 'no-ui', 'off', 'search-only', 'lazy') {
    $directory = [IO.Directory]::CreateDirectory((Join-Path $out $variant)).FullName
    Invoke-WindowCheck $directory "matrix-$variant"
}
