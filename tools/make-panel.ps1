# make-panel.ps1
# Composes Assets\panel.bmp, the picture on the Status tab, from the original icons in tools\win95
# at twice their size: a call from one person over the telephone at the PC and the net to another.

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$w = 122; $h = 227
$bmp = New-Object Drawing.Bitmap $w, $h, ([Drawing.Imaging.PixelFormat]::Format24bppRgb)
$g = [Drawing.Graphics]::FromImage($bmp)
$g.Clear([Drawing.ColorTranslator]::FromHtml("#008080"))
$g.InterpolationMode = "NearestNeighbor"

function Cable([int[]]$p) {
    $g.PixelOffsetMode = "None"
    $pen = New-Object Drawing.Pen ([Drawing.Color]::Black), 2
    $g.DrawBezier($pen, $p[0], $p[1], $p[2], $p[3], $p[4], $p[5], $p[6], $p[7])
    $pen.Dispose()
}
function Icon([string]$name, $x, $y, [switch]$mirrored) {
    $g.PixelOffsetMode = "Half"
    $icon = [Drawing.Image]::FromFile((Join-Path $PSScriptRoot "win95\$name.png"))
    if ($mirrored) { $icon.RotateFlip("RotateNoneFlipX") }
    $g.DrawImage($icon, $x, $y, 64, 64)
    $icon.Dispose()
}

Cable @(34, 60, 34, 76, 40, 84, 56, 92)
Cable @(74, 112, 78, 130, 72, 138, 58, 142)
Cable @(34, 168, 34, 196, 48, 216, 84, 219)
Icon "person" 2 2
Icon "pc-phone" 46 58
Icon "globe" 2 112
Icon "person" 56 160 -mirrored

# sunken edge
function Edge([string]$c, $x1, $y1, $x2, $y2) {
    $pen = New-Object Drawing.Pen ([Drawing.ColorTranslator]::FromHtml($c)); $g.DrawLine($pen, $x1, $y1, $x2, $y2); $pen.Dispose()
}
$g.PixelOffsetMode = "None"
Edge "#808080" 0 0 ($w - 1) 0; Edge "#808080" 0 0 0 ($h - 1)
Edge "#FFFFFF" 0 ($h - 1) ($w - 1) ($h - 1); Edge "#FFFFFF" ($w - 1) 0 ($w - 1) ($h - 1)

$g.Dispose()
$bmp.Save((Join-Path $PSScriptRoot "..\UdonMQTT-VRPhone\Assets\panel.bmp"), [Drawing.Imaging.ImageFormat]::Bmp)
$bmp.Dispose()
