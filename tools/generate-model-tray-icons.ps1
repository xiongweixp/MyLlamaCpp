$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing.Common
$root = Split-Path -Parent $PSScriptRoot
$destination = Join-Path $root 'llamapanel/Assets/tray'
New-Item -ItemType Directory -Path $destination -Force | Out-Null
$sizes = @(16, 20, 24, 32, 48, 64, 256)
$colors = @{ 'model-loading' = @(162, 108, 34); 'model-loaded' = @(57, 134, 83) }
foreach ($state in $colors.Keys) {
    $target = $colors[$state]
    $images = foreach ($size in $sizes) {
        $source = Join-Path $root "docs/assets/tray/tray-running-$size.png"
        $bitmap = [System.Drawing.Bitmap]::new($source)
        try {
            for ($y = 0; $y -lt $bitmap.Height; $y++) {
                for ($x = 0; $x -lt $bitmap.Width; $x++) {
                    $pixel = $bitmap.GetPixel($x, $y)
                    if ($pixel.A -eq 0) { continue }
                    $maximum = [Math]::Max($pixel.R, [Math]::Max($pixel.G, $pixel.B))
                    $minimum = [Math]::Min($pixel.R, [Math]::Min($pixel.G, $pixel.B))
                    if ($minimum -gt 185 -and ($maximum - $minimum) -lt 35) { continue }
                    $scale = [Math]::Min(1.4, ($pixel.G + $pixel.B) / (132.0 + 158.0))
                    $r = [int][Math]::Min(255, $target[0] * $scale)
                    $g = [int][Math]::Min(255, $target[1] * $scale)
                    $b = [int][Math]::Min(255, $target[2] * $scale)
                    $bitmap.SetPixel($x, $y, [System.Drawing.Color]::FromArgb($pixel.A, $r, $g, $b))
                }
            }
            $stream = [IO.MemoryStream]::new()
            try { $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png); ,$stream.ToArray() }
            finally { $stream.Dispose() }
        } finally { $bitmap.Dispose() }
    }
    $output = [IO.File]::Create((Join-Path $destination "$state.ico"))
    $writer = [IO.BinaryWriter]::new($output)
    try {
        $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $dimension = if ($sizes[$i] -eq 256) { 0 } else { $sizes[$i] }
            $writer.Write([byte]$dimension); $writer.Write([byte]$dimension); $writer.Write([byte]0); $writer.Write([byte]0)
            $writer.Write([uint16]1); $writer.Write([uint16]32); $writer.Write([uint32]$images[$i].Length); $writer.Write([uint32]$offset)
            $offset += $images[$i].Length
        }
        foreach ($image in $images) { $writer.Write([byte[]]$image) }
    } finally { $writer.Dispose(); $output.Dispose() }
}
