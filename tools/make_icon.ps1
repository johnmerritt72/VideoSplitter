param([string]$OutIco, [string]$PreviewPng)
# Draws the Video Splitter icon (film strip frame + double-edge razor blade) at each icon size
# and writes a multi-resolution .ico (PNG-compressed entries) plus a preview sheet.
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function C([string]$hex, [int]$a = 255) {
    $c = [System.Drawing.ColorTranslator]::FromHtml($hex)
    return [System.Drawing.Color]::FromArgb($a, $c.R, $c.G, $c.B)
}

function Draw-Icon([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.InterpolationMode = 'HighQualityBicubic'
    $g.Clear([System.Drawing.Color]::Transparent)
    $k = $size / 256.0
    $g.ScaleTransform($k, $k)
    $small = $size -le 24
    $tiny = $size -le 16

    # ---------------- film strip (tilted slightly) ----------------
    $g.TranslateTransform(116, 150)
    $g.RotateTransform(-10)
    # strip body centred on origin
    $sw = 206; $sh = 140
    $sx = -$sw / 2; $sy = -$sh / 2

    # soft shadow
    if (-not $small) {
        $shadow = New-RoundRect ($sx + 4) ($sy + 7) $sw $sh 14
        $g.FillPath((New-Object System.Drawing.SolidBrush (C '#000000' 60)), $shadow)
    }
    $body = New-RoundRect $sx $sy $sw $sh 14
    $bodyBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, $sy)), ([System.Drawing.PointF]::new(0, $sy + $sh)), (C '#3A3D46'), (C '#1E2026')
    $g.FillPath($bodyBrush, $body)

    # sprocket holes
    $holeBrush = New-Object System.Drawing.SolidBrush (C '#F4F1E8')
    if ($tiny) { $n = 3; $hw = 26; $hh = 22 } elseif ($small) { $n = 4; $hw = 22; $hh = 20 } else { $n = 6; $hw = 17; $hh = 17 }
    $pitch = ($sw - 20) / $n
    for ($i = 0; $i -lt $n; $i++) {
        $hx = $sx + 10 + $pitch * $i + ($pitch - $hw) / 2
        foreach ($hy in @(($sy + 10), ($sy + $sh - 10 - $hh))) {
            $hole = New-RoundRect $hx $hy $hw $hh ([Math]::Min(5, $hh / 3))
            $g.FillPath($holeBrush, $hole)
        }
    }

    # frame window (the "picture")
    $fy = $sy + ($(if ($small) { 38 } else { 36 }))
    $fh = $sh - 2 * ($fy - $sy)
    $fx = $sx + 30; $fw = $sw - 60
    $frame = New-RoundRect $fx $fy $fw $fh 6
    $sky = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, $fy)), ([System.Drawing.PointF]::new(0, $fy + $fh)), (C '#7CC8F8'), (C '#2F80D1')
    $g.FillPath($sky, $frame)
    if (-not $tiny) {
        $g.SetClip($frame)
        # sun
        $g.FillEllipse((New-Object System.Drawing.SolidBrush (C '#FFD45A')), ($fx + $fw * 0.16), ($fy + $fh * 0.16), ($fh * 0.30), ($fh * 0.30))
        # hills
        $hills = New-Object System.Drawing.Drawing2D.GraphicsPath
        $hills.AddPolygon([System.Drawing.PointF[]]@(
            [System.Drawing.PointF]::new($fx - 2, $fy + $fh),
            [System.Drawing.PointF]::new($fx + $fw * 0.30, $fy + $fh * 0.48),
            [System.Drawing.PointF]::new($fx + $fw * 0.52, $fy + $fh * 0.74),
            [System.Drawing.PointF]::new($fx + $fw * 0.72, $fy + $fh * 0.40),
            [System.Drawing.PointF]::new($fx + $fw + 2, $fy + $fh * 0.80),
            [System.Drawing.PointF]::new($fx + $fw + 2, $fy + $fh)))
        $g.FillPath((New-Object System.Drawing.SolidBrush (C '#2E9E5B')), $hills)
        $g.ResetClip()
    }
    # partial neighbouring frames at the strip ends
    if (-not $small) {
        $edgeBrush = New-Object System.Drawing.SolidBrush (C '#4F86BA')
        $g.SetClip($body)
        $g.FillPath($edgeBrush, (New-RoundRect ($sx - 20) $fy 40 $fh 6))
        $g.FillPath($edgeBrush, (New-RoundRect ($sx + $sw - 20) $fy 40 $fh 6))
        $g.ResetClip()
    }
    $g.ResetTransform(); $g.ScaleTransform($k, $k)

    # ---------------- razor blade (double-edge safety blade) ----------------
    $g.TranslateTransform(166, 98)
    $g.RotateTransform(-50)
    $bw = 150; $bh = 66
    $bx = -$bw / 2; $by = -$bh / 2

    # blade outline: rectangle with a semicircular notch in the middle of each short end
    $blade = New-Object System.Drawing.Drawing2D.GraphicsPath
    $notch = $(if ($small) { 0 } else { 13 })
    $blade.StartFigure()
    $blade.AddLine($bx, $by, $bx + $bw, $by)
    if ($notch -gt 0) {
        $blade.AddLine($bx + $bw, $by, $bx + $bw, -$notch)
        $blade.AddArc(($bx + $bw - $notch), -$notch, (2 * $notch), (2 * $notch), 270, -180)
        $blade.AddLine($bx + $bw, $notch, $bx + $bw, $by + $bh)
    } else {
        $blade.AddLine($bx + $bw, $by, $bx + $bw, $by + $bh)
    }
    $blade.AddLine($bx + $bw, $by + $bh, $bx, $by + $bh)
    if ($notch -gt 0) {
        $blade.AddLine($bx, $by + $bh, $bx, $notch)
        $blade.AddArc(($bx - $notch), -$notch, (2 * $notch), (2 * $notch), 90, -180)
        $blade.AddLine($bx, -$notch, $bx, $by)
    }
    $blade.CloseFigure()

    # centre slot: long rounded slot with a round hole at each end and in the middle
    $slot = New-Object System.Drawing.Drawing2D.GraphicsPath
    if ($small) {
        $slot.AddPath((New-RoundRect -48 -7 96 14 7), $false)
    } else {
        $slot.AddPath((New-RoundRect -50 -6 100 12 6), $false)
        $slot.AddEllipse(-62, -9, 18, 18)
        $slot.AddEllipse(44, -9, 18, 18)
        $slot.AddEllipse(-12, -12, 24, 24)
    }
    $region = New-Object System.Drawing.Region $blade
    $region.Exclude($slot)

    if (-not $small) {
        $g.TranslateTransform(5, 7)
        $g.FillRegion((New-Object System.Drawing.SolidBrush (C '#000000' 70)), $region)
        $g.TranslateTransform(-5, -7)
    }
    $steel = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new($bx, $by)), ([System.Drawing.PointF]::new($bx + $bw * 0.6, $by + $bh)), (C '#F7F9FC'), (C '#8E99A8')
    $blend = New-Object System.Drawing.Drawing2D.ColorBlend 4
    $blend.Colors = @((C '#FFFFFF'), (C '#C9D1DB'), (C '#EEF2F6'), (C '#8994A3'))
    $blend.Positions = @(0.0, 0.38, 0.62, 1.0)
    $steel.InterpolationColors = $blend
    $g.FillRegion($steel, $region)

    # honed edges along both long sides
    if (-not $tiny) {
        $edgeH = $(if ($small) { 9 } else { 8 })
        $edge = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, $by)), ([System.Drawing.PointF]::new(0, $by + $edgeH)), (C '#FFFFFF'), (C '#B4BECB')
        $g.FillRectangle($edge, $bx + 1, $by, $bw - 2, $edgeH)
        $edge2 = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, $by + $bh - $edgeH)), ([System.Drawing.PointF]::new(0, $by + $bh)), (C '#B4BECB'), (C '#FFFFFF')
        $g.FillRectangle($edge2, $bx + 1, $by + $bh - $edgeH, $bw - 2, $edgeH)
    }
    # outline
    $outlineW = $(if ($small) { 7 } else { 3 })
    $g.DrawPath((New-Object System.Drawing.Pen (C '#4A5563'), $outlineW), $blade)
    $g.DrawPath((New-Object System.Drawing.Pen (C '#4A5563'), ($outlineW * 0.8)), $slot)

    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = @()
$bitmaps = @()
foreach ($s in $sizes) {
    $b = Draw-Icon $s
    $bitmaps += $b
    $ms = New-Object System.IO.MemoryStream
    $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , $ms.ToArray()
}

# ---- write .ico (PNG entries)
$fs = [System.IO.File]::Create($OutIco)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
    $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$pngs[$i].Length); $w.Write([UInt32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Close()

# ---- preview: every size at 1:1 on light and dark backgrounds, plus 256 enlarged
$sheet = New-Object System.Drawing.Bitmap 900, 620
$g = [System.Drawing.Graphics]::FromImage($sheet)
$g.Clear((C '#FFFFFF'))
$g.FillRectangle((New-Object System.Drawing.SolidBrush (C '#202124')), 0, 310, 900, 310)
$x = 10
foreach ($b in $bitmaps) {
    if ($b.Width -eq 256) { continue }
    $g.DrawImage($b, $x, 20, $b.Width, $b.Height)
    $g.DrawImage($b, $x, 330, $b.Width, $b.Height)
    $x += $b.Width + 14
}
$g.DrawImage($bitmaps[-1], 620, 20, 256, 256)
$g.DrawImage($bitmaps[-1], 620, 340, 256, 256)
# enlarged 16 and 32 (nearest neighbour) to judge small-size legibility
$g.InterpolationMode = 'NearestNeighbor'
$g.DrawImage($bitmaps[0], 10, 170, 128, 128)
$g.DrawImage($bitmaps[3], 150, 170, 128, 128)
$g.DrawImage($bitmaps[0], 10, 480, 128, 128)
$g.DrawImage($bitmaps[3], 150, 480, 128, 128)
$sheet.Save($PreviewPng)
"wrote $OutIco ($((Get-Item $OutIco).Length) bytes)"
