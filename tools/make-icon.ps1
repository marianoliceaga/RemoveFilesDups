# Renders the app icon (design C: two purple copies flow into one teal file with a check)
# into src\DupRemover.App\Assets\DupRemover.ico (16..256 px) and AppIcon.png (64 px).
# Run with Windows PowerShell 5.1:  powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
Add-Type -AssemblyName System.Drawing

$assets = Join-Path $PSScriptRoot '..\src\DupRemover.App\Assets'
New-Item -ItemType Directory -Force $assets | Out-Null

function C([string]$hex) { [System.Drawing.ColorTranslator]::FromHtml($hex) }
$purpleFill = C '#EEEDFE'; $purpleStroke = C '#534AB7'; $purpleDot = C '#7F77DD'
$tealFill = C '#E1F5EE'; $tealStroke = C '#0F6E56'

function RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Render([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    # Design units are 0..64; everything is converted to whole device pixels so strokes stay crisp:
    # a stroke of odd width is centred on a pixel centre (+0.5), an even one on a pixel edge.
    $s = $size / 64.0
    $pw = [Math]::Max(1, [Math]::Round(3 * $s))          # outline width (px)
    $cwPx = [Math]::Max(2, [Math]::Round(3.5 * $s))      # check mark width (px)
    $off = if ($pw % 2 -eq 1) { 0.5 } else { 0.0 }
    $small = $size -le 24

    # Small sizes: bigger shapes, fewer details.
    if ($small) {
        $files = @(@(2, 3, 22, 26), @(2, 35, 22, 26))
        $teal = @(36, 14, 25, 36)
        $curveFrom = 24; $curveTo = 36
        $check = @(@(41, 32), @(47, 38), @(57, 27))
    } else {
        $files = @(@(4, 4, 18, 24), @(4, 36, 18, 24))
        $teal = @(40, 18, 20, 28)
        $curveFrom = 24; $curveTo = 40
        $check = @(@(44, 32), @(48, 36), @(56, 28))
    }

    function Px([double]$v) { [float]([Math]::Round($v * $s) + $off) }
    $radius = [Math]::Max(1.0, 3 * $s)

    $penP = New-Object System.Drawing.Pen $purpleStroke, $pw
    $penT = New-Object System.Drawing.Pen $tealStroke, $pw
    $penCurve = New-Object System.Drawing.Pen $purpleDot, $pw
    $penCheck = New-Object System.Drawing.Pen $tealStroke, $cwPx
    $penCheck.StartCap = 'Round'; $penCheck.EndCap = 'Round'; $penCheck.LineJoin = 'Round'
    $fillP = New-Object System.Drawing.SolidBrush $purpleFill
    $fillT = New-Object System.Drawing.SolidBrush $tealFill

    function Box($r) {
        $x = Px $r[0]; $y = Px $r[1]
        $w = [float]([Math]::Round(($r[0] + $r[2]) * $s) + $off) - $x
        $h = [float]([Math]::Round(($r[1] + $r[3]) * $s) + $off) - $y
        RoundRect $x $y $w $h $radius
    }

    foreach ($f in $files) {
        $p = Box $f
        $g.FillPath($fillP, $p); $g.DrawPath($penP, $p)
    }
    # Curves from the middle of each purple file to the teal file.
    $mid = $teal[1] + $teal[3] / 2
    $y1 = $files[0][1] + $files[0][3] / 2
    $y2 = $files[1][1] + $files[1][3] / 2
    $cx = ($curveFrom + $curveTo) / 2
    $g.DrawBezier($penCurve, (Px $curveFrom), (Px $y1), (Px $cx), (Px $y1), (Px $cx), (Px $mid), (Px $curveTo), (Px $mid))
    $g.DrawBezier($penCurve, (Px $curveFrom), (Px $y2), (Px $cx), (Px $y2), (Px $cx), (Px $mid), (Px $curveTo), (Px $mid))

    $tp = Box $teal
    $g.FillPath($fillT, $tp); $g.DrawPath($penT, $tp)
    $pts = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF ($check[0][0] * $s), ($check[0][1] * $s)),
        (New-Object System.Drawing.PointF ($check[1][0] * $s), ($check[1][1] * $s)),
        (New-Object System.Drawing.PointF ($check[2][0] * $s), ($check[2][1] * $s)))
    $g.DrawLines($penCheck, $pts)
    $g.Dispose()
    return $bmp
}

function PngBytes($bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    return , $ms.ToArray()
}

# 32-bit BMP (DIB) icon entry: header with double height, bottom-up BGRA rows, empty AND mask.
function DibBytes($bmp) {
    $w = $bmp.Width; $h = $bmp.Height
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter $ms
    $maskRow = [int]([Math]::Ceiling($w / 32.0) * 4)
    $bw.Write([int]40); $bw.Write([int]$w); $bw.Write([int]($h * 2)); $bw.Write([int16]1); $bw.Write([int16]32)
    $bw.Write([int]0); $bw.Write([int]($w * $h * 4 + $maskRow * $h)); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0); $bw.Write([int]0)
    for ($y = $h - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $w; $x++) {
            $c = $bmp.GetPixel($x, $y)
            $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A)
        }
    }
    $bw.Write((New-Object byte[] ($maskRow * $h)))
    $bw.Flush()
    return , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$entries = @()
foreach ($sz in $sizes) {
    $bmp = Render $sz
    $data = if ($sz -ge 256) { PngBytes $bmp } else { DibBytes $bmp }
    $entries += , @($sz, $data)
    if ($sz -eq 64) { $bmp.Save((Join-Path $assets 'AppIcon.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    if ($env:ICON_DEBUG_DIR) { $bmp.Save((Join-Path $env:ICON_DEBUG_DIR "icon-$sz.png"), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
}

$icoPath = Join-Path $assets 'DupRemover.ico'
$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([int16]0); $bw.Write([int16]1); $bw.Write([int16]$entries.Count)
$offset = 6 + 16 * $entries.Count
foreach ($e in $entries) {
    $sz = $e[0]; $len = $e[1].Length
    $dim = if ($sz -ge 256) { 0 } else { $sz }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([int16]1); $bw.Write([int16]32); $bw.Write([int]$len); $bw.Write([int]$offset)
    $offset += $len
}
foreach ($e in $entries) { $bw.Write($e[1]) }
$bw.Close()
Write-Output "Wrote $icoPath and AppIcon.png"
