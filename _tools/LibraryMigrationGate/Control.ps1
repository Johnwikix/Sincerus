# Requires the throwaway identity and fixture database created by Msix.ps1.
if ($cli -notmatch '^sincerus-query-[0-9a-f]{12}\.exe$' -or $cli -ne "sincerus-query-$id.exe" -or
    $db -ne "$testDocuments\OriginalSoundPlayer\DataBase\MusicDatabase.song-v1.db" -or
    -not $created -or -not $registered) { throw 'Requires an isolated MSIX test session' }

$null = Invoke-Query 'auto' @('app','status') 'access_denied'
Set-PlayerState '1' '1'
$null = Invoke-Query 'auto' @('app','start') 'access_denied'
$null = Invoke-Query 'online' @('app','quit') 'access_denied'
$null = Invoke-Query 'online' @('dsp','bypass','--enabled','true','--dry-run') 'access_denied'
$null = Invoke-Query 'offline' @('output','current') 'online_required'
$null = Invoke-Query 'offline' @('playback','play','--launch') 'invalid_arguments'
$null = Invoke-Query 'auto' @('playback','pause','--launch') 'invalid_arguments'
$null = Invoke-Query 'auto' @('app','start','--wait-ms','60001') 'invalid_arguments'
$null = Invoke-Query 'online' @('dsp','preset-apply','--id','wide','--name','wide') 'invalid_arguments'
$null = Invoke-Query 'online' @('output','devices','--backend','wrong') 'invalid_arguments'
$null = Invoke-Query 'online' @('output','devices') 'not_ready'
$settings = [IO.Directory]::CreateDirectory("$testDocuments\OriginalSoundPlayer\Settings").FullName
[IO.File]::WriteAllText("$settings\ConvolutionCurves.json",'[{"Name":"Studio","Points":"20,0;20000,0"}]')
$curves = (Invoke-Query 'online' @('dsp','correction-list')).dsp
Assert-Fixture ($curves.corrections.Count -eq 1 -and $curves.corrections[0].name -eq 'Studio') 'Missing named correction'
$online = (Invoke-Query 'online' @('dsp','presets')).dsp
Assert-Fixture ($online.presets.Count -eq 8 -and $online.presets[0].selected) 'Wrong quick preset catalog'
Set-PlayerState '2' '2'
$ready = (Invoke-Query 'online' @('app','status')).app
Assert-Fixture ($ready.automationReady -and $ready.state -eq 'ready') 'App status did not reach the host'
$already = (Invoke-Query 'auto' @('app','start','--background')).app
Assert-Fixture ($already.alreadyRunning -and !$already.started) 'Duplicate start'
$null = Invoke-Query 'auto' @('playback','play','--launch') 'queue_empty'
Assert-Fixture (@(Get-Content -LiteralPath "$local\launch-count.txt").Count -eq 1) 'Playback was replayed'
Set-PlayerState 'open-editor' '2'
$null = Invoke-Query 'auto' @('app','quit') 'editor_busy'
Set-PlayerState 'close-editor' '2'
$quit = (Invoke-Query 'auto' @('app','quit')).app
Assert-Fixture ($quit.exited -and $quit.accepted -and $proc.WaitForExit(5000)) 'Quit did not drain'
$proc.Dispose()
$proc = $null
Assert-Fixture ((Invoke-Query 'auto' @('app','status')).app.state -eq 'stopped') 'Stopped status'
Assert-Fixture ((Invoke-Query 'auto' @('app','quit')).app.exited) 'Idempotent quit'
$savedCurves = (Invoke-Query 'offline' @('dsp','correction-list')).dsp
Assert-Fixture (($curves | ConvertTo-Json -Depth 10) -ceq ($savedCurves | ConvertTo-Json -Depth 10)) 'Saved curve differs'
$offline = (Invoke-Query 'offline' @('dsp','presets')).dsp
Assert-Fixture (($online | ConvertTo-Json -Depth 10) -ceq ($offline | ConvertTo-Json -Depth 10)) 'Saved DSP differs'
$audioRoot = "$testDocuments\OriginalSoundPlayer\Plugins\Audio"
Assert-Fixture (!(Test-Path -LiteralPath $audioRoot)) 'Saved audio inspection created a plugin directory'
$null = [IO.Directory]::CreateDirectory("$audioRoot\solo")
[IO.File]::WriteAllText("$audioRoot\solo\manifest.json",'{"schemaVersion":1,"id":"solo","quickPresets":[{"id":"stage","name":"Stage","concertHallEnabled":true}]}')
$withAudio = (Invoke-Query 'offline' @('dsp','presets')).dsp
Assert-Fixture ($withAudio.presets.Count -eq 9 -and $withAudio.presets[0].selected -and
    $withAudio.presets[8].id -ceq 'audio:solo/stage' -and $withAudio.presets[8].channels -ceq 'mono-or-stereo') 'Wrong saved reverb-only preset'
$mcp = Start-FixtureProcess $cli @('mcp','--access','write')
try {
    $catalog = Initialize-McpSession
    $null = Invoke-McpTool 'dsp_bypass' @{enabled=$true;mode='offline'} 'online_required'
    $null = Invoke-McpRequest 'tools/call' @{name='app_start';arguments=@{waitMs=60001}} -32602
    $first = Start-FixtureProcess $cli @('app','start','--background')
    $second = Start-FixtureProcess $cli @('app','start','--background')
    try {
        $clients = @($first,$second)
        $results = foreach ($client in $clients) {
            $stdout = $client.StandardOutput.ReadToEndAsync()
            $stderr = $client.StandardError.ReadToEndAsync()
            Assert-Fixture ($client.WaitForExit(30000)) 'Concurrent launch timed out'
            Assert-Fixture ([Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout,$stderr),5000)) 'Player inherited CLI pipes'
            $answer = $stdout.Result | ConvertFrom-Json
            Assert-Fixture ($answer.code -eq 'ok' -and $answer.app.ready) "Concurrent launch failed $($answer.code)"
            $answer.app
        }
        Assert-Fixture (@($results | Where-Object started).Count -eq 1) 'More than one activation'
    } finally { $first.Dispose(); $second.Dispose() }
    $null = Invoke-McpTool 'app_quit'
} finally {
    Stop-McpSession
    if ((Invoke-Query 'auto' @('app','status')).app.state -eq 'ready') {
        $null = Invoke-Query 'auto' @('app','quit')
    }
}
Write-Host 'PASS app start race, quit, launch exactly once, saved DSP and tier guards. No audio hardware in this fixture.'
