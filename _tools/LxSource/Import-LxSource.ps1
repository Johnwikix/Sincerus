#requires -Version 7.0
[CmdletBinding(DefaultParameterSetName='Public')]
param(
    [Parameter(Mandatory)][string] $ScriptPath,
    [Parameter(Mandatory)][string] $OutputRoot,
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9][a-z0-9-]{0,31}$')][string] $Name,
    [Parameter(Mandatory,ParameterSetName='Public')][ValidateCount(1,32)][string[]] $AllowedHost,
    [Parameter(Mandatory,ParameterSetName='OwnServer')][switch] $UseOwnServer,
    [string] $Catalog,
    [switch] $Reviewed
)

$ErrorActionPreference = 'Stop'
if (-not $Reviewed) { throw 'Review the source code and intended destinations before using -Reviewed. No script was executed.' }
$utf8 = [Text.UTF8Encoding]::new($false, $true)
function Read-BoundedText([string] $Path) {
    $item = Get-Item -LiteralPath $Path -ErrorAction Stop
    if ($item -isnot [IO.FileInfo] -or $item.Length -gt 512KB -or $item.Length -eq 0) {
        throw "Expected a non-empty file up to 512 KiB: $Path"
    }
    return [IO.File]::ReadAllText($item.FullName, $utf8).ReplaceLineEndings([Environment]::NewLine)
}
$raw = Read-BoundedText $ScriptPath
if ($raw -notmatch 'EVENT_NAMES') {
    throw 'No recognizable LX event API. Use a script that registers inited and musicUrl.'
}
if ($raw -match '\b(?:eval\s*\(|new\s+Function\s*\()') {
    throw 'Dynamic JavaScript compilation is not supported.'
}
if ($PSCmdlet.ParameterSetName -eq 'OwnServer' -and !$UseOwnServer) { throw 'Select an explicit permission scope.' }
$hosts = @()
foreach ($domain in $AllowedHost) {
    if ($domain.Length -gt 253 -or $domain -notmatch '^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)+$') {
        throw 'Use exact ASCII host names. Schemes, ports, paths and wildcards are not accepted.'
    }
    $hosts += $domain.ToLowerInvariant()
}

$items = [Collections.Generic.List[object]]::new()
if ($Catalog) {
    $rows = ConvertFrom-Json -InputObject (Read-BoundedText $Catalog) -AsHashtable -NoEnumerate -Depth 8
    if ($rows -isnot [array] -or $rows.Count -lt 1 -or $rows.Count -gt 2000) { throw 'Expected a JSON array of 1–2000 tracks.' }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($row in $rows) {
        if ($row.source -cnotin @('kw','kg','tx','wy','mg') -or $row.id -isnot [string] -or
            $row.id -cnotmatch '^[A-Za-z0-9_-]{1,128}$' -or !$seen.Add($row.source + ':' + $row.id) -or
            $row.title -isnot [string] -or [string]::IsNullOrWhiteSpace($row.title)) {
            throw 'Each track needs a supported source, unique string ID and title.'
        }
        $items.Add([ordered]@{source=$row.source; id=$row.id; title=$row.title; artist=[string]$row.artist; album=[string]$row.album})
    }
}

# Keep the original code inside a function. Importing the module does not call it.
$wrapped = @"
export function register(globalThis, window, global, setTimeout, clearTimeout, console, btoa, atob) {
$raw
}
"@
$metadata = 'export const tracks = ' + (ConvertTo-Json -InputObject $items.ToArray() -Depth 4 -Compress) + ';'
$adapter = Read-BoundedText (Join-Path $PSScriptRoot 'adapter.js')

$canonical = $wrapped + [char]0 + $adapter + [char]0 + $metadata
$digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($utf8.GetBytes($canonical))).ToLowerInvariant()
$id = 'lx.' + $Name.ToLowerInvariant() + '.' + $digest.Substring(0,20)
$manifest = [ordered]@{
    schemaVersion=3; minHostVersion='1.5.0'; id=$id; version='1.0.0'; name=@{default="LX · $Name"}
    entry='adapter.js'; catalogMode=$(if ($Catalog) {'ondemand'} else {'resolver'})
    permissions=@{usesUserBaseUri=[bool]$UseOwnServer; allowPrivateNetwork=[bool]$UseOwnServer; hosts=$hosts}
    capabilities=@{onDemand=@{searchTracks=[bool]$Catalog; urlResolver=!$Catalog}}
}
if ($UseOwnServer) {
    $manifest.configFields = @(@{key='baseUri'; type='url'; required=$true; label=@{default='Server URL'; 'zh-CN'='自有服务地址'}})
}

$root = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot))
$directory = Join-Path $root.FullName $id
if (Test-Path -LiteralPath $directory) { throw "Output already exists: $directory" }
# Stage in an ignored, unique directory on the same volume. Never overwrite an old package.
$stage = Join-Path $root.FullName ('.lx-import-' + [guid]::NewGuid().ToString('N'))
$target = [IO.Directory]::CreateDirectory((Join-Path $stage $id))
try {
    $files = @{
        'reviewed.js' = $wrapped
        'tracks.js' = $metadata
        'adapter.js' = $adapter
        'manifest.json' = (ConvertTo-Json -InputObject $manifest -Depth 8)
    }
    foreach ($entry in $files.GetEnumerator()) {
        $text = $entry.Value.ReplaceLineEndings("`r`n")
        if ($utf8.GetByteCount($text) -gt 512KB) { throw 'Generated module exceeds the host limit of 512 KiB.' }
        [IO.File]::WriteAllText((Join-Path $target.FullName $entry.Key), $text, $utf8)
    }
    Write-Warning 'Static conversion only. Test the connection in the app to validate LX initialization.'
    [IO.Directory]::Move($target.FullName, $directory)
    $directory
} finally {
    # Remove only files created by this invocation.
    if (Test-Path -LiteralPath $target.FullName) {
        foreach ($file in @('reviewed.js','tracks.js','adapter.js','manifest.json')) {
            [IO.File]::Delete((Join-Path $target.FullName $file))
        }
        [IO.Directory]::Delete($target.FullName)
    }
    [IO.Directory]::Delete($stage)
}
