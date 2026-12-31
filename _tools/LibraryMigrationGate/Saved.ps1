# 仅在 Msix.ps1 的临时包、隔离文档目录与随机执行别名中运行。
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }
$settingDir = "$testDocuments\OriginalSoundPlayer\Settings"
$file = "$settingDir\Settings.json"
$audio = "$settingDir\AudioSettings.json"
$plugins = "$testDocuments\OriginalSoundPlayer\Plugins\Shaders"
$ignoredShaders = "$testDocuments\OriginalSoundPlayer\ShaderBackgrounds"
$readSaved = @('settings','get','--keys','general.defaultEntry,general.defaultPlayList,general.language,audio.latency,dsp.enabled','--view','saved')
$check = @('shaders','diagnostics','--static')
function Assert-ShaderPrivacy($data) {
    $raw = ConvertTo-Json $data -Compress -Depth 12
    Assert-Fixture ($raw -notmatch 'private-error|[a-z]:|rootDirectory' -and
        $data.shader.errorMessage -eq 'ManifestInvalid' -and $data.shaders[0].errorMessage -eq 'ManifestInvalid' -and
        $data.diagnostics[0].errorMessage -eq 'ManifestInvalid' -and
        $data.diagnostics[1].errorMessage -eq 'StartupQuarantined') 'Shader diagnostics exposed a private path'
}
Set-PlayerState '1' '1'
Assert-ShaderPrivacy (Invoke-Query 'online' @('shaders','list')).shaders
Assert-ShaderPrivacy (Invoke-Query 'online' @('shaders','get','test.error')).shaders
Assert-ShaderPrivacy (Invoke-Query 'online' @('shaders','diagnostics')).shaders
$missing = (Invoke-Query 'online' $readSaved).settings
Assert-Fixture ($missing.items[0].unavailableReason -eq 'not_saved' -and !(Test-Path -LiteralPath $settingDir)) 'Read created settings'
$null = Invoke-Query 'online' $check
Assert-Fixture (!(Test-Path -LiteralPath $plugins) -and !(Test-Path -LiteralPath $ignoredShaders)) 'Static diagnostics created a plugin directory'
Set-PlayerState '2' '2'
$raw = Invoke-Query 'online' @('shaders','diagnostics')
Assert-Fixture ($raw.shaders.diagnostics[0].errorMessage -match 'private-error') 'Fixture lacks a path-bearing error'
$mcp = Start-FixtureProcess $cli @('mcp','--access','read')
try {
    $null = Initialize-McpSession
    Assert-ShaderPrivacy (Invoke-McpTool 'shaders_list').shaders
    Assert-ShaderPrivacy (Invoke-McpTool 'shaders_get' @{shaderId='test.error'}).shaders
    Assert-ShaderPrivacy (Invoke-McpTool 'shaders_diagnostics').shaders
} finally { Stop-McpSession }
Set-PlayerState 'seed-settings' '2'
$defaults = [IO.File]::ReadAllText($file) | ConvertFrom-Json -AsHashtable -Depth 64
$defaults.Future = @{raw='private-value'; list=@(1,2)}
$defaults.BackgroundShaderId='test.example'
$defaults.BackgroundShaderParams=@{'test.example'=@{speed=0.75}}
[IO.File]::WriteAllText($file,($defaults | ConvertTo-Json -Depth 64))
[IO.File]::WriteAllText($audio,'{"SchemaVersion":1,"Revision":2,"Preferences":{"Latency":450,"Dsp":{"IsEnabled":false}}}')
$shaderManifest = '{"schemaVersion":1,"version":"1.0","minHostVersion":"1.0.0","id":"test.example","name":{"default":"Example","zh-CN":"样例"},"entry":"shader.hlsl","parameters":[{"key":"speed","type":"slider","min":0,"max":1,"default":0.5,"step":0.01}]}'
$null = [IO.Directory]::CreateDirectory("$ignoredShaders\Old")
[IO.File]::WriteAllText("$ignoredShaders\Old\manifest.json",$shaderManifest.Replace('shader.hlsl','missing.hlsl'))
[IO.File]::WriteAllText("$ignoredShaders\Old\shader.hlsl",'deliberately not a shader')
$oldOnly = (Invoke-Query 'online' $check).shaders
Assert-Fixture ($oldOnly.diagnostics.Count -eq 0 -and !(Test-Path -LiteralPath $plugins) -and
    !(Test-Path -LiteralPath "$ignoredShaders\.state")) 'Static inspection reported or migrated an old invalid shader'
[IO.File]::WriteAllText("$ignoredShaders\Old\manifest.json",$shaderManifest)
foreach ($leaf in 'Valid','Invalid') { $null = [IO.Directory]::CreateDirectory("$plugins\$leaf") }
[IO.File]::WriteAllText("$plugins\Valid\manifest.json",$shaderManifest)
[IO.File]::WriteAllText("$plugins\Valid\shader.hlsl",'deliberately not a shader')
[IO.File]::WriteAllText("$plugins\Invalid\manifest.json",$shaderManifest.Replace('test.example','test.invalid').Replace('shader.hlsl','../secret.hlsl'))
$online = (Invoke-Query 'online' $readSaved).settings
Assert-Fixture ($online.view -eq 'saved' -and $online.items[0].value -eq 'Home' -and $online.items[0].offlineWrite -and
    $online.items[2].unavailableReason -eq 'live_only' -and $online.items[3].value -eq 450 -and $online.items[4].value -eq $false) 'Saved settings mismatch'
$static = (Invoke-Query 'online' $check).shaders
Assert-Fixture ($static.runtimeStatus -eq 'unknown' -and $static.diagnostics.Count -eq 1 -and
    $static.diagnostics[0].status -eq 'ManifestInvalid') "Bad diagnostics $($static | ConvertTo-Json -Depth 8)"
Set-PlayerState 'stop' 'closed'
$proc.Dispose()
$proc=$null

$baseline = (Get-FileHash -LiteralPath $file).Hash
$offline = (Invoke-Query 'offline' $readSaved).settings
Assert-Fixture (($online | ConvertTo-Json -Depth 15) -ceq ($offline | ConvertTo-Json -Depth 15)) 'Different online and offline saved values'
$all = (Invoke-Query 'offline' @('settings','list')).settings
Assert-Fixture ($all.items.Count -eq 142 -and ($all.items | Where-Object offlineWrite).Count -eq 2 -and
    ($all | ConvertTo-Json -Depth 8) -notmatch 'private-value') 'Settings enumeration escaped the whitelist'
$null = Invoke-Query 'offline' @('settings','get','general.secret') 'unknown_setting'
$null = Invoke-Query 'offline' @('settings','get','general.defaultEntry','--view','live') 'online_required'
$null = Invoke-Query 'offline' @('shaders','diagnostics') 'online_required'
$null = Invoke-Query 'offline' @('shaders','select','test.example') 'online_required'
$list = (Invoke-Query 'offline' @('shaders','list')).shaders
Assert-Fixture ($list.shaders.Count -eq 7 -and $list.activeShaderId -eq 'test.example' -and
    $list.runtimeStatus -eq 'unknown' -and $list.shaders.status -notcontains 'Ready') 'Saved shader list claimed runtime status'
$plugin = (Invoke-Query 'offline' @('shaders','get','test.example')).shaders.shader
Assert-Fixture ($plugin.status -eq 'ManifestValid' -and $plugin.folderName -eq 'Valid' -and $plugin.parameters[0].currentValue -eq 0.75 -and
    !(Test-Path -LiteralPath "$plugins\.state")) 'Static inspector wrote state, compiled or lost saved params'
$null = [IO.Directory]::CreateDirectory("$ignoredShaders\.state")
$oldQuarantine = "$ignoredShaders\.state\quarantine.json"
[IO.File]::WriteAllText($oldQuarantine,(@{entries=@(@{pluginId='test.example';contentHash=$plugin.contentHash;reason=$file})} | ConvertTo-Json -Depth 8))
$oldHash = (Get-FileHash -LiteralPath $oldQuarantine).Hash
$current = (Invoke-Query 'offline' @('shaders','get','test.example')).shaders.shader
Assert-Fixture ($current.status -eq 'ManifestValid' -and $current.folderName -eq 'Valid' -and
    !(Test-Path -LiteralPath "$plugins\.state")) 'Old shader quarantine affected or migrated into Plugins/Shaders'
$null = [IO.Directory]::CreateDirectory("$plugins\.state")
[IO.File]::WriteAllText("$plugins\.state\quarantine.json",(@{entries=@(@{pluginId='test.example';contentHash=$plugin.contentHash;reason=$file})} | ConvertTo-Json -Depth 8))
$diagnostics = (Invoke-Query 'offline' $check).shaders
Assert-Fixture ($diagnostics.diagnostics.status -contains 'Quarantined' -and
    ($diagnostics | ConvertTo-Json -Depth 8) -notmatch 'Settings.json') 'Incorrect quarantine result'
[IO.File]::WriteAllText("$plugins\Valid\manifest.json",$shaderManifest.Replace('shader.hlsl','missing.hlsl'))
$broken = (Invoke-Query 'offline' @('shaders','get','test.example')).shaders.shader
Assert-Fixture ($broken.status -eq 'ManifestInvalid' -and $broken.folderName -eq 'Valid') 'A broken shader fell back to the old directory'
[IO.Directory]::Move("$plugins\Valid","$testDocuments\removed-shader")
$null = Invoke-Query 'offline' @('shaders','get','test.example') 'not_found'
$remaining = (Invoke-Query 'offline' @('shaders','list')).shaders
Assert-Fixture ($remaining.shaders.id -notcontains 'test.example' -and (Test-Path -LiteralPath "$ignoredShaders\Old\manifest.json") -and
    (Get-FileHash -LiteralPath $oldQuarantine).Hash -eq $oldHash) 'Static shader inspection used or changed the old installation'
$null = Invoke-Query 'offline' @('settings','set','general.defaultEntry','invalid') 'invalid_arguments'
$null = Invoke-Query 'offline' @('settings','set','general.defaultEntry','Stats','--dry-run')
$blocked = Invoke-Query 'offline' @('settings','reset','--category','general') 'online_required'
Assert-Fixture ($blocked.settings.blockingKeys -contains 'general.language' -and
    $blocked.settings.blockingKeys -notcontains 'general.defaultEntry') 'Incorrect blocking keys'
$mcp = Start-FixtureProcess $cli @('mcp','--access','write')
try {
    Assert-McpCatalog (Initialize-McpSession) 'write'
    $null = Invoke-McpTool 'shaders_diagnostics' @{static=$true}
    $null = Invoke-McpTool 'settings_set' @{values=@{'general.defaultEntry'='Stats';'audio.latency'=500}} 'online_required'
    $null = Invoke-McpTool 'settings_get' @{keys=@('general.language');view='saved'}
    Assert-Fixture ((Get-FileHash -LiteralPath $file).Hash -eq $baseline) 'Settings changed on read, rejection or preview'
    $changed = Invoke-McpTool 'settings_set' @{values=@{'general.defaultEntry'='Stats';'general.defaultPlayList'='album'}}
    Assert-Fixture ($changed.settings.persisted -and $changed.settings.effectiveAt -eq 'next_start' -and
        $changed.revision -ceq (Get-FileHash -LiteralPath $file).Hash) 'Wrong mutation receipt'
} finally { Stop-McpSession }
$updated = [IO.File]::ReadAllText($file)
Assert-Fixture (($updated | ConvertFrom-Json).Future.raw -eq 'private-value') 'Dropped unknown field'
$null = Invoke-Query 'offline' @('settings','reset','--keys','general.defaultEntry,general.defaultPlayList')
Assert-Fixture (([IO.File]::ReadAllText($file) | ConvertFrom-Json).DefualtEntry -eq 'Home') 'Reset did not persist'
[IO.File]::WriteAllText($file,'{"DefualtEntry":"MusicBrowse","DefualtPlayList":"folder"}')
$null = Invoke-Query 'offline' @('settings','set','general.defaultPlayList','artist')
Assert-Fixture (([IO.File]::ReadAllText($file) | ConvertFrom-Json).DefualtEntry -eq 'Folders') 'Lost legacy folders entry'
foreach ($corrupt in '{','{"DefualtEntry":false}','{"DefualtEntry":"Home","DefualtEntry":"Stats"}') {
    [IO.File]::WriteAllText($file,$corrupt)
    $null = Invoke-Query 'offline' @('settings','reset','general.defaultEntry') 'invalid_data'
    Assert-Fixture ([IO.File]::ReadAllText($file) -ceq $corrupt) 'Overwrote corrupt settings'
}
[IO.File]::WriteAllText($file,$updated)
[IO.File]::WriteAllText($audio,'{"SchemaVersion":99}')
$future = (Invoke-Query 'offline' $readSaved).settings
Assert-Fixture ($future.items[3].unavailableReason -eq 'unsupported_version' -and $future.items[0].value -eq 'Stats') 'Future audio schema handling'
Remove-Item -LiteralPath $marker
$proc = Start-FixtureProcess $player @()
Wait-PlayerState '2'
Set-PlayerState 'check-settings' '2'
$after = (Invoke-Query 'online' $readSaved).settings
Assert-Fixture ($after.items[0].value -eq 'Stats' -and $after.items[1].value -eq 'album') 'Saved values after restart'
Write-Host 'PASS startup settings serialization, ownership, restricted writes, corrupt and old settings, static inspection and quarantine'
