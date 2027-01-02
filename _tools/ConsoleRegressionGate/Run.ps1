#requires -Version 7.0
[CmdletBinding()]
param(
    [string] $ScratchRoot,
    [string[]] $Project
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
# All suites use local fixtures. Streaming playback with a real device is a separate, explicit --play run.
$suites = [ordered]@{
    PlaybackNavigationRegression = @()
    PlaybackSwitchRegression = @('--test-cue-playback')
    AudioRecoveryRegression = @()
    LifecycleRegression = @()
    SharedStateRegression = @()
    RemotePlaybackRegression = @()
    SourcePluginRegression = @('--repo-root', $repo)
    LyricsJsonRegression = @()
    LyricsUnificationRegression = @()
    StreamingRegression = @('--check-playback-status')
}
if (!$Project) { $Project = @($suites.Keys) }
foreach ($name in $Project) {
    if (!$suites.Contains($name)) { throw "Unknown console regression project $name" }
}
if (!$ScratchRoot) { $ScratchRoot = Join-Path $repo 'artifacts' }
$parent = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($ScratchRoot, (Get-Location).ProviderPath)).FullName
$scratch = [IO.Directory]::CreateDirectory((Join-Path $parent ('cr-' + [guid]::NewGuid().ToString('N').Substring(0, 12)))).FullName
$build = Join-Path $scratch 'build'
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
$previousNuGetScratch = $env:NUGET_SCRATCH
$failed = @()
$skipped = 0
try {
    $env:NUGET_SCRATCH = Join-Path $scratch 'nuget-scratch'
    foreach ($name in $Project) {
        $projectFile = Join-Path $repo "_tools/$name/$name.csproj"
        $parameters = $suites[$name]
        $work = [IO.Directory]::CreateDirectory((Join-Path $scratch $name)).FullName
        $env:TEMP = [IO.Directory]::CreateDirectory((Join-Path $work 'temp')).FullName
        $env:TMP = $env:TEMP
        Push-Location -LiteralPath $work
        try {
            Write-Host "Build $name"
            & dotnet build $projectFile -c Release -p:Platform=x64 --artifacts-path $build -m:1 -nr:false `
                -p:UseSharedCompilation=false -p:NuGetAudit=false -v:minimal -clp:ErrorsOnly
            if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }

            Write-Host "Run $name $parameters"
            $passed = $false
            $unexpectedSkip = $false
            & dotnet run --project $projectFile -c Release -p:Platform=x64 --artifacts-path $build `
                --no-build --no-restore -- @parameters | ForEach-Object {
                    Write-Host $_
                    if ($_ -match '^PASS(?:\s|:)|^ALL SOURCE PLUGIN REGRESSION CHECKS PASSED') { $passed = $true }
                    if ($_ -match '^SKIP(?:\s|:)') {
                        $skipped++
                        if ($name -ne 'LyricsUnificationRegression' -or $_ -notmatch '^SKIP optional external TTML sample ') {
                            $unexpectedSkip = $true
                        }
                    }
                }
            if ($LASTEXITCODE -ne 0) { throw "Run failed with exit code $LASTEXITCODE" }
            if (!$passed) { throw 'Missing success marker' }
            if ($unexpectedSkip) { throw 'A required case was skipped' }
            Write-Host "PASS $name"
        }
        catch {
            $failed += $name
            Write-Warning "FAIL $name - $($_.Exception.Message)"
        }
        finally { Pop-Location }
    }
    Write-Host "Ran $($Project.Count) suites, $($failed.Count) failures, $skipped skipped cases."
    if ($skipped) { Write-Warning "Review the $skipped SKIP lines above for missing samples." }
    if ($failed) { throw "Console regressions failed in $($failed -join ', ')" }
}
finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
    $env:NUGET_SCRATCH = $previousNuGetScratch
    $actual = Get-Item -LiteralPath $scratch -Force
    if ($actual.FullName -ne $scratch -or $actual.Parent.FullName -ne $parent -or
        $actual.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to clean unexpected scratch directory $scratch"
    }
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
