# make_splash.ps1 - genera src/splash.h (splash 480x320 RGB565) da ghost-deck.png
#
# La foto (quadrata) viene scalata a 320x320 e centrata; le barre laterali
# (80 px per lato) sono un "bleed" sfumato dei colori di bordo della foto
# (piu scuri verso l'esterno), il centro un gradiente verticale dei colori
# top/bottom (visibile solo dagli angoli arrotondati trasparenti).
# Uso: powershell -ExecutionPolicy Bypass -File tools\make_splash.ps1

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$srcPath = "$env:USERPROFILE\Desktop\ghost-deck.png"
$outPath = Join-Path $PSScriptRoot "..\src\splash.h"

$W = 480; $H = 320          # schermo
$PS = 320                   # lato foto scalata
$OX = ($W - $PS) / 2        # offset x foto (80)

# --- scala la foto a 320x320 (bicubic, mantiene proporzioni) ---
$bmp = New-Object System.Drawing.Bitmap($srcPath)
$photo = New-Object System.Drawing.Bitmap($PS, $PS, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [System.Drawing.Graphics]::FromImage($photo)
$g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
$g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
$g.DrawImage($bmp, 0, 0, $PS, $PS)
$g.Dispose(); $bmp.Dispose()

# --- leggi i pixel della foto in un array (BGRA) ---
$rect = New-Object System.Drawing.Rectangle(0, 0, $PS, $PS)
$pbd = $photo.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$pstride = $pbd.Stride
$pbytes = [byte[]]::new($pstride * $PS)
[System.Runtime.InteropServices.Marshal]::Copy($pbd.Scan0, $pbytes, 0, $pbytes.Length)
[void]$photo.UnlockBits($pbd)

function Get-Px([byte[]]$arr, [int]$stride, [int]$x, [int]$y) {
    $i = $y * $stride + $x * 4
    return @($arr[$i + 2], $arr[$i + 1], $arr[$i], $arr[$i + 3])  # r,g,b,a
}

# --- colori di bordo per riga (bleed laterale) + top/bottom (gradiente centro) ---
$leftR = [int[]]::new($PS); $leftG = [int[]]::new($PS); $leftB = [int[]]::new($PS)
$rightR = [int[]]::new($PS); $rightG = [int[]]::new($PS); $rightB = [int[]]::new($PS)
for ($y = 0; $y -lt $PS; $y++) {
    $lx = -1; $rx = -1
    for ($x = 0; $x -lt $PS; $x++) { if ((Get-Px $pbytes $pstride $x $y)[3] -ge 128) { $lx = $x; break } }
    for ($x = $PS - 1; $x -ge 0; $x--) { if ((Get-Px $pbytes $pstride $x $y)[3] -ge 128) { $rx = $x; break } }
    if ($lx -lt 0) { $lx = $PS / 2 }; if ($rx -lt 0) { $rx = $PS / 2 }
    $lp = Get-Px $pbytes $pstride $lx $y
    $rp = Get-Px $pbytes $pstride $rx $y
    $leftR[$y] = $lp[0]; $leftG[$y] = $lp[1]; $leftB[$y] = $lp[2]
    $rightR[$y] = $rp[0]; $rightG[$y] = $rp[1]; $rightB[$y] = $rp[2]
}
$ty = -1; $by = -1
for ($y = 0; $y -lt $PS; $y++) { if ((Get-Px $pbytes $pstride ($PS / 2) $y)[3] -ge 128) { $ty = $y; break } }
for ($y = $PS - 1; $y -ge 0; $y--) { if ((Get-Px $pbytes $pstride ($PS / 2) $y)[3] -ge 128) { $by = $y; break } }
if ($ty -lt 0) { $ty = 0 }; if ($by -lt 0) { $by = $PS - 1 }
$topC = Get-Px $pbytes $pstride ($PS / 2) $ty
$botC = Get-Px $pbytes $pstride ($PS / 2) $by

# --- componi il splash 480x320 e converti in RGB565 ---
$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine("/* splash.h - GENERATO da tools/make_splash.ps1 (ghost-deck.png). NON MODIFICARE A MANO. */")
[void]$sb.AppendLine("#pragma once")
[void]$sb.AppendLine("#include <stdint.h>")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("#define SPLASH_W $W")
[void]$sb.AppendLine("#define SPLASH_H $H")
[void]$sb.AppendLine("")
[void]$sb.AppendLine("static const uint16_t splash_img[SPLASH_W * SPLASH_H] = {")

$line = New-Object System.Text.StringBuilder
$count = 0
for ($y = 0; $y -lt $H; $y++) {
    for ($x = 0; $x -lt $W; $x++) {
        if ($x -lt $OX) {
            # barra sinistra: bleed del bordo sinistro, piu scuro verso l'esterno
            $t = ($x + 1) / $OX
            $f = 0.45 + 0.55 * $t
            $r = [int]($leftR[$y] * $f); $gg = [int]($leftG[$y] * $f); $b = [int]($leftB[$y] * $f)
        } elseif ($x -ge ($W - $OX)) {
            # barra destra: bleed del bordo destro
            $t = ($W - $x) / $OX
            $f = 0.45 + 0.55 * $t
            $r = [int]($rightR[$y] * $f); $gg = [int]($rightG[$y] * $f); $b = [int]($rightB[$y] * $f)
        } else {
            # centro: gradiente verticale top->bottom (si vede solo dagli angoli trasparenti)
            $t = $y / ($H - 1)
            $r = [int]($topC[0] + ($botC[0] - $topC[0]) * $t)
            $gg = [int]($topC[1] + ($botC[1] - $topC[1]) * $t)
            $b = [int]($topC[2] + ($botC[2] - $topC[2]) * $t)
        }
        # sovrapponi la foto (con alpha) se dentro l'area foto
        if ($x -ge $OX -and $x -lt ($W - $OX)) {
            $pp = Get-Px $pbytes $pstride ($x - $OX) $y
            $a = $pp[3] / 255.0
            if ($a -gt 0) {
                $r = [int]($pp[0] * $a + $r * (1 - $a))
                $gg = [int]($pp[1] * $a + $gg * (1 - $a))
                $b = [int]($pp[2] * $a + $b * (1 - $a))
            }
        }
        if ($r -gt 255) { $r = 255 }; if ($r -lt 0) { $r = 0 }
        if ($gg -gt 255) { $gg = 255 }; if ($gg -lt 0) { $gg = 0 }
        if ($b -gt 255) { $b = 255 }; if ($b -lt 0) { $b = 0 }
        $v = (($r -shr 3) -shl 11) -bor (($gg -shr 2) -shl 5) -bor ($b -shr 3)
        [void]$line.Append("0x{0:X4}," -f $v)
        $count++
        if ($count % 12 -eq 0) { [void]$sb.AppendLine($line.ToString()); [void]$line.Clear() }
    }
}
if ($count % 12 -ne 0) { [void]$sb.AppendLine($line.ToString()) }
[void]$sb.AppendLine("};")

[System.IO.File]::WriteAllText($outPath, $sb.ToString())
Write-Host "scritto $outPath ($count pixel)"