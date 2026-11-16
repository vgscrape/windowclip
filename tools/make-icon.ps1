# Draws WindowClip.ico: a broadcast tally lamp (dark housing, lit red lens), the same signal the tray dot uses (DESIGN.md).
# Each size is drawn on its own rather than scaled from 256, so the 16 px version keeps a crisp lens and housing edge.
# Usage: pwsh tools/make-icon.ps1   (writes WindowClip.ico and icon-preview.png next to the project file)
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$housing = [Drawing.Color]::FromArgb(0x2D, 0x2D, 0x2D)
$edge = [Drawing.Color]::FromArgb(0x4A, 0x4A, 0x4A)
$lens = [Drawing.Color]::FromArgb(0xE8, 0x20, 0x2A)
$lensDeep = [Drawing.Color]::FromArgb(0x9A, 0x10, 0x18)

function RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); $p
}

function Draw([int]$n) {
    $bmp = New-Object Drawing.Bitmap $n, $n, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    # Housing fills most of the square; below 24 px it goes edge to edge, since a margin there costs the lens whole pixels.
    $m = if ($n -le 24) { 0 } else { $n * 0.06 }
    $box = $n - 2 * $m
    $path = RoundRect $m $m $box $box ($box * 0.22)
    $g.FillPath((New-Object Drawing.SolidBrush $housing), $path)
    if ($n -ge 32) { $g.DrawPath((New-Object Drawing.Pen $edge, ([Math]::Max(1, $n / 64))), $path) }
    # Lens: a red disc lit from above, darker toward the rim, like a lamp behind a domed cover.
    $lr = $box * 0.34
    $cx = $n / 2; $cy = $n / 2
    $disc = New-Object Drawing.Drawing2D.GraphicsPath
    $disc.AddEllipse($cx - $lr, $cy - $lr, 2 * $lr, 2 * $lr)
    $grad = New-Object Drawing.Drawing2D.PathGradientBrush $disc
    $grad.CenterPoint = New-Object Drawing.PointF $cx, ($cy - $lr * 0.25)
    $grad.CenterColor = $lens
    $grad.SurroundColors = @($lensDeep)
    $g.FillPath($grad, $disc)
    # Highlight only where there are enough pixels to read as a reflection rather than a smudge.
    if ($n -ge 32) {
        $hw = $lr * 0.9; $hh = $lr * 0.45
        $hl = New-Object Drawing.Drawing2D.GraphicsPath
        $hl.AddEllipse($cx - $hw / 2, $cy - $lr * 0.78, $hw, $hh)
        $hb = New-Object Drawing.Drawing2D.LinearGradientBrush ((New-Object Drawing.PointF 0, ($cy - $lr * 0.8)), (New-Object Drawing.PointF 0, ($cy - $lr * 0.3)),
            [Drawing.Color]::FromArgb(95, 255, 255, 255), [Drawing.Color]::FromArgb(0, 255, 255, 255))
        $g.FillPath($hb, $hl)
    }
    $g.Dispose()
    $bmp
}

# ICO with PNG-compressed entries (Windows Vista and later read these at every size).
$pngs = foreach ($n in $sizes) { $b = Draw $n; $ms = New-Object IO.MemoryStream; $b.Save($ms, [Drawing.Imaging.ImageFormat]::Png); $b.Dispose(); , $ms.ToArray() }
$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $n = $sizes[$i]; $len = $pngs[$i].Length
    $w.Write([byte]($n % 256)); $w.Write([byte]($n % 256)); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]$len); $w.Write([UInt32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Flush()
[IO.File]::WriteAllBytes((Join-Path $root 'WindowClip.ico'), $out.ToArray())

# Preview sheet on the dark flyout background and on a light one, every size at 1:1.
$sheet = New-Object Drawing.Bitmap 760, 560
$g = [Drawing.Graphics]::FromImage($sheet)
$g.FillRectangle((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(0x20, 0x20, 0x20))), 0, 0, 760, 280)
$g.FillRectangle((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(0xF3, 0xF3, 0xF3))), 0, 280, 760, 280)
foreach ($row in 0, 280) {
    $x = 12
    foreach ($n in $sizes) { $b = Draw $n; $g.DrawImage($b, $x, $row + 12 + (256 - $n)); $b.Dispose(); $x += $n + 12 }
}
$g.Dispose()
$sheet.Save((Join-Path $root 'icon-preview.png'))
Write-Host "wrote $(Join-Path $root 'WindowClip.ico') ($($out.Length) bytes, sizes $($sizes -join ','))"
