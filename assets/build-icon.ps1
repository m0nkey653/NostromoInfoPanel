<# Renders icon.svg to icon-1024.png (for Discord) and icon.ico (for the app). Uses Microsoft Edge. #>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$edge = @("${env:ProgramFiles(x86)}", $env:ProgramFiles) | ForEach-Object { "$_\Microsoft\Edge\Application\msedge.exe" } | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw 'Microsoft Edge was not found.' }
$work = Join-Path ([IO.Path]::GetTempPath()) "nostromo-icon-$PID"
New-Item -ItemType Directory $work | Out-Null

function Export-Svg($svg, $png) {
    $page = ([Uri](Join-Path $PSScriptRoot $svg)).AbsoluteUri
    Start-Process $edge -Wait -ArgumentList '--headless', '--disable-gpu', '--hide-scrollbars', '--force-device-scale-factor=1',
        '--window-size=1024,1024', "--user-data-dir=`"$work\profile`"", "--screenshot=`"$png`"", $page
    if (-not (Test-Path $png)) { throw "Edge did not render $svg." }
}

# Scales the picture, rounds the corners, and returns the bytes of one icon entry.
function Get-IconImage($picture, [int]$size) {
    $big = New-Object Drawing.Bitmap 1024, 1024
    $g = [Drawing.Graphics]::FromImage($big); $g.SmoothingMode = 'AntiAlias'
    $path = New-Object Drawing.Drawing2D.GraphicsPath; $d = 360
    $path.AddArc(0, 0, $d, $d, 180, 90); $path.AddArc(1023 - $d, 0, $d, $d, 270, 90)
    $path.AddArc(1023 - $d, 1023 - $d, $d, $d, 0, 90); $path.AddArc(0, 1023 - $d, $d, $d, 90, 90); $path.CloseFigure()
    $brush = New-Object Drawing.TextureBrush $picture
    $g.FillPath($brush, $path); $g.Dispose()
    $small = New-Object Drawing.Bitmap $size, $size
    $g = [Drawing.Graphics]::FromImage($small); $g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'
    $g.DrawImage($big, 0, 0, $size, $size); $g.Dispose()
    $stream = New-Object IO.MemoryStream
    if ($size -eq 256) { $small.Save($stream, [Drawing.Imaging.ImageFormat]::Png) }
    else {
        # Classic icon bitmap: some Windows code can't decode PNG entries at small sizes.
        $w = New-Object IO.BinaryWriter $stream
        $maskBytes = [int]([math]::Ceiling($size / 32) * 4 * $size)
        foreach ($v in 40, $size, ($size * 2)) { $w.Write([int32]$v) } # height covers the picture and its mask
        $w.Write([uint16]1); $w.Write([uint16]32)
        foreach ($v in 0, ($size * $size * 4 + $maskBytes), 0, 0, 0, 0) { $w.Write([int32]$v) }
        for ($y = $size - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $size; $x++) { $w.Write([int32]$small.GetPixel($x, $y).ToArgb()) } }
        $w.Write((New-Object byte[] $maskBytes)); $w.Flush()
    }
    $big.Dispose(); $small.Dispose()
    return , $stream.ToArray()
}

try {
    $full = Join-Path $PSScriptRoot 'icon-1024.png'; $medium = "$work\medium.png"; $simple = "$work\small.png"
    if (Test-Path $full) { Remove-Item $full }
    Export-Svg 'icon.svg' $full
    Export-Svg 'icon-medium.svg' $medium
    Export-Svg 'icon-small.svg' $simple
    $fullImage = [Drawing.Image]::FromFile($full); $mediumImage = [Drawing.Image]::FromFile($medium); $simpleImage = [Drawing.Image]::FromFile($simple)
    $sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
    $images = foreach ($s in $sizes) { , (Get-IconImage $(if ($s -le 24) { $simpleImage } elseif ($s -le 64) { $mediumImage } else { $fullImage }) $s) }
    $fullImage.Dispose(); $mediumImage.Dispose(); $simpleImage.Dispose()

    $out = New-Object IO.BinaryWriter ([IO.File]::Create((Join-Path $PSScriptRoot 'icon.ico')))
    $out.Write([uint16]0); $out.Write([uint16]1); $out.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $side = [byte]($sizes[$i] % 256) # 0 means 256
        $out.Write($side); $out.Write($side); $out.Write([uint16]0); $out.Write([uint16]1); $out.Write([uint16]32)
        $out.Write([uint32]$images[$i].Length); $out.Write([uint32]$offset); $offset += $images[$i].Length
    }
    foreach ($image in $images) { $out.Write([byte[]]$image) }
    $out.Dispose()
    'Wrote icon-1024.png and icon.ico'
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
