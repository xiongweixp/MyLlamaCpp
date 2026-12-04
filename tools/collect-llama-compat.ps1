param(
    [Parameter(Mandatory = $true)]
    [string] $ServerPath,

    [Parameter(Mandatory = $true)]
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$server = (Resolve-Path -LiteralPath $ServerPath).Path
if (-not (Test-Path -LiteralPath $server -PathType Leaf)) {
    throw "Server executable not found: $ServerPath"
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$output = (Resolve-Path -LiteralPath $OutputDirectory).Path
$previousErrorPreference = $ErrorActionPreference
try {
    # Native tools may write informational output to stderr.
    $ErrorActionPreference = 'Continue'
    & $server --version 2>&1 | Out-File -LiteralPath (Join-Path $output 'version.txt') -Encoding utf8
    $versionExit = $LASTEXITCODE
    & $server --help 2>&1 | Out-File -LiteralPath (Join-Path $output 'help.txt') -Encoding utf8
    $helpExit = $LASTEXITCODE
} finally {
    $ErrorActionPreference = $previousErrorPreference
}

if ($versionExit -ne 0 -or $helpExit -ne 0) {
    throw "Collection failed: --version exit $versionExit; --help exit $helpExit. Inspect the output files."
}

$hash = Get-FileHash -LiteralPath $server -Algorithm SHA256
@(
    "Executable: $server"
    "SHA256: $($hash.Hash)"
    "Collected (UTC): $([DateTime]::UtcNow.ToString('o'))"
) | Set-Content -LiteralPath (Join-Path $output 'metadata.txt') -Encoding utf8
Write-Host "Collected version, help and executable hash in $output"
