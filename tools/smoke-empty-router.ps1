param(
    [Parameter(Mandatory = $true)] [string] $ServerPath,
    [Parameter(Mandatory = $true)] [string] $OutputDirectory,
    [int] $Port = 19931
)

$ErrorActionPreference = 'Stop'
$server = (Resolve-Path -LiteralPath $ServerPath).Path
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$output = (Resolve-Path -LiteralPath $OutputDirectory).Path
$models = Join-Path $output 'empty-models'
New-Item -ItemType Directory -Path $models -Force | Out-Null
if (Get-ChildItem -LiteralPath $models -Force | Select-Object -First 1) {
    throw "Model directory is not empty: $models"
}
$preset = Join-Path $output 'empty-presets.ini'
Set-Content -LiteralPath $preset -Value '[*]' -Encoding ascii
$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $Port)
try { $listener.Start() } finally { $listener.Stop() }

$info = [System.Diagnostics.ProcessStartInfo]::new()
$info.FileName = $server
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
foreach ($arg in @('--host', '127.0.0.1', '--port', "$Port", '--models-dir', $models, '--models-preset', $preset)) {
    $info.ArgumentList.Add($arg)
}
$process = [System.Diagnostics.Process]::new()
$process.StartInfo = $info
$client = [System.Net.Http.HttpClient]::new([System.Net.Http.HttpClientHandler]@{ UseProxy = $false })
$client.Timeout = [TimeSpan]::FromSeconds(2)
$started = $false
$stdout = $null
$stderr = $null
try {
    if (-not $process.Start()) { throw 'Could not start server.' }
    $started = $true
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $ready = $false
    for ($i = 0; $i -lt 30; $i++) {
        if ($process.HasExited) { break }
        try {
            $response = $client.GetAsync("http://127.0.0.1:$Port/models").GetAwaiter().GetResult()
            $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            if ($response.IsSuccessStatusCode) {
                $body | Set-Content -LiteralPath (Join-Path $output 'models.json') -Encoding utf8
                $ready = $true
                break
            }
        } catch { }
        Start-Sleep -Milliseconds 500
    }
    if (-not $ready) { throw 'Router did not become ready; inspect stderr.txt.' }
    $health = $client.GetAsync("http://127.0.0.1:$Port/health").GetAwaiter().GetResult()
    $health.Content.ReadAsStringAsync().GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $output 'health.json') -Encoding utf8
    if (-not $health.IsSuccessStatusCode) { throw "Health returned HTTP $([int]$health.StatusCode)." }
    Write-Host "Empty router responded to /models and /health on port $Port."
} finally {
    if ($started -and -not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
    if ($stdout) { $stdout.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $output 'stdout.txt') -Encoding utf8 }
    if ($stderr) { $stderr.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $output 'stderr.txt') -Encoding utf8 }
    $client.Dispose()
    $process.Dispose()
}
