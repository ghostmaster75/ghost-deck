# Reads src/splash.h (RGB565 uint16 array) and writes a PNG preview so the
# splash can be eyeballed without power-cycling the device.
Add-Type -AssemblyName System.Drawing

$src = "C:\Users\ghost\Documents\ghost-deck\firmware\wt32-sc01-plus\src\splash.h"
$out = "C:\Users\ghost\AppData\Local\Temp\opencode\splash_preview.png"

# Pull SPLASH_W / SPLASH_H
$txt = [System.IO.File]::ReadAllText($src)
if ($txt -match '#define\s+SPLASH_W\s+(\d+)') { $W = [int]$Matches[1] } else { throw "no SPLASH_W" }
if ($txt -match '#define\s+SPLASH_H\s+(\d+)') { $H = [int]$Matches[1] } else { throw "no SPLASH_H" }
Write-Host "SPLASH ${W}x${H}"

# Extract all 0xXXXX tokens that appear after the array opening.
$m = [regex]::Matches($txt, '0x[0-9A-Fa-f]{4}')
Write-Host ("tokens found: " + $m.Count + " (expected " + ($W*$H) + ")")

$bmp = New-Object System.Drawing.Bitmap($W, $H, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$rect = New-Object System.Drawing.Rectangle(0, 0, $W, $H)
$bd = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::WriteOnly, $bmp.PixelFormat)
$rowBytes = $bd.Stride
$ptr = $bd.Scan0

# Build a managed BGRA buffer (little-endian: B,G,R,A) then one Marshal.Copy.
$n = $W * $H
$pixels = [byte[]]::new($n * 4)
$i = 0
foreach ($mm in $m) {
    if ($i -ge $n) { break }
    $v = [Convert]::ToUInt32($mm.Value.Substring(2), 16)
    $r5 = ($v -shr 11) -band 0x1F
    $g6 = ($v -shr 5)  -band 0x3F
    $b5 = ($v -band 0x1F)
    $r = [int](($r5 * 255 + 15) / 31)
    $g = [int](($g6 * 255 + 31) / 63)
    $b = [int](($b5 * 255 + 15) / 31)
    $o = $i * 4
    $pixels[$o + 0] = [byte]$b
    $pixels[$o + 1] = [byte]$g
    $pixels[$o + 2] = [byte]$r
    $pixels[$o + 3] = [byte]255
    $i++
}

if ($rowBytes -eq ($W * 4)) {
    [System.Runtime.InteropServices.Marshal]::Copy($pixels, 0, $ptr, $pixels.Length)
} else {
    # stride has padding: copy row by row
    for ($y = 0; $y -lt $H; $y++) {
        $srcOff = $y * $W * 4
        $dstOff = $y * $rowBytes
        [System.Runtime.InteropServices.Marshal]::Copy($pixels, $srcOff, $ptr, $dstOff, $W * 4)
    }
}
$bmp.UnlockBits($bd)
$bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Host ("wrote " + $out)
