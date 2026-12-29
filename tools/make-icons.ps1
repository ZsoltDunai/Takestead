# Draws the three icons of SteadyRec: ready (also the program's own icon), recording and paused.
Add-Type -AssemblyName System.Drawing
$folder = Join-Path $PSScriptRoot '..\src\SteadyRec.App\Assets'
$sizes = 16, 20, 24, 32, 40, 48, 64, 256

function Get-Drawing([int]$size, [string]$colour, [bool]$paused) {
    $bitmap = [Drawing.Bitmap]::new($size, $size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $disc = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml($colour))
    $edge = [math]::Max(0.5, $size * 0.03)
    $g.FillEllipse($disc, $edge, $edge, $size - 2 * $edge, $size - 2 * $edge)
    if ($paused) {
        $dark = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(40, 30, 0))
        $width = [math]::Max(2, [math]::Round($size * 0.13)); $height = [math]::Round($size * 0.44); $gap = [math]::Max(2, [math]::Round($size * 0.13))
        $left = ($size - 2 * $width - $gap) / 2; $top = ($size - $height) / 2
        $g.FillRectangle($dark, $left, $top, $width, $height); $g.FillRectangle($dark, $left + $width + $gap, $top, $width, $height)
    }
    else {
        $inner = $size * 0.40
        $g.FillEllipse([Drawing.Brushes]::White, ($size - $inner) / 2, ($size - $inner) / 2, $inner, $inner)
    }
    $g.Dispose()
    $stream = [IO.MemoryStream]::new(); $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png); $bitmap.Dispose()
    , $stream.ToArray()
}

function Write-Icon([string]$name, [string]$colour, [bool]$paused) {
    $pictures = foreach ($size in $sizes) { , (Get-Drawing $size $colour $paused) }
    $file = [IO.File]::Create((Join-Path $folder "$name.ico")); $w = [IO.BinaryWriter]::new($file)
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $side = [byte]($sizes[$i] % 256)   # 0 stands for 256
        $w.Write($side); $w.Write($side); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32)
        $w.Write([uint32]$pictures[$i].Length); $w.Write([uint32]$offset); $offset += $pictures[$i].Length
    }
    foreach ($picture in $pictures) { $w.Write([byte[]]$picture) }
    $w.Dispose()
}

Write-Icon 'ready' '#2B7CD3' $false
Write-Icon 'recording' '#E81123' $false
Write-Icon 'paused' '#FFB900' $true
