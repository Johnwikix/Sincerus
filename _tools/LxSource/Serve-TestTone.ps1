#requires -Version 7.0
# A loopback fixture for the documented LX example. Never serve arbitrary files.
param([ValidateRange(1024,65535)][int] $Port = 51947, [int] $LifetimeSeconds = 0)
$ErrorActionPreference = 'Stop'
$listener = [Net.HttpListener]::new()
$url = "http://127.0.0.1:$Port/"
$listener.Prefixes.Add($url)
$audio = [IO.File]::ReadAllBytes((Join-Path $PSScriptRoot '../test_tone.wav'))
$route = [IO.File]::ReadAllBytes((Join-Path $PSScriptRoot 'example/route.json'))
try {
    $listener.Start()
    Write-Host "LX test fixture on $url (Ctrl+C to stop)"
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($listener.IsListening) {
        $pending = $listener.GetContextAsync()
        while (!$pending.Wait(250)) {
            if ($LifetimeSeconds -gt 0 -and $clock.Elapsed.TotalSeconds -ge $LifetimeSeconds) { return }
        }
        $context = $pending.GetAwaiter().GetResult()
        $request = $context.Request
        $response = $context.Response
        try {
            if ($request.HttpMethod -notin @('GET','HEAD')) { $response.StatusCode = 405; continue }
            if ($request.Url.AbsolutePath -eq '/route.json') {
                $payload = $route
                $response.ContentType = 'application/json'
            } elseif ($request.Url.AbsolutePath -eq '/test_tone.wav') {
                $payload = $audio
                $response.ContentType = 'audio/wav'
            } else { $response.StatusCode = 404; continue }

            $response.Headers['Accept-Ranges'] = 'bytes'
            $first = 0
            $last = $payload.Length - 1
            if ($request.Headers['Range']) {
                if ($request.Headers['Range'] -notmatch '^bytes=([0-9]{1,9})-([0-9]{0,9})$') {
                    $response.StatusCode = 416
                    continue
                }
                $first = [int]$Matches[1]
                if ($Matches[2]) { $last = [Math]::Min([int]$Matches[2],$last) }
                if ($first -gt $last) { $response.StatusCode = 416; continue }
                $response.StatusCode = 206
                $response.Headers['Content-Range'] = "bytes $first-$last/$($payload.Length)"
            }
            $length = $last - $first + 1
            $response.ContentLength64 = $length
            if ($request.HttpMethod -eq 'GET') {
                $response.OutputStream.Write($payload, $first, $length)
            }
        } catch [Net.HttpListenerException] {
            # A seek can close the previous request before all bytes have been sent.
        } finally {
            $response.Close()
        }
    }
} finally {
    $listener.Close()
}
