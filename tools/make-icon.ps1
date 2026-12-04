# Draws the CANbus Tool Box icon and writes src\CanToolBox.App\Assets\app.ico.
# Run with Windows PowerShell: powershell -File tools\make-icon.ps1
# The design is drawn on a 256-unit grid and redrawn at each size, so small sizes stay sharp.

Add-Type -AssemblyName System.Drawing

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$out = Join-Path $PSScriptRoot '..\src\CanToolBox.App\Assets\app.ico'

function New-RoundedRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    $p
}

function New-Line([single[]]$xy) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $pts = for ($i = 0; $i -lt $xy.Length; $i += 2) { New-Object System.Drawing.PointF($xy[$i], $xy[$i + 1]) }
    $p.AddLines([System.Drawing.PointF[]]$pts)
    $p
}

function Draw-Icon([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = $size / 256.0
    $g.ScaleTransform($s, $s)
    $small = $size -le 24

    # Background: a dark blue rounded square.
    $inset = if ($small) { 4 } else { 8 }
    $bg = New-RoundedRect $inset $inset (256 - 2 * $inset) (256 - 2 * $inset) 44
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(0, 0)), (New-Object System.Drawing.PointF(0, 256)),
        [System.Drawing.Color]::FromArgb(255, 30, 58, 110), [System.Drawing.Color]::FromArgb(255, 12, 24, 48))
    $g.FillPath($grad, $bg)
    if (-not $small) {
        $rim = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(110, 120, 170, 240), 4)
        $g.DrawPath($rim, $bg)
    }

    # Bus wires: two thin rails, left out at small sizes.
    if ($size -ge 48) {
        $railPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(70, 160, 190, 230), 3)
        $g.DrawLine($railPen, 36, 196, 220, 196)
        $g.DrawLine($railPen, 36, 212, 220, 212)
        $nodeBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(200, 160, 190, 230))
        foreach ($x in 72, 128, 184) {
            $g.FillRectangle($nodeBrush, $x - 3, 190, 6, 28)
        }
    }

    # The differential signal: CAN_H rises and CAN_L falls for each dominant bit.
    $top = if ($size -ge 48) { 0 } else { 22 }
    $mid = 116 + $top
    $amp = if ($size -ge 48) { 48 } else { 58 }
    $x = 34, 72, 72, 122, 122, 146, 146, 196, 196, 222
    $hy = $mid, $mid, ($mid - $amp), ($mid - $amp), $mid, $mid, ($mid - $amp), ($mid - $amp), $mid, $mid
    $ly = $mid, $mid, ($mid + $amp), ($mid + $amp), $mid, $mid, ($mid + $amp), ($mid + $amp), $mid, $mid
    $h = New-Line ([single[]](0..9 | ForEach-Object { $x[$_]; $hy[$_] - 2 }))
    $l = New-Line ([single[]](0..9 | ForEach-Object { $x[$_]; $ly[$_] + 2 }))
    $width = if ($size -le 16) { 26 } elseif ($small) { 22 } elseif ($size -le 32) { 18 } else { 14 }
    foreach ($pair in @(@($l, [System.Drawing.Color]::FromArgb(255, 64, 200, 255)), @($h, [System.Drawing.Color]::FromArgb(255, 255, 160, 40)))) {
        $pen = New-Object System.Drawing.Pen($pair[1], $width)
        $pen.LineJoin = 'Round'
        $pen.StartCap = 'Round'
        $pen.EndCap = 'Round'
        $g.DrawPath($pen, $pair[0])
    }

    $g.Dispose()
    $bmp
}

# Each image is stored as a 32-bit DIB (and PNG for 256), which every Windows and WPF reader accepts.
function Get-Dib([System.Drawing.Bitmap]$bmp) {
    $n = $bmp.Width
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter($ms)
    $w.Write([int]40); $w.Write([int]$n); $w.Write([int]($n * 2)); $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
    for ($y = $n - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $n; $x++) {
            $c = $bmp.GetPixel($x, $y)
            $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A)
        }
    }
    $maskRow = [int]([Math]::Ceiling($n / 32.0) * 4)
    $w.Write((New-Object byte[] ($maskRow * $n)))
    $w.Flush()
    $ms.ToArray()
}

$images = foreach ($size in $sizes) {
    $bmp = Draw-Icon $size
    if ($size -eq 256) {
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        , $ms.ToArray()
    } else {
        , (Get-Dib $bmp)
    }
    $bmp.Dispose()
}

New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null
$fs = [System.IO.File]::Create($out)
$w = New-Object System.IO.BinaryWriter($fs)
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]$images[$i].Length); $w.Write([int]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write([byte[]]$img) }
$w.Dispose()
Write-Output "Wrote $((Resolve-Path $out).Path) ($offset bytes, sizes $($sizes -join ', '))"
