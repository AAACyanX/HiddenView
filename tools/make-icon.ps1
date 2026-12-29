# Hidden View - CyanX icon generator (Assets\app.ico)
# Pure System.Drawing, no external deps. ASCII-only comments on purpose:
# Windows PowerShell 5.1 reads a non BOM UTF-8 file as ANSI and eats
# bytes after any non-ASCII char.
#
# Identity: Cyan = mint (#4FE3C1), X = crimson (#FF4D5F).
# Motif "DENSITY / THE HIDDEN CELL": a circular finder frame holds one
# lattice. Cells dissolve along the top-left to bottom-right diagonal -
# solid blocks become smaller blocks become crimson dots become thin
# rings become nothing. Every cell follows the system except ONE: the
# dead centre holds a single solid crimson dot, the hidden datum.
# No letters, no X, no cuts, no scattered debris: one system with one
# deliberate exception.
#
# NOTE: PowerShell variables are case-INSENSITIVE. Never let a loop
# variable share a name with a constant (e.g. $r vs $R) - it silently
# overwrites it.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$outDir = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\Assets'))
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }

$MINT      = [System.Drawing.Color]::FromArgb(255, 0x4F, 0xE3, 0xC1)
$MINT_SOFT = [System.Drawing.Color]::FromArgb(140, 0x4F, 0xE3, 0xC1)
$CRIMSON   = [System.Drawing.Color]::FromArgb(255, 0xFF, 0x4D, 0x5F)

function New-RoundedPath([double]$x, [double]$y, [double]$w, [double]$h, [double]$rad) {
    $p = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $d = [Math]::Min($rad * 2, [Math]::Min($w, $h))
    if ($d -le 0.1) {
        $p.AddRectangle([System.Drawing.RectangleF]::new([float]$x, [float]$y, [float]$w, [float]$h))
        return $p
    }
    $p.AddArc([float]$x, [float]$y, [float]$d, [float]$d, 180, 90)
    $p.AddArc([float]($x + $w - $d), [float]$y, [float]$d, [float]$d, 270, 90)
    $p.AddArc([float]($x + $w - $d), [float]($y + $h - $d), [float]$d, [float]$d, 0, 90)
    $p.AddArc([float]$x, [float]($y + $h - $d), [float]$d, [float]$d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Fill-Rect([System.Drawing.Graphics]$g, [double]$cx, [double]$cy, [double]$size, [double]$ratio, [System.Drawing.Color]$col) {
    $p = New-RoundedPath ($cx - $size / 2) ($cy - $size / 2) $size $size ($size * $ratio)
    $b = [System.Drawing.SolidBrush]::new($col)
    $g.FillPath($b, $p)
    $b.Dispose()
    return $p
}

$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$pngList = [System.Collections.ArrayList]::new()

foreach ($s in $sizes) {
    $bmp = [System.Drawing.Bitmap]::new($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    # finder frame
    $rad  = $s * 0.455
    $cx = $s / 2.0
    $cy = $s / 2.0
    $framePath = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $framePath.AddEllipse([float]($cx - $rad), [float]($cy - $rad), [float]($rad * 2), [float]($rad * 2))
    $g.SetClip($framePath)

    # lattice
    $n = if ($s -ge 32) { 5 } else { 3 }
    $cell = (2 * $rad) / $n
    $mid  = [Math]::Floor($n / 2)

    for ($ri = 0; $ri -lt $n; $ri++) {
        for ($ci = 0; $ci -lt $n; $ci++) {
            $pcx = $cx - $rad + $ci * $cell + $cell / 2
            $pcy = $cy - $rad + $ri * $cell + $cell / 2
            $t = ($ri + $ci) / (2.0 * ($n - 1))

            # the one deliberate exception: the hidden cell at the centre
            if ($ri -eq $mid -and $ci -eq $mid) {
                $p = Fill-Rect $g $pcx $pcy ($cell * 0.46) 0.5 $CRIMSON
                $p.Dispose()
                continue
            }

            if ($t -lt 0.22) {          # solid block = the image
                $p = Fill-Rect $g $pcx $pcy ($cell * 0.78) 0.22 $MINT
                $p.Dispose()
            } elseif ($t -lt 0.45) {    # smaller block
                $p = Fill-Rect $g $pcx $pcy ($cell * 0.50) 0.26 $MINT
                $p.Dispose()
            } elseif ($t -lt 0.62) {    # crimson dot = the data
                $p = Fill-Rect $g $pcx $pcy ($cell * 0.30) 0.35 $CRIMSON
                $p.Dispose()
            } elseif ($t -lt 0.86) {    # thin ring = almost gone
                $p = New-RoundedPath ($pcx - $cell * 0.22) ($pcy - $cell * 0.22) ($cell * 0.44) ($cell * 0.44) ($cell * 0.11)
                $pen = [System.Drawing.Pen]::new($MINT_SOFT, [float]([Math]::Max(0.8, $cell * 0.075)))
                $g.DrawPath($pen, $p)
                $pen.Dispose(); $p.Dispose()
            }
            # t >= 0.86: nothing remains
        }
    }
    $g.ResetClip()
    $framePath.Dispose()
    $g.Dispose()

    $msPng = [System.IO.MemoryStream]::new()
    $bmp.Save($msPng, [System.Drawing.Imaging.ImageFormat]::Png)
    [void]$pngList.Add($msPng.ToArray())
    if ($s -eq 256) {
        $bmp.Save((Join-Path $outDir 'icon-preview.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    }
    $msPng.Dispose()
    $bmp.Dispose()
}

# ---------- assemble the .ico (one PNG record per size) ----------
$ms = [System.IO.MemoryStream]::new()
$bw = [System.IO.BinaryWriter]::new($ms)
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]$sizes.Count)

$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $data = $pngList[$i]
    if ($s -ge 256) { $wb = 0 } else { $wb = $s }
    $bw.Write([Byte]$wb)
    $bw.Write([Byte]$wb)
    $bw.Write([Byte]0)
    $bw.Write([Byte]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]$data.Length)
    $bw.Write([UInt32]$offset)
    $offset += $data.Length
}
foreach ($data in $pngList) { $bw.Write($data) }
$bw.Flush()

$icoPath = Join-Path $outDir 'app.ico'
[System.IO.File]::WriteAllBytes($icoPath, $ms.ToArray())
$bw.Dispose(); $ms.Dispose()

Write-Host ("OK -> " + $icoPath + "  bytes=" + (Get-Item $icoPath).Length)