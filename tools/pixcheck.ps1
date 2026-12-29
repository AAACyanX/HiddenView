param(
    [Parameter(Mandatory=$true)][string]$Png,
    [int]$X0 = 440, [int]$Y0 = 545,
    [int]$X1 = 860, [int]$Y1 = 590,
    [int]$RailY = 561,
    [switch]$Full
)

Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap($Png)
$W = $bmp.Width; $H = $bmp.Height

function Classify([int]$r,[int]$g,[int]$b) {
    $avg = ($r + $g + $b) / 3
    if ($avg -lt 26) { return '.' }
    if ($r -gt 150 -and $g -lt 130 -and $b -lt 155) { return 'R' }
    if ($r -gt 190 -and $g -gt 140 -and $b -lt 160) { return 'A' }
    if ($r -gt 235 -and $g -gt 235 -and $b -gt 235) { return 'W' }
    if ($g -ge $b -and $g -gt 200 -and ($g - $b) -gt 12) { return 'C' }
    if ($g -gt 150) { return 'm' }
    if ($g -gt 90)  { return 'd' }
    if ($avg -gt 60) { return 'o' }
    return '.'
}

$hex = ''
for ($x = $X0; $x -le [Math]::Min($X1, $W - 1); $x += 3) {
    $p = $bmp.GetPixel($x, $RailY)
    $hex += ('{0:X2}{1:X2}{2:X2} ' -f $p.R, $p.G, $p.B)
}
Write-Output "RAIL_STRIP y=$RailY :"
Write-Output $hex

$cw = 6; $ch = 3
Write-Output ("BOX_MAP {0},{1}-{2},{3} (cell {4}x{5}) :" -f $X0,$Y0,$X1,$Y1,$cw,$ch)
for ($y = $Y0; $y -lt $Y1; $y += $ch) {
    $line = ''
    for ($x = $X0; $x -lt $X1; $x += $cw) {
        $r = 0; $g = 0; $b = 0; $n = 0
        for ($dy = 0; $dy -lt $ch -and ($y + $dy) -lt $H; $dy++) {
            for ($dx = 0; $dx -lt $cw -and ($x + $dx) -lt $W; $dx++) {
                $p = $bmp.GetPixel($x + $dx, $y + $dy)
                $r += $p.R; $g += $p.G; $b += $p.B; $n++
            }
        }
        if ($n -gt 0) { $line += Classify ([int]($r/$n)) ([int]($g/$n)) ([int]($b/$n)) }
    }
    Write-Output $line
}

function AvgBox([int]$cx,[int]$cy,[int]$hw,[int]$hh) {
    $r=0;$g=0;$b=0;$n=0
    for ($y = [Math]::Max(0,$cy-$hh); $y -le [Math]::Min($H-1,$cy+$hh); $y++) {
        for ($x = [Math]::Max(0,$cx-$hw); $x -le [Math]::Min($W-1,$cx+$hw); $x++) {
            $p = $bmp.GetPixel($x,$y); $r+=$p.R; $g+=$p.G; $b+=$p.B; $n++
        }
    }
    if ($n -eq 0) { return "000000" }
    return ('{0:X2}{1:X2}{2:X2}' -f [int]($r/$n),[int]($g/$n),[int]($b/$n))
}

# 拇指中心（0/5/9 级 → 物理 x）：thumb 13 逻辑 = 19.5 物理，行程 183 逻辑
foreach ($lv in 0,5,9) {
    $tc = $X0 + [int]((6.5 + $lv * (183.0 / 9.0)) * 1.5)
    Write-Output ("THUMB_LV$lv avg={0}" -f (AvgBox $tc $RailY 4 2))
}

if ($Full) {
    $hist = @{}
    for ($y = 0; $y -lt $H; $y += 2) {
        for ($x = 0; $x -lt $W; $x += 2) {
            $p = $bmp.GetPixel($x, $y)
            $k = Classify $p.R $p.G $p.B
            if ($hist.ContainsKey($k)) { $hist[$k]++ } else { $hist[$k] = 1 }
        }
    }
    Write-Output "WINDOW_HISTOGRAM:"
    $hist.GetEnumerator() | Sort-Object Name | ForEach-Object { Write-Output ("  {0} = {1}" -f $_.Name, $_.Value) }
}

$bmp.Dispose()