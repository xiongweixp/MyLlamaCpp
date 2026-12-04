param(
    [Parameter(Mandatory = $true)] [string] $ServerPath,
    [Parameter(Mandatory = $true)] [string] $ModelPath,
    [Parameter(Mandatory = $true)] [string] $OutputDirectory,
    [int] $Port = 19932,
    [string] $GpuLayers = '0',
    [int] $SleepIdleSeconds = -1,
    [int] $ObserveIdleSeconds = 0
)
$ErrorActionPreference = 'Stop'
$server = (Resolve-Path -LiteralPath $ServerPath).Path
$model = (Resolve-Path -LiteralPath $ModelPath).Path
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$output = (Resolve-Path -LiteralPath $OutputDirectory).Path
$models = Join-Path $output 'empty-models'
New-Item -ItemType Directory -Path $models -Force | Out-Null
if (Get-ChildItem -LiteralPath $models -Force | Select-Object -First 1) { throw 'Test models directory must be empty.' }
$preset = Join-Path $output 'presets.ini'
@("[smoke-a]", "model = $model", 'ctx-size = 2048', "gpu-layers = $GpuLayers", "sleep-idle-seconds = $SleepIdleSeconds", '', '[smoke-b]', "model = $model", 'ctx-size = 2048', "gpu-layers = $GpuLayers") | Set-Content -LiteralPath $preset -Encoding utf8
$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
try { $listener.Start() } finally { $listener.Stop() }
$info = [System.Diagnostics.ProcessStartInfo]::new()
$info.FileName = $server
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
foreach ($arg in @('--host', '127.0.0.1', '--port', "$Port", '--models-dir', $models, '--models-preset', $preset, '--models-max', '1')) { $info.ArgumentList.Add($arg) }
$process = [System.Diagnostics.Process]::new()
$process.StartInfo = $info
$client = [System.Net.Http.HttpClient]::new([System.Net.Http.HttpClientHandler]@{ UseProxy = $false })
$client.Timeout = [TimeSpan]::FromSeconds(180)
$started = $false
$stdout = $null
$stderr = $null
function Save-Response($response, $name) {
    $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $body | Set-Content -LiteralPath (Join-Path $output "$name.json") -Encoding utf8
    if (-not $response.IsSuccessStatusCode) { throw "$name returned HTTP $([int]$response.StatusCode): $body" }
}
try {
    if (-not $process.Start()) { throw 'Could not start server.' }
    $started = $true
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $base = "http://127.0.0.1:$Port"
    $ready = $false
    for ($i = 0; $i -lt 30; $i++) {
        if ($process.HasExited) { break }
        try { $response = $client.GetAsync("$base/models").GetAwaiter().GetResult(); if ($response.IsSuccessStatusCode) { $ready = $true; break } } catch { }
        Start-Sleep -Milliseconds 500
    }
    if (-not $ready) { throw 'Router did not become ready; inspect stderr.txt.' }
    Save-Response $response 'models-before'
    $body = [System.Net.Http.StringContent]::new('{"model":"smoke-a"}', [System.Text.Encoding]::UTF8, 'application/json')
    Save-Response ($client.PostAsync("$base/models/load", $body).GetAwaiter().GetResult()) 'load'
    $loaded = $false
    for ($i = 0; $i -lt 180; $i++) {
        $response = $client.GetAsync("$base/models").GetAwaiter().GetResult()
        $json = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $entry = ($json | ConvertFrom-Json).data | Where-Object { $_.id -eq 'smoke-a' }
        if ($entry.status.value -eq 'loaded') { $loaded = $true; break }
        if ($entry.status.value -eq 'error') { break }
        Start-Sleep -Seconds 1
    }
    $json | Set-Content -LiteralPath (Join-Path $output 'models-after-load.json') -Encoding utf8
    if (-not $loaded) { throw 'Model did not reach loaded state; inspect models-after-load.json and stderr.txt.' }
    Save-Response ($client.GetAsync("$base/props?model=smoke-a").GetAwaiter().GetResult()) 'props'
    if ($ObserveIdleSeconds -gt 0) {
        Start-Sleep -Seconds $ObserveIdleSeconds
        Save-Response ($client.GetAsync("$base/props?model=smoke-a").GetAwaiter().GetResult()) 'props-after-idle'
        Save-Response ($client.GetAsync("$base/models").GetAwaiter().GetResult()) 'models-after-idle'
    }
    $body = [System.Net.Http.StringContent]::new('{"model":"smoke-a"}', [System.Text.Encoding]::UTF8, 'application/json')
    Save-Response ($client.PostAsync("$base/models/unload", $body).GetAwaiter().GetResult()) 'unload'
    $unloaded = $false
    for ($i = 0; $i -lt 30; $i++) {
        $response = $client.GetAsync("$base/models").GetAwaiter().GetResult()
        $json = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $entry = ($json | ConvertFrom-Json).data | Where-Object { $_.id -eq 'smoke-a' }
        if ($entry.status.value -eq 'unloaded') { $unloaded = $true; break }
        Start-Sleep -Seconds 1
    }
    $json | Set-Content -LiteralPath (Join-Path $output 'models-after-unload.json') -Encoding utf8
    if (-not $unloaded) { throw 'Model did not reach unloaded state; inspect models-after-unload.json and stderr.txt.' }
    Write-Host 'Model router smoke test completed; inspect recorded responses and logs.'
} finally {
    if ($started -and -not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
    if ($stdout) { $stdout.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $output 'stdout.txt') -Encoding utf8 }
    if ($stderr) { $stderr.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $output 'stderr.txt') -Encoding utf8 }
    $client.Dispose()
    $process.Dispose()
}
